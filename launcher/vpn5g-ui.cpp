// vpn5g-ui.cpp — native window launcher for TAHA VPN 5G (Windows).
//
// The app itself (vpn5g.exe) is a local web server: it serves the embedded
// web UI on http://127.0.0.1:17890. This launcher gives it a real desktop
// window instead of a browser tab: it starts vpn5g.exe as a child process
// (with VPN5G_NO_BROWSER=1, so no browser ever opens), waits until the UI
// answers HTTP 200, then shows the UI inside a Microsoft Edge WebView2
// control in a normal resizable window.
//
// Build (CI, windows-latest):
//   nuget install Microsoft.Web.WebView2 -OutputDirectory packages
//   copy ..\icon.ico icon.ico
//   rc.exe /fo vpn5g-ui.res vpn5g-ui.rc
//   cl.exe /nologo /EHsc /O2 /DUNICODE /D_UNICODE /I <sdk>\include
//          vpn5g-ui.cpp vpn5g-ui.res
//          /link /SUBSYSTEM:WINDOWS /OUT:vpn5g-ui.exe
//          <sdk>\x64\WebView2LoaderStatic.lib user32.lib gdi32.lib
//          shell32.lib winhttp.lib
//
// WebView2 runtime: built into Windows 11 and shipped with Edge on
// Windows 10. If it is missing, the launcher shows a message box with the
// download link and exits WITHOUT starting the tunnel.

#define IDI_APPICON 101

#include <windows.h>
#include <shellapi.h>
#include <winhttp.h>
#include <wrl.h>
#include <WebView2.h>

#include <string>
#include <thread>

using namespace Microsoft::WRL;

