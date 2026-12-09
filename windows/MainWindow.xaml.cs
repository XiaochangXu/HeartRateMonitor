using System.ComponentModel;
using System.Runtime.InteropServices;
using HeartRate.Helpers;
using HeartRate.Models;
using HeartRate.Services;
using HeartRate.Windows;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using WinRT.Interop;

namespace HeartRate;

public sealed partial class MainWindow : Window
{
    private readonly FrameworkElement _rootElement;
    private readonly DispatcherQueue _uiDispatcher;
    private FloatWindow? _floatWindow;
    private StatsChartWindow? _statsChartWindow;

    // ── 全局热键（SetWindowSubclass 拦截 WM_HOTKEY + RegisterHotKey）─────
    private const uint WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 1;
    private static readonly SUBCLASSPROC _subclassProc = SubclassProc;
    private string? _registeredHotKey;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    /// <summary>取指定屏幕坐标所在显示器的有效 DPI 缩放系数（失败返回 0）。</summary>
    private static float GetDpiForPoint(int x, int y)
    {
        try
        {
            var hmon = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            if (hmon == IntPtr.Zero) return 0f;
            if (GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint dx, out _) != 0) return 0f;
            return dx / 96f;
        }
        catch { return 0f; }
    }

    // ── 隐藏到托盘 ───────────────────────────────────────────────────────
    private const uint WM_APP_TRAY = 0x8000 + 1; // 与 TrayIconService.WM_APP_TRAY 保持一致
    private bool _exitRequested; // 托盘菜单"退出"置位：Close() 时走真正退出而非隐藏

    // ── 最小窗口尺寸（物理像素，RestoreWindowBounds 中按 DPI 计算）──────────
    private const uint WM_GETMINMAXINFO = 0x0024;
    private static int _minTrackWidth;
    private static int _minTrackHeight;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    private delegate IntPtr SUBCLASSPROC(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
                                         UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SUBCLASSPROC pfnSubclass,
                                                  UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SUBCLASSPROC pfnSubclass,
                                                     UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        // Build services before InitializeComponent so ViewModel is ready for x:Bind
        var heartRateService = new HeartRateService();
        ViewModel = new MainViewModel(heartRateService);

        InitializeComponent();

        Title = L.MainWindow_Title;
        ToolTipService.SetToolTip(DockButton, L.MainWindow_ToggleFloat);

        _rootElement = (FrameworkElement)Content;
        ThemeHelper.RootElement = _rootElement;
        ThemeHelper.MainWindow = this;
        ThemeHelper.ApplyBackdrop(SettingsService.Current.BackdropMode);
        // 按设置应用主题（默认 Light）。RootElement 已就绪，ApplyTheme 内部会广播 ThemeChanged
        // 供后续可能打开的悬浮窗等子窗口同步主题。
        ThemeHelper.ApplyTheme(SettingsService.Current.ThemeMode);
        _rootElement.ActualThemeChanged += OnRootElementActualThemeChanged;

        // 捕获 UI 线程 DispatcherQueue：配对请求从 Kestrel 工作线程到达，
        // 需切回 UI 线程才能访问 XamlRoot / 显示 ContentDialog（否则 RPC_E_WRONG_THREAD 0x8001010E）。
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();

        // 局域网传输配对弹窗：立即注入 handler（不依赖 Loaded 事件）。
        InjectLanApprovalHandler();
        // 蓝牙冲突提示弹窗（局域网已连接时阻止蓝牙连接）。
        InjectBluetoothBlockedHandler();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        UpdateCaptionButtonColors();
        // 显式固定窗口圆角为 8px（不随系统策略变化）
        ApplyWindowCornerPreference();

        // 任务栏/窗口图标：显式使用 favicon.ico（unpackaged 下 exe 图标资源
        // 不一定被任务栏拾取，SetIcon 保证标题栏与任务栏图标一致）
        var iconPath = Path.Combine(AppContext.BaseDirectory, "winico", "favicon.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);

        RestoreWindowBounds();

        ViewModel.HeartRate.FloatWindowVisibilityRequested += OnFloatWindowVisibilityRequested;
        ViewModel.HeartRate.PropertyChanged += OnHeartRatePropertyChanged;

        // 心率折线图悬浮窗：显示/隐藏请求 + 实时采样推送
        ViewModel.Stats.StatsFloatVisibilityRequested += OnStatsFloatVisibilityRequested;
        ViewModel.Stats.LiveSampleAdded += OnStatsLiveSampleAdded;
        ViewModel.Stats.IsStatsFloatVisible = SettingsService.Current.StatsFloatEnabled;
        // 设置页直接改 StatsFloatEnabled 时同步显示/隐藏悬浮窗
        SettingsService.Current.PropertyChanged += OnFloatSettingsPropertyChanged;

        NavView.SelectedItem = NavView.MenuItems[0];

        Closed += OnClosed;
        // 拦截用户关闭（×/Alt+F4）："隐藏到托盘"开启时取消关闭并隐藏窗口。
        // 仅用户触发的关闭会走 Closing；托盘"退出"走 Window.Close() 不触发，可正常退出。
        AppWindow.Closing += OnAppWindowClosing;

        SetupHotKey();
        // 隐藏到托盘：按当前设置创建托盘图标，并随设置变更同步
        SyncTrayIcon();
        SettingsService.Changed += OnSettingsChangedForTray;

        // 托盘右键菜单「开始/结束记录」：与主界面"心率统计"页共用同一条命令，
        // 回调来自窗口子类化过程（UI 线程），可直接执行命令。
        TrayIconService.OnToggleRecording = () => ViewModel.Stats.ToggleRecordingCommand.Execute(null);
        TrayIconService.RecordingMenuTextProvider = () => ViewModel.Stats.TrayRecordingMenuText;

        // 启动后自动开始持续扫描：发现设备→显示提示→点击连接后停止
        ViewModel.DeviceList.AutoStartScan();
    }

    private void InjectLanApprovalHandler()
    {
        // 配对请求从 Kestrel 工作线程到达，必须切到 UI 线程才能访问 XamlRoot / 显示 ContentDialog。
        // 用 TaskCompletionSource 把 UI 线程的弹窗结果回传给 HTTP 线程 await。
        ViewModel.LanTransfer.SetApprovalHandler(req =>
        {
            var tcs = new TaskCompletionSource<bool>();
            bool enqueued = _uiDispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                try
                {
                    var root = _rootElement.XamlRoot;
                    if (root is null) { tcs.SetResult(false); return; }

                    var body = Loc.Format("Lan_PairBody", req.DeviceName, req.Platform);
                    var dlg = new ContentDialog
                    {
                        Title = L.Lan_PairTitle,
                        Content = body,
                        PrimaryButtonText = L.Lan_PairApprove,
                        CloseButtonText = L.Lan_PairReject,
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = root,
                    };
                    var op = dlg.ShowAsync();
                    op.Completed = (info, status) =>
                    {
                        tcs.SetResult(status == AsyncStatus.Completed
                                      && info.GetResults() == ContentDialogResult.Primary);
                    };
                }
                catch
                {
                    tcs.SetResult(false);
                }
            });
            if (!enqueued)
            {
                tcs.SetResult(false);
            }
            return tcs.Task;
        });
    }

    /// <summary>注入蓝牙冲突提示弹窗：局域网已连接时点击「连接」弹出提示。</summary>
    private void InjectBluetoothBlockedHandler()
    {
        // ToggleConnect 由按钮点击触发，通常在 UI 线程；保持与配对弹窗一致的派发模式。
        ViewModel.HeartRate.ShowDialogRequested = (title, body) =>
        {
            var tcs = new TaskCompletionSource<bool>();
            bool enqueued = _uiDispatcher.TryEnqueue(() =>
            {
                try
                {
                    var root = _rootElement.XamlRoot;
                    if (root is null) { tcs.SetResult(false); return; }

                    var dlg = new ContentDialog
                    {
                        Title = title,
                        Content = body,
                        PrimaryButtonText = L.Dialog_Ok,
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = root,
                    };
                    _ = dlg.ShowAsync();
                    tcs.SetResult(true);
                }
                catch
                {
                    tcs.SetResult(false);
                }
            });
            if (!enqueued)
            {
                tcs.SetResult(false);
            }
            return tcs.Task;
        };
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        HomeContent.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        AppSettingsContent.Visibility = tag == "appSettings" ? Visibility.Visible : Visibility.Collapsed;
        StatsContent.Visibility = tag == "stats" ? Visibility.Visible : Visibility.Collapsed;
        FloatSettingsContent.Visibility = tag == "floatSettings" ? Visibility.Visible : Visibility.Collapsed;
        NetworkContent.Visibility = tag == "network" ? Visibility.Visible : Visibility.Collapsed;
        AppearanceContent.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        LanTransferContent.Visibility = tag == "lanTransfer" ? Visibility.Visible : Visibility.Collapsed;
        VersionInfoContent.Visibility = tag == "versionInfo" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DockButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.HeartRate.ToggleFloatWindowCommand.Execute(null);
    }

    private void OnFloatWindowVisibilityRequested(object? sender, bool visible)
    {
        if (visible)
        {
            // FloatWindow 内部用 D3D11/D2D/DComp + Win32 P/Invoke 创建独立窗口，
            // 任何一步抛 COMException 都会冒泡到 OnLaunched 被 WinUI 转成
            // STOWED_EXCEPTION(0xC000027B) 进程崩溃。这里吞掉异常只影响悬浮窗本身，
            // 主窗口仍能正常启动；用户可从托盘/按钮再次尝试打开。
            try
            {
                if (_floatWindow is null)
                    _floatWindow = new FloatWindow();
                _floatWindow.Show();
                if (ViewModel.HeartRate.HeartRate is int hr)
                    _floatWindow.UpdateHeartRate(hr);
            }
            catch (Exception ex)
            {
                try
                {
                    var dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "HeartRate");
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "startup.log"),
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] FloatWindow 创建失败: {ex}\n\n");
                }
                catch { }
                _floatWindow = null;
                ViewModel.HeartRate.IsFloatWindowVisible = false;
            }
        }
        else
        {
            _floatWindow?.Close();
        }
    }

    private void OnHeartRatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(HeartRateViewModel.HeartRate)) return;
        if (_floatWindow is null) return;
        // 数据源断开（HeartRate=null，如 LAN/蓝牙断开）时清除悬浮窗显示，
        // 否则悬浮窗会残留断开前最后一个心率值
        if (ViewModel.HeartRate.HeartRate is int hr)
            _floatWindow.UpdateHeartRate(hr);
        else
            _floatWindow.ClearHeartRate();
    }

    // ── 心率折线图悬浮窗 ──────────────────────────────────────────────────

    private void OnStatsFloatVisibilityRequested(object? sender, bool visible)
    {
        SettingsService.Current.StatsFloatEnabled = visible;
        if (visible)
        {
            try
            {
                if (_statsChartWindow is null)
                {
                    _statsChartWindow = new StatsChartWindow();
                    _statsChartWindow.ClosedByUser += OnStatsChartClosedByUser;
                }
                _statsChartWindow.Show();
                PushStatsToChart();
            }
            catch (Exception ex)
            {
                try
                {
                    var dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "HeartRate");
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, "startup.log"),
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] 折线图悬浮窗创建失败: {ex}\n\n");
                }
                catch { }
                _statsChartWindow = null;
                ViewModel.Stats.IsStatsFloatVisible = false;
            }
        }
        else
        {
            _statsChartWindow?.Close();
            _statsChartWindow = null;
        }
    }

    /// <summary>实时心率刷新 → 推送最近 60 秒曲线、当前值与本次全程最值到悬浮窗。</summary>
    private void OnStatsLiveSampleAdded(object? sender, EventArgs e)
    {
        if (_statsChartWindow is null) return;
        PushStatsToChart();
    }

    /// <summary>设置页改动折线图悬浮窗开关时，同步显示/隐藏。</summary>
    private void OnFloatSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FloatWindowSettings.StatsFloatEnabled)) return;
        ViewModel.Stats.IsStatsFloatVisible = SettingsService.Current.StatsFloatEnabled;
    }

    /// <summary>用户右键关闭折线图悬浮窗：同步关闭设置开关，避免设置与实际状态不一致。</summary>
    private void OnStatsChartClosedByUser(object? sender, EventArgs e)
    {
        if (_statsChartWindow is not null)
        {
            _statsChartWindow.ClosedByUser -= OnStatsChartClosedByUser;
            _statsChartWindow = null;
        }
        ViewModel.Stats.IsStatsFloatVisible = false;
    }

    private void PushStatsToChart()
    {
        var stats = ViewModel.Stats;
        _statsChartWindow?.Update(stats.GetLiveSamples(), stats.CurrentBpm, stats.SessionMin, stats.SessionMax);
    }

    private void OnRootElementActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateCaptionButtonColors();
    }

    private void UpdateCaptionButtonColors()
    {
        var tb = AppWindow.TitleBar;
        var isDarkTheme = _rootElement.ActualTheme == ElementTheme.Dark;

        var foregroundColor = isDarkTheme
            ? Colors.White
            : Color.FromArgb(230, 0, 0, 0);
        var inactiveForegroundColor = isDarkTheme
            ? Color.FromArgb(153, 255, 255, 255)
            : Color.FromArgb(138, 0, 0, 0);
        var hoverBackgroundColor = isDarkTheme
            ? Color.FromArgb(30, 255, 255, 255)
            : Color.FromArgb(18, 0, 0, 0);
        var pressedBackgroundColor = isDarkTheme
            ? Color.FromArgb(60, 255, 255, 255)
            : Color.FromArgb(36, 0, 0, 0);

        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonHoverBackgroundColor = hoverBackgroundColor;
        tb.ButtonPressedBackgroundColor = pressedBackgroundColor;
        tb.ButtonForegroundColor = foregroundColor;
        tb.ButtonInactiveForegroundColor = inactiveForegroundColor;
        tb.ButtonHoverForegroundColor = foregroundColor;
        tb.ButtonPressedForegroundColor = foregroundColor;

        // 窗口顶部 1px 边框（DWM 非客户区）默认跟随系统主题，应用内强制暗黑时
        // 会残留一条白色细线。用 DWMWA_BORDER_COLOR 按当前主题同步边框颜色。
        ApplyDwmBorderColor(isDarkTheme);
    }

    // ── 顶部边框/按钮区颜色：消除暗黑模式下 DWM 非客户区残留的白色细线 ──
    private void ApplyDwmBorderColor(bool isDarkTheme)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            // COLORREF = 0x00BBGGRR：暗黑用 WinUI 深色基底 #202020，浅色用白色
            uint color = isDarkTheme ? 0x00202020u : 0x00FFFFFFu;
            // 顶部 1px 窗口边框
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref color, sizeof(uint));
            // 标题栏/最小化最大化关闭按钮区的底色（左侧被 XAML 内容盖住，
            // 右侧按钮区归 DWM 画，暗黑下默认仍偏白，需一并设暗）
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref color, sizeof(uint));
        }
        catch { /* 旧系统/不支持该属性时忽略 */ }
    }

    // DWMWA_BORDER_COLOR / DWMWA_CAPTION_COLOR（Windows 11 引入；Win10 下 DWM 会忽略）
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;

    // ── 窗口圆角：显式固定为 8px（DWMWCP_ROUND），不随系统策略变化 ──
    private void ApplyWindowCornerPreference()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            // DWMWCP_ROUND = 2（8px 圆角）
            uint preference = 2;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(uint));
        }
        catch { /* 旧系统/不支持该属性时忽略 */ }
    }

    // DWMWA_WINDOW_CORNER_PREFERENCE（Windows 11 引入；Win10 下 DWM 会忽略）
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint pvAttribute, uint cbAttribute);

    private void RestoreWindowBounds()
    {
        // 默认尺寸按逻辑像素给出，再按当前 DPI 换算成物理像素：
        // 高分屏（如 175% 缩放）下旧实现把 980×600 当物理像素用，实际只有 560×343 逻辑像素，
        // "心率统计"页的曲线/统计卡片/历史记录会被挤出可视区域。
        const double defaultWidthDip = 1040;
        const double defaultHeightDip = 720;
        // 恢复上次尺寸时也不低于该下限（逻辑像素），避免小窗口遮挡控件
        const double minWidthDip = 940;
        const double minHeightDip = 640;

        var s = SettingsService.Current;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

        // AppWindow 的 MoveAndResize 使用物理像素。窗口尚未显示/未定位时 GetDpiForWindow 可能返回 96，
        // 因此按"窗口将要落在的显示器"（可用区域中心）取有效 DPI，避免 175% 缩放下默认窗口过小遮挡控件。
        float dpi = PInvoke.GetDpiForWindow(new HWND(WindowNative.GetWindowHandle(this))) / 96f;
        float monitorDpi = GetDpiForPoint(work.X + work.Width / 2, work.Y + work.Height / 2);
        if (monitorDpi > 0.01f) dpi = monitorDpi;
        if (dpi <= 0.01f) dpi = 1f;

        int defaultWidth = (int)Math.Round(defaultWidthDip * dpi);
        int defaultHeight = (int)Math.Round(defaultHeightDip * dpi);
        // 小屏幕（分辨率/缩放较小时）默认值不得超出可用区域
        defaultWidth = Math.Min(defaultWidth, work.Width);
        defaultHeight = Math.Min(defaultHeight, work.Height);
        int minWidth = (int)Math.Round(minWidthDip * dpi);
        int minHeight = (int)Math.Round(minHeightDip * dpi);
        // 下限不允许超过屏幕可用区域
        minWidth = Math.Min(minWidth, work.Width);
        minHeight = Math.Min(minHeight, work.Height);
        // 供 WM_GETMINMAXINFO 拦截手动缩放时使用（物理像素）
        _minTrackWidth = minWidth;
        _minTrackHeight = minHeight;

        int width = defaultWidth;
        int height = defaultHeight;
        int x, y;

        var savedVisible = s.HasWindowBounds && s.WindowWidth > 0 && s.WindowHeight > 0
            && s.WindowX < work.X + work.Width
            && s.WindowX + s.WindowWidth > work.X
            && s.WindowY < work.Y + work.Height
            && s.WindowY + s.WindowHeight > work.Y;

        if (savedVisible)
        {
            // 显示器变小/分辨率降低时收缩并钳制，避免窗口部分移出屏幕难以取回
            width = Math.Clamp(s.WindowWidth, minWidth, Math.Max(minWidth, work.Width));
            height = Math.Clamp(s.WindowHeight, minHeight, Math.Max(minHeight, work.Height));
            x = Math.Clamp(s.WindowX, work.X, Math.Max(work.X, work.X + work.Width - width));
            y = Math.Clamp(s.WindowY, work.Y, Math.Max(work.Y, work.Y + work.Height - 100));
        }
        else
        {
            x = work.X + (work.Width - width) / 2;
            y = work.Y + (work.Height - height) / 2;
        }

        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        // 真正退出：清理托盘与设置订阅
        TrayIconService.Destroy();
        TrayIconService.OnToggleRecording = null;
        TrayIconService.RecordingMenuTextProvider = null;
        SettingsService.Changed -= OnSettingsChangedForTray;
        AppWindow.Closing -= OnAppWindowClosing;

        // 先注销热键与子类化，避免主窗口销毁后仍接收 WM_HOTKEY
        SettingsService.Changed -= OnSettingsChangedForHotKey;
        var hwndCleanup = WindowNative.GetWindowHandle(this);
        PInvoke.UnregisterHotKey(new HWND((nint)hwndCleanup), HOTKEY_ID);
        RemoveWindowSubclass(hwndCleanup, _subclassProc, (UIntPtr)1);

        // 悬浮窗还开着时关主窗口：先收掉悬浮窗（内部会保存位置），再落盘挂起的设置
        _floatWindow?.Close();
        _floatWindow = null;
        _statsChartWindow?.Close();
        _statsChartWindow = null;
        ViewModel.Stats.StatsFloatVisibilityRequested -= OnStatsFloatVisibilityRequested;
        ViewModel.Stats.LiveSampleAdded -= OnStatsLiveSampleAdded;
        SettingsService.Current.PropertyChanged -= OnFloatSettingsPropertyChanged;

        var s = SettingsService.Current;
        s.HasWindowBounds = true;
        s.WindowX = AppWindow.Position.X;
        s.WindowY = AppWindow.Position.Y;
        s.WindowWidth = AppWindow.Size.Width;
        s.WindowHeight = AppWindow.Size.Height;
        SettingsService.SaveNow();

        ViewModel.HeartRate.FloatWindowVisibilityRequested -= OnFloatWindowVisibilityRequested;
        ViewModel.HeartRate.PropertyChanged -= OnHeartRatePropertyChanged;
        _rootElement.ActualThemeChanged -= OnRootElementActualThemeChanged;

        // 停止 HTTP/WebSocket 服务、解除心率事件订阅
        ViewModel.Shutdown();

        // 确定性退出进程：避免 WinUI 3 在部分场景（后台任务未收尾等）下
        // 窗口已关闭但进程残留。必须放在所有清理的最后，Exit 之后代码不再执行。
        Application.Current.Exit();
    }

    // ── 全局热键注册与 WM_HOTKEY 处理 ─────────────────────────────────────

    private void SetupHotKey()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        if (!SetWindowSubclass(hwnd, _subclassProc, (UIntPtr)1, IntPtr.Zero))
            TrayIconService.Diag($"SetWindowSubclass 失败 hwnd=0x{(long)hwnd:X} err={Marshal.GetLastWin32Error()}");
        RegisterCurrentHotKey();
        SettingsService.Changed += OnSettingsChangedForHotKey;
    }

    private void OnSettingsChangedForHotKey()
    {
        // 仅当热键字符串变化时重新注册，避免每次任意设置变更都重注册
        if (SettingsService.Current.ClickThroughHotKey != _registeredHotKey)
            RegisterCurrentHotKey();
    }

    private void RegisterCurrentHotKey()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var oldKey = _registeredHotKey;
        PInvoke.UnregisterHotKey(new HWND((nint)hwnd), HOTKEY_ID);
        _registeredHotKey = null;

        var s = SettingsService.Current;
        if (string.IsNullOrEmpty(s.ClickThroughHotKey)) return;
        if (!HotKeyParser.TryParse(s.ClickThroughHotKey, out uint mods, out uint vk))
        {
            // 新热键无法解析（录制与注册不对称，如 Space 等键）：恢复旧热键
            RestoreHotKey(hwnd, oldKey);
            return;
        }

        // MOD_NOREPEAT：按住热键只触发一次，避免状态连续翻转
        if (PInvoke.RegisterHotKey(new HWND((nint)hwnd), HOTKEY_ID, (HOT_KEY_MODIFIERS)(mods | HotKeyParser.MOD_NOREPEAT), vk))
        {
            _registeredHotKey = s.ClickThroughHotKey;
        }
        else
        {
            // 新热键注册失败（被其他应用占用等）：恢复旧热键，避免静默丢失
            RestoreHotKey(hwnd, oldKey);
        }
    }

    /// <summary>注册失败/解析失败时恢复之前生效的热键，避免功能静默丢失。</summary>
    private void RestoreHotKey(nint hwnd, string? oldKey)
    {
        if (string.IsNullOrEmpty(oldKey)) return;
        if (!HotKeyParser.TryParse(oldKey, out uint mods, out uint vk)) return;
        if (PInvoke.RegisterHotKey(new HWND((nint)hwnd), HOTKEY_ID, (HOT_KEY_MODIFIERS)(mods | HotKeyParser.MOD_NOREPEAT), vk))
            _registeredHotKey = oldKey;
    }

    private static IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
                                       UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (msg == WM_HOTKEY && wParam == (IntPtr)HOTKEY_ID)
        {
            // 翻转锁定状态 → 触发 OnClickThroughEnabledChanged → Save → Changed
            // → 悬浮窗更新 HTTRANSPARENT 行为 + 蓝色边框；ToggleSwitch 自动同步。
            var s = SettingsService.Current;
            s.ClickThroughEnabled = !s.ClickThroughEnabled;
        }
        else if (msg == WM_APP_TRAY)
        {
            // 托盘图标回调：左键恢复窗口，右键弹菜单
            TrayIconService.HandleMessage(wParam, lParam);
        }
        else if (msg == WM_GETMINMAXINFO && _minTrackWidth > 0 && _minTrackHeight > 0)
        {
            // 限制手动缩放下限，避免窗口被拖到遮挡"心率统计"页的曲线/卡片/记录列表
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            if (mmi.ptMinTrackSize.X < _minTrackWidth) mmi.ptMinTrackSize.X = _minTrackWidth;
            if (mmi.ptMinTrackSize.Y < _minTrackHeight) mmi.ptMinTrackSize.Y = _minTrackHeight;
            Marshal.StructureToPtr(mmi, lParam, false);
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    // ── 隐藏到托盘 ───────────────────────────────────────────────────────

    /// <summary>按当前设置创建/移除托盘图标（启动与设置变更时调用）。</summary>
    private void SyncTrayIcon()
    {
        if (SettingsService.Current.HideToTray)
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "winico", "favicon.ico");
            TrayIconService.EnsureCreated(
                WindowNative.GetWindowHandle(this),
                iconPath,
                Title,
                RestoreFromTray,
                ExitFromTray);
        }
        else
        {
            TrayIconService.Remove();
        }
    }

    private void OnSettingsChangedForTray() => SyncTrayIcon();

    /// <summary>
    /// 用户关闭窗口（×/Alt+F4）时："隐藏到托盘"开启则取消关闭并隐藏到托盘。
    /// 注意：程序调用 Window.Close()（托盘"退出"）不触发 Closing，会正常退出。
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exitRequested || !SettingsService.Current.HideToTray) return;
        args.Cancel = true;
        SyncTrayIcon(); // 兜底：确保图标存在
        AppWindow.Hide();
    }

    /// <summary>托盘"显示主窗口"：恢复显示并激活。</summary>
    private void RestoreFromTray()
    {
        AppWindow.Show();
        Activate();
    }

    /// <summary>托盘"退出"：置位后走真正退出清理路径。</summary>
    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }
}
