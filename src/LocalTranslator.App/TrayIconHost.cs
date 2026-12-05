using System.Runtime.InteropServices;

namespace LocalTranslator.App;

internal sealed class TrayIconHost : IDisposable
{
    private const uint WmApp = 0x8000, WmTray = WmApp + 7, WmRButtonUp = 0x0205, WmLButtonDblClk = 0x0203, WmCommand = 0x0111;
    private const uint NimAdd = 0, NimDelete = 2, NifMessage = 1, NifIcon = 2, NifTip = 4, MfString = 0, TpmRightButton = 2, TpmReturnCommand = 0x100;
    private const int OpenId = 1001, ToggleId = 1002, ExitId = 1003;
    private readonly WndProc _wndProc;
    private readonly string _className = "LocalTranslator.Tray." + Guid.NewGuid().ToString("N");
    private readonly Action _open, _toggle, _exit;
    private readonly IntPtr _mainWindow;
    private IntPtr _hwnd;
    public string ToggleText { get; set; } = "Start service";
    public string ExitText { get; set; } = "Exit";
    public string OpenText { get; set; } = "Open translation window";
    public string Tooltip { get; set; } = "Local Translator";

    public TrayIconHost(IntPtr mainWindow, Action open, Action toggle, Action exit)
    {
        _mainWindow = mainWindow; _open = open; _toggle = toggle; _exit = exit; _wndProc = WindowProc;
        var instance = GetModuleHandle(null);
        var wc = new WndClassEx { Size = (uint)Marshal.SizeOf<WndClassEx>(), Procedure = Marshal.GetFunctionPointerForDelegate(_wndProc), Instance = instance, ClassName = _className };
        if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException(Localization.Load("en")["trayRegisterFailed"]);
        _hwnd = CreateWindowEx(0, _className, "Local Translator Tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException(Localization.Load("en")["trayCreateFailed"]);
        var data = CreateIconData();
        if (!Shell_NotifyIcon(NimAdd, ref data)) throw new InvalidOperationException(Localization.Load("en")["trayAddFailed"]);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmTray)
        {
            var evt = unchecked((uint)lParam.ToInt64());
            if (evt == WmLButtonDblClk) _open();
            else if (evt == WmRButtonUp) ShowMenu();
            return IntPtr.Zero;
        }
        if (message == WmCommand)
        {
            switch (wParam.ToInt32() & 0xffff) { case OpenId: _open(); break; case ToggleId: _toggle(); break; case ExitId: _exit(); break; }
            return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, MfString, OpenId, OpenText);
        AppendMenu(menu, MfString, ToggleId, ToggleText);
        AppendMenu(menu, MfString, ExitId, ExitText);
        GetCursorPos(out var point);
        // Keep a visible-window menu attached to the foreground app; use the hidden helper while the main window is hidden/minimized.
        var owner = IsWindowVisible(_mainWindow) && !IsIconic(_mainWindow) ? _mainWindow : _hwnd;
        SetForegroundWindow(owner);
        var selected = TrackPopupMenu(menu, TpmRightButton | TpmReturnCommand, point.X, point.Y, 0, owner, IntPtr.Zero);
        if (selected != 0) PostMessage(_hwnd, WmCommand, new IntPtr(selected), IntPtr.Zero);
        DestroyMenu(menu);
    }

    private NOTIFYICONDATA CreateIconData() => new()
    {
        Size = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), Window = _hwnd, Id = 1,
        Flags = NifMessage | NifIcon | NifTip, CallbackMessage = WmTray,
        Icon = LoadIcon(IntPtr.Zero, new IntPtr(32512)), Tip = Tooltip
    };

    public void RefreshTooltip()
    {
        if (_hwnd == IntPtr.Zero) return;
        var data = CreateIconData(); Shell_NotifyIcon(1, ref data);
    }

    public void Dispose()
    {
        if (_hwnd == IntPtr.Zero) return;
        var data = CreateIconData(); Shell_NotifyIcon(NimDelete, ref data); DestroyWindow(_hwnd); _hwnd = IntPtr.Zero;
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WndClassEx { public uint Size, Style; public IntPtr Procedure; public int ClassExtra, WindowExtra; public IntPtr Instance, Icon, Cursor, Background; [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName; [MarshalAs(UnmanagedType.LPWStr)] public string ClassName; public IntPtr SmallIcon; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct NOTIFYICONDATA { public uint Size; public IntPtr Window; public uint Id, Flags, CallbackMessage; public IntPtr Icon; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Tip; public uint State, StateMask; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string Info; public uint Version; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string InfoTitle; public uint InfoFlags; public Guid ItemGuid; public IntPtr BalloonIcon; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern ushort RegisterClassEx(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll", EntryPoint="DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("shell32.dll", EntryPoint="Shell_NotifyIconW", CharSet=CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, int id, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
