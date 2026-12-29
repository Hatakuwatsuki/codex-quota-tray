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
        // "pro" can use Pro200's display defaults without claiming the server verified that tier.
        internal static string Evidence(string value)
        {
            return Clean(value) == "pro" ? "pro" : Store(value);
        }
        internal static bool IsSpecificPro(string plan)
        {
            return plan == "pro_100" || plan == "pro_200" || plan == "pro_500";
        }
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
        // Apply the same tolerance to successive replies and to both
        // slots of one reply. A new binding can establish this ordering
        // without importing an old binding's balance or alerts.
        internal static bool OlderCutoff(double current, double incoming, double minutes)
        {
            return incoming > 0 && current - incoming > WindowDeadlineTolerance(minutes);
        }

        // In a single reply there is no arrival order. A known, later
        // cutoff wins over the companion slot, including a clockless one.
        internal static bool LaterClock(WindowInfo current, WindowInfo other)
        {
            return current.resetsAt > 0 && (other.resetsAt <= 0 ||
                OlderCutoff(current.resetsAt, other.resetsAt, current.windowMins));
        }

        // Select one primary observation per duration in both the controller
        // and journal. Slot order carries no meaning for a shared quota.
        internal static bool Prefer(WindowInfo candidate, WindowInfo current)
        {
            if (current.windowMins != candidate.windowMins) return candidate.used > current.used;
            if (LaterClock(candidate, current)) return true;
            if (LaterClock(current, candidate)) return false;
            return candidate.used > current.used ||
                (candidate.used == current.used && candidate.resetsAt > current.resetsAt);
        }

        internal static bool IsLong(double windowMins) { return windowMins >= DayMinutes; }
        internal static int Days(double windowMins) { return Math.Max(1, (int)Math.Round(windowMins / (double)DayMinutes)); }
        internal static int DisplayUsed(double used) { return Math.Max(0, Math.Min(100, (int)Math.Round(used))); }
        internal static int Remaining(double used) { return 100 - DisplayUsed(used); }
        internal static bool IsExhausted(double used) { return used == 100.0; }
        internal static bool RoundsToZeroRemaining(double used) { return used < 100.0 && Remaining(used) == 0; }
    }

    // Shared by the live observer and by ledger recovery. A balance can
    // refill before the new clock arrives. Until it does, an echo of the
    // old peak is not evidence of another full cycle of consumption.
    internal class QuotaPeriodEvidence
    {
        public long RefilledAt, RetiredDeadline, RetiredSeenAt, PendingFull;
        public double RetiredPeak;
        public bool OpenedEmpty, RetiredWithCredit, ClockSeparated;

        // A small correction cannot merge clocks already observed
        // outside the rounding band after a refill.
        internal void ObserveClock(double deadline, double minutes)
        {
            if (RetiredDeadline > 0 && QuotaWindow.OlderCutoff(deadline, RetiredDeadline, minutes))
                ClockSeparated = true;
        }

        public sealed class EarlierObservation
        {
            public long At;
            public double Deadline, Used;
        }
        public EarlierObservation PendingEarlier;

        // One reply with an earlier cutoff can be a straggler. For the
        // minute-rounded meters only, allow two increasing observations on
        // the same adjusted cutoff, within the combined rounding error.
        // Never apply this to a known overlapping period or an opening zero.
        internal bool ConfirmEarlier(double deadline, long seen, double previous, WindowInfo next, long now)
        {
            double tolerance = QuotaWindow.WindowDeadlineTolerance(next.windowMins);
            if (tolerance <= 1 || deadline - next.resetsAt > 2 * tolerance ||
                deadline - next.windowMins * 60 + 2 * tolerance > seen || RetiredDeadline > now ||
                seen >= now || next.resetsAt <= now || previous <= 0) return false;
            // A complete short-window recovery has no rising second
            // observation either. Do not accept a replayed opening zero.
            if (next.windowMins == QuotaWindow.FiveHourMinutes && !OpenedEmpty && next.used == 0) return true;
            if (next.used <= previous) return false;
            // At the last point there can be no second increase to
            // confirm exhaustion. The overlap and age checks above
            // still apply, including the bounded clock difference.
            if (previous >= 99 && QuotaWindow.IsExhausted(next.used)) return true;
            var first = PendingEarlier;
            if (first != null && first.Deadline == next.resetsAt && first.At > seen && first.At < now &&
                first.Used > previous && first.Used < next.used) return true;
            if (next.used < 100 && (first == null || first.Deadline != next.resetsAt || next.used < first.Used))
                PendingEarlier = new EarlierObservation { At = now, Deadline = next.resetsAt, Used = next.used };
            return false;
        }

        internal bool OlderThanActive(double deadline, WindowInfo next)
        {
            if (QuotaWindow.OlderCutoff(deadline, next.resetsAt, next.windowMins)) return true;
            // Two proven redemptions can fall within the same tolerance band.
            return next.resetsAt > 0 && next.resetsAt < deadline &&
                DistinctClock(deadline, next.windowMins) &&
                Math.Abs(next.resetsAt - RetiredDeadline) < deadline - next.resetsAt;
        }

        private bool DistinctClock(double deadline, double minutes)
        {
            // A positive-to-zero refill already observed at the new start
            // proves two clocks even if a legacy snapshot lacks the flag.
            return RetiredDeadline > 0 && deadline > RetiredDeadline && (ClockSeparated ||
                (RefilledAt > 0 && Math.Abs(deadline - minutes * 60 - RefilledAt) <=
                    QuotaWindow.WindowDeadlineTolerance(minutes)));
        }

        // A newer redemption after the last observation distinguishes
        // two nearby clocks even if we missed the intervening zero.
        internal static bool CreditOpening(double deadline, long seen, WindowInfo next, long now, bool redeemed)
        {
            double start = next.resetsAt - next.windowMins * 60;
            return redeemed && deadline > 0 && next.resetsAt > deadline && start > seen && start <= now;
        }

        internal bool AwaitEvidence(double previous, double deadline, WindowInfo next, long now, bool redeemed)
        {
            bool same = deadline > now && next.resetsAt > now &&
                Math.Abs(deadline - next.resetsAt) <= QuotaWindow.WindowDeadlineTolerance(next.windowMins);
            bool waitingForClock = RetiredDeadline > 0 && !DistinctClock(deadline, next.windowMins) &&
                Math.Abs(deadline - RetiredDeadline) <= QuotaWindow.WindowDeadlineTolerance(next.windowMins);
            // Time alone cannot turn the previous period's peak into a
            // current reading. Wait for the new clock on conflicting echoes.
            // A short quota can actually be exhausted again after a full
            // recovery at an unchanged cutoff. Keep that notification unless
            // we have redemption evidence and are awaiting the new clock.
            bool shortRecovery = !QuotaWindow.IsLong(next.windowMins) && !RetiredWithCredit;
            if (!shortRecovery && same && waitingForClock && RefilledAt > 0 && RetiredPeak > 0 &&
                previous < RetiredPeak && next.used >= RetiredPeak && !redeemed) return true;

            if (same && !redeemed && previous > 0 && previous < 100 && next.used == 0 &&
                (OpenedEmpty || RetiredDeadline > 0))
            {
                // Bursts of identical opening zeros can outlive a poll. A known
                // refill requires a full observation interval of stable evidence.
                if (PendingFull == 0 || PendingFull > now) PendingFull = now;
                long delay = RetiredDeadline > 0 ? QuotaActivity.MaxSampleSeconds : PollCadencePolicy.NormalSeconds;
                if (now - PendingFull < delay) return true;
            }
            PendingFull = 0;
            return false;
        }

        internal void Retire(double deadline, long seenAt, double peak)
        {
            ClockSeparated = false;
            RetiredDeadline = (long)deadline;
            RetiredSeenAt = seenAt;
            RetiredPeak = peak;
        }
    }

    // Observation-only evidence. Never persist a marker with a saved
    // window or treat it as part of an untrusted RPC reply.
    internal sealed class RedeemedWindow : WindowInfo
    {
        internal RedeemedWindow(WindowInfo value)
        {
            used = value.used;
            windowMins = value.windowMins;
            resetsAt = value.resetsAt;
        }
    }

    // One guard per verified binding. Neither RPC slot nor arrival order
    // identifies a period. Keep the clock even while its companion is absent.
    internal sealed class QuotaPeriodGuard
    {
        internal sealed class Anchor : QuotaPeriodEvidence
        {
            public double Minutes, Deadline, Used, Peak;
            public long At;
            public bool NeedsHistory;
            // If activity advances while the journal is locked, either
            // durable endpoint may reach disk first, including on restart.
            public long HistoryFrom;
            public double HistoryUsed;
            // If Pro was resolved while this journal was busy, the two
            // files can still hold either end of that exact transition.
            public string ConfirmedPro;
            internal string RequiredPro, PriorPlan;
            internal bool SecondsOnly;
            internal Func<Anchor[]> ReadHistory;

            // Only while an old journal is unavailable. Each entry is
            // the clock that was effective until a measured correction.
            public sealed class Correction
            {
                public long At;
                public double Previous;
            }
            public Correction[] Corrections;

            internal void ObserveCorrection(long at, double next)
            {
                if (HistoryFrom == 0 || (Corrections != null && Corrections.Length >= 64))
                {
                    HistoryFrom = At;
                    HistoryUsed = Used;
                    Corrections = null;
                }
                if (Deadline == next) return;
                int count = Corrections == null ? 0 : Corrections.Length;
                // Published activity snapshots share immutable arrays.
                Array.Resize(ref Corrections, count + 1);
                Corrections[count] = new Correction { At = at, Previous = Deadline };
            }

            private bool MatchesClock(Anchor prior, int unit)
            {
                if (Corrections == null) return Deadline == prior.Deadline;
                if (Corrections.Length > 64 || HistoryFrom <= 0) return false;
                long until = At;
                double expected = Deadline;
                for (int i = Corrections.Length - 1; i >= 0; --i)
                {
                    Correction step = Corrections[i];
                    if (step == null || step.At > until || step.At < HistoryFrom ||
                        !(step.Previous > 0 && Math.Abs(step.Previous - expected) <=
                        QuotaWindow.WindowDeadlineTolerance(Minutes))) return false;
                    if (prior.At / unit >= step.At / unit) break;
                    expected = step.Previous;
                    until = step.At;
                }
                return expected == prior.Deadline;
            }

            internal bool Confirms(Anchor prior)
            {
                if (prior == null || prior.Minutes != Minutes ||
                    (prior.RequiredPro != null && prior.RequiredPro != ConfirmedPro) ||
                    !(prior.Used >= 0 && prior.Used <= 100)) return false;
                // Only old books without millisecond timestamps may be
                // compared at whole-second precision.
                int unit = prior.SecondsOnly ? 1000 : 1;
                if (!MatchesClock(prior, unit)) return false;
                long seen = prior.At / unit, first = HistoryFrom / unit, end = At / unit;
                if (seen == end && Used == prior.Used) return true;
                if (HistoryFrom <= 0 || HistoryFrom > At || seen < first || seen > end) return false;
                if (seen == first) return HistoryUsed == prior.Used;
                return seen < end && HistoryUsed <= prior.Used && prior.Used <= Used;
            }

            internal void EndRecovery()
            {
                NeedsHistory = false;
                ReadHistory = null;
                HistoryFrom = 0;
                HistoryUsed = 0;
                Corrections = null;
                ConfirmedPro = null;
            }
            internal Anchor Copy() { return (Anchor)MemberwiseClone(); }
        }

        private readonly Dictionary<double, Anchor> periods = new Dictionary<double, Anchor>();

        internal long Latest { get; private set; }
        private Anchor[] beforeBinding;
        // A temporarily unreadable journal is not an empty journal.
        internal static readonly Anchor[] BindingBusy = new Anchor[0];
        private bool retryBinding, deferFirst;
        internal void Clear()
        {
            periods.Clear();
            Latest = 0;
            HistoryReader = null;
            beforeBinding = null;
            retryBinding = deferFirst = false;
        }

        // Check the exact journal on the polling worker before taking the
        // controller lock. Older activity may still lack a period anchor.
        internal volatile Func<Anchor[]> HistoryReader;

        internal void RecoverHistory(Anchor[] history)
        {
            deferFirst = false;
            var read = HistoryReader;
            if (read == null) return;
            if (history == null) history = read();
            if (history == BindingBusy)
            {
                // Give an older installation one poll for positive proof.
                // A persistent disk problem must never block online use.
                deferFirst = !retryBinding;
                retryBinding = true;
                return;
            }
            if (history.Length > 0 && history[0].PriorPlan != null)
            {
                beforeBinding = history;
                HistoryReader = null;
                return;
            }
            bool retry = false;
            foreach (var last in periods.Values)
            {
                if (!last.NeedsHistory) continue;
                var evidence = Array.Find(history, a => a.Minutes == last.Minutes);
                if (evidence != null && evidence.NeedsHistory) { retry = true; continue; }
                bool confirmed = last.Confirms(evidence);
                last.EndRecovery();
                if (!confirmed) continue;
                last.RefilledAt = evidence.RefilledAt;
                last.Peak = Math.Max(last.Peak, evidence.Peak);
                last.Retire(evidence.RetiredDeadline, evidence.RetiredSeenAt, evidence.RetiredPeak);
                last.RetiredWithCredit = evidence.RetiredWithCredit;
                last.ClockSeparated = evidence.ClockSeparated;
                last.ObserveClock(evidence.Deadline, last.Minutes);
                last.ObserveClock(last.Deadline, last.Minutes);
            }
            if (!retry) HistoryReader = null;
        }
        internal Anchor[] Capture()
        {
            var copy = new List<Anchor>();
            foreach (var a in periods.Values) copy.Add(a.Copy());
            return copy.ToArray();
        }

        internal bool SameClock(WindowInfo window)
        {
            Anchor last;
            return window != null && window.resetsAt > 0 && periods.TryGetValue(window.windowMins, out last) &&
                last.Deadline == window.resetsAt;
        }

        internal void ConfirmPro(string tier, params WindowInfo[] windows)
        {
            foreach (WindowInfo window in windows)
                if (SameClock(window) && periods[window.windowMins].NeedsHistory)
                    periods[window.windowMins].ConfirmedPro = tier;
        }

        internal void CheckBindingPlan(string plan)
        {
            if (beforeBinding != null && beforeBinding[0].PriorPlan != PlanNames.Store(plan)) beforeBinding = null;
        }

        private bool AlreadyClosed(WindowInfo window)
        {
            if (beforeBinding != null && window.resetsAt > 0)
                foreach (var old in beforeBinding)
                    if (window.windowMins == old.Minutes && window.resetsAt == old.RetiredDeadline) return true;
            return false;
        }

        internal bool Retired(WindowInfo window)
        {
            Anchor last;
            return window != null && (AlreadyClosed(window) ||
                (periods.TryGetValue(window.windowMins, out last) && last.OlderThanActive(last.Deadline, window)));
        }

        internal void Restore(Anchor[] saved, long confirmedAt, DateTime utcNow)
        {
            if (saved == null) return;
            long now = new DateTimeOffset(utcNow).ToUnixTimeMilliseconds();
            foreach (var a in saved)
            {
                if (a == null || !(a.Minutes > 0 && a.Minutes <= 525600 && a.Used >= 0 && a.Used <= 100 &&
                    a.At > 0 && a.At >= confirmedAt && a.At <= now && a.Deadline > a.At / 1000 &&
                    a.Deadline <= 253402300799d)) continue;
                // Remember that this duration requires a clock even after
                // expiry. Restoring the display has its own freshness test.
                var restored = a.Copy();
                if (restored.HistoryFrom < confirmedAt || restored.HistoryFrom > restored.At ||
                    !(restored.HistoryUsed >= 0 && restored.HistoryUsed <= 100))
                    restored.HistoryFrom = 0;
                if (!restored.NeedsHistory || restored.HistoryFrom == 0) restored.Corrections = null;
                if (!restored.NeedsHistory || restored.HistoryFrom == 0 || !PlanNames.IsSpecificPro(restored.ConfirmedPro))
                    restored.ConfirmedPro = null;
                restored.ObserveClock(restored.Deadline, restored.Minutes);
                periods[a.Minutes] = restored;
                if (a.NeedsHistory && a.ReadHistory != null) HistoryReader = a.ReadHistory;
                Latest = Math.Max(Latest, a.At);
            }
        }

        internal void Seed(WindowInfo window, DateTime at)
        {
            if (window != null && !periods.ContainsKey(window.windowMins))
                Accept(window, new DateTimeOffset(at).ToUnixTimeMilliseconds(), null);
        }

        // Daily pace may use its own previous deadline for a brief lapse. Once
        // two periods can be in flight the reading cannot safely be assigned.
        internal bool MayContinuePace(WindowInfo value, long sampledMs)
        {
            Anchor last;
            return value.windowMins == QuotaWindow.WeeklyMinutes && value.resetsAt <= 0 &&
                periods.TryGetValue(value.windowMins, out last) && value.used >= last.Used &&
                last.RetiredDeadline == 0 && last.PendingFull == 0 && last.RefilledAt == 0 &&
                last.Deadline > sampledMs / 1000 && sampledMs >= last.At &&
                sampledMs - last.At <= QuotaActivity.MaxSampleSeconds * 1000;
        }

        internal bool StartsAfterCredit(WindowInfo window, long sampledMs, ResetCreditsInfo credits)
        {
            Anchor last;
            long now = sampledMs / 1000;
            return window != null && periods.TryGetValue(window.windowMins, out last) && last.Used > 0 &&
                QuotaPeriodEvidence.CreditOpening(last.Deadline, last.At / 1000, window, now,
                    Redeemed(credits, last.At / 1000, now));
        }

        internal bool Accept(WindowInfo window, long sampledMs, ResetCreditsInfo credits)
        {
            if (window == null) return true;
            long now = sampledMs / 1000;
            Anchor last;
            periods.TryGetValue(window.windowMins, out last);
            bool redeemed = last != null && Redeemed(credits, last.At / 1000, now);
            if (deferFirst || AlreadyClosed(window)) return false;
            if (last != null)
            {
                if (sampledMs < last.At || window.resetsAt <= 0) return false;
                if (last.OlderThanActive(last.Deadline, window) && (last.NeedsHistory ||
                    !last.ConfirmEarlier(last.Deadline, last.At / 1000, last.Used, window, now))) return false;
                last.PendingEarlier = null;
                if (last.AwaitEvidence(last.Used, last.Deadline, window, now, redeemed)) return false;
            }
            Latest = Math.Max(Latest, sampledMs);
            if (window.resetsAt <= now) return true; // legacy quotas with no clock
            bool moved = last != null && (window.resetsAt > last.Deadline +
                QuotaWindow.WindowDeadlineTolerance(window.windowMins) ||
                QuotaPeriodEvidence.CreditOpening(last.Deadline, last.At / 1000, window, now, redeemed));
            if (last == null && periods.Count >= 8)
            {
                Anchor oldest = null;
                foreach (var a in periods.Values)
                    if (oldest == null || a.At < oldest.At) oldest = a;
                periods.Remove(oldest.Minutes);
            }
            Anchor anchor = last ?? new Anchor();
            // Keep only the exact retired cutoff across a second restart.
            // No prior balance, peak, timer or notification state is reused.
            if (last == null && beforeBinding != null)
                foreach (var old in beforeBinding)
                    if (old.Minutes == window.windowMins && window.resetsAt > old.RetiredDeadline &&
                        Math.Abs(window.resetsAt - old.Deadline) <= QuotaWindow.WindowDeadlineTolerance(old.Minutes))
                    {
                        anchor.RetiredDeadline = old.RetiredDeadline;
                        anchor.ClockSeparated = true;
                        break;
                    }
            bool reset = last != null && last.Used > 0 && (window.used == 0 ||
                (moved && window.resetsAt - window.windowMins * 60 > last.At / 1000));
            if (reset || moved) anchor.EndRecovery();
            else if (anchor.NeedsHistory) anchor.ObserveCorrection(sampledMs, window.resetsAt);
            if (reset)
            {
                if (last.Deadline > now) anchor.Retire(last.Deadline, last.At / 1000, last.Peak);
                anchor.RetiredWithCredit = redeemed;
                anchor.RefilledAt = now;
                anchor.Peak = 0;
            }
            anchor.OpenedEmpty = window.used == 0 || (!moved && anchor.OpenedEmpty);
            anchor.Minutes = window.windowMins;
            anchor.Deadline = window.resetsAt;
            anchor.ObserveClock(anchor.Deadline, anchor.Minutes);
            anchor.At = sampledMs;
            anchor.Used = window.used;
            anchor.Peak = Math.Max(anchor.Peak, window.used);
            periods[window.windowMins] = anchor;
            return true;
        }

        private static bool Redeemed(ResetCreditsInfo credits, long previous, long now)
        {
            if (credits != null && credits.hasDetails && credits.credits != null)
                foreach (var c in credits.credits)
                    if (c != null && c.usedAt > previous && c.usedAt <= now &&
                        (c.status == "used" || c.status == "consumed" || c.status == "redeemed")) return true;
            return false;
        }
    }

    // The account meter and tray share only this visual interpolation.
    // A sampled balance, reminder, tooltip or ledger entry never reads a frame.
    internal sealed class QuotaRefill
    {
        private readonly double start;
        internal readonly double Target;
        internal readonly int Duration;

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        private static extern bool SystemParametersInfo(int action, int param, out bool enabled, int flags);

        internal static bool Enabled
        {
            get
            {
                const int clientAreaAnimation = 0x1042;
                bool enabled;
                return !System.Windows.Forms.SystemInformation.HighContrast &&
                    SystemParametersInfo(clientAreaAnimation, 0, out enabled, 0) && enabled;
            }
        }

        internal static bool CanPlay(WindowInfo previous, WindowInfo next)
        {
            return previous != null && next != null && previous.windowMins > 0 &&
                previous.windowMins == next.windowMins && previous.used <= 100 && next.used >= 0 &&
                previous.used > next.used && QuotaWindow.Remaining(next.used) > QuotaWindow.Remaining(previous.used);
        }

        internal QuotaRefill(double fromRemaining, double toRemaining)
        {
            start = fromRemaining;
            Target = toRemaining;
            Duration = 280 + (int)Math.Round(400 * Math.Sqrt(Math.Min(1.0, Math.Max(0.0, Target - start) / 100)));
        }

        internal double ProgressAt(long elapsedMilliseconds)
        {
            return Math.Min(1.0, Math.Max(0.0, (double)elapsedMilliseconds / Duration));
        }

        internal double ValueAt(long elapsedMilliseconds)
        {
            // At 40% of the duration 78.4% of the refill is complete.
            double tail = 1.0 - ProgressAt(elapsedMilliseconds);
            return tail <= 0 ? Target : start + (Target - start) * (1.0 - tail * tail * tail);
        }
    }

    // A reservation belongs to a single toast. The queue releases it on every drop path.
    internal sealed class PendingQuotaNotice
    {
        private readonly Func<DateTimeOffset, bool> eligible;
        private readonly Action confirm;
        private bool finished;

        internal PendingQuotaNotice(Func<DateTimeOffset, bool> eligible, Action confirm)
        {
            this.eligible = eligible;
            this.confirm = confirm;
        }

        internal bool CanShow(DateTimeOffset nowUtc) { return !finished && eligible(nowUtc); }

        internal bool Confirm(DateTimeOffset nowUtc)
        {
            bool canShow = CanShow(nowUtc);
            finished = true;
            if (canShow) confirm();
            return canShow;
        }

        internal void Cancel() { finished = true; }
    }

    internal sealed class DailyPaceDecision
    {
        internal bool Triggered;
        internal bool SampleAccepted;
        internal PendingQuotaNotice PendingNotice;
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
        internal bool IsStale;
        internal DateTimeOffset? SampledAtUtc;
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
            Clear();
            if (saved == null || saved.ReadAt <= 0 || saved.ReadAt > now || now - saved.ReadAt > WeekTicks ||
                saved.LastPointAt <= 0 || saved.LastPointAt > saved.ReadAt || saved.RoundAt < 0 ||
                saved.ReadAt - saved.LastPointAt > WeekTicks ||
                saved.RoundAt > saved.LastPointAt || (saved.Band == 0) != (saved.RoundAt == 0) ||
                saved.Band < 0 || saved.Band > 3 || saved.Points < 0 || saved.Points > 100 ||
                ((saved.Points == 0) != (saved.Band == 0)) ||
                !(saved.Counted >= 0 && saved.Used >= saved.Counted - Epsilon && saved.Used <= 100) ||
                !(saved.Deadline > 0 && saved.Deadline <= 253402300799d)) return;
            state = saved.Copy();
            // A restart leaves the time of any intervening consumption unknown.
            state.Interrupted = true;
            UpdateCurrent(100d / QuotaWindow.WeeklyMinutes);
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
            UpdateCurrent(reference);
        }

        private void UpdateCurrent(double reference)
        {
            long start = state.Band == 0 ? state.LastPointAt : state.RoundAt;
            Current = new QuotaActivity(QuotaWindow.WeeklyMinutes, state.Points,
                TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMinute, Math.Min(WeekTicks, state.ReadAt - start))),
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

        internal bool Restore(SavedSeries saved, long epochTicks, long nowTicks, long latestTicks, WindowInfo window)
        {
            TimeSpan retention = weekly ? WholePointWindow : MaxWindow;
            if (window == null || !(window.windowMins > 0 && window.windowMins <= 525600) ||
                QuotaWindow.IsLong(window.windowMins) != weekly ||
                !(window.resetsAt >= 0 && window.resetsAt <= 253402300799d) ||
                nowTicks - latestTicks > TimeSpan.FromMinutes(window.windowMins).Ticks ||
                (window.resetsAt == 0 && nowTicks - latestTicks > MaxWindow.Ticks) ||
                saved == null || saved.Points == null || saved.Points.Length == 0 ||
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
                // Recreate the last successful observation, without aging it while offline.
                if (latestTicks - lastTicks <= retention.Ticks)
                    restored.Add(new Sample { Time = TimeSpan.FromTicks(lastTicks - epochTicks), Used = lastUsed });
            }
            if (restored.Count == 0 || lastTicks != latestTicks || lastUsed != window.used) return false;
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
            if (window == null || !comparable)
            {
                samples.Clear();
                paused = false;
                lastChange = windowStartedAt = now;
                targetSeconds = MaxWindowSeconds;
                if (window != null) samples.AddLast(new Sample { Time = now, Used = window.used });
                return null;
            }

            if (weekly)
            {
                if (delta > 1e-6) lastChange = now;
                while (samples.First != null && now - samples.First.Value.Time > WholePointWindow)
                    samples.RemoveFirst();
                if (samples.Count >= 2 && samples.Last.Previous.Value.Used == window.used && samples.Last.Value.Used == window.used &&
                    now - samples.Last.Previous.Value.Time <= TimeSpan.FromMinutes(1))
                    samples.RemoveLast(); // retain at least one point per minute on a flat stretch
                samples.AddLast(new Sample { Time = now, Used = window.used });
                return ReadWeekly(window, now);
            }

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
                // Pause rate sampling, retaining the last change separately from the rolling samples.
                paused = true;
                samples.Clear();
            }
            else if ((now - lastChange).TotalSeconds >= targetSeconds)
            {
                targetSeconds = MaxWindowSeconds;
                windowStartedAt = lastChange;
            }

            while (samples.First != null && (now - samples.First.Value.Time).TotalSeconds > MaxWindowSeconds)
                samples.RemoveFirst();
            samples.AddLast(new Sample { Time = now, Used = window.used });
            return Read(window);
        }

        internal QuotaActivity Read(WindowInfo window)
        {
            if (window == null || samples.Last == null) return null;
            TimeSpan now = samples.Last.Value.Time;
            if (weekly) return ReadWeekly(window, now);
            if (paused)
            {
                TimeSpan idle = now - lastChange;
                return idle >= MaxWindow && idle.TotalMinutes < window.windowMins
                    ? new QuotaActivity(window.windowMins, 0, idle) : null;
            }
            if (samples.Count < 2) return null;
            Sample start = samples.Last.Previous.Value;
            for (var node = samples.First; node != samples.Last; node = node.Next)
                if (node.Value.Time >= windowStartedAt && (now - node.Value.Time).TotalSeconds <= targetSeconds) { start = node.Value; break; }
            return new QuotaActivity(window.windowMins, window.used - start.Used, now - start.Time);
        }

        private QuotaActivity ReadWeekly(WindowInfo window, TimeSpan now)
        {
            Sample latest = samples.Last.Value;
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
            if (now - lastChange >= WholePointWindow) return null;
            if (now - lastChange >= lookback || start.Next == null)
                return now > lastChange ? new QuotaActivity(window.windowMins, 0, now - lastChange) : null;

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
        private bool interrupted, restored;

        internal sealed class SavedActivity
        {
            public long ObservedTicks, LastConsumptionTicks;
            public int Interval;
            public WindowInfo ShortWindow, LongWindow;
            public QuotaActivitySeries.SavedSeries ShortSeries, LongSeries;
            public WeeklyQuotaPace.Checkpoint WeeklyPace;
            public QuotaPeriodGuard.Anchor[] Periods;
        }

        internal SavedActivity CaptureActivity(long epochTicks)
        {
            return new SavedActivity
            {
                ObservedTicks = epochTicks + observedAt.Ticks,
                LastConsumptionTicks = epochTicks + lastConsumption.Ticks,
                Interval = interval,
                ShortWindow = previousShort, LongWindow = previousLong,
                ShortSeries = previousShort == null ? null : shortHistory.Capture(epochTicks),
                LongSeries = previousLong == null ? null : longHistory.Capture(epochTicks)
            };
        }

        internal void RestoreActivity(SavedActivity saved, long epochTicks, TimeSpan now)
        {
            ClearSample();
            long nowTicks = epochTicks + now.Ticks;
            if (saved == null || saved.ObservedTicks <= 0 || saved.ObservedTicks > nowTicks) return;

            if (shortHistory.Restore(saved.ShortSeries, epochTicks, nowTicks, saved.ObservedTicks, saved.ShortWindow))
                previousShort = saved.ShortWindow;
            if (longHistory.Restore(saved.LongSeries, epochTicks, nowTicks, saved.ObservedTicks, saved.LongWindow))
                previousLong = saved.LongWindow;
            if (previousShort == null && previousLong == null) return;
            SetActivities(shortHistory.Read(previousShort), longHistory.Read(previousLong));
            restored = true;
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

        private void SetActivities(QuotaActivity shortActivity, QuotaActivity longActivity)
        {
            Activities = shortActivity == null && longActivity == null ? null : new QuotaActivities(shortActivity, longActivity);
        }

        internal static int BurnBand(double pointsPerMinute)
        {
            if (pointsPerMinute >= FastPointsPerMinute) return 3;
            if (pointsPerMinute >= ActivePointsPerMinute) return 2;
            return pointsPerMinute > 1e-6 ? 1 : 0;
        }

        internal int RecordSample(WindowInfo shortWindow, WindowInfo longWindow, TimeSpan now)
        {
            TimeSpan elapsed = now - observedAt;
            if (elapsed == TimeSpan.Zero && SameReading(previousShort, shortWindow) && SameReading(previousLong, longWindow))
                return interval;
            // A matching balance can bridge a break. A changed balance needs a fresh rate baseline.
            bool restartPolling = interrupted || elapsed.TotalSeconds > QuotaActivity.MaxSampleSeconds;
            bool continuous = !restartPolling && !restored;
            bool shortComparable = elapsed > TimeSpan.Zero && SameWindow(previousShort, shortWindow) &&
                (continuous || previousShort.used == shortWindow.used);
            bool longComparable = elapsed > TimeSpan.Zero && SameWindow(previousLong, longWindow) &&
                (continuous || previousLong.used == longWindow.used);
            double shortDelta = shortComparable ? shortWindow.used - previousShort.used : 0;
            double longDelta = longComparable ? longWindow.used - previousLong.used : 0;
            double used = Math.Max(shortDelta, longDelta);
            QuotaActivity shortActivity = shortHistory.Record(shortWindow, now, elapsed, shortComparable, shortDelta);
            QuotaActivity longActivity = longHistory.Record(longWindow, now, elapsed, longComparable, longDelta);
            SetActivities(shortActivity, longActivity);
            previousShort = shortWindow;
            previousLong = longWindow;
            observedAt = now;
            interrupted = restored = false;

            int band = BurnBand(elapsed > TimeSpan.Zero ? used / elapsed.TotalMinutes : 0);
            if (band > 0)
            {
                lastConsumption = now;
                interval = band == 3 ? FastSeconds : band == 2 ? ActiveSeconds : NormalSeconds;
            }
            else if (restartPolling || (!shortComparable && !longComparable))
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

        private static bool SameReading(WindowInfo previous, WindowInfo current)
        {
            return previous == null ? current == null : SameWindow(previous, current) && previous.used == current.used;
        }

        internal void Interrupt()
        {
            interrupted = true;
        }

        internal void ClearSample()
        {
            previousShort = previousLong = null;
            Activities = null;
            interrupted = restored = false;
            observedAt = lastConsumption = TimeSpan.Zero;
            interval = NormalSeconds;
        }
    }

    internal enum PollQueryOutcome
    {
        Success, Cancelled, AccountFailure, RuntimeUnavailable, Timeout, NetworkUnavailable, ServiceFailure, TransientQueryFailure
    }

    // 各账号有独立退避。共享预算只因可能影响整个服务的故障退避。
    internal sealed class PollQuerySchedule
    {
        private const int QuickRetries = 4;
        private readonly bool shared;
        private int consecutiveFailures, transientFailures;
        private bool peerRetryUsed;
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

        internal void RetryAfterNetworkRecovery(bool needsVerification = false)
        {
            // A brief outage can happen entirely between polls. Keep the request
            // cooldown, shared budget, and service/account backoff intact.
            if (!shared && needsVerification && lastFailure == PollQueryOutcome.Success)
            {
                if (requestAt < Due) Due = requestAt;
                return;
            }
            if ((lastFailure != PollQueryOutcome.NetworkUnavailable &&
                lastFailure != PollQueryOutcome.TransientQueryFailure) || retryAt == TimeSpan.Zero) return;
            retryAt = TimeSpan.Zero;
            Due = requestAt;
        }

        // A healthy peer proves connectivity, not that this account has recovered.
        // Advance at most once until this account gets a successful read of its own.
        internal void RetryAfterPeerSuccess()
        {
            if (shared || peerRetryUsed || retryAt == TimeSpan.Zero) return;
            if (lastFailure != PollQueryOutcome.TransientQueryFailure &&
                lastFailure != PollQueryOutcome.NetworkUnavailable && lastFailure != PollQueryOutcome.Timeout) return;
            peerRetryUsed = true;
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
                (outcome == PollQueryOutcome.AccountFailure || outcome == PollQueryOutcome.RuntimeUnavailable)))
            {
                Due = retryAt > nextRegularDue ? retryAt : nextRegularDue;
                return;
            }

            if (outcome == PollQueryOutcome.TransientQueryFailure)
            {
                // The adapter can stay up while the proxy is down. After a short
                // burst, spend one ordinary quota read per minute across all slots.
                transientFailures = Math.Min(transientFailures + 1, QuickRetries + 1);
                if (shared && transientFailures <= QuickRetries)
                {
                    Due = retryAt > nextRegularDue ? retryAt : nextRegularDue;
                    return;
                }
                if (!shared) consecutiveFailures = 0;
                lastFailure = outcome;
                int seconds = transientFailures > QuickRetries ? PollCadencePolicy.IdleSeconds :
                    Math.Min(PollCadencePolicy.NormalSeconds, PollCadencePolicy.FastSeconds * transientFailures);
                Due = retryAt = finished.Add(TimeSpan.FromSeconds(seconds));
                return;
            }
            transientFailures = 0;
            lastFailure = outcome;
            if (outcome == PollQueryOutcome.RuntimeUnavailable)
            {
                consecutiveFailures = 0;
                retryAt = Due = finished.Add(TimeSpan.FromSeconds(PollCadencePolicy.NormalSeconds));
                return;
            }
            if (outcome == PollQueryOutcome.Success)
            {
                peerRetryUsed = false;
                consecutiveFailures = 0;
                retryAt = TimeSpan.Zero;
                Due = nextRegularDue;
                return;
            }

            consecutiveFailures = Math.Min(consecutiveFailures + 1, 4);
            int cap = outcome == PollQueryOutcome.NetworkUnavailable || outcome == PollQueryOutcome.Timeout ? 120 : 300;
            int backoff = Math.Min(cap, PollCadencePolicy.IdleSeconds * (1 << (consecutiveFailures - 1)));
            retryAt = Due = finished.Add(TimeSpan.FromSeconds(backoff));
        }
    }

    internal abstract class QuotaSlotState
    {
        internal string Identity = "";
        internal long ConfirmedAt = -1; // Older rows did not record the binding generation.

        internal virtual bool BelongsTo(string identity, long confirmedAt)
        {
            return Identity == identity && ConfirmedAt == confirmedAt;
        }
    }

    // Both files contain all accounts. Never replace an unreadable file with a partial snapshot.
    internal abstract class QuotaSlotTracker<T> where T : QuotaSlotState, new()
    {
        private sealed class Owner
        {
            internal string Identity;
            internal long ConfirmedAt;
        }
        private sealed class Deferred
        {
            internal double At, Deadline;
            internal bool Zero, Boundary;
            internal Action Apply;
        }
        protected readonly Dictionary<string, T> states = new Dictionary<string, T>(StringComparer.Ordinal);
        protected string storageRoot;
        private readonly Dictionary<string, Owner> owners = new Dictionary<string, Owner>(StringComparer.Ordinal);
        private readonly HashSet<string> removed = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Deferred>> deferred = new Dictionary<string, List<Deferred>>(StringComparer.Ordinal);
        private bool readPending, dirty, replaying, clearOnRead;

        protected abstract string FileName { get; }
        protected abstract T ParseRow(string[] parts);
        protected abstract void AppendRow(StringBuilder sb, string key, T state);

        protected static string SafeSlot(string slot) { return string.IsNullOrEmpty(slot) ? "single" : slot; }
        protected static string SanitizeField(string value)
        {
            return string.IsNullOrEmpty(value) ? "" : value.Replace("|", "").Replace("\r", "").Replace("\n", "");
        }

        protected static string SlotOf(string key)
        {
            int separator = key.IndexOf('@');
            return separator < 0 ? key : key.Substring(0, separator);
        }

        protected string BoundIdentity(string key)
        {
            Owner owner;
            return owners.TryGetValue(SlotOf(key), out owner) ? owner.Identity : null;
        }

        protected T NewState(string key)
        {
            Owner owner;
            var state = new T();
            if (owners.TryGetValue(SlotOf(key), out owner))
            {
                state.Identity = owner.Identity;
                state.ConfirmedAt = owner.ConfirmedAt;
            }
            states[key] = state;
            return state;
        }

        internal void BindSlot(string slot, string identity, long confirmedAt)
        {
            slot = SafeSlot(slot);
            confirmedAt = Math.Max(0, confirmedAt);
            Owner previous;
            bool changed = owners.TryGetValue(slot, out previous) &&
                (previous.Identity != identity || previous.ConfirmedAt != confirmedAt);
            if (string.IsNullOrEmpty(identity))
            {
                owners.Remove(slot);
                ResetSlot(slot);
                return;
            }
            owners[slot] = new Owner { Identity = identity, ConfirmedAt = confirmedAt };
            if (changed) { ResetSlot(slot); return; }
            foreach (string key in new List<string>(states.Keys))
                if (SlotOf(key) == slot && !MatchesOwner(slot, states[key])) states.Remove(key);
            Flush();
        }

        private bool MatchesOwner(string slot, T state)
        {
            Owner owner;
            if (!owners.TryGetValue(slot, out owner)) return true;
            if (!state.BelongsTo(owner.Identity, owner.ConfirmedAt)) { dirty = true; return false; }
            if (state.ConfirmedAt != owner.ConfirmedAt)
            {
                state.ConfirmedAt = owner.ConfirmedAt;
                dirty = true;
            }
            return true;
        }

        internal void ResetSlot(string slot)
        {
            slot = SafeSlot(slot);
            foreach (string key in new List<string>(states.Keys))
                if (SlotOf(key) == slot) { states.Remove(key); dirty = true; }
            if (readPending)
            {
                removed.Add(slot);
                foreach (string key in new List<string>(deferred.Keys))
                    if (SlotOf(key) == slot) deferred.Remove(key);
            }
            Flush();
        }

        internal void Clear()
        {
            dirty |= readPending || states.Count != 0;
            states.Clear();
            removed.Clear();
            deferred.Clear();
            clearOnRead = readPending;
            Flush();
        }

        protected void LoadState(string root)
        {
            storageRoot = root;
            readPending = !string.IsNullOrEmpty(root);
            TryRead();
        }

        // A zero or a deadline change between two positive readings may establish
        // a new cycle. Keep both sides of those transitions during a long read lock.
        protected void Defer(string key, double at, double deadline, bool zero, Action apply)
        {
            List<Deferred> samples;
            if (!deferred.TryGetValue(key, out samples)) deferred[key] = samples = new List<Deferred>();
            var next = new Deferred { At = at, Deadline = deadline, Zero = zero, Apply = apply };
            if (samples.Count != 0)
            {
                Deferred last = samples[samples.Count - 1];
                if (at < last.At) return;
                if (last.Zero != zero || last.Deadline != deadline) last.Boundary = next.Boundary = true;
            }
            const int maxSamples = 128;
            if (samples.Count == maxSamples)
            {
                int discard = samples.FindIndex(1, sample => !sample.Boundary);
                samples.RemoveAt(discard < 0 ? 1 : discard);
            }
            samples.Add(next);
        }

        private string Serialize(Dictionary<string, T> rows)
        {
            var sb = new StringBuilder();
            var keys = new List<string>(rows.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys) AppendRow(sb, key, rows[key]);
            return sb.ToString();
        }

        // Each row carries the same snapshot checksum so a lost row (even the
        // first or last) is detectable without adding a fake account to the file.
        private static string CheckedSnapshot(string body)
        {
            if (body.Length == 0) return "#empty-v1" + Environment.NewLine;
            using (var hash = System.Security.Cryptography.SHA256.Create())
            {
                string digest = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(body)));
                return body.Replace(Environment.NewLine, "|snapshot-v1:" + digest + Environment.NewLine);
            }
        }

        private bool TryRead()
        {
            if (!readPending) return true;
            string[] lines;
            bool staged = false;
            try
            {
                string path = Path.Combine(storageRoot, FileName);
                // A pending file is a complete snapshot, atomically staged only after
                // the preceding snapshot was read. Promotion consumes it on success.
                try
                {
                    List<string> paths = Stages(path);
                    lines = File.ReadAllLines(paths[paths.Count - 1], new UTF8Encoding(false, true));
                    staged = true;
                }
                catch (FileNotFoundException) { lines = File.ReadAllLines(path, Encoding.UTF8); }
            }
            catch (FileNotFoundException) { lines = new string[0]; }
            catch (DirectoryNotFoundException) { lines = new string[0]; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            var rows = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] parts = line.Split('|');
                if (parts.Length < 5) continue;
                T state = ParseRow(parts);
                if (state != null) rows[SafeSlot(parts[0])] = state;
            }
            if (staged)
            {
                // Validate before binding, deletion or replay. Accept an older unsealed
                // snapshot only if every generated field and row round-trips exactly.
                string body = Serialize(rows);
                string actual = string.Join(Environment.NewLine, lines) + Environment.NewLine;
                if (actual != CheckedSnapshot(body) && (body.Length == 0 || actual != body)) return false;
                dirty = true;
            }
            foreach (var row in rows)
            {
                string slot = SlotOf(row.Key);
                if (clearOnRead || removed.Contains(slot)) { dirty = true; continue; }
                if (MatchesOwner(slot, row.Value)) states[row.Key] = row.Value;
            }
            readPending = clearOnRead = false;
            removed.Clear();
            replaying = true;
            try
            {
                foreach (List<Deferred> history in deferred.Values)
                    foreach (Deferred sample in history) sample.Apply();
                deferred.Clear();
            }
            finally { replaying = false; }
            return true;
        }

        protected bool Ready()
        {
            if (!replaying) Flush(); // A previous write can still be pending on an unchanged sample.
            return !readPending;
        }

        protected void SaveIfConfigured()
        {
            dirty = true;
            if (!replaying) Flush();
        }

        internal bool Flush()
        {
            if (!TryRead()) return false;
            return !dirty || string.IsNullOrEmpty(storageRoot) || Save(storageRoot);
        }

        // A locked, older .pending can still have a valid checksum. Use a
        // later generation only if that snapshot cannot be replaced. Never
        // choose by modification time (equal stamps and clock changes).
        private static List<string> Stages(string target)
        {
            string pending = target + ".pending";
            var paths = new List<string> { pending };
            foreach (string file in Directory.GetFiles(Path.GetDirectoryName(target),
                Path.GetFileName(pending) + "-????????"))
            {
                int number;
                if (file.Length == pending.Length + 9 &&
                    file.StartsWith(pending + "-", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(file.Substring(pending.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                    number > 0) paths.Add(file);
            }
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }

        private static void Install(string source, string target)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(target)) File.Replace(source, target, null);
                    else File.Move(source, target);
                    return;
                }
                catch (IOException e)
                {
                    int code = e.HResult & 0xffff;
                    if (attempt >= 2 || (code != 32 && code != 33 && code != 1175) || !File.Exists(source)) throw;
                    System.Threading.Thread.Sleep(1 + 2 * attempt);
                }
            }
        }

        private static bool AlreadyStaged(string path, string snapshot)
        {
            try { return File.ReadAllText(path, Encoding.UTF8) == snapshot; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void StageSnapshot(List<string> paths, string temp)
        {
            string latest = paths[paths.Count - 1];
            try { Install(temp, latest); return; }
            catch (IOException) { if (!File.Exists(temp)) throw; }
            catch (UnauthorizedAccessException) { if (!File.Exists(temp)) throw; }
            int generation = paths.Count == 1 ? 0 :
                int.Parse(latest.Substring(paths[0].Length + 1), CultureInfo.InvariantCulture);
            if (generation >= 99999999) throw new IOException("Quota snapshot limit reached.");
            string next = paths[0] + "-" + (generation + 1).ToString("D8", CultureInfo.InvariantCulture);
            File.Move(temp, next);
            paths.Add(next);
        }

        internal bool Save(string root)
        {
            if (string.IsNullOrEmpty(root) || !TryRead()) return false;
            string temp = null;
            try
            {
                Directory.CreateDirectory(root);
                string target = Path.Combine(root, FileName);
                List<string> paths = Stages(target);
                string snapshot = CheckedSnapshot(Serialize(states));
                if (!AlreadyStaged(paths[paths.Count - 1], snapshot))
                {
                    temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(temp, snapshot, new UTF8Encoding(false));
                    StageSnapshot(paths, temp);
                }
                // Retire older copies first. A crash or a sharing violation
                // at any step must still leave the newest snapshot on top.
                for (int i = 0; i < paths.Count - 1; i++) File.Delete(paths[i]);
                Install(paths[paths.Count - 1], target);
                if (root == storageRoot) dirty = false;
                return true;
            }
            catch { return false; }
            finally
            {
                if (temp != null && File.Exists(temp)) try { File.Delete(temp); } catch { }
            }
        }
    }

    internal sealed class DailyPaceSlotState : QuotaSlotState
    {
        internal double CycleResetsAt;
        internal double PeriodOriginAt;
        internal double LastWeeklyReadAt;
        internal double LastWeeklyResetsAt;
        internal double LastWeeklyUsed;
        internal double LastPaceReadAt, LastPaceResetsAt, LastPaceUsed;
        internal bool ClockReversed;
        internal string DayKey = "";
        internal double DayStartRemaining;
        internal string NotifiedDayKey = "";
        internal PendingQuotaNotice PendingNotice;

        internal override bool BelongsTo(string identity, long confirmedAt)
        {
            // A pre-upgrade daily row has an identity and a sample time; old vouchers have neither proof.
            return base.BelongsTo(identity, confirmedAt) || (ConfirmedAt < 0 && Identity == identity &&
                LastPaceReadAt * 1000 > confirmedAt);
        }
    }

    // 7 天（及更长）周期的「推荐用量提醒」动态节奏追踪。
    // Plus 与 Pro 共用同一套标准；耗尽（0%）及最后不足 24 小时不触发，每日每账号最多提醒一次。
    internal sealed class DailyPaceTracker : QuotaSlotTracker<DailyPaceSlotState>
    {
        private const double CycleResetToleranceSeconds = QuotaWindow.WeeklyResetToleranceSeconds;
        private const double SecondsPerDay = 86400.0;
        private const double LatestUnixTime = 253402300799;
        private const string PeriodKeyPrefix = "cycle-day:";
        protected override string FileName { get { return "daily-pace-state.txt"; } }

        private static string WindowKey(string slot, WindowInfo window)
        {
            string key = SafeSlot(slot);
            // The original unqualified row is the weekly (or legacy untyped) window.
            if (window == null || !(window.windowMins > 0) || window.windowMins == QuotaWindow.WeeklyMinutes) return key;
            return key + "@" + window.windowMins.ToString("R", CultureInfo.InvariantCulture);
        }

        internal DailyPaceSlotState SnapshotState(string slot)
        {
            DailyPaceSlotState state;
            if (!states.TryGetValue(SafeSlot(slot), out state)) return null;
            return new DailyPaceSlotState
            {
                CycleResetsAt = state.CycleResetsAt,
                PeriodOriginAt = state.PeriodOriginAt,
                Identity = state.Identity,
                ConfirmedAt = state.ConfirmedAt,
                LastWeeklyReadAt = state.LastWeeklyReadAt,
                LastWeeklyResetsAt = state.LastWeeklyResetsAt,
                LastWeeklyUsed = state.LastWeeklyUsed,
                LastPaceReadAt = state.LastPaceReadAt,
                LastPaceResetsAt = state.LastPaceResetsAt,
                LastPaceUsed = state.LastPaceUsed,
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

        private static bool SameCycle(DailyPaceSlotState state, double resetsAt, double now, bool correctedWeek)
        {
            if (state == null || state.CycleResetsAt <= 0 || !state.DayKey.StartsWith(PeriodKeyPrefix, StringComparison.Ordinal))
                return false;
            // Compare consecutive server corrections, while keeping the original 24-hour boundaries stable.
            double previous = state.LastPaceResetsAt > 0 ? state.LastPaceResetsAt : state.CycleResetsAt;
            if (Math.Abs(resetsAt - previous) <= CycleResetToleranceSeconds) return true;
            if (!correctedWeek || state.PeriodOriginAt > 0 || state.CycleResetsAt <= now) return false;
            // A corrected weekly clock can keep the existing day anchor only if both
            // schedules still put both observations inside that same quota day.
            var original = Period(state.CycleResetsAt, 0, now);
            var corrected = Period(resetsAt, 0, now);
            return original.StartsAt <= state.LastPaceReadAt && corrected.StartsAt <= state.LastPaceReadAt &&
                original.DaysLeft == corrected.DaysLeft && state.DayKey == PeriodKey(original.DaysLeft);
        }

        private static bool CorrectedWeek(DailyPaceSlotState state, double used, double resetsAt, double now)
        {
            // Both server windows must cover the last trusted sample. A refill, an
            // expired old cutoff or a start after that sample needs its own decision.
            const double week = QuotaWindow.WeeklyMinutes * 60.0;
            return state != null && used > 0 && state.LastWeeklyReadAt > 0 && state.LastWeeklyReadAt <= now &&
                state.LastWeeklyResetsAt > now && resetsAt > now && resetsAt != state.LastWeeklyResetsAt &&
                Math.Max(resetsAt, state.LastWeeklyResetsAt) - week <= state.LastWeeklyReadAt;
        }

        private static bool MatchesDay(DailyPaceSlotState other, double deadline, PacePeriod period)
        {
            PacePeriod delivered = Period(deadline, other.PeriodOriginAt, other.LastPaceReadAt);
            return delivered.StartsAt == period.StartsAt && delivered.EndsAt == period.EndsAt &&
                other.DayKey == PeriodKey(delivered, other.PeriodOriginAt);
        }

        private bool AlreadyNotified(string key, DailyPaceSlotState state, PacePeriod period)
        {
            if (state.NotifiedDayKey == state.DayKey) return true;
            // Window lengths have independent balances. Only a confirmed delivery for
            // the same binding and actual quota day is shared when the source changes.
            string slot = SlotOf(key);
            foreach (var row in states)
            {
                DailyPaceSlotState other = row.Value;
                if (other == state || other.LastPaceReadAt <= 0 || other.NotifiedDayKey.Length == 0 ||
                    other.NotifiedDayKey != other.DayKey || other.Identity != state.Identity ||
                    other.ConfirmedAt != state.ConfirmedAt || SlotOf(row.Key) != slot) continue;
                if (MatchesDay(other, other.CycleResetsAt, period) ||
                    (other.LastWeeklyResetsAt > 0 && other.LastWeeklyResetsAt != other.CycleResetsAt &&
                    MatchesDay(other, other.LastWeeklyResetsAt, period))) return true;
            }
            return false;
        }

        private static WindowInfo CopyReading(WindowInfo window)
        {
            if (window is RedeemedWindow) return new RedeemedWindow(window);
            return window == null ? null : new WindowInfo
                { used = window.used, resetsAt = window.resetsAt, windowMins = window.windowMins };
        }

        internal DailyPaceDecision Evaluate(string slot, bool enabled, double used, double resetsAt, DateTimeOffset nowUtc,
            bool deferConfirmation = false)
        {
            return Evaluate(slot, enabled, new WindowInfo { used = used, resetsAt = resetsAt }, nowUtc, null,
                deferConfirmation: deferConfirmation);
        }

        internal DailyPaceDecision Evaluate(string slot, bool enabled, WindowInfo window, DateTimeOffset sampledAt,
            string identity, WindowInfo legacyWeeklySample = null, bool deferConfirmation = false)
        {
            string safeSlot = WindowKey(slot, window);
            var decision = new DailyPaceDecision { Reason = "invalid" };
            double now = sampledAt.ToUnixTimeSeconds();
            string bound = BoundIdentity(safeSlot);
            if (bound != null && identity != null && identity != bound) return decision;
            identity = identity ?? bound ?? "";
            if (!Ready())
            {
                if (window != null && ValidUsed(window.used) && (window.resetsAt <= 0 || window.resetsAt > now))
                {
                    var saved = CopyReading(window);
                    var legacy = CopyReading(legacyWeeklySample);
                    Defer(safeSlot, now, saved.resetsAt, saved.used == 0, delegate
                    {
                        var replay = Evaluate(slot, enabled, saved, sampledAt, identity, legacy, true);
                        if (replay.PendingNotice != null) replay.PendingNotice.Cancel();
                    });
                }
                decision.Reason = "storage_unavailable";
                return decision;
            }
            DailyPaceSlotState state;
            states.TryGetValue(safeSlot, out state);
            // Five-field records are older baselines with no identity or sample history.
            if (state != null && state.Identity.Length > 0 && state.Identity != identity)
            {
                CancelPending(state);
                state = null;
            }
            bool outOfOrder = state != null && now < state.LastPaceReadAt;
            if (outOfOrder) state.ClockReversed = true;
            if (window == null || !ValidUsed(window.used) || outOfOrder)
            {
                CancelPending(state);
                return decision;
            }
            double used = window.used;
            double remaining = 100.0 - used;
            decision.CurrentRemaining = remaining;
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
            double resetsAt = ValidResetTime(window.resetsAt) ? window.resetsAt : previousReset;
            // The display may show the old sample for 60 seconds. It cannot date a new quota period.
            if (!ValidResetTime(resetsAt) || resetsAt <= now)
            {
                CancelPending(state);
                return decision;
            }
            bool correctedWeek = weekly && CorrectedWeek(state, used, resetsAt, now);
            bool sameCycle = SameCycle(state, resetsAt, now, correctedWeek);
            double resetAt = sameCycle && state.CycleResetsAt > now ? state.CycleResetsAt : resetsAt;
            const double weeklySeconds = QuotaWindow.WeeklyMinutes * 60.0;
            double serverStart = window.resetsAt - weeklySeconds;
            // The confirmed refill can arrive before the server replaces the old deadline.
            bool afterCredit = window is RedeemedWindow;
            bool delayedResetClock = weekly && !afterCredit && state != null && state.PeriodOriginAt > 0 &&
                ValidResetTime(window.resetsAt) && Math.Abs(serverStart - state.PeriodOriginAt) <= CycleResetToleranceSeconds &&
                Math.Abs(state.CycleResetsAt - window.resetsAt) > CycleResetToleranceSeconds;
            if (delayedResetClock) decision.ReplacedDeadline = previousReset;
            double originAt = state != null && (now < state.CycleResetsAt || delayedResetClock) ? state.PeriodOriginAt : 0;

            // An unused rolling window can be dated from every poll until
            // the first actual use. It is still the same empty balance.
            bool idle = previousUsed == 0 && used == 0 && previousReset > now;
            bool knownNewWindow = weekly && !idle && !delayedResetClock && previousAt > 0 && ValidResetTime(window.resetsAt) &&
                (afterCredit || window.resetsAt > previousReset + CycleResetToleranceSeconds) &&
                serverStart > previousAt && serverStart <= now;
            decision.Recovered = weekly && !delayedResetClock && ValidResetTime(previousReset) &&
                ValidUsed(previousUsed) && previousUsed > 0 && (used == 0 || knownNewWindow);
            decision.NewWindow = knownNewWindow || decision.Recovered;
            if (correctedWeek && !decision.NewWindow && !delayedResetClock) decision.ReplacedDeadline = previousReset;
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
            decision.SampleAccepted = true;
            if (state == null) state = NewState(safeSlot);

            bool observationChanged = state.Identity != identity || state.LastPaceReadAt != now ||
                state.LastPaceUsed != used || state.LastPaceResetsAt != resetsAt || state.LastWeeklyReadAt != (weekly ? now : 0);
            state.Identity = identity;
            state.ClockReversed = false;
            state.LastPaceReadAt = now;
            state.LastPaceUsed = used;
            state.LastPaceResetsAt = resetsAt;
            // Borrowing a prior cutoff for the daily recommendation cannot
            // date the weekly observation. Otherwise it can overwrite the
            // last proven pre-reset sample while offline.
            if (!weekly || ValidResetTime(window.resetsAt))
            {
                state.LastWeeklyReadAt = weekly ? now : 0;
                state.LastWeeklyUsed = weekly ? used : 0;
                state.LastWeeklyResetsAt = weekly ? resetsAt : 0;
            }
            string dayKey = PeriodKey(period, originAt);
            bool keepOrigin = originAt > 0 && originAt == state.PeriodOriginAt;
            if (decision.NewWindow || (!sameCycle && !keepOrigin) || state.DayKey != dayKey)
            {
                CancelPending(state);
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
            else if (AlreadyNotified(safeSlot, state, period)) decision.Reason = "already_notified";
            else if (dailyBudget > 0.0 && decision.TodayUsed + 1e-6 >= dailyBudget)
            {
                if (deferConfirmation && state.PendingNotice != null && state.PendingNotice.CanShow(sampledAt))
                    decision.Reason = "pending";
                else
                {
                    CancelPending(state);
                    decision.Triggered = true;
                    decision.Reason = "triggered";
                    if (deferConfirmation)
                    {
                        double expiresAt = Math.Min(period.EndsAt, resetAt - SecondsPerDay);
                        decision.PendingNotice = state.PendingNotice = new PendingQuotaNotice(
                            at => IsCurrent(state, safeSlot, at, expiresAt, period),
                            delegate { state.NotifiedDayKey = dayKey; SaveIfConfigured(); });
                    }
                    else
                    {
                        state.NotifiedDayKey = dayKey;
                        decision.StateChanged = true;
                    }
                }
            }
            else decision.Reason = "below_budget";
            if (!decision.Triggered && decision.Reason != "pending") CancelPending(state);
            if (decision.StateChanged || observationChanged) SaveIfConfigured();
            return decision;
        }

        private bool IsCurrent(DailyPaceSlotState state, string slot, DateTimeOffset at, double expiresAt, PacePeriod period)
        {
            DailyPaceSlotState current;
            double now = at.ToUnixTimeSeconds();
            return now >= state.LastPaceReadAt && now < expiresAt && states.TryGetValue(slot, out current) &&
                current == state && !AlreadyNotified(slot, state, period);
        }

        private static void CancelPending(DailyPaceSlotState state)
        {
            if (state == null || state.PendingNotice == null) return;
            state.PendingNotice.Cancel();
            state.PendingNotice = null;
        }

        // 只读计算今日推荐用量剩余比例，不修改状态也不写盘。
        internal DailyPaceProgress Progress(string slot, WindowInfo longWindow, DateTimeOffset nowUtc, string identity = null)
        {
            DailyPaceSlotState state;
            states.TryGetValue(WindowKey(slot, longWindow), out state);
            if (state != null && identity != null && state.Identity.Length > 0 && state.Identity != identity) state = null;
            double now = nowUtc.ToUnixTimeSeconds();
            bool stale = state != null && (state.ClockReversed || now < state.LastPaceReadAt);
            if (!stale && (longWindow == null || !ValidUsed(longWindow.used))) return new DailyPaceProgress();
            double resetsAt = stale ? state.LastPaceResetsAt : longWindow.resetsAt;
            double used = stale ? state.LastPaceUsed : longWindow.used;
            if (stale) now = state.LastPaceReadAt;
            if (!ValidResetTime(resetsAt) && state != null) resetsAt = state.LastWeeklyResetsAt;
            if (!ValidResetTime(resetsAt) || resetsAt <= now) return new DailyPaceProgress { Available = false };
            bool sameCycle = SameCycle(state, resetsAt, now, longWindow != null &&
                longWindow.windowMins == QuotaWindow.WeeklyMinutes && CorrectedWeek(state, used, resetsAt, now));
            double resetAt = sameCycle && state.CycleResetsAt > now ? state.CycleResetsAt : resetsAt;
            double originAt = sameCycle ? state.PeriodOriginAt : 0;
            PacePeriod period = Period(resetAt, originAt, now);
            if (period.DaysLeft == 0) return new DailyPaceProgress { Available = false };
            double remaining = 100.0 - used;
            DateTimeOffset? sampledAt = DateTimeOffset.FromUnixTimeSeconds((long)now);

            double dayStartRemaining = remaining;
            if (sameCycle && state.DayKey == PeriodKey(period, originAt))
                dayStartRemaining = Math.Max(state.DayStartRemaining, remaining);
            double dailyBudget = dayStartRemaining / period.DaysLeft;
            double reference = dailyBudget / ((period.EndsAt - period.StartsAt) / 60.0);
            if (QuotaWindow.IsExhausted(used))
            {
                return new DailyPaceProgress
                {
                    Available = true,
                    IsStale = stale,
                    SampledAtUtc = sampledAt,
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
                    IsStale = stale,
                    SampledAtUtc = sampledAt,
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
                IsStale = stale,
                SampledAtUtc = sampledAt,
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
            var tracker = new DailyPaceTracker();
            tracker.LoadState(root);
            return tracker;
        }

        protected override DailyPaceSlotState ParseRow(string[] parts)
        {
            double resetsAt, dayStart;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out resetsAt) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out dayStart))
                return null;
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
                    state.LastPaceReadAt = sampledAt;
                    state.LastPaceResetsAt = previousReset;
                    state.LastPaceUsed = previousUsed;
                }
            }
            if (parts.Length >= 13 &&
                double.TryParse(parts[10], NumberStyles.Float, CultureInfo.InvariantCulture, out sampledAt) &&
                double.TryParse(parts[11], NumberStyles.Float, CultureInfo.InvariantCulture, out previousReset) &&
                double.TryParse(parts[12], NumberStyles.Float, CultureInfo.InvariantCulture, out previousUsed) &&
                ValidResetTime(sampledAt) && ValidResetTime(previousReset) && ValidUsed(previousUsed))
            {
                state.LastPaceReadAt = sampledAt;
                state.LastPaceResetsAt = previousReset;
                state.LastPaceUsed = previousUsed;
            }
            long confirmedAt;
            if (parts.Length >= 14 && long.TryParse(parts[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out confirmedAt))
                state.ConfirmedAt = confirmedAt;
            return state;
        }

        protected override void AppendRow(StringBuilder sb, string key, DailyPaceSlotState s)
        {
            sb.Append(key).Append('|')
              .Append(s.CycleResetsAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(SanitizeField(s.DayKey)).Append('|')
              .Append(s.DayStartRemaining.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(SanitizeField(s.NotifiedDayKey)).Append('|')
              .Append(s.PeriodOriginAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(SanitizeField(s.Identity)).Append('|')
              .Append(s.LastWeeklyReadAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastWeeklyResetsAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastWeeklyUsed.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastPaceReadAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastPaceResetsAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastPaceUsed.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(s.ConfirmedAt.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

    }

    internal sealed class ResetCreditDecision
    {
        internal PendingQuotaNotice PendingNewNotice, PendingExpiringNotice;
        internal ResetCreditSlotState Source;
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

    internal sealed class ResetCreditSlotState : QuotaSlotState
    {
        internal bool Initialized;
        internal double LastObservedAt;
        internal int LastKnownCount;
        internal int UnidentifiedCount;
        internal int UnannouncedCount;
        internal readonly HashSet<string> KnownIds = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> ExpiringNotifiedIds = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> UnannouncedIds = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> LegacyKnownIds = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> LegacyNotifiedIds = new HashSet<string>(StringComparer.Ordinal);
        internal ResetCreditOffer NewOffer, ExpiringOffer;
    }

    internal sealed class ResetCreditOffer
    {
        internal Dictionary<string, double> Expiries;
        internal int CountOnly;
        internal double ExpiresAt;
        internal PendingQuotaNotice Notice;
    }

    // 仅只读跟踪重置券张数与过期时间，绝不自动核销；首轮静默建基线，新券或 24 小时内临期才提醒。
    internal sealed class ResetCreditTracker : QuotaSlotTracker<ResetCreditSlotState>
    {
        internal const double ExpiringSoonSeconds = 24.0 * 3600.0;
        internal const int DetailIntervalMinutes = 15;

        protected override string FileName { get { return "reset-credits-state.txt"; } }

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

        internal static bool HasCompleteDetails(ResetCreditsInfo info, DateTimeOffset nowUtc)
        {
            if (info == null || info.availableCount < 0) return false;
            if (info.availableCount == 0) return true;
            if (!info.hasDetails || info.credits == null) return false;
            double now = nowUtc.ToUnixTimeSeconds();
            var active = new HashSet<string>(StringComparer.Ordinal);
            foreach (ResetCreditItem item in info.credits)
                if (IsActiveItem(item, now)) active.Add(item.id);
            return Complete(info, active.Count);
        }

        private static bool Complete(ResetCreditsInfo info, int activeCount)
        {
            return info.availableCount == 0 ||
                (info.hasDetails && !info.detailsIncomplete && activeCount == info.availableCount);
        }

        private static ResetCreditsInfo CopyReading(ResetCreditsInfo info)
        {
            return new ResetCreditsInfo
            {
                availableCount = info.availableCount, hasDetails = info.hasDetails, detailsIncomplete = info.detailsIncomplete,
                credits = info.credits == null ? null : Array.ConvertAll(info.credits, item =>
                    item == null ? null : new ResetCreditItem { id = item.id, status = item.status, expiresAt = item.expiresAt,
                        usedAt = item.usedAt, grantedAt = item.grantedAt })
            };
        }

        internal ResetCreditDecision Evaluate(string slot, bool enabled, ResetCreditsInfo info, DateTimeOffset nowUtc,
            bool allowCountOnly = false, bool deferConfirmation = false)
        {
            string key = SafeSlot(slot);
            var decision = new ResetCreditDecision();
            double nowUnix = nowUtc.ToUnixTimeSeconds();
            if (!Ready())
            {
                if (info != null && info.availableCount >= 0)
                {
                    var saved = CopyReading(info);
                    Defer(key, nowUnix, 0, saved.availableCount == 0, delegate
                    {
                        var replay = Evaluate(slot, enabled, saved, nowUtc, allowCountOnly, true);
                        if (replay.PendingNewNotice != null) replay.PendingNewNotice.Cancel();
                        if (replay.PendingExpiringNotice != null) replay.PendingExpiringNotice.Cancel();
                    });
                }
                decision.Reason = "storage_unavailable";
                return decision;
            }
            ResetCreditSlotState state;
            states.TryGetValue(key, out state);
            if (info == null || info.availableCount < 0 || (state != null && nowUnix < state.LastObservedAt))
            {
                if (state != null)
                {
                    CancelOffer(ref state.NewOffer);
                    CancelOffer(ref state.ExpiringOffer);
                }
                decision.Reason = "unavailable";
                return decision;
            }

            decision.AvailableCount = info.availableCount;
            decision.SoonestExpiresAt = SoonestExpiry(info, nowUtc);
            if (state == null) state = NewState(key);
            bool observedLater = nowUnix > state.LastObservedAt;
            state.LastObservedAt = nowUnix;

            var activeItems = new List<ResetCreditItem>();
            var activeIdSet = new HashSet<string>(StringComparer.Ordinal);
            var retiredIds = new HashSet<string>(StringComparer.Ordinal);
            if (info.hasDetails && info.credits != null)
            {
                foreach (ResetCreditItem item in info.credits)
                {
                    if (IsActiveItem(item, nowUnix))
                    {
                        if (activeIdSet.Add(item.id)) activeItems.Add(item);
                    }
                    else if (IsRetiredItem(item, nowUnix)) retiredIds.Add(item.id);
                }
            }
            // The reported count is authoritative when zero. Duplicates cannot make a list complete.
            if (info.availableCount == 0)
            {
                activeItems.Clear();
                activeIdSet.Clear();
            }
            bool complete = Complete(info, activeIdSet.Count);
            retiredIds.ExceptWith(activeIdSet);

            bool baseline = !state.Initialized;
            bool partial = deferConfirmation && !complete && state.LastKnownCount == info.availableCount &&
                activeItems.Count < info.availableCount;
            int alreadyAccounted = 0, identifiedIncrease = 0;
            if (!state.Initialized)
            {
                state.Initialized = true;
                state.UnidentifiedCount = Math.Max(0, info.availableCount - activeIdSet.Count);
                decision.StateChanged = true;
            }
            else if (activeItems.Count != 0)
            {
                int unidentified = state.UnidentifiedCount;
                int announcedCount = unidentified - state.UnannouncedCount;
                foreach (ResetCreditItem item in activeItems)
                {
                    if (state.KnownIds.Contains(item.id) || MatchesLegacyId(state.LegacyKnownIds, item.id)) continue;
                    if (unidentified > 0) unidentified--;
                    else identifiedIncrease++;
                    if (announcedCount > 0)
                    {
                        announcedCount--;
                        alreadyAccounted++;
                        continue;
                    }
                    if (state.UnannouncedCount > 0) state.UnannouncedCount--;
                    if (enabled && state.UnannouncedIds.Add(item.id)) decision.StateChanged = true;
                }
                SetUnidentified(state, unidentified, decision);
            }
            // Do not consume a light count increase until a requested detail read can
            // identify its cards, or explicitly fall back to the remaining anonymous count.
            int increase = info.availableCount - state.LastKnownCount;
            if (!baseline && !complete && allowCountOnly && increase > identifiedIncrease)
            {
                int diff = increase - identifiedIncrease;
                if (enabled) state.UnannouncedCount += diff;
                SetUnidentified(state, state.UnidentifiedCount + diff, decision);
            }
            SetUnidentified(state, Math.Min(state.UnidentifiedCount, Math.Max(0, info.availableCount - activeIdSet.Count)), decision);
            int accounted = baseline || complete || allowCountOnly || increase <= 0
                ? info.availableCount : state.LastKnownCount + Math.Min(increase, identifiedIncrease);
            if (state.LastKnownCount != accounted)
            {
                decision.StateChanged = true;
                state.LastKnownCount = accounted;
            }
            decision.Initialized = true;
            UpdateKnownIds(state, activeIdSet, retiredIds, complete, decision);

            if (enabled)
            {
                var newItems = activeItems;
                var expiringItems = activeItems;
                bool countOnly = allowCountOnly && !complete;
                if (partial)
                {
                    // Carry forward only evidence already reserved for this kind of
                    // notice. Never feed it back into identity, count or usage tracking.
                    newItems = IncludeReserved(state.NewOffer, state, activeItems, activeIdSet, nowUtc);
                    expiringItems = IncludeReserved(state.ExpiringOffer, state, activeItems, activeIdSet, nowUtc);
                    if (state.NewOffer != null && state.NewOffer.CountOnly > 0 && state.NewOffer.Notice.CanShow(nowUtc))
                        countOnly = true;
                }
                CheckNew(key, state, newItems, nowUtc, countOnly, alreadyAccounted > 0, deferConfirmation, decision);
                CheckExpiring(key, state, expiringItems, nowUtc, deferConfirmation, decision);
            }
            else
            {
                CancelOffer(ref state.NewOffer);
                CancelOffer(ref state.ExpiringOffer);
                if (state.UnannouncedIds.Count > 0 || state.UnannouncedCount > 0) decision.StateChanged = true;
                state.UnannouncedIds.Clear();
                state.UnannouncedCount = 0;
            }
            if (decision.Reason.Length == 0) decision.Reason = baseline ? "baseline" : enabled ? "unchanged" : "disabled";
            if (decision.StateChanged || observedLater) SaveIfConfigured();
            return decision;
        }

        private static bool IsRetiredItem(ResetCreditItem item, double nowUnix)
        {
            if (item == null || string.IsNullOrEmpty(item.id)) return false;
            if (item.expiresAt > 0 && item.expiresAt <= nowUnix) return true;
            switch (item.status)
            {
                case "used": case "redeemed": case "expired": case "revoked": case "consumed": return true;
                default: return false;
            }
        }

        private static void SetUnidentified(ResetCreditSlotState state, int count, ResetCreditDecision decision)
        {
            int pending = Math.Min(state.UnannouncedCount, count);
            if (state.UnidentifiedCount != count || state.UnannouncedCount != pending) decision.StateChanged = true;
            state.UnidentifiedCount = count;
            state.UnannouncedCount = pending;
        }

        private static void UpdateKnownIds(ResetCreditSlotState state, HashSet<string> active, HashSet<string> retired,
            bool complete, ResetCreditDecision decision)
        {
            if (state.LegacyKnownIds.Count > 0 || state.LegacyNotifiedIds.Count > 0)
            {
                // Transfer old lossy spellings only when a matching real ID has been observed.
                foreach (string id in active)
                    if (MatchesLegacyId(state.LegacyNotifiedIds, id) && state.ExpiringNotifiedIds.Add(id)) decision.StateChanged = true;
                if (complete)
                {
                    state.LegacyKnownIds.Clear();
                    state.LegacyNotifiedIds.Clear();
                    decision.StateChanged = true;
                }
            }
            int removed = state.KnownIds.RemoveWhere(id => retired.Contains(id) || (complete && !active.Contains(id)));
            removed += state.ExpiringNotifiedIds.RemoveWhere(id => retired.Contains(id) || (complete && !active.Contains(id)));
            removed += state.UnannouncedIds.RemoveWhere(id => retired.Contains(id) || (complete && !active.Contains(id)));
            if (removed > 0) decision.StateChanged = true;
            foreach (string id in active)
                if (state.KnownIds.Add(id)) decision.StateChanged = true;
        }

        private static List<ResetCreditItem> IncludeReserved(ResetCreditOffer offer, ResetCreditSlotState state,
            List<ResetCreditItem> active, HashSet<string> activeIds, DateTimeOffset nowUtc)
        {
            if (offer == null || !offer.Notice.CanShow(nowUtc)) return active;
            List<ResetCreditItem> combined = null;
            foreach (var card in offer.Expiries)
            {
                // Fresh details win. UpdateKnownIds has already removed explicit
                // redemptions, revocations and expired IDs even on a partial read.
                if (activeIds.Contains(card.Key) || !state.KnownIds.Contains(card.Key)) continue;
                if (combined == null) combined = new List<ResetCreditItem>(active);
                if (combined.Count >= state.LastKnownCount) return active;
                combined.Add(new ResetCreditItem { id = card.Key, expiresAt = card.Value });
            }
            return combined ?? active;
        }

        private void CheckNew(string slot, ResetCreditSlotState state, List<ResetCreditItem> activeItems, DateTimeOffset nowUtc,
            bool allowCountOnly, bool uncertainExpiry, bool deferConfirmation, ResetCreditDecision decision)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            double soonest = 0;
            foreach (ResetCreditItem item in activeItems)
            {
                if (!state.UnannouncedIds.Contains(item.id)) continue;
                ids.Add(item.id);
                soonest = EarlierExpiry(soonest, item.expiresAt);
            }
            int countOnly = allowCountOnly ? state.UnannouncedCount : 0;
            if (deferConfirmation)
            {
                decision.PendingNewNotice = Reserve(slot, state, ref state.NewOffer, activeItems, ids, countOnly, soonest, nowUtc,
                    delegate
                    {
                        state.UnannouncedIds.ExceptWith(ids);
                        state.UnannouncedCount -= countOnly;
                        SaveIfConfigured();
                    });
                if (decision.PendingNewNotice == null) return;
            }
            else
            {
                CancelOffer(ref state.NewOffer);
                if (ids.Count + countOnly == 0) return;
                state.UnannouncedIds.ExceptWith(ids);
                state.UnannouncedCount -= countOnly;
                decision.StateChanged = true;
            }
            decision.NewCreditTriggered = true;
            decision.NewCreditCount = ids.Count + countOnly;
            decision.NewCreditExpiresAt = uncertainExpiry || countOnly > 0 ? 0 : soonest;
            decision.Reason = countOnly > 0 ? "new_credit_count" : "new_credit";
        }

        private void CheckExpiring(string slot, ResetCreditSlotState state, List<ResetCreditItem> activeItems,
            DateTimeOffset nowUtc, bool deferConfirmation, ResetCreditDecision decision)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            double nowUnix = nowUtc.ToUnixTimeSeconds(), expSoonest = 0;
            foreach (ResetCreditItem item in activeItems)
            {
                double left = item.expiresAt - nowUnix;
                if (!(left > 0 && left <= ExpiringSoonSeconds) || state.ExpiringNotifiedIds.Contains(item.id)) continue;
                ids.Add(item.id);
                expSoonest = EarlierExpiry(expSoonest, item.expiresAt);
            }
            if (deferConfirmation)
            {
                decision.PendingExpiringNotice = Reserve(slot, state, ref state.ExpiringOffer, activeItems, ids, 0, expSoonest, nowUtc,
                    delegate { state.ExpiringNotifiedIds.UnionWith(ids); SaveIfConfigured(); });
                if (decision.PendingExpiringNotice == null) return;
            }
            else CancelOffer(ref state.ExpiringOffer);
            if (ids.Count == 0) return;
            decision.ExpiringIds.AddRange(ids);
            decision.Source = state;
            decision.ExpiringTriggered = true;
            decision.ExpiringCount = ids.Count;
            decision.ExpiringSoonestAt = expSoonest;
            if (decision.Reason.Length == 0) decision.Reason = "expiring_soon";
        }

        private PendingQuotaNotice Reserve(string slot, ResetCreditSlotState state, ref ResetCreditOffer offer,
            List<ResetCreditItem> items, HashSet<string> ids, int countOnly, double expiresAt, DateTimeOffset nowUtc, Action confirm)
        {
            if (ids.Count + countOnly == 0) { CancelOffer(ref offer); return null; }
            var expiries = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var item in items) if (ids.Contains(item.id)) expiries[item.id] = item.expiresAt;
            if (offer != null && offer.ExpiresAt == expiresAt && offer.CountOnly == countOnly &&
                ids.SetEquals(offer.Expiries.Keys) && offer.Notice.CanShow(nowUtc))
            {
                offer.Expiries = expiries;
                return null;
            }
            CancelOffer(ref offer);
            var notice = new PendingQuotaNotice(at =>
            {
                ResetCreditSlotState current;
                double now = at.ToUnixTimeSeconds();
                return now >= state.LastObservedAt && (expiresAt <= 0 || now < expiresAt) &&
                    states.TryGetValue(slot, out current) && current == state;
            }, confirm);
            offer = new ResetCreditOffer { Expiries = expiries, CountOnly = countOnly, ExpiresAt = expiresAt, Notice = notice };
            return notice;
        }

        private static void CancelOffer(ref ResetCreditOffer offer)
        {
            if (offer == null) return;
            offer.Notice.Cancel();
            offer = null;
        }

        private static double EarlierExpiry(double current, double candidate)
        {
            return candidate > 0 && (current <= 0 || candidate < current) ? candidate : current;
        }

        internal void ConfirmExpiring(string slot, ResetCreditDecision decision)
        {
            ResetCreditSlotState state;
            if (decision == null || !decision.ExpiringTriggered || decision.PendingExpiringNotice != null ||
                !states.TryGetValue(SafeSlot(slot), out state) || state != decision.Source) return;
            bool changed = false;
            foreach (string id in decision.ExpiringIds)
                if (state.KnownIds.Contains(id) && state.ExpiringNotifiedIds.Add(id)) changed = true;
            if (changed) SaveIfConfigured();
        }

        internal static ResetCreditTracker Load(string root)
        {
            var tracker = new ResetCreditTracker();
            tracker.LoadState(root);
            return tracker;
        }

        protected override ResetCreditSlotState ParseRow(string[] parts)
        {
            int count;
            if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) count = 0;
            var state = new ResetCreditSlotState
            {
                Initialized = parts[1] == "1",
                LastKnownCount = Math.Max(0, count)
            };
            bool version2 = parts.Length >= 12 && parts[6] == "v2";
            AddIds(version2 ? state.KnownIds : state.LegacyKnownIds, parts[3], version2);
            AddIds(version2 ? state.ExpiringNotifiedIds : state.LegacyNotifiedIds, parts[4], version2);
            int unidentified;
            if (parts.Length > 5 && int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out unidentified))
                state.UnidentifiedCount = Math.Max(0, Math.Min(state.LastKnownCount, unidentified));
            else state.UnidentifiedCount = Math.Max(0, state.LastKnownCount - state.KnownIds.Count - state.LegacyKnownIds.Count);
            if (version2)
            {
                AddIds(state.UnannouncedIds, parts[7], true);
                state.UnannouncedIds.IntersectWith(state.KnownIds);
                int unannounced;
                if (int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out unannounced))
                    state.UnannouncedCount = Math.Max(0, Math.Min(state.UnidentifiedCount, unannounced));
                double observedAt;
                if (double.TryParse(parts[9], NumberStyles.Float, CultureInfo.InvariantCulture, out observedAt) &&
                    observedAt > 0 && observedAt <= 253402300799)
                    state.LastObservedAt = observedAt;
                AddIds(state.LegacyKnownIds, parts[10], true);
                AddIds(state.LegacyNotifiedIds, parts[11], true);
            }
            long confirmedAt;
            if (version2 && parts.Length >= 14 &&
                long.TryParse(parts[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out confirmedAt))
            {
                state.Identity = parts[12];
                state.ConfirmedAt = confirmedAt;
            }
            return state;
        }

        protected override void AppendRow(StringBuilder sb, string key, ResetCreditSlotState s)
        {
            sb.Append(key).Append('|')
              .Append(s.Initialized ? "1" : "0").Append('|')
              .Append(s.LastKnownCount.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(JoinIds(s.KnownIds)).Append('|')
              .Append(JoinIds(s.ExpiringNotifiedIds)).Append('|')
              .Append(s.UnidentifiedCount.ToString(CultureInfo.InvariantCulture)).Append("|v2|")
              .Append(JoinIds(s.UnannouncedIds)).Append('|')
              .Append(s.UnannouncedCount.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(s.LastObservedAt.ToString("R", CultureInfo.InvariantCulture)).Append('|')
              .Append(JoinIds(s.LegacyKnownIds)).Append('|')
              .Append(JoinIds(s.LegacyNotifiedIds)).Append('|')
              .Append(SanitizeField(s.Identity)).Append('|')
              .Append(s.ConfirmedAt.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        private static bool MatchesLegacyId(HashSet<string> ids, string id)
        {
            return ids.Count > 0 && (ids.Contains(id) || ids.Contains(id.Replace("|", "_").Replace(",", "_")
                .Replace("\r", "").Replace("\n", "").Trim()));
        }

        private static string JoinIds(HashSet<string> ids)
        {
            var list = new List<string>();
            foreach (string id in ids)
            {
                // Preserve UTF-16 code units, including an ID truncated in the middle of a surrogate pair.
                var chars = id.ToCharArray();
                var bytes = new byte[chars.Length * sizeof(char)];
                Buffer.BlockCopy(chars, 0, bytes, 0, bytes.Length);
                list.Add(Convert.ToBase64String(bytes));
            }
            list.Sort(StringComparer.Ordinal);
            return string.Join(",", list.ToArray());
        }
        private static void AddIds(HashSet<string> dest, string csv, bool encoded)
        {
            if (string.IsNullOrEmpty(csv)) return;
            foreach (string raw in csv.Split(','))
            {
                string id = raw.Trim();
                if (id.Length == 0) continue;
                if (encoded)
                {
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(id); }
                    catch (FormatException) { continue; }
                    if (bytes.Length == 0 || bytes.Length % sizeof(char) != 0) continue;
                    var chars = new char[bytes.Length / sizeof(char)];
                    Buffer.BlockCopy(bytes, 0, chars, 0, bytes.Length);
                    id = new string(chars);
                }
                dest.Add(id);
            }
        }
    }
}
