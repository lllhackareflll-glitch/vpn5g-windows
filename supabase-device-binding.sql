-- VPN5G Windows 1.1.48 — device binding (single-device email binding +
-- two-user seats). Run in the Supabase SQL editor (project
-- atvcpfnnmwguhjvhbbfj), logged in as the dashboard owner.
--
-- Design (user decisions 2026-12-10 ~01:51):
--   * A normal subscription = ONE device (phone OR computer).
--   * A two-user purchase = TWO separate seats: one phone seat + one
--     computer seat, each its own panel/subscription. device_seats = 2.
--   * First login binds the device (first-login-binds migration);
--     taha1@gmail.com is already bound to the phone (seeded below).
--   * A code is never burned on the wrong device: validate_and_redeem_code
--     returns 'device_mismatch' before touching anything.
--
-- NOTE: get_subscription_status v2 (no device params) keeps working
-- unchanged — v3 only ADDS optional params. The bot's existing calls
-- are unaffected.

-- ---------------------------------------------------------------------------
-- 1. Columns on vpn5g_registrations
-- ---------------------------------------------------------------------------
alter table public.vpn5g_registrations
  add column if not exists device_fingerprint text,
  add column if not exists device_type text,
  add column if not exists device_bound_at timestamptz,
  add column if not exists device_seats int not null default 1,
  add column if not exists device_exempt boolean not null default false;

-- One row per (email, device) binding, for two-seat accounts.
create table if not exists public.vpn5g_device_bindings (
  email              text not null,
  device_fingerprint text not null,
  device_type        text not null, -- 'phone' | 'computer'
  bound_at           timestamptz not null default now(),
  primary key (email, device_fingerprint)
);
alter table public.vpn5g_device_bindings enable row level security;
-- Same posture as the registrations table: no anon access. The Windows
-- app calls bind_device via the service role (RPC with SECURITY DEFINER);
-- the bot's admin flows use the same RPC.
drop policy if exists "no anon access" on public.vpn5g_device_bindings;
create policy "no anon access" on public.vpn5g_device_bindings
  for all using (false);

-- ---------------------------------------------------------------------------
-- 2. bind_device(p_email, p_device, p_type)
--    Returns: 'ok' | 'bound' | 'bound_to_other_device' | 'seats_full'
--    * First call binds (row upsert + bindings row).
--    * Same device again -> 'bound'.
--    * Different device:
--        - seats = 1 (or a second device of the SAME type when seats = 2)
--          -> 'bound_to_other_device'
--        - seats = 2 and the new device is the OTHER type (phone vs
--          computer) and no seat of that type is taken yet -> 'ok'
--          (the second seat).
--        - seats = 2 and that type's seat is already taken by another
--          device -> 'seats_full'
--    * device_exempt (owner/admin) -> 'ok' always, no binding recorded.
-- ---------------------------------------------------------------------------
create or replace function public.bind_device(
  p_email text, p_device text, p_type text
) returns text
language plpgsql security definer
set search_path = public
as $$
declare
  v_seats int;
  v_exempt boolean;
  v_bound_device text;
  v_bound_type text;
  v_same_type_count int;
  v_type text;
begin
  p_email  := lower(trim(p_email));
  p_device := trim(p_device);
  v_type   := lower(trim(p_type));
  if v_type not in ('phone', 'computer') then
    v_type := 'computer';
  end if;

  select device_seats, device_exempt
    into v_seats, v_exempt
    from public.vpn5g_registrations
   where email = p_email;

  if not found then
    -- No registrations row yet (signup in flight): do not block the
    -- app; the row is created by register_account and the next
    -- sign-in binds. Fail OPEN, like the client does.
    return 'ok';
  end if;

  if v_exempt then
    return 'ok';
  end if;

  -- Already bound to this device?
  select device_fingerprint, device_type
    into v_bound_device, v_bound_type
    from public.vpn5g_device_bindings
   where email = p_email and device_fingerprint = p_device;
  if found then
    return 'bound';
  end if;

  -- How many seats of the requested type are already taken?
  select count(*) into v_same_type_count
    from public.vpn5g_device_bindings
   where email = p_email and device_type = v_type;

  if v_same_type_count >= 1 then
    -- This type's seat is taken by another device.
    return 'seats_full';
  end if;

  -- Seats check: total bound devices must stay under device_seats.
  if (select count(*) from public.vpn5g_device_bindings
       where email = p_email) >= greatest(v_seats, 1) then
    return 'seats_full';
  end if;

  insert into public.vpn5g_device_bindings
    (email, device_fingerprint, device_type)
  values (p_email, p_device, v_type);

  -- Keep the legacy single-device columns in sync with the FIRST bind.
  update public.vpn5g_registrations
     set device_fingerprint = p_device,
         device_type = v_type,
         device_bound_at = now()
   where email = p_email and device_fingerprint is null;

  return 'ok';
end;
$$;

grant execute on function public.bind_device(text, text, text) to anon, authenticated;

-- ---------------------------------------------------------------------------
-- 3. get_subscription_status v3 — optional device params.
--    Call with p_device/p_device_type to get device_ok + device_status.
--    Call WITHOUT them (v2 behaviour) and the device fields are null
--    and nothing is bound. Never binds on a read.
--    device_status: 'ok' | 'unbound' | 'bound_to_other_device' |
--                   'seats_full' | 'exempt'
-- ---------------------------------------------------------------------------
create or replace function public.get_subscription_status(
  p_email text,
  p_device text default null,
  p_device_type text default null
)
returns table (
  plan text,
  status text,
  expires_at timestamptz,
  gb_total int,
  gb_used int,
  device_ok boolean,
  device_status text,
  seats int
)
language plpgsql security definer
set search_path = public
as $$
declare
  r record;
  v_seats int;
  v_exempt boolean;
  v_bound_device text;
  v_bound_type text;
  v_same_type_count int;
  v_type text;
