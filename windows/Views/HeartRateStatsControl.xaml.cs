using HeartRate.Helpers;
using HeartRate.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace HeartRate.Views
{
    /// <summary>
    /// 心率动态曲线统计页。曲线用 Canvas + Polyline 手工绘制：
    /// 横轴按采样时刻等比映射，纵轴按当轮最值自适应并留出余量。
    /// 下方列表管理已保存的记录（查看 / 续记 / 重命名 / 删除）。
    /// </summary>
    public sealed partial class HeartRateStatsControl
    {
        public HeartRateStatsViewModel ViewModel { get; set; } = null!;

        // 绘图区内边距（左侧留给纵轴刻度，底部留给时间标注）
        private const double PadLeft = 46;
        private const double PadRight = 14;
        private const double PadTop = 14;
        private const double PadBottom = 24;

        // 单条曲线最多绘制的点数：超出后按步长抽稀，避免长时记录拖慢 UI
        private const int MaxPlotPoints = 720;

        public HeartRateStatsControl()
        {
            this.InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // Loaded 可能多次触发（页面反复切换），先退订再订阅避免重复重绘
            ViewModel.ChartChanged -= OnChartChanged;
            ViewModel.ChartChanged += OnChartChanged;
            Redraw();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ViewModel.ChartChanged -= OnChartChanged;
        }

        private void OnChartChanged(object? sender, EventArgs e) => Redraw();

        private void OnChartSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

        // ── 记录列表操作 ────────────────────────────────────────────────────

        private HeartRateRecord? RecordFromTag(object sender)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not Guid id) return null;
            return ViewModel.Records.FirstOrDefault(r => r.Id == id);
        }

        private void OnViewRecordClick(object sender, RoutedEventArgs e)
        {
            var record = RecordFromTag(sender);
            if (record is null) return;
            ViewModel.ViewRecord(record);
        }

        private void OnContinueRecordClick(object sender, RoutedEventArgs e)
        {
            var record = RecordFromTag(sender);
            if (record is null) return;
            ViewModel.ContinueRecordCommand.Execute(record);
        }

        private async void OnRenameRecordClick(object sender, RoutedEventArgs e)
        {
            var record = RecordFromTag(sender);
            if (record is null) return;

            var root = XamlRoot;
            if (root is null) return;

            var input = new TextBox
            {
                Text = record.Name,
                PlaceholderText = record.DisplayName,
                MinWidth = 280,
            };
            input.SelectAll();

            var dlg = new ContentDialog
            {
                Title = L.Stats_RenameTitle,
                Content = input,
                PrimaryButtonText = L.Stats_RenameConfirm,
                CloseButtonText = L.Stats_RenameCancel,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = root,
            };

            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                ViewModel.RenameRecord(record, input.Text);
        }

        private async void OnDeleteRecordClick(object sender, RoutedEventArgs e)
        {
            var record = RecordFromTag(sender);
            if (record is null) return;

            var root = XamlRoot;
            if (root is null) return;

            var dlg = new ContentDialog
            {
                Title = L.Stats_DeleteTitle,
                Content = Loc.Format("Stats_DeleteBody", record.DisplayName),
                PrimaryButtonText = L.Stats_DeleteConfirm,
                CloseButtonText = L.Stats_RenameCancel,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root,
            };

            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                ViewModel.DeleteRecord(record);
        }

        // ── 曲线绘制 ────────────────────────────────────────────────────────

        private void Redraw()
        {
            var canvas = ChartCanvas;
            double w = canvas.ActualWidth;
            double h = canvas.ActualHeight;
            if (w < 20 || h < 20) return; // 页面折叠/尚未布局时跳过

            canvas.Children.Clear();

            var samples = ViewModel.GetDisplaySamples();
            if (samples.Length == 0) return;

            double plotW = Math.Max(10, w - PadLeft - PadRight);
            double plotH = Math.Max(10, h - PadTop - PadBottom);

            int min = samples.Min(s => s.Bpm);
            int max = samples.Max(s => s.Bpm);
            // 上下留余量，曲线不贴边；最值相同时也保证可视高度
            int pad = Math.Max(5, (max - min) / 4);
            double yMin = Math.Max(0, min - pad);
            double yMax = max + pad;
            if (yMax - yMin < 10) yMax = yMin + 10;

            DrawGrid(canvas, plotW, plotH, yMin, yMax);
            DrawTimeLabels(canvas, samples, plotW, plotH);

            double yOf(int bpm) => PadTop + plotH - (bpm - yMin) / (yMax - yMin) * plotH;

            var t0 = samples[0].Time;
            var t1 = samples[^1].Time;
            double spanMs = (t1 - t0).TotalMilliseconds;
            double xOf(DateTimeOffset t) =>
                spanMs <= 0 ? PadLeft + plotW / 2 : PadLeft + (t - t0).TotalMilliseconds / spanMs * plotW;

            // 平均线（记录中实时移动，结束后定格）
            if (ViewModel.AverageBpm is double avg && avg >= yMin && avg <= yMax)
            {
                double ay = yOf((int)Math.Round(avg));
                canvas.Children.Add(new Line
                {
                    X1 = PadLeft,
                    X2 = PadLeft + plotW,
                    Y1 = ay,
                    Y2 = ay,
                    Stroke = ThemeBrush("TextFillColorSecondaryBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.Gray),
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 },
                    Opacity = 0.7,
                });
            }

            // 全程最高 / 最低参考线（口径为整段记录；曲线窗口可能只画最近 60 秒）
            DrawLimitLine(canvas, plotW, plotH, yOf, ViewModel.MaxBpm, isMax: true);
            DrawLimitLine(canvas, plotW, plotH, yOf, ViewModel.MinBpm, isMax: false);

            // 折线（点数过多时抽稀，但始终保留最后一个点）
            int step = samples.Length > MaxPlotPoints
                ? (int)Math.Ceiling(samples.Length / (double)MaxPlotPoints)
                : 1;

            var points = new PointCollection();
            for (int i = 0; i < samples.Length; i += step)
                points.Add(new Point(xOf(samples[i].Time), yOf(samples[i].Bpm)));
            var last = samples[^1];
            var lastPoint = new Point(xOf(last.Time), yOf(last.Bpm));
            if (points.Count == 0 || points[^1] != lastPoint) points.Add(lastPoint);

            if (points.Count >= 2)
            {
                // 折线下方半透明填充（与折线同色的多边形，底边贴合绘图区下沿）
                var area = new PointCollection();
                foreach (var p in points) area.Add(p);
                area.Add(new Point(lastPoint.X, PadTop + plotH));
                area.Add(new Point(points[0].X, PadTop + plotH));
                var fillBrush = ThemeBrush("HeartBrush") as SolidColorBrush;
                canvas.Children.Add(new Polygon
                {
                    Points = area,
                    Fill = fillBrush is null
                        ? new SolidColorBrush(Microsoft.UI.Colors.Red)
                        : new SolidColorBrush(fillBrush.Color) { Opacity = 0.22 },
                });

                canvas.Children.Add(new Polyline
                {
                    Points = points,
                    Stroke = ThemeBrush("HeartBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.Red),
                    StrokeThickness = 2,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                });
            }

            // 最新点圆点标记
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = ThemeBrush("HeartBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.Red),
            };
            Canvas.SetLeft(dot, lastPoint.X - 4);
            Canvas.SetTop(dot, lastPoint.Y - 4);
            canvas.Children.Add(dot);
        }

        /// <summary>
        /// 全程最高/最低参考线 + 数值标注。
        /// 数值落在当前纵轴范围之外时（曲线窗口只画最近 60 秒时常见）贴边绘制，并用更疏的点线区分。
        /// </summary>
        private void DrawLimitLine(Canvas canvas, double plotW, double plotH,
                                   Func<int, double> yOf, int? value, bool isMax)
        {
            if (value is not int v) return;

            double top = PadTop;
            double bottom = PadTop + plotH;
            double y = yOf(v);
            bool clamped = y < top || y > bottom;
            y = Math.Clamp(y, top, bottom);

            var brush = ThemeBrush("TextFillColorSecondaryBrush")
                        ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);

            canvas.Children.Add(new Line
            {
                X1 = PadLeft,
                X2 = PadLeft + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = brush,
                StrokeThickness = 1,
                StrokeDashArray = clamped ? new DoubleCollection { 2, 3 } : new DoubleCollection { 6, 3 },
                Opacity = clamped ? 0.45 : 0.75,
            });

            var label = new TextBlock
            {
                Text = $"{(isMax ? L.Stats_ChartMaxTag : L.Stats_ChartMinTag)} {v}",
                FontSize = 11,
                Foreground = brush,
            };
            Canvas.SetLeft(label, PadLeft + 4);
            // 最高线标签放在线下方、最低线标签放在线上方，避免贴边时被裁切
            Canvas.SetTop(label, isMax ? y + 2 : y - 16);
            canvas.Children.Add(label);
        }

        /// <summary>横向网格线 + 纵轴刻度值。</summary>
        private void DrawGrid(Canvas canvas, double plotW, double plotH, double yMin, double yMax)
        {
            var gridBrush = ThemeBrush("ControlStrokeColorDefaultBrush")
                            ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);
            var labelBrush = ThemeBrush("TextFillColorTertiaryBrush")
                             ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);

            const int lines = 4;
            for (int i = 0; i <= lines; i++)
            {
                double ratio = i / (double)lines;
                double y = PadTop + plotH - ratio * plotH;
                double value = yMin + ratio * (yMax - yMin);

                canvas.Children.Add(new Line
                {
                    X1 = PadLeft,
                    X2 = PadLeft + plotW,
                    Y1 = y,
                    Y2 = y,
                    Stroke = gridBrush,
                    StrokeThickness = 1,
                    Opacity = 0.6,
                });

                var label = new TextBlock
                {
                    Text = value.ToString("0"),
                    FontSize = 11,
                    Foreground = labelBrush,
                };
                Canvas.SetLeft(label, 4);
                Canvas.SetTop(label, y - 8);
                canvas.Children.Add(label);
            }
        }

        /// <summary>横轴起止时间标注。</summary>
        private void DrawTimeLabels(Canvas canvas, HeartRateSample[] samples, double plotW, double plotH)
        {
            var labelBrush = ThemeBrush("TextFillColorTertiaryBrush")
                             ?? new SolidColorBrush(Microsoft.UI.Colors.Gray);

            var startLabel = new TextBlock
            {
                Text = samples[0].Time.ToString("HH:mm:ss"),
                FontSize = 11,
                Foreground = labelBrush,
            };
            Canvas.SetLeft(startLabel, PadLeft);
            Canvas.SetTop(startLabel, PadTop + plotH + 4);
            canvas.Children.Add(startLabel);

            if (samples.Length > 1)
            {
                var endLabel = new TextBlock
                {
                    Text = samples[^1].Time.ToString("HH:mm:ss"),
                    FontSize = 11,
                    Foreground = labelBrush,
                };
                Canvas.SetLeft(endLabel, Math.Max(PadLeft, PadLeft + plotW - 56));
                Canvas.SetTop(endLabel, PadTop + plotH + 4);
                canvas.Children.Add(endLabel);
            }
        }

        /// <summary>从应用资源中取主题画刷（缺失时返回 null，由调用方兜底）。</summary>
        private static Brush? ThemeBrush(string key) =>
            Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;
    }
}
