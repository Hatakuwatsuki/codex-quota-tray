using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    // Only fixed diagnostic fields may cross the preview boundary. Never import raw logs.
    internal sealed class FeedbackJournal
    {
        internal static string Root { get { return Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "CodexQuotaTray", "feedback"); } }
        readonly string file, accounts;
        readonly List<Entry> events = new List<Entry>();
        readonly bool background;
        bool loading, writing, dirty, storageFailed;
        Storage probe;
        const int Limit = 80, DiskLimit = 16384;
        const string Stamp = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly HashSet<string> Operations = new HashSet<string>(
            "startup list query login discover bind-current confirm cancel unbind retry update confirm-attempt enqueue send queue".Split(' '));

        sealed class Entry
        {
            internal string Time, Op, Slot, Code, Phase, Mode;
            internal int Ms = -1, Count = -1, Failures, Recovered;
            internal bool Failed { get { return Code != "ok" && Code != "cancelled"; } }
            internal bool Busy
            {
                get
                {
                    return Op != "enqueue" && Op != "send" && Op != "retry" && Op != "queue" &&
                        (Code == "busy" || Code == "account_busy" || Code == "store_busy");
                }
            }
            internal Entry Copy() { return (Entry)MemberwiseClone(); }
            internal string Key { get { return (Op == "retry" ? "send" : Op) + Slot; } }
            internal string Line()
            {
                return Time + " " + Op + " " + Slot + " " + Code +
                    (Ms < 0 ? "" : " ms=" + Ms.ToString(Inv)) +
                    (Count < 0 ? "" : " accounts=" + Count.ToString(Inv)) +
                    (Phase == null ? "" : " phase=" + Phase) + (Mode == null ? "" : " mode=" + Mode) +
                    (Failures == 0 ? "" : " failures=" + Failures.ToString(Inv)) +
                    (Recovered == 0 ? "" : " recovered=" + Recovered.ToString(Inv));
            }
        }

        static string SafeCode(string code)
        {
            switch (code)
            {
                case "network_unavailable": case "window_expired": case "verification_failed":
                case "invalid_report": case "delivery_failed": return code;
                default: return MultiAccountController.SafeCode(code);
            }
        }

        static string SafeMode(string value) { return value == "auto" || value == "manual" ? value : null; }

        // Old four-column records remain valid. Rebuild every optional field and
        // reject the entire line on unknown, repeated or noncanonical data.
        static Entry Parse(string line)
        {
            if (line.Length > 160) return null;
            string[] p = line.Split(' ');
            DateTime date;
            if (p.Length < 4 || !DateTime.TryParseExact(p[0], Stamp, Inv, DateTimeStyles.None, out date) ||
                !Operations.Contains(p[1]) || (p[2] != "-" && !DisplayPolicy.ValidSlot(p[2])) ||
                (p[3] != "ok" && SafeCode(p[3]) != p[3])) return null;
            var e = new Entry { Time = date.ToString(Stamp, Inv), Op = p[1], Slot = p[2], Code = p[3] };
            for (int i = 4; i < p.Length; i++)
            {
                string[] pair = p[i].Split('=');
                if (pair.Length != 2) return null;
                int n;
                if (pair[0] == "phase") e.Phase = MultiAccountController.SafeQueryPhase(pair[1]);
                else if (pair[0] == "mode") e.Mode = SafeMode(pair[1]);
                else if (!Int32.TryParse(pair[1], NumberStyles.None, Inv, out n)) return null;
                else if (pair[0] == "ms" && n <= 3600000) e.Ms = n;
                else if (pair[0] == "accounts" && e.Op == "list" && n <= 5) e.Count = n;
                else if (pair[0] == "failures" && e.Failed && n <= 9999) e.Failures = n;
                else if (pair[0] == "recovered" && e.Code == "ok" && n <= 9999) e.Recovered = n;
                else return null;
            }
            return e.Line() == line ? e : null;
        }

        internal FeedbackJournal(string root) : this(root, false) { }

        // The tray uses background mode. A standalone reader can still open a
        // completed on-disk snapshot synchronously, without a running message loop.
        internal FeedbackJournal(string root, bool background)
        {
            file = Path.Combine(root, "events.txt");
            accounts = Path.Combine(Path.GetDirectoryName(root), "accounts");
            this.background = background;
            loading = true;
            if (background) System.Threading.ThreadPool.QueueUserWorkItem(delegate { Load(); });
            else Load();
        }

        void Load()
        {
            var history = new List<Entry>();
            try
            {
                if (Probe(file) == "file")
                    using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    using (var reader = new StreamReader(input))
                    {
                        if (input.Length <= DiskLimit)
                            for (int i = 0; i < Limit && !reader.EndOfStream; i++)
                            {
                                Entry e = Parse(reader.ReadLine());
                                if (e != null) history.Add(e);
                            }
                    }
            }
            catch (Exception) { } // The diagnostic file is optional.
            Storage status = StorageSnapshot();
            lock (events)
            {
                Entry[] pending = events.ToArray();
                events.Clear();
                foreach (Entry e in history) Append(e, true);
                foreach (Entry e in pending) Append(e.Copy(), false);
                probe = status;
                loading = false;
                System.Threading.Monitor.PulseAll(events);
                if (dirty) Schedule();
            }
        }

        internal void RecordList(ConnectionReply reply, long ms)
        {
            if (reply == null || !reply.ok)
            {
                Record("list", "", false, reply == null ? "invalid_response" : reply.code, ms,
                    reply == null ? null : reply.failedPhase);
                return;
            }
            var slots = new HashSet<string>();
            int count = 0;
            if (reply.accounts != null && reply.accounts.Length <= 5)
            {
                foreach (var a in reply.accounts)
                {
                    if (a == null || !DisplayPolicy.ValidSlot(a.slot) || !slots.Add(a.slot) ||
                        (a.connected && (a.identity == null || String.IsNullOrEmpty(a.identity.userId) ||
                        String.IsNullOrEmpty(a.identity.accountId))))
                    {
                        Record("list", "", false, "invalid_response", ms);
                        return;
                    }
                    if (a.connected) count++;
                }
                Record("list", "", true, null, ms, null, null, count);
            }
            else Record("list", "", false, "invalid_response", ms);
        }

        internal void RecordDelivery(string operation, bool ok, string code, long ms)
        {
            if (operation == "enqueue" || operation == "send" || operation == "retry" || operation == "queue")
                Record(operation, "", ok, code, ms);
        }

        internal void Record(string operation, string slot, bool ok, string code)
        {
            Record(operation, slot, ok, code, -1);
        }

        internal void Record(string operation, string slot, bool ok, string code, long ms,
            string phase = null, string mode = null, int count = -1)
        {
            if (!Operations.Contains(operation)) return;
            var e = new Entry { Time = DateTime.UtcNow.ToString(Stamp, Inv), Op = operation,
                Slot = DisplayPolicy.ValidSlot(slot) ? slot : "-", Code = ok ? "ok" : SafeCode(code),
                Ms = (int)Math.Max(-1, Math.Min(3600000, ms)), Phase = ok ? null : MultiAccountController.SafeQueryPhase(phase),
                Mode = SafeMode(mode), Count = operation == "list" && ok && count >= 0 && count <= 5 ? count : -1 };
            lock (events)
            {
                Append(e, false);
                dirty = true;
                if (loading || writing) return;
                Schedule();
            }
            if (!background) SaveLoop();
        }

        void Append(Entry e, bool restored)
        {
            int streak = 0;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                Entry prev = events[i];
                if (prev.Slot == e.Slot && (prev.Op == "confirm" || prev.Op == "unbind") && prev.Code == "ok") break;
                if (prev.Key != e.Key || prev.Code == "cancelled") continue;
                streak = prev.Failures;
                break;
            }
            if (!restored || (e.Failures == 0 && e.Recovered == 0))
            {
                e.Failures = e.Failed ? Math.Min(9999, streak + 1) : 0;
                e.Recovered = e.Code == "ok" ? streak : 0;
            }
            events.Add(e);
            if (events.Count <= Limit) return;
            // Retain a small incident history and recent non-poll activity even
            // when a healthy account produces many more samples than its peers.
            int incidents = 0, changes = 0, drop = 0;
            var latest = new HashSet<string>();
            for (int i = events.Count - 1; i >= 0; i--)
            {
                Entry item = events[i];
                if ((item.Op == "query" || item.Op == "list" || item.Op == "startup") &&
                    item.Code != "cancelled" && latest.Add(item.Key)) continue;
                if (item.Failed || item.Recovered > 0) { if (++incidents <= 12) continue; }
                else if (item.Op != "query" && ++changes <= 8) continue;
                drop = i;
            }
            events.RemoveAt(drop);
        }

        void Schedule()
        {
            writing = true;
            if (background) System.Threading.ThreadPool.QueueUserWorkItem(delegate { SaveLoop(); });
        }

        void SaveLoop()
        {
            while (true)
            {
                Entry[] snapshot;
                lock (events)
                {
                    if (!dirty)
                    {
                        writing = false;
                        System.Threading.Monitor.PulseAll(events);
                        return;
                    }
                    dirty = false;
                    snapshot = events.ToArray();
                }
                bool failed = false;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var output = new StreamWriter(stream))
                            foreach (Entry entry in snapshot) output.WriteLine(entry.Line());
                        if (File.Exists(file)) File.Replace(tmp, file, null);
                        else File.Move(tmp, file);
                    }
                    finally { File.Delete(tmp); }
                }
                catch (Exception) { failed = true; }
                Storage status = StorageSnapshot();
                lock (events) { storageFailed = failed; probe = status; }
            }
        }

        // For callers on a worker thread that need a durable snapshot.
        internal bool WaitForIdle(int timeoutMs)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            lock (events)
            {
                while (loading || writing)
                {
                    if (timer.ElapsedMilliseconds >= timeoutMs) return false;
                    System.Threading.Monitor.Wait(events, Math.Max(1, timeoutMs - (int)timer.ElapsedMilliseconds));
                }
                return !storageFailed;
            }
        }

        static string Probe(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return "link";
                return (attrs & FileAttributes.Directory) != 0 ? "directory" : "file";
            }
            catch (FileNotFoundException) { return "absent"; }
            catch (DirectoryNotFoundException) { return "absent"; }
            catch (UnauthorizedAccessException) { return "denied"; }
            catch (Exception) { return "unavailable"; }
        }

        internal static string Clean(string text)
        {
            string s = (text ?? "").Trim();
            if (s.Length > 2000) s = s.Substring(0, 2000);
            if (s.Length > 0 && Char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1);
            s = Regex.Replace(s, @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\u200b-\u200f\u202a-\u202e\u2066-\u2069\ufeff]|[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]", "");
            // Spoken Chinese and Japanese often attach the value directly to the
            // label. Redact to end of line even while the user is still typing.
            const string sensitive = @"(?:[a-z][a-z0-9+.-]{0,20}://|[a-z]:[\\/]|\\\\|/(?:users|home|mnt)/|" +
                @"(?:密码|密碼|验证码|驗證碼|校验码|动态码|密钥|令牌)(?![，。！？、,!?](?:[\u3400-\u9fff]|$))|パスワード|パスコード|認証コード|確認コード|検証コード|認証番号|暗証番号|セキュリティコード|ワンタイムコード|APIキー|トークン|秘密鍵|" +
                @"(?:password|passcode|verification[ _-]?code|security[ _-]?code|one[ _-]?time[ _-]?(?:code|password)|\botp\b)|" +
                @"(?:authorization|cookie|(?:access|refresh|id)?[ _-]?token|api[ _-]?key|bearer|(?:user|account|workspace)[ _-]?id|session[ _-]?(?:id|key))" +
                @"(?:[""'\s:=：]+|是|为|為|は|が|です|is\b))[^\r\n]*";
            s = Regex.Replace(s, sensitive, "[…]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            s = Regex.Replace(s, @"(?<!\S)[^\s@]+@[^\s@]*|(?i:sk-[\w-]+)|[a-zA-Z0-9_+/=-]{28,}", "[…]");
            return s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        }

        // Match accounts.js readLockOwner. Only the fixed vocabulary below leaves this
        // probe. Never log JSON, identifiers, process names, paths or exception text.
        sealed class LockInfo
        {
            internal string State, Owner = "-", Phase = "-", Parent = "-", Child = "-", Created = "-";
            internal bool Active { get { return Parent == "active" || Child == "active"; } }
            internal bool Unowned
            {
                get
                {
                    if (State != "directory" || Active) return false;
                    if (Owner == "absent" || Owner == "invalid" || Owner == "oversize") return true;
                    return (Parent == "not-found" || Parent == "exited") &&
                        (Child == "not-found" || Child == "exited" || Phase == "prepared");
                }
            }
            internal string Detail(string name)
            {
                return name + "=" + State + (State != "directory" ? "" : " owner=" + Owner +
                    " phase=" + Phase + " parent=" + Parent + " child=" + Child + " created=" + Created);
            }

            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            static extern IntPtr OpenProcess(uint access, bool inherit, int id);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            static extern bool CloseHandle(IntPtr handle);

            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            static extern ulong GetTickCount64();

            static string Activity(int pid)
            {
                // A live PID can have been reused. This never establishes ownership.
                IntPtr handle = OpenProcess(0x00100000, false, pid); // SYNCHRONIZE only
                if (handle == IntPtr.Zero)
                {
                    int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    return error == 87 ? "not-found" : error == 5 ? "denied" : "unknown";
                }
                try
                {
                    uint state = WaitForSingleObject(handle, 0);
                    return state == 258 ? "active" : state == 0 ? "exited" : "unknown";
                }
                finally { CloseHandle(handle); }
            }

            // The writer emits a flat object containing plain ASCII tokens. Reject
            // duplicate keys, type coercion, unknown properties and trailing data.
            static readonly Regex Member = new Regex(
                @"\G[ \t\r\n]*""(command|slot|nonce|pid|childPid|format|phase)""[ \t\r\n]*:[ \t\r\n]*(""[a-z0-9-]{1,48}""|[1-9][0-9]{0,9}|null)[ \t\r\n]*([,}])");
            bool ParseOwner(string raw, bool recovery)
            {
                raw = raw.Trim(' ', '\t', '\n', '\r');
                if (!raw.StartsWith("{", StringComparison.Ordinal)) return false;
                var fields = new Dictionary<string,string>();
                int at = 1;
                while (true)
                {
                    Match m = Member.Match(raw, at);
                    if (!m.Success || fields.ContainsKey(m.Groups[1].Value)) return false;
                    fields.Add(m.Groups[1].Value, m.Groups[2].Value);
                    at += m.Length;
                    if (m.Groups[3].Value == "}") break;
                }
                string command, nonce, parent, child, slot, format, phase;
                int pid, childId = 0;
                if (at != raw.Length || !fields.TryGetValue("command", out command) ||
                    !fields.TryGetValue("nonce", out nonce) || !Regex.IsMatch(nonce, @"\A""[a-f0-9]{48}""\z") ||
                    !fields.TryGetValue("pid", out parent) || !Int32.TryParse(parent, NumberStyles.None, Inv, out pid) ||
                    !fields.TryGetValue("childPid", out child) ||
                    (child != "null" && !Int32.TryParse(child, NumberStyles.None, Inv, out childId))) return false;
                command = command.Trim('"');
                bool local = command == "list" || command == "cancel" || command == "unbind";
                bool rpc = command == "login" || command == "query" || command == "confirm" ||
                    command == "discover" || command == "bind-current";
                if (recovery ? command != "recover" : !local && !rpc) return false;
                fields.TryGetValue("slot", out slot);
                if (command == "list" || command == "discover" || recovery)
                {
                    if (slot != null) return false;
                }
                else if (slot == null || !DisplayPolicy.ValidSlot(slot.Trim('"'))) return false;
                fields.TryGetValue("format", out format);
                fields.TryGetValue("phase", out phase);
                if (format == null && phase == null && !recovery)
                {
                    if (local && childId != 0) return false;
                    phase = "legacy";
                }
                else
                {
                    if (format != "2" || phase == null) return false;
                    phase = phase.Trim('"');
                    if (phase != "prepared" && (!rpc || (phase != "starting" && phase != "running"))) return false;
                    if ((phase == "running") != (childId != 0)) return false;
                }
                Parent = Activity(pid);
                if (childId != 0) Child = Activity(childId);
                Phase = phase;
                Owner = command + (childId == 0 ? "/no-child-id" : "/child-id");
                return true;
            }

            internal LockInfo(string dir, bool recovery, DateTime started)
            {
                State = Probe(dir);
                if (State != "directory") return;
                try
                {
                    DateTime created = Directory.GetCreationTimeUtc(dir);
                    if (created.Year > 1601 && started != DateTime.MinValue)
                    {
                        // Wall-clock changes can skew uptime estimates. This is a hint
                        // for the report only, never authorization to modify a lock.
                        DateTime boot = DateTime.UtcNow.AddMilliseconds(-(double)GetTickCount64());
                        Created = created < boot.AddMinutes(-2) ? "before-boot-estimate" :
                            created < started ? "before-app" : "since-app";
                    }
                    string file = Path.Combine(dir, "owner.json");
                    Owner = Probe(file);
                    if (Owner != "file") return;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (stream.Length > 4096) { Owner = "oversize"; return; }
                        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
                            if (!ParseOwner(reader.ReadToEnd(), recovery)) Owner = "invalid";
                    }
                }
                catch (FileNotFoundException) { Owner = "absent"; }
                catch (DirectoryNotFoundException) { Owner = "unavailable"; }
                catch (UnauthorizedAccessException) { Owner = "denied"; }
                catch (DecoderFallbackException) { Owner = "invalid"; }
                catch (Exception) { Owner = "unavailable"; }
            }
        }

        sealed class Storage
        {
            internal string State, Bindings, Time;
            internal LockInfo AccountLock, Recovery;
            public override string ToString()
            {
                return "probe=" + Time + " accounts=" + State + (AccountLock == null ? "" :
                    " bindings=" + Bindings + " " + AccountLock.Detail("lock") + " " + Recovery.Detail("recovery"));
            }
        }

        Storage StorageSnapshot()
        {
            var sample = new Storage { State = Probe(accounts), Time = DateTime.UtcNow.ToString(Stamp, Inv) };
            if (sample.State != "directory") return sample;
            try
            {
                DateTime started = DateTime.MinValue;
                using (var current = System.Diagnostics.Process.GetCurrentProcess()) started = current.StartTime.ToUniversalTime();
                sample.Bindings = Probe(Path.Combine(accounts, "accounts.json"));
                sample.AccountLock = new LockInfo(Path.Combine(accounts, ".lock"), false, started);
                sample.Recovery = new LockInfo(Path.Combine(accounts, ".lock-recovery"), true, started);
            }
            catch (Exception) { sample.State = "unavailable"; sample.AccountLock = null; }
            return sample;
        }

        sealed class Summary
        {
            readonly string language = L.Lang;
            internal string T(string zh, string en, string ja)
            {
                return language == "ja" ? ja : language == "en" ? en : zh;
            }

            string Action(Entry e)
            {
                switch (e.Op)
                {
                    case "list": return T("读取账号", "Account list", "アカウント一覧");
                    case "query": return T("额度", "Quota", "利用枠");
                    case "enqueue": return T("保存反馈", "Save feedback", "送信待ちの保存");
                    case "send": return T("发送反馈", "Send feedback", "フィードバック送信");
                    case "retry": return T("重试发送", "Retry delivery", "再送");
                    case "queue": return T("反馈队列", "Feedback queue", "送信待ち");
                    case "unbind": return T("解绑", "Unlink", "連携解除");
                    case "cancel": return T("取消绑定", "Cancel linking", "連携のキャンセル");
                    case "confirm": case "confirm-attempt": return T("确认绑定", "Confirm link", "連携の確定");
                    case "login": case "bind-current": return T("准备绑定", "Prepare link", "連携の準備");
                    case "discover": return T("识别账号", "Find account", "アカウントの検出");
                    case "update": return T("更新", "Update", "更新");
                    default: return T("启动", "Startup", "起動");
                }
            }

            string Reason(string code)
            {
                switch (code)
                {
                    case "auth_failed": return T("登录已失效，请重新绑定", "Sign in and link again", "再ログインして連携し直してください");
                    case "identity_mismatch": return T("账号身份已变化", "Account changed", "アカウントが変わりました");
                    case "identity_unavailable": case "not_connected": case "no_candidate":
                        return T("未找到可用账号", "No available account", "利用可能なアカウントなし");
                    case "duplicate_account": return T("账号已绑定", "Already linked", "連携済みです");
                    case "keyring_unavailable": return T("Windows 凭据库不可用", "Windows credentials unavailable", "Windows 資格情報を取得できません");
                    case "query_runtime_unavailable": case "node_start_failed": case "codex_launch_failed":
                    case "codex_transport_closed": case "missing_environment":
                        return T("查询组件不可用", "Query helper unavailable", "照会ツールを利用できません");
                    case "network_unavailable": return T("网络连接失败", "Connection failed", "通信できません");
                    case "timeout": return T("等待超时", "Timed out", "タイムアウト");
                    case "rate_limited": return T("请求过于频繁", "Too many requests", "リクエスト過多");
                    case "server_error": return T("服务响应异常", "Service error", "サービスエラー");
                    case "busy": case "account_busy": case "store_busy": return T("操作繁忙", "Busy", "処理中です");
                    case "invalid_response": return T("返回数据无效", "Invalid response", "無効な応答");
                    case "window_expired": case "no_quota_data": return T("没有有效额度数据", "No current quota data", "有効な利用枠データなし");
                    case "storage_error": case "unsafe_path": return T("无法读写本地文件", "File access failed", "ファイルにアクセスできません");
                    case "verification_failed": return T("校验失败", "Verification failed", "検証失敗");
                    case "invalid_report": return T("报告格式不符", "Invalid report", "レポート形式が無効です");
                    case "delivery_failed": return T("未确认送达", "Delivery unconfirmed", "受信を確認できません");
                    case "cancelled": return T("已取消", "Cancelled", "キャンセル済み");
                    default: return T("操作失败", "Operation failed", "処理に失敗しました");
                }
            }

            string Describe(Entry e)
            {
                string slot = e.Slot == "-" ? "" : " " + e.Slot.ToUpperInvariant();
                string outcome = e.Code != "ok" ? Reason(e.Code) :
                    e.Recovered > 0 ? T("已恢复", "Recovered", "復旧") :
                    e.Op == "enqueue" ? T("已排队", "Queued", "送信待ち") :
                    e.Op == "send" || e.Op == "retry" ? T("已送达", "Delivered", "送信完了") :
                    T("成功", "Succeeded", "成功");
                if (e.Count >= 0) outcome += T("，已绑定 {0} 个账号", ", {0} linked", "、連携済み {0} 件").Replace("{0}", e.Count.ToString(Inv));
                if (e.Failures > 1 || e.Recovered > 0)
                    outcome += String.Format(Inv, T("（连续失败 {0} 次，重启不清零）", " ({0} consecutive failures, counted across sessions)", "（連続失敗 {0} 回、再起動後も集計）"),
                        Math.Max(e.Failures, e.Recovered));
                return Action(e) + slot + " · " + outcome + (e.Ms < 0 ? "" : " · " + e.Ms.ToString(Inv) + " ms");
            }

            string LockStatus(LockInfo info)
            {
                if (info == null) return null;
                if (info.State == "denied" || info.Owner == "denied")
                    return T("没有权限读取占用信息。", "Access to lock information was denied.", "ロック情報の読み取り権限がありません。");
                if (info.State == "absent") return null;
                if (info.State != "directory") return T("无法读取占用目录。", "Cannot read the lock folder.", "ロックフォルダーを読み取れません。");
                string reason;
                if (info.Owner == "absent")
                    reason = T("有占用目录，但缺少操作记录文件。", "The lock folder has no owner file.", "ロックフォルダーに操作記録がありません。");
                else if (info.Owner == "invalid" || info.Owner == "oversize" || info.Owner == "directory")
                    reason = T("占用记录内容无效。", "The lock record is invalid.", "ロック情報が無効です。");
                else if (info.Parent == "active" || info.Child == "active")
                    reason = T("占用记录中的进程号仍在使用。", "A recorded process ID is still in use.", "記録されたプロセス番号は使用中です。");
                else if (info.Parent == "denied" || info.Child == "denied")
                    reason = T("没有权限核实进程状态。", "Access to process status was denied.", "プロセスを確認する権限がありません。");
                else if (info.Parent == "-" || info.Parent == "unknown" || info.Child == "unknown")
                    reason = T("无法核实占用来源。", "Could not verify the lock owner.", "ロック元を確認できません。");
                else
                    reason = T("未发现记录中的进程仍在运行。", "No recorded process appears to be running.", "記録されたプロセスの稼働を確認できません。");
                if (info.Created == "before-boot-estimate")
                    reason += T("目录创建时间早于估算的 Windows 启动时间。", "The folder predates the estimated Windows boot time.", "フォルダーは推定 Windows 起動時刻より前に作成されています。");
                else if (info.Created == "before-app")
                    reason += T("目录在本次程序启动前已创建。", "The folder predates this app session.", "アプリ起動前に作成されたフォルダーです。");
                return reason;
            }

            void ExplainBusy(StringBuilder output, Storage storage, int queries, int unlinks, int busy, bool lastBusy)
            {
                LockInfo info = storage == null ? null : storage.AccountLock;
                LockInfo recovery = storage == null ? null : storage.Recovery;
                if (storage != null && (storage.State == "denied" || storage.Bindings == "denied"))
                    output.AppendLine(T("没有权限读取账号资料。", "Access to account data was denied.", "アカウント情報の読み取り権限がありません。"));
                if (busy >= 2)
                {
                    string counts = queries != 0 && unlinks != 0 ?
                        T("查额度 {0} 次，解绑 {1} 次。", "Quota checks: {0}, unlinks: {1}.", "利用枠の確認 {0} 回、連携解除 {1} 回。") :
                        queries != 0 ? T("查额度 {0} 次。", "Quota checks: {0}.", "利用枠の確認 {0} 回。") :
                        unlinks != 0 ? T("解绑 {1} 次。", "Unlinks: {1}.", "連携解除 {1} 回。") :
                        T("共 {2} 次。", "Total: {2}.", "合計 {2} 回。");
                    output.AppendLine(String.Format(Inv, T("本次启动后的连续占用记录 · ",
                        "Latest blocked operations this session. ", "今回の起動後、直近の使用中の記録は") + counts, queries, unlinks, busy));
                }
                string reason = LockStatus(info);
                if (reason != null) output.AppendLine(reason);
                string guard = LockStatus(recovery);
                if (guard != null) output.AppendLine(T("恢复操作 · ", "Recovery · ", "復旧処理 · ") + guard);
                if (busy < 2 || !lastBusy || info == null || info.State != "directory") return;
                bool active = info.Active || (recovery != null && recovery.Active);
                if (!active && !info.Unowned) return;
                output.AppendLine(active ?
                    T("请等待账号操作结束，再刷新额度，不要删除账号资料。",
                        "Wait for the account operation to finish, then refresh quota. Do not delete account data.",
                        "アカウント操作が終わってから利用枠を更新してください。アカウント情報は削除しないでください。") :
                    T("程序会自动检查占用情况，确认空闲后恢复。请勿删除账号资料。",
                        "The app checks for active work and recovers automatically when idle. Keep your account files.",
                        "使用状況を自動で確認し、使用中でなければ復旧します。アカウント情報は削除しないでください。"));
            }

            internal string Build(Entry[] entries, bool loading, bool failed, Storage storage)
            {
                var output = new StringBuilder();
                output.AppendLine(T("运行自查", "Self-check", "動作チェック"));
                if (loading) output.AppendLine(T("正在读取历史记录。", "Loading history.", "履歴を読み込んでいます。"));
                if (failed) output.AppendLine(T("最近一次日志保存失败。", "The last log write failed.", "直近のログ保存に失敗しました。"));
                Entry list = null, incident = null, binding = null, delivery = null;
                int busy = 0, queries = 0, unlinks = 0;
                bool lastBusy = false;
                var slots = new SortedDictionary<string,Entry>(StringComparer.Ordinal);
                foreach (Entry e in entries)
                {
                    // The list reads a snapshot without taking the lock. A new list
                    // suppresses advice until the next contention, but cannot establish
                    // that an earlier blocked query or unlink has succeeded.
                    if (e.Op == "startup" || e.Op == "list" || e.Op == "query" || e.Op == "confirm" ||
                        e.Op == "unbind" || e.Op == "bind-current" || e.Op == "login" || e.Op == "discover" || e.Op == "cancel")
                    {
                        lastBusy = e.Busy;
                        if (e.Op == "startup" || (e.Op != "list" && !lastBusy)) busy = queries = unlinks = 0;
                        if (lastBusy)
                        {
                            if (e.Op == "query") queries++;
                            if (e.Op == "unbind") unlinks++;
                            busy++;
                        }
                    }
                    if (e.Failed) incident = e;
                    if (e.Op == "startup") { list = binding = delivery = null; slots.Clear(); }
                    else if (e.Op == "list" && e.Code != "cancelled")
                    {
                        list = e;
                        if (e.Count == 0) slots.Clear();
                    }
                    else if (e.Op == "query" && e.Code != "cancelled") slots[e.Slot] = e;
                    else if (e.Op == "send" || e.Op == "retry" || e.Op == "enqueue" || e.Op == "queue") delivery = e;
                    else if (e.Op == "confirm" || e.Op == "unbind" || e.Op == "login" || e.Op == "bind-current" || e.Op == "cancel")
                    {
                        binding = e;
                        if (e.Code == "ok" && (e.Op == "confirm" || e.Op == "unbind")) slots.Remove(e.Slot);
                    }
                }
                if (list != null) output.AppendLine(Describe(list));
                ExplainBusy(output, storage, queries, unlinks, busy, lastBusy && !loading);
                bool grouped = queries > 0 && unlinks > 0;
                foreach (Entry e in slots.Values)
                    if (!grouped || !e.Busy) output.AppendLine(Describe(e) + " · " + e.Time.Substring(11,8) + " UTC");
                if (slots.Count == 0 && (list == null || (list.Code == "ok" && list.Count != 0)))
                    output.AppendLine(T("还没有额度读取记录。", "No quota reads recorded yet.", "利用枠の読み取り記録はまだありません。"));
                if (binding != null && !(grouped && binding.Busy && binding.Op == "unbind")) output.AppendLine(Describe(binding));
                if (delivery != null) output.AppendLine(Describe(delivery));
                if (incident != null && incident != binding && incident != list && incident != delivery && !slots.ContainsValue(incident))
                    output.AppendLine(T("上次异常", "Last failure", "直近のエラー") + " · " + incident.Time + " · " + Describe(incident));
                else if (incident == null && !loading && !failed && entries.Length != 0 && storage != null &&
                    storage.State == "directory" && storage.Bindings != "denied" &&
                    storage.AccountLock.State == "absent" && storage.Recovery.State == "absent")
                    output.AppendLine(T("保留的记录中未见异常。", "No failures in the retained history.", "保存された履歴にエラーはありません。"));
                return output.ToString();
            }
        }

        // Take one immutable snapshot per dialog. Keep the description in full
        // and budget complete diagnostic lines against the transport's UTF-8 cap.
        internal Func<string,string> Preview()
        {
            Entry[] snapshot;
            Storage status;
            bool pending, failed;
            lock (events)
            {
                snapshot = events.ToArray();
                pending = loading;
                failed = storageFailed;
                status = probe;
            }
            var summary = new Summary();
            string head = summary.Build(snapshot, pending, failed, status);
            string label = summary.T("问题描述", "Description", "問題の説明");
            string details = summary.T("运行明细（UTC，最近的在前）", "Activity (UTC, newest first)", "動作履歴（UTC、新しい順）") +
                "\r\n" + summary.T("failures 为同一操作、同一账号位置的连续失败次数，重启不清零。recovered 表示连续失败多少次后恢复。",
                    "failures counts consecutive failures per operation and slot across sessions. recovered shows how many preceded success.",
                    "failures は操作とアカウント枠ごとの連続失敗回数です。再起動後も集計し、復旧時は recovered に記録します。") +
                "\r\nCodexQuotaTray " + Application.ProductVersion + " | Windows " + Environment.OSVersion.Version +
                " | " + (Environment.Is64BitOperatingSystem ? "64" : "32") + " bit | CLR " + Environment.Version +
                "\r\nUTC " + DateTime.UtcNow.ToString(Stamp, Inv) + "\r\n" + status + "\r\n";
            var lines = new List<string>();
            for (int i = snapshot.Length - 1; i >= 0; i--) lines.Add(snapshot[i].Line() + "\r\n");
            return delegate(string text) {
                string description = Clean(text);
                string prefix = (description.Length == 0 ? "" : label + "\r\n" + description + "\r\n\r\n") + head + "\r\n" + details;
                var output = new StringBuilder(prefix);
                int left = FeedbackDelivery.BodyLimit - Encoding.UTF8.GetByteCount(prefix);
                foreach (string line in lines)
                {
                    if (line.Length > left) break; // Canonical event lines contain only ASCII.
                    output.Append(line);
                    left -= line.Length;
                }
                return output.ToString();
            };
        }
    }
}
