using System.Runtime.InteropServices;
using LanBridge.Protocol;

namespace LanBridge.Desktop;

internal sealed class Tray : IDisposable
{
    private const uint Callback = 0x8011;
    private static readonly uint RestoreMessage = RegisterWindowMessage("LanBridge.ShowDesktop.1");
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly IntPtr hwnd;
    private readonly Action show;
    private readonly Func<Task> disconnect;
    private readonly Action quit;
    private readonly SubclassProcedure procedure;
    private readonly IntPtr icon;
    private bool active;
    private string tooltip;
    private readonly Func<string, string, string> translate;
    public bool Available { get; private set; }

    public Tray(IntPtr hwnd, Action show, Func<Task> disconnect, Action quit, Func<string, string, string> translate)
    {
        this.hwnd = hwnd;
        this.show = show;
        this.disconnect = disconnect;
        this.quit = quit;
        this.translate = translate;
        tooltip = translate("现场互联 · 未连接", "LanBridge · Disconnected");
        procedure = WindowProcedure;
        icon = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", "LanBridge.ico"), 1, 0, 0, 0x0010 | 0x0040);
        SetWindowSubclass(hwnd, procedure, 1, 0);
        AddIcon();
    }

    public static void ShowExistingWindow() => PostMessage(new IntPtr(0xffff), RestoreMessage, 0, 0);

    public void Update(string? siteName, bool connected)
    {
        active = siteName is not null;
        var text = siteName is null
            ? translate("现场互联 · 未连接", "LanBridge · Disconnected")
            : translate($"现场互联 · {(connected ? "已接入" : "正在连接")} {siteName}",
                $"LanBridge · {(connected ? "Connected to" : "Connecting to")} {siteName}");
        if (text == tooltip)
            return;
        tooltip = text;
        var data = Data();
        ShellNotify(1, ref data);
    }

    private void AddIcon()
    {
        var data = Data();
        Available = icon != IntPtr.Zero && ShellNotify(0, ref data);
        if (Available)
        {
            data.Version = 4;
            ShellNotify(4, ref data);
        }
    }

    private IntPtr WindowProcedure(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == RestoreMessage)
            show();
        else if (message == taskbarCreated)
            AddIcon();
        else if (message == Callback)
        {
            switch (lParam.ToInt64() & 0xffff)
            {
                case 0x400:
                case 0x401:
                case 0x203:
                    show();
                    break;
                case 0x7b:
                    ShowMenu();
                    break;
            }
            return IntPtr.Zero;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private async void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;
        uint choice;
        try
        {
            AppendMenu(menu, 0, 1, translate("打开现场互联", "Open LanBridge"));
            AppendMenu(menu, active ? 0u : 1u, 2, translate("断开现场", "Disconnect"));
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 3, translate("退出", "Quit"));
            GetCursorPos(out var point);
            SetForegroundWindow(hwnd);
            choice = TrackPopupMenu(menu, 0x100 | 0x02, point.X, point.Y, 0, hwnd, IntPtr.Zero);
            PostMessage(hwnd, 0, 0, 0);
        }
        finally { DestroyMenu(menu); }
        if (choice == 1) show();
        if (choice == 2) await disconnect();
        if (choice == 3) quit();
    }

    private TrayData Data() => new()
    {
        Size = (uint)Marshal.SizeOf<TrayData>(), Window = hwnd, Id = 1,
        Flags = 0x87, Callback = Callback, Icon = icon, Tip = tooltip, Info = "", InfoTitle = ""
    };

    public void Dispose()
    {
        var data = Data();
        ShellNotify(2, ref data);
        RemoveWindowSubclass(hwnd, procedure, 1);
        if (icon != IntPtr.Zero)
            DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrayData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProcedure(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("shell32", EntryPoint = "Shell_NotifyIconW")] private static extern bool ShellNotify(uint message, ref TrayData data);
    [DllImport("comctl32")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProcedure procedure, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? label);
    [DllImport("user32")] private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
}

