#include <windows.h>
#include <wchar.h>

static int open_windows;

static LRESULT CALLBACK window_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == WM_DESTROY)
    {
        if (--open_windows == 0)
        {
            PostQuitMessage(0);
        }
        return 0;
    }

    return DefWindowProcW(window, message, wparam, lparam);
}

static HWND create_fixture_window(HINSTANCE instance, const wchar_t *title, const wchar_t *button, int left)
{
    HWND window = CreateWindowW(L"SnoopUiaNativeFixture", title, WS_OVERLAPPEDWINDOW,
                                left, 120, 420, 180, NULL, NULL, instance, NULL);
    if (!window)
    {
        return NULL;
    }

    ++open_windows;
    if (!CreateWindowW(L"BUTTON", button, WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                       20, 20, 260, 45, window, (HMENU)(INT_PTR)100, instance, NULL))
    {
        DestroyWindow(window);
        return NULL;
    }

    ShowWindow(window, SW_SHOWNOACTIVATE);
    return window;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc != 3)
    {
        return 2;
    }

    HINSTANCE instance = GetModuleHandleW(NULL);
    WNDCLASSW info = { 0 };
    info.lpfnWndProc = window_proc;
    info.hInstance = instance;
    info.hCursor = LoadCursorW(NULL, IDC_ARROW);
    info.hbrBackground = (HBRUSH)(INT_PTR)(COLOR_WINDOW + 1);
    info.lpszClassName = L"SnoopUiaNativeFixture";
    if (!RegisterClassW(&info)
        || !create_fixture_window(instance, argv[1], L"Native first window button", 100)
        || !create_fixture_window(instance, argv[2], L"Native second window button", 560))
    {
        return 1;
    }

    MSG message;
    BOOL available;
    while ((available = GetMessageW(&message, NULL, 0, 0)) > 0)
    {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }

    return available == 0 ? 0 : 1;
}
