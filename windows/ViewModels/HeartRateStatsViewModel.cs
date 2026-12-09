using System.Collections.ObjectModel;
using HeartRate.Helpers;
using HeartRate.Models;
using HeartRate.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HeartRate.ViewModels
{
    /// <summary>记录会话状态。</summary>
    public enum RecordingState { Idle, Recording, Paused }

    /// <summary>
    /// 心率动态曲线统计：
    ///  · 记录期间实时绘制曲线并刷新平均心率；
    ///  · 数据源断联时自动暂停，恢复连接后自动续记（断点续传）；
    ///  · 结束后给出平均 / 最低 / 最高，并落盘为一条可命名、可续记的记录。
    /// 数据源与首页一致（HeartRateService.HeartRateReceived，蓝牙与局域网共用同一链路）。
    /// </summary>
    public partial class HeartRateStatsViewModel : ObservableObject
    {
        /// <summary>单条记录采样点上限：超出后丢弃最旧的一批，避免长时间记录撑爆内存与磁盘。</summary>
        private const int MaxSamples = 20000;
        private const int TrimKeep = 12000;

        private readonly HeartRateService _service;
        private readonly DispatcherQueue _uiDispatcher;
        private readonly DispatcherTimer _tickTimer;

        /// <summary>当前会话对应的记录（新建或被续记的旧记录）；空闲时为 null。</summary>
        private HeartRateRecord? _active;

        /// <summary>暂停原因是否为数据源断联（断联暂停在恢复连接后自动续记）。</summary>
        private bool _pausedByDisconnect;

        private bool _sourceActive;

        /// <summary>实时滚动缓冲（与是否在记录无关），供折线图悬浮窗绘制最近 60 秒曲线。</summary>
        private readonly List<HeartRateSample> _live = new();
        private const int LiveKeepSeconds = 180;

        /// <summary>最近一次收到有效心率的时刻；超过阈值未收到新数据即视为无有效输入。</summary>
        private DateTimeOffset? _lastValidSampleAt;

        /// <summary>无有效输入判定阈值：超过该时长没有新读数，界面与悬浮窗不再显示旧数值。</summary>
        private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(5);

        /// <summary>常驻定时器：每秒做过期检查（记录期间另刷新时长）。</summary>
        private readonly DispatcherTimer _staleTimer;

        /// <summary>采样点/统计变化时触发，供曲线重绘。</summary>
        public event EventHandler? ChartChanged;

        /// <summary>实时心率刷新（无论是否在记录），供折线图悬浮窗重绘。</summary>
        public event EventHandler? LiveSampleAdded;

        /// <summary>记录状态翻转时触发（true=开始/续记，false=结束）。</summary>
        public event EventHandler<bool>? RecordingStateChanged;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsRecording))]
        [NotifyPropertyChangedFor(nameof(IsPaused))]
        [NotifyPropertyChangedFor(nameof(HasSession))]
        private RecordingState _state = RecordingState.Idle;

        /// <summary>当前实时心率（无论是否在记录都跟随刷新）。</summary>
        [ObservableProperty]
        private int? _currentBpm;

        [ObservableProperty]
        private double? _averageBpm;

        [ObservableProperty]
        private int? _minBpm;

        [ObservableProperty]
        private int? _maxBpm;

        [ObservableProperty]
        private int _sampleCount;

        [ObservableProperty]
        private string _durationText = "00:00";

        /// <summary>当前曲线展示的是哪条记录（会话中为活动记录，空闲时为选中的历史记录）。</summary>
        [ObservableProperty]
        private HeartRateRecord? _displayRecord;

        [ObservableProperty]
        private string _displayTitle = string.Empty;

        /// <summary>曲线只显示最近 60 秒（默认开启；关闭后显示整段记录）。</summary>
        [ObservableProperty]
        private bool _showLastMinute = true;

        /// <summary>折线图悬浮窗是否显示。</summary>
        [ObservableProperty]
        private bool _isStatsFloatVisible;

        /// <summary>已保存的记录列表（新的在前）。</summary>
        public ObservableCollection<HeartRateRecord> Records { get; } = new();

        public HeartRateStatsViewModel(HeartRateService service, DispatcherQueue uiDispatcher)
        {
            _service = service;
            _uiDispatcher = uiDispatcher;
            _service.HeartRateReceived += OnHeartRateReceived;

            // 记录期间每秒刷新一次时长显示（窗口隐藏到托盘时同样有效）
            _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _tickTimer.Tick += (_, _) => UpdateDuration();

            // 常驻：每秒检查是否已无有效输入，超时则把当前心率清空（不保留旧值冒充实时数据）
            _staleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _staleTimer.Tick += (_, _) => ExpireStaleReading();
            _staleTimer.Start();

            Records.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecords));
            ReloadRecords();
        }

        // ── 派生显示属性 ────────────────────────────────────────────────────

        public bool IsRecording => State == RecordingState.Recording;
        public bool IsPaused => State == RecordingState.Paused;
        public bool HasSession => State != RecordingState.Idle;

        public string CurrentText => CurrentBpm?.ToString() ?? "--";
        public string AverageText => AverageBpm is double v ? v.ToString("0.0") : "--";
        public string MinText => MinBpm?.ToString() ?? "--";
        public string MaxText => MaxBpm?.ToString() ?? "--";

        /// <summary>
        /// 本次记录（会话）全程的最低/最高心率：记录中实时更新、结束后定格为该条记录的最值。
        /// 未在记录也未查看历史记录时，退化为最近实时缓冲内的最值。
        /// 注意与曲线窗口（可能只画最近 60 秒）无关，统计口径始终是整段时间。
        /// </summary>
        public int? SessionMin { get; private set; }
        public int? SessionMax { get; private set; }

        /// <summary>刷新 SessionMin/SessionMax（数据接入、记录切换时调用）。</summary>
        private void RefreshSessionRange()
        {
            int? min = null, max = null;
            var record = _active ?? DisplayRecord;
            if (record is not null && record.Samples.Count > 0)
            {
                min = record.Min;
                max = record.Max;
            }
            else if (_live.Count > 0)
            {
                min = _live.Min(s => s.Bpm);
                max = _live.Max(s => s.Bpm);
            }

            if (min != SessionMin)
            {
                SessionMin = min;
                OnPropertyChanged(nameof(SessionMin));
            }
            if (max != SessionMax)
            {
                SessionMax = max;
                OnPropertyChanged(nameof(SessionMax));
            }
        }

        public bool HasSamples => SampleCount > 0;

        /// <summary>是否已有保存的记录（用于空列表提示）。</summary>
        public bool HasRecords => Records.Count > 0;

        /// <summary>最低/最高心率：仅在没有进行中的会话时展示（记录结束后定格）。</summary>
        public bool ShowFinalStats => !HasSession && SampleCount > 0;

        public string ToggleButtonContent => HasSession ? L.Stats_Stop : L.Stats_Start;
        public string PauseButtonContent => IsPaused ? L.Stats_Resume : L.Stats_Pause;

        /// <summary>托盘右键菜单里"开始/结束记录"的文案。</summary>
        public string TrayRecordingMenuText => HasSession ? L.Tray_StopRecording : L.Tray_StartRecording;

        public string StatusText => State switch
        {
            RecordingState.Recording => L.Stats_StatusRecording,
            RecordingState.Paused => _pausedByDisconnect ? L.Stats_StatusPausedOffline : L.Stats_StatusPaused,
            _ => SampleCount > 0 ? L.Stats_StatusFinished : L.Stats_StatusIdle,
        };

        public string SampleCountText => Loc.Format("Stats_SampleCount", SampleCount);

        // ── 属性变更联动 ────────────────────────────────────────────────────

        partial void OnStateChanged(RecordingState value)
        {
            OnPropertyChanged(nameof(ToggleButtonContent));
            OnPropertyChanged(nameof(PauseButtonContent));
            OnPropertyChanged(nameof(TrayRecordingMenuText));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ShowFinalStats));
        }

        partial void OnCurrentBpmChanged(int? value) => OnPropertyChanged(nameof(CurrentText));

        partial void OnAverageBpmChanged(double? value) => OnPropertyChanged(nameof(AverageText));

        partial void OnMinBpmChanged(int? value) => OnPropertyChanged(nameof(MinText));

        partial void OnMaxBpmChanged(int? value) => OnPropertyChanged(nameof(MaxText));

        partial void OnSampleCountChanged(int value)
        {
            OnPropertyChanged(nameof(HasSamples));
            OnPropertyChanged(nameof(ShowFinalStats));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(SampleCountText));
        }

        partial void OnDisplayRecordChanged(HeartRateRecord? value) => RefreshDisplayTitle();

        partial void OnShowLastMinuteChanged(bool value) => ChartChanged?.Invoke(this, EventArgs.Empty);

        partial void OnIsStatsFloatVisibleChanged(bool value) => StatsFloatVisibilityRequested?.Invoke(this, value);

        /// <summary>请求主窗口显示/隐藏折线图悬浮窗。</summary>
        public event EventHandler<bool>? StatsFloatVisibilityRequested;

        // ── 记录管理 ────────────────────────────────────────────────────────

        /// <summary>从磁盘重新载入记录列表。</summary>
        public void ReloadRecords()
        {
            Records.Clear();
            foreach (var r in HeartRateRecordStore.Records)
                Records.Add(r);
        }

        /// <summary>重命名记录（空名回落为默认名）。</summary>
        public void RenameRecord(HeartRateRecord record, string newName)
        {
            record.Name = newName?.Trim() ?? string.Empty;
            HeartRateRecordStore.AddOrUpdate(record);
            HeartRateRecordStore.SaveNow();
            ReloadRecords();
            if (ReferenceEquals(record, DisplayRecord)) RefreshDisplayTitle();
        }

        /// <summary>删除记录；若正在会话中则不允许删除当前记录。</summary>
        public void DeleteRecord(HeartRateRecord record)
        {
            if (_active is not null && _active.Id == record.Id) return;
            HeartRateRecordStore.Remove(record.Id);
            HeartRateRecordStore.SaveNow();
            Records.Remove(record);
            if (ReferenceEquals(record, DisplayRecord))
            {
                DisplayRecord = null;
                ApplyStatsFrom(null);
            }
        }

        /// <summary>查看某条历史记录（曲线与统计切到该记录）。</summary>
        public void ViewRecord(HeartRateRecord record)
        {
            if (HasSession) return; // 会话进行中不切换展示
            DisplayRecord = record;
            ApplyStatsFrom(record);
            ChartChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>默认记录名：记录开始时间，如"记录 12-07 16:30"。</summary>
        public static string DefaultName(DateTimeOffset start) => HeartRateRecord.DefaultName(start);

        public string NameOf(HeartRateRecord record) => record.DisplayName;

        private void RefreshDisplayTitle() =>
            DisplayTitle = DisplayRecord is null ? string.Empty : NameOf(DisplayRecord);

        // ── 命令：开始 / 暂停 / 续记 / 结束 ─────────────────────────────────

        /// <summary>开始一段新记录（清空上一轮展示）。</summary>
        [RelayCommand]
        private void StartRecording()
        {
            if (HasSession) return;

            var now = DateTimeOffset.Now;
            _active = new HeartRateRecord { StartTime = now, EndTime = now };
            _pausedByDisconnect = false;

            DisplayRecord = _active;
            ApplyStatsFrom(_active);
            DurationText = "00:00";

            State = RecordingState.Recording;
            _tickTimer.Start();

            ChartChanged?.Invoke(this, EventArgs.Empty);
            RecordingStateChanged?.Invoke(this, true);
        }

        /// <summary>结束记录并落盘。</summary>
        [RelayCommand]
        private void StopRecording()
        {
            if (!HasSession) return;

            var record = _active!;
            _active = null;
            _pausedByDisconnect = false;
            _tickTimer.Stop();

            record.EndTime = record.Samples.Count > 0 ? record.Samples[^1].Time : record.StartTime;
            HeartRateRecordStore.AddOrUpdate(record);
            HeartRateRecordStore.SaveNow();
            ReloadRecords();

            // 结束后默认展示刚保存的这条记录
            var saved = Records.FirstOrDefault(r => r.Id == record.Id) ?? record;
            DisplayRecord = saved;
            ApplyStatsFrom(saved);
            UpdateDuration();

            State = RecordingState.Idle;
            ChartChanged?.Invoke(this, EventArgs.Empty);
            RecordingStateChanged?.Invoke(this, false);
        }

        /// <summary>手动暂停（保留已采数据，可随时续记）。</summary>
        [RelayCommand]
        private void PauseRecording()
        {
            if (State != RecordingState.Recording) return;
            _pausedByDisconnect = false;
            PersistActive();
            State = RecordingState.Paused;
        }

        /// <summary>续记：从暂停处继续向同一条记录追加采样点。</summary>
        [RelayCommand]
        private void ResumeRecording()
        {
            if (State != RecordingState.Paused) return;
            _pausedByDisconnect = false;
            State = RecordingState.Recording;
            _tickTimer.Start();
        }

        /// <summary>开始/结束切换（主界面按钮与托盘菜单共用）。</summary>
        [RelayCommand]
        private void ToggleRecording()
        {
            if (HasSession) StopRecording();
            else StartRecording();
        }

        /// <summary>暂停/续记切换（记录中暂停，暂停后续记）。</summary>
        [RelayCommand]
        private void TogglePause()
        {
            if (State == RecordingState.Recording) PauseRecording();
            else if (State == RecordingState.Paused) ResumeRecording();
        }

        /// <summary>断点续传：把某条已保存记录重新变成活动记录，继续往后追加采样。</summary>
        [RelayCommand]
        private void ContinueRecord(HeartRateRecord record)
        {
            if (HasSession) return;

            _active = record;
            _pausedByDisconnect = false;
            DisplayRecord = record;
            ApplyStatsFrom(record);

            State = RecordingState.Recording;
            _tickTimer.Start();

            ChartChanged?.Invoke(this, EventArgs.Empty);
            RecordingStateChanged?.Invoke(this, true);
        }

        // ── 数据源状态（断联自动暂停 / 恢复自动续记）─────────────────────────

        /// <summary>
        /// 数据源活跃状态变化（蓝牙连接 / 局域网手机推送），由 MainViewModel 转发。
        /// 断联时自动暂停，恢复连接后若此前是断联导致的暂停则自动续记。
        /// </summary>
        public void NotifySourceState(bool active)
        {
            if (_sourceActive == active) return;
            _sourceActive = active;

            if (!active)
            {
                // 数据源断开：立即清空当前读数，界面与悬浮窗不再显示旧值
                _lastValidSampleAt = null;
                if (CurrentBpm is not null)
                {
                    CurrentBpm = null;
                    LiveSampleAdded?.Invoke(this, EventArgs.Empty);
                }
                if (State == RecordingState.Recording)
                {
                    _pausedByDisconnect = true;
                    PersistActive();
                    State = RecordingState.Paused;
                }
            }
            else if (State == RecordingState.Paused && _pausedByDisconnect)
            {
                _pausedByDisconnect = false;
                State = RecordingState.Recording;
            }
        }

        // ── 数据接入 ────────────────────────────────────────────────────────

        /// <summary>心率事件来自线程池（BLE 回调 / 局域网推送），统一封送到 UI 线程。</summary>
        private void OnHeartRateReceived(object? sender, int bpm)
        {
            // 入口闸门：无效读数（0/负数/异常大值）一律丢弃，不进缓冲、不计入统计、不推给悬浮窗
            if (!HeartRateService.IsValidHeartRate(bpm)) return;

            _uiDispatcher.TryEnqueue(() =>
            {
                _lastValidSampleAt = DateTimeOffset.Now;
                CurrentBpm = bpm;
                AppendLiveSample(bpm);
                RefreshSessionRange();
                LiveSampleAdded?.Invoke(this, EventArgs.Empty);
                if (State != RecordingState.Recording) return;
                AppendSample(bpm);
            });
        }

        /// <summary>
        /// 超过阈值没有新的有效读数：把"当前心率"清空并通知悬浮窗重绘。
        /// 曲线保留已采样的历史点，但不再显示任何数值，避免旧值被当成实时数据。
        /// </summary>
        private void ExpireStaleReading()
        {
            if (CurrentBpm is null) return;
            if (_lastValidSampleAt is DateTimeOffset t && DateTimeOffset.Now - t < StaleAfter) return;
            CurrentBpm = null;
            LiveSampleAdded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>写入实时滚动缓冲（保留最近 3 分钟，绘制时再按 60 秒截取）。</summary>
        private void AppendLiveSample(int bpm)
        {
            var now = DateTimeOffset.Now;
            _live.Add(new HeartRateSample(now, bpm));
            var cutoff = now.AddSeconds(-LiveKeepSeconds);
            int drop = 0;
            while (drop < _live.Count && _live[drop].Time < cutoff) drop++;
            if (drop > 0) _live.RemoveRange(0, drop);
        }

        private void AppendSample(int bpm)
        {
            var record = _active;
            if (record is null) return;

            if (record.Samples.Count >= MaxSamples) TrimOldest(record);

            var now = DateTimeOffset.Now;
            record.Samples.Add(new HeartRateSample(now, bpm));
            record.EndTime = now;

            SampleCount = record.Samples.Count;
            AverageBpm = record.Average; // 记录期间实时平均
            MinBpm = record.Min;         // 全程最低（不是曲线窗口内的最低）
            MaxBpm = record.Max;         // 全程最高
            UpdateDuration();
            ChartChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>超出上限时丢弃最旧的一段（统计始终由剩余采样点派生，保持一致）。</summary>
        private static void TrimOldest(HeartRateRecord record)
        {
            if (record.Samples.Count <= TrimKeep) return;
            record.Samples.RemoveRange(0, record.Samples.Count - TrimKeep);
        }

        /// <summary>把活动记录写回存储（暂停/退出前调用，避免中途关闭丢数据）。</summary>
        private void PersistActive()
        {
            if (_active is null || _active.Samples.Count == 0) return;
            HeartRateRecordStore.AddOrUpdate(_active);
            HeartRateRecordStore.SaveNow();
            ReloadRecords();
        }

        /// <summary>把某条记录的统计值刷到界面。</summary>
        private void ApplyStatsFrom(HeartRateRecord? record)
        {
            if (record is null || record.Samples.Count == 0)
            {
                AverageBpm = null;
                MinBpm = null;
                MaxBpm = null;
                SampleCount = 0;
                DurationText = "00:00";
                RefreshSessionRange();
                return;
            }

            AverageBpm = record.Average;
            MinBpm = record.Min;
            MaxBpm = record.Max;
            SampleCount = record.Samples.Count;
            UpdateDuration();
            RefreshSessionRange();
        }

        private void UpdateDuration()
        {
            var record = _active ?? DisplayRecord;
            if (record is null || record.Samples.Count == 0)
            {
                if (DurationText != "00:00") DurationText = "00:00";
                return;
            }

            var span = record.Span;
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            var text = span.TotalHours >= 1
                ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
                : $"{span.Minutes:00}:{span.Seconds:00}";
            if (text != DurationText) DurationText = text;
        }

        /// <summary>当前曲线的采样快照（UI 线程调用）。开启"最近 60 秒"时按时间截取。</summary>
        public HeartRateSample[] GetDisplaySamples()
        {
            var record = DisplayRecord;
            if (record is null || record.Samples.Count == 0) return Array.Empty<HeartRateSample>();
            if (!ShowLastMinute) return record.Samples.ToArray();

            var last = record.Samples[^1].Time;
            var cutoff = last.AddSeconds(-60);
            int start = 0;
            while (start < record.Samples.Count && record.Samples[start].Time < cutoff) start++;
            if (start >= record.Samples.Count) start = record.Samples.Count - 1;
            return record.Samples.GetRange(start, record.Samples.Count - start).ToArray();
        }

        /// <summary>折线图悬浮窗用：最近 N 秒的实时采样（不受记录状态影响）。</summary>
        public HeartRateSample[] GetLiveSamples(int seconds = 60)
        {
            if (_live.Count == 0) return Array.Empty<HeartRateSample>();
            var cutoff = _live[^1].Time.AddSeconds(-seconds);
            int start = 0;
            while (start < _live.Count && _live[start].Time < cutoff) start++;
            if (start >= _live.Count) start = _live.Count - 1;
            return _live.GetRange(start, _live.Count - start).ToArray();
        }

        /// <summary>窗口关闭时退订服务事件，并把进行中的记录落盘（保留断点）。</summary>
        public void Unsubscribe()
        {
            _service.HeartRateReceived -= OnHeartRateReceived;
            _tickTimer.Stop();
            _staleTimer.Stop();
            PersistActive();
        }
    }
}
