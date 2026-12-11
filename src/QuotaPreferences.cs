using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace QuotaTrayApp
{
    internal static class AccountEmailMask
    {
        private static readonly System.Text.RegularExpressions.Regex Format =
            new System.Text.RegularExpressions.Regex(@"\A[A-Za-z0-9]{1,2}\*{3}@[A-Za-z0-9.-]{1,253}\z");

        internal static string Safe(string value, string fallback = "***")
        {
            return value != null && Format.IsMatch(value) ? value : fallback;
        }
    }

    // 服务端历史标识只在入口兼容，界面统一显示当前套餐名称。
    internal static class PlanNames
    {
        private static string Clean(string value)
        {
            return (value ?? "").Trim().ToLowerInvariant().Replace(" ", "");
        }
        internal static string Normalize(string value)
        {
            string p = Clean(value);
            switch (p)
            {
                case "prolite": case "pro100": case "pro_100": return "pro_100";
                case "pro": case "pro200": case "pro_200": return "pro_200";
                case "promax": case "pro500": case "pro_500": return "pro_500";
                case "free": case "go": case "plus": case "team": case "business": case "enterprise": case "edu": return p;
                default: return "unknown";
            }
        }
        private static bool IsToken(string value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 32) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
            }
            return true;
        }
        // 落库值：认识的套餐用规范名；没见过的合法串原样留着，
        // 这样升/降级到新命名的套餐时不会一直显示旧套餐名。
        internal static string Store(string value)
        {
            string p = Clean(value);
            string known = Normalize(p);
            if (known != "unknown") return known;
            return IsToken(p) ? p : "unknown";
        }
        internal static string Title(string value)
        {
            switch (Normalize(value))
            {
                case "pro_100": return "Pro100";
                case "pro_200": return "Pro200";
                case "pro_500": return "Pro500";
                case "plus": return "Plus";
                case "free": return "Free";
                case "go": return "Go";
                case "team": return "Team";
                case "business": return "Business";
                case "enterprise": return "Enterprise";
                case "edu": return "Edu";
            }
            string stored = Store(value);
            if (stored == "unknown") return "—";
            return Char.ToUpperInvariant(stored[0]) + stored.Substring(1);
        }
    }

    // 额度窗口的长短判定：一天及以上算长期窗口（7 天、30 天、日额度都归这一类），
    // 其余按小时显示。以前只认「大于 1440」，恰好 1 天的窗口会被当成 5 小时。
    internal static class QuotaWindow
    {
        internal const int DayMinutes = 1440;
        internal const int FiveHourMinutes = 5 * 60;
        internal const int WeeklyMinutes = 7 * DayMinutes;
        internal const double WeeklyResetToleranceSeconds = 60.0;
        internal static double WindowDeadlineTolerance(double windowMins)
        {
            return windowMins == FiveHourMinutes || windowMins == WeeklyMinutes ? WeeklyResetToleranceSeconds : 1.0;
        }
        internal static bool IsLong(double windowMins) { return windowMins >= DayMinutes; }
        internal static int Days(double windowMins) { return Math.Max(1, (int)Math.Round(windowMins / (double)DayMinutes)); }
        internal static int DisplayUsed(double used) { return Math.Max(0, Math.Min(100, (int)Math.Round(used))); }
        internal static int Remaining(double used) { return 100 - DisplayUsed(used); }
        internal static bool IsExhausted(double used) { return used == 100.0; }
        internal static bool RoundsToZeroRemaining(double used) { return used < 100.0 && Remaining(used) == 0; }
    }

    internal sealed class DailyPaceDecision
    {
        internal bool Triggered;
        internal bool Recovered;
        internal bool RecoveredEarly;
        internal bool NewWindow;
        internal double WindowStartedAt;
        internal double ReplacedDeadline;
        internal bool StateChanged;
        internal int RemainingDays;
        internal double DayStartRemaining;
        internal double CurrentRemaining;
        internal double TodayUsed;
        internal double DailyBudget;
        internal string Reason;
    }

    internal sealed class DailyPaceProgress
    {
        internal bool Available;
        internal bool FinalDay;
        internal bool LongExhausted;
        internal int RemainingPercent;
        internal double DailyBudget;
        internal double TodayUsed;
        internal double PeriodEndsAt;
        internal double ReferencePointsPerMinute;
    }

    internal sealed class QuotaActivity
    {
        internal const int MaxSampleSeconds = 120;
        internal static readonly QuotaActivity Waiting = new QuotaActivity(0, 0, TimeSpan.Zero);
        internal readonly double WindowMinutes, UsedPoints, ReferencePointsPerMinute;
        private readonly double? estimatedRate;
        private readonly double rateUncertainty;
        private readonly int? observedBand;
        internal readonly TimeSpan Elapsed;
        internal QuotaActivity(double windowMinutes, double usedPoints, TimeSpan elapsed, double referencePointsPerMinute = 0,
            double? estimatedRate = null, double rateUncertainty = 0, int? observedBand = null)
        {
            WindowMinutes = windowMinutes;
            UsedPoints = usedPoints;
            Elapsed = elapsed;
            ReferencePointsPerMinute = referencePointsPerMinute;
            this.estimatedRate = estimatedRate;
            this.rateUncertainty = rateUncertainty;
            this.observedBand = observedBand;
        }

        internal QuotaActivity WithReference(double reference)
        {
            return new QuotaActivity(WindowMinutes, UsedPoints, Elapsed, reference, estimatedRate, rateUncertainty, observedBand);
        }

        internal double PointsPerMinute
        {
            get { return estimatedRate ?? (Elapsed > TimeSpan.Zero ? UsedPoints / Elapsed.TotalMinutes : 0); }
        }

        internal int Bars
        {
            get
            {
                if (observedBand.HasValue) return observedBand.Value;
                if (Elapsed <= TimeSpan.Zero || UsedPoints <= 1e-6) return 0;
                double rate = PointsPerMinute;
                if (rate <= 1e-9) return 0;
                if (rateUncertainty > 0)
                {
                    // Whole-point readings bound the possible rate. When that range straddles
                    // the recommendation, there is no evidence to call it fast or slow.
                    double reference = ReferencePointsPerMinute > 0 && !double.IsInfinity(ReferencePointsPerMinute)
                        ? ReferencePointsPerMinute : 100.0 / WindowMinutes;
                    if (rate + rateUncertainty < reference) return 1;
                    return rate - rateUncertainty > reference ? 3 : 2;
                }
                return SpeedFor(WindowMinutes, rate, ReferencePointsPerMinute);
            }
        }

        internal static int SpeedFor(double windowMinutes, double rate, double referencePointsPerMinute = 0)
        {
            if (!QuotaWindow.IsLong(windowMinutes)) return rate < 0.5 ? 1 : rate < 4 ? 2 : 3;
            // Compare observed use against the complete recommendation period's budget,
            // never its remaining budget. Sampling and the five-hour bands stay independent.
            if (referencePointsPerMinute > 0 && !double.IsInfinity(referencePointsPerMinute))
            {
                double relativeRate = rate / referencePointsPerMinute;
                if (relativeRate < 1.0 - 1e-9) return 1;
                return relativeRate > 1.0 + 1e-9 ? 3 : 2;
            }
            // Keep the original weekly scale for precise readings without a recommendation.
            double multiple = rate * windowMinutes / 100.0;
            if (multiple <= 1.0 + 1e-9) return 1;
            return multiple <= 2.0 + 1e-9 ? 2 : 3;
        }
    }

    internal sealed class WeeklyQuotaPace
    {
        private const long WeekTicks = 7 * TimeSpan.TicksPerDay;
        private const double Epsilon = 1e-6;

        internal sealed class Checkpoint
        {
            public double Deadline, Used, Counted;
            public long ReadAt, LastPointAt, RoundAt;
            public int Points, Band;
            public bool Interrupted;

            internal Checkpoint Copy() { return (Checkpoint)MemberwiseClone(); }
        }

        private Checkpoint state;
        internal QuotaActivity Current { get; private set; }
        internal bool HasReading { get { return state != null; } }
        internal Checkpoint Save() { return state == null ? null : state.Copy(); }
        internal void Interrupt() { if (state != null) state.Interrupted = true; }
        internal void Clear() { state = null; Current = null; }

        internal void Restore(Checkpoint saved, long now)
        {
            if (saved == null || saved.ReadAt <= 0 || saved.ReadAt > now || now - saved.ReadAt > WeekTicks ||
                saved.LastPointAt <= 0 || saved.LastPointAt > saved.ReadAt || saved.RoundAt < 0 ||
                saved.RoundAt > saved.LastPointAt || (saved.Band == 0) != (saved.RoundAt == 0) ||
                saved.Band < 0 || saved.Band > 3 || saved.Points < 0 || saved.Points > 100 ||
                ((saved.Points == 0) != (saved.Band == 0)) ||
                !(saved.Counted >= 0 && saved.Used >= saved.Counted - Epsilon && saved.Used <= 100) ||
                !(saved.Deadline > 0 && saved.Deadline <= 253402300799d)) return;
            state = saved.Copy();
        }

        private static int BandFor(double fraction)
        {
            if (fraction <= 0.5 + Epsilon) return 3;
            if (fraction <= 1.0 + Epsilon) return 2;
            return fraction <= 1.5 + Epsilon ? 1 : 0;
        }

        internal void Record(WindowInfo window, long now, DateTime sampledUtc, DailyPaceProgress recommendation,
            bool newCycle, double windowStartedAt = 0, double replacedDeadline = 0)
        {
            if (window == null || window.windowMins != QuotaWindow.WeeklyMinutes ||
                !(window.used >= 0 && window.used <= 100) ||
                !(window.resetsAt > 0 && window.resetsAt <= 253402300799d))
            {
                Current = null;
                return;
            }

            bool correctedDeadline = state != null && replacedDeadline > 0 &&
                Math.Abs(replacedDeadline - state.Deadline) <= QuotaWindow.WeeklyResetToleranceSeconds;
            if (state == null || newCycle || now < state.ReadAt || now - state.ReadAt > WeekTicks ||
                (!correctedDeadline && Math.Abs(window.resetsAt - state.Deadline) > QuotaWindow.WeeklyResetToleranceSeconds) ||
                window.used + Epsilon < state.Used)
            {
                long idleSince = now;
                if (window.used <= Epsilon)
                {
                    double seconds = (sampledUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                    double origin = windowStartedAt > 0 ? windowStartedAt : window.resetsAt - QuotaWindow.WeeklyMinutes * 60d;
                    double age = seconds - origin;
                    idleSince -= TimeSpan.FromSeconds(Math.Max(0, Math.Min(TimeSpan.FromTicks(WeekTicks).TotalSeconds, age))).Ticks;
                }
                state = new Checkpoint { Deadline = window.resetsAt, Used = window.used,
                    Counted = window.used, ReadAt = now, LastPointAt = idleSince };
            }

            double reference = recommendation != null && recommendation.Available ? recommendation.ReferencePointsPerMinute : 0;
            if (!(reference > 0 && reference < double.PositiveInfinity)) reference = 100d / QuotaWindow.WeeklyMinutes;
            double gap = TimeSpan.FromTicks(now - state.LastPointAt).TotalMinutes;
            int waitingBand = BandFor(gap * reference);
            int points = (int)Math.Floor(window.used - state.Counted + Epsilon);
            if (window.used > state.Used + Epsilon && (state.Interrupted ||
                now - state.ReadAt > QuotaActivity.MaxSampleSeconds * TimeSpan.TicksPerSecond))
            {
                // We know the new balance, but not when the points were spent while readings were unavailable.
                state = new Checkpoint { Deadline = window.resetsAt, Used = window.used,
                    Counted = window.used, ReadAt = now, LastPointAt = now };
                Current = null;
                return;
            }
            if (points > 0)
            {
                bool canContinue = state.Band > 0 && waitingBand > 0;
                if (canContinue)
                {
                    state.Points += points;
                    state.Band = BandFor(gap * reference / points);
                }
                else
                {
                    state.RoundAt = now;
                    state.Points = points;
                    state.Band = 1;
                }
                state.Counted = Math.Min(window.used, state.Counted + points);
                state.LastPointAt = now;
            }
            else if (waitingBand == 0)
            {
                state.RoundAt = 0;
                state.Points = state.Band = 0;
            }
            else state.Band = Math.Min(state.Band, waitingBand);

            state.Used = window.used;
            state.ReadAt = now;
            state.Deadline = window.resetsAt;
            state.Interrupted = false;
            long start = state.Band == 0 ? state.LastPointAt : state.RoundAt;
            Current = new QuotaActivity(window.windowMins, state.Points,
                TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMinute, Math.Min(WeekTicks, now - start))),
                reference, observedBand: state.Band);
        }
    }

    internal sealed class QuotaActivitySeries
    {
        internal const int MaxWindowSeconds = 3600;
        internal static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(MaxWindowSeconds);
        // At the nominal weekly pace a whole point takes about 101 minutes to appear.
        private static readonly TimeSpan WholePointWindow = TimeSpan.FromHours(4);
        private const double FullWeightMinutes = 15;
        private sealed class Sample
        {
            internal TimeSpan Time;
            internal double Used;
        }

        internal sealed class SavedPoint
        {
            public long UtcTicks;
            public double Used;
        }

        internal sealed class SavedSeries
        {
            public long LastChangeTicks, WindowStartTicks;
            public int TargetSeconds;
            public bool Paused;
            public SavedPoint[] Points;
        }

        private readonly LinkedList<Sample> samples = new LinkedList<Sample>();
        private readonly bool weekly;
        private TimeSpan lastChange, windowStartedAt;
        private int targetSeconds;
        private bool paused;

        internal QuotaActivitySeries(bool weekly = false)
        {
            this.weekly = weekly;
        }

        internal SavedSeries Capture(long epochTicks)
        {
            if (samples.Count == 0) return null;
            var points = new SavedPoint[samples.Count];
            int index = 0;
            foreach (Sample sample in samples)
                points[index++] = new SavedPoint { UtcTicks = epochTicks + sample.Time.Ticks, Used = sample.Used };
            return new SavedSeries
            {
                LastChangeTicks = epochTicks + lastChange.Ticks,
                WindowStartTicks = epochTicks + windowStartedAt.Ticks,
                TargetSeconds = targetSeconds, Paused = paused, Points = points
            };
        }

        internal bool Restore(SavedSeries saved, long epochTicks, long nowTicks, long latestTicks, double latestUsed)
        {
            TimeSpan retention = weekly ? WholePointWindow : MaxWindow;
            if (saved == null || saved.Points == null || saved.Points.Length == 0 ||
                saved.Points.Length > retention.TotalSeconds / PollCadencePolicy.MinCooldownSeconds + 1 ||
                saved.LastChangeTicks <= 0 || saved.LastChangeTicks > latestTicks ||
                saved.WindowStartTicks <= 0 || saved.WindowStartTicks > latestTicks ||
                (saved.TargetSeconds != 30 && saved.TargetSeconds != 60 && saved.TargetSeconds != 300 &&
                    saved.TargetSeconds != MaxWindowSeconds)) return false;

            var restored = new List<Sample>();
            long lastTicks = 0;
            double lastUsed = 0;
            foreach (SavedPoint point in saved.Points)
            {
                if (point == null || point.UtcTicks <= lastTicks || point.UtcTicks > latestTicks ||
                    !(point.Used >= lastUsed && point.Used <= 100)) return false;
                lastTicks = point.UtcTicks;
                lastUsed = point.Used;
                if (nowTicks - lastTicks <= retention.Ticks)
                    restored.Add(new Sample { Time = TimeSpan.FromTicks(lastTicks - epochTicks), Used = lastUsed });
            }
            if (restored.Count == 0 || lastTicks != latestTicks || lastUsed != latestUsed) return false;
            samples.Clear();
            foreach (Sample point in restored) samples.AddLast(point);
            lastChange = TimeSpan.FromTicks(saved.LastChangeTicks - epochTicks);
            windowStartedAt = TimeSpan.FromTicks(saved.WindowStartTicks - epochTicks);
            targetSeconds = saved.TargetSeconds;
            paused = saved.Paused;
            return true;
        }

        internal QuotaActivity Record(WindowInfo window, TimeSpan now, TimeSpan elapsed, bool comparable, double delta)
        {
            if (window == null || !comparable || (elapsed.TotalSeconds > QuotaActivity.MaxSampleSeconds && delta > 1e-6))
            {
                samples.Clear();
                lastChange = windowStartedAt = now;
                targetSeconds = MaxWindowSeconds;
                if (window != null) samples.AddLast(new Sample { Time = now, Used = window.used });
                return null;
            }

            if (weekly) return RecordWeekly(window, now, delta);

            if (delta > 1e-6)
            {
                paused = false;
                lastChange = now;
                double rate = delta / elapsed.TotalMinutes;
                int speed = QuotaActivity.SpeedFor(window.windowMins, rate);
                int nextTarget = rate >= 5 ? 30 : speed == 3 ? 60 : speed == 2 ? 300 : MaxWindowSeconds;
                if (nextTarget > targetSeconds) windowStartedAt = now - elapsed;
                targetSeconds = nextTarget;
            }
            else if (paused || (now - lastChange).TotalSeconds >= MaxWindowSeconds)
            {
                // Keep a baseline for the next change, without publishing a stale zero-rate window.
                paused = true;
                samples.Clear();
                samples.AddLast(new Sample { Time = now, Used = window.used });
                return null;
            }
            else if ((now - lastChange).TotalSeconds >= targetSeconds)
            {
                targetSeconds = MaxWindowSeconds;
                windowStartedAt = lastChange;
            }

            while (samples.First != null && (now - samples.First.Value.Time).TotalSeconds > MaxWindowSeconds)
                samples.RemoveFirst();
            Sample start = samples.Last == null ? null : samples.Last.Value;
            for (var node = samples.First; node != null; node = node.Next)
                if (node.Value.Time >= windowStartedAt && (now - node.Value.Time).TotalSeconds <= targetSeconds) { start = node.Value; break; }
            samples.AddLast(new Sample { Time = now, Used = window.used });
            return start == null ? null : new QuotaActivity(window.windowMins, window.used - start.Used, now - start.Time);
        }

        private QuotaActivity RecordWeekly(WindowInfo window, TimeSpan now, double delta)
        {
            if (delta > 1e-6) lastChange = now;
            while (samples.First != null && now - samples.First.Value.Time > WholePointWindow)
                samples.RemoveFirst();
            var latest = new Sample { Time = now, Used = window.used };
            if (samples.Count >= 2 && samples.Last.Previous.Value.Used == latest.Used && samples.Last.Value.Used == latest.Used &&
                now - samples.Last.Previous.Value.Time <= TimeSpan.FromMinutes(1))
                samples.RemoveLast(); // retain at least one point per minute on a flat stretch
            samples.AddLast(latest);

            bool wholePoints = true;
            for (var node = samples.Last; node != null; node = node.Previous)
            {
                if (now - node.Value.Time > MaxWindow) break;
                if (Math.Abs(node.Value.Used - Math.Round(node.Value.Used)) <= 1e-6) continue;
                wholePoints = false;
                break;
            }

            TimeSpan lookback = wholePoints ? WholePointWindow : MaxWindow;
            while (samples.First.Next != null && now - samples.First.Value.Time > lookback)
                samples.RemoveFirst();
            var start = samples.First;
            if (start.Next == null || now - lastChange >= lookback) return null;

            double weightedPoints = 0, weightedMinutes = 0;
            double limit = lookback.TotalMinutes;
            for (var point = start; point.Next != null; point = point.Next)
            {
                Sample older = point.Value, newer = point.Next.Value;
                double ageAfter = (now - older.Time).TotalMinutes;
                double ageBefore = (now - newer.Time).TotalMinutes;
                // Integrate the age weight across the interval where the change was observed.
                double minutes = WeightedMinutes(ageAfter, limit) - WeightedMinutes(ageBefore, limit);
                weightedMinutes += minutes;
                weightedPoints += (newer.Used - older.Used) * minutes / (ageAfter - ageBefore);
            }

            double observed = latest.Used - start.Value.Used;
            double rate = wholePoints && observed <= 1 + 1e-6 ? 0 : weightedPoints / weightedMinutes;
            double uncertainty = wholePoints ? 1 / weightedMinutes : 0;
            return new QuotaActivity(window.windowMins, observed, now - start.Value.Time, 0, rate, uncertainty);
        }

        private static double WeightedMinutes(double age, double limit)
        {
            double taperAge = Math.Max(0, age - FullWeightMinutes);
            return age - taperAge * taperAge / (2 * (limit - FullWeightMinutes));
        }
    }

    internal sealed class QuotaActivities
    {
        internal static readonly QuotaActivities Empty = new QuotaActivities(null, null);
        internal readonly QuotaActivity Short, Long;

        internal QuotaActivities(QuotaActivity shortWindow, QuotaActivity longWindow)
        {
            Short = shortWindow;
            Long = longWindow;
        }

        internal QuotaActivity For(bool longWindow) { return (longWindow ? Long : Short) ?? QuotaActivity.Waiting; }

        internal QuotaActivities WithWeeklyReference(DailyPaceProgress progress)
        {
            double reference = progress != null && progress.Available ? progress.ReferencePointsPerMinute : 0;
            return new QuotaActivities(Short, Long == null ? null :
                Long.WithReference(reference));
        }
    }

    // 每个账号单独按相邻有效样本的实际时间计算消耗速率。
    internal sealed class PollCadencePolicy
    {
        internal const int FastSeconds = 10;
        internal const int ActiveSeconds = 15;
        internal const int NormalSeconds = 30;
        internal const int IdleSeconds = 60;
        internal const int MinCooldownSeconds = 5;
        // 接近 30 秒 / 15 秒时下降 2 个百分点即可调档，给轮询计时和响应耗时变化留一点余量。
        private const double ActivePointsPerMinute = 3.75;
        private const double FastPointsPerMinute = 7.5;

        private WindowInfo previousShort, previousLong;
        private readonly QuotaActivitySeries shortHistory = new QuotaActivitySeries();
        private readonly QuotaActivitySeries longHistory = new QuotaActivitySeries(true);
        private TimeSpan observedAt, lastConsumption;
        private int interval = NormalSeconds;

        internal sealed class SavedActivity
        {
            public long ObservedTicks, LastConsumptionTicks;
            public int Interval;
            public WindowInfo ShortWindow, LongWindow;
            public QuotaActivitySeries.SavedSeries ShortSeries, LongSeries;
            public WeeklyQuotaPace.Checkpoint WeeklyPace;
        }

        internal SavedActivity CaptureActivity(long epochTicks)
        {
            return new SavedActivity
            {
                ObservedTicks = epochTicks + observedAt.Ticks,
                LastConsumptionTicks = epochTicks + lastConsumption.Ticks,
                Interval = interval,
                ShortWindow = previousShort, LongWindow = previousLong,
                ShortSeries = shortHistory.Capture(epochTicks), LongSeries = longHistory.Capture(epochTicks)
            };
        }

        internal void RestoreActivity(SavedActivity saved, long epochTicks, TimeSpan now)
        {
            long nowTicks = epochTicks + now.Ticks;
            if (saved == null || saved.ObservedTicks <= 0 || saved.ObservedTicks > nowTicks ||
                nowTicks - saved.ObservedTicks > QuotaActivitySeries.MaxWindow.Ticks) return;

            if (saved.ShortWindow != null && shortHistory.Restore(saved.ShortSeries, epochTicks,
                nowTicks, saved.ObservedTicks, saved.ShortWindow.used)) previousShort = saved.ShortWindow;
            if (saved.LongWindow != null && longHistory.Restore(saved.LongSeries, epochTicks,
                nowTicks, saved.ObservedTicks, saved.LongWindow.used)) previousLong = saved.LongWindow;
            if (previousShort == null && previousLong == null) return;
            observedAt = TimeSpan.FromTicks(saved.ObservedTicks - epochTicks);
            lastConsumption = saved.LastConsumptionTicks > 0 && saved.LastConsumptionTicks <= saved.ObservedTicks
                ? TimeSpan.FromTicks(saved.LastConsumptionTicks - epochTicks) : observedAt;
            if (saved.Interval == FastSeconds || saved.Interval == ActiveSeconds ||
                saved.Interval == NormalSeconds || saved.Interval == IdleSeconds) interval = saved.Interval;
        }

        private static bool SameWindow(WindowInfo previous, WindowInfo current)
        {
            if (previous == null || current == null || previous.windowMins != current.windowMins || !(current.used >= previous.used))
                return false;
            if (previous.resetsAt == 0 || current.resetsAt == 0) return previous.resetsAt == current.resetsAt;
            return previous.resetsAt > 0 && current.resetsAt > 0 &&
                Math.Abs(previous.resetsAt - current.resetsAt) <= QuotaWindow.WindowDeadlineTolerance(current.windowMins);
        }

        internal QuotaActivities Activities { get; private set; }

        internal static int BurnBand(double pointsPerMinute)
        {
            if (pointsPerMinute >= FastPointsPerMinute) return 3;
            if (pointsPerMinute >= ActivePointsPerMinute) return 2;
            return pointsPerMinute > 1e-6 ? 1 : 0;
        }

        internal int RecordSample(WindowInfo shortWindow, WindowInfo longWindow, TimeSpan now)
        {
            TimeSpan elapsed = now - observedAt;
            bool shortComparable = elapsed > TimeSpan.Zero && SameWindow(previousShort, shortWindow);
            bool longComparable = elapsed > TimeSpan.Zero && SameWindow(previousLong, longWindow);
            double shortDelta = shortComparable ? shortWindow.used - previousShort.used : 0;
            double longDelta = longComparable ? longWindow.used - previousLong.used : 0;
            double used = Math.Max(shortDelta, longDelta);
            QuotaActivity shortActivity = shortHistory.Record(shortWindow, now, elapsed, shortComparable, shortDelta);
            QuotaActivity longActivity = longHistory.Record(longWindow, now, elapsed, longComparable, longDelta);
            Activities = shortActivity == null && longActivity == null ? null : new QuotaActivities(shortActivity, longActivity);
            previousShort = shortWindow;
            previousLong = longWindow;
            observedAt = now;

            int band = BurnBand(elapsed > TimeSpan.Zero ? used / elapsed.TotalMinutes : 0);
            if (band > 0)
            {
                lastConsumption = now;
                interval = band == 3 ? FastSeconds : band == 2 ? ActiveSeconds : NormalSeconds;
            }
            else if (!shortComparable && !longComparable)
            {
                lastConsumption = now;
                interval = NormalSeconds;
            }
            else
            {
                double idleFor = (now - lastConsumption).TotalSeconds;
                if (idleFor >= IdleSeconds) interval = IdleSeconds;
                else if (idleFor >= NormalSeconds) interval = Math.Max(interval, NormalSeconds);
                else if (idleFor >= ActiveSeconds) interval = Math.Max(interval, ActiveSeconds);
            }
            return interval;
        }

        internal void ClearSample()
        {
            previousShort = previousLong = null;
            Activities = null;
        }
    }

    internal enum PollQueryOutcome
    {
        Success, Cancelled, AccountFailure, RuntimeUnavailable, Timeout, NetworkUnavailable, ServiceFailure, TransientQueryFailure
    }

    // 各账号有独立退避。共享预算只因可能影响整个服务的故障退避。
    internal sealed class PollQuerySchedule
    {
        private readonly bool shared;
        private int consecutiveFailures;
        private TimeSpan retryAt, requestAt;
        private PollQueryOutcome lastFailure;
        internal TimeSpan Due { get; private set; }

        internal PollQuerySchedule(bool shared = false) { this.shared = shared; }

        internal bool CanQuery(TimeSpan now, bool requested = false, bool manual = false)
        {
            if (now >= Due) return true;
            if (now < requestAt || !requested) return false;
            return now >= retryAt || (manual && !IsRateLimited(now));
        }

        internal bool IsRateLimited(TimeSpan now) { return lastFailure == PollQueryOutcome.ServiceFailure && now < retryAt; }

        internal void RetryAfterNetworkRecovery()
        {
            if (lastFailure != PollQueryOutcome.NetworkUnavailable || retryAt == TimeSpan.Zero) return;
            retryAt = TimeSpan.Zero;
            Due = requestAt;
        }

        internal void Record(TimeSpan started, TimeSpan finished, int intervalSeconds, PollQueryOutcome outcome)
        {
            if (shared) intervalSeconds = Math.Max(intervalSeconds, PollCadencePolicy.FastSeconds);
            TimeSpan fromStart = started.Add(TimeSpan.FromSeconds(intervalSeconds));
            TimeSpan fromFinish = finished.Add(TimeSpan.FromSeconds(PollCadencePolicy.MinCooldownSeconds));
            TimeSpan nextRegularDue = fromStart > fromFinish ? fromStart : fromFinish;
            requestAt = shared ? nextRegularDue : fromFinish;

            if (outcome == PollQueryOutcome.Cancelled || (shared &&
                (outcome == PollQueryOutcome.AccountFailure || outcome == PollQueryOutcome.RuntimeUnavailable ||
                outcome == PollQueryOutcome.TransientQueryFailure)))
            {
                Due = retryAt > nextRegularDue ? retryAt : nextRegularDue;
                return;
            }

            if (outcome == PollQueryOutcome.TransientQueryFailure)
            {
                consecutiveFailures = lastFailure == outcome ? Math.Min(consecutiveFailures + 1, 3) : 1;
                lastFailure = outcome;
                Due = retryAt = finished.Add(TimeSpan.FromSeconds(PollCadencePolicy.FastSeconds * consecutiveFailures));
                return;
            }
            if (lastFailure == PollQueryOutcome.TransientQueryFailure) consecutiveFailures = 0;
            lastFailure = outcome;
            if (outcome == PollQueryOutcome.RuntimeUnavailable)
            {
                consecutiveFailures = 0;
                retryAt = Due = finished.Add(TimeSpan.FromSeconds(PollCadencePolicy.NormalSeconds));
                return;
            }
            if (outcome == PollQueryOutcome.Success)
            {
                consecutiveFailures = 0;
                retryAt = TimeSpan.Zero;
                Due = nextRegularDue;
                return;
            }

            consecutiveFailures = Math.Min(consecutiveFailures + 1, 4);
            int backoff = Math.Min(300, PollCadencePolicy.IdleSeconds * (1 << (consecutiveFailures - 1)));
            retryAt = Due = finished.Add(TimeSpan.FromSeconds(backoff));
        }
    }

    internal sealed class DailyPaceSlotState
    {
        internal double CycleResetsAt;
        internal double PeriodOriginAt;
        internal string Identity = "";
        internal double LastWeeklyReadAt;
        internal double LastWeeklyResetsAt;
        internal double LastWeeklyUsed;
        internal string DayKey = "";
        internal double DayStartRemaining;
        internal string NotifiedDayKey = "";
    }

    // 7 天（及更长）周期的「推荐用量提醒」动态节奏追踪。
    // Plus 与 Pro 共用同一套标准；耗尽（0%）及最后不足 24 小时不触发，每日每账号最多提醒一次。
    internal sealed class DailyPaceTracker
    {
        private const double CycleResetToleranceSeconds = QuotaWindow.WeeklyResetToleranceSeconds;
        private const double SecondsPerDay = 86400.0;
        private const double LatestUnixTime = 253402300799;
        private const string PeriodKeyPrefix = "cycle-day:";
        private readonly Dictionary<string, DailyPaceSlotState> states = new Dictionary<string, DailyPaceSlotState>(StringComparer.Ordinal);
        private string storageRoot;

        internal DailyPaceSlotState SnapshotState(string slot)
        {
            DailyPaceSlotState state;
            if (!states.TryGetValue(SafeSlot(slot), out state)) return null;
            return new DailyPaceSlotState
            {
                CycleResetsAt = state.CycleResetsAt,
                PeriodOriginAt = state.PeriodOriginAt,
                Identity = state.Identity,
                LastWeeklyReadAt = state.LastWeeklyReadAt,
                LastWeeklyResetsAt = state.LastWeeklyResetsAt,
                LastWeeklyUsed = state.LastWeeklyUsed,
                DayKey = state.DayKey,
                DayStartRemaining = state.DayStartRemaining,
                NotifiedDayKey = state.NotifiedDayKey
            };
        }

        internal void SeedState(string slot, double cycleResetsAt, string dayKey, double dayStartRemaining, string notifiedDayKey)
        {
            states[SafeSlot(slot)] = new DailyPaceSlotState
            {
                CycleResetsAt = cycleResetsAt,
                DayKey = dayKey ?? "",
                DayStartRemaining = Math.Max(0.0, Math.Min(100.0, dayStartRemaining)),
                NotifiedDayKey = notifiedDayKey ?? ""
            };
            SaveIfConfigured();
        }

        internal void ResetSlot(string slot)
        {
            if (states.Remove(SafeSlot(slot))) SaveIfConfigured();
        }

        internal void Clear()
        {
            if (states.Count == 0) return;
            states.Clear();
            SaveIfConfigured();
        }

        internal static string PeriodKey(int remainingDays)
        {
            return PeriodKeyPrefix + remainingDays.ToString(CultureInfo.InvariantCulture);
        }

        private struct PacePeriod
        {
            internal int DaysLeft;
            internal double StartsAt, EndsAt;
        }

        private static bool ValidResetTime(double value) { return value > 0 && value <= LatestUnixTime; }

        private static bool ValidUsed(double value) { return value >= 0 && value <= 100; }

        private static PacePeriod Period(double resetAt, double originAt, double now)
        {
            if (resetAt <= now) return new PacePeriod();
            double origin = originAt > 0 ? originAt : resetAt;
            double start = origin + Math.Floor((now - origin) / SecondsPerDay) * SecondsPerDay;
            return new PacePeriod
            {
                DaysLeft = (int)Math.Ceiling((resetAt - start) / SecondsPerDay),
                StartsAt = start,
                EndsAt = Math.Min(resetAt, start + SecondsPerDay)
            };
        }

        private static string PeriodKey(PacePeriod period, double originAt)
        {
            return originAt > 0 ? PeriodKeyPrefix + "at-" + period.StartsAt.ToString("R", CultureInfo.InvariantCulture)
                : PeriodKey(period.DaysLeft);
        }

        private static bool SameCycle(DailyPaceSlotState state, double resetsAt)
        {
            return state != null && state.CycleResetsAt > 0.0 &&
                Math.Abs(resetsAt - state.CycleResetsAt) <= CycleResetToleranceSeconds &&
                state.DayKey.StartsWith(PeriodKeyPrefix, StringComparison.Ordinal);
        }

        internal DailyPaceDecision Evaluate(string slot, bool enabled, double used, double resetsAt, DateTimeOffset nowUtc)
        {
            return Evaluate(slot, enabled, new WindowInfo { used = used, resetsAt = resetsAt }, nowUtc, null);
        }

        internal DailyPaceDecision Evaluate(string slot, bool enabled, WindowInfo window, DateTimeOffset sampledAt,
            string identity, WindowInfo legacyWeeklySample = null)
        {
            string safeSlot = SafeSlot(slot);
            var decision = new DailyPaceDecision { Reason = "invalid" };
            if (window == null || !ValidUsed(window.used)) return decision;
            double used = window.used;
            double remaining = 100.0 - used;
            decision.CurrentRemaining = remaining;
            double now = sampledAt.ToUnixTimeSeconds();
            identity = identity ?? "";

            DailyPaceSlotState state;
            states.TryGetValue(safeSlot, out state);
            // A five-field record is an older recommendation baseline with no identity or sample history.
            if (state != null && state.Identity.Length > 0 && state.Identity != identity) state = null;
            bool weekly = identity.Length > 0 && window.windowMins == QuotaWindow.WeeklyMinutes;
            double previousAt = 0, previousReset = 0, previousUsed = 0;
            if (weekly && state != null && state.Identity == identity)
            {
                previousAt = state.LastWeeklyReadAt;
                previousReset = state.LastWeeklyResetsAt;
                previousUsed = state.LastWeeklyUsed;
            }
            else if (weekly && legacyWeeklySample != null && legacyWeeklySample.windowMins == QuotaWindow.WeeklyMinutes)
            {
                previousReset = legacyWeeklySample.resetsAt;
                previousUsed = legacyWeeklySample.used;
            }
            if (previousAt > now) return decision;

            double resetsAt = ValidResetTime(window.resetsAt) ? window.resetsAt : previousReset;
            if (!ValidResetTime(resetsAt)) return decision;
            bool sameCycle = SameCycle(state, resetsAt);
            double resetAt = sameCycle ? state.CycleResetsAt : resetsAt;
            const double weeklySeconds = QuotaWindow.WeeklyMinutes * 60.0;
            double serverStart = window.resetsAt - weeklySeconds;
            // The confirmed refill can arrive before the server replaces the old deadline.
            bool delayedResetClock = weekly && state != null && state.PeriodOriginAt > 0 &&
                ValidResetTime(window.resetsAt) && Math.Abs(serverStart - state.PeriodOriginAt) <= CycleResetToleranceSeconds &&
                Math.Abs(state.CycleResetsAt - window.resetsAt) > CycleResetToleranceSeconds;
            if (delayedResetClock) decision.ReplacedDeadline = previousReset;
            double originAt = state != null && (now < state.CycleResetsAt || delayedResetClock) ? state.PeriodOriginAt : 0;

            bool knownNewWindow = weekly && !delayedResetClock && previousAt > 0 && ValidResetTime(window.resetsAt) &&
                window.resetsAt > previousReset + CycleResetToleranceSeconds &&
                serverStart > previousAt && serverStart <= now;
            decision.Recovered = weekly && !delayedResetClock && ValidResetTime(previousReset) &&
                ValidUsed(previousUsed) && previousUsed > 0 && (used == 0 || knownNewWindow);
            decision.NewWindow = knownNewWindow || decision.Recovered;
            if (decision.NewWindow)
            {
                double windowStart = knownNewWindow ? serverStart : now;
                decision.WindowStartedAt = windowStart;
                bool startedEarly = windowStart < previousReset;
                decision.RecoveredEarly = decision.Recovered && startedEarly;
                originAt = startedEarly ? windowStart : 0;
                resetAt = resetsAt;
            }

            PacePeriod period = Period(resetAt, originAt, now);
            if (state == null)
            {
                state = new DailyPaceSlotState();
                states[safeSlot] = state;
            }

            bool observationChanged = state.Identity != identity || state.LastWeeklyReadAt != (weekly ? now : 0) ||
                (weekly && (state.LastWeeklyUsed != used || state.LastWeeklyResetsAt != resetsAt));
            state.Identity = identity;
            state.LastWeeklyReadAt = weekly ? now : 0;
            state.LastWeeklyUsed = weekly ? used : 0;
            state.LastWeeklyResetsAt = weekly ? resetsAt : 0;
            if (period.DaysLeft == 0)
            {
                if (observationChanged) SaveIfConfigured();
                return decision;
            }

            string dayKey = PeriodKey(period, originAt);
            bool keepOrigin = originAt > 0 && originAt == state.PeriodOriginAt;
            if (decision.NewWindow || (!sameCycle && !keepOrigin) || state.DayKey != dayKey)
            {
                state.CycleResetsAt = resetAt;
                state.PeriodOriginAt = originAt;
                state.DayKey = dayKey;
                // The first 24 hours of a known new window include any use before reconnecting.
                state.DayStartRemaining = knownNewWindow && now - serverStart < SecondsPerDay
                    ? 100.0 : remaining;
                state.NotifiedDayKey = "";
                decision.StateChanged = true;
            }
            else if (remaining > state.DayStartRemaining)
            {
                state.DayStartRemaining = remaining;
                decision.StateChanged = true;
            }
            if (resetAt != state.CycleResetsAt)
            {
                state.CycleResetsAt = resetAt;
                decision.StateChanged = true;
            }

            decision.DayStartRemaining = state.DayStartRemaining;
            decision.TodayUsed = Math.Max(0.0, state.DayStartRemaining - remaining);

            double dailyBudget = state.DayStartRemaining / period.DaysLeft;
            decision.RemainingDays = period.DaysLeft;
            decision.DailyBudget = dailyBudget;

            if (!enabled) decision.Reason = "disabled";
            else if (QuotaWindow.IsExhausted(used)) decision.Reason = "exhausted";
            else if (resetAt - now <= SecondsPerDay) decision.Reason = "final_day";
            else if (state.NotifiedDayKey == dayKey) decision.Reason = "already_notified";
            else if (dailyBudget > 0.0 && decision.TodayUsed + 1e-6 >= dailyBudget)
            {
                state.NotifiedDayKey = dayKey;
                decision.Triggered = true;
                decision.StateChanged = true;
                decision.Reason = "triggered";
            }
            else decision.Reason = "below_budget";
            if (decision.StateChanged || observationChanged) SaveIfConfigured();
            return decision;
        }

        // 只读计算今日推荐用量剩余比例，不修改状态也不写盘。
        internal DailyPaceProgress Progress(string slot, WindowInfo longWindow, DateTimeOffset nowUtc)
        {
            if (longWindow == null || !ValidUsed(longWindow.used)) return new DailyPaceProgress { Available = false };
            DailyPaceSlotState state;
            states.TryGetValue(SafeSlot(slot), out state);
            double resetsAt = longWindow.resetsAt;
            if (!ValidResetTime(resetsAt) && state != null) resetsAt = state.LastWeeklyResetsAt;
            if (!ValidResetTime(resetsAt)) return new DailyPaceProgress { Available = false };
            bool sameCycle = SameCycle(state, resetsAt);
            double resetAt = sameCycle ? state.CycleResetsAt : resetsAt;
            double originAt = sameCycle ? state.PeriodOriginAt : 0;
            PacePeriod period = Period(resetAt, originAt, nowUtc.ToUnixTimeSeconds());
            if (period.DaysLeft == 0) return new DailyPaceProgress { Available = false };
            double remaining = Math.Max(0.0, Math.Min(100.0, 100.0 - longWindow.used));

            double dayStartRemaining = remaining;
            if (sameCycle && state.DayKey == PeriodKey(period, originAt))
                dayStartRemaining = Math.Max(state.DayStartRemaining, remaining);
            double dailyBudget = dayStartRemaining / period.DaysLeft;
            double reference = dailyBudget / ((period.EndsAt - period.StartsAt) / 60.0);
            if (QuotaWindow.IsExhausted(longWindow.used))
            {
                return new DailyPaceProgress
                {
                    Available = true,
                    LongExhausted = true,
                    PeriodEndsAt = period.EndsAt,
                    ReferencePointsPerMinute = reference,
                    RemainingPercent = 0,
                    DailyBudget = 0.0,
                    TodayUsed = 0.0
                };
            }

            double todayUsed = Math.Max(0.0, dayStartRemaining - remaining);
            if (period.DaysLeft == 1)
            {
                double budget = dayStartRemaining;
                int pct = budget <= 0.0 ? 0 : (int)Math.Round(Math.Max(0.0, Math.Min(1.0, remaining / budget)) * 100.0);
                return new DailyPaceProgress
                {
                    Available = true,
                    FinalDay = true,
                    PeriodEndsAt = period.EndsAt,
                    ReferencePointsPerMinute = reference,
                    RemainingPercent = pct,
                    DailyBudget = budget,
                    TodayUsed = todayUsed
                };
            }

            int remainingPercent = (dailyBudget <= 0.0 || todayUsed + 1e-6 >= dailyBudget)
                ? 0
                : Math.Max(0, Math.Min(100, (int)Math.Round(((dailyBudget - todayUsed) / dailyBudget) * 100.0)));

            return new DailyPaceProgress
            {
                Available = true,
                FinalDay = false,
                PeriodEndsAt = period.EndsAt,
                ReferencePointsPerMinute = reference,
                RemainingPercent = remainingPercent,
                DailyBudget = dailyBudget,
                TodayUsed = todayUsed
            };
        }

        internal static DailyPaceTracker Load(string root)
        {
            var tracker = new DailyPaceTracker { storageRoot = root };
            if (string.IsNullOrEmpty(root)) return tracker;
            try
            {
                string path = Path.Combine(root, "daily-pace-state.txt");
                if (!File.Exists(path)) return tracker;
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 5) continue;
                    double resetsAt, dayStart;
                    if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out resetsAt) ||
                        !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out dayStart))
                        continue;
                    var state = new DailyPaceSlotState
                    {
                        CycleResetsAt = resetsAt,
                        DayKey = parts[2],
                        DayStartRemaining = Math.Max(0.0, Math.Min(100.0, dayStart)),
                        NotifiedDayKey = parts[4]
                    };
                    double origin, sampledAt, previousReset, previousUsed;
                    if (parts.Length >= 10 &&
                        double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out origin) &&
                        double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out sampledAt) &&
                        double.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out previousReset) &&
                        double.TryParse(parts[9], NumberStyles.Float, CultureInfo.InvariantCulture, out previousUsed))
                    {
                        if (ValidResetTime(origin) && origin < resetsAt) state.PeriodOriginAt = origin;
                        state.Identity = parts[6];
                        if (ValidResetTime(sampledAt) && ValidResetTime(previousReset) && ValidUsed(previousUsed))
                        {
                            state.LastWeeklyReadAt = sampledAt;
                            state.LastWeeklyResetsAt = previousReset;
                            state.LastWeeklyUsed = previousUsed;
                        }
                    }
                    tracker.states[SafeSlot(parts[0])] = state;
                }
            }
            catch { }
            return tracker;
        }

        internal bool Save(string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            string temp = null;
            try
            {
                Directory.CreateDirectory(root);
                var sb = new StringBuilder();
                var keys = new List<string>(states.Keys);
                keys.Sort(StringComparer.Ordinal);
                foreach (string key in keys)
                {
                    DailyPaceSlotState s = states[key];
                    sb.Append(key).Append('|')
                      .Append(s.CycleResetsAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(SanitizeField(s.DayKey)).Append('|')
                      .Append(s.DayStartRemaining.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(SanitizeField(s.NotifiedDayKey)).Append('|')
                      .Append(s.PeriodOriginAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(SanitizeField(s.Identity)).Append('|')
                      .Append(s.LastWeeklyReadAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.LastWeeklyResetsAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                      .Append(s.LastWeeklyUsed.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
                }
                string target = Path.Combine(root, "daily-pace-state.txt");
                temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(target)) File.Replace(temp, target, null);
                else File.Move(temp, target);
                return true;
            }
            catch { return false; }
            finally
            {
                if (temp != null && File.Exists(temp)) try { File.Delete(temp); } catch { }
            }
        }

        private void SaveIfConfigured()
        {
            if (!string.IsNullOrEmpty(storageRoot)) Save(storageRoot);
        }

        private static string SafeSlot(string slot) { return string.IsNullOrEmpty(slot) ? "single" : slot; }
        private static string SanitizeField(string value) { return string.IsNullOrEmpty(value) ? "" : value.Replace("|", "").Replace("\r", "").Replace("\n", ""); }
    }

    internal sealed class ResetCreditDecision
    {
        internal bool Initialized;
        internal bool StateChanged;
        internal bool NewCreditTriggered;
        internal bool ExpiringTriggered;
        internal int AvailableCount;
        internal int NewCreditCount;
        internal int ExpiringCount;
        internal double SoonestExpiresAt;
        internal double NewCreditExpiresAt;
        internal double ExpiringSoonestAt;
        internal readonly List<string> ExpiringIds = new List<string>();
        internal string Reason = "";
    }

    internal sealed class ResetCreditSlotState
    {
        internal bool Initialized;
        internal int LastKnownCount;
        internal int UnidentifiedCount;
        internal readonly HashSet<string> KnownIds = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> ExpiringNotifiedIds = new HashSet<string>(StringComparer.Ordinal);
    }

    // 仅只读跟踪重置券张数与过期时间，绝不自动核销；首轮静默建基线，新券或 24 小时内临期才提醒。
    internal sealed class ResetCreditTracker
    {
        internal const double ExpiringSoonSeconds = 24.0 * 3600.0;
        internal const int DetailIntervalMinutes = 15;

        private readonly Dictionary<string, ResetCreditSlotState> states =
            new Dictionary<string, ResetCreditSlotState>(StringComparer.Ordinal);
        private string storageRoot;

        internal static double SoonestExpiry(ResetCreditsInfo info, DateTimeOffset nowUtc)
        {
            if (info == null || !info.hasDetails || info.credits == null) return 0.0;
            double nowUnix = nowUtc.ToUnixTimeSeconds();
            double soonest = 0.0;
            foreach (ResetCreditItem item in info.credits)
            {
                if (!IsActiveItem(item, nowUnix) || item.expiresAt <= nowUnix) continue;
                if (soonest <= 0.0 || item.expiresAt < soonest) soonest = item.expiresAt;
            }
            return soonest;
        }

        private static bool IsActiveItem(ResetCreditItem item, double nowUnix)
        {
            if (item == null || string.IsNullOrEmpty(item.id)) return false;
            if (!string.IsNullOrEmpty(item.status) && item.status != "available") return false;
            if (item.expiresAt > 0.0 && item.expiresAt <= nowUnix) return false;
            return true;
        }

        internal void ResetSlot(string slot)
        {
            string key = SafeSlot(slot);
            if (!states.Remove(key)) return;
            SaveIfConfigured();
        }

        internal void Clear()
        {
            if (states.Count == 0) return;
            states.Clear();
            SaveIfConfigured();
        }

        internal ResetCreditDecision Evaluate(string slot, bool enabled, ResetCreditsInfo info, DateTimeOffset nowUtc, bool allowCountOnly = false)
        {
            string key = SafeSlot(slot);
            var decision = new ResetCreditDecision();
            if (info == null || info.availableCount < 0)
            {
                decision.Reason = "unavailable";
                return decision;
            }

            double nowUnix = nowUtc.ToUnixTimeSeconds();
            double soonest = SoonestExpiry(info, nowUtc);
            decision.AvailableCount = info.availableCount;
            decision.SoonestExpiresAt = soonest;

            ResetCreditSlotState state;
            if (!states.TryGetValue(key, out state))
            {
                state = new ResetCreditSlotState();
                states[key] = state;
            }

            var activeItems = new List<ResetCreditItem>();
            var activeIdSet = new HashSet<string>(StringComparer.Ordinal);
            if (info.hasDetails && info.credits != null)
            {
                foreach (ResetCreditItem item in info.credits)
                {
                    if (!IsActiveItem(item, nowUnix)) continue;
                    if (activeIdSet.Add(item.id)) activeItems.Add(item);
                }
            }

            if (!state.Initialized)
            {
                state.Initialized = true;
                state.LastKnownCount = info.availableCount;
                foreach (string id in activeIdSet) state.KnownIds.Add(id);
                state.UnidentifiedCount = Math.Max(0, info.availableCount - activeIdSet.Count);
                decision.Initialized = true;
                decision.StateChanged = true;
                CheckExpiring(state, activeItems, activeIdSet, enabled, nowUnix, decision);
                if (decision.Reason.Length == 0) decision.Reason = "baseline";
                SaveIfConfigured();
                return decision;
            }

            decision.Initialized = true;
            if (info.hasDetails)
            {
                int newCount = 0;
                double newExpiry = 0.0;
                foreach (ResetCreditItem item in activeItems)
                {
                    if (state.KnownIds.Contains(item.id)) continue;
                    newCount++;
                    if (item.expiresAt > 0.0 && (newExpiry == 0.0 || item.expiresAt < newExpiry))
                        newExpiry = item.expiresAt;
                }
                int alreadyAccounted = Math.Min(newCount, state.UnidentifiedCount);
                int unidentified = Math.Min(state.UnidentifiedCount - alreadyAccounted,
                    Math.Max(0, info.availableCount - activeIdSet.Count));
                if (!state.KnownIds.SetEquals(activeIdSet) || state.LastKnownCount != info.availableCount ||
                    state.UnidentifiedCount != unidentified)
                {
                    state.KnownIds.Clear();
                    foreach (string id in activeIdSet) state.KnownIds.Add(id);
                    state.LastKnownCount = info.availableCount;
                    state.UnidentifiedCount = unidentified;
                    decision.StateChanged = true;
                }
                if (newCount > alreadyAccounted && enabled)
                {
                    decision.NewCreditTriggered = true;
                    decision.NewCreditCount = newCount - alreadyAccounted;
                    // Count-only reports cannot identify which of several newly visible IDs already had a notice.
                    decision.NewCreditExpiresAt = alreadyAccounted == 0 ? newExpiry : 0.0;
                    decision.Reason = "new_credit";
                }
                CheckExpiring(state, activeItems, activeIdSet, enabled, nowUnix, decision);
            }
            else
            {
                if (info.availableCount == 0 && (state.LastKnownCount != 0 || state.KnownIds.Count > 0 || state.ExpiringNotifiedIds.Count > 0))
                {
                    state.LastKnownCount = 0;
                    state.UnidentifiedCount = 0;
                    state.KnownIds.Clear();
                    state.ExpiringNotifiedIds.Clear();
                    decision.StateChanged = true;
                }
                else if (allowCountOnly && info.availableCount > state.LastKnownCount)
                {
                    int diff = info.availableCount - state.LastKnownCount;
                    state.LastKnownCount = info.availableCount;
                    state.UnidentifiedCount += diff;
                    decision.StateChanged = true;
                    if (enabled)
                    {
                        decision.NewCreditTriggered = true;
                        decision.NewCreditCount = diff;
                        decision.Reason = "new_credit_count";
                    }
                }
                else if (info.availableCount < state.LastKnownCount)
                {
                    state.LastKnownCount = info.availableCount;
                    state.UnidentifiedCount = Math.Min(state.UnidentifiedCount, info.availableCount);
                    decision.StateChanged = true;
                }
            }

            if (decision.Reason.Length == 0) decision.Reason = enabled ? "unchanged" : "disabled";
            if (decision.StateChanged) SaveIfConfigured();
            return decision;
        }

        private static void CheckExpiring(ResetCreditSlotState state, List<ResetCreditItem> activeItems, HashSet<string> activeIdSet,
            bool enabled, double nowUnix, ResetCreditDecision decision)
        {
            var stale = new List<string>();
            foreach (string oldId in state.ExpiringNotifiedIds)
                if (!activeIdSet.Contains(oldId)) stale.Add(oldId);
            if (stale.Count > 0)
            {
                foreach (string id in stale) state.ExpiringNotifiedIds.Remove(id);
                decision.StateChanged = true;
            }
            if (!enabled) return;

            double expSoonest = 0.0;
            foreach (ResetCreditItem item in activeItems)
            {
                double left = item.expiresAt - nowUnix;
                if (item.expiresAt <= 0.0 || left <= 0.0 || left > ExpiringSoonSeconds) continue;
                if (!state.ExpiringNotifiedIds.Contains(item.id))
                {
                    decision.ExpiringIds.Add(item.id);
                    if (expSoonest <= 0.0 || item.expiresAt < expSoonest) expSoonest = item.expiresAt;
                }
            }
            if (decision.ExpiringIds.Count > 0)
            {
                decision.ExpiringTriggered = true;
                decision.ExpiringCount = decision.ExpiringIds.Count;
                decision.ExpiringSoonestAt = expSoonest;
                if (decision.Reason.Length == 0) decision.Reason = "expiring_soon";
            }
        }

        internal void ConfirmExpiring(string slot, ResetCreditDecision decision)
        {
            ResetCreditSlotState state;
            if (!decision.ExpiringTriggered || !states.TryGetValue(SafeSlot(slot), out state)) return;
            state.ExpiringNotifiedIds.UnionWith(decision.ExpiringIds);
            SaveIfConfigured();
        }

        internal static ResetCreditTracker Load(string root)
        {
            var tracker = new ResetCreditTracker { storageRoot = root };
            if (string.IsNullOrEmpty(root)) return tracker;
            try
            {
                string path = Path.Combine(root, "reset-credits-state.txt");
                if (!File.Exists(path)) return tracker;
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 5) continue;
                    int count;
                    if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) count = 0;
                    var state = new ResetCreditSlotState
                    {
                        Initialized = parts[1] == "1",
                        LastKnownCount = Math.Max(0, count)
                    };
                    AddIds(state.KnownIds, parts[3]);
                    AddIds(state.ExpiringNotifiedIds, parts[4]);
                    int unidentified;
                    if (parts.Length > 5 && int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out unidentified))
                        state.UnidentifiedCount = Math.Max(0, Math.Min(count, unidentified));
                    else state.UnidentifiedCount = Math.Max(0, count - state.KnownIds.Count);
                    tracker.states[SafeSlot(parts[0])] = state;
                }
            }
            catch { }
            return tracker;
        }

        internal bool Save(string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            string temp = null;
            try
            {
                Directory.CreateDirectory(root);
                var sb = new StringBuilder();
                var keys = new List<string>(states.Keys);
                keys.Sort(StringComparer.Ordinal);
                foreach (string key in keys)
                {
                    ResetCreditSlotState s = states[key];
                    sb.Append(key).Append('|')
                      .Append(s.Initialized ? "1" : "0").Append('|')
                      .Append(s.LastKnownCount.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(JoinIds(s.KnownIds)).Append('|')
                      .Append(JoinIds(s.ExpiringNotifiedIds)).Append('|')
                      .Append(s.UnidentifiedCount.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
                string target = Path.Combine(root, "reset-credits-state.txt");
                temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(target)) File.Replace(temp, target, null);
                else File.Move(temp, target);
                return true;
            }
            catch { return false; }
            finally
            {
                if (temp != null && File.Exists(temp)) try { File.Delete(temp); } catch { }
            }
        }

        private void SaveIfConfigured()
        {
            if (!string.IsNullOrEmpty(storageRoot)) Save(storageRoot);
        }

        private static string SafeSlot(string slot) { return string.IsNullOrEmpty(slot) ? "single" : slot; }
        private static string SanitizeId(string id) { return string.IsNullOrEmpty(id) ? "" : id.Replace("|", "_").Replace(",", "_").Replace("\r", "").Replace("\n", ""); }
        private static string JoinIds(HashSet<string> ids)
        {
            if (ids == null || ids.Count == 0) return "";
            var list = new List<string>();
            foreach (string id in ids) { string s = SanitizeId(id); if (s.Length > 0) list.Add(s); }
            list.Sort(StringComparer.Ordinal);
            return string.Join(",", list.ToArray());
        }
        private static void AddIds(HashSet<string> dest, string csv)
        {
            if (string.IsNullOrEmpty(csv)) return;
            foreach (string raw in csv.Split(',')) { string id = raw.Trim(); if (id.Length > 0) dest.Add(id); }
        }
    }
}
