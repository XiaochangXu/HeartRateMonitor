using System.Text.Json.Serialization;
using HeartRate.Helpers;

namespace HeartRate.Models
{
    /// <summary>一条心率采样：真实采样时刻 + bpm。</summary>
    public sealed class HeartRateSample
    {
        public DateTimeOffset Time { get; set; }
        public int Bpm { get; set; }

        public HeartRateSample() { }

        public HeartRateSample(DateTimeOffset time, int bpm)
        {
            Time = time;
            Bpm = bpm;
        }
    }

    /// <summary>
    /// 一段心率记录：可命名、可保存、可续记（断点续传）。
    /// 统计值与展示文案均由采样点派生，不单独持久化，避免与曲线数据不一致。
    /// </summary>
    public sealed class HeartRateRecord
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>用户可自定义的记录名；为空时界面回落为默认名。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>记录创建时刻（真实时间）。</summary>
        public DateTimeOffset StartTime { get; set; }

        /// <summary>最后一次采样时刻（真实时间）；续记后会被刷新。</summary>
        public DateTimeOffset EndTime { get; set; }

        public List<HeartRateSample> Samples { get; set; } = new();

        // ── 派生统计 ────────────────────────────────────────────────────────

        [JsonIgnore] public int Count => Samples.Count;

        [JsonIgnore] public double? Average => Samples.Count == 0 ? null : Samples.Average(s => s.Bpm);

        [JsonIgnore] public int? Min => Samples.Count == 0 ? null : Samples.Min(s => s.Bpm);

        [JsonIgnore] public int? Max => Samples.Count == 0 ? null : Samples.Max(s => s.Bpm);

        /// <summary>首末采样时间差（含中途暂停/断联的空档）。</summary>
        [JsonIgnore] public TimeSpan Span =>
            Samples.Count >= 2 ? Samples[^1].Time - Samples[0].Time : TimeSpan.Zero;

        // ── 展示文案 ────────────────────────────────────────────────────────

        /// <summary>默认记录名，如"记录 12-07 16:30"。</summary>
        public static string DefaultName(DateTimeOffset start) =>
            Loc.Format("Stats_DefaultName", start.ToString("MM-dd HH:mm"));

        [JsonIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName(StartTime) : Name;

        /// <summary>记录的真实起止时间。</summary>
        [JsonIgnore]
        public string TimeRangeText => Samples.Count > 0
            ? Loc.Format("Stats_TimeRange", StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                         Samples[^1].Time.ToString("HH:mm:ss"))
            : StartTime.ToString("yyyy-MM-dd HH:mm:ss");

        /// <summary>平均 / 最低 / 最高 / 采样点数摘要。</summary>
        [JsonIgnore]
        public string SummaryText => Samples.Count == 0
            ? Loc.GetString("Stats_RecordEmpty")
            : Loc.Format("Stats_RecordSummary",
                         Average!.Value.ToString("0.0"), Min!.Value, Max!.Value, Count);
    }
}
