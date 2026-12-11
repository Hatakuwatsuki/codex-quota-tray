using System;
using System.Collections.Generic;
#if !DISPLAY_POLICY_ONLY
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
#endif

namespace QuotaTrayApp
{
    internal sealed class DisplayAccount
    {
        internal readonly string Slot, Plan;
        internal readonly bool QueryFailed;
        internal DisplayAccount(string slot, string plan) : this(slot, plan, false) { }
        internal DisplayAccount(string slot, string plan, bool queryFailed) { Slot = slot; Plan = plan; QueryFailed = queryFailed; }
    }
    internal sealed class DisplayPreferences
    {
        public string[] traySlots;
        public string desktopSlot;
        public DisplayPreferences() { }
        internal DisplayPreferences(string[] slots, string desktop) { traySlots = slots; desktopSlot = desktop; }
    }
    internal enum AccountToastKind
    {
        General, VoucherExpiring, DailyPace, QuotaThreshold, Recovery, VoucherNew, EarlyReset, Exhausted
    }
    internal sealed class AccountToastBatch
    {
        internal bool SoundClaimed;
    }
    internal sealed class QuotaToastReading
    {
        internal double Minutes, Deadline, Used, ReplacedDeadline;
        internal bool ConfirmedNew, DailyPaceReached;
        internal string ThresholdBody;
        internal int? DailyPaceRemaining;
        internal QuotaActivity Activity;
    }
    internal sealed class AccountToastEntry
    {
        internal string Slot, Label, Body, Sound, EmailMask;
        internal bool UpdateNotice;
        internal int? DailyPaceRemaining;
        internal QuotaActivity Activity;
        internal AccountToastKind Kind;
        internal bool? LongWindow;
        internal bool AwaitingFreshQuota;
        internal double WindowMinutes, Deadline, ExpiresAt, QueuedUntil;
        internal int Threshold;
        internal AccountToastBatch Batch;
    }
    internal sealed class AccountToastQueue
    {
        private const int PendingSeconds = 60;
        private const int ExhaustionPendingSeconds = 120;
        private readonly List<AccountToastEntry> entries = new List<AccountToastEntry>();
        private readonly Func<DateTimeOffset> clock;

        internal AccountToastQueue(Func<DateTimeOffset> clock = null)
        {
            this.clock = clock ?? delegate { return DateTimeOffset.UtcNow; };
        }

        internal void Enqueue(string label, string body, string sound) { Enqueue(null, label, body, sound); }
        internal void Enqueue(string slot, string label, string body, string sound, string emailMask = null,
            int? dailyPaceRemaining = null, bool updateNotice = false, QuotaActivity activity = null)
        {
            entries.Add(new AccountToastEntry { Slot = slot, Label = label, Body = body, Sound = sound,
                EmailMask = emailMask, UpdateNotice = updateNotice, DailyPaceRemaining = dailyPaceRemaining, Activity = activity });
        }

        internal void AddAccountSample(string slot, IList<AccountToastEntry> alerts, QuotaToastReading shortReading,
            QuotaToastReading longReading, bool vouchersEmpty = false)
        {
            double now = clock().ToUnixTimeSeconds();
            entries.RemoveAll(entry => (entry.Slot == slot && (entry.LongWindow.HasValue ?
                OutdatedQuota(entry, entry.LongWindow.Value ? longReading : shortReading, now) : vouchersEmpty && IsVoucher(entry))) || Expired(entry, now));

            var batch = new AccountToastBatch();
            foreach (AccountToastEntry entry in alerts)
            {
                entry.Batch = batch;
                entry.QueuedUntil = now + (entry.Kind == AccountToastKind.Exhausted ? ExhaustionPendingSeconds : PendingSeconds);
                if (Expired(entry, now)) continue;
                if (entry.Kind == AccountToastKind.QuotaThreshold || IsVoucher(entry))
                    entries.RemoveAll(old => old.Slot == slot && old.Kind == entry.Kind && old.LongWindow == entry.LongWindow);
                entries.Add(entry);
            }
        }

        private static bool OutdatedQuota(AccountToastEntry entry, QuotaToastReading reading, double now)
        {
            // A confirmed early reset is an event, including when the server still returns its previous cutoff.
            if (entry.Kind == AccountToastKind.EarlyReset) return reading != null && reading.ConfirmedNew;
            if (reading == null) return SuspendQuota(entry);
            if (reading.ConfirmedNew || entry.WindowMinutes != reading.Minutes) return true;
            double tolerance = QuotaWindow.WindowDeadlineTolerance(reading.Minutes);
            if (entry.Deadline > 0 && reading.Deadline > 0 && Math.Abs(entry.Deadline - reading.Deadline) > tolerance &&
                (reading.ReplacedDeadline <= 0 || Math.Abs(entry.Deadline - reading.ReplacedDeadline) > tolerance)) return true;
            if (entry.Kind == AccountToastKind.Exhausted)
            {
                if (!QuotaWindow.IsExhausted(reading.Used)) return true;
                if (entry.AwaitingFreshQuota && entry.Deadline > 0 && reading.Deadline > 0)
                {
                    entry.AwaitingFreshQuota = false;
                    entry.QueuedUntil = now + ExhaustionPendingSeconds;
                }
                if (!entry.AwaitingFreshQuota && reading.Deadline > 0) entry.Deadline = reading.Deadline;
                return false;
            }
            if (reading.Deadline > 0) entry.Deadline = reading.Deadline;
            if (entry.Kind == AccountToastKind.DailyPace) return !reading.DailyPaceReached;
            if (entry.Kind != AccountToastKind.QuotaThreshold) return false;
            if (reading.Used < entry.Threshold || QuotaWindow.IsExhausted(reading.Used)) return true;
            entry.Body = reading.ThresholdBody;
            entry.DailyPaceRemaining = reading.DailyPaceRemaining;
            entry.Activity = reading.Activity;
            return false;
        }

        private static bool Expired(AccountToastEntry entry, double now)
        {
            bool waitingInKnownWindow = entry.AwaitingFreshQuota && entry.Deadline > 0;
            return (!waitingInKnownWindow && entry.QueuedUntil > 0 && entry.QueuedUntil <= now) ||
                (entry.Kind != AccountToastKind.EarlyReset && entry.Deadline > 0 && entry.Deadline <= now) ||
                (entry.ExpiresAt > 0 && entry.ExpiresAt <= now);
        }

        private static bool SuspendQuota(AccountToastEntry entry)
        {
            if (entry.Kind == AccountToastKind.EarlyReset) return false;
            if (entry.Kind != AccountToastKind.Exhausted) return true;
            entry.AwaitingFreshQuota = true;
            return false;
        }

        private static bool IsVoucher(AccountToastEntry entry)
        {
            return entry.Kind == AccountToastKind.VoucherNew || entry.Kind == AccountToastKind.VoucherExpiring;
        }

        internal void Remove(string slot) { entries.RemoveAll(entry => entry.Slot == slot); }
        internal void SuspendQuota(string slot, bool? longWindow)
        {
            entries.RemoveAll(entry => entry.Slot == slot && entry.LongWindow.HasValue &&
                (!longWindow.HasValue || entry.LongWindow == longWindow) && SuspendQuota(entry));
        }
        internal void RemoveQuotaTiers(string slot)
        {
            entries.RemoveAll(entry => (slot == null || entry.Slot == slot) && entry.LongWindow.HasValue &&
                entry.Kind != AccountToastKind.DailyPace);
        }
        internal void RemoveDailyPace(string slot)
        {
            entries.RemoveAll(entry => (slot == null || entry.Slot == slot) && entry.Kind == AccountToastKind.DailyPace);
        }
        internal void RemoveVouchers(string slot)
        {
            entries.RemoveAll(entry => (slot == null || entry.Slot == slot) && IsVoucher(entry));
        }

        internal AccountToastEntry Take(bool active)
        {
            double now = clock().ToUnixTimeSeconds();
            entries.RemoveAll(entry => Expired(entry, now));
            if (active) return null;
            int chosen = -1;
            for (int i = 0; i < entries.Count; i++)
            {
                AccountToastEntry candidate = entries[i];
                if (candidate.AwaitingFreshQuota) continue;
                if (chosen < 0) { chosen = i; continue; }
                AccountToastEntry current = entries[chosen];
                bool weeklyExhaustedFirst = candidate.Kind == AccountToastKind.Exhausted && current.Kind == AccountToastKind.Exhausted &&
                    candidate.Batch == current.Batch && candidate.LongWindow == true && current.LongWindow == false;
                if (candidate.Kind > current.Kind || weeklyExhaustedFirst) chosen = i;
            }
            if (chosen < 0) return null;
            AccountToastEntry next = entries[chosen];
            entries.RemoveAt(chosen);
            if (next.Batch != null && !String.IsNullOrEmpty(next.Sound))
            {
                bool pausedExhaustion = entries.Exists(entry => entry.Batch == next.Batch && entry.AwaitingFreshQuota);
                if (next.Batch.SoundClaimed || pausedExhaustion) next.Sound = String.Empty;
                else next.Batch.SoundClaimed = true;
            }
            return next;
        }
        internal void Clear() { entries.Clear(); }
    }
    internal static class DisplayPolicy
    {
        internal static bool ValidSlot(string slot) { return slot != null && slot.Length == 1 && slot[0] >= 'a' && slot[0] <= 'e'; }
        internal static bool IsValid(IList<DisplayAccount> accounts, DisplayPreferences prefs)
        {
            if (accounts == null || accounts.Count == 0 || accounts.Count > 5 || prefs == null || prefs.traySlots == null || prefs.traySlots.Length == 0 || prefs.traySlots.Length > 5) return false;
            var connected = new HashSet<string>();
            foreach (DisplayAccount a in accounts) if (a == null || !ValidSlot(a.Slot) || !connected.Add(a.Slot)) return false;
            var selected = new HashSet<string>();
            foreach (string slot in prefs.traySlots) if (!connected.Contains(slot) || !selected.Add(slot)) return false;
            return prefs.desktopSlot == "auto" || (ValidSlot(prefs.desktopSlot) && connected.Contains(prefs.desktopSlot));
        }
        internal static DisplayPreferences Resolve(IList<DisplayAccount> accounts, DisplayPreferences prefs, HashSet<string> previousBindings)
        {
            var connected = new HashSet<string>();
            foreach (DisplayAccount account in accounts) connected.Add(account.Slot);
            var shown = new List<string>();
            if (prefs != null && prefs.traySlots != null)
                foreach (string slot in prefs.traySlots)
                    if (connected.Contains(slot) && !shown.Contains(slot)) shown.Add(slot);
            if (shown.Count == 0)
                foreach (DisplayAccount account in accounts) shown.Add(account.Slot);
            else if (previousBindings != null)
                foreach (DisplayAccount account in accounts)
                    if (!previousBindings.Contains(account.Slot) && !shown.Contains(account.Slot)) shown.Add(account.Slot);
            string desktop = prefs != null && (prefs.desktopSlot == "auto" || connected.Contains(prefs.desktopSlot)) ? prefs.desktopSlot : "auto";
            if (IsValid(accounts, prefs) && desktop == prefs.desktopSlot && shown.Count == prefs.traySlots.Length) return prefs;
            return new DisplayPreferences(shown.ToArray(), desktop);
        }
        internal static string ChooseDesktop(IList<DisplayAccount> accounts, DisplayPreferences prefs)
        {
            if (!IsValid(accounts, prefs)) return null;
            if (prefs.desktopSlot != "auto") return prefs.desktopSlot;
            string best = null; int rank = -1;
            foreach (DisplayAccount a in accounts)
            {
                if (Array.IndexOf(prefs.traySlots, a.Slot) < 0) continue;
                string plan = (a.Plan ?? "").ToLowerInvariant();
                int r = plan.StartsWith("pro", StringComparison.Ordinal) ? 2 : plan == "plus" ? 1 : 0;
                if (r > rank || (r == rank && string.CompareOrdinal(a.Slot, best) < 0)) { best = a.Slot; rank = r; }
            }
            return best;
        }
    }
#if !DISPLAY_POLICY_ONLY
    internal static class AccountOperationGate { internal static readonly object Sync = new object(); }

    internal sealed class QuotaReminderHistory
    {
        private sealed class Entry
        {
            public string Identity;
            public int Level;
            public double WindowMinutes;
            public NotifyWindow.SavedSample Sample;
        }

        private sealed class ActivityEntry
        {
            public string Identity;
            public PollCadencePolicy.SavedActivity Activity;
        }

        private readonly string path, activityPath;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Dictionary<string, Entry> entries;
        private readonly Dictionary<string, ActivityEntry> activities;
        private bool dirty, activitiesDirty;

        internal QuotaReminderHistory(string root)
        {
            path = Path.Combine(root, "quota-reminder-state.json");
            activityPath = Path.Combine(root, "quota-activity-state.json");
            entries = ReadFile<Entry>(path);
            activities = ReadFile<ActivityEntry>(activityPath);
        }

