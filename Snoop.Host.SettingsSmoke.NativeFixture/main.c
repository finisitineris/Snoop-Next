#include <windows.h>
#include <wchar.h>

static int open_windows;

enum
{
    invoke_id = 100,
    edit_id = 101,
    toggle_id = 102,
    count_id = 103
};

static LRESULT CALLBACK window_proc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == WM_COMMAND && LOWORD(wparam) == invoke_id && HIWORD(wparam) == BN_CLICKED)
    {
        LONG_PTR count = GetWindowLongPtrW(window, GWLP_USERDATA) + 1;
        wchar_t text[32];
        SetWindowLongPtrW(window, GWLP_USERDATA, count);
        swprintf_s(text, _countof(text), L"Invocations: %lld", (long long)count);
        SetWindowTextW(GetDlgItem(window, count_id), text);
        return 0;
    }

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
                                left, 120, 420, 235, NULL, NULL, instance, NULL);
    if (!window)
    {
        return NULL;
    }

    ++open_windows;
    if (!CreateWindowW(L"BUTTON", button, WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                       20, 15, 260, 30, window, (HMENU)(INT_PTR)invoke_id, instance, NULL)
        || !CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"Initial value", WS_CHILD | WS_VISIBLE | WS_TABSTOP,
                            20, 55, 260, 26, window, (HMENU)(INT_PTR)edit_id, instance, NULL)
        || !CreateWindowW(L"BUTTON", L"Native test toggle", WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX,
                          20, 90, 260, 26, window, (HMENU)(INT_PTR)toggle_id, instance, NULL)
        || !CreateWindowW(L"STATIC", L"Invocations: 0", WS_CHILD | WS_VISIBLE,
                          20, 130, 260, 26, window, (HMENU)(INT_PTR)count_id, instance, NULL))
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
