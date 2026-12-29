using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace QuotaTrayApp
{
    internal sealed class UsagePreferences
    {
        internal readonly string Alias;
        internal readonly bool HideAddress;

        internal UsagePreferences(string alias = "", bool hideAddress = false)
        {
            Alias = alias;
            HideAddress = hideAddress;
        }
    }

    internal sealed class QuotaInsights
    {
        internal const int MaxAliasLength = 16;
        private static readonly Regex DefaultName = new Regex(
            @"\A(?:账号|アカウント|Account)\s*[0-9０-９]+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // The JSON reader accepts trailing commas and some non-JSON number formats.
        private static readonly Regex JsonToken = new Regex(
            @"\G(?:[ \t\r\n]+|[{}\[\]:]|,(?![ \t\r\n]*[}\]])|""(?:[^""\\\x00-\x1F]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""|" +
            @"(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)(?=[ \t\r\n,}\]]|\z))");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly UsagePreferences Empty = new UsagePreferences();
        private static readonly UsagePreferences Hidden = new UsagePreferences("", true);
        private readonly string target;
        private readonly Action<string> log;
        private readonly object renameLock = new object();
        private volatile XmlDocument saved = EmptyDocument();

        internal QuotaInsights(string root = null, Action<string> logger = null)
        {
            log = logger;
            if (String.IsNullOrEmpty(root)) return;
            target = Path.Combine(root, "quota-insights.json");
            try
            {
                bool existed;
                saved = Read(out existed);
            }
            catch (Exception e)
            {
                // A failed shared read is not an empty preference file. Hide all
                // addresses until we have a complete, validated snapshot again.
                saved = null;
                if (log != null) log("账号偏好读取失败 " + e.GetType().Name);
            }
        }

        private static string T(string zh, string ja, string en) { return QuotaWindowText.Text(zh, ja, en); }

        private static bool HasInvalidAliasCharacter(string alias)
        {
            return alias.Any(c => Char.IsControl(c) || c == '|' || c == '｜' || c == '\u2028' || c == '\u2029');
        }

        private static XmlDocument EmptyDocument()
        {
            var document = new XmlDocument();
            var root = document.CreateElement("root");
            root.SetAttribute("type", "object");
            document.AppendChild(root);
            return document;
        }

        private static string MemberName(XmlElement element)
        {
            return element.NamespaceURI == "item" ? element.GetAttribute("item") : element.LocalName;
        }

        private static XmlElement Member(XmlElement parent, string name)
        {
            return parent.ChildNodes.OfType<XmlElement>().FirstOrDefault(field => MemberName(field) == name);
        }

        private XmlDocument Read(out bool existed)
        {
            string json;
            try { json = File.ReadAllText(target, Utf8); }
            catch (FileNotFoundException) { existed = false; return EmptyDocument(); }
            catch (DirectoryNotFoundException) { existed = false; return EmptyDocument(); }

            existed = true;
            for (int offset = 0; offset < json.Length;)
            {
                Match token = JsonToken.Match(json, offset);
                if (!token.Success) throw new InvalidDataException();
                offset += token.Length;
            }

            // The JSON reader keeps unrelated field values, including numbers, without converting their types.
            var document = new XmlDocument();
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(Utf8.GetBytes(json), new XmlDictionaryReaderQuotas()))
                document.Load(reader);

            var root = document.DocumentElement;
            if (root == null || root.GetAttribute("type") != "object") throw new InvalidDataException();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in root.ChildNodes.OfType<XmlElement>())
            {
                if (entry.GetAttribute("type") != "object" || !identities.Add(MemberName(entry))) throw new InvalidDataException();
                var settings = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in entry.ChildNodes.OfType<XmlElement>())
                {
                    string name = MemberName(field);
                    string type = field.GetAttribute("type");
                    if ((name == "Alias" && (!settings.Add(name) || (type != "string" && type != "null"))) ||
                        (name == "HideAddress" && (!settings.Add(name) || type != "boolean")))
                        throw new InvalidDataException();
                }
            }
            return document;
        }

        private static UsagePreferences ReadPreferences(XmlElement entry)
        {
            if (entry == null) return Empty;
            var aliasField = Member(entry, "Alias");
            var hiddenField = Member(entry, "HideAddress");
            string alias = aliasField == null ? "" : aliasField.InnerText.Trim();
            if (alias.Length > MaxAliasLength || HasInvalidAliasCharacter(alias)) alias = "";
            return new UsagePreferences(alias, hiddenField != null && hiddenField.InnerText == "true");
        }

        internal bool RetryPreferences()
        {
            if (saved != null) return false;
            lock (renameLock)
            {
                if (saved != null) return false;
                try
                {
                    bool existed;
                    saved = Read(out existed);
                    return true;
                }
                catch (Exception) { return false; } // Already logged on the first failed read.
            }
        }

        internal UsagePreferences Preferences(string identity)
        {
            RetryPreferences();
            XmlDocument snapshot = saved;
            if (snapshot == null) return Hidden;
            return String.IsNullOrEmpty(identity) ? Empty : ReadPreferences(Member(snapshot.DocumentElement, identity));
        }

        internal string Rename(string identity, string alias)
        {
            if (String.IsNullOrWhiteSpace(identity))
                return T("请先核对账号。", "先にアカウントを確認してください。", "Verify the account first.");
            string name = (alias ?? "").Trim();
            if (name.Length > MaxAliasLength ||
                (name.Length != 0 && (HasInvalidAliasCharacter(alias) || alias.IndexOf('·') >= 0)))
                return T("名称最多 16 个字符，不能包含换行或分隔符。", "16 文字以内で、改行や区切り記号は使えません。", "Use up to 16 characters without line breaks or separators.");
            if (DefaultName.IsMatch(name))
                return T("这个名称是默认账号名。", "この名前は既定のアカウント名です。", "This account name is reserved.");

            lock (renameLock)
            {
                try
                {
                    bool existed = false;
                    // Use the current disk contents to preserve edits made since this model was created.
                    var document = target == null ? (XmlDocument)saved.CloneNode(true) : Read(out existed);
                    var root = document.DocumentElement;
                    var entry = Member(root, identity);
                    if (name.Length != 0 && root.ChildNodes.OfType<XmlElement>().Any(other => other != entry &&
                        String.Equals(name, ReadPreferences(other).Alias, StringComparison.OrdinalIgnoreCase)))
                        return T("这个名称已被其他账号使用。", "この表示名はすでに使用されています。", "This name is already in use.");

                    var field = entry == null ? null : Member(entry, "Alias");
                    bool changed = name.Length == 0 ? field != null : field == null || field.InnerText != name;
                    if (changed)
                    {
                        if (name.Length == 0)
                        {
                            entry.RemoveChild(field);
                            if (!entry.HasChildNodes && !entry.HasAttribute("__type")) root.RemoveChild(entry);
                        }
                        else
                        {
                            if (entry == null)
                            {
                                // Map identity keys that are not XML names, including Base64 punctuation.
                                entry = document.CreateElement("a", "item", "item");
                                entry.SetAttribute("item", identity);
                                entry.SetAttribute("type", "object");
                                root.AppendChild(entry);
                            }
                            if (field == null)
                            {
                                field = document.CreateElement("Alias");
                                entry.AppendChild(field);
                            }
                            field.SetAttribute("type", "string");
                            field.InnerText = name;
                        }
                        if (target != null) Persist(document, existed);
                    }
                    saved = document;
                    return null;
                }
                catch (Exception e)
                {
                    if (log != null) log("账号偏好保存失败 " + e.GetType().Name);
                    return T("未能保存，请检查数据目录。", "保存できません。データフォルダーを確認してください。", "Could not save. Check the data folder.");
                }
            }
        }

        private void Persist(XmlDocument document, bool existed)
        {
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(file, Utf8, false))
                    document.WriteTo(writer);
                if (existed) File.Replace(temp, target, null);
                else File.Move(temp, target);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal string Alias(string identity) { return Preferences(identity).Alias; }

        internal void PreparePopup(string identity, ref string title, ref string email)
        {
            var preference = Preferences(identity);
            if (!String.IsNullOrEmpty(preference.Alias)) title = preference.Alias + " · " + title;
            if (preference.HideAddress) email = null;
        }

        internal string Name(SettingsAccount row)
        {
            string alias = Alias(row.IdentityKey);
            int number = row.DisplayNumber > 0 ? row.DisplayNumber : UiTheme.AccountNumber(row.Slot);
            return alias.Length == 0 ? L.F("账号 {0}", number) : alias;
        }

        private static bool IsOld(DateTime stamp, DateTimeOffset now)
        {
            if (stamp == DateTime.MinValue) return false;
            double seconds = (now.UtcDateTime - stamp.ToUniversalTime()).TotalSeconds;
            return seconds < -5 || seconds > 12 * 60;
        }

        internal string Earliest(IEnumerable<SettingsAccount> accounts, DateTimeOffset now)
        {
            var selected = accounts.Where(x => x.Visible).ToList();
            if (selected.Count < 2) return "";
            string best = null;
            double first = double.MaxValue;
            bool unknown = false;
            foreach (var row in selected)
            {
                var windows = new[] { row.Primary, row.Secondary, row.AdditionalWindow }.Where(w => w != null).ToArray();
                if (row.Failed || row.LastSuccess == DateTime.MinValue || row.LastSuccess.ToUniversalTime() > now.UtcDateTime.AddSeconds(5) ||
                    (row.Freshness != null && windows.Any(w => IsOld(row.Freshness.LastSuccessFor(QuotaWindow.IsLong(w.windowMins)), now))) ||
                    (now.UtcDateTime - row.LastSuccess.ToUniversalTime()).TotalMinutes > 12 || windows.Length == 0 ||
                    (row.Freshness != null && (row.Freshness.ShortError != null || row.Freshness.LongError != null)))
                { unknown = true; continue; }
                if (windows.Any(w => w.resetsAt > 0 && w.resetsAt <= now.ToUnixTimeSeconds())) { unknown = true; continue; }
                var blocked = windows.Where(w => QuotaWindow.IsExhausted(w.used)).ToArray();
                if (blocked.Length == 0) return "";
                if (blocked.Any(w => w.resetsAt <= 0 || w.resetsAt > 253402300799)) { unknown = true; continue; }
                double last = blocked.Max(w => w.resetsAt);
                if (last < first) { first = last; best = Name(row); }
            }
            if (best == null) return unknown ? T("恢复时间待核对", "リセット時刻を確認中", "Checking reset times") : "";
            string clock = DateTimeOffset.FromUnixTimeSeconds((long)first).ToLocalTime().ToString("MM-dd HH:mm");
            return String.Format(T("预计 {0} 最早恢复 · {1}", "{0} が最初に回復する見込み · {1}", "First expected reset · {0} · {1}"), best, clock) +
                (unknown ? T(" · 其余待核对", " · 一部未確認", " · Some unverified") : "");
        }
    }

    // One atomic monthly snapshot per stable account. Summaries, events and
    // their cursors commit together, so a restart never replays half an event.
    internal sealed class QuotaLedger
    {
        internal sealed class Book
        {
            public int Schema = 1;
            public string Month, Account, Plan;
            public long LastSample;
            // A sample timestamp says nothing about an adjacent interrupt. Keep
            // the committed operation position for each outstanding writer.
            public Dictionary<string, long> AppliedOperations = new Dictionary<string, long>();
            public int? AvailableCredits;
            // Preserve optional usage history across channel changes.
            public object Timeline;
            public Dictionary<string, Day> Days = new Dictionary<string, Day>();
            public List<Entry> Events = new List<Entry>();
            public Dictionary<string, WindowState> Windows = new Dictionary<string, WindowState>();
            public List<Gap> Gaps = new List<Gap>();
            public List<long> RedemptionTimes = new List<long>();
            public List<long> PendingRedemptions = new List<long>();
            public List<PendingPeak> PendingPeaks = new List<PendingPeak>();
            internal bool HasCorrections() { return PendingRedemptions.Count > 0 || PendingPeaks.Count > 0; }
            public Dictionary<string, string> CreditStates = new Dictionary<string, string>();
        }
        internal sealed class Day
        {
            public string Slot, Plan;
            public Dictionary<string, Usage> ByWindowMinutes = new Dictionary<string, Usage>();
        }
        internal sealed class Usage
        {
            public double ConsumedPoints, AcrossMidnightPoints;
            public double FirstUsed, LastUsed;
            public int Resets;
        }
        internal sealed class ClosedPeriod
        {
            public long Deadline, SeenAt, ClosedAt, PeakAt;
            public double Peak;
        }
        internal sealed class WindowState : QuotaPeriodEvidence
        {
            // The common case keeps only the last retired clock in the base
            // class. Carry older, still live clocks over month rollover.
            public List<ClosedPeriod> Earlier;
            public long PeakAt, RetiredPeakAt;

            internal void ClosePeriod(long now)
            {
                if (Earlier != null) Earlier.RemoveAll(p => p == null || p.Deadline <= now);
                if (RetiredDeadline > now && RetiredDeadline != ResetAt && RetiredSeenAt > 0)
                {
                    if (Earlier == null) Earlier = new List<ClosedPeriod>();
                    Earlier.RemoveAll(p => p.Deadline == RetiredDeadline);
                    Earlier.Add(new ClosedPeriod { Deadline = RetiredDeadline, Peak = RetiredPeak,
                        SeenAt = RetiredSeenAt, ClosedAt = RefilledAt, PeakAt = RetiredPeakAt });
                }
                if (ResetAt > 0) Retire(ResetAt, SeenAt, Peak);
                RetiredPeakAt = PeakAt;
                PeakAt = now;
            }

            public double Used, Peak;
            public long ResetAt, SeenAt, SeenAtMs;
            public string Day;
            public int? OffsetMinutes;
            public bool Interrupted;
            public long TrendStart;
            public double TrendBase;
            public int Increases;
        }
        // Intervals, not extra charges. Epoch seconds are independent of local midnight.
        internal sealed class Gap
        {
            public string Slot, Plan, WindowMinutes, Kind;
            public long From, To, PreviousDeadline, Deadline;
            public double BeforeUsed, AfterUsed, CountedPoints;
            public double? TailLimit, TailEstimate, BasisPoints;
            public long? BasisSeconds, UnobservedSeconds;
            public bool RedemptionObserved;
        }
        internal sealed class PendingPeak
        {
            public Gap Change;
            public long ObservedMs;
            public int OffsetMinutes;
        }
        internal sealed class Entry
        {
            public string Kind, Slot, ObservedAt, At, TimeSource, Credit, WindowMinutes;
            public int? BeforeCount, AfterCount;
            public double? BeforeUsed, AfterUsed;
        }

        // These snapshots are also the recovery format. Keep only the evidence the
        // ledger consumes, and never retain a caller's mutable objects or raw IDs.
        private sealed class Reading : WindowInfo
        {
            public bool NewWindow, RecoveredEarly, PeriodChecked, HistoryOnly;

            internal Reading WithRole(bool historyOnly)
            {
                var copy = (Reading)MemberwiseClone();
                copy.HistoryOnly = historyOnly;
                return copy;
            }
            public double WindowStartedAt, ReplacedDeadline;
        }

        private sealed class Sample
        {
            public string Account, Slot, Plan;
            public string Writer;
            public long Sequence;
            internal long LegacyAfter;
            public long At;
            public int OffsetMinutes;
            public Reading[] Windows;
            public ResetCreditsInfo Credits;
            public bool Interrupt, ProDetail, RebasePlan;
        }

        private sealed class History
        {
            internal readonly List<Sample> Waiting = new List<Sample>();
            internal readonly List<string> Journals = new List<string>();
            internal int Applied;
            internal Book Current;
            internal bool JournalRead;
        }

        private readonly string directory;
        private readonly Queue<Sample> pending = new Queue<Sample>();
        private bool scheduled, running, committed, discovered;
        private readonly string writer = Guid.NewGuid().ToString("N");
        private long sequence;
        // Inputs remain here until an atomic month or recovery write succeeds.
        // The exit path can cover even a batch already taken by the worker.
        private readonly List<Sample> uncovered = new List<Sample>();
        private readonly object recoveryGate = new object();
        private readonly Dictionary<string, Sample> segments = new Dictionary<string, Sample>();
        // Only the single drain owner touches monthly state.
        private readonly Dictionary<string, History> histories = new Dictionary<string, History>();
        private readonly Dictionary<string, Book> dirty = new Dictionary<string, Book>();
        private readonly Dictionary<string, long> lastErrors = new Dictionary<string, long>();
        private const int JsonLimit = 16 * 1024 * 1024;
        private readonly System.Web.Script.Serialization.JavaScriptSerializer json =
            new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = JsonLimit };
        private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal QuotaLedger(string root) { directory = Path.Combine(root, "quota-history"); }

        internal void Record(string identity, string slot, string plan, DateTimeOffset sampled,
            WindowInfo shortWindow, WindowInfo longWindow, ResetCreditsInfo credits, DailyPaceDecision pace)
        {
            RecordWindows(identity, slot, plan, sampled, new[] { shortWindow, longWindow }, credits,
                pace == null || longWindow == null ? null :
                new Dictionary<double, DailyPaceDecision> { { longWindow.windowMins, pace } });
        }

        // Submit all verified windows together, never the reconstructed display
        // fallback. A change of display priority must not interrupt a second meter.
        private static bool ValidReading(WindowInfo window, DateTimeOffset sampled)
        {
            return window.windowMins > 0 && window.windowMins <= Int32.MaxValue &&
                window.used >= 0 && window.used <= 100 &&
                (window.resetsAt <= 0 || window.resetsAt > sampled.ToUnixTimeSeconds()) &&
                window.resetsAt <= 253402300799;
        }

        internal void RecordWindows(string identity, string slot, string plan, DateTimeOffset sampled,
            IEnumerable<WindowInfo> windows, ResetCreditsInfo credits, IDictionary<double, DailyPaceDecision> decisions = null,
            IEnumerable<WindowInfo> withheld = null, bool proDetail = false, bool rebasePlan = false)
        {
            if (String.IsNullOrEmpty(identity)) return;
            var readings = new List<Reading>();
            bool observed = false;
            if (windows != null)
                foreach (WindowInfo window in windows)
                {
                    if (window == null) continue;
                    observed = true;
                    if (!ValidReading(window, sampled)) continue;
                    Reading duplicate = readings.FirstOrDefault(r => !r.HistoryOnly && r.windowMins == window.windowMins);
                    bool older = false;
                    if (duplicate != null)
                    {
                        if (window.resetsAt > 0 && duplicate.resetsAt > 0 && window.resetsAt != duplicate.resetsAt)
                        {
                            // Keep both until the worker can check for a closed clock.
                            if (QuotaWindow.Prefer(window, duplicate)) duplicate.HistoryOnly = true;
                            else older = true;
                        }
                        else if (QuotaWindow.Prefer(window, duplicate)) readings.Remove(duplicate);
                        else continue;
                    }
                    DailyPaceDecision pace = null;
                    if (decisions != null) decisions.TryGetValue(window.windowMins, out pace);
                    readings.Add(new Reading {
                        used = window.used, windowMins = window.windowMins, resetsAt = Math.Max(0, window.resetsAt),
                        PeriodChecked = withheld != null, HistoryOnly = older,
                        NewWindow = pace != null && pace.NewWindow, RecoveredEarly = pace != null && pace.RecoveredEarly,
                        WindowStartedAt = pace == null ? 0 : pace.WindowStartedAt,
                        ReplacedDeadline = pace == null ? 0 : pace.ReplacedDeadline
                    });
                }
            if (withheld != null)
                foreach (WindowInfo old in withheld)
                    if (old != null && old.resetsAt > 0 && ValidReading(old, sampled))
                        readings.Add(new Reading { HistoryOnly = true, PeriodChecked = true, used = old.used,
                            windowMins = old.windowMins, resetsAt = old.resetsAt });
            if (!observed && readings.Count == 0 && credits == null) return;
            string account = Key(identity);
            var sample = new Sample {
                Account = account, Slot = slot, Plan = plan, At = sampled.ToUnixTimeMilliseconds(),
                ProDetail = proDetail, RebasePlan = rebasePlan,
                OffsetMinutes = (int)sampled.Offset.TotalMinutes, Windows = readings.ToArray()
            };
            if (credits != null)
                sample.Credits = new ResetCreditsInfo {
                    availableCount = credits.availableCount, hasDetails = credits.hasDetails,
                    credits = !credits.hasDetails || credits.credits == null ? null :
                        credits.credits.Where(c => c != null).Select(c => new ResetCreditItem {
                            id = String.IsNullOrEmpty(c.id) ? null : Key(account + "\n" + c.id),
                            status = c.status, grantedAt = c.grantedAt, usedAt = c.usedAt, expiresAt = c.expiresAt
                        }).ToArray()
                };
            Enqueue(sample);
        }

        internal void Interrupt(string identity)
        {
            if (!String.IsNullOrEmpty(identity)) Enqueue(new Sample { Account = Key(identity), Interrupt = true });
        }

        private void Enqueue(Sample sample)
        {
            lock (pending)
            {
                if (sample != null)
                {
                    sample.Writer = writer;
                    sample.Sequence = ++sequence;
                    uncovered.Add(sample);
                }
                pending.Enqueue(sample);
                if (running) return;
                if (sample == null)
                {
                    // Shutdown must not depend on a free thread-pool slot. Claim
                    // an unstarted queue under the same gate as the pool callback.
                    running = true;
                    new System.Threading.Thread(Drain) { IsBackground = true }.Start();
                }
                else if (!scheduled)
                {
                    scheduled = true;
                    System.Threading.ThreadPool.QueueUserWorkItem(StartDrain);
                }
            }
        }

        private void StartDrain(object unused)
        {
            lock (pending)
            {
                scheduled = false;
                if (running || pending.Count == 0) return;
                running = true;
            }
            Drain();
        }

        private History ForAccount(string account)
        {
            History history;
            if (!histories.TryGetValue(account, out history)) histories[account] = history = new History();
            return history;
        }

        private void Drain()
        {
            while (true)
            {
                bool flush = false;
                lock (pending)
                {
                    if (pending.Count == 0)
                    {
                        running = false;
                        System.Threading.Monitor.PulseAll(pending);
                        return;
                    }
                    while (pending.Count > 0)
                    {
                        Sample sample = pending.Dequeue();
                        if (sample == null) { flush = true; continue; }
                        ForAccount(sample.Account).Waiting.Add(sample);
                    }
                }
                bool ok = true;
                try
                {
                    if (!discovered) DiscoverRecovery();
                }
                catch (Exception error) { ReportFailure("recovery scan", error); ok = false; }
                foreach (var pair in histories.ToArray())
                {
                    bool scanOnly = pair.Value.Current == null && pair.Value.Waiting.Count == 0;
                    try { Process(pair.Key, pair.Value, flush); }
                    catch (Exception error)
                    {
                        ok = false;
                        ReportFailure(!pair.Value.JournalRead ? "recovery read" :
                            dirty.ContainsKey(pair.Key) ? "write" : "read", error);
                        lock (recoveryGate) Checkpoint(pair.Key);
                        continue;
                    }
                    try
                    {
                        Cleanup(pair.Key, pair.Value);
                        // Do not keep an inactive account's entire month in memory.
                        if (scanOnly && pair.Value.Waiting.Count == 0) histories.Remove(pair.Key);
                    }
                    catch (Exception error) { ok = false; ReportFailure("cleanup", error); }
                }
                lock (recoveryGate)
                lock (pending)
                    committed = ok && dirty.Count == 0 && uncovered.Count == 0 && segments.Count == 0 &&
                        histories.Values.All(h => h.Waiting.Count == 0);
            }
        }

        internal bool Flush(int milliseconds)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // Reserve the tail of the budget for a blocked in-flight writer.
            // Never take its book or serialize a partially mutated monthly state.
            int reserve = Math.Min(250, Math.Max(0, milliseconds / 3));
            if (TryFlush(clock, milliseconds - reserve)) return true;
            int left = (int)Math.Max(0L, milliseconds - clock.ElapsedMilliseconds);
            if (System.Threading.Monitor.TryEnter(recoveryGate, left))
            {
                try { Checkpoint(null); }
                finally { System.Threading.Monitor.Exit(recoveryGate); }
            }
            if (clock.ElapsedMilliseconds < milliseconds && TryFlush(clock, milliseconds)) return true;
            // A queued log callback could be starved by the same shutdown.
            ReportFailure("flush", new TimeoutException());
            return false;
        }

        private bool TryFlush(System.Diagnostics.Stopwatch clock, int budget)
        {
            int delay = 25;
            lock (pending)
            {
                do
                {
                    Enqueue(null);
                    while (running)
                    {
                        long left = budget - clock.ElapsedMilliseconds;
                        if (left <= 0) return false;
                        System.Threading.Monitor.Wait(pending, (int)left);
                    }
                    if (committed) return true;
                    long remaining = budget - clock.ElapsedMilliseconds;
                    if (remaining <= 0) break;
                    System.Threading.Monitor.Wait(pending, (int)Math.Min(delay, remaining));
                    delay = Math.Min(200, delay * 2);
                }
                while (clock.ElapsedMilliseconds < budget);
                return false;
            }
        }

        private void ReportFailure(string operation, Exception error)
        {
            lock (lastErrors)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp(), last;
                if (lastErrors.TryGetValue(operation, out last) &&
                    now - last < System.Diagnostics.Stopwatch.Frequency * 60) return;
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetDirectoryName(directory), "tray.log"),
                        DateTime.Now.ToString("MM-dd HH:mm:ss", Invariant) + " quota history " + operation +
                        " failed: " + error.GetType().Name + Environment.NewLine);
                    lastErrors[operation] = now;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }


        private static string Key(string text)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 0, 16).Replace("-", "");
        }

        private static string[] RecoveryFiles(string folder)
        {
            return Directory.GetFiles(folder, "history*.pending")
                .Where(p => Regex.IsMatch(Path.GetFileName(p), @"\Ahistory(?:-[0-9]{8})?\.pending\z"))
                .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).ToArray();
        }

        private static void CheckPath(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Redirected quota history.");
        }

        private void DiscoverRecovery()
        {
            string[] folders;
            try
            {
                CheckPath(directory);
                folders = Directory.GetDirectories(directory);
            }
            catch (DirectoryNotFoundException) { folders = new string[0]; }
            catch (FileNotFoundException) { folders = new string[0]; }
            // The newest monthly snapshot may itself be the only surviving
            // intent, even for an account that has stopped polling altogether.
            foreach (string folder in folders)
            {
                string account = Path.GetFileName(folder);
                if (Regex.IsMatch(account, @"\A[0-9A-F]{32}\z")) ForAccount(account);
            }
            discovered = true;
        }

        private string AccountFolder(string account)
        {
            string folder = Path.Combine(directory, account);
            Directory.CreateDirectory(directory);
            CheckPath(directory);
            Directory.CreateDirectory(folder);
            CheckPath(folder);
            return folder;
        }

        private void Restore(string folder, string account, History history)
        {
            // Only older writers need replay. Our own queued inputs are already
            // in memory, including those staged by a concurrent shutdown.
            string[] files;
            lock (recoveryGate) files = RecoveryFiles(folder).Where(p => !segments.ContainsKey(p)).ToArray();
            var saved = new List<Sample>();
            long legacyAt = 0;
            foreach (string path in files)
            {
                CheckPath(path);
                string text = File.ReadAllText(path, Utf8);
                var batch = json.Deserialize<List<Sample>>(text);
                if (batch == null || batch.Count == 0 || batch.Any(s => s == null || s.Account != account ||
                    (!s.Interrupt && (s.At <= 0 || s.OffsetMinutes < -840 || s.OffsetMinutes > 840 ||
                        s.Windows == null || s.Windows.Any(w => w == null || !(w.windowMins > 0 &&
                            w.windowMins <= Int32.MaxValue && w.used >= 0 && w.used <= 100 &&
                            w.resetsAt >= 0 && w.resetsAt <= 253402300799))))))
                    throw new InvalidDataException("Invalid quota history recovery.");
                string legacyWriter = null;
                for (int i = 0; i < batch.Count; i++)
                {
                    Sample sample = batch[i];
                    if (sample.Writer == null && sample.Sequence == 0)
                    {
                        // Old segments had neither an operation ID nor a time
                        // on interrupts. A strictly later accepted reading can
                        // consume a prior interruption; an equal replay cannot.
                        if (legacyWriter == null) legacyWriter = Key(Path.GetFileName(path) + "\n" + text);
                        sample.Writer = legacyWriter;
                        sample.Sequence = i + 1;
                        if (sample.Interrupt) sample.LegacyAfter = legacyAt;
                        else legacyAt = sample.At;
                    }
                    else if (sample.Sequence <= 0 || String.IsNullOrEmpty(sample.Writer) ||
                        !Regex.IsMatch(sample.Writer, @"\A[0-9a-fA-F]{32}\z"))
                        throw new InvalidDataException("Invalid quota history position.");
                    saved.Add(sample);
                }
            }
            history.Waiting.InsertRange(0, saved);
            history.Journals.AddRange(files);
            history.JournalRead = true;
        }

        // Under recoveryGate, take only immutable inputs not yet covered by
        // either a successful commit or a previously staged recovery segment.
        private void Checkpoint(string account)
        {
            Sample[] inputs;
            lock (pending) inputs = uncovered.Where(s => account == null || s.Account == account).ToArray();
            foreach (var group in inputs.GroupBy(s => s.Account))
            {
                try
                {
                    string folder = AccountFolder(group.Key);
                    string last = RecoveryFiles(folder).Select(Path.GetFileName).LastOrDefault();
                    int next = last == null ? 0 : last == "history.pending" ? 1 : Int32.Parse(last.Substring(8, 8), Invariant) + 1;
                    string name = next == 0 ? "history.pending" : "history-" + next.ToString("D8", Invariant) + ".pending";
                    string path = Path.Combine(folder, name);
                    var encoder = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = JsonLimit };
                    Write(path, encoder.Serialize(group.ToArray()), false);
                    Sample end = group.Last();
                    segments.Add(path, end);
                    Covered(group.Key, end.Sequence);
                }
                catch (Exception error) { ReportFailure("recovery write", error); }
            }
        }

        private void Covered(string account, long position)
        {
            lock (pending) uncovered.RemoveAll(s => s.Account == account && s.Sequence <= position);
        }

        private void Cleanup(string account, History history)
        {
            if (history.Applied != 0) return;
            lock (recoveryGate)
            {
                foreach (string path in history.Journals) File.Delete(path);
                history.Journals.Clear();
                long committedThrough;
                if (!history.Current.AppliedOperations.TryGetValue(writer, out committedThrough)) return;
                foreach (var file in segments.Where(p => p.Value.Account == account &&
                    p.Value.Sequence <= committedThrough).ToArray())
                {
                    File.Delete(file.Key);
                    segments.Remove(file.Key);
                }
            }
        }

        private void Process(string account, History history, bool flush)
        {
            if (history.Current != null && history.Waiting.Count == 0 &&
                !dirty.ContainsKey(account) && !history.Current.HasCorrections()) return;
            string folder = AccountFolder(account);
            if (!history.JournalRead) Restore(folder, account, history);
            if (history.Current == null)
            {
                // A crash can precede creation of the first journal. Resolve
                // a verified replacement pair before choosing the latest month.
                RecoverReplacements(folder, account);
                history.Current = Load(folder, account);
                // Bound the stored positions to writers that still have inputs.
                var positions = history.Current.AppliedOperations;
                foreach (string id in positions.Keys.Where(id => !history.Waiting.Any(s => s.Writer == id)).ToArray())
                    positions.Remove(id);
            }

            // Complete a partial commit before advancing this account to a new
            // month. Other accounts are processed independently by Drain.
            Book book = history.Current;
            Book failed;
            if (dirty.TryGetValue(account, out failed) || book.HasCorrections())
                Commit(folder, history, failed == book);
            while (history.Applied < history.Waiting.Count)
            {
                Sample sample = history.Waiting[history.Applied];
                // The most recent unchanged sample can be coalesced for a
                // few minutes. Seal it before Append reuses the book for a
                // new month, or a delayed RPC could overwrite that last level.
                if (history.Applied > 0 && !sample.Interrupt && !String.IsNullOrEmpty(book.Month) &&
                    String.CompareOrdinal(SampledAt(sample).ToString("yyyy-MM", Invariant), book.Month) > 0)
                    Commit(folder, history);
                long through;
                bool replay = book.AppliedOperations.TryGetValue(sample.Writer, out through) && sample.Sequence <= through;
                bool changed = false;
                if (!replay)
                {
                    if (sample.LegacyAfter <= 0 || sample.LegacyAfter >= book.LastSample)
                        changed = Append(book, sample);
                    book.AppliedOperations[sample.Writer] = sample.Sequence;
                }
                history.Applied++;
                if (changed) Commit(folder, history);
            }
            if ((flush || history.Journals.Count != 0) && history.Applied > 0) Commit(folder, history);
        }

        private void Commit(string folder, History history, bool writeCurrent = true)
        {
            Book book = history.Current;
            if (writeCurrent && !String.IsNullOrEmpty(book.Month)) Save(folder, book);
            if (book.HasCorrections())
            {
                // The new month now holds the evidence without the dedup marker.
                // A crash at any subsequent write can safely replay the correction.
                RecoverReplacements(folder, book.Account);
                if (book.PendingRedemptions.Count > 0) CorrectRedemptions(folder, book);
                if (book.PendingPeaks.Count > 0) CorrectPreviousPeaks(folder, book);
                Save(folder, book);
            }
            long through;
            if (book.AppliedOperations.TryGetValue(writer, out through)) Covered(book.Account, through);
            history.Waiting.RemoveRange(0, history.Applied);
            history.Applied = 0;
        }


        // A process can exit between the Windows replacement renames. In the
        // observed failure the committed file survived as *.json~RFxxxx.TMP,
        // beside our uncommitted *.json.<guid>.tmp. A lone temp is not evidence.
        private static IEnumerable<string> Predecessors(string folder, string month)
        {
            return Directory.GetFiles(folder, month + ".json~RF*.TMP")
                .Where(p => Regex.IsMatch(Path.GetFileName(p), @"\A[0-9]{4}-[0-9]{2}\.json~RF[0-9a-fA-F]{1,8}\.TMP\z"));
        }

        private void RecoverReplacements(string folder, string account)
        {
            var groups = Predecessors(folder, "????-??").GroupBy(p => Path.GetFileName(p).Substring(0, 7));
            foreach (var group in groups)
            {
                string name = group.Key + ".json";
                string target = Path.Combine(folder, name);
                if (File.Exists(target)) continue;
                Book prior = ReadPredecessor(folder, account, group.Key, group.ToArray());
                // Restore only the verified predecessor. Never replace an existing
                // destination or remove either remnant. Replay supplies the tail.
                Write(target, json.Serialize(prior), false);
            }
        }

        // A read-only upgrade and the writer must agree on which file was
        // committed. The reader never promotes a staging file or writes to disk.
        private Book ReadPredecessor(string folder, string account, string month, string[] priorFiles)
        {
            string name = month + ".json";
            var staged = Directory.GetFiles(folder, name + ".*.tmp")
                .Where(p => Regex.IsMatch(Path.GetFileName(p).Substring(name.Length), @"\A\.[0-9a-fA-F]{32}\.tmp\z"))
                .ToArray();
            if (priorFiles.Length != 1 || staged.Length != 1)
                throw new InvalidDataException("Ambiguous interrupted quota history replacement.");
            Book prior = ReadMonth(priorFiles[0], account, month);
            Book next = ReadMonth(staged[0], account, month);
            if (prior.LastSample <= 0 || next.LastSample < prior.LastSample)
                throw new InvalidDataException("Invalid quota history replacement order.");
            return prior;
        }

        private Book Load(string folder, string account)
        {
            string latest = Directory.GetFiles(folder, "????-??.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => Regex.IsMatch(name, @"^[0-9]{4}-[0-9]{2}$"))
                .OrderByDescending(name => name, StringComparer.Ordinal).FirstOrDefault();
            if (latest == null) return new Book { Account = account, Month = "" };
            return ReadMonth(Path.Combine(folder, latest + ".json"), account, latest);
        }

        private Book ReadMonth(string path, string account, string latest)
        {
            CheckPath(path);
            Dictionary<string, object> fields;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                // The writer limits characters. Apply the corresponding UTF-8
                // byte bound before allocation, including on upgrade reads.
                if (file.Length > Utf8.GetMaxByteCount(JsonLimit)) throw new InvalidDataException("Quota history too large.");
                using (var text = new StreamReader(file, Utf8))
                    fields = json.Deserialize<Dictionary<string, object>>(text.ReadToEnd());
            }
            if (fields == null || !fields.ContainsKey("Schema") || !fields.ContainsKey("Days") ||
                !fields.ContainsKey("Events") || !fields.ContainsKey("Windows") || !fields.ContainsKey("CreditStates"))
                throw new InvalidDataException("Incomplete quota history.");
            Book book = json.ConvertToType<Book>(fields);
            if (book == null || book.Schema != 1 || book.Account != account || book.Month != latest ||
                book.Days == null || book.Events == null || book.Windows == null || book.CreditStates == null ||
                book.Gaps == null || book.RedemptionTimes == null || book.PendingRedemptions == null ||
                book.PendingPeaks == null || book.PendingPeaks.Any(p => p == null || p.Change == null) ||
                book.AppliedOperations == null || book.AppliedOperations.Values.Any(p => p <= 0) ||
                book.Days.Values.Any(d => d == null || d.ByWindowMinutes == null || d.ByWindowMinutes.ContainsValue(null)) ||
                book.Windows.ContainsValue(null) || book.Gaps.Contains(null) || book.Events.Contains(null))
                throw new InvalidDataException("Invalid quota history.");
            return book;
        }

        // A fresh confirmation invalidates balances, measurements and
        // notifications. The same account's journal can still prove that
        // an exact clock was already closed. Never return a prior balance.
        internal static QuotaPeriodGuard.Anchor[] ClosedBeforeBinding(string root, string identity, long confirmed)
        {
            var clocks = new List<QuotaPeriodGuard.Anchor>();
            if (String.IsNullOrEmpty(identity) || confirmed <= 0) return clocks.ToArray();
            var reader = new QuotaLedger(root);
            string account = Key(identity), folder = Path.Combine(reader.directory, account);
            try
            {
                CheckPath(reader.directory);
                CheckPath(folder);
                if (!Directory.Exists(folder)) return clocks.ToArray();
                Book book = reader.Load(folder, account);
                if (String.IsNullOrEmpty(book.Plan)) return clocks.ToArray();
                foreach (var pair in book.Windows)
                {
                    WindowState last = pair.Value;
                    double minutes;
                    if (!Double.TryParse(pair.Key, System.Globalization.NumberStyles.Float, Invariant, out minutes) ||
                        !(minutes > 0 && minutes <= 525600) || last.RefilledAt <= 0 ||
                        last.SeenAt < last.RefilledAt || last.SeenAt > confirmed / 1000 ||
                        (last.SeenAtMs != 0 && (last.SeenAtMs / 1000 != last.SeenAt || last.SeenAtMs > confirmed)) ||
                        last.ResetAt <= confirmed / 1000 || last.ResetAt > last.SeenAt + minutes * 60 +
                            QuotaWindow.WindowDeadlineTolerance(minutes)) continue;
                    RecoverRetiredClock(book, pair.Key, last);
                    if (last.RetiredDeadline <= confirmed / 1000 || last.RetiredDeadline >= last.ResetAt) continue;
                    clocks.Add(new QuotaPeriodGuard.Anchor { Minutes = minutes, Deadline = last.ResetAt,
                        RetiredDeadline = last.RetiredDeadline, PriorPlan = book.Plan });
                }
            }
            catch (Exception ex)
            {
                if (!UnreadableHistory(ex)) throw;
                if (ex is IOException && !(ex is FileNotFoundException || ex is DirectoryNotFoundException))
                    return QuotaPeriodGuard.BindingBusy;
                clocks.Clear();
            }
            return clocks.ToArray();
        }

        private static bool UnreadableHistory(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is InvalidOperationException || ex is FormatException || ex is OverflowException ||
                ex is InvalidCastException || ex is InvalidDataException || ex is System.Security.SecurityException;
        }

        // Before activity snapshots included period anchors, only the
        // monthly journal remembered the preceding clock. Recover evidence
        // only for the exact binding, tier and clock. While I/O is deferred
        // the guard checks both published endpoints just before use.
        internal static QuotaPeriodGuard.Anchor[] LegacyPeriods(string root, string identity, string plan,
            WindowInfo shortWindow, long shortAt, WindowInfo longWindow, long longAt, bool deferred = false)
        {
            var result = new List<QuotaPeriodGuard.Anchor>();
            if (String.IsNullOrEmpty(identity) || String.IsNullOrEmpty(plan)) return result.ToArray();
            plan = PlanNames.Store(plan);
            var reader = new QuotaLedger(root);
            string account = Key(identity), folder = Path.Combine(reader.directory, account);
            var months = new Dictionary<string, Book>();
            foreach (bool useLong in new[] { false, true })
            {
                WindowInfo value = useLong ? longWindow : shortWindow;
                long ticks = useLong ? longAt : shortAt;
                if (value == null || ticks <= 0 || ticks > DateTime.MaxValue.Ticks || value.resetsAt <= 0) continue;
                var sampled = new DateTimeOffset(ticks, TimeSpan.Zero);
                string month = sampled.ToLocalTime().ToString("yyyy-MM", Invariant);
                try
                {
                    Book book;
                    if (!months.TryGetValue(month, out book))
                    {
                        CheckPath(reader.directory);
                        CheckPath(folder);
                        string path = Path.Combine(folder, month + ".json");
                        if (File.Exists(path)) book = reader.ReadMonth(path, account, month);
                        else
                        {
                            var priorFiles = Predecessors(folder, month).ToArray();
                            if (priorFiles.Length != 0) book = reader.ReadPredecessor(folder, account, month, priorFiles);
                            else if (File.Exists(path)) book = reader.ReadMonth(path, account, month);
                            else continue;
                        }
                        months[month] = book;
                    }
                    WindowState last;
                    string minutes = value.windowMins.ToString("R", Invariant);
                    // The worker can open the old generic journal after the
                    // activity file advanced, or the already-migrated journal
                    // while its reader still remembers the old name. Require
                    // matching per-clock proof before either can be used.
                    string requiredPro = null;
                    if (book.Plan != plan)
                    {
                        if (!deferred) continue;
                        string generic = PlanNames.Store("pro");
                        requiredPro = book.Plan == generic ? plan : plan == generic ? book.Plan : null;
                        if (!PlanNames.IsSpecificPro(requiredPro)) continue;
                    }
                    if (!book.Windows.TryGetValue(minutes, out last) || last.RefilledAt <= 0 ||
                        last.RefilledAt > last.SeenAt || last.SeenAt > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
                        last.SeenAtMs < 0 || (last.SeenAtMs > 0 && last.SeenAtMs / 1000 != last.SeenAt) ||
                        last.ResetAt <= 0 || (!deferred && last.ResetAt != value.resetsAt)) continue;
                    // An asynchronous read may predate a correction. Its clock
                    // must match the verified interval in Anchor.Confirms.
                    bool secondsOnly = last.SeenAtMs == 0;
                    long seen = secondsOnly ? last.SeenAt * 1000 : last.SeenAtMs;
                    if (!deferred && (last.Used != value.used || (secondsOnly ?
                        last.SeenAt != sampled.ToUnixTimeSeconds() : seen != sampled.ToUnixTimeMilliseconds()))) continue;
                    var a = new QuotaPeriodGuard.Anchor {
                        RequiredPro = requiredPro,
                        At = deferred ? seen : sampled.ToUnixTimeMilliseconds(), SecondsOnly = secondsOnly,
                        Minutes = value.windowMins, Deadline = last.ResetAt,
                        Used = last.Used, Peak = last.Peak, OpenedEmpty = last.Used == 0, RefilledAt = last.RefilledAt
                    };
                    RecoverRetiredClock(book, minutes, last);
                    a.Retire(last.RetiredDeadline, last.RetiredSeenAt, last.RetiredPeak);
                    a.RetiredWithCredit = last.RetiredWithCredit;
                    a.ClockSeparated = last.ClockSeparated;
                    result.Add(a);
                }
                catch (DirectoryNotFoundException) { }
                catch (FileNotFoundException) { }
                catch (Exception ex)
                {
                    if (!UnreadableHistory(ex)) throw;
                    // Missing evidence and an unavailable file require different
                    // treatment. Retry only this duration on the next good read.
                    result.Add(new QuotaPeriodGuard.Anchor { Minutes = value.windowMins, NeedsHistory = true });
                }
            }
            return result.ToArray();
        }

        private static void RecoverRetiredClock(Book book, string minutes, WindowState last)
        {
            if (last.RetiredDeadline > 0 || last.RefilledAt <= 0) return;
            Gap prior = book.Gaps.LastOrDefault(g => g.Plan == book.Plan && g.WindowMinutes == minutes &&
                (g.Kind == "refill" || g.Kind == "rollover") && g.PreviousDeadline > 0 &&
                g.From < last.RefilledAt && g.To >= last.RefilledAt && g.To <= last.SeenAt);
            if (prior == null) return;
            last.Retire(prior.PreviousDeadline, prior.From, prior.BeforeUsed);
            last.RetiredWithCredit = prior.RedemptionObserved;
            last.ObserveClock(prior.Deadline, Double.Parse(minutes, Invariant));
        }

        private static void ChangeLedgerPlan(Book book, Sample sample)
        {
            // Generic Pro and verified Pro200 can have the same storage
            // name. Persist the controller's baseline decision in the sample
            // so recovery after a failed write makes the same choice.
            if (!sample.ProDetail || book.Plan != PlanNames.Store("pro") || !PlanNames.IsSpecificPro(sample.Plan))
            {
                if (sample.RebasePlan || book.Plan != sample.Plan) book.Windows.Clear();
                return;
            }
            // An older journal stored generic Pro under its display default.
            // Carry only clocks confirmed again by the same account. Leave
            // the historic plan names and unrelated periods untouched.
            foreach (string minutes in book.Windows.Keys.ToArray())
            {
                var last = book.Windows[minutes];
                if (sample.Windows.Any(w => !w.HistoryOnly && w.resetsAt > 0 && w.resetsAt == last.ResetAt &&
                    w.windowMins.ToString("R", Invariant) == minutes)) RecoverRetiredClock(book, minutes, last);
                else book.Windows.Remove(minutes);
            }
        }

        private void Save(string folder, Book book)
        {
            dirty[book.Account] = book;
            Write(Path.Combine(folder, book.Month + ".json"), json.Serialize(book));
            dirty.Remove(book.Account);
        }

        private static void Write(string path, string text, bool replace = true)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, Utf8);
                if (replace && File.Exists(path))
                {
                    CheckPath(path);
                    File.Replace(temp, path, null);
                }
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static DateTimeOffset SampledAt(Sample sample)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(sample.At).ToOffset(TimeSpan.FromMinutes(sample.OffsetMinutes));
        }

        private static Reading[] ResolveClocks(Book book, Reading[] windows)
        {
            if (windows.Length < 2) return windows;
            var result = windows;
            for (int i = 0; i < result.Length; i++)
            {
                var w = result[i];
                WindowState prior;
                if (w.PeriodChecked || w.HistoryOnly ||
                    !book.Windows.TryGetValue(w.windowMins.ToString("R", Invariant), out prior) ||
                    !prior.OlderThanActive(prior.ResetAt, w)) continue;
                int other = Array.FindIndex(result, r => r.HistoryOnly && !r.PeriodChecked &&
                    r.windowMins == w.windowMins && !prior.OlderThanActive(prior.ResetAt, r));
                if (other < 0) continue;
                // Input can concurrently be written for recovery.
                if (result == windows) result = (Reading[])windows.Clone();
                result[i] = w.WithRole(true);
                result[other] = result[other].WithRole(false);
            }
            return result;
        }

        private static bool Append(Book book, Sample sample)
        {
            if (sample.Interrupt)
            {
                bool newlyInterrupted = book.Windows.Values.Any(w => !w.Interrupted);
                foreach (WindowState prior in book.Windows.Values) prior.Interrupted = true;
                return newlyInterrupted;
            }
            var sampled = SampledAt(sample);
            string date = sampled.ToString("yyyy-MM-dd", Invariant), month = date.Substring(0, 7);
            long now = sample.At;
            Reading[] windows = book.Plan == sample.Plan ? ResolveClocks(book, sample.Windows) : sample.Windows;
            bool pastMonth = String.CompareOrdinal(month, book.Month) < 0;
            if (pastMonth || now <= book.LastSample)
            {
                // A later week-only response cannot supersede an in-flight short
                // window. Do not rewind the account, credits, plan or other clocks.
                Day existing;
                if (book.Plan != sample.Plan || now > book.LastSample) return false;
                if (pastMonth || !book.Days.TryGetValue(date, out existing))
                    existing = new Day { Slot = sample.Slot, Plan = sample.Plan };
                else if (existing.Plan != sample.Plan) return false;
                bool merged = false;
                foreach (Reading reading in windows)
                {
                    WindowState last;
                    string minutes = reading.windowMins.ToString("R", Invariant);
                    if (!book.Windows.TryGetValue(minutes, out last)) continue;
                    if (last.OlderThanActive(last.ResetAt, reading))
                        merged |= RecordLatePeak(book, existing, minutes, sampled, reading, last, true);
                    else if (now < (last.SeenAtMs > 0 ? last.SeenAtMs : last.SeenAt * 1000))
                        merged |= RecordPreviousObservation(book, existing, minutes, sampled, reading, last);
                    else if (!pastMonth && !reading.HistoryOnly && now > (last.SeenAtMs > 0 ? last.SeenAtMs : last.SeenAt * 1000))
                        merged |= RecordWindow(book, existing, date, sampled, reading);
                }
                if (merged && !pastMonth && existing.ByWindowMinutes.Count > 0) book.Days[date] = existing;
                return merged;
            }
            ChangeLedgerPlan(book, sample);
            if (month != book.Month)
            {
                book.Month = month;
                book.Events.Clear();
                book.Gaps.Clear();
                book.Days.Clear();
                book.Timeline = null;
            }
            Day day;
            bool changed = !book.Days.TryGetValue(date, out day);
            if (changed) book.Days[date] = day = new Day();
            if (day.Slot != sample.Slot || day.Plan != sample.Plan) changed = true;
            day.Slot = sample.Slot;
            day.Plan = sample.Plan;
            book.Plan = sample.Plan;
            foreach (var pair in book.Windows)
            {
                if (sample.Windows.Any(w => w.windowMins.ToString("R", Invariant) == pair.Key)) continue;
                if (!pair.Value.Interrupted) changed = pair.Value.Interrupted = true;
            }
            int before = book.Events.Count;
            ResetCreditsInfo credits = sample.Credits;
            if (credits != null && credits.hasDetails && credits.credits != null)
                foreach (var c in credits.credits)
                    if (c != null && c.usedAt > 0 && c.usedAt <= now / 1000 &&
                        (c.status == "used" || c.status == "consumed" || c.status == "redeemed") &&
                        !book.RedemptionTimes.Contains((long)c.usedAt) && !book.PendingRedemptions.Contains((long)c.usedAt))
                    {
                        long at = (long)c.usedAt;
                        InvalidateEstimates(book, at);
                        if (String.CompareOrdinal(FirstMonth(at), month) < 0) book.PendingRedemptions.Add(at);
                        else book.RedemptionTimes.Add(at);
                        changed = true;
                    }
            // Close the outgoing clock before processing its final late evidence.
            foreach (Reading window in windows)
                if (!window.HistoryOnly) changed |= RecordWindow(book, day, date, sampled, window);
            foreach (Reading window in windows)
                if (window.HistoryOnly) changed |= RecordWindow(book, day, date, sampled, window);
            if (credits != null && credits.availableCount >= 0) RecordCredits(book, sample.Slot, sampled, credits);
            changed |= now / 300000 != book.LastSample / 300000;
            book.LastSample = now;
            return changed || before != book.Events.Count;
        }


        private static Entry Add(Book book, string slot, DateTimeOffset sampled, string kind, long when, string source)
        {
            var e = new Entry { Kind = kind, Slot = slot, ObservedAt = sampled.ToString("o", Invariant),
                TimeSource = when > 0 ? source : "observed" };
            if (when > 0 && when <= sampled.ToUnixTimeSeconds())
                e.At = DateTimeOffset.FromUnixTimeSeconds(when).ToLocalTime().ToString("o", Invariant);
            else e.TimeSource = "observed";
            book.Events.Add(e);
            return e;
        }

        // A redemption may have occurred in the preceding local month.
        private static string FirstMonth(long at)
        {
            return DateTimeOffset.FromUnixTimeSeconds(at).AddHours(-14).ToString("yyyy-MM", Invariant);
        }

        // Commit the correction together with the current high-water mark
        // before touching an older file. The matching interval is the receipt
        // if shutdown happens after replacement but before clearing the outbox.
        private void CorrectPreviousPeaks(string folder, Book current)
        {
            var unassigned = new List<Gap>();
            foreach (PendingPeak patch in current.PendingPeaks)
            {
                Gap change = patch.Change;
                var sampled = DateTimeOffset.FromUnixTimeMilliseconds(patch.ObservedMs)
                    .ToOffset(TimeSpan.FromMinutes(patch.OffsetMinutes));
                string date = sampled.ToString("yyyy-MM-dd", Invariant), month = date.Substring(0, 7);
                if (String.CompareOrdinal(month, current.Month) >= 0 || change.Kind != "change" ||
                    change.To != sampled.ToUnixTimeSeconds() || change.From >= change.To ||
                    change.AfterUsed > 100 || !(change.CountedPoints > 0) ||
                    change.CountedPoints != Math.Round(change.AfterUsed - change.BeforeUsed, 6))
                    throw new InvalidDataException("Invalid previous quota peak.");
                Book past;
                try { past = ReadMonth(Path.Combine(folder, month + ".json"), current.Account, month); }
                catch (FileNotFoundException)
                {
                    // The user may have removed the archive. Keep the evidence
                    // without attributing it to a different day or creating a file.
                    unassigned.Add(change);
                    continue;
                }
                if (past.Gaps.Any(g => g.Kind == "change" && g.WindowMinutes == change.WindowMinutes &&
                    g.Deadline == change.Deadline && g.To == change.To && g.AfterUsed == change.AfterUsed &&
                    g.BeforeUsed == change.BeforeUsed && g.Plan == change.Plan)) continue;
                Day day;
                WindowState state;
                if (!past.Days.TryGetValue(date, out day))
                    past.Days[date] = day = new Day { Slot = change.Slot, Plan = change.Plan };
                if (day.Plan != change.Plan || past.Plan != change.Plan ||
                    !past.Windows.TryGetValue(change.WindowMinutes, out state))
                {
                    unassigned.Add(change);
                    continue;
                }
                Usage usage = CreditPeak(past, day, change, sampled, change.AfterUsed);
                if (state.ResetAt == change.Deadline)
                {
                    if (state.Peak < change.AfterUsed) state.PeakAt = change.To;
                    state.Peak = Math.Max(state.Peak, change.AfterUsed);
                    if (state.SeenAt < change.To)
                    {
                        state.Used = usage.LastUsed = change.AfterUsed;
                        state.SeenAt = change.To;
                        state.SeenAtMs = patch.ObservedMs;
                        state.Day = date;
                        state.OffsetMinutes = patch.OffsetMinutes;
                        state.TrendStart = 0;
                    }
                }
                past.LastSample = Math.Max(past.LastSample, patch.ObservedMs);
                Save(folder, past);
            }
            // A later archive may be temporarily locked. Preserve every
            // retryable input until all of the archive writes have finished.
            foreach (Gap change in unassigned)
            {
                change.Kind = "unassigned";
                change.CountedPoints = 0;
                current.Gaps.Add(change);
            }
            current.PendingPeaks.Clear();
        }

        private static Usage CreditPeak(Book book, Day day, Gap change, DateTimeOffset sampled, double activeUsed)
        {
            Usage usage;
            if (!day.ByWindowMinutes.TryGetValue(change.WindowMinutes, out usage))
                day.ByWindowMinutes[change.WindowMinutes] = usage = new Usage { FirstUsed = activeUsed, LastUsed = activeUsed };
            usage.ConsumedPoints = Math.Round(usage.ConsumedPoints + change.CountedPoints, 6);
            if (DateTimeOffset.FromUnixTimeSeconds(change.From).ToOffset(sampled.Offset).Date != sampled.Date)
                usage.AcrossMidnightPoints = Math.Round(usage.AcrossMidnightPoints + change.CountedPoints, 6);
            book.Gaps.Add(change);
            return usage;
        }

        private void CorrectRedemptions(string folder, Book current)
        {
            string first = FirstMonth(current.PendingRedemptions.Min());
            foreach (string path in Directory.GetFiles(folder, "????-??.json"))
            {
                string month = Path.GetFileNameWithoutExtension(path);
                if (!Regex.IsMatch(month, @"^[0-9]{4}-[0-9]{2}$") ||
                    String.CompareOrdinal(month, first) < 0 || String.CompareOrdinal(month, current.Month) >= 0) continue;
                Book past = ReadMonth(path, current.Account, month);
                bool changed = false;
                foreach (long at in current.PendingRedemptions) changed |= InvalidateEstimates(past, at);
                if (changed) Save(folder, past);
            }
            current.RedemptionTimes.AddRange(current.PendingRedemptions);
            current.PendingRedemptions.Clear();
        }


        private static bool InvalidateEstimates(Book book, long at)
        {
            bool changed = false;
            foreach (var g in book.Gaps)
                if (g.From < at && at <= g.To && !g.RedemptionObserved)
                {
                    g.RedemptionObserved = true;
                    g.BasisPoints = g.TailEstimate = null;
                    g.BasisSeconds = g.UnobservedSeconds = null;
                    changed = true;
                }
            return changed;
        }

        private static void RecordGap(Book book, Day day, string minutes, long now, WindowState prior,
            WindowInfo window, bool reset, bool elapsed, long start, double delta)
        {
            if (prior.SeenAt <= 0 || now <= prior.SeenAt || (!reset && delta <= 0)) return;
            bool interrupted = prior.Interrupted || now - prior.SeenAt > QuotaActivity.MaxSampleSeconds;
            if (!interrupted && !reset) return;
            long deadline = (long)window.resetsAt;
            var gap = new Gap {
                Slot = day.Slot, Plan = day.Plan, WindowMinutes = minutes,
                From = prior.SeenAt, To = now, PreviousDeadline = prior.ResetAt, Deadline = deadline,
                BeforeUsed = reset ? prior.Peak : prior.Used, AfterUsed = window.used, CountedPoints = Math.Round(delta, 6),
                Kind = reset ? (elapsed ? "rollover" : "refill") : "change",
                RedemptionObserved = book.RedemptionTimes.Concat(book.PendingRedemptions)
                    .Any(at => at > prior.SeenAt && at <= now)
            };
            book.Gaps.Add(gap);
            if (!reset) return;
            gap.TailLimit = Math.Round(Math.Max(0, 100 - prior.Peak), 6);
            if (!elapsed || gap.RedemptionObserved || deadline <= prior.ResetAt || start > now ||
                start < prior.ResetAt - QuotaWindow.WindowDeadlineTolerance(window.windowMins)) return;
            // A rolling quota can remain idle before the next window starts. No
            // number of intermediate resets or complete cycles is assumed here.
            gap.UnobservedSeconds = Math.Max(0L, start - prior.ResetAt);
            if (!interrupted || prior.TrendStart <= 0 || prior.Increases < 2 || prior.Used != prior.Peak ||
                (window.windowMins != QuotaWindow.FiveHourMinutes && window.windowMins != QuotaWindow.WeeklyMinutes)) return;
            long span = prior.SeenAt - prior.TrendStart, tail = prior.ResetAt - prior.SeenAt;
            double points = prior.Used - prior.TrendBase;
            if (span < (window.windowMins == QuotaWindow.FiveHourMinutes ? 1800 : 21600) ||
                span + tail > window.windowMins * 60 + QuotaWindow.WeeklyResetToleranceSeconds ||
                tail > span || !(points >= 1 && points <= 100)) return;
            // Only extrapolate the unseen end of the OLD cycle. Even a capped
            // estimate is not confirmation of exhaustion and cannot drive alerts.
            gap.BasisSeconds = span;
            gap.BasisPoints = Math.Round(points, 6);
            gap.TailEstimate = Math.Round(Math.Min(gap.TailLimit.Value, points * tail / span), 6);
        }

        private static bool StartsToday(long start, DateTimeOffset sampled, WindowState prior)
        {
            // Convert the instant itself: on a clock-change day the offset now
            // need not be the one in effect when the window opened.
            var instant = DateTimeOffset.FromUnixTimeSeconds(start);
            if (TimeZoneInfo.Local.GetUtcOffset(sampled) == sampled.Offset &&
                (!prior.OffsetMinutes.HasValue || TimeZoneInfo.Local.GetUtcOffset(
                    DateTimeOffset.FromUnixTimeSeconds(prior.SeenAt)).TotalMinutes == prior.OffsetMinutes.Value))
                return instant.ToLocalTime().Date == sampled.Date;
            // Replayed samples can carry another zone's offsets without its ID.
            // When they straddle midnight, use the previous offset at the boundary.
            TimeSpan offset = prior.OffsetMinutes.HasValue ? TimeSpan.FromMinutes(prior.OffsetMinutes.Value) : sampled.Offset;
            return instant.ToOffset(offset).Date >= sampled.Date;
        }

        private static void PostPeak(Book book, Day day, Gap change, DateTimeOffset sampled, double level, bool last)
        {
            if (sampled.ToString("yyyy-MM", Invariant) != book.Month)
                book.PendingPeaks.Add(new PendingPeak { Change = change, OffsetMinutes = (int)sampled.Offset.TotalMinutes,
                    ObservedMs = sampled.ToUnixTimeMilliseconds() });
            else
            {
                var usage = CreditPeak(book, day, change, sampled, level);
                if (last) usage.LastUsed = change.AfterUsed;
            }
        }

        private static bool RecordPreviousObservation(Book book, Day day, string minutes, DateTimeOffset sampled,
            Reading window, WindowState active)
        {
            // A repeated reading can overtake a higher observation of the
            // same period. Only raise the peak. Never rewind a live value.
            long at = sampled.ToUnixTimeSeconds();
            double delta = Math.Round(window.used - active.Peak, 6);
            if (delta <= 0 || window.resetsAt <= 0 || active.PeakAt <= 0 || at <= active.PeakAt ||
                active.ResetAt != (long)window.resetsAt || at <= active.RefilledAt ||
                (active.RetiredDeadline == active.ResetAt && window.used >= active.RetiredPeak)) return false;
            var change = new Gap { Kind = "change", WindowMinutes = minutes, Plan = day.Plan, Slot = day.Slot,
                From = active.PeakAt, To = at, PreviousDeadline = active.ResetAt, Deadline = active.ResetAt,
                BeforeUsed = active.Peak, AfterUsed = window.used, CountedPoints = delta };
            PostPeak(book, day, change, sampled, window.used, false);
            active.Peak = window.used;
            active.PeakAt = at;
            active.TrendStart = 0;
            return true;
        }

        // A closed period can still report a higher peak until its old clock
        // expires. Keep that small amount of evidence across a month boundary.
        private static bool RecordLatePeak(Book book, Day day, string minutes, DateTimeOffset sampled,
            Reading window, WindowState active, bool reordered = false)
        {
            double tolerance = QuotaWindow.WindowDeadlineTolerance(window.windowMins);
            long cutoff = (long)window.resetsAt;
            var closed = book.Gaps.Where(g => g.WindowMinutes == minutes && g.Plan == day.Plan &&
                ((g.Kind == "refill" && g.To < g.PreviousDeadline) ||
                 (reordered && g.Kind == "rollover" && sampled.ToUnixTimeSeconds() < g.PreviousDeadline)) &&
                g.PreviousDeadline > 0 && g.Deadline > g.PreviousDeadline + (g.RedemptionObserved ? 0 : tolerance) &&
                g.BeforeUsed > 0 && Math.Abs(g.PreviousDeadline - cutoff) <= tolerance)
                .OrderBy(g => Math.Abs(g.PreviousDeadline - cutoff)).FirstOrDefault();
            long from = active.RetiredSeenAt, clock = active.RetiredDeadline, end = active.RefilledAt;
            double peak = active.RetiredPeak;
            bool latest = from > 0 && clock > 0 && Math.Abs(clock - cutoff) <= tolerance;
            // Several independent redemptions may share the tolerance band.
            // An exact older clock takes precedence over a nearby later one.
            ClosedPeriod earlier = null;
            if (active.Earlier != null)
                foreach (var p in active.Earlier)
                    if (p != null && Math.Abs(p.Deadline - cutoff) <= tolerance &&
                        (!latest || Math.Abs(p.Deadline - cutoff) < Math.Abs(clock - cutoff)) &&
                        (earlier == null || Math.Abs(p.Deadline - cutoff) < Math.Abs(earlier.Deadline - cutoff)))
                        earlier = p;
            if (earlier != null) latest = false;
            if (!latest)
            {
                if (earlier != null)
                {
                    from = earlier.SeenAt;
                    clock = earlier.Deadline;
                    peak = earlier.Peak;
                    end = earlier.ClosedAt;
                }
                else
                {
                    if (closed == null) return false;
                    from = closed.From;
                    clock = closed.PreviousDeadline;
                    peak = closed.BeforeUsed;
                    end = closed.To;
                    // Legacy BeforeUsed was the last level, not necessarily
                    // the peak. Inspect both sides of the refill for points
                    // already charged to that clock.
                    foreach (Gap g in book.Gaps)
                    {
                        if (g.Kind != "change" || g.WindowMinutes != minutes || g.Plan != day.Plan ||
                            Math.Abs(g.Deadline - clock) > tolerance) continue;
                        peak = Math.Max(peak, Math.Max(g.BeforeUsed, g.AfterUsed));
                        from = Math.Max(from, g.To);
                    }
                }
            }
            long at = sampled.ToUnixTimeSeconds();
            // The outgoing server can still publish its last increment
            // after the new clock is visible. The clock and peak identify it.
            long first = latest ? active.RetiredPeakAt : earlier != null ? earlier.PeakAt : 0;
            if (reordered && at <= from && (first <= 0 || at <= first)) return false;
            // A repetition of the same peak can finish ahead of the
            // missing RPC. Require the peak to have existed before it.
            long baseline = at <= from && first > 0 ? first : from;
            if (at < baseline) return false;
            double delta = Math.Round(window.used - peak, 6);
            if (delta <= 0) return false;
            var change = new Gap { Kind = "change", WindowMinutes = minutes, Plan = day.Plan, Slot = day.Slot,
                From = baseline, To = at, PreviousDeadline = clock, Deadline = clock,
                BeforeUsed = peak, AfterUsed = window.used, CountedPoints = delta };
            PostPeak(book, day, change, sampled, reordered ? window.used : active.Used,
                reordered && at > from && DateTimeOffset.FromUnixTimeSeconds(end).ToOffset(sampled.Offset).Date > sampled.Date);
            if (closed != null && closed.PreviousDeadline == clock)
            {
                closed.TailLimit = Math.Round(100 - window.used, 6);
                closed.TailEstimate = closed.BasisPoints = null;
                closed.BasisSeconds = null;
            }
            if (earlier != null)
            {
                earlier.Peak = window.used;
                earlier.PeakAt = at;
                earlier.SeenAt = Math.Max(at, from);
            }
            if (latest)
            {
                active.RetiredPeak = window.used;
                active.RetiredPeakAt = at;
                active.RetiredSeenAt = Math.Max(at, from);
            }
            return true;
        }

        private static bool RecordWindow(Book book, Day day, string date, DateTimeOffset sampled, Reading window)
        {
            string minutes = window.windowMins.ToString("R", Invariant);
            long now = sampled.ToUnixTimeSeconds(), deadline = (long)window.resetsAt;
            double used = window.used;
            WindowState prior;
            bool known = book.Windows.TryGetValue(minutes, out prior);
            if (known && prior.OlderThanActive(prior.ResetAt, window))
            {
                var pendingClock = prior.PendingEarlier;
                bool correctedClock = prior.ConfirmEarlier(prior.ResetAt, prior.SeenAt, prior.Used, window, now);
                if (!correctedClock || window.HistoryOnly)
                    return RecordLatePeak(book, day, minutes, sampled, window, prior) ||
                        prior.PendingEarlier != pendingClock;
            }
            if (window.HistoryOnly) return false;
            if (known) prior.PendingEarlier = null;
            // Losing a previously known cutoff leaves the cycle unverified.
            if (known && deadline <= 0 && prior.ResetAt > 0)
            {
                bool first = !prior.Interrupted;
                prior.Interrupted = true;
                return first;
            }
            bool redeemed = known && (book.RedemptionTimes.Exists(at => at > prior.SeenAt && at <= now) ||
                book.PendingRedemptions.Exists(at => at > prior.SeenAt && at <= now));
            if (known && !window.PeriodChecked && prior.AwaitEvidence(prior.Used, prior.ResetAt, window, now, redeemed))
                return true; // persist first evidence so a restart can confirm it
            if (known) prior.PendingFull = 0;
            Usage usage;
            if (!day.ByWindowMinutes.TryGetValue(minutes, out usage))
                day.ByWindowMinutes[minutes] = usage = new Usage { FirstUsed = used };
            usage.LastUsed = used;
            bool changed = !known || prior.Interrupted || prior.Day != date || prior.Used != used || (deadline > 0 && deadline != prior.ResetAt);
            if (!known) book.Windows[minutes] = prior = new WindowState { Peak = used, PeakAt = now };
            else
            {
                long start = deadline - (long)(window.windowMins * 60);
                // A confirmed positive-to-zero transition after new usage
                // cannot be the clock adjustment of the preceding refill.
                bool afterCredit = QuotaPeriodEvidence.CreditOpening(prior.ResetAt, prior.SeenAt, window, now, redeemed);
                bool corrected = !afterCredit && !(prior.Used > 0 && used == 0) && (window.ReplacedDeadline > 0 ||
                    (deadline != prior.ResetAt && prior.RefilledAt > 0 && Math.Abs(start - prior.RefilledAt) <= 60));
                bool advanced = afterCredit || (deadline > prior.ResetAt + QuotaWindow.WindowDeadlineTolerance(window.windowMins)
                    && prior.ResetAt > 0 && start > prior.SeenAt && start <= now);
                // A verified early start stays early even when the next poll was
                // after the old deadline. A zero balance alone gives no exact time.
                long confirmed = window.NewWindow && window.WindowStartedAt > prior.SeenAt &&
                    window.WindowStartedAt <= now ? (long)window.WindowStartedAt : 0;
                bool early = window.RecoveredEarly || (prior.ResetAt > 0 &&
                    (confirmed > 0 ? confirmed < prior.ResetAt : advanced && start < prior.ResetAt));
                bool elapsed = !early && prior.ResetAt > 0 && prior.ResetAt <= now && prior.SeenAt < prior.ResetAt &&
                    deadline > prior.ResetAt + QuotaWindow.WindowDeadlineTolerance(window.windowMins);
                bool reset = !corrected && (elapsed || (prior.Peak > 0 &&
                    (advanced || used == 0 || window.NewWindow || window.RecoveredEarly)));
                double delta = reset ? used : Math.Max(0, used - prior.Peak);
                RecordGap(book, day, minutes, now, prior, window, reset, elapsed, start, delta);
                if (reset)
                {
                    long when = elapsed ? prior.ResetAt : advanced ? start : 0;
                    if (early && confirmed > 0 && confirmed < now) when = confirmed;
                    early |= prior.ResetAt > 0 && (when > 0 ? when : now) < prior.ResetAt;
                    // A still-unused window can keep reporting "now + duration".
                    // Do not use that moving start as a time of early recovery.
                    Entry entry = Add(book, day.Slot, sampled, early ? "reset_early" : "reset",
                        early && used == 0 ? 0 : when,
                        elapsed ? "previous_deadline" : "inferred_window_start");
                    entry.WindowMinutes = minutes;
                    entry.BeforeUsed = prior.Used;
                    entry.AfterUsed = used;
                    usage.Resets++;
                    prior.ClosePeriod(now);
                    prior.RetiredWithCredit = redeemed;
                    prior.Peak = 0;
                    prior.RefilledAt = when > 0 ? when : now;
                    changed = true;
                }
                // Individually small clock shifts can add up during idle time.
                // An observed zero can anchor the rate in the active period
                // without counting a refill or backdating any consumption.
                bool idleShift = prior.Peak == 0 && start > prior.TrendStart && start <= now &&
                    (used == 0 || start - prior.TrendStart > QuotaWindow.WindowDeadlineTolerance(window.windowMins));
                if (reset || idleShift || used < prior.Used || (!corrected && deadline > 0 &&
                    Math.Abs(deadline - prior.ResetAt) > QuotaWindow.WindowDeadlineTolerance(window.windowMins)))
                    prior.TrendStart = 0;
                else if (delta > 0) prior.Increases++;
                usage.ConsumedPoints = Math.Round(usage.ConsumedPoints + delta, 6);
                if (prior.Day != date && !(reset && advanced && StartsToday(start, sampled, prior)))
                    usage.AcrossMidnightPoints = Math.Round(usage.AcrossMidnightPoints + delta, 6);
                if (used > prior.Peak) prior.PeakAt = now;
                prior.Peak = Math.Max(prior.Peak, used);
            }
            if (prior.TrendStart <= 0)
            {
                prior.TrendStart = now;
                prior.TrendBase = used;
                prior.Increases = 0;
            }
            prior.OpenedEmpty = used == 0 || (prior.OpenedEmpty &&
                deadline <= prior.ResetAt + QuotaWindow.WindowDeadlineTolerance(window.windowMins));
            prior.Interrupted = false;
            prior.Used = used;
            prior.Day = date;
            prior.SeenAt = now;
            prior.SeenAtMs = sampled.ToUnixTimeMilliseconds();
            prior.OffsetMinutes = (int)sampled.Offset.TotalMinutes;
            if (deadline > 0)
            {
                prior.ObserveClock(prior.ResetAt, window.windowMins);
                prior.ObserveClock(deadline, window.windowMins);
                prior.ResetAt = deadline;
            }
            return changed;
        }


        private static void RecordCredits(Book book, string slot, DateTimeOffset sampled, ResetCreditsInfo credits)
        {
            if (credits.availableCount != book.AvailableCredits)
            {
                Entry balance = Add(book, slot, sampled, "credit_balance", 0, null);
                balance.BeforeCount = book.AvailableCredits;
                balance.AfterCount = credits.availableCount;
                book.AvailableCredits = credits.availableCount;
            }
            if (!credits.hasDetails || credits.credits == null) return;
            foreach (ResetCreditItem item in credits.credits)
            {
                if (item == null || String.IsNullOrEmpty(item.id)) continue;
                string id = item.id; // Already hashed in the immutable input snapshot.
                string last;
                bool known = book.CreditStates.TryGetValue(id, out last);
                if (!known)
                {
                    Add(book, slot, sampled, "credit_granted", (long)item.grantedAt, "server").Credit = id;
                    book.CreditStates[id] = "seen";
                }
                if (known && last != "seen") continue;
                string kind;
                long at = 0;
                switch (item.status)
                {
                    case "used": case "consumed": case "redeemed": kind = "credit_used"; at = (long)item.usedAt; break;
                    case "expired": kind = "credit_expired"; at = (long)item.expiresAt; break;
                    case "revoked": kind = "credit_revoked"; break;
                    default: continue;
                }
                Add(book, slot, sampled, kind, at, "server").Credit = id;
                book.CreditStates[id] = kind;
            }
        }
    }
}
