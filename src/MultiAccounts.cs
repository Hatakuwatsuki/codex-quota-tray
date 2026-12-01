using System;
using System.Collections.Generic;
#if !DISPLAY_POLICY_ONLY
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
    internal sealed class AccountToastEntry
    {
        internal string Slot, Label, Body, Sound, EmailMask;
        internal bool UpdateNotice;
        internal int? DailyPaceRemaining;
        internal QuotaActivity Activity;
    }
    internal sealed class AccountToastQueue
    {
        private readonly Queue<AccountToastEntry> entries = new Queue<AccountToastEntry>();
        internal void Enqueue(string label, string body, string sound) { Enqueue(null, label, body, sound); }
        internal void Enqueue(string slot, string label, string body, string sound, string emailMask = null,
            int? dailyPaceRemaining = null, bool updateNotice = false, QuotaActivity activity = null)
        {
            entries.Enqueue(new AccountToastEntry { Slot = slot, Label = label, Body = body, Sound = sound,
                EmailMask = emailMask, UpdateNotice = updateNotice, DailyPaceRemaining = dailyPaceRemaining, Activity = activity });
        }
        internal void Remove(string slot)
        {
            int count = entries.Count;
            for (int i = 0; i < count; i++) { AccountToastEntry entry = entries.Dequeue(); if (entry.Slot != slot) entries.Enqueue(entry); }
        }
        internal AccountToastEntry Take(bool active) { return active || entries.Count == 0 ? null : entries.Dequeue(); }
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

    internal sealed class MultiAccountController : IDisposable
    {
        private sealed class State
        {
            internal ConnectedSlot account;
            internal ConnectionReply reply;
            internal DateTime lastSuccess;
            internal string error = "not_checked";
            internal NativeTrayIcon icon;
            internal string iconKey;
            internal NotifyWindow tier, fixedWindow;
            internal int level = int.MinValue;
            internal bool single;
            internal DateTime lastCreditDetailUtc = DateTime.MinValue;
            internal int lastCreditCount = -1;
            internal bool forceCreditDetail;
            internal ResetCreditsInfo cachedResetCredits;
            internal QuotaActivities Activities;
            internal TimeSpan ActivityReadAt;
            internal readonly PollCadencePolicy Cadence = new PollCadencePolicy();
            internal readonly PollQuerySchedule Schedule = new PollQuerySchedule();
        }
        private sealed class WorkResult
        {
            internal string command, slot;
            internal ConnectionReply reply;
            internal ConnectedIdentity expected;
            internal int generation;
            internal bool creditDetailsRequested;
            internal QuotaActivities activities;
            internal TimeSpan readAt;
        }
        private readonly TrayContext host;
        private readonly string root, node, codex, script;
        private readonly AppSettings settings;
        private readonly ContextMenuStrip menu;
        private readonly Dictionary<string, State> states = new Dictionary<string, State>();
        private readonly object gate = new object(), processGate = new object();
        private readonly Queue<WorkResult> results = new Queue<WorkResult>();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Thread worker;
        private volatile bool stopped;
        private bool listNeeded = true, listPending;
        private readonly HashSet<string> refreshSlots = new HashSet<string>(StringComparer.Ordinal);
        private readonly bool canQuery;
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
        private readonly Stopwatch pollClock = Stopwatch.StartNew();
        private bool bindingsDiscovered;
        private int registeredSlots;
        internal bool Managed { get; private set; }
        internal bool HasOpenWindows { get { return overviewForm != null && !overviewForm.IsDisposed; } }

        internal MultiAccountController(TrayContext host, string root, string nodeExe, string codexExe, AppSettings settings, ContextMenuStrip menu)
        {
            this.host = host; this.root = root; node = nodeExe; codex = codexExe; this.settings = settings; this.menu = menu;
            canQuery = !String.IsNullOrEmpty(codex) && File.Exists(codex);
            script = AccountConnectionForm.EnsureScript(root);
            dailyPace = DailyPaceTracker.Load(root);
            resetCreditsTracker = ResetCreditTracker.Load(root);
            try { prefs = new JavaScriptSerializer().Deserialize<DisplayPreferences>(File.ReadAllText(Path.Combine(root, "display-settings.json"), Encoding.UTF8)); } catch { prefs = null; }
            worker = new Thread(WorkerLoop); worker.IsBackground = true; worker.Name = "Multi-account quota"; worker.Start();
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
            switch (value) { case "timeout": case "cancelled": case "identity_mismatch": case "not_connected": case "keyring_unavailable": case "busy": case "account_busy": case "store_busy": case "no_quota_data": case "server_error": case "invalid_response": case "node_start_failed": case "codex_launch_failed": case "auth_failed": return value; default: return "client_error"; }
        }
        private static string ErrorText(string code)
        {
            switch (code) { case "identity_mismatch": return L.T("账号身份变化，已停止读取。"); case "timeout": return L.T("连接超时，请重试。"); case "not_connected": return L.T("请先连接此账号。"); case "keyring_unavailable": return L.T("Windows 凭据库不可用，已停止连接。"); case "auth_failed": return L.T("当前绑定的 Codex 登录不可用，请刷新登录或重新绑定。"); case "node_start_failed": case "codex_launch_failed": return AccountConnectionForm.ConnectionError(code); default: return L.T("额度查询失败"); }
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
            var requestBudget = new PollQuerySchedule();
            while (!stopped)
            {
                bool list, includeDetails = false; int gen;
                State candidate = null;
                ConnectedSlot account = null;
                lock (gate)
                {
                    list = listNeeded;
                    gen = generation;
                    if (list)
                    {
                        listNeeded = false;
                        listPending = true;
                    }
                    else
                    {
                        TimeSpan now = pollClock.Elapsed;
                        if (canQuery && !listPending && requestBudget.CanQuery(now))
                            candidate = NextAccount(now);
                        if (candidate != null)
                        {
                            account = candidate.account;
                            includeDetails = refreshSlots.Remove(account.slot) || candidate.forceCreditDetail ||
                                candidate.lastCreditDetailUtc == DateTime.MinValue ||
                                (DateTime.UtcNow - candidate.lastCreditDetailUtc).TotalMinutes >= ResetCreditTracker.DetailIntervalMinutes;
                        }
                    }
                }
                if (list)
                {
                    TimeSpan ignored;
                    ConnectionReply reply = Execute("list", "", false, out ignored);
                    lock (gate) results.Enqueue(new WorkResult { command = "list", reply = reply, generation = gen });
                }
                else if (candidate != null)
                {
                    TimeSpan started;
                    ConnectionReply reply = Execute("query", account.slot, includeDetails, out started);
                    TimeSpan finished = pollClock.Elapsed;
                    if (reply.ok)
                    {
                        reply = SameIdentity(account.identity, reply.identity) && reply.slot == account.slot
                            ? TrayContext.NormalizeMultiReply(reply)
                            : new ConnectionReply { code = "identity_mismatch" };
                    }
                    bool failed = !reply.ok && reply.code != "cancelled";
                    requestBudget.Record(started, finished, PollCadencePolicy.FastSeconds, failed);
                    int interval = PollCadencePolicy.NormalSeconds;
                    if (reply.ok) interval = candidate.Cadence.RecordSample(reply.primary, reply.secondary, finished);
                    else candidate.Cadence.ClearSample();
                    candidate.Schedule.Record(started, finished, interval, failed);
                    lock (gate) results.Enqueue(new WorkResult { command = "query", slot = account.slot, expected = account.identity,
                        reply = reply, generation = gen, creditDetailsRequested = includeDetails,
                        activities = candidate.Cadence.Activities, readAt = finished });
                }
                else wake.WaitOne(500);
            }
        }

        // Called under gate. Prioritize the oldest due account, including queued manual refreshes.
        private State NextAccount(TimeSpan now)
        {
            State next = null;
            foreach (State state in states.Values)
            {
                if (!state.Schedule.CanQuery(now, refreshSlots.Contains(state.account.slot))) continue;
                if (next == null || state.Schedule.Due < next.Schedule.Due ||
                    (state.Schedule.Due == next.Schedule.Due && string.CompareOrdinal(state.account.slot, next.account.slot) < 0))
                    next = state;
            }
            return next;
        }

        private ConnectionReply Execute(string command, string slot, bool includeCreditDetails, out TimeSpan started)
        {
            lock (AccountOperationGate.Sync)
            {
                started = pollClock.Elapsed;
                if (stopped) return new ConnectionReply { code = "cancelled" };
                ConnectionReply result = null; bool bad = false; object outputLock = new object(); int lines = 0;
                try
                {
                    var psi = new ProcessStartInfo(node, "\"" + script + "\" " + command + (slot.Length == 0 ? "" : " " + slot));
                    psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardInput = true; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                    if (command != "list" && (!Path.IsPathRooted(codex) || !File.Exists(codex))) return new ConnectionReply { code = "client_error" };
                    if (!string.IsNullOrEmpty(codex)) psi.EnvironmentVariables["CODEX_CLI_PATH"] = codex;
                    if (command == "query") psi.EnvironmentVariables["CODEX_QUOTA_CREDIT_DETAILS"] = includeCreditDetails ? "1" : "0";
                    using (Process p = new Process())
                    {
                        p.StartInfo = psi; p.ErrorDataReceived += delegate { };
                        p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (e.Data == null) return;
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
                            catch (System.ComponentModel.Win32Exception) { return new ConnectionReply { code = "node_start_failed" }; }
                            active = p;
                        }
                        p.BeginOutputReadLine(); p.BeginErrorReadLine();
                        Stopwatch sw = Stopwatch.StartNew(); bool cancelled = false; long cancelAt = 0;
                        while (!p.WaitForExit(200))
                        {
                            if (!cancelled && (stopped || sw.ElapsedMilliseconds >= 90000)) { cancelled = true; cancelAt = sw.ElapsedMilliseconds; CancelProcess(); }
                            if (cancelled && sw.ElapsedMilliseconds - cancelAt >= 12000)
                            {
                                try { var kill = new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F"); kill.UseShellExecute = false; kill.CreateNoWindow = true; using (Process k = Process.Start(kill)) k.WaitForExit(5000); } catch { try { p.Kill(); } catch { } }
                                return new ConnectionReply { code = stopped ? "cancelled" : "timeout" };
                            }
                        }
                        p.WaitForExit();
                        lock (outputLock) { if (cancelled) return new ConnectionReply { code = stopped ? "cancelled" : "timeout" }; if (bad || result == null || p.ExitCode != 0) return new ConnectionReply { code = "client_error" }; return result; }
                    }
                }
                catch { return new ConnectionReply { code = "client_error" }; }
                finally { lock (processGate) active = null; }
            }
        }
        private void CancelProcess()
        {
            lock (processGate) if (active != null) try { active.StandardInput.WriteLine("{\"action\":\"cancel\"}"); active.StandardInput.Flush(); } catch { }
        }
        internal void ReloadBindings()
        {
            lock (gate) { listNeeded = true; generation++; }
            wake.Set();
        }
        internal void Pump()
        {
            while (true)
            {
                WorkResult work;
                lock (gate) { if (results.Count == 0) break; work = results.Dequeue(); if (work.generation != generation) continue; }
                if (work.command == "list")
                {
                    ApplyList(work.reply);
                    lock (gate) if (work.generation == generation) listPending = false;
                    wake.Set();
                }
                else ApplyQuery(work);
                UpdateOverview();
            }
            if (Managed && SyncTrayRegistration(true)) SaveStatus();
        }
        private void ApplyList(ConnectionReply result)
        {
            if (result == null || !result.ok || result.accounts == null || result.accounts.Length > 5) { host.ReportMultiDiscoveryFailure(); return; }
            var incoming = new Dictionary<string, ConnectedSlot>();
            foreach (ConnectedSlot a in result.accounts)
            {
                if (a == null || !DisplayPolicy.ValidSlot(a.slot) || incoming.ContainsKey(a.slot) ||
                    (a.connected && (a.identity == null || string.IsNullOrEmpty(a.identity.userId) || string.IsNullOrEmpty(a.identity.accountId))))
                { host.ReportMultiDiscoveryFailure(); return; }
                incoming.Add(a.slot, a);
            }
            // Keep the original tray icon available while removing or replacing icons.
            var before = bindingsDiscovered ? new HashSet<string>(states.Keys) : null;
            bindingsDiscovered = true;
            bool replacing = false;
            foreach (KeyValuePair<string, State> pair in states)
                if (!incoming.ContainsKey(pair.Key) || !incoming[pair.Key].connected || !SameIdentity(pair.Value.account.identity, incoming[pair.Key].identity)) replacing = true;
            if (replacing && Managed) { StopGroup(); host.SetMultiMode(false); Managed = false; }
            lock (gate)
            {
                var remove = new List<string>();
                foreach (KeyValuePair<string, State> pair in states)
                    if (!incoming.ContainsKey(pair.Key) || !incoming[pair.Key].connected || !SameIdentity(pair.Value.account.identity, incoming[pair.Key].identity)) remove.Add(pair.Key);
                foreach (string key in remove) { if (states[key].icon != null) { states[key].icon.SetVisible(false); states[key].icon.Dispose(); } states.Remove(key); dailyPace.ResetSlot(key); resetCreditsTracker.ResetSlot(key); }
                foreach (ConnectedSlot a in incoming.Values)
                {
                    if (!a.connected || a.identity == null || string.IsNullOrEmpty(a.identity.userId) || string.IsNullOrEmpty(a.identity.accountId)) continue;
                    if (!states.ContainsKey(a.slot)) states.Add(a.slot, new State());
                    states[a.slot].account = a;
                    if (!canQuery) states[a.slot].error = L.T("未识别到 Codex");
                }
                refreshSlots.Clear();
                refreshSlots.UnionWith(states.Keys);
            }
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
            if (!states.TryGetValue(work.slot, out s) || !SameIdentity(s.account.identity, work.expected)) return;
            ConnectionReply r = work.reply;
            s.Activities = work.activities;
            s.ActivityReadAt = work.readAt;
            if (!r.ok) s.error = SafeCode(r.code);
            else
            {
                s.reply = r; s.lastSuccess = DateTime.Now; s.error = null;
                MergeResetCredits(s, r, work.creditDetailsRequested);
                string updatedPlan = SafePlan(r.identity.plan);
                if (updatedPlan != "unknown") s.account.plan = updatedPlan;
                s.account.emailMask = Mask(r.identity.emailMask);
                Evaluate(s, work.creditDetailsRequested);
            }
            UpdateIcon(s);
            SyncDesktop();
            SyncGroup();
            SaveStatus();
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
            if (desktopSource != null && states.TryGetValue(desktopSource, out source) && source.reply != null)
                host.SyncMultiDesktop(source.reply);
            else if (previous != null && previous != desktopSource)
                host.SyncMultiDesktop(null);
        }
        private DailyPaceProgress DailyPaceFor(State s)
        {
            WindowInfo longWin = LongQuotaWindow(s == null ? null : s.reply);
            return longWin == null ? null : dailyPace.Progress(s.account.slot, longWin, DateTimeOffset.UtcNow);
        }
        private int? DailyPaceRemainingFor(State s)
        {
            DailyPaceProgress pace = DailyPaceFor(s);
            return pace != null && pace.Available ? (int?)pace.RemainingPercent : null;
        }
        private QuotaActivities ActivityFor(State s)
        {
            return s.Activities != null && (pollClock.Elapsed - s.ActivityReadAt).TotalSeconds <= QuotaActivity.MaxSampleSeconds
                ? s.Activities : QuotaActivities.Empty;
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
            WindowInfo longWin = LongQuotaWindow(s.reply);
            if (longWin != null)
            {
                DailyPaceDecision pace = dailyPace.Evaluate(s.account.slot, settings.DailyPaceFor(s.account.slot),
                    longWin.used, longWin.resetsAt, DateTimeOffset.UtcNow);
                if (pace.Triggered)
                    ShowAccountToast(s, NotifyRules.DailyPaceBody(), TrayContext.DailyPaceSound);
            }
            ResetCreditDecision rc = resetCreditsTracker.Evaluate(s.account.slot, settings.ResetCreditFor(s.account.slot),
                s.reply.resetCredits, DateTimeOffset.UtcNow, creditDetailsRequested);
            if (rc.NewCreditTriggered)
                ShowAccountToast(s, NotifyRules.ResetCreditNewBody(rc.AvailableCount, rc.NewCreditExpiresAt), TrayContext.ResetVoucherSound);
            if (rc.ExpiringTriggered)
            {
                ShowAccountToast(s, NotifyRules.ResetCreditExpiringBody(rc.AvailableCount, rc.ExpiringSoonestAt), TrayContext.NoSound);
                resetCreditsTracker.ConfirmExpiring(s.account.slot, rc);
            }
            int level = settings.LevelFor(s.account.slot);
            if (level < 0) { s.tier = null; s.fixedWindow = null; s.level = level; return; }
            bool single = s.reply.primary == null || QuotaWindow.IsLong(s.reply.primary.windowMins);
            if (s.tier == null || s.level != level || s.single != single)
            {
                s.tier = new NotifyWindow { thresholds = NotifyRules.Tier(level) };
                s.fixedWindow = new NotifyWindow { thresholds = NotifyRules.LongTier(level) };
                s.level = level; s.single = single;
            }
            if (single) Notify(s, s.fixedWindow, s.reply.secondary ?? s.reply.primary, true);
            else { Notify(s, s.tier, s.reply.primary, false); Notify(s, s.fixedWindow, s.reply.secondary, true); }
        }
        private void Notify(State s, NotifyWindow n, WindowInfo w, bool longWindow)
        {
            if (w == null) return;
            int t = n.Fire(w.used, w.resetsAt);
            int days = longWindow ? QuotaWindow.Days(w.windowMins) : 0;
            string window = longWindow ? L.F("{0} 天", days) : L.T("5 小时");
            if (n.Recovered && NotifyRules.CanShowRecovery(s.account.plan, days))
                ShowAccountToast(s, NotifyRules.RecoveryBody(days), TrayContext.RecoverySound);
            if (n.Exhausted) ShowAccountToast(s, L.F("{0}额度已耗尽", window),
                longWindow ? "notify-7d-empty.wav" : "notify-5h-empty.wav", DailyPaceRemainingFor(s));
            else if (t > 0) ShowAccountToast(s, L.F("{0}剩余 {1}%", window, QuotaWindow.Remaining(w.used)) + "\n" +
                TrayContext.MultiTooltipCountdown(w.resetsAt), "notify.wav", DailyPaceRemainingFor(s), ActivityFor(s).For(longWindow));
        }

        private void ShowAccountToast(State state, string body, string sound, int? dailyPaceRemaining = null, QuotaActivity activity = null)
        {
            ConnectedIdentity identity = state.reply.identity;
            host.ShowMultiToast(state.account.slot, AccountPlan(state), body, sound, identity.emailMask, dailyPaceRemaining, activity);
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
                    icon.SetIcon(TrayContext.MakeMultiIcon(s.reply));
                    icon.SetFallbackTip(ShortText(LabelFor(s)));
                    icon.MouseDown += delegate { selected = captured.account.slot; host.HideQuotaTip(); host.PrepareMultiMenu(selected, LabelFor(captured)); };
                    icon.MouseMove += delegate
                    {
                        if (captured.icon.CustomHoverEnabled && !host.ShowQuotaTip(captured.icon, LabelFor(captured), captured.reply, captured.error, captured.lastSuccess, DailyPaceRemainingFor(captured), ActivityFor(captured)))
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
                s.account.emailMask ?? (s.account.identity == null ? null : s.account.identity.emailMask), s.reply, s.error, s.lastSuccess);
        }
        // 固定分体托盘；不创建任务栏宿主、定位探测或组合窗口。
        private bool SyncGroup() { return false; }
        internal void RunGroupUiTest() { }
        private void StopGroup() { groupActive = false; groupError = null; }
        private static string ShortText(string value) { return value.Length <= 63 ? value : value.Substring(0, 63); }
        private void UpdateIcon(State s)
        {
            if (s.icon == null) return;
            if (s.reply != null && s.error == null)
            {
                string key = IconUsage(s.reply.primary) + "/" + IconUsage(s.reply.secondary);
                if (key != s.iconKey)
                {
                    Icon old = s.icon.Icon;
                    s.icon.SetIcon(TrayContext.MakeMultiIcon(s.reply));
                    s.iconKey = key;
                    if (old != null && old != SystemIcons.Application) old.Dispose();
                }
            }
            string tooltip = BuildNativeTooltip(s.account.slot, s.account.plan ?? (s.account.identity == null ? null : s.account.identity.plan),
                s.account.emailMask ?? (s.account.identity == null ? null : s.account.identity.emailMask), s.reply, s.error, s.lastSuccess);
            // Keep NIF_TIP absent while custom hover owns the icon; store fallback text internally.
            s.icon.SetFallbackTip(tooltip);
            if (s.icon.CustomHoverEnabled && !host.RefreshQuotaTip(s.icon, LabelFor(s), s.reply, s.error, s.lastSuccess, DailyPaceRemainingFor(s), ActivityFor(s)))
                s.icon.DisableCustomHover();
        }

        private static string IconUsage(WindowInfo quota)
        {
            return quota == null ? "-" : QuotaWindow.DisplayUsed(quota.used).ToString();
        }

        internal static string BuildTooltip(string slot, string plan, string mask, ConnectionReply reply, string error, DateTime lastSuccess)
        {
            string header = L.F("账号 {0}", SlotNumber(slot)) + "  |  " + PlanTitle(plan);
            string body = "";
            if (error != null && reply != null) body = L.T("上次额度");
            if (reply != null)
            {
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    if (body.Length > 0) body += "\n";
                    int remain = QuotaWindow.Remaining(w.used);
                    body += (QuotaWindow.IsLong(w.windowMins) ? L.F("{0} 天 剩余 {1}%", QuotaWindow.Days(w.windowMins), remain) : L.F("5 小时 剩余 {0}%", remain)) + "｜" + TrayContext.MultiTooltipCountdown(w.resetsAt);
                }
            }
            if (error != null) body += (body.Length == 0 ? "" : "\n") + L.T("更新失败") + "\n" + L.T("最后成功") + " " + (lastSuccess == DateTime.MinValue ? L.T("暂无") : lastSuccess.ToString("MM-dd HH:mm"));
            string suffix = body.Length == 0 ? "" : "\n" + body;
            return header + " " + Mask(mask) + suffix;
        }
        internal static string BuildNativeTooltip(string slot, string plan, string mask, ConnectionReply reply, string error, DateTime lastSuccess)
        {
            string full = BuildTooltip(slot, plan, mask, reply, error, lastSuccess);
            if (full.Length <= 63) return full;
            string account = L.Lang == "en" ? "Acct " + SlotNumber(slot) : L.F("账号 {0}", SlotNumber(slot)).Replace(" ", "");
            if (error == null && reply != null)
            {
                // 分体NotifyIcon限63字；先压缩时间的单位间空格，保留两条恢复时间。
                string timed = account + "|" + PlanTitle(plan) + "|" + Mask(mask);
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    int remain = QuotaWindow.Remaining(w.used);
                    bool weekly = QuotaWindow.IsLong(w.windowMins);
                    string quota = weekly ? L.F("{0} 天 剩余 {1}%", QuotaWindow.Days(w.windowMins), remain) : L.F("5 小时 剩余 {0}%", remain);
                    if (L.Lang == "en") quota = (weekly ? QuotaWindow.Days(w.windowMins) + "d" : "5h") + " left " + remain + "%";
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
            if (error != null) compact += "\n" + L.T("更新失败");
            else if (reply != null)
            {
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    int remain = QuotaWindow.Remaining(w.used);
                    compact += "\n" + (QuotaWindow.IsLong(w.windowMins) ? L.F("{0} 天 剩余 {1}%", QuotaWindow.Days(w.windowMins), remain) : L.F("5 小时 剩余 {0}%", remain));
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
                    list.Add(new { slot = s.account.slot, visible = visible, plan = SafePlan(s.account.plan), primary = s.reply == null ? null : s.reply.primary, secondary = s.reply == null ? null : s.reply.secondary, error = s.error, lastSuccess = s.lastSuccess == DateTime.MinValue ? null : s.lastSuccess.ToUniversalTime().ToString("o"), tooltip = TooltipFor(s), fullTooltip = TooltipFor(s) });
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
                        presentation = "separate-tray", groupError = (string)null, groupWindow = 0, accounts = list
                    }), new UTF8Encoding(false));
            }
            catch { }
        }
        internal void RefreshAccount(string slot)
        {
            if (!DisplayPolicy.ValidSlot(slot)) return;
            lock (gate) if (states.ContainsKey(slot)) refreshSlots.Add(slot);
            wake.Set();
        }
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
                    Secondary = s.reply == null ? null : s.reply.secondary, Failed = s.error != null && s.error != "not_checked", LastSuccess = s.lastSuccess });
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
            if (desktopSource != null && states.TryGetValue(desktopSource, out s) && s.reply != null && s.error == null) host.EnsureMultiShortcut(s.reply);
            else ShowBalloon(L.T("额度显示器"), L.T("所选账号暂未取得最新额度。"));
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
                rows.Add(new SettingsAccount { Primary = s.reply == null ? null : s.reply.primary, Secondary = s.reply == null ? null : s.reply.secondary, ResetCredits = s.reply == null ? s.cachedResetCredits : (s.reply.resetCredits ?? s.cachedResetCredits), DailyPaceProgress = DailyPaceFor(s), Activities = ActivityFor(s), Failed = s.error != null && s.error != "not_checked", Slot = slot, DisplayNumber = SlotNumber(slot), Plan = plan, EmailMask = email, Label = LabelFor(s), Quota = line < 0 ? L.T("正在读取额度…") : full.Substring(line + 1), Visible = prefs != null && Array.IndexOf(prefs.traySlots, slot) >= 0, NotifyLevel = settings.LevelFor(slot), DailyPace = settings.DailyPaceFor(slot), ResetCredit = settings.ResetCreditFor(slot) });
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
        internal void RefreshAll()
        {
            lock (gate)
            {
                if (states.Count == 0) listNeeded = true;
                else refreshSlots.UnionWith(states.Keys);
            }
            wake.Set();
        }
        // 右键“刷新”必须连同绑定列表一起重读，否则新绑定的账号要重启才出现。
        internal void ReloadAndRefresh() { ReloadBindings(); }
        internal void ResetReminder(string slot)
        {
            State s;
            if (states.TryGetValue(slot, out s)) { s.tier = null; s.fixedWindow = null; }
        }
        public void Dispose()
        {
            if (stopped) return;
            stopped = true; CancelProcess(); wake.Set(); worker.Join(18000);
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
        private static string QuotaText(WindowInfo w)
        {
            if (w == null) return null;
            string title = QuotaWindow.IsLong(w.windowMins) ? L.F("{0} 天额度", QuotaWindow.Days(w.windowMins)) : L.T("5 小时额度");
            string reset = w.resetsAt <= 0 ? L.T("暂无") : new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(w.resetsAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return title + " · " + L.F("剩余 {0}%", QuotaWindow.Remaining(w.used)) + " · " + L.F("恢复：{0}", reset);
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
                string first = QuotaText(row.Primary), second = QuotaText(row.Secondary);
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