namespace {

const wchar_t kUiHost[] = L"127.0.0.1";
constexpr INTERNET_PORT kUiPort = 17890;
const wchar_t kUiUrl[] = L"http://127.0.0.1:17890";
const wchar_t kWindowClass[] = L"TAHA_VPN5G_UI";
const wchar_t kWindowTitle[] = L"TAHA VPN 5G";
const wchar_t kLauncherMutex[] = L"TAHA VPN 5G UI Single Instance";
const wchar_t kWebView2Download[] =
    L"https://go.microsoft.com/fwlink/p/?LinkId=2124703";

HWND g_hwnd = nullptr;
HANDLE g_child = nullptr;
ComPtr<ICoreWebView2Controller> g_controller;
ComPtr<ICoreWebView2> g_webview;
bool g_quitting = false;

bool NoMsgBox() {
  wchar_t buf[8] = {};
  return GetEnvironmentVariableW(L"VPN5G_UI_NO_MSGBOX", buf, 8) > 0 &&
         wcscmp(buf, L"1") == 0;
}

int ShowInfoBox(const wchar_t* text) {
  if (NoMsgBox()) return 3;
  MessageBoxW(nullptr, text, kWindowTitle, MB_OK | MB_ICONINFORMATION);
  return 1;
}

std::wstring ExeDir() {
  wchar_t path[MAX_PATH] = {};
  GetModuleFileNameW(nullptr, path, MAX_PATH);
  std::wstring dir(path);
  size_t slash = dir.find_last_of(L"\\/");
  return slash == std::wstring::npos ? std::wstring() : dir.substr(0, slash);
}

std::wstring JoinPath(const std::wstring& dir, const std::wstring& file) {
  if (dir.empty()) return file;
  if (dir.back() == L'\\' || dir.back() == L'/') return dir + file;
  return dir + L"\\" + file;
}

// One HTTP round-trip to the local UI. Returns the status code, or 0.
DWORD HttpStatus(const wchar_t* method, const wchar_t* path, DWORD timeoutMs) {
  HINTERNET session = WinHttpOpen(L"TAHA VPN 5G UI/2.2.0",
                                  WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (!session) return 0;
  DWORD status = 0;
  HINTERNET conn = WinHttpConnect(session, kUiHost, kUiPort, 0);
  if (conn) {
    HINTERNET req = WinHttpOpenRequest(conn, method, path, nullptr,
                                       WINHTTP_NO_REFERER,
                                       WINHTTP_DEFAULT_ACCEPT_TYPES, 0);
    if (req) {
      WinHttpSetTimeouts(req, timeoutMs, timeoutMs, timeoutMs, timeoutMs);
      if (WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                             WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
          WinHttpReceiveResponse(req, nullptr)) {
        DWORD len = sizeof(status);
        WinHttpQueryHeaders(req,
                            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                            NULL, &status, &len,  // WINHTTP_NO_HEADER_NAME (NULL)
                            WINHTTP_NO_HEADER_INDEX);
      }
      WinHttpCloseHandle(req);
    }
    WinHttpCloseHandle(conn);
  }
  WinHttpCloseHandle(session);
  return status;
}

bool UiReady() { return HttpStatus(L"GET", L"/", 2000) == 200; }

void QuitChild() {
  // Ask the app to disconnect the tunnel and exit cleanly, then make
  // sure the child is gone (same semantics as the tray Quit).
  HttpStatus(L"POST", L"/api/quit", 2000);
  if (g_child) {
    if (WaitForSingleObject(g_child, 5000) == WAIT_TIMEOUT) {
      TerminateProcess(g_child, 0);
      WaitForSingleObject(g_child, 2000);
    }
    CloseHandle(g_child);
    g_child = nullptr;
  }
}

void WatchChildExit() {
  // If the child exits on its own (tray Quit, /api/quit from elsewhere),
  // close the window and exit with it.
  if (!g_child) return;
  WaitForSingleObject(g_child, INFINITE);
  if (g_hwnd && !g_quitting) {
    PostMessageW(g_hwnd, WM_CLOSE, 0, 0);
  }
}

bool IsLocalUiUrl(const wchar_t* uri) {
  const wchar_t prefix[] = L"http://127.0.0.1:17890";
  return wcsncmp(uri, prefix, wcslen(prefix)) == 0 &&
         (uri[wcslen(prefix)] == L'\0' || uri[wcslen(prefix)] == L'/' ||
          uri[wcslen(prefix)] == L'?' || uri[wcslen(prefix)] == L'#');
}

void ResizeWebView() {
  if (!g_controller || !g_hwnd) return;
  RECT bounds = {};
  GetClientRect(g_hwnd, &bounds);
  g_controller->put_Bounds(bounds);
}

void CreateWebView() {
  // User data folder: %LOCALAPPDATA%\TAHA VPN 5G\WebView2.
  wchar_t localAppData[MAX_PATH] = {};
  std::wstring userData;
  if (GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH) > 0) {
    userData = std::wstring(localAppData) + L"\\TAHA VPN 5G\\WebView2";
  }
  HRESULT hr = CreateCoreWebView2EnvironmentWithOptions(
      nullptr, userData.empty() ? nullptr : userData.c_str(), nullptr,
      Callback<ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
          [](HRESULT result, ICoreWebView2Environment* env) -> HRESULT {
            if (FAILED(result) || !env) {
              ShowInfoBox(
                  L"نمایش پنجره‌ی برنامه ممکن نشد. لطفاً برنامه را دوباره "
                  L"اجرا کنید.\n\nThe app window could not be created. "
                  L"Please run the app again.");
              PostQuitMessage(1);
              return S_OK;
            }
            env->CreateCoreWebView2Controller(
                g_hwnd,
                Callback<
                    ICoreWebView2CreateCoreWebView2ControllerCompletedHandler>(
                    [](HRESULT result,
                       ICoreWebView2Controller* controller) -> HRESULT {
                      if (FAILED(result) || !controller) {
                        ShowInfoBox(
                            L"نمایش پنجره‌ی برنامه ممکن نشد. لطفاً برنامه "
                            L"را دوباره اجرا کنید.\n\nThe app window could "
                            L"not be created. Please run the app again.");
                        PostQuitMessage(1);
                        return S_OK;
                      }
                      g_controller = controller;
                      controller->get_CoreWebView2(&g_webview);
                      if (g_webview) {
                        // External links (t.me, ads, buy pages) open in
                        // the system browser; local UI links stay here.
                        EventRegistrationToken token = {};
                        g_webview->add_NewWindowRequested(
                            Callback<ICoreWebView2NewWindowRequestedEventHandler>(
                                [](ICoreWebView2* sender,
                                   ICoreWebView2NewWindowRequestedEventArgs*
                                       args) -> HRESULT {
                                  LPWSTR uri = nullptr;
                                  if (SUCCEEDED(args->get_Uri(&uri)) && uri) {
                                    if (IsLocalUiUrl(uri)) {
                                      args->put_NewWindow(sender);
                                    } else {
                                      ShellExecuteW(nullptr, L"open", uri,
                                                    nullptr, nullptr,
                                                    SW_SHOWNORMAL);
                                    }
                                    CoTaskMemFree(uri);
                                  }
                                  args->put_Handled(TRUE);
                                  return S_OK;
                                })
                                .Get(),
                            &token);
                        g_webview->Navigate(kUiUrl);
                      }
                      ResizeWebView();
                      return S_OK;
                    })
                    .Get());
            return S_OK;
          })
          .Get());
  if (FAILED(hr)) {
    ShowInfoBox(L"نمایش پنجره‌ی برنامه ممکن نشد. لطفاً برنامه را دوباره "
                L"اجرا کنید.\n\nThe app window could not be created. "
                L"Please run the app again.");
    PostQuitMessage(1);
  }
}

LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
  switch (msg) {
    case WM_SIZE:
      ResizeWebView();
      return 0;
    case WM_GETMINMAXINFO: {
      MINMAXINFO* info = reinterpret_cast<MINMAXINFO*>(lParam);
      info->ptMinTrackSize.x = 640;
      info->ptMinTrackSize.y = 480;
      return 0;
    }
    case WM_CLOSE: {
      if (g_quitting) return 0;
      g_quitting = true;
      QuitChild();
      DestroyWindow(hwnd);
      return 0;
    }
    case WM_DESTROY:
      PostQuitMessage(0);
      return 0;
    default:
      return DefWindowProcW(hwnd, msg, wParam, lParam);
  }
}

