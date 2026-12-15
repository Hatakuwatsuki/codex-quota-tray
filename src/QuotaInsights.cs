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

        internal UsagePreferences Preferences(string identity)
        {
            return String.IsNullOrEmpty(identity) ? Empty : ReadPreferences(Member(saved.DocumentElement, identity));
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
            if (String.IsNullOrEmpty(identity)) return;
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
            public int? AvailableCredits;
            public Dictionary<string, Day> Days = new Dictionary<string, Day>();
            public List<Entry> Events = new List<Entry>();
            public Dictionary<string, WindowState> Windows = new Dictionary<string, WindowState>();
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
        internal sealed class WindowState
        {
            public double Used, Peak;
            public long ResetAt, SeenAt, RefilledAt;
            public string Day;
        }
        internal sealed class Entry
        {
            public string Kind, Slot, ObservedAt, At, TimeSource, Credit, WindowMinutes;
            public int? BeforeCount, AfterCount;
            public double? BeforeUsed, AfterUsed;
        }

        private readonly string directory;
        private readonly Queue<Action> pending = new Queue<Action>();
        private bool running;
        private readonly Dictionary<string, Book> books = new Dictionary<string, Book>();
        private readonly Dictionary<string, Book> dirty = new Dictionary<string, Book>();
        private readonly System.Web.Script.Serialization.JavaScriptSerializer json =
            new System.Web.Script.Serialization.JavaScriptSerializer();
        private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

        internal QuotaLedger(string root) { directory = Path.Combine(root, "quota-history"); }

        // The controller publishes verified windows and raw credit observations,
        // never the reconstructed display fallback. No network or disk work here.
        internal void Record(string identity, string slot, string plan, DateTimeOffset sampled,
            WindowInfo shortWindow, WindowInfo longWindow, ResetCreditsInfo credits, DailyPaceDecision pace)
        {
            if (String.IsNullOrEmpty(identity) || (shortWindow == null && longWindow == null && credits == null)) return;
            lock (pending)
            {
                pending.Enqueue(delegate { Append(identity, slot, plan, sampled, shortWindow, longWindow, credits, pace); });
                if (running) return;
                running = true;
                System.Threading.ThreadPool.QueueUserWorkItem(Drain);
            }
        }

        private void Drain(object unused)
        {
            while (true)
            {
                Action next;
                lock (pending)
                {
                    if (pending.Count == 0)
                    {
                        running = false;
                        System.Threading.Monitor.PulseAll(pending);
                        return;
                    }
                    next = pending.Dequeue();
                }
                try { next(); }
                catch (Exception error) { AccountStatusWriter.ReportFailure(Path.GetDirectoryName(directory), error); }
                // Retry pending months independently. A locked file must not prevent
                // the next sample from being applied to the in-memory book.
                foreach (string path in dirty.Keys.ToArray())
                {
                    try { Save(path, dirty[path]); dirty.Remove(path); }
                    catch (Exception error) { AccountStatusWriter.ReportFailure(Path.GetDirectoryName(directory), error); }
                }
            }
        }

        internal bool Flush(int milliseconds)
        {
            lock (pending)
            {
                if (running) System.Threading.Monitor.Wait(pending, milliseconds);
                return !running;
            }
        }

        private static string Key(string text)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)), 0, 16).Replace("-", "");
        }

        private Book Load(string folder, string account, string month)
        {
            string latest = Directory.GetFiles(folder, "????-??.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => Regex.IsMatch(name, @"^[0-9]{4}-[0-9]{2}$"))
                .OrderByDescending(name => name, StringComparer.Ordinal).FirstOrDefault();
            if (latest == null) return new Book { Account = account, Month = month };
            string path = Path.Combine(folder, latest + ".json");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            Book book = json.Deserialize<Book>(File.ReadAllText(path, Encoding.UTF8));
            if (book == null || book.Schema != 1 || book.Account != account || book.Month != latest ||
                book.Days == null || book.Events == null || book.Windows == null || book.CreditStates == null)
                throw new InvalidDataException("Invalid quota history.");
            return book;
        }

        private void Save(string path, Book book)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(book), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private void Append(string identity, string slot, string plan, DateTimeOffset sampled,
            WindowInfo shortWindow, WindowInfo longWindow, ResetCreditsInfo credits, DailyPaceDecision pace)
        {
            string account = Key(identity), folder = Path.Combine(directory, account);
            string date = sampled.ToString("yyyy-MM-dd", Invariant), month = date.Substring(0, 7);
            long now = sampled.ToUnixTimeMilliseconds();
            Book book;
            if (!books.TryGetValue(account, out book))
            {
                Directory.CreateDirectory(folder);
                if (((File.GetAttributes(directory) | File.GetAttributes(folder)) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Redirected history folder.");
                books[account] = book = Load(folder, account, month);
            }
            if (now <= book.LastSample || String.CompareOrdinal(month, book.Month) < 0) return;
            if (month != book.Month)
            {
                // A failed December write must still contain December's events
                // if January begins before the file lock is released.
                if (dirty.ContainsKey(Path.Combine(folder, book.Month + ".json")))
                    books[account] = book = json.Deserialize<Book>(json.Serialize(book));
                book.Month = month;
                book.Events.Clear();
                book.Days.Clear();
            }
            Day day;
            bool changed = !book.Days.TryGetValue(date, out day);
            if (changed) book.Days[date] = day = new Day();
            if (day.Slot != slot || day.Plan != plan) changed = true;
            day.Slot = slot;
            day.Plan = plan;
            if (plan != book.Plan) book.Windows.Clear();
            book.Plan = plan;
            int before = book.Events.Count;
            if (shortWindow != null) changed |= RecordWindow(book, day, date, sampled, shortWindow, null);
            if (longWindow != null) changed |= RecordWindow(book, day, date, sampled, longWindow, pace);
            if (credits != null && credits.availableCount >= 0) RecordCredits(book, slot, sampled, credits);
            book.LastSample = now;
            if (!changed && before == book.Events.Count) return;
            dirty[Path.Combine(folder, month + ".json")] = book;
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

        private static bool RecordWindow(Book book, Day day, string date, DateTimeOffset sampled, WindowInfo window, DailyPaceDecision pace)
        {
            string minutes = window.windowMins.ToString("R", Invariant);
            long now = sampled.ToUnixTimeSeconds(), deadline = (long)window.resetsAt;
            // The display tolerates a stale reply for a minute after expiry.
            // Never charge its old balance against the next window.
            if (deadline > 0 && deadline <= now) return false;
            double used = window.used;
            Usage usage;
            if (!day.ByWindowMinutes.TryGetValue(minutes, out usage))
                day.ByWindowMinutes[minutes] = usage = new Usage { FirstUsed = used };
            usage.LastUsed = used;
            WindowState prior;
            bool known = book.Windows.TryGetValue(minutes, out prior);
            bool changed = !known || prior.Day != date || prior.Used != used || (deadline > 0 && deadline != prior.ResetAt);
            if (!known) book.Windows[minutes] = prior = new WindowState { Peak = used };
            else
            {
                long start = deadline - (long)(window.windowMins * 60);
                bool corrected = (pace != null && pace.ReplacedDeadline > 0) ||
                    (deadline != prior.ResetAt && prior.RefilledAt > 0 && Math.Abs(start - prior.RefilledAt) <= 60);
                bool elapsed = prior.ResetAt > 0 && prior.ResetAt <= now && prior.SeenAt < prior.ResetAt;
                bool advanced = deadline > prior.ResetAt + QuotaWindow.WindowDeadlineTolerance(window.windowMins)
                    && prior.ResetAt > 0 && start > prior.SeenAt && start <= now;
                bool reset = !corrected && (elapsed || advanced || (prior.Used > 0 && used == 0) ||
                    (pace != null && pace.NewWindow));
                if (reset)
                {
                    long when = elapsed ? prior.ResetAt : advanced ? start : 0;
                    bool early = prior.ResetAt > 0 && (when > 0 ? when : now) < prior.ResetAt;
                    Entry entry = Add(book, day.Slot, sampled, early ? "reset_early" : "reset", when,
                        elapsed ? "previous_deadline" : "inferred_window_start");
                    entry.WindowMinutes = minutes;
                    entry.BeforeUsed = prior.Used;
                    entry.AfterUsed = used;
                    usage.Resets++;
                    prior.Peak = 0;
                    prior.RefilledAt = when > 0 ? when : now;
                    changed = true;
                }
                double delta = Math.Max(0, used - prior.Peak);
                usage.ConsumedPoints = Math.Round(usage.ConsumedPoints + delta, 6);
                if (prior.Day != date)
                    usage.AcrossMidnightPoints = Math.Round(usage.AcrossMidnightPoints + delta, 6);
                prior.Peak = Math.Max(prior.Peak, used);
            }
            prior.Used = used;
            prior.Day = date;
            prior.SeenAt = now;
            if (deadline > 0) prior.ResetAt = deadline;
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
                string id = Key(book.Account + "\n" + item.id);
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