        private Dictionary<string, T> ReadFile<T>(string file)
        {
            try
            {
                var saved = json.Deserialize<Dictionary<string, T>>(File.ReadAllText(file, Encoding.UTF8));
                if (saved != null) return saved;
            }
            catch { }
            return new Dictionary<string, T>();
        }

        internal static string IdentityKey(ConnectedIdentity identity)
        {
            using (var sha = SHA256.Create())
            {
                string key = identity.userId + "\n" + identity.accountId;
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(key)));
            }
        }

        private static string Key(string slot, bool longWindow) { return slot + (longWindow ? "-long" : "-short"); }

        internal PollCadencePolicy.SavedActivity ReadActivity(string slot, string identity)
        {
            ActivityEntry entry;
            return activities.TryGetValue(slot, out entry) && entry != null && entry.Identity == identity
                ? entry.Activity : null;
        }

        internal void RecordActivity(string slot, string identity, PollCadencePolicy.SavedActivity activity)
        {
            if (activity == null) return;
            activities[slot] = new ActivityEntry { Identity = identity, Activity = activity };
            activitiesDirty = true;
            Save();
        }

        internal void BreakActivity(string slot, string identity)
        {
            ActivityEntry entry;
            if (activities.TryGetValue(slot, out entry) && entry != null && entry.Identity == identity)
            {
                activities.Remove(slot);
                activitiesDirty = true;
            }
            if (activitiesDirty) Save();
        }

        internal WindowInfo PreviousLongWindow(string slot, string identity)
        {
            Entry entry;
            if (!entries.TryGetValue(Key(slot, true), out entry) || entry == null ||
                entry.Identity != identity || entry.Sample == null) return null;
            return new WindowInfo { used = entry.Sample.Used, resetsAt = entry.Sample.Reset, windowMins = entry.WindowMinutes };
        }

        internal void Restore(string slot, string identity, int level, bool longWindow, WindowInfo window, NotifyWindow rule, double replacedDeadline = 0)
        {
            if (rule.HasSample) return;
            Entry entry;
            if (entries.TryGetValue(Key(slot, longWindow), out entry) && entry != null &&
                entry.Identity == identity && entry.Level == level && entry.WindowMinutes == window.windowMins)
            {
                rule.Restore(entry.Sample, window.resetsAt);
                if (replacedDeadline > 0) rule.Restore(entry.Sample, replacedDeadline);
            }
        }

        internal void Record(string slot, string identity, int level, bool longWindow, WindowInfo window, NotifyWindow rule)
        {
            string key = Key(slot, longWindow);
            Entry previous;
            if (window.resetsAt <= 0 || !rule.HasSample)
            {
                if (entries.Remove(key)) dirty = true;
            }
            else if (!entries.TryGetValue(key, out previous) || previous == null || previous.Sample == null ||
                previous.Identity != identity || previous.Level != level || previous.WindowMinutes != window.windowMins ||
                previous.Sample.Reset != window.resetsAt || previous.Sample.Used != window.used)
            {
                entries[key] = new Entry { Identity = identity, Level = level,
                    WindowMinutes = window.windowMins, Sample = rule.Capture() };
                dirty = true;
            }
            Save();
        }

        internal void Forget(string slot, bool clearActivity = false)
        {
            bool removedShort = entries.Remove(Key(slot, false));
            bool removedLong = entries.Remove(Key(slot, true));
            if (removedShort || removedLong) dirty = true;
            if (clearActivity && activities.Remove(slot)) activitiesDirty = true;
            Save();
        }

        private void Save()
        {
            if (dirty && WriteFile(path, entries)) dirty = false;
            if (activitiesDirty && WriteFile(activityPath, activities)) activitiesDirty = false;
        }

        private bool WriteFile(string file, object rows)
        {
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(rows), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }

    internal sealed class QuotaWindowFreshness
    {
        internal string ShortError, LongError;
        internal DateTime ShortLastSuccess, LongLastSuccess;
        internal string ErrorFor(bool longWindow) { return longWindow ? LongError : ShortError; }
        internal DateTime LastSuccessFor(bool longWindow) { return longWindow ? LongLastSuccess : ShortLastSuccess; }
    }

    internal enum AccountRefreshPhase { Idle, Refreshing, Succeeded, PartiallyFailed, Failed }

    internal sealed class AccountRefreshStatus
    {
        internal static readonly AccountRefreshStatus Idle = new AccountRefreshStatus(AccountRefreshPhase.Idle);
        internal static readonly AccountRefreshStatus Refreshing = new AccountRefreshStatus(AccountRefreshPhase.Refreshing);
        internal readonly AccountRefreshPhase Phase;
        internal readonly string Error;
        internal AccountRefreshStatus(AccountRefreshPhase phase, string error = null) { Phase = phase; Error = error; }
    }

    internal sealed class MultiAccountController : IDisposable
    {
        // One click covers the accounts present at the start. While a reply is waiting
        // to be applied, it stays issued so the worker does not query it again for this click.
        private sealed class ManualQuotaRefresh
        {
            internal readonly HashSet<string> Pending = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> Issued = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> Targeted = new HashSet<string>(StringComparer.Ordinal);
            internal readonly TimeSpan Deadline;
            internal bool WaitingForBindings, DiscoveryRequested;
            internal string RequestedSlot;
            internal int Succeeded, Failed;
            internal string Error;
            internal ManualQuotaRefresh(TimeSpan deadline) { Deadline = deadline; }
            internal bool Wants(string slot) { return Pending.Contains(slot) && !Issued.Contains(slot); }
        }

        private sealed class State
        {
            internal ConnectedSlot account;
            internal string reminderIdentity;
            internal ConnectionReply reply, EvaluationReply;
            internal WorkResult LatestWork;
            internal DateTime lastSuccess;
            internal DateTime ShortLastSuccess, LongLastSuccess;
            internal DateTime ShortPublishedUtc, LongPublishedUtc;
            internal TimeSpan DiscoveredAt, ShortReadAt, LongReadAt;
            internal string ShortWindowError, LongWindowError;
            internal string DisplayAccountError, DisplayShortError, DisplayLongError;
            internal int lastVerifiedNetworkLoss;
            internal string error = "not_checked", FailedPhase;
            internal int RefreshFailureCount;
            internal NativeTrayIcon icon;
            internal string iconKey;
            internal NotifyWindow tier, fixedWindow;
            internal int level = int.MinValue;
            internal DateTime lastCreditDetailUtc = DateTime.MinValue;
            internal int lastCreditCount = -1;
            internal bool forceCreditDetail;
            internal ResetCreditsInfo cachedResetCredits;
            internal bool FreshVouchersEmpty;
            internal QuotaActivities Activities;
            internal TimeSpan ActivityReadAt, CadenceReadAt;
            internal DateTime CadenceFinishedUtc;
            internal int CadenceNetworkLoss;
            internal readonly PollCadencePolicy Cadence = new PollCadencePolicy();
            internal readonly WeeklyQuotaPace WeeklyPace = new WeeklyQuotaPace();
            internal readonly PollQuerySchedule Schedule = new PollQuerySchedule();
        }
        private sealed class WorkResult
        {
            internal string command, slot;
            internal ConnectionReply reply;
            internal ConnectedIdentity expected;
            internal int generation, networkLossSequence;
            internal bool creditDetailsRequested, manualAtStart, Applied;
            internal bool refreshExistingBindings = true;
            internal ManualQuotaRefresh manualRefresh;
            internal string ManualError;
            internal QuotaActivities activities;
            internal PollCadencePolicy.SavedActivity activityCheckpoint;
            internal TimeSpan readAt, queryStartedAt;
            internal DateTime startedUtc, completedUtc, accountNextQueryUtc, sharedNextQueryUtc;
        }
        private sealed class RecentQuery
        {
            public string slot, trigger, startedUtc, finishedUtc, error, failedPhase, failedMethod, accountNextQueryUtc, sharedNextQueryUtc;
            public int? rpcCode;
            public bool success;
            public double? primaryUsedPercent, secondaryUsedPercent;
        }
        private const int RecentQueryCapacity = 32;
        private readonly TrayContext host;
        private readonly string root, script;
        private readonly AccountQueryRuntime queryRuntime;
        private readonly AppSettings settings;
        private readonly ContextMenuStrip menu;
        private readonly Dictionary<string, State> states = new Dictionary<string, State>();
        private readonly object gate = new object(), processGate = new object();
        private readonly Queue<WorkResult> results = new Queue<WorkResult>();
        private readonly List<RecentQuery> recentQueries = new List<RecentQuery>(RecentQueryCapacity);
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Thread worker;
        private volatile bool stopped;
        private bool listNeeded = true, listPending;
        private bool refreshExistingBindings = true;
        private int listRetries;
        private TimeSpan listRetryAt;
        private readonly HashSet<string> refreshSlots = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> manualRefreshSlots = new HashSet<string>(StringComparer.Ordinal);
        private ManualQuotaRefresh manualRefresh;
        private TimeSpan nextManualRefreshAt;
        private AccountRefreshStatus refreshStatus = AccountRefreshStatus.Idle, publishedRefreshStatus = AccountRefreshStatus.Idle;
        private bool networkUnavailable, networkRecoveryPending, watchingNetwork;
        private int networkLossSequence;
        private bool displayOffline;
        private int displayNetworkLoss;
        private string selected, desktopSource;
        private int generation;
        private Process active;
        private DisplayPreferences prefs;
        private Form settingsForm;
        private AccountOverviewForm overviewForm;
        private bool groupActive;
        private string groupError;
        private readonly DailyPaceTracker dailyPace;
        private readonly ResetCreditTracker resetCreditsTracker;
        private readonly QuotaReminderHistory reminderHistory;
        private readonly long pollClockEpochTicks = DateTime.UtcNow.Ticks;
        private readonly Stopwatch pollClock = Stopwatch.StartNew();
        internal const int QuotaReadMaxAgeSeconds = 120; // Two ordinary idle polling intervals.
        internal const int RefreshFailureNoticeThreshold = 4;
        internal const int QuotaWindowExpiryGraceSeconds = 60; // Allow one idle poll for the server to publish the reset.
        private bool bindingsDiscovered;
        private int registeredSlots;
        internal bool Managed { get; private set; }
        internal bool HasOpenWindows { get { return overviewForm != null && !overviewForm.IsDisposed; } }
        internal AccountRefreshStatus RefreshStatus { get { lock (gate) return refreshStatus; } }

        internal MultiAccountController(TrayContext host, string root, string nodeExe, string codexExe, AppSettings settings,
            ContextMenuStrip menu, AccountQueryRuntime runtime = null)
        {
            this.host = host; this.root = root; this.settings = settings; this.menu = menu;
            queryRuntime = runtime ?? new AccountQueryRuntime(codexExe, nodeExe);
            script = AccountConnectionForm.EnsureScript(root);
            dailyPace = DailyPaceTracker.Load(root);
            resetCreditsTracker = ResetCreditTracker.Load(root);
            reminderHistory = new QuotaReminderHistory(root);
            try { prefs = new JavaScriptSerializer().Deserialize<DisplayPreferences>(File.ReadAllText(Path.Combine(root, "display-settings.json"), Encoding.UTF8)); } catch { prefs = null; }
            try
            {
                lock (gate)
                {
                    NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                    watchingNetwork = true;
                    networkUnavailable = !NetworkInterface.GetIsNetworkAvailable();
                    if (networkUnavailable) networkLossSequence = 1;
                }
            }
            catch (NetworkInformationException) { }
            worker = new Thread(WorkerLoop); worker.IsBackground = true; worker.Name = "Multi-account quota"; worker.Start();
        }

        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            lock (gate)
            {
                if (stopped || networkUnavailable == !e.IsAvailable) return;
                networkUnavailable = !e.IsAvailable;
                networkRecoveryPending = e.IsAvailable;
                if (networkUnavailable) networkLossSequence++;
                wake.Set();
            }
        }
        private static bool SameIdentity(ConnectedIdentity a, ConnectedIdentity b)
        {
            return a != null && b != null && !string.IsNullOrEmpty(a.userId) && !string.IsNullOrEmpty(a.accountId) && a.userId == b.userId && a.accountId == b.accountId;
        }
        private static string SafePlan(string value) { return PlanNames.Store(value); }
        private static string Mask(string value)
        {
            return AccountEmailMask.Safe(value);
        }
        private static string SafeCode(string value)
        {
            switch (value)
            {
                case "timeout": case "cancelled": case "identity_mismatch": case "not_connected": case "keyring_unavailable":
                case "busy": case "account_busy": case "store_busy": case "no_quota_data": case "server_error": case "invalid_response":
                case "node_start_failed": case "codex_launch_failed": case "codex_transport_closed": case "rate_limited": case "auth_failed":
                case "query_runtime_unavailable": case "identity_unavailable": case "storage_error": case "unsafe_path": case "missing_environment":
                    return value;
                default: return "client_error";
            }
        }
        private static string ErrorText(string code)
        {
            switch (code) { case "identity_mismatch": return L.T("账号身份变化，已停止读取。"); case "timeout": return L.T("连接超时，请重试。"); case "not_connected": return L.T("请先连接此账号。"); case "keyring_unavailable": return L.T("Windows 凭据库不可用，已停止连接。"); case "auth_failed": return L.T("当前绑定的登录不可用，请重新绑定账号。"); case "query_runtime_unavailable": return L.T("额度查询组件暂不可用，正在自动重试。"); case "node_start_failed": case "codex_launch_failed": return AccountConnectionForm.ConnectionError(code); default: return L.T("额度查询失败"); }
        }
        private static string PlanTitle(string value) { return PlanNames.Title(value); }
        private static int SlotNumber(string slot)
        {
            if (slot != null && slot.Length == 1 && slot[0] >= 'a' && slot[0] <= 'z') return slot[0] - 'a' + 1;
            int number; return Int32.TryParse(slot, out number) && number > 0 ? number : 1;
        }
        private static string AccountMask(State state)
        {
            ConnectedSlot account = state.account;
            return Mask(account.emailMask ?? (account.identity == null ? null : account.identity.emailMask));
        }

        private static string AccountPlan(State s)
        {
            return PlanTitle(s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan));
        }

        private string LabelFor(State s)
        {
            string plan=AccountPlan(s);
            string email=AccountMask(s);
            return L.F("账号 {0}", SlotNumber(s.account.slot)) + "  |  " + plan + "  |  " + email;
        }
        private List<DisplayAccount> Accounts()
        {
            var list = new List<DisplayAccount>();
            foreach (State s in states.Values) list.Add(new DisplayAccount(s.account.slot, SafePlan(s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan))));
            return list;
        }
        private void WorkerLoop()
        {
            var requestBudget = new PollQuerySchedule(shared: true);
            while (!stopped)
            {
                bool list, listRefreshesExisting = false, includeDetails = false; int gen;
                bool beganOffline = false;
                int lastNetworkLoss = 0;
                State candidate = null;
                ConnectedSlot account = null;
                WorkResult query = null;
                lock (gate)
                {
                    if (networkRecoveryPending)
                    {
                        networkRecoveryPending = false;
                        requestBudget.RetryAfterNetworkRecovery();
                        foreach (State state in states.Values) state.Schedule.RetryAfterNetworkRecovery();
                    }
                    TimeSpan now = pollClock.Elapsed;
                    if (manualRefresh != null && !manualRefresh.WaitingForBindings &&
                        manualRefresh.Issued.Count == 0 && requestBudget.IsRateLimited(now))
                        FinishRefresh("rate_limited");
                    list = listNeeded && now >= listRetryAt;
                    gen = generation;
                    if (list)
                    {
                        listNeeded = false;
                        listPending = true;
                        listRefreshesExisting = refreshExistingBindings;
                    }
                    else
                    {
                        bool manualOnly = !requestBudget.CanQuery(now);
                        if (!listPending && (!manualOnly || requestBudget.CanQuery(now, true, true)))
                            candidate = NextAccount(now, manualOnly);
                        if (candidate != null)
                        {
                            account = candidate.account;
                            beganOffline = networkUnavailable;
                            lastNetworkLoss = networkLossSequence;
                            bool manual = manualRefreshSlots.Remove(account.slot);
                            bool refresh = refreshSlots.Remove(account.slot);
                            query = new WorkResult { command = "query", slot = account.slot, expected = account.identity,
                                generation = gen, networkLossSequence = lastNetworkLoss, queryStartedAt = now };
                            candidate.LatestWork = query;
                            if (manualRefresh != null && manualRefresh.Wants(account.slot))
                            {
                                query.manualRefresh = manualRefresh;
                                manualRefresh.Issued.Add(account.slot);
                            }
                            query.manualAtStart = query.manualRefresh != null || manual;
                            includeDetails = query.manualAtStart || refresh || candidate.forceCreditDetail ||
                                candidate.lastCreditDetailUtc == DateTime.MinValue ||
                                (DateTime.UtcNow - candidate.lastCreditDetailUtc).TotalMinutes >= ResetCreditTracker.DetailIntervalMinutes;
                        }
                    }
                }
                if (list)
                {
                    TimeSpan ignored;
                    ConnectionReply reply = Execute("list", "", false, out ignored);
                    lock (gate)
                    {
                        if (gen != generation) continue;
                        int retrySeconds = reply.ok ? 0 : BindingDiscoveryRetrySeconds(reply.code, listRetries);
                        if (retrySeconds > 0)
                        {
                            if (manualRefresh != null && manualRefresh.WaitingForBindings) FinishRefresh(SafeCode(reply.code));
                            if (listRetries == 0 && (reply.code == "query_runtime_unavailable" || reply.code == "node_start_failed"))
                                results.Enqueue(new WorkResult { command = "list", reply = reply, generation = gen });
                            listRetries++;
                            listRetryAt = pollClock.Elapsed.Add(TimeSpan.FromSeconds(retrySeconds));
                            listNeeded = true;
                            listPending = false;
                        }
                        else results.Enqueue(new WorkResult { command = "list", reply = reply, generation = gen,
                            refreshExistingBindings = listRefreshesExisting });
                    }
                }
                else if (candidate != null)
                {
                    if (candidate.CadenceNetworkLoss != lastNetworkLoss)
                    {
                        // A disconnect can occur between two otherwise successful queries.
                        candidate.Cadence.ClearSample();
                        candidate.CadenceNetworkLoss = lastNetworkLoss;
                    }
                    TimeSpan started;
                    ConnectionReply reply = Execute("query", account.slot, includeDetails, out started);
                    TimeSpan finished = pollClock.Elapsed;
                    DateTime completedUtc = DateTime.UtcNow;
                    if (reply.ok)
                    {
                        reply = SameIdentity(account.identity, reply.identity) && reply.slot == account.slot
                            ? TrayContext.NormalizeMultiReply(reply)
                            : new ConnectionReply { code = "identity_mismatch" };
                    }
                    int interval = PollCadencePolicy.NormalSeconds;
                    if (reply.ok)
                    {
                        DateTime sampledUtc = QuotaSampleUtc(reply.at, completedUtc);
                        WindowInfo shortWindow = WindowExpired(reply.primary, sampledUtc) ? null : reply.primary;
                        WindowInfo longWindow = WindowExpired(reply.secondary, sampledUtc) ? null : reply.secondary;
                        if (finished - candidate.CadenceReadAt > TimeSpan.FromSeconds(QuotaReadMaxAgeSeconds) ||
                            (candidate.CadenceFinishedUtc != DateTime.MinValue &&
                                completedUtc - candidate.CadenceFinishedUtc > TimeSpan.FromSeconds(QuotaReadMaxAgeSeconds)))
                            candidate.Cadence.ClearSample();
                        interval = candidate.Cadence.RecordSample(shortWindow, longWindow, finished);
                        candidate.CadenceReadAt = finished;
                        candidate.CadenceFinishedUtc = completedUtc;
                    }
                    else if (reply.code != "cancelled") candidate.Cadence.ClearSample();
                    var checkpoint = reply.ok ? candidate.Cadence.CaptureActivity(pollClockEpochTicks) : null;
                    lock (gate)
                    {
                        PollQueryOutcome outcome = QueryOutcome(reply, beganOffline || lastNetworkLoss != networkLossSequence,
                            beganOffline && networkUnavailable);
                        requestBudget.Record(started, finished, PollCadencePolicy.FastSeconds, outcome);
                        candidate.Schedule.Record(started, finished, interval, outcome);
                        query.reply = reply;
                        query.creditDetailsRequested = includeDetails;
                        query.activities = candidate.Cadence.Activities;
                        query.activityCheckpoint = checkpoint;
                        query.queryStartedAt = started;
                        query.readAt = finished;
                        query.startedUtc = completedUtc.Add(started - finished);
                        query.completedUtc = completedUtc;
                        query.accountNextQueryUtc = completedUtc.Add(candidate.Schedule.Due - finished);
                        query.sharedNextQueryUtc = completedUtc.Add(requestBudget.Due - finished);
                        results.Enqueue(query);
                    }
                }
                else wake.WaitOne(500);
            }
        }

        internal static int BindingDiscoveryRetrySeconds(string code, int retries)
        {
            if (code == "query_runtime_unavailable" || code == "node_start_failed") return PollCadencePolicy.NormalSeconds;
            if (code != "busy" && code != "account_busy" && code != "timeout") return 0;
            switch (retries)
            {
                case 0: return 1;
                case 1: return 3;
                case 2: return 10;
                default: return 0;
            }
        }

        internal static PollQueryOutcome QueryOutcome(ConnectionReply reply, bool networkInterrupted, bool offlineThroughout)
        {
            if (reply.ok) return PollQueryOutcome.Success;
            switch (reply.code)
            {
                case "cancelled": return PollQueryOutcome.Cancelled;
                case "timeout":
                    if (networkInterrupted) return PollQueryOutcome.NetworkUnavailable;
                    return reply.failedPhase == "identity_before" || reply.failedPhase == "identity_after" || reply.failedPhase == "rate_limits"
                        ? PollQueryOutcome.TransientQueryFailure : PollQueryOutcome.Timeout;
                case "rate_limited": return PollQueryOutcome.ServiceFailure;
                case "query_runtime_unavailable": return PollQueryOutcome.RuntimeUnavailable;
                case "server_error":
                    if (offlineThroughout) return PollQueryOutcome.NetworkUnavailable;
                    return PollQueryOutcome.TransientQueryFailure;
                case "identity_mismatch": case "identity_unavailable": case "not_connected": case "auth_failed":
                case "keyring_unavailable": case "busy": case "account_busy": case "store_busy": case "storage_error":
                case "unsafe_path": case "no_quota_data": case "invalid_response": case "missing_environment":
                case "node_start_failed": case "codex_launch_failed": case "codex_transport_closed":
                    return PollQueryOutcome.AccountFailure;
                default: return PollQueryOutcome.AccountFailure;
            }
        }

        // Called under gate. Prioritize the oldest due account, including eligible manual refreshes.
        private State NextAccount(TimeSpan now, bool manualOnly)
        {
            State next = null;
            int nextPriority = int.MaxValue;
            foreach (State state in states.Values)
            {
                bool manual = manualRefreshSlots.Contains(state.account.slot) || (manualRefresh != null && manualRefresh.Wants(state.account.slot));
                if (manualOnly && !manual) continue;
                if (!state.Schedule.CanQuery(now, manual || refreshSlots.Contains(state.account.slot), manual)) continue;
                int priority = PollPriority(state.account.slot, manual);
                bool sameRequestClass = (priority == 0) == (nextPriority == 0);
                if (next == null || (manual && nextPriority != 0) ||
                    (sameRequestClass && (state.Schedule.Due < next.Schedule.Due ||
                    (state.Schedule.Due == next.Schedule.Due && (priority < nextPriority ||
                        (priority == nextPriority && string.CompareOrdinal(state.account.slot, next.account.slot) < 0))))))
                {
                    next = state;
                    nextPriority = priority;
                }
            }
            return next;
        }

        private int PollPriority(string slot, bool manual)
        {
            if (manual) return 0;
            if (slot == desktopSource) return 1;
            return prefs != null && prefs.traySlots != null && Array.IndexOf(prefs.traySlots, slot) >= 0 ? 2 : 3;
        }

        private ConnectionReply Execute(string command, string slot, bool includeCreditDetails, out TimeSpan started)
        {
            started = pollClock.Elapsed;
            if (!Monitor.TryEnter(AccountOperationGate.Sync))
                return new ConnectionReply { code = "account_busy", failedPhase = "prepare" };
            try
            {
                if (stopped) return new ConnectionReply { code = "cancelled" };
                ConnectionReply result = null; bool bad = false; object outputLock = new object(); int lines = 0;
                var outputComplete = new System.Threading.Tasks.TaskCompletionSource<bool>();
                try
                {
                    AccountQueryRuntime.Paths runtime = queryRuntime.Resolve();
                    if (command != "list" && runtime.Codex == null)
                        return new ConnectionReply { code = "query_runtime_unavailable", failedPhase = "prepare" };
                    var psi = new ProcessStartInfo(runtime.Node, "\"" + script + "\" " + command + (slot.Length == 0 ? "" : " " + slot));
                    psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                    if (runtime.Codex != null) psi.EnvironmentVariables["CODEX_CLI_PATH"] = runtime.Codex;
                    else psi.EnvironmentVariables.Remove("CODEX_CLI_PATH");
                    if (command == "query") psi.EnvironmentVariables["CODEX_QUOTA_CREDIT_DETAILS"] = includeCreditDetails ? "1" : "0";
                    using (Process p = new Process())
                    {
                        p.StartInfo = psi; p.ErrorDataReceived += delegate { };
                        p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (e.Data == null) { outputComplete.TrySetResult(true); return; }
                            lock (outputLock)
                            {
                                if (++lines > 8 || e.Data.Length > 32768) { bad = true; return; }
                                try { var r = new JavaScriptSerializer().Deserialize<ConnectionReply>(e.Data); if (r == null || r.@event != "result" || (command != "list" && r.slot != slot) || result != null) bad = true; else result = r; }
                                catch { bad = true; }
                            }
                        };
                        lock (processGate)
                        {
                            if (stopped) return new ConnectionReply { code = "cancelled" };
                            started = pollClock.Elapsed;
                            try { p.Start(); }
                            catch (System.ComponentModel.Win32Exception ex)
                            {
                                return new ConnectionReply { code = ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3 ||
                                    (Path.IsPathRooted(runtime.Node) && !File.Exists(runtime.Node))
                                    ? "query_runtime_unavailable" : "node_start_failed", failedPhase = "prepare" };
                            }
                            active = p;
                        }
                        p.BeginOutputReadLine(); p.BeginErrorReadLine();
                        Stopwatch sw = Stopwatch.StartNew(); bool cancelled = false; long cancelAt = 0;
                        int timeoutMs = command == "list" ? 15000 : 40000;
                        while (!p.WaitForExit(200))
                        {
                            if (!cancelled && (stopped || sw.ElapsedMilliseconds >= timeoutMs)) { cancelled = true; cancelAt = sw.ElapsedMilliseconds; CancelProcess(); }
                            if (cancelled && sw.ElapsedMilliseconds - cancelAt >= 12000)
                            {
                                try { var kill = new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F"); kill.UseShellExecute = false; kill.CreateNoWindow = true; using (Process k = Process.Start(kill)) k.WaitForExit(5000); } catch { try { p.Kill(); } catch { } }
                                return new ConnectionReply { code = stopped ? "cancelled" : "timeout" };
                            }
                        }
                        if (!outputComplete.Task.Wait(1500)) return new ConnectionReply { code = "timeout" };
                        lock (outputLock)
                        {
                            if (cancelled) return new ConnectionReply { code = stopped ? "cancelled" : "timeout" };
                            if (bad || result == null || p.ExitCode != 0) return new ConnectionReply { code = "client_error" };
                            if (!result.ok && result.code == "codex_launch_failed" && runtime.Codex != null && !File.Exists(runtime.Codex))
                                return new ConnectionReply { code = "query_runtime_unavailable", failedPhase = "prepare" };
                            return result;
                        }
                    }
                }
                catch { return new ConnectionReply { code = "client_error" }; }
                finally { lock (processGate) active = null; }
            }
            finally { Monitor.Exit(AccountOperationGate.Sync); }
        }
        private void CancelProcess()
        {
            lock (processGate) if (active != null) try { active.StandardInput.WriteLine("{\"action\":\"cancel\"}"); active.StandardInput.Flush(); } catch { }
        }
        internal void ReloadBindings(bool manual = false)
        {
            lock (gate)
            {
                if (manual) manualRefreshSlots.UnionWith(states.Keys);
                RequestBindingList();
            }
            wake.Set();
        }

        // Called under gate to start a fresh discovery request.
        private void RequestBindingList(bool invalidate = true)
        {
            if (!invalidate && (listNeeded || listPending)) return;
            listNeeded = true;
            listRetries = 0;
            listRetryAt = TimeSpan.Zero;
            refreshExistingBindings = invalidate;
            if (!invalidate) return;
            generation++;
            if (manualRefresh != null) manualRefresh.Issued.Clear();
        }

        // All manual-refresh transitions are made under gate. The UI reads immutable snapshots.
        private void FinishRefresh(string error = null)
        {
            if (manualRefresh == null) return;
            ManualQuotaRefresh finished = manualRefresh;
            manualRefresh = null;
            if (error != null) finished.Failed++;
            AccountRefreshPhase phase = finished.Succeeded == 0 ? AccountRefreshPhase.Failed :
                finished.Failed > 0 ? AccountRefreshPhase.PartiallyFailed : AccountRefreshPhase.Succeeded;
            refreshStatus = new AccountRefreshStatus(phase, error ?? finished.Error);
        }

        private void RecordManualResult(WorkResult work, string error)
        {
            lock (gate)
            {
                work.Applied = true;
                work.ManualError = error;
                ManualQuotaRefresh activeRefresh = manualRefresh;
                if (activeRefresh != null && work.manualRefresh == activeRefresh)
                {
                    CompleteManualSlot(activeRefresh, work);
                    FinishIfRefreshComplete();
                }
            }
        }

        private void CompleteManualSlot(ManualQuotaRefresh refresh, WorkResult work)
        {
            if (!refresh.Pending.Remove(work.slot)) return;
            refresh.Issued.Remove(work.slot);
            TimeSpan cooldown = work.queryStartedAt.Add(TimeSpan.FromSeconds(PollCadencePolicy.FastSeconds));
            if (cooldown > nextManualRefreshAt) nextManualRefreshAt = cooldown;
            if (work.ManualError == null) refresh.Succeeded++;
            else { refresh.Failed++; if (refresh.Error == null) refresh.Error = work.ManualError; }
        }

        private void AddManualTarget(ManualQuotaRefresh refresh, State state, TimeSpan now)
        {
            string slot = state.account.slot;
            if (!refresh.Targeted.Add(slot)) return;
            refresh.Pending.Add(slot);
            WorkResult current = state.LatestWork;
            if (current == null || current.generation != generation || current.networkLossSequence != networkLossSequence ||
                !SameIdentity(current.expected, state.account.identity)) return;
            if (!current.Applied)
            {
                if (current.manualRefresh != null && current.manualRefresh != refresh) return;
                current.manualRefresh = refresh;
                refresh.Issued.Add(slot);
            }
            else if (now - current.queryStartedAt < TimeSpan.FromSeconds(PollCadencePolicy.FastSeconds))
                CompleteManualSlot(refresh, current);
        }

        private void FinishIfRefreshComplete()
        {
            if (manualRefresh != null && !manualRefresh.WaitingForBindings && manualRefresh.Pending.Count == 0)
                FinishRefresh();
        }
        internal void Pump()
        {
            RefreshNetworkDisplay();
            while (true)
            {
                WorkResult work;
                lock (gate) { if (results.Count == 0) break; work = results.Dequeue(); if (work.generation != generation) continue; }
                if (work.command == "list")
                {
                    ApplyList(work.reply, work.refreshExistingBindings);
                    lock (gate) if (work.generation == generation) listPending = false;
                    wake.Set();
                }
                else ApplyQuery(work);
                lock (gate) FinishIfRefreshComplete();
                UpdateOverview();
            }
            AccountRefreshStatus currentRefresh;
            lock (gate)
            {
                if (manualRefresh != null && pollClock.Elapsed >= manualRefresh.Deadline) FinishRefresh("timeout");
                currentRefresh = refreshStatus;
            }
            if (publishedRefreshStatus != currentRefresh)
            {
                publishedRefreshStatus = currentRefresh;
                host.RefreshSettingsAccounts();
            }
            if (Managed && SyncTrayRegistration(true)) SaveStatus();
        }

        private void RefreshNetworkDisplay()
        {
            bool interrupted, changed;
            lock (gate)
            {
                interrupted = displayNetworkLoss != networkLossSequence;
                changed = interrupted || displayOffline != networkUnavailable;
                displayOffline = networkUnavailable;
                displayNetworkLoss = networkLossSequence;
            }
            foreach (State s in states.Values)
            {
                if (interrupted) InterruptQuotaActivity(s);
                if (RefreshDisplayState(s)) { UpdateIcon(s); changed = true; }
            }
            if (states.Count == 0 || !changed) return;
            SyncDesktop();
            SaveStatus();
            UpdateOverview();
        }

        private string QuotaDisplayError(State s)
        {
            if (displayOffline) return "network_unavailable";
            if (s.lastVerifiedNetworkLoss != displayNetworkLoss && (s.error == null || TrayContext.KeepCachedQuotaDetails(s.error)))
                return "awaiting_reconnect";
            if (s.error == "not_checked" && pollClock.Elapsed - s.DiscoveredAt >= TimeSpan.FromSeconds(QuotaReadMaxAgeSeconds))
                return "refresh_delayed";
            return s.error == "not_checked" ? null : s.error;
        }

        private string QuotaViewError(State s)
        {
            return QuotaDisplayError(s) ?? (s.RefreshFailureCount > 0 ? "window_unavailable" : null);
        }

        internal static bool WindowExpired(WindowInfo window, DateTime utcNow)
        {
            return window != null && window.resetsAt > 0 &&
                new DateTimeOffset(utcNow).ToUnixTimeSeconds() >= window.resetsAt + QuotaWindowExpiryGraceSeconds;
        }

        private static string WindowDisplayError(WindowInfo window, string error, string accountError, TimeSpan age,
            DateTime publishedUtc, DateTime utcNow)
        {
            if (window == null) return null;
            if (accountError != null) return accountError;
            if (error != null) return error;
            if (WindowExpired(window, utcNow)) return "window_expired";
            TimeSpan maximumAge = TimeSpan.FromSeconds(QuotaReadMaxAgeSeconds);
            return age >= maximumAge || (publishedUtc != DateTime.MinValue && utcNow - publishedUtc >= maximumAge)
                ? "refresh_delayed" : null;
        }

        private QuotaWindowFreshness FreshnessFor(State s)
        {
            var state = new QuotaWindowFreshness { ShortLastSuccess = s.ShortLastSuccess, LongLastSuccess = s.LongLastSuccess };
            if (s.reply == null) return state;
            string error = QuotaDisplayError(s);
            TimeSpan now = pollClock.Elapsed;
            DateTime utcNow = DateTime.UtcNow;
            state.ShortError = WindowDisplayError(s.reply.primary, s.ShortWindowError, error, now - s.ShortReadAt, s.ShortPublishedUtc, utcNow);
            state.LongError = WindowDisplayError(s.reply.secondary, s.LongWindowError, error, now - s.LongReadAt, s.LongPublishedUtc, utcNow);
            return state;
        }

        private bool RefreshDisplayState(State s)
        {
            string accountError = QuotaDisplayError(s);
            QuotaWindowFreshness freshness = FreshnessFor(s);
            bool changed = s.DisplayAccountError != accountError || s.DisplayShortError != freshness.ShortError || s.DisplayLongError != freshness.LongError;
            if (s.DisplayShortError != freshness.ShortError && freshness.ShortError != null)
                host.SuspendPendingQuotaToasts(s.account.slot, false);
            if (s.DisplayLongError != freshness.LongError && freshness.LongError != null)
                host.SuspendPendingQuotaToasts(s.account.slot, true);
            s.DisplayAccountError = accountError;
            s.DisplayShortError = freshness.ShortError;
            s.DisplayLongError = freshness.LongError;
            return changed;
        }

        private static ConnectionReply WithWindows(ConnectionReply reply, WindowInfo shortWindow, WindowInfo longWindow)
        {
            if (reply == null) return null;
            return new ConnectionReply { ok = reply.ok, slot = reply.slot, identity = reply.identity, at = reply.at,
                resetCredits = reply.resetCredits, primary = shortWindow, secondary = longWindow };
        }

        private ConnectionReply DisplayGaugeReply(State s)
        {
            if (s.reply == null) return null;
            // Only verified samples can be presented as the last balance.
            WindowInfo shortWindow = s.ShortLastSuccess != DateTime.MinValue ? s.reply.primary : null;
            WindowInfo longWindow = s.LongLastSuccess != DateTime.MinValue ? s.reply.secondary : null;
            if (shortWindow == null && longWindow == null) return null;
            return shortWindow == s.reply.primary && longWindow == s.reply.secondary ? s.reply : WithWindows(s.reply, shortWindow, longWindow);
        }

        private static string AccountDisplayError(ConnectionReply reply, QuotaWindowFreshness state, string accountError)
        {
            if (accountError != null || reply == null) return accountError;
            if ((reply.primary != null && state.ShortError == null) || (reply.secondary != null && state.LongError == null)) return null;
            return state.ShortError ?? state.LongError;
        }
        private void ApplyList(ConnectionReply result, bool refreshExisting)
        {
            if (result == null || !result.ok || result.accounts == null || result.accounts.Length > 5)
            {
                lock (gate) if (manualRefresh != null && manualRefresh.WaitingForBindings)
                    FinishRefresh(SafeCode(result == null ? null : result.code));
                host.ReportMultiDiscoveryFailure(result != null &&
                    (result.code == "query_runtime_unavailable" || result.code == "node_start_failed"));
                return;
            }
            var incoming = new Dictionary<string, ConnectedSlot>();
            foreach (ConnectedSlot a in result.accounts)
            {
                if (a == null || !DisplayPolicy.ValidSlot(a.slot) || incoming.ContainsKey(a.slot) ||
                    (a.connected && (a.identity == null || string.IsNullOrEmpty(a.identity.userId) || string.IsNullOrEmpty(a.identity.accountId))))
                {
                    lock (gate) if (manualRefresh != null && manualRefresh.WaitingForBindings) FinishRefresh("invalid_response");
                    host.ReportMultiDiscoveryFailure(); return;
                }
                incoming.Add(a.slot, a);
            }
            // Keep the original tray icon available while removing or replacing icons.
            var before = bindingsDiscovered ? new HashSet<string>(states.Keys) : null;
            bindingsDiscovered = true;
            bool replacing = false;
            bool removedDesktopSource = false;
            foreach (KeyValuePair<string, State> pair in states)
                if (!incoming.ContainsKey(pair.Key) || !incoming[pair.Key].connected || !SameIdentity(pair.Value.account.identity, incoming[pair.Key].identity)) replacing = true;
            if (replacing && Managed) { StopGroup(); host.SetMultiMode(false, preservePendingToasts: true); Managed = false; }
            lock (gate)
            {
                var remove = new List<string>();
                foreach (KeyValuePair<string, State> pair in states)
                    if (!incoming.ContainsKey(pair.Key) || !incoming[pair.Key].connected || !SameIdentity(pair.Value.account.identity, incoming[pair.Key].identity)) remove.Add(pair.Key);
                foreach (string key in remove)
                {
                    removedDesktopSource |= key == desktopSource;
                    if (manualRefresh != null && manualRefresh.Pending.Remove(key))
                    {
                        manualRefresh.Issued.Remove(key);
                        manualRefresh.Failed++;
                        if (manualRefresh.Error == null) manualRefresh.Error = "not_connected";
                    }
                    host.RemovePendingAccountToasts(key);
                    recentQueries.RemoveAll(query => query.slot == key);
                    if (states[key].icon != null) { states[key].icon.SetVisible(false); states[key].icon.Dispose(); }
                    states.Remove(key);
                    dailyPace.ResetSlot(key);
                    resetCreditsTracker.ResetSlot(key);
                    reminderHistory.Forget(key, true);
                }
                foreach (ConnectedSlot a in incoming.Values)
                {
                    if (!a.connected)
                    {
                        reminderHistory.Forget(a.slot, true);
                        dailyPace.ResetSlot(a.slot);
                        continue;
                    }
                    State state;
                    if (!states.TryGetValue(a.slot, out state))
                    {
                        state = new State { reminderIdentity = QuotaReminderHistory.IdentityKey(a.identity), DiscoveredAt = pollClock.Elapsed };
                        var saved = reminderHistory.ReadActivity(a.slot, state.reminderIdentity);
                        state.Cadence.RestoreActivity(saved, pollClockEpochTicks, pollClock.Elapsed);
                        if (saved != null) state.WeeklyPace.Restore(saved.WeeklyPace, pollClockEpochTicks + pollClock.Elapsed.Ticks);
                        states.Add(a.slot, state);
                    }
                    state.account = a;
                }
                if (refreshExisting)
                {
                    refreshSlots.Clear();
                    refreshSlots.UnionWith(states.Keys);
                }
                else refreshSlots.IntersectWith(states.Keys);
                manualRefreshSlots.IntersectWith(states.Keys);
                if (manualRefresh != null)
                {
                    if (manualRefresh.WaitingForBindings)
                    {
                        manualRefresh.WaitingForBindings = false;
                        ManualQuotaRefresh waiting = manualRefresh;
                        foreach (State state in states.Values)
                            if (waiting.RequestedSlot == null || waiting.RequestedSlot == state.account.slot)
                                AddManualTarget(waiting, state, pollClock.Elapsed);
                        if (waiting.Targeted.Count == 0) FinishRefresh("not_connected");
                    }
                    FinishIfRefreshComplete();
                }
            }
            if (removedDesktopSource) host.SyncMultiDesktop(null);
            if (states.Count == 0)
            {
                StopGroup();
                if (Managed) { host.SetMultiMode(false); Managed = false; }
                host.MultiDiscoveryComplete();
                registeredSlots = 0; desktopSource = null; SaveStatus(); return;
            }
            DisplayPreferences resolved = DisplayPolicy.Resolve(Accounts(), prefs, before);
            if (before != null && prefs != null && resolved != prefs) PersistDisplay(resolved);
            prefs = resolved;
            ApplyPreferences();
        }
        private void ApplyQuery(WorkResult work)
        {
            State s;
            if (!states.TryGetValue(work.slot, out s) || !SameIdentity(s.account.identity, work.expected))
            {
                RecordManualResult(work, "identity_mismatch");
                return;
            }
            ConnectionReply r = work.reply;
            bool recorded = RecordRecentQuery(work);
            if (!r.ok && r.code == "cancelled")
            {
                RecordManualResult(work, "cancelled");
                if (recorded) SaveStatus();
                return;
            }
            string manualError = null;
            if (!r.ok)
            {
                s.RefreshFailureCount = Math.Min(s.RefreshFailureCount + 1, RefreshFailureNoticeThreshold);
                s.error = SafeCode(r.code);
                s.FailedPhase = SafeQueryPhase(r.failedPhase);
                lock (gate)
                    manualError = networkUnavailable && (s.error == "timeout" || s.error == "server_error")
                        ? "network_unavailable" : s.error;
                s.EvaluationReply = null;
                if (s.error == "identity_mismatch")
                {
                    s.reply = null;
                    s.lastSuccess = s.ShortLastSuccess = s.LongLastSuccess = DateTime.MinValue;
                    s.cachedResetCredits = null;
                    s.Activities = null;
                    s.WeeklyPace.Clear();
                }
                host.SuspendPendingQuotaToasts(s.account.slot);
                InterruptQuotaActivity(s);
            }
            else
            {
                DateTime sampledUtc = QuotaSampleUtc(r.at, work.completedUtc);
                WindowInfo shortCurrent = WindowExpired(r.primary, sampledUtc) ? null : r.primary;
                WindowInfo longCurrent = WindowExpired(r.secondary, sampledUtc) ? null : r.secondary;
                bool currentNetwork, recoveredNetwork = false;
                lock (gate)
                {
                    currentNetwork = work.networkLossSequence == networkLossSequence;
                    // A checked quota reply in this network epoch also proves connectivity
                    // when Windows' connection indicator has not caught up (VPN, resume).
                    if (currentNetwork && networkUnavailable && (shortCurrent != null || longCurrent != null))
                    {
                        networkUnavailable = false;
                        networkRecoveryPending = recoveredNetwork = true;
                    }
                }
                if (!currentNetwork)
                {
                    RecordManualResult(work, "network_unavailable");
                    if (recorded) SaveStatus();
                    return;
                }
                if (recoveredNetwork) RefreshNetworkDisplay();
                DateTime sampledAt = sampledUtc.ToLocalTime();
                s.Activities = work.activities;
                s.ActivityReadAt = work.readAt;
                WindowInfo shortPrevious = s.reply == null ? null : s.reply.primary;
                WindowInfo longPrevious = s.reply == null ? null : s.reply.secondary;
                s.ShortWindowError = shortCurrent != null ? null : r.primary != null ? "window_expired" : shortPrevious != null ? "window_unavailable" : null;
                s.LongWindowError = longCurrent != null ? null : r.secondary != null ? "window_expired" : longPrevious != null ? "window_unavailable" : null;
                DateTime publishedUtc = DateTime.UtcNow;
                if (shortCurrent != null) { s.ShortReadAt = work.readAt; s.ShortLastSuccess = sampledAt; s.ShortPublishedUtc = publishedUtc; }
                if (longCurrent != null) { s.LongReadAt = work.readAt; s.LongLastSuccess = sampledAt; s.LongPublishedUtc = publishedUtc; }
                if (shortCurrent != null || longCurrent != null)
                {
                    s.lastSuccess = sampledAt;
                    s.RefreshFailureCount = 0;
                }
                else s.RefreshFailureCount = Math.Min(s.RefreshFailureCount + 1, RefreshFailureNoticeThreshold);
                s.error = null;
                s.FailedPhase = null;
                s.lastVerifiedNetworkLoss = work.networkLossSequence;
                ResetCreditsInfo reportedCredits = r.resetCredits;
                s.FreshVouchersEmpty = reportedCredits != null && reportedCredits.availableCount == 0;
                MergeResetCredits(s, r, work.creditDetailsRequested);
                s.reply = WithWindows(r, shortCurrent ?? shortPrevious ?? r.primary, longCurrent ?? longPrevious ?? r.secondary);
                string updatedPlan = SafePlan(r.identity.plan);
                if (updatedPlan != "unknown") s.account.plan = updatedPlan;
                s.account.emailMask = Mask(r.identity.emailMask);
                QuotaWindowFreshness freshness = FreshnessFor(s);
                WindowInfo shortEvaluation = freshness.ShortError == null ? shortCurrent : null;
                WindowInfo longEvaluation = freshness.LongError == null ? longCurrent : null;
                if (shortEvaluation == null && longEvaluation == null) manualError = "window_unavailable";
                s.EvaluationReply = WithWindows(r, shortEvaluation, longEvaluation);
                s.EvaluationReply.resetCredits = reportedCredits;
                Evaluate(s, work.creditDetailsRequested);
                if (shortEvaluation != null || longEvaluation != null)
                {
                    var checkpoint = work.activityCheckpoint ?? new PollCadencePolicy.SavedActivity();
                    checkpoint.WeeklyPace = s.WeeklyPace.Save();
                    reminderHistory.RecordActivity(s.account.slot, s.reminderIdentity, checkpoint);
                }
                else
                {
                    host.SuspendPendingQuotaToasts(s.account.slot);
                    InterruptQuotaActivity(s);
                }
            }
            RefreshDisplayState(s);
            UpdateIcon(s);
            SyncDesktop();
            SyncGroup();
            RecordManualResult(work, manualError);
            SaveStatus();
        }

        private bool RecordRecentQuery(WorkResult work)
        {
            if (work.startedUtc == DateTime.MinValue) return false;
            ConnectionReply reply = work.reply;
            if (recentQueries.Count == RecentQueryCapacity) recentQueries.RemoveAt(0);
            // Values are from this reply. The due times reflect automatic polling at completion.
            recentQueries.Add(new RecentQuery { slot = work.slot, trigger = work.manualAtStart ? "manual" : "automatic",
                startedUtc = StatusTimestamp(work.startedUtc),
                finishedUtc = StatusTimestamp(work.completedUtc), success = reply.ok, error = reply.ok ? null : SafeCode(reply.code),
                failedPhase = reply.ok ? null : SafeQueryPhase(reply.failedPhase),
                failedMethod = reply.ok ? null : SafeQueryMethod(reply.failedMethod),
                rpcCode = !reply.ok && SafeQueryMethod(reply.failedMethod) != null && reply.rpcCode >= -32768 && reply.rpcCode <= 599
                    ? reply.rpcCode : null,
                accountNextQueryUtc = StatusTimestamp(work.accountNextQueryUtc), sharedNextQueryUtc = StatusTimestamp(work.sharedNextQueryUtc),
                primaryUsedPercent = reply.ok && reply.primary != null ? (double?)reply.primary.used : null,
                secondaryUsedPercent = reply.ok && reply.secondary != null ? (double?)reply.secondary.used : null });
            return true;
        }

        private static string SafeQueryPhase(string phase)
        {
            switch (phase)
            {
                case "prepare": case "initialize": case "identity_before": case "rate_limits": case "identity_after": return phase;
                default: return null;
            }
        }

        private static string SafeQueryMethod(string method)
        {
            switch (method)
            {
                case "initialize": case "account/read": case "accountSession/list": case "account/rateLimits/read": return method;
                default: return null;
            }
        }

        internal static DateTime QuotaSampleUtc(double sampledAt, DateTime completedUtc)
        {
            // Identity rechecks and child cleanup can finish after a reset has happened.
            long completedMs = new DateTimeOffset(completedUtc).ToUnixTimeMilliseconds();
            if (sampledAt > 0 && sampledAt <= completedMs && sampledAt >= completedMs - 60000)
                return DateTimeOffset.FromUnixTimeMilliseconds((long)sampledAt).UtcDateTime;
            return completedUtc;
        }
        private void MergeResetCredits(State s, ConnectionReply r, bool creditDetailsRequested)
        {
            if (r == null || r.resetCredits == null)
            {
                if (s.cachedResetCredits != null && r != null) r.resetCredits = s.cachedResetCredits;
                return;
            }
            if (r.resetCredits.hasDetails)
            {
                s.cachedResetCredits = r.resetCredits;
                lock (gate)
                {
                    s.lastCreditDetailUtc = DateTime.UtcNow;
                    s.forceCreditDetail = false;
                }
                s.lastCreditCount = r.resetCredits.availableCount;
                return;
            }
            bool countChanged = s.lastCreditCount != r.resetCredits.availableCount;
            s.lastCreditCount = r.resetCredits.availableCount;
            if (r.resetCredits.availableCount == 0)
            {
                s.cachedResetCredits = r.resetCredits;
                lock (gate)
                {
                    s.forceCreditDetail = false;
                    if (creditDetailsRequested) s.lastCreditDetailUtc = DateTime.UtcNow;
                }
                return;
            }
            if (countChanged && !creditDetailsRequested)
            {
                lock (gate)
                {
                    s.forceCreditDetail = true;
                    refreshSlots.Add(s.account.slot);
                }
                wake.Set();
            }
            else if (s.cachedResetCredits != null && s.cachedResetCredits.availableCount == r.resetCredits.availableCount)
            {
                r.resetCredits = s.cachedResetCredits;
            }
            if (creditDetailsRequested)
            {
                lock (gate)
                {
                    s.lastCreditDetailUtc = DateTime.UtcNow;
                    s.forceCreditDetail = false;
                }
            }
        }
        private void SyncDesktop()
        {
            string previous = desktopSource;
            desktopSource = DisplayPolicy.ChooseDesktop(Accounts(), prefs);
            State source;
            if (desktopSource != null && states.TryGetValue(desktopSource, out source) &&
                (source.reply != null || source.error == "identity_mismatch"))
                host.SyncMultiDesktop(DisplayGaugeReply(source));
            else if (previous != null && previous != desktopSource)
                host.SyncMultiDesktop(null);
        }
        private DailyPaceProgress DailyPaceFor(State s, bool cachedDisplay = false)
        {
            if (s == null) return null;
            WindowInfo longWin = LongQuotaWindow(s.reply);
            bool keepCached = cachedDisplay && TrayContext.KeepCachedQuotaDetails(QuotaDisplayError(s)) &&
                s.LongWindowError == null && !WindowExpired(longWin, DateTime.UtcNow);
            if (!keepCached && FreshnessFor(s).LongError != null) return null;
            return longWin == null ? null : dailyPace.Progress(s.account.slot, longWin, new DateTimeOffset(s.LongLastSuccess));
        }
        private int? DailyPaceRemainingFor(State s)
        {
            DailyPaceProgress pace = DailyPaceFor(s, true);
            return pace != null && pace.Available ? (int?)pace.RemainingPercent : null;
        }
        private void InterruptQuotaActivity(State s)
        {
            s.WeeklyPace.Interrupt();
            var weekly = s.WeeklyPace.Save();
            if (weekly == null) reminderHistory.BreakActivity(s.account.slot, s.reminderIdentity);
            else reminderHistory.RecordActivity(s.account.slot, s.reminderIdentity,
                new PollCadencePolicy.SavedActivity { WeeklyPace = weekly });
        }

        private QuotaActivities ActivityFor(State s, bool cachedDisplay = false)
        {
            bool keepCached = cachedDisplay && TrayContext.KeepCachedQuotaDetails(QuotaDisplayError(s));
            if (!keepCached && (pollClock.Elapsed - s.ActivityReadAt).TotalSeconds > QuotaActivity.MaxSampleSeconds)
                return QuotaActivities.Empty;
            QuotaWindowFreshness state = FreshnessFor(s);
            QuotaActivity shortActivity = s.Activities == null ? null : s.Activities.Short;
            QuotaActivity longActivity = s.WeeklyPace.HasReading ? s.WeeklyPace.Current :
                (s.Activities == null ? null : s.Activities.Long);
            return new QuotaActivities((keepCached ? s.ShortWindowError : state.ShortError) == null ? shortActivity : null,
                (keepCached ? s.LongWindowError : state.LongError) == null ? longActivity : null).WithWeeklyReference(DailyPaceFor(s, cachedDisplay));
        }
        private static WindowInfo LongQuotaWindow(ConnectionReply reply)
        {
            if (reply == null) return null;
            if (reply.secondary != null && QuotaWindow.IsLong(reply.secondary.windowMins)) return reply.secondary;
            if (reply.primary != null && QuotaWindow.IsLong(reply.primary.windowMins)) return reply.primary;
            return null;
        }
        private void Evaluate(State s, bool creditDetailsRequested)
        {
            var alerts = new List<AccountToastEntry>();
            WindowInfo shortWin = s.EvaluationReply.primary, longWin = s.EvaluationReply.secondary;
            DailyPaceDecision pace = null;
            DailyPaceProgress progress = null;
            if (longWin != null)
            {
                var at = new DateTimeOffset(s.lastSuccess);
                pace = dailyPace.Evaluate(s.account.slot, settings.DailyPaceFor(s.account.slot),
                    longWin, at, s.reminderIdentity,
                    reminderHistory.PreviousLongWindow(s.account.slot, s.reminderIdentity));
                progress = dailyPace.Progress(s.account.slot, longWin, at);
            }
            if (longWin == null) s.WeeklyPace.Interrupt();
            else if (longWin.windowMins == QuotaWindow.WeeklyMinutes)
                s.WeeklyPace.Record(longWin, pollClockEpochTicks + s.ActivityReadAt.Ticks,
                    s.LongLastSuccess.ToUniversalTime(), progress, pace.NewWindow, pace.WindowStartedAt, pace.ReplacedDeadline);
            else s.WeeklyPace.Clear();
            int? remaining = progress != null && progress.Available ? (int?)progress.RemainingPercent : null;
            bool recoveredTogether = pace != null && pace.RecoveredEarly && shortWin != null && shortWin.used == 0;
            QuotaActivities activities = shortWin != null || longWin != null ? ActivityFor(s) : QuotaActivities.Empty;
            QuotaToastReading shortReading = ToastReading(shortWin, remaining, activities.For(false), recoveredTogether);
            bool newWeeklyWindow = pace != null && pace.NewWindow;
            QuotaToastReading longReading = ToastReading(longWin, remaining,
                newWeeklyWindow ? QuotaActivity.Waiting : activities.For(true), newWeeklyWindow,
                pace == null ? 0 : pace.ReplacedDeadline);
            if (longReading != null)
                longReading.DailyPaceReached = progress != null && progress.Available && !progress.LongExhausted && !progress.FinalDay &&
                    progress.DailyBudget > 0 && progress.TodayUsed + 1e-6 >= progress.DailyBudget;
            if (pace != null && pace.Triggered)
                AddAccountToast(alerts, s, AccountToastKind.DailyPace, NotifyRules.DailyPaceBody(), TrayContext.DailyPaceSound,
                    longReading, true, expiresAt: progress.PeriodEndsAt);
            ResetCreditDecision rc = resetCreditsTracker.Evaluate(s.account.slot, settings.ResetCreditFor(s.account.slot),
                s.EvaluationReply.resetCredits, DateTimeOffset.UtcNow, creditDetailsRequested);
            if (rc.NewCreditTriggered)
                AddAccountToast(alerts, s, AccountToastKind.VoucherNew, NotifyRules.ResetCreditNewBody(rc.AvailableCount, rc.NewCreditExpiresAt),
                    TrayContext.ResetVoucherSound, expiresAt: rc.NewCreditExpiresAt);
            if (rc.ExpiringTriggered)
            {
                AddAccountToast(alerts, s, AccountToastKind.VoucherExpiring, NotifyRules.ResetCreditExpiringBody(rc.AvailableCount, rc.ExpiringSoonestAt),
                    TrayContext.NoSound, expiresAt: rc.ExpiringSoonestAt);
                resetCreditsTracker.ConfirmExpiring(s.account.slot, rc);
            }
            int level = settings.LevelFor(s.account.slot);
            if (level < 0)
            {
                s.tier = null; s.fixedWindow = null; s.level = level;
                reminderHistory.Forget(s.account.slot);
            }
            else
            {
                if (s.tier == null || s.level != level)
                {
                    s.tier = new NotifyWindow { thresholds = NotifyRules.Tier(level) };
                    s.fixedWindow = new NotifyWindow { thresholds = NotifyRules.LongTier(level) };
                    s.level = level;
                }
                Notify(alerts, s, s.tier, shortWin, shortReading, false, recoveredTogether: recoveredTogether);
                Notify(alerts, s, s.fixedWindow, longWin, longReading, true, pace);
            }
            host.ShowMultiToasts(s.account.slot, alerts, shortReading, longReading, s.FreshVouchersEmpty);
        }
        private void Notify(List<AccountToastEntry> alerts, State s, NotifyWindow n, WindowInfo w, QuotaToastReading reading,
            bool longWindow, DailyPaceDecision pace = null,
            bool recoveredTogether = false)
        {
            if (w == null) return;
            n.WindowMinutes = w.windowMins;
            double replacedDeadline = pace == null ? 0 : pace.ReplacedDeadline;
            reminderHistory.Restore(s.account.slot, s.reminderIdentity, s.level, longWindow, w, n, replacedDeadline);
            if (replacedDeadline > 0) n.CorrectDeadline(replacedDeadline, w.resetsAt);
            int t = n.Fire(w.used, w.resetsAt, reading.ConfirmedNew);
            reading.ConfirmedNew |= n.Recovered;
            int days = longWindow ? QuotaWindow.Days(w.windowMins) : 0;
            bool showRecovery = longWindow && w.windowMins == QuotaWindow.WeeklyMinutes ? pace != null && pace.Recovered : n.Recovered;
            bool early = pace != null && pace.RecoveredEarly;
            if (showRecovery && !recoveredTogether && NotifyRules.CanShowRecovery(s.account.plan, days))
                AddAccountToast(alerts, s, early ? AccountToastKind.EarlyReset : AccountToastKind.Recovery,
                    NotifyRules.RecoveryBody(days, early), TrayContext.RecoverySoundFor(early), reading, longWindow);
            if (n.Exhausted) AddAccountToast(alerts, s, AccountToastKind.Exhausted, L.F("{0}额度已耗尽", ToastWindow(w)),
                longWindow ? "notify-7d-empty.wav" : "notify-5h-empty.wav", reading, longWindow);
            else if (t > 0) AddAccountToast(alerts, s, AccountToastKind.QuotaThreshold, reading.ThresholdBody, "notify.wav",
                reading, longWindow, t);
            reminderHistory.Record(s.account.slot, s.reminderIdentity, s.level, longWindow, w, n);
        }

        private static string ToastWindow(WindowInfo w)
        {
            return QuotaWindow.IsLong(w.windowMins) ? L.F("{0} 天", QuotaWindow.Days(w.windowMins)) : L.T("5 小时");
        }

        private static QuotaToastReading ToastReading(WindowInfo w, int? dailyPaceRemaining, QuotaActivity activity,
            bool confirmedNew, double replacedDeadline = 0)
        {
            if (w == null) return null;
            string summary = QuotaWindow.RoundsToZeroRemaining(w.used) ? ToastWindow(w) + " " + TrayContext.QuotaRemainingText(w.used) :
                L.F("{0}剩余 {1}%", ToastWindow(w), QuotaWindow.Remaining(w.used));
            return new QuotaToastReading { Minutes = w.windowMins, Deadline = w.resetsAt, Used = w.used,
                ReplacedDeadline = replacedDeadline, ConfirmedNew = confirmedNew, DailyPaceRemaining = dailyPaceRemaining,
                Activity = activity, ThresholdBody = summary + "\n" + TrayContext.MultiTooltipCountdown(w.resetsAt) };
        }

        private static void AddAccountToast(List<AccountToastEntry> alerts, State state, AccountToastKind kind,
            string body, string sound, QuotaToastReading reading = null, bool? longWindow = null, int threshold = 0, double expiresAt = 0)
        {
            bool showsPace = kind == AccountToastKind.QuotaThreshold || kind == AccountToastKind.Exhausted;
            alerts.Add(new AccountToastEntry { Slot = state.account.slot, Label = AccountPlan(state), Body = body,
                Sound = sound, EmailMask = state.EvaluationReply.identity.emailMask, Kind = kind, LongWindow = longWindow,
                WindowMinutes = reading == null ? 0 : reading.Minutes, Deadline = reading == null ? 0 : reading.Deadline,
                ExpiresAt = expiresAt, Threshold = threshold, DailyPaceRemaining = showsPace ? reading.DailyPaceRemaining : null,
                Activity = kind == AccountToastKind.QuotaThreshold ? reading.Activity : null });
        }
        private void ApplyPreferences()
        {
            if (!DisplayPolicy.IsValid(Accounts(), prefs)) return;
            // Build all new icons before hiding the host icon.
            foreach (State s in states.Values)
            {
                if (s.icon == null)
                {
                    State captured = s;
                    var icon = new NativeTrayIcon((UiTrayMenu)menu);
                    ((UiTrayMenu)menu).Track(icon);
                    icon.SetIcon(TrayContext.MakeMultiIcon(DisplayGaugeReply(s)));
                    icon.SetFallbackTip(ShortText(LabelFor(s)));
                    icon.MouseDown += delegate { selected = captured.account.slot; host.HideQuotaTip(); host.PrepareMultiMenu(selected, LabelFor(captured)); };
                    icon.MouseMove += delegate
                    {
                        if (captured.icon.CustomHoverEnabled && !host.ShowQuotaTip(captured.icon, LabelFor(captured), DisplayGaugeReply(captured),
                            QuotaViewError(captured), captured.lastSuccess, DailyPaceRemainingFor(captured), ActivityFor(captured, true),
                            FreshnessFor(captured), captured.FailedPhase, captured.RefreshFailureCount))
                            captured.icon.DisableCustomHover();
                    };
                    icon.DoubleClick += delegate { selected = captured.account.slot; RefreshSelected(); };
                    s.icon = icon;
                    s.iconKey = null;
                }
            }
            bool accountIconAvailable = false;
            foreach (State s in states.Values)
            {
                if (Array.IndexOf(prefs.traySlots, s.account.slot) < 0) continue;
                s.icon.SetVisible(true);
                accountIconAvailable |= s.icon.IsRegistered;
            }
            if (!Managed) { host.SetMultiMode(true); Managed = true; }
            host.SetMultiTrayAvailable(accountIconAvailable);
            foreach (State s in states.Values) if (Array.IndexOf(prefs.traySlots, s.account.slot) < 0) s.icon.SetVisible(false);
            SyncTrayRegistration(false);
            if (selected == null || !states.ContainsKey(selected)) { var sorted = new List<string>(states.Keys); sorted.Sort(StringComparer.Ordinal); selected = sorted[0]; }
            foreach (State s in states.Values) UpdateIcon(s);
            SyncDesktop();
            SyncGroup();
            SaveStatus();
        }
        private bool SyncTrayRegistration(bool retry)
        {
            int registered = 0;
            DateTime now = DateTime.UtcNow;
            foreach (State state in states.Values)
            {
                if (state.icon == null) continue;
                if (retry) state.icon.RetryRegistration(now);
                if (state.icon.IsRegistered) registered |= 1 << (state.account.slot[0] - 'a');
            }
            host.SetMultiTrayAvailable(registered != 0);
            if (registered == registeredSlots) return false;
            registeredSlots = registered;
            return true;
        }
        private string TooltipFor(State s)
        {
            return BuildTooltip(s.account.slot, s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan),
                s.account.emailMask ?? (s.account.identity == null ? null : s.account.identity.emailMask), DisplayGaugeReply(s), QuotaViewError(s),
                s.lastSuccess, FreshnessFor(s), s.RefreshFailureCount);
        }
        // 固定分体托盘；不创建任务栏宿主、定位探测或组合窗口。
        private bool SyncGroup() { return false; }
        internal void RunGroupUiTest() { }
        private void StopGroup() { groupActive = false; groupError = null; }
        private static string ShortText(string value) { return value.Length <= 63 ? value : value.Substring(0, 63); }
        private void UpdateIcon(State s)
        {
            if (s.icon == null) return;
            string error = QuotaViewError(s);
            ConnectionReply gauge = DisplayGaugeReply(s);
            string key = IconUsage(gauge == null ? null : gauge.primary) + "/" + IconUsage(gauge == null ? null : gauge.secondary);
            if (TrayContext.IsMirroredMultiGauge(gauge)) key += "/mirror";
            if (key != s.iconKey)
            {
                Icon old = s.icon.Icon;
                s.icon.SetIcon(TrayContext.MakeMultiIcon(gauge));
                s.iconKey = key;
                if (old != null && old != SystemIcons.Application) old.Dispose();
            }
            QuotaWindowFreshness freshness = FreshnessFor(s);
            string tooltip = BuildNativeTooltip(s.account.slot, s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan),
                s.account.emailMask ?? (s.account.identity == null ? null : s.account.identity.emailMask), gauge, error, s.lastSuccess,
                freshness, s.RefreshFailureCount);
            // Keep NIF_TIP absent while custom hover owns the icon; store fallback text internally.
            s.icon.SetFallbackTip(tooltip);
            if (s.icon.CustomHoverEnabled && !host.RefreshQuotaTip(s.icon, LabelFor(s), gauge, error, s.lastSuccess,
                DailyPaceRemainingFor(s), ActivityFor(s, true), freshness, s.FailedPhase, s.RefreshFailureCount))
                s.icon.DisableCustomHover();
        }

        private static string IconUsage(WindowInfo quota)
        {
            return quota == null ? "-" : TrayContext.GaugeUsageKey(quota.used);
        }

        private static string TooltipQuota(WindowInfo window)
        {
            if (QuotaWindow.RoundsToZeroRemaining(window.used)) return ToastWindow(window) + " " + TrayContext.QuotaRemainingText(window.used);
            int remaining = QuotaWindow.Remaining(window.used);
            return QuotaWindow.IsLong(window.windowMins) ? L.F("{0} 天 剩余 {1}%", QuotaWindow.Days(window.windowMins), remaining) :
                L.F("5 小时 剩余 {0}%", remaining);
        }

        private static string CompactQuotaPercent(WindowInfo window)
        {
            return QuotaWindow.RoundsToZeroRemaining(window.used) ? "<1%" : QuotaWindow.Remaining(window.used) + "%";
        }

        internal static string BuildTooltip(string slot, string plan, string mask, ConnectionReply reply, string error, DateTime lastSuccess,
            QuotaWindowFreshness freshness = null, int failureCount = RefreshFailureNoticeThreshold)
        {
            string header = L.F("账号 {0}", SlotNumber(slot)) + "  |  " + PlanTitle(plan);
            string body = "";
            if (error == "not_checked") error = null;
            bool showFailure = error != null && failureCount >= RefreshFailureNoticeThreshold;
            bool keepDetails = !showFailure && TrayContext.KeepCachedQuotaDetails(error);
            if (showFailure && reply != null) body = L.T("上次额度");
            if (reply != null)
            {
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    if (body.Length > 0) body += "\n";
                    bool isLong = QuotaWindow.IsLong(w.windowMins);
                    body += TooltipQuota(w);
                    if (error != null && (!keepDetails || WindowExpired(w, DateTime.UtcNow))) continue;
                    string windowError = error != null || freshness == null ? null : freshness.ErrorFor(isLong);
                    body += windowError == null ? "｜" + TrayContext.MultiTooltipCountdown(w.resetsAt) :
                        "｜" + TrayContext.QuotaWindowLastRead(windowError, freshness.LastSuccessFor(isLong));
                }
            }
            if (showFailure) body += (body.Length == 0 ? "" : "\n") + TrayContext.QuotaReadStatus(error) +
                (TrayContext.SuggestCheckingNetwork(error) ? " · " + L.T("请检查网络") : "") + "\n" + TrayContext.QuotaLastSuccess(lastSuccess);
            string suffix = body.Length == 0 ? "" : "\n" + body;
            return header + " " + Mask(mask) + suffix;
        }
        internal static string BuildNativeTooltip(string slot, string plan, string mask, ConnectionReply reply, string error, DateTime lastSuccess,
            QuotaWindowFreshness freshness = null, int failureCount = RefreshFailureNoticeThreshold)
        {
            if (error == "not_checked") error = null;
            string full = BuildTooltip(slot, plan, mask, reply, error, lastSuccess, freshness, failureCount);
            if (full.Length <= 63) return full;
            string account = L.Lang == "en" ? "Acct " + SlotNumber(slot) : L.F("账号 {0}", SlotNumber(slot)).Replace(" ", "");
            if (error == null && reply != null && freshness != null && (freshness.ShortError != null || freshness.LongError != null))
            {
                string rows = "";
                foreach (WindowInfo window in new[] { reply.primary, reply.secondary })
                {
                    if (window == null) continue;
                    bool isLong = QuotaWindow.IsLong(window.windowMins);
                    string name = isLong ? L.F("{0} 天", QuotaWindow.Days(window.windowMins)) : L.T("5 小时");
                    string windowError = freshness.ErrorFor(isLong);
                    rows += name + " " + CompactQuotaPercent(window) +
                        (windowError == null ? "" : " · " + L.T("上次额度")) + "\n";
                }
                return ShortText(rows + account + "|" + PlanTitle(plan) + "|" + Mask(mask));
            }
            if (error == null && reply != null)
            {
                // 分体NotifyIcon限63字；先压缩时间的单位间空格，保留两条恢复时间。
                string timed = account + "|" + PlanTitle(plan) + "|" + Mask(mask);
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    bool weekly = QuotaWindow.IsLong(w.windowMins);
                    string quota = L.Lang == "en" ? (weekly ? QuotaWindow.Days(w.windowMins) + "d" : "5h") + " left " + CompactQuotaPercent(w) :
                        TooltipQuota(w);
                    timed += "\n" + quota + "｜" + TrayContext.MultiTooltipCountdown(w.resetsAt).Replace(" ", "");
                }
                if (timed.Length > 63 && L.Lang == "zh") timed = timed.Replace("剩余 ", "剩余");
                if (timed.Length > 63 && L.Lang == "en") timed = timed.Replace(" left ", " ");
                if (timed.Length > 63 && L.Lang == "ja") timed = timed.Replace(" ", "");
                if (timed.Length <= 63) return timed;
            }
            // Extreme identity lengths still need the bounded native fallback below.
            // Keep the identity there too, shortening quota detail rather than removing the account.
            string compact = account + "|" + PlanTitle(plan) + "|" + Mask(mask);
            if (error != null && failureCount >= RefreshFailureNoticeThreshold)
            {
                string status = TrayContext.QuotaReadStatus(error) + (TrayContext.SuggestCheckingNetwork(error) ? " · " + L.T("请检查网络") : "") + "\n";
                string withTime = status + compact + "\n" + TrayContext.QuotaLastSuccess(lastSuccess);
                return withTime.Length <= 63 ? withTime : ShortText(status + compact);
            }
            if (reply != null)
            {
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    compact += "\n" + TooltipQuota(w);
                }
            }
            return ShortText(compact);
        }
        private void SaveStatus()
        {
            try
            {
                var list = new List<object>();
                int visibleCount = 0;
                foreach (State s in states.Values)
                {
                    bool visible = s.icon != null && s.icon.IsRegistered;
                    if (visible) visibleCount++;
                    QuotaWindowFreshness freshness = FreshnessFor(s);
                    string status = AccountDisplayError(s.reply, freshness, QuotaDisplayError(s)) ?? s.error;
                    list.Add(new { slot = s.account.slot, visible = visible, plan = SafePlan(s.account.plan),
                        source = s.account.source == "current" ? "current" : "independent",
                        primary = s.reply == null ? null : s.reply.primary, secondary = s.reply == null ? null : s.reply.secondary,
                        error = status, lastSuccess = StatusTimestamp(s.lastSuccess),
                        primaryError = freshness.ShortError, primaryLastSuccess = StatusTimestamp(freshness.ShortLastSuccess),
                        secondaryError = freshness.LongError, secondaryLastSuccess = StatusTimestamp(freshness.LongLastSuccess),
                        tooltip = TooltipFor(s), fullTooltip = TooltipFor(s) });
                }
                using (var process = Process.GetCurrentProcess())
                    File.WriteAllText(Path.Combine(root, "multi-account-status.json"), new JavaScriptSerializer().Serialize(new
                    {
                        processId = process.Id,
                        processVersion = typeof(MultiAccountController).Assembly.GetName().Version.ToString(),
                        processStartedUtc = process.StartTime.ToUniversalTime().ToString("o"),
                        accountDiscoveryComplete = bindingsDiscovered,
                        desktopSource = desktopSource, desktopPreference = prefs == null ? null : prefs.desktopSlot,
                        visibleIconCount = visibleCount, visibleAccountCount = visibleCount, grouped = false,
                        presentation = "separate-tray", groupError = (string)null, groupWindow = 0, accounts = list,
                        recentQueries = recentQueries
                    }), new UTF8Encoding(false));
            }
            catch { }
        }

        private static string StatusTimestamp(DateTime at) { return at == DateTime.MinValue ? null : at.ToUniversalTime().ToString("o"); }
        internal bool RefreshAccount(string slot) { return DisplayPolicy.ValidSlot(slot) && StartManualRefresh(slot, false); }
        internal void RefreshSelected() { if (selected != null) RefreshAccount(selected); }
        internal bool ShowBalloon(string title, string text)
        {
            State state;
            if (selected != null && states.TryGetValue(selected, out state) && state.icon != null && state.icon.IsRegistered)
            {
                state.icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
                return true;
            }
            foreach (State item in states.Values)
                if (item.icon != null && item.icon.IsRegistered) { item.icon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info); return true; }
            return false;
        }
        private List<AccountOverviewRow> OverviewRows()
        {
            var rows = new List<AccountOverviewRow>();
            var keys = new List<string>(states.Keys); keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                State s = states[key];
                rows.Add(new AccountOverviewRow { Slot = key, Label = LabelFor(s), Primary = s.reply == null ? null : s.reply.primary,
                    Secondary = s.reply == null ? null : s.reply.secondary, Failed = QuotaDisplayError(s) != null,
                    LastSuccess = s.lastSuccess, Freshness = FreshnessFor(s) });
            }
            return rows;
        }
        private void UpdateOverview() { if (overviewForm != null && !overviewForm.IsDisposed) overviewForm.SetRows(OverviewRows()); host.RefreshSettingsAccounts(); }
        internal void ShowAllDetails()
        {
            host.ShowSettingsPage("accounts");
        }
        internal void ShowSelectedDetail() { ShowAllDetails(); }
        internal void CreateDesktopShortcut()
        {
            State s;
            if (desktopSource != null && states.TryGetValue(desktopSource, out s) && s.reply != null)
            {
                ConnectionReply gauge = DisplayGaugeReply(s);
                if (gauge.primary != null || gauge.secondary != null) { host.EnsureMultiShortcut(gauge); return; }
            }
            ShowBalloon(L.T("额度显示器"), L.T("所选账号暂未取得最新额度。"));
        }
        internal void ApplyLanguage() { foreach (State s in states.Values) UpdateIcon(s); UpdateOverview(); }
        internal void ShowSettings() { host.ShowSettingsPage("display"); }
        internal List<SettingsAccount> SettingsAccounts()
        {
            var rows = new List<SettingsAccount>();
            var order = new List<string>(states.Keys); order.Sort(StringComparer.Ordinal);
            foreach (string slot in order)
            {
                State s = states[slot];
                string full = TooltipFor(s);
                int line = full.IndexOf('\n');
                string plan=PlanTitle(s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan));
                string email=AccountMask(s);
                string error = QuotaViewError(s);
                ConnectionReply balance = DisplayGaugeReply(s);
                rows.Add(new SettingsAccount { Primary = balance == null ? null : balance.primary, Secondary = balance == null ? null : balance.secondary, ResetCredits = s.reply == null ? s.cachedResetCredits : (s.reply.resetCredits ?? s.cachedResetCredits), DailyPaceProgress = DailyPaceFor(s, true), Activities = ActivityFor(s, true), Failed = error != null, ReadError = error, ReadPhase = s.FailedPhase, RefreshFailureCount = s.RefreshFailureCount, LastSuccess = s.lastSuccess, Freshness = FreshnessFor(s), Slot = slot, Source = s.account.source, DisplayNumber = SlotNumber(slot), Plan = plan, EmailMask = email, Label = LabelFor(s), Quota = line < 0 ? L.T("正在读取额度…") : full.Substring(line + 1), Visible = prefs != null && Array.IndexOf(prefs.traySlots, slot) >= 0, NotifyLevel = settings.LevelFor(slot), DailyPace = settings.DailyPaceFor(slot), ResetCredit = settings.ResetCreditFor(slot) });
            }
            return rows;
        }
        internal string DesktopPreference { get { return prefs == null ? "auto" : prefs.desktopSlot; } }
        internal bool SaveDisplay(string[] slots, string desktop)
        {
            var next = new DisplayPreferences(slots, desktop);
            if (!DisplayPolicy.IsValid(Accounts(), next) || !PersistDisplay(next)) return false;
            prefs = next; ApplyPreferences(); return true;
        }
        private bool PersistDisplay(DisplayPreferences next)
        {
            string temporary = null;
            try
            {
                string target = Path.Combine(root, "display-settings.json");
                temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(next), new UTF8Encoding(false));
                if (File.Exists(target)) File.Replace(temporary, target, null); else File.Move(temporary, target);
                temporary = null;
                return true;
            }
            catch { return false; }
            finally { if (temporary != null) try { File.Delete(temporary); } catch { } }
        }
        private bool StartManualRefresh(string slot, bool rescanBindings)
        {
            bool pending;
            lock (gate)
            {
                TimeSpan now = pollClock.Elapsed;
                if (stopped || (manualRefresh == null && now < nextManualRefreshAt)) return false;
                if (manualRefresh == null)
                {
                    int seconds = states.Count == 0 ? 180 : 30 + 30 * states.Count;
                    manualRefresh = new ManualQuotaRefresh(now.Add(TimeSpan.FromSeconds(seconds))) { RequestedSlot = slot };
                    nextManualRefreshAt = now.Add(TimeSpan.FromSeconds(PollCadencePolicy.FastSeconds));
                    refreshStatus = AccountRefreshStatus.Refreshing;
                }
                ManualQuotaRefresh refresh = manualRefresh;
                if (slot == null) refresh.RequestedSlot = null;
                State selectedState = null;
                if (slot != null) states.TryGetValue(slot, out selectedState);
                if ((rescanBindings || (slot == null ? states.Count == 0 : selectedState == null)) && !refresh.DiscoveryRequested)
                {
                    refresh.DiscoveryRequested = refresh.WaitingForBindings = true;
                    // The tray's metadata check must not discard an already-running
                    // quota read or retime existing accounts by itself.
                    RequestBindingList(false);
                    if (listNeeded) listRetryAt = TimeSpan.Zero;
                }
                if (slot == null) foreach (State state in states.Values) AddManualTarget(refresh, state, now);
                else if (selectedState != null) AddManualTarget(refresh, selectedState, now);
                FinishIfRefreshComplete();
                pending = manualRefresh != null && (slot == null || refresh.Pending.Contains(slot) || refresh.WaitingForBindings);
            }
            wake.Set();
            return pending;
        }
        internal void RefreshAll() { StartManualRefresh(null, false); }
        // 右键“刷新”必须连同绑定列表一起重读，否则新绑定的账号要重启才出现。
        internal void ReloadAndRefresh() { StartManualRefresh(null, true); }
        internal void ResetReminder(string slot)
        {
            reminderHistory.Forget(slot);
            State s;
            if (states.TryGetValue(slot, out s)) { s.tier = null; s.fixedWindow = null; }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
            }
            if (watchingNetwork) NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            CancelProcess(); wake.Set(); worker.Join(18000);
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            if (overviewForm != null && !overviewForm.IsDisposed) overviewForm.Close();
            StopGroup();
            foreach (State s in states.Values) if (s.icon != null) { s.icon.SetVisible(false); s.icon.Dispose(); }
            if (!worker.IsAlive) wake.Close();
        }
    }
    internal static class NativeGroupDiagnostics
    {
        private delegate bool EnumProc(IntPtr h, IntPtr state);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr state);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder text, int length);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder text, int length);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        internal static long Foreground() { return GetForegroundWindow().ToInt64(); }
        internal static string[] Tooltips()
        {
            var texts = new List<string>(); uint own = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr h, IntPtr unused) {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid != own || !IsWindowVisible(h)) return true;
                var cls = new StringBuilder(256); GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() != "tooltips_class32") return true;
                var text = new StringBuilder(4096); GetWindowText(h, text, text.Capacity); texts.Add(text.ToString()); return true;
            }, IntPtr.Zero);
            return texts.ToArray();
        }
    }
    internal sealed class AccountOverviewRow
    {
        internal string Slot, Label;
        internal WindowInfo Primary, Secondary;
        internal bool Failed;
        internal DateTime LastSuccess;
        internal QuotaWindowFreshness Freshness;
    }

    internal sealed class AccountOverviewForm : Form
    {
        private readonly FlowLayoutPanel list;
        private readonly Button refresh, close;
        private readonly Color cardColor;
        internal int RowCount { get { return list.Controls.Count; } }
        internal Button RefreshButton { get { return refresh; } }

        internal AccountOverviewForm(IList<AccountOverviewRow> rows, Action refreshAll)
        {
            Text = L.T("额度详情"); Font = UiTheme.UiFont(SystemFonts.MessageBoxFont.SizeInPoints); AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen; ShowIcon = false; MinimizeBox = false;
            bool dark = TrayContext.IsDarkMode();
            BackColor = dark ? Color.FromArgb(32, 32, 32) : SystemColors.Window;
            ForeColor = dark ? Color.FromArgb(235, 235, 235) : SystemColors.ControlText;
            cardColor = dark ? Color.FromArgb(48, 48, 52) : SystemColors.Control;
            if (dark) HandleCreated += delegate { TrayContext.SetDarkTitleBar(Handle); };
            var footer = new FlowLayoutPanel(); footer.Dock = DockStyle.Bottom; footer.Height = 48; footer.FlowDirection = FlowDirection.RightToLeft; footer.Padding = new Padding(8, 5, 8, 5); footer.WrapContents = false;
            close = new Button(); close.Text = L.T("关闭"); close.AutoSize = true; close.Click += delegate { Close(); }; footer.Controls.Add(close);
            refresh = new Button(); refresh.Text = L.T("刷新"); refresh.AutoSize = true; refresh.Click += delegate { if (refreshAll != null) refreshAll(); }; footer.Controls.Add(refresh);
            if (dark) foreach (Control c in footer.Controls) { c.BackColor = cardColor; c.ForeColor = ForeColor; }
            list = new FlowLayoutPanel(); list.Dock = DockStyle.Fill; list.AutoScroll = true; list.FlowDirection = FlowDirection.TopDown; list.WrapContents = false; list.Padding = new Padding(8);
            Controls.Add(list); Controls.Add(footer);
            list.ClientSizeChanged += delegate { ResizeCards(); };
            int screenHeight = Screen.PrimaryScreen.WorkingArea.Height;
            ClientSize = new Size(Math.Min(560, Screen.PrimaryScreen.WorkingArea.Width - 40), Math.Min(95 + rows.Count * 112, Math.Max(180, screenHeight - 100)));
            MinimumSize = new Size(300, 180);
            SetRows(rows);
            int contentHeight = list.Padding.Vertical + footer.Height + 8;
            foreach (Control card in list.Controls) contentHeight += card.Height + card.Margin.Vertical;
            ClientSize = new Size(ClientSize.Width, Math.Min(Math.Max(150, contentHeight), Math.Max(150, screenHeight - 100)));
        }
        private void ResizeCards()
        {
            int width = Math.Max(100, list.ClientSize.Width - list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 8);
            foreach (Control c in list.Controls)
            {
                c.Width = width;
                foreach (Control line in c.Controls) line.MaximumSize = new Size(Math.Max(40, width - 32), 0);
                c.Height = c.GetPreferredSize(new Size(width, 0)).Height;
            }
        }
        private static string QuotaText(WindowInfo w, bool stale, QuotaWindowFreshness freshness)
        {
            if (w == null) return null;
            string title = QuotaWindow.IsLong(w.windowMins) ? L.F("{0} 天额度", QuotaWindow.Days(w.windowMins)) : L.T("5 小时额度");
            string amount = title + " · " + TrayContext.QuotaRemainingText(w.used);
            if (stale) return amount;
            bool isLong = QuotaWindow.IsLong(w.windowMins);
            string error = freshness == null ? null : freshness.ErrorFor(isLong);
            if (error != null) return amount + " · " + TrayContext.QuotaWindowLastRead(error, freshness.LastSuccessFor(isLong));
            string reset = w.resetsAt <= 0 ? L.T("暂无") : new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(w.resetsAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return amount + " · " + L.F("恢复：{0}", reset);
        }
        private void AddLine(TableLayoutPanel card, string text)
        {
            var label = new Label(); label.AutoSize = true; label.Margin = new Padding(8, 3, 8, 3); label.Text = text; label.ForeColor = ForeColor;
            card.Controls.Add(label);
        }
        internal void SetRows(IList<AccountOverviewRow> rows)
        {
            Text = L.T("额度详情"); refresh.Text = L.T("刷新"); close.Text = L.T("关闭");
            Point scrollPosition = list.AutoScrollPosition;
            list.SuspendLayout();
            while (list.Controls.Count > 0) { Control c = list.Controls[0]; list.Controls.RemoveAt(0); c.Dispose(); }
            foreach (AccountOverviewRow row in rows)
            {
                var card = new TableLayoutPanel(); card.AutoSize = false; card.ColumnCount = 1; card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); card.BackColor = cardColor; card.Margin = new Padding(0, 0, 0, 8); card.Padding = new Padding(4);
                AddLine(card, row.Label);
                string first = QuotaText(row.Primary, row.Failed, row.Freshness), second = QuotaText(row.Secondary, row.Failed, row.Freshness);
                if (first != null) AddLine(card, first);
                if (second != null) AddLine(card, second);
                if (first == null && second == null) AddLine(card, L.T("暂无数据"));
                if (row.Failed) AddLine(card, L.T("更新失败") + " · " + L.T("最后成功") + " " + (row.LastSuccess == DateTime.MinValue ? L.T("暂无") : row.LastSuccess.ToString("yyyy-MM-dd HH:mm")));
                list.Controls.Add(card);
            }
            ResizeCards(); list.ResumeLayout(true);
            list.AutoScrollPosition = new Point(-scrollPosition.X, -scrollPosition.Y);
        }
    }
#endif
}
