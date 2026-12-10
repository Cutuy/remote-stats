using System.Runtime.InteropServices;

namespace RemoteStats;

/// Notification-area icon via Shell_NotifyIcon (WinUI 3 has no tray API).
/// The icon is drawn in-process as two bars (CPU, RAM) so the taskbar gives a
/// glanceable reading like the macOS menu bar labels. Messages arrive through a
/// subclass of the main window, so no extra thread or hidden window is needed.
public sealed partial class TrayIcon : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 1, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const int MenuFirst = 1;

    private readonly IntPtr hwnd;
    private readonly SubclassProc subclass;
    private readonly uint taskbarCreated;
    private IntPtr icon;
    private string tip = "Remote Stats";
    private bool added;

    public event Action? Activated;

    /// WM_SETTINGCHANGE "ImmersiveColorSet": the light/dark app mode may have changed.
    public event Action? ColorSetChanged;

    /// Context menu entries, built when the menu opens; a null action is a separator.
    public Func<IReadOnlyList<(string Text, Action? Run)>>? MenuItems { get; set; }

    public TrayIcon(IntPtr hwnd)
    {
        this.hwnd = hwnd;
        subclass = WndProc; // keep the delegate alive for the window's lifetime
        SetWindowSubclass(hwnd, subclass, 1, IntPtr.Zero);
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        icon = Draw(-1, -1, GetIconSize(), dim: false);
        Notify(NIM_ADD);
    }

    /// Negative values draw empty tracks (offline); dim draws grey bars (stale data).
    public void Update(double cpu, double ram, bool dim, string tooltip)
    {
        var next = Draw(cpu, ram, GetIconSize(), dim);
        var old = icon;
        icon = next;
        tip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        Notify(added ? NIM_MODIFY : NIM_ADD);
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    /// A 32x32 rendering for the window/taskbar icon.
    public static IntPtr CreateAppIcon() => Draw(62, 38, 32, dim: false);

    private int GetIconSize()
    {
        uint dpi = GetDpiForWindow(hwnd);
        return Math.Max(16, GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi == 0 ? 96 : dpi));
    }

    private void Notify(uint message)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = icon,
            szTip = tip,
        };
        bool ok = Shell_NotifyIconW(message, ref data);
        if (message == NIM_ADD) added = ok;
        if (message == NIM_DELETE) added = false;
    }

    private IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
    {
        if (msg == WM_APP_TRAY)
        {
            int ev = (int)(lParam.ToInt64() & 0xffff);
            if (ev == WM_LBUTTONUP) Activated?.Invoke();
            else if (ev is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu();
            return IntPtr.Zero;
        }
        if (msg == taskbarCreated && taskbarCreated != 0) { added = false; Notify(NIM_ADD); } // Explorer restarted
        if (msg == 0x001A /* WM_SETTINGCHANGE */ && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
            ColorSetChanged?.Invoke();
        return DefSubclassProc(h, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var items = MenuItems?.Invoke() ?? [];
        var menu = CreatePopupMenu();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Run is null) AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null);
            else AppendMenuW(menu, 0, MenuFirst + i, items[i].Text.Replace("&", "&&"));
        }
        GetCursorPos(out var pt);
        SetForegroundWindow(hwnd); // required so the menu closes when focus leaves
        int cmd = TrackPopupMenu(menu, 0x0100 /* TPM_RETURNCMD */ | 0x0002 /* TPM_RIGHTBUTTON */, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd >= MenuFirst && cmd - MenuFirst < items.Count) items[cmd - MenuFirst].Run?.Invoke();
    }

    /// Two rounded vertical bars on a transparent background: CPU (blue) and RAM (green),
    /// both grey when dim. Negative values draw empty tracks (not connected).
    private static IntPtr Draw(double cpu, double ram, int size, bool dim)
    {
        var pixels = new uint[size * size];
        int gap = Math.Max(1, size / 8), barW = (size - gap * 3) / 2, top = gap, bottom = size - gap;
        void Bar(int x0, double value, uint color)
        {
            int height = bottom - top;
            int fill = value < 0 ? 0 : (int)Math.Round(Math.Clamp(value, 0, 100) / 100 * height);
            if (value > 0 && fill == 0) fill = 1;
            for (int y = top; y < bottom; y++)
                for (int x = x0; x < x0 + barW; x++)
                {
                    bool corner = (y == top || y == bottom - 1) && (x == x0 || x == x0 + barW - 1);
                    if (corner) continue;
                    pixels[y * size + x] = y >= bottom - fill ? color : 0x66808080u; // track: translucent gray
                }
        }
        Bar(gap, cpu, dim ? 0xFF8A8A8Au : 0xFF3B82F6u);            // blue
        Bar(gap * 2 + barW, ram, dim ? 0xFF8A8A8Au : 0xFF22C55Eu); // green

        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = size, biHeight = -size,
            biPlanes = 1, biBitCount = 32, biCompression = 0,
        };
        var color = CreateDIBSection(IntPtr.Zero, ref header, 0, out var bits, IntPtr.Zero, 0);
        unsafe
        {
            fixed (uint* p = pixels) Buffer.MemoryCopy(p, (void*)bits, pixels.Length * 4L, pixels.Length * 4L);
        }
        var mask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        var info = new ICONINFO { fIcon = true, hbmColor = color, hbmMask = mask };
        var handle = CreateIconIndirect(ref info);
        DeleteObject(color); DeleteObject(mask);
        return handle;
    }

    public void Dispose()
    {
        Notify(NIM_DELETE);
        RemoveWindowSubclass(hwnd, subclass, 1);
        if (icon != IntPtr.Zero) { DestroyIcon(icon); icon = IntPtr.Zero; }
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize; public IntPtr hWnd; public uint uID; public uint uFlags; public uint uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState; public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter; public uint biClrUsed; public uint biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { [MarshalAs(UnmanagedType.Bool)] public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id, IntPtr data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, nint id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, IntPtr bits);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr obj);
}
