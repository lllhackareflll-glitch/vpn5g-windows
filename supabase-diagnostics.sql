-- VPN5G Windows 1.1.50 — automatic diagnostics table. Run in the
-- Supabase SQL editor (project atvcpfnnmwguhjvhbbfj), logged in as the
-- dashboard owner.
--
-- REQUIRED before diagnostics uploads land: until this file has been
-- run, the engine's POST to /rest/v1/diagnostics fails with 404/403 and
-- is only logged (the app works exactly the same — diagnostics are
-- best-effort). After running it, rows appear automatically whenever a
-- Windows install has an empty server list 30 s after start.
--
-- Privacy: the payload carries counts and the refresh error only — no
-- server URIs (they contain passwords), no tokens, no emails. The
-- device_id is the app's own per-install UUID (same value the app
-- already sends with login/subscription/redeem). Log lines are filtered
-- client-side: any line containing "://" or a secret word is dropped
-- before sending (see diagnostics.go).
--
-- Policy: anon may INSERT only (the app uses the public anon key).
-- Nobody may SELECT/UPDATE/DELETE through the API — read rows in the
-- Supabase dashboard (Table Editor / SQL editor) as the owner.

create table if not exists public.diagnostics (
  id             bigint generated always as identity primary key,
  created_at     timestamptz not null default now(),
  app            text not null default 'vpn5g-windows',
  engine_version text,
  ui_version     text,
  device_id      text,
  reason         text,
  servers_count  int not null default 0,
  fetched        int not null default 0,
  published      int not null default 0,
  refresh_error  text,
  uptime_seconds bigint not null default 0,
  platform       text,
  log_tail       jsonb not null default '[]'::jsonb
);

alter table public.diagnostics enable row level security;

-- Anon (the Windows app, public anon key): INSERT only.
drop policy if exists "diagnostics anon insert" on public.diagnostics;
create policy "diagnostics anon insert" on public.diagnostics
  for insert to anon with check (true);

-- No anon read/update/delete through the API.
drop policy if exists "diagnostics no anon read" on public.diagnostics;
create policy "diagnostics no anon read" on public.diagnostics
  for select to anon using (false);

drop policy if exists "diagnostics no anon write" on public.diagnostics;
create policy "diagnostics no anon write" on public.diagnostics
  for update to anon using (false);

drop policy if exists "diagnostics no anon delete" on public.diagnostics;
create policy "diagnostics no anon delete" on public.diagnostics
  for delete to anon using (false);
