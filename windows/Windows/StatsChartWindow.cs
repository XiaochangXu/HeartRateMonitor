using System.Runtime.InteropServices;
using HeartRate.Models;
using HeartRate.Services;
using Microsoft.UI.Dispatching;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.DirectComposition;
using Windows.Win32.Graphics.DirectWrite;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace HeartRate.Windows;

/// <summary>
/// 心率折线图悬浮窗（样式参考 GPU-Z 的小图表）：纯 Win32 窗口 + DirectComposition 合成，
/// DComp surface 自带逐像素 alpha，由 DWM 直接合成，天然真透明。
/// 内容用 Direct2D 绘制：最近 60 秒心率折线 + 折线下方半透明填充，
/// 右上角当前值、左下角"60 秒"、右下角窗口内最低值。
/// 左键拖拽移动，右键关闭；位置持久化到设置。
/// </summary>
public sealed class StatsChartWindow
{
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_DPICHANGED = 0x02E0;

    private const uint D3D11_SDK_VERSION = 7;
    private const string PropName = "HeartRate_StatsChart";
    private const string ClassName = "HeartRate_StatsChart";

    // 逻辑尺寸（96 DPI），实际按 DPI 与设置比例放大
    private const float BaseWidth = 210f;
    private const float BaseHeight = 116f;

    private static readonly WNDPROC _wndProc = WndProc;

    private nint _hwnd;
    private bool _closed;
    private bool _dragging;
    private bool _mouseDown;
    private int _downX, _downY;
    private int _dragOffsetX, _dragOffsetY;
    private int _posX, _posY;
    private bool _hasPosition;
    private const int DragThreshold = 3;

    private float _scale = 1f;

    /// <summary>灰底不透明度（0~1），0 表示底板完全透明。</summary>
    private float _bgAlpha = 0.78f;
    /// <summary>禁止拖动（位置固定）。</summary>
    private bool _lockPosition;
    /// <summary>鼠标穿透（窗口不响应鼠标）。</summary>
    private bool _clickThrough;

    // 数据：最近 60 秒采样 + 当前值
    private HeartRateSample[] _samples = Array.Empty<HeartRateSample>();
    private int? _currentBpm;
    /// <summary>本次记录全程的最低/最高心率（不是 60 秒窗口内的最值）。</summary>
    private int? _sessionMin;
    private int? _sessionMax;

    /// <summary>纵轴范围缓存：带滞回，避免每个新采样点都重新缩放导致曲线整体上下跳动。</summary>
    private double _axisMin = double.NaN;
    private double _axisMax = double.NaN;

    // DComp / D2D / DWrite
    private IDCompositionDesktopDevice? _device;
    private IDCompositionTarget? _target;
    private IDCompositionVisual2? _visual;
    private IDCompositionSurface? _surface;
    private uint _surfaceW, _surfaceH;
    private IDWriteFactory? _dwrite;
    private IDWriteTextFormat? _valueFormat;
    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _smallFormat;

    public StatsChartWindow()
    {
        LoadSettings();
        SettingsService.Current.PropertyChanged += OnSettingsPropertyChanged;
        CreateWindow();
    }

    private void LoadSettings()
    {
        var s = SettingsService.Current;
        _scale = Math.Clamp(s.StatsFloatSize, 40, 300) / 100f;
        _bgAlpha = Math.Clamp(s.StatsFloatOpacity, 0, 100) / 100f;
        _lockPosition = s.StatsFloatLockPosition;
        _clickThrough = s.StatsFloatClickThrough;
        _hasPosition = s.HasStatsFloatPosition;
        _posX = s.StatsFloatX;
        _posY = s.StatsFloatY;
    }

