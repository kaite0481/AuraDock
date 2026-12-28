using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AuraDock.Services;

/// <summary>
/// 纯 Win32 Shell_NotifyIcon 托盘（不再依赖 WinForms）。
/// 自带隐藏窗口，监听 TaskbarCreated 以便 explorer 重启后自动重建图标。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int WM_TRAY = 0x8000 + 1;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const int NIM_ADD = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;
    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;

    private const string ClassName = "AuraDock.TrayHost.9F2A";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;
    private const uint IMAGE_ICON = 1;
    private const uint LR_DEFAULTCOLOR = 0x00000000;
    private const uint WM_SETICON = 0x0080;
    private static readonly IntPtr ICON_SMALL = IntPtr.Zero;
    private static readonly IntPtr ICON_BIG = new(1);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hinst, IntPtr lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static WndProcDelegate? _wndProc;

    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private readonly uint _taskbarCreated;
    private readonly Action _onActivate;
    private readonly Func<ContextMenu?> _menuFactory;
    private bool _added;
    private int _retryCount;
    private System.Windows.Threading.DispatcherTimer? _retryTimer;

    /// <summary>从当前可执行文件资源中提取与托盘完全同源的图标句柄（按系统 DPI 尺寸）。</summary>
    public static IntPtr LoadExeIcon(bool small)
    {
        IntPtr hMod = GetModuleHandle(null);
        int cx = GetSystemMetrics(small ? SM_CXSMICON : SM_CXICON);
        int cy = GetSystemMetrics(small ? SM_CYSMICON : SM_CYICON);
        if (cx <= 0) cx = small ? 16 : 32;
        if (cy <= 0) cy = small ? 16 : 32;

        // .NET 生成的 PE 主图标资源 ID 为 32512 (IDI_APPLICATION)
        IntPtr h = LoadImage(hMod, new IntPtr(32512), IMAGE_ICON, cx, cy, LR_DEFAULTCOLOR);
        if (h != IntPtr.Zero) return h;

        var large = new IntPtr[1];
        var sml = new IntPtr[1];
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe))
        {
            ExtractIconEx(exe, 0, large, sml, 1);
            if (small)
            {
                if (large[0] != IntPtr.Zero && sml[0] != IntPtr.Zero) DestroyIcon(large[0]);
                return sml[0] != IntPtr.Zero ? sml[0] : large[0];
            }
            if (sml[0] != IntPtr.Zero && large[0] != IntPtr.Zero) DestroyIcon(sml[0]);
            return large[0] != IntPtr.Zero ? large[0] : sml[0];
        }
        return IntPtr.Zero;
    }

    /// <summary>强制把窗口的 ICON_SMALL / ICON_BIG 同步为当前可执行文件内嵌主图标，彻底避免任务栏与托盘图标不一致。</summary>
    public static void SyncWindowIcons(Window window)
    {
        void ApplyIcons()
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(window);
            if (helper.Handle == IntPtr.Zero) return;
            IntPtr hSmall = LoadExeIcon(small: true);
            IntPtr hBig = LoadExeIcon(small: false);
            if (hSmall != IntPtr.Zero) SendMessage(helper.Handle, WM_SETICON, ICON_SMALL, hSmall);
            if (hBig != IntPtr.Zero) SendMessage(helper.Handle, WM_SETICON, ICON_BIG, hBig);
        }

        if (new System.Windows.Interop.WindowInteropHelper(window).Handle != IntPtr.Zero)
            ApplyIcons();
        else
            window.SourceInitialized += (_, _) => ApplyIcons();
    }

    public TrayIconService(Action onActivate, Func<ContextMenu?> menuFactory)
    {
        _onActivate = onActivate;
        _menuFactory = menuFactory;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        CreateHostWindow();
        AddIcon();
    }

    private void CreateHostWindow()
    {
        var hInstance = GetModuleHandle(null);
        _wndProc = WndProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = ClassName
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(0, ClassName, "AuraDock", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
    }

    private void AddIcon()
    {
        if (_hwnd == IntPtr.Zero) return;

        if (_hIcon == IntPtr.Zero)
            _hIcon = LoadExeIcon(small: true);

        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAY,
            hIcon = _hIcon,
            szTip = "AuraDock · 暖白陶瓷桌面美学"
        };

        _added = Shell_NotifyIcon(_added ? NIM_MODIFY : NIM_ADD, ref data);
        if (!_added && _retryCount < 5)
        {
            _retryCount++;
            _retryTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _retryTimer.Stop();
            _retryTimer.Tick -= OnRetryTick;
            _retryTimer.Tick += OnRetryTick;
            _retryTimer.Start();
        }
        else if (_added)
        {
            _retryCount = 0;
            _retryTimer?.Stop();
        }
    }

    private void OnRetryTick(object? sender, EventArgs e)
    {
        _retryTimer?.Stop();
        if (!_added) AddIcon();
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAY)
        {
            int evt = (int)(lParam.ToInt64() & 0xFFFF);
            if (evt is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _onActivate();
            }
            else if (evt is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowMenu();
            }
        }
        else if (msg == _taskbarCreated)
        {
            _added = false;
            AddIcon();
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = _menuFactory();
        if (menu == null) return;

        // 让菜单在点击别处时能正常关闭
        SetForegroundWindow(_hwnd);
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    public void Dispose()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
        if (_added)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);
}