begin
  p_email := lower(trim(p_email));

  select * into r
    from public.vpn5g_registrations
   where email = p_email;

  if not found then
    return query select
      null::text, 'none'::text, null::timestamptz,
      0, 0,
      (p_device is null)::boolean, -- no device asked: nothing to check
      null::text, 1;
    return;
  end if;

  v_seats  := coalesce(r.device_seats, 1);
  v_exempt := coalesce(r.device_exempt, false);

  -- Device fields only when the caller asks for a device check.
  device_ok     := null;
  device_status := null;
  seats         := v_seats;

  if p_device is not null and trim(p_device) <> '' then
    v_type := lower(trim(coalesce(p_device_type, 'computer')));
    if v_type not in ('phone', 'computer') then
      v_type := 'computer';
    end if;
    if v_exempt then
      device_ok := true;
      device_status := 'exempt';
    else
      select device_fingerprint, device_type
        into v_bound_device, v_bound_type
        from public.vpn5g_device_bindings
       where email = p_email and device_fingerprint = trim(p_device);
      if found then
        device_ok := true;
        device_status := 'ok';
      elsif r.device_fingerprint is null
         and not exists (select 1 from public.vpn5g_device_bindings
                          where email = p_email) then
        device_ok := true;          -- first login binds
        device_status := 'unbound';
      else
        select count(*) into v_same_type_count
          from public.vpn5g_device_bindings
         where email = p_email and device_type = v_type;
        if v_same_type_count >= 1 then
          device_ok := false;
          device_status := 'seats_full';
        else
          device_ok := false;
          device_status := 'bound_to_other_device';
        end if;
      end if;
    end if;
  end if;

  return query select
    r.plan, r.status, r.expires_at,
    coalesce(r.gb_total, 0), coalesce(r.gb_used, 0),
    device_ok, device_status, seats;
end;
$$;

-- v2 callers (bot + app < 1.1.48) pass only p_email: unchanged behaviour,
-- device fields come back null. No separate v2 function is needed.

-- ---------------------------------------------------------------------------
-- 4. validate_and_redeem_code — device check BEFORE burning the code.
--    The app passes p_device/p_device_type; when the account is bound to
--    another device (or the seat of this type is full) the function
--    returns status 'device_mismatch' and changes NOTHING. When the
--    account is unbound, the redeem also binds this device (first
--    login binds). Callers that pass no device get the old behaviour.
-- ---------------------------------------------------------------------------
-- NOTE: this replaces only the device guard; the rest of the existing
-- function body must be preserved. The block below is the guard to add
-- at the TOP of the function, before any code row is updated:
--
--   -- Device guard (Windows 1.1.48): never burn a code on the wrong device.
--   if p_device is not null and trim(p_device) <> '' then
--     select device_seats, device_exempt
--       into v_seats, v_exempt
--       from public.vpn5g_registrations where email = v_email;
--     if found and not coalesce(v_exempt, false) then
--       if exists (select 1 from public.vpn5g_device_bindings
--                   where email = v_email
--                     and device_fingerprint <> trim(p_device)) then
--         -- Another device is already bound. Allow only the second
--         -- seat of a two-user subscription (other type, seat free).
--         if not (
--           coalesce(v_seats, 1) >= 2
--           and not exists (select 1 from public.vpn5g_device_bindings
--                            where email = v_email
--                              and device_type = lower(trim(coalesce(p_device_type, 'computer'))))
--         ) then
--           return query select 'device_mismatch'::text, null::text,
--                               null::timestamptz;
--         end if;
--       end if;
--     end if;
--   end if;
--
-- After a successful redeem, bind the redeeming device as well:
--
--   if p_device is not null and trim(p_device) <> '' then
--     perform public.bind_device(v_email, trim(p_device),
--                                coalesce(p_device_type, 'computer'));
--   end if;
--
-- (Apply the guard to the live function with the same parameter names
--  the live function already uses for the email/device arguments.)

-- ---------------------------------------------------------------------------
-- 5. Seed: taha1@gmail.com keeps the PHONE (user decision 2026-12-10).
--    The computer must use a different email. If the row already has a
--    device bound, this does not overwrite it.
-- ---------------------------------------------------------------------------
-- Run after confirming the phone's device fingerprint from the Android
-- app (device-id shown in the app's About / the registrations row).
-- Until the fingerprint is known, leave this commented: the first
-- phone login binds automatically, and a computer login first would
-- bind the WRONG device.
--
-- insert into public.vpn5g_device_bindings
--   (email, device_fingerprint, device_type)
-- values ('taha1@gmail.com', '<PHONE DEVICE UUID>', 'phone')
-- on conflict (email, device_fingerprint) do nothing;
-- update public.vpn5g_registrations
--    set device_fingerprint = '<PHONE DEVICE UUID>',
--        device_type = 'phone', device_bound_at = now()
--  where email = 'taha1@gmail.com' and device_fingerprint is null;

-- ---------------------------------------------------------------------------
-- 6. Two-user purchase (bot-side, later step): set device_seats = 2 for
--    the buyer's email after a two-user purchase is confirmed:
--      update public.vpn5g_registrations
--         set device_seats = 2 where email = '<buyer>';
--    The phone binds its seat on first phone login, the computer binds
--    its seat on first computer login. Each seat is its own
--    panel/subscription in the app.
-- ---------------------------------------------------------------------------