    /// <summary>设置页改动即时生效：尺寸/透明度/拖动/穿透无需重启。</summary>
    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_hwnd == 0) return;
        switch (e.PropertyName)
        {
            case nameof(FloatWindowSettings.StatsFloatOpacity):
            {
                var s = SettingsService.Current;
                _bgAlpha = Math.Clamp(s.StatsFloatOpacity, 0, 100) / 100f;
                Render();
                break;
            }
            case nameof(FloatWindowSettings.StatsFloatLockPosition):
                _lockPosition = SettingsService.Current.StatsFloatLockPosition;
                if (_lockPosition) CancelDrag();
                break;
            case nameof(FloatWindowSettings.StatsFloatClickThrough):
                _clickThrough = SettingsService.Current.StatsFloatClickThrough;
                if (_clickThrough) CancelDrag();
                break;
            case nameof(FloatWindowSettings.StatsFloatSize):
            {
                var s = SettingsService.Current;
                var scale = Math.Clamp(s.StatsFloatSize, 40, 300) / 100f;
                if (Math.Abs(scale - _scale) > 0.0001f)
                {
                    _scale = scale;
                    CreateFormats(GetDpiScale());
                    UpdateWindowSize();
                    Render();
                }
                break;
            }
        }
    }

    private void CancelDrag()
    {
        _dragging = false;
        _mouseDown = false;
        if (_hwnd != 0) PInvoke.ReleaseCapture();
    }

    // ── 窗口创建 ──────────────────────────────────────────────────────────

    private void CreateWindow()
    {
        var hInst = PInvoke.GetModuleHandle(default(PCWSTR));
        var wc = new WNDCLASSW { lpfnWndProc = _wndProc, hInstance = hInst };
        unsafe
        {
            fixed (char* pCls = ClassName)
            {
                wc.lpszClassName = new PCWSTR(pCls);
                PInvoke.RegisterClass(wc); // 已注册时返回 0，可忽略
            }
        }

        var w = Math.Max(1, (int)(BaseWidth * _scale));
        var h = Math.Max(1, (int)(BaseHeight * _scale));

        HWND hwnd;
        unsafe
        {
            fixed (char* pCls = ClassName)
            {
                hwnd = PInvoke.CreateWindowEx(
                    WINDOW_EX_STYLE.WS_EX_TOOLWINDOW | WINDOW_EX_STYLE.WS_EX_NOACTIVATE | WINDOW_EX_STYLE.WS_EX_TOPMOST,
                    new PCWSTR(pCls), default,
                    WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_VISIBLE,
                    0, 0, w, h,
                    HWND.Null, HMENU.Null, hInst, null);
            }
        }

        _hwnd = (nint)(IntPtr)hwnd;
        if (_hwnd == 0) throw new InvalidOperationException("CreateWindowEx failed for stats chart window");

        var gc = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        unsafe
        {
            fixed (char* p = PropName)
                PInvoke.SetProp(hwnd, new PCWSTR(p), new HANDLE(gc));
        }

        try
        {
            InitComposition();
        }
        catch
        {
            PInvoke.DestroyWindow(hwnd);
            throw;
        }

        UpdateWindowSize();
        Render();
        PlaceOnScreen();
    }

    private void InitComposition()
    {
        var iid = typeof(IDCompositionDesktopDevice).GUID;
        unsafe
        {
            ID3D11Device d3dDevice;
            ID3D11DeviceContext d3dContext;
            var hr = PInvoke.D3D11CreateDevice(null,
                D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                default, D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                null, 0, D3D11_SDK_VERSION,
                out d3dDevice, null, out d3dContext);
            if (hr.Failed) throw new InvalidOperationException($"D3D11CreateDevice failed: hr=0x{hr.Value:X8}");

            var giid = typeof(IDXGIDevice).GUID;
            nint pUnk = Marshal.GetIUnknownForObject(d3dDevice);
            int qr = Marshal.QueryInterface(pUnk, ref giid, out nint pDxgi);
            Marshal.Release(pUnk);
            if (qr != 0) throw new InvalidOperationException($"QueryInterface IDXGIDevice failed: hr=0x{qr:X8}");
            var dxgiDevice = (IDXGIDevice)Marshal.GetObjectForIUnknown(pDxgi);
            Marshal.Release(pDxgi);

            ID2D1Device d2dDevice;
            hr = PInvoke.D2D1CreateDevice(dxgiDevice, (D2D1_CREATION_PROPERTIES*)null, out d2dDevice);
            if (hr.Failed) throw new InvalidOperationException($"D2D1CreateDevice failed: hr=0x{hr.Value:X8}");

            hr = PInvoke.DCompositionCreateDevice2(d2dDevice, &iid, out var devObj);
            if (hr.Failed) throw new InvalidOperationException($"DCompositionCreateDevice2 failed: hr=0x{hr.Value:X8}");
            _device = (IDCompositionDesktopDevice)devObj;

            _device.CreateTargetForHwnd(new HWND(_hwnd), new BOOL(1), out _target);
            _device.CreateVisual(out _visual);
            _target.SetRoot(_visual);

            PInvoke.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED, out IDWriteFactory dw);
            _dwrite = dw;
        }
        CreateFormats(GetDpiScale());
    }

    private float GetDpiScale() => _hwnd == 0 ? 1f : PInvoke.GetDpiForWindow(new HWND(_hwnd)) / 96f;

    private (float wPx, float hPx) ComputeSize(float dpi) =>
        (BaseWidth * _scale * dpi, BaseHeight * _scale * dpi);

    private void UpdateWindowSize()
    {
        if (_hwnd == 0) return;
        var (wPx, hPx) = ComputeSize(GetDpiScale());
        int w = Math.Max(1, (int)Math.Ceiling(wPx));
        int h = Math.Max(1, (int)Math.Ceiling(hPx));
        bool resized = false;
        unsafe
        {
            RECT r;
            PInvoke.GetWindowRect(new HWND(_hwnd), &r);
            if (r.right - r.left != w || r.bottom - r.top != h)
            {
                resized = true;
                PInvoke.SetWindowPos(new HWND(_hwnd), new HWND(-1), 0, 0, w, h,
                    SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
            }
        }
        // 用户尚未手动拖过位置时，默认位置依赖窗口尺寸：尺寸变化后需重算，否则右下角会超出/贴死屏幕边缘
        if (resized && !_hasPosition) PlaceOnScreen();
    }

    private unsafe IDWriteTextFormat? CreateTextFormat(string family, DWRITE_FONT_WEIGHT weight, float size)
    {
        if (_dwrite is null) return null;
        fixed (char* pFamily = family)
        fixed (char* pLocale = "zh-CN")
        {
            _dwrite.CreateTextFormat(new PCWSTR(pFamily), null, weight,
                DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                size, new PCWSTR(pLocale), out var textFormat);
            textFormat.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            textFormat.SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP);
            return textFormat;
        }
    }

    private void CreateFormats(float dpi)
    {
        _valueFormat = CreateTextFormat("Segoe UI", DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_BOLD, 26f * _scale * dpi);
        _labelFormat = CreateTextFormat("Segoe UI", DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL, 12f * _scale * dpi);
        _smallFormat = CreateTextFormat("Segoe UI", DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL, 11f * _scale * dpi);
    }

    // ── 渲染 ──────────────────────────────────────────────────────────────

    private void EnsureSurface(uint w, uint h)
    {
        if (_device is null) return;
        if (_surface is not null && _surfaceW == w && _surfaceH == h) return;
        _device.CreateSurface(w, h,
            DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_PREMULTIPLIED, out var surface);
        _surface = surface;
        _surfaceW = w; _surfaceH = h;
        if (_visual is not null) _visual.SetContent(_surface);
    }

    private unsafe float MeasureTextWidth(string text, IDWriteTextFormat format)
    {
        if (_dwrite is null) return 0f;
        fixed (char* p = text)
        {
            _dwrite.CreateTextLayout(new PCWSTR(p), (uint)text.Length, format, 10000f, 10000f, out var layout);
            var m = new DWRITE_TEXT_METRICS();
            layout.GetMetrics(&m);
            return m.width;
        }
    }

    private void Render()
    {
        if (_hwnd == 0 || _device is null) return;

        var dpi = GetDpiScale();
        var (wPx, hPx) = ComputeSize(dpi);
        EnsureSurface((uint)Math.Ceiling(wPx), (uint)Math.Ceiling(hPx));
        if (_surface is null) return;

        try
        {
            unsafe
            {
                var iid = typeof(ID2D1DeviceContext).GUID;
                System.Drawing.Point offset;
                _surface.BeginDraw(null, &iid, out var updateObj, &offset);
                var ctx = (ID2D1DeviceContext)updateObj;
                if (offset.X != 0 || offset.Y != 0)
                {
                    var t = new D2D_MATRIX_3X2_F { m11 = 1f, m22 = 1f, dx = offset.X, dy = offset.Y };
                    ctx.SetTransform(t);
                }

                try
                {
                    var clear = new D2D1_COLOR_F { r = 0f, g = 0f, b = 0f, a = 0f };
                    ctx.Clear(&clear);

                    // 半透明深色圆角底板（参考 GPU-Z 面板观感）
                    // 不透明度可在"悬浮窗设置"里调，0 时完全跳过绘制 → 只剩文字与折线
                    if (_bgAlpha > 0.001f)
                    {
                        var rr = new D2D1_ROUNDED_RECT
                        {
                            rect = new D2D_RECT_F { left = 0f, top = 0f, right = wPx, bottom = hPx },
                            radiusX = 8f * _scale * dpi,
                            radiusY = 8f * _scale * dpi,
                        };
                        var bg = new D2D1_COLOR_F { r = 0.16f, g = 0.17f, b = 0.18f, a = _bgAlpha };
                        ctx.CreateSolidColorBrush(&bg, null, out var bgBrush);
                        ctx.FillRoundedRectangle(&rr, bgBrush);
                    }

                    float pad = 10f * _scale * dpi;
                    float valueH = 30f * _scale * dpi;
                    float labelH = 16f * _scale * dpi;

                    // 右上角：当前心率
                    string valueText = _currentBpm?.ToString() ?? "--";
                    if (_valueFormat is not null)
                    {
                        var white = new D2D1_COLOR_F { r = 1f, g = 1f, b = 1f, a = 1f };
                        ctx.CreateSolidColorBrush(&white, null, out var wbrush);
                        var w2 = MeasureTextWidth(valueText, _valueFormat);
                        var rect = new D2D_RECT_F
                        {
                            left = wPx - pad - w2 - 2f,
                            top = pad - 4f * _scale * dpi,
                            right = wPx - pad + 2f,
                            bottom = pad + valueH,
                        };
                        fixed (char* p = valueText)
                        {
                            ctx.DrawText(new PCWSTR(p), (uint)valueText.Length, _valueFormat, &rect, wbrush,
                                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE,
                                DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
                        }
                    }

                    // 左上角：标题
                    if (_labelFormat is not null)
                    {
                        var grey = new D2D1_COLOR_F { r = 0.72f, g = 0.74f, b = 0.76f, a = 1f };
                        ctx.CreateSolidColorBrush(&grey, null, out var gbrush);
                        string title = "心率";
                        var rect = new D2D_RECT_F
                        {
                            left = pad,
                            top = pad - 2f * _scale * dpi,
                            right = wPx * 0.5f,
                            bottom = pad + labelH,
                        };
                        fixed (char* p = title)
                        {
                            ctx.DrawText(new PCWSTR(p), (uint)title.Length, _labelFormat, &rect, gbrush,
                                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE,
                                DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
                        }
                    }

                    // 曲线区
                    float plotLeft = pad;
                    float plotRight = wPx - pad;
                    float plotTop = pad + valueH * 0.75f;
                    float plotBottom = hPx - pad - labelH;
                    float plotW = Math.Max(4f, plotRight - plotLeft);
                    float plotH = Math.Max(4f, plotBottom - plotTop);

                    DrawSeries(ctx, plotLeft, plotTop, plotW, plotH, dpi);

                    // 底部标注：左"60 秒"，右窗口内最低值
                    if (_smallFormat is not null)
                    {
                        var grey = new D2D1_COLOR_F { r = 0.72f, g = 0.74f, b = 0.76f, a = 1f };
                        ctx.CreateSolidColorBrush(&grey, null, out var gbrush);

                        string left = "60 秒";
                        var lrect = new D2D_RECT_F
                        {
                            left = pad,
                            top = hPx - pad - labelH,
                            right = wPx * 0.5f,
                            bottom = hPx - pad + 2f,
                        };
                        fixed (char* p = left)
                        {
                            ctx.DrawText(new PCWSTR(p), (uint)left.Length, _smallFormat, &lrect, gbrush,
                                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE,
                                DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
                        }

                        // 右下角：本次记录全程的最低 / 最高心率（统计口径为整段时间，非 60 秒窗口）
                        // 用中文标注而非箭头符号：小字号下 ↑/↓ 会被渲染得像数字 1，极易误读成异常值
                        if (_sessionMin is int sMin && _sessionMax is int sMax)
                        {
                            string right = $"最低 {sMin}  最高 {sMax}";
                            var rw = MeasureTextWidth(right, _smallFormat);
                            var rrect = new D2D_RECT_F
                            {
                                left = wPx - pad - rw - 2f,
                                top = hPx - pad - labelH,
                                right = wPx - pad + 2f,
                                bottom = hPx - pad + 2f,
                            };
                            fixed (char* p = right)
                            {
                                ctx.DrawText(new PCWSTR(p), (uint)right.Length, _smallFormat, &rrect, gbrush,
                                    D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE,
                                    DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
                            }
                        }
                    }
                }
                finally
                {
                    _surface.EndDraw();
                }
                _device.Commit();
            }
        }
        catch
        {
            // 渲染失败不影响主程序
        }
    }

    /// <summary>
    /// 纵轴范围（带滞回）：
    ///  · 新数据超出当前范围 → 立即扩展（保证曲线不出界）；
    ///  · 新数据范围明显收窄（小于当前 75%）才逐步收缩，
    ///    避免每个采样点都重新缩放造成曲线整体上下"横跳"。
    /// </summary>
    private (double yMin, double yMax) ComputeAxis(int min, int max)
    {
        int pad = Math.Max(4, (max - min) / 4);
        double wantMin = Math.Max(0, min - pad);
        double wantMax = max + pad;
        if (wantMax - wantMin < 8) wantMax = wantMin + 8;

        if (double.IsNaN(_axisMin) || double.IsNaN(_axisMax))
        {
            _axisMin = wantMin;
            _axisMax = wantMax;
            return (_axisMin, _axisMax);
        }

        if (wantMin < _axisMin) _axisMin = wantMin;
        if (wantMax > _axisMax) _axisMax = wantMax;

        double current = _axisMax - _axisMin;
        if (wantMax - wantMin < current * 0.75)
        {
            _axisMin += (wantMin - _axisMin) * 0.5;
            _axisMax += (wantMax - _axisMax) * 0.5;
        }

        if (_axisMax - _axisMin < 8) _axisMax = _axisMin + 8;
        return (_axisMin, _axisMax);
    }

    /// <summary>折线 + 下方半透明填充（红色，与主界面曲线同色 #EB3C50）。</summary>
    private unsafe void DrawSeries(ID2D1DeviceContext ctx, float left, float top, float w, float h, float dpi)
    {
        var samples = _samples;
        if (samples.Length == 0) return;

        int min = samples.Min(s => s.Bpm);
        int max = samples.Max(s => s.Bpm);
        var (yMin, yMax) = ComputeAxis(min, max);

        var t0 = samples[0].Time;
        var t1 = samples[^1].Time;
        double spanMs = (t1 - t0).TotalMilliseconds;

        float XOf(DateTimeOffset t) =>
            spanMs <= 0 ? left + w / 2f : left + (float)((t - t0).TotalMilliseconds / spanMs * w);
        float YOf(int bpm) =>
            top + h - (float)((bpm - yMin) / (yMax - yMin) * h);

        // 采集点（点数过多时抽稀）
        int step = samples.Length > 240 ? (int)Math.Ceiling(samples.Length / 240.0) : 1;
        var pts = new List<D2D_POINT_2F>();
        for (int i = 0; i < samples.Length; i += step)
            pts.Add(new D2D_POINT_2F { x = XOf(samples[i].Time), y = YOf(samples[i].Bpm) });
        var lastPt = new D2D_POINT_2F { x = XOf(samples[^1].Time), y = YOf(samples[^1].Bpm) };
        if (pts.Count == 0 || pts[^1].x != lastPt.x || pts[^1].y != lastPt.y) pts.Add(lastPt);

        // 红色调：与主界面 HeartBrush (#EB3C50) 保持一致
        var lineColor = new D2D1_COLOR_F { r = 0.922f, g = 0.235f, b = 0.314f, a = 1f };
        var fillColor = new D2D1_COLOR_F { r = 0.922f, g = 0.235f, b = 0.314f, a = 0.30f };

        ctx.GetFactory(out ID2D1Factory factory);

        if (pts.Count >= 2)
        {
            // 折线下方半透明填充
            factory.CreatePathGeometry(out ID2D1PathGeometry fillGeo);
            fillGeo.Open(out ID2D1GeometrySink fillSink);
            fillSink.SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_ALTERNATE);
            fillSink.BeginFigure(new D2D_POINT_2F { x = pts[0].x, y = top + h }, D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
            foreach (var p in pts) fillSink.AddLine(p);
            fillSink.AddLine(new D2D_POINT_2F { x = pts[^1].x, y = top + h });
            fillSink.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
            fillSink.Close();
            ctx.CreateSolidColorBrush(&fillColor, null, out var fillBrush);
            ctx.FillGeometry(fillGeo, fillBrush);

            // 折线
            factory.CreatePathGeometry(out ID2D1PathGeometry lineGeo);
            lineGeo.Open(out ID2D1GeometrySink lineSink);
            lineSink.SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_ALTERNATE);
            lineSink.BeginFigure(pts[0], D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_HOLLOW);
            for (int i = 1; i < pts.Count; i++) lineSink.AddLine(pts[i]);
            lineSink.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
            lineSink.Close();
            ctx.CreateSolidColorBrush(&lineColor, null, out var lineBrush);
            ctx.DrawGeometry(lineGeo, lineBrush, 1.6f * _scale * dpi, null);
        }

        // 最新点圆点
        var dotRect = new D2D1_ELLIPSE
        {
            point = lastPt,
            radiusX = 2.5f * _scale * dpi,
            radiusY = 2.5f * _scale * dpi,
        };
        ctx.CreateSolidColorBrush(&lineColor, null, out var dotBrush);
        ctx.FillEllipse(&dotRect, dotBrush);
    }

    // ── 消息处理 ──────────────────────────────────────────────────────────

    private static unsafe StatsChartWindow? GetSelf(HWND hwnd)
    {
        fixed (char* p = PropName)
        {
            var h = PInvoke.GetProp(hwnd, new PCWSTR(p));
            if (h.IsNull) return null;
            return GCHandle.FromIntPtr((nint)h.Value).Target as StatsChartWindow;
        }
    }

    private static LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        var self = GetSelf(hwnd);
        if (self is null) return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);

        unsafe
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                    // 鼠标穿透：整窗对鼠标透明，点击落到下方窗口
                    if (self._clickThrough) return new LRESULT((nint)PInvoke.HTTRANSPARENT);
                    return new LRESULT((nint)PInvoke.HTCLIENT);
                case WM_LBUTTONDOWN:
                    // 禁止拖动 / 鼠标穿透时不进入拖拽状态
                    if (self._lockPosition || self._clickThrough) break;
                    self._mouseDown = true;
                    self._dragging = false;
                    self._downX = (short)(lParam.Value & 0xFFFF);
                    self._downY = (short)((lParam.Value >> 16) & 0xFFFF);
                    self._dragOffsetX = self._downX;
                    self._dragOffsetY = self._downY;
                    PInvoke.SetCapture(hwnd);
                    break;
                case WM_MOUSEMOVE:
                    if (!self._mouseDown) break;
                    var mx = (short)(lParam.Value & 0xFFFF);
                    var my = (short)((lParam.Value >> 16) & 0xFFFF);
                    if (!self._dragging &&
                        (Math.Abs(mx - self._downX) > DragThreshold || Math.Abs(my - self._downY) > DragThreshold))
                        self._dragging = true;
                    if (!self._dragging) break;
                    System.Drawing.Point pt;
                    PInvoke.GetCursorPos(&pt);
                    self._posX = pt.X - self._dragOffsetX;
                    self._posY = pt.Y - self._dragOffsetY;
                    PInvoke.SetWindowPos(hwnd, new HWND(-1), self._posX, self._posY, 0, 0,
                        SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
                    break;
                case WM_LBUTTONUP:
                    if (self._dragging) self.SavePosition();
                    self._dragging = false;
                    self._mouseDown = false;
                    PInvoke.ReleaseCapture();
                    break;
                case WM_RBUTTONDOWN:
                    if (self._clickThrough) break; // 穿透时收不到鼠标，仅作防御
                    self.Close();
                    self.ClosedByUser?.Invoke(self, EventArgs.Empty);
                    break;
                case WM_CAPTURECHANGED:
                    self._dragging = false;
                    self._mouseDown = false;
                    break;
                case WM_DPICHANGED:
                    self.CreateFormats(self.GetDpiScale());
                    var rect = *(RECT*)lParam.Value;
                    var (wPx, hPx) = self.ComputeSize(self.GetDpiScale());
                    PInvoke.SetWindowPos(hwnd, new HWND(-1), rect.left, rect.top,
                        Math.Max(1, (int)Math.Ceiling(wPx)), Math.Max(1, (int)Math.Ceiling(hPx)),
                        SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
                    self.Render();
                    break;
                case WM_DESTROY:
                    self.Cleanup();
                    break;
            }
        }
        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void SavePosition()
    {
        unsafe
        {
            RECT r;
            PInvoke.GetWindowRect(new HWND(_hwnd), &r);
            _posX = r.left; _posY = r.top; _hasPosition = true;
        }
        var s = SettingsService.Current;
        s.StatsFloatX = _posX; s.StatsFloatY = _posY; s.HasStatsFloatPosition = true;
        SettingsService.SaveWithoutNotify();
    }

    private void PlaceOnScreen()
    {
        var hwnd = new HWND(_hwnd);
        unsafe
        {
            // 用"预期尺寸"而非当前 GetWindowRect：首次定位时窗口可能尚未按 DPI 定型
            var (wPx, hPx) = ComputeSize(GetDpiScale());
            var w = Math.Max(1, (int)Math.Ceiling(wPx));
            var h = Math.Max(1, (int)Math.Ceiling(hPx));
            var wa = GetWorkArea();
            // 默认边距按 DPI 放大（96 DPI 下 40 逻辑像素），避免高分屏上贴死屏幕/任务栏边缘
            int margin = Math.Max(12, (int)Math.Round(40 * GetDpiScale()));

            if (!_hasPosition)
            {
                _posX = Math.Max(wa.left, wa.right - w - margin);
                _posY = Math.Max(wa.top, wa.bottom - h - margin);
            }
            else
            {
                _posX = Math.Clamp(_posX, wa.left, Math.Max(wa.left, wa.right - w));
                _posY = Math.Clamp(_posY, wa.top, Math.Max(wa.top, wa.bottom - h));
            }

            PInvoke.SetWindowPos(hwnd, new HWND(-1), _posX, _posY, 0, 0,
                SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED);
        }
    }

    private unsafe RECT GetWorkArea()
    {
        var pt = new System.Drawing.Point(_posX, _posY);
        var hmon = PInvoke.MonitorFromPoint(pt, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        PInvoke.GetMonitorInfo(hmon, &mi);
        return mi.rcWork;
    }

    // ── 对外接口 ──────────────────────────────────────────────────────────

    /// <summary>用户右键关闭悬浮窗时触发，供主窗口同步关闭设置项。</summary>
    public event EventHandler? ClosedByUser;

    public void Show()
    {
        if (_hwnd == 0)
        {
            LoadSettings();
            // 窗口销毁时已退订，重新创建后需恢复设置联动
            SettingsService.Current.PropertyChanged -= OnSettingsPropertyChanged;
            SettingsService.Current.PropertyChanged += OnSettingsPropertyChanged;
            CreateWindow();
        }
        if (_hwnd == 0) return;
        _closed = false;
        PInvoke.ShowWindow(new HWND(_hwnd), SHOW_WINDOW_CMD.SW_SHOW);
        PlaceOnScreen();
        Render();
    }

    /// <summary>推送最近 60 秒采样、当前心率与本次全程最值并重绘。</summary>
    public void Update(HeartRateSample[] samples, int? currentBpm, int? sessionMin, int? sessionMax)
    {
        _samples = samples;
        _currentBpm = currentBpm;
        _sessionMin = sessionMin;
        _sessionMax = sessionMax;
        if (!_closed) Render();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        SavePosition();
        if (_hwnd != 0) PInvoke.DestroyWindow(new HWND(_hwnd));
    }

    private void Cleanup()
    {
        SettingsService.Current.PropertyChanged -= OnSettingsPropertyChanged;
        unsafe
        {
            fixed (char* p = PropName)
            {
                var h = PInvoke.RemoveProp(new HWND(_hwnd), new PCWSTR(p));
                if (!h.IsNull)
                {
                    var g = GCHandle.FromIntPtr((nint)h.Value);
                    if (g.IsAllocated) g.Free();
                }
            }
        }
        _valueFormat = null; _labelFormat = null; _smallFormat = null; _dwrite = null;
        _surface = null; _visual = null; _target = null; _device = null;
        _surfaceW = 0; _surfaceH = 0;
        _hwnd = 0;
    }
}