bool BringExistingToFront() {
  HWND existing = FindWindowW(kWindowClass, nullptr);
  if (!existing) return false;
  ShowWindow(existing, SW_RESTORE);
  SetForegroundWindow(existing);
  return true;
}

}  // namespace

int WINAPI wWinMain(HINSTANCE hInstance, HINSTANCE /*hPrevInstance*/,
                    PWSTR /*pCmdLine*/, int nCmdShow) {
  // Second launch: bring the existing window to front, never start a
  // second tunnel.
  HANDLE mutex = CreateMutexW(nullptr, FALSE, kLauncherMutex);
  if (GetLastError() == ERROR_ALREADY_EXISTS) {
    BringExistingToFront();
    if (mutex) CloseHandle(mutex);
    return 0;
  }

  // WebView2 runtime present? Without it the window cannot be created;
  // tell the user where to get it and exit without starting the tunnel.
  HMODULE loader = LoadLibraryW(L"WebView2Loader.dll");
  if (!loader) {
    std::wstring text =
        L"برای اجرای VPN 5G به Microsoft Edge WebView2 Runtime نیاز است.\n\n"
        L"لطفاً آن را از این نشانی دانلود و نصب کنید:\n";
    text += kWebView2Download;
    text += L"\n\nVPN 5G needs the Microsoft Edge WebView2 Runtime.\n\n"
            L"Please download and install it from:\n";
    text += kWebView2Download;
    return ShowInfoBox(text.c_str());
  }

  std::wstring dir = ExeDir();
  std::wstring childPath = JoinPath(dir, L"vpn5g.exe");
  if (GetFileAttributesW(childPath.c_str()) == INVALID_FILE_ATTRIBUTES) {
    return ShowInfoBox(L"فایل vpn5g.exe کنار برنامه پیدا نشد. لطفاً برنامه "
                       L"را دوباره نصب کنید.\n\nvpn5g.exe was not found "
                       L"next to the launcher. Please reinstall the app.");
  }

  // Start the app as a child, with the browser suppressed.
  SetEnvironmentVariableW(L"VPN5G_NO_BROWSER", L"1");
  STARTUPINFOW si = {};
  si.cb = sizeof(si);
  PROCESS_INFORMATION pi = {};
  if (!CreateProcessW(childPath.c_str(), nullptr, nullptr, nullptr, FALSE, 0,
                      nullptr, dir.empty() ? nullptr : dir.c_str(), &si,
                      &pi)) {
    return ShowInfoBox(L"راه‌اندازی برنامه ممکن نشد. لطفاً دوباره تلاش "
                       L"کنید.\n\nThe app could not be started. Please "
                       L"try again.");
  }
  CloseHandle(pi.hThread);
  g_child = pi.hProcess;

  // Wait until the UI answers (bounded ~30 s). If the child dies, the
  // tunnel is gone — report and exit instead of showing an empty window.
  bool ready = false;
  for (int i = 0; i < 30; i++) {
    if (WaitForSingleObject(g_child, 0) == WAIT_OBJECT_0) break;
    if (UiReady()) {
      ready = true;
      break;
    }
    Sleep(1000);
  }
  if (!ready) {
    QuitChild();
    return ShowInfoBox(L"برنامه نتوانست سرور محلی را راه‌اندازی کند. لطفاً "
                       L"دوباره تلاش کنید.\n\nThe app could not start its "
                       L"local server. Please try again.");
  }

  HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
  if (FAILED(hr)) {
    QuitChild();
    return 1;
  }
  SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

  HICON icon = LoadIconW(hInstance, MAKEINTRESOURCEW(IDI_APPICON));
  if (!icon) icon = LoadIconW(nullptr, IDI_APPLICATION);

  WNDCLASSEXW wc = {};
  wc.cbSize = sizeof(wc);
  wc.style = CS_HREDRAW | CS_VREDRAW;
  wc.lpfnWndProc = WndProc;
  wc.hInstance = hInstance;
  wc.hIcon = icon;
  wc.hIconSm = icon;
  wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
  wc.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);
  wc.lpszClassName = kWindowClass;
  if (!RegisterClassExW(&wc)) {
    QuitChild();
    CoUninitialize();
    return 1;
  }

  g_hwnd = CreateWindowExW(0, kWindowClass, kWindowTitle,
                           WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN, CW_USEDEFAULT,
                           CW_USEDEFAULT, 1100, 750, nullptr, nullptr,
                           hInstance, nullptr);
  if (!g_hwnd) {
    QuitChild();
    CoUninitialize();
    return 1;
  }

  std::thread(WatchChildExit).detach();

  ShowWindow(g_hwnd, nCmdShow);
  UpdateWindow(g_hwnd);
  CreateWebView();

  MSG msg = {};
  while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
    TranslateMessage(&msg);
    DispatchMessageW(&msg);
  }
  int exitCode = static_cast<int>(msg.wParam);

  g_webview.Reset();
  g_controller.Reset();
  if (g_child) {
    // The window closed without the child being quit (e.g. the window
    // was destroyed directly): make sure no tunnel survives.
    QuitChild();
  }
  CoUninitialize();
  if (mutex) CloseHandle(mutex);
  return exitCode;
}
