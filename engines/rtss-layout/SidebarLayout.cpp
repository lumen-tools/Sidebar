// SidebarLayout.dll: a small client plugin for Sidebar's own copy of RTSS (RivaTuner Statistics Server).
//
// RTSS's Overlay editor reads its layout when RTSS starts, but it also takes a "Load" message for another one while it
// runs (PostOverlayMessage, which RTSS's own HotkeyHandler plugin uses for its hotkeys). That function can only be
// called inside RTSS. This plugin makes it reachable for Sidebar: it opens a hidden window, and the path of a layout
// sent there with WM_COPYDATA is passed on. It does nothing else and is never loaded into a game.
//
// RTSS.exe is a 32-bit program, so this is built for x86.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

static const wchar_t* const windowClass = L"SidebarLayoutWnd"; // the same name in RtssEngine.cs
static const ULONG_PTR loadLayout = 0x53424C31;                // "SBL1"
static HWND window = nullptr;

// Answers: 1 passed on, 2 the Overlay editor is not loaded, 3 it does not know the function, 0 not understood.
static LRESULT load (const COPYDATASTRUCT* data)
{
    wchar_t path[MAX_PATH] {};
    if (data == nullptr || data->dwData != loadLayout || data->lpData == nullptr
        || data->cbData < sizeof (wchar_t) || data->cbData > sizeof (path) - sizeof (wchar_t))
        return 0;
    CopyMemory (path, data->lpData, data->cbData);
    const DWORD attributes = GetFileAttributesW (path);
    if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
        return 0;

    char ansi[MAX_PATH * 2] {};
    BOOL replaced = FALSE;
    if (WideCharToMultiByte (CP_ACP, 0, path, -1, ansi, sizeof (ansi) - 1, nullptr, &replaced) == 0 || replaced)
        return 0;

    const HMODULE editor = GetModuleHandleW (L"OverlayEditor.dll");
    if (editor == nullptr)
        return 2;
    using PostOverlayMessage = void (__cdecl*) (const char* message, const char* layer, const char* params);
    const auto post = reinterpret_cast<PostOverlayMessage> (reinterpret_cast<void*> (GetProcAddress (editor, "PostOverlayMessage")));
    if (post == nullptr)
        return 3;
    post ("Load", "", ansi);
    return 1;
}

static LRESULT CALLBACK windowProc (HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam)
{
    if (message == WM_COPYDATA)
        return load (reinterpret_cast<const COPYDATASTRUCT*> (lParam));
    return DefWindowProcW (hwnd, message, wParam, lParam);
}

static HINSTANCE module = nullptr;

BOOL APIENTRY DllMain (HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
        module = instance;
    return TRUE;
}

// The functions RTSS calls in a client plugin.
extern "C" __declspec(dllexport) BOOL Start()
{
    if (window != nullptr && IsWindow (window))
        return TRUE;
    WNDCLASSW wc {};
    wc.lpfnWndProc = windowProc;
    wc.hInstance = module;
    wc.lpszClassName = windowClass;
    RegisterClassW (&wc); // fails harmlessly if it is there already
    window = CreateWindowExW (0, windowClass, L"", WS_POPUP, 0, 0, 0, 0, HWND_MESSAGE, nullptr, module, nullptr);
    return TRUE;
}

extern "C" __declspec(dllexport) void Stop()
{
    if (window != nullptr)
        DestroyWindow (window);
    window = nullptr;
    UnregisterClassW (windowClass, module);
}

// There is nothing to set up.
extern "C" __declspec(dllexport) BOOL Setup (HWND)
{
    return FALSE;
}
