using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace QuotaTrayApp
{
    public static class QuotaCli
    {
        private const string StatusFile = "multi-account-status.json";
        private const int MaxSnapshotBytes = 128 * 1024;
        // Match the tray's freshness and reset-publication grace periods.
        private const int MaxAgeSeconds = 120;
        private const int ResetGraceSeconds = 60;
        private const int DayMinutes = 1440;
        private static readonly DateTimeOffset UnixEpoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] TimestampFormats = {
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
        };

        private enum SnapshotResult { Ready, Missing, NonLocal, Unreadable, Invalid }

        private sealed class QuotaWindowResult
        {
            public string kind, resetsAtUtc, lastSuccessUtc, freshness, reason;
            public double? windowMins, remainingPercent;
        }

        private sealed class QuotaAccountResult
        {
            public string slot, plan, lastSuccessUtc, freshness, reason;
            public List<QuotaWindowResult> windows;
        }

        private sealed class Counts
        {
            public int accounts, windows, fresh, stale, unavailable;
        }

        public static int Main(string[] args)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxSnapshotBytes, RecursionLimit = 32 };
            string slot, directory;
            if (!ParseArguments(args, out slot, out directory))
                return Error(json, 2, "invalid_arguments", "quota [--slot a-e] [--data-dir PATH]");

            Dictionary<string, object> state;
            SnapshotResult result = ReadSnapshot(json, directory ?? AppDomain.CurrentDomain.BaseDirectory, out state);
            if (directory == null && (result == SnapshotResult.Missing || result == SnapshotResult.NonLocal))
            {
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify);
                if (!String.IsNullOrEmpty(roaming)) result = ReadSnapshot(json, Path.Combine(roaming, "CodexQuotaTray"), out state);
            }
            switch (result)
            {
                case SnapshotResult.NonLocal: return Error(json, 2, "invalid_data_dir");
                case SnapshotResult.Missing: return Error(json, 3, "snapshot_not_found");
                case SnapshotResult.Unreadable: return Error(json, 4, "snapshot_unreadable");
                case SnapshotResult.Invalid: return Error(json, 4, "invalid_snapshot");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<QuotaAccountResult> accounts = ReadAccounts(state, now);
            if (accounts == null) return Error(json, 4, "invalid_snapshot");
            if (slot != null)
            {
                accounts.RemoveAll(account => account.slot != slot);
                if (accounts.Count == 0) return Error(json, 5, "slot_not_found");
            }
            object discovered = Get(state, "accountDiscoveryComplete");
            Console.WriteLine(json.Serialize(new { schemaVersion = 1, ok = true, queriedAtUtc = Timestamp(now),
                accountDiscoveryComplete = discovered is bool ? (bool?)discovered : null, counts = Count(accounts), accounts = accounts }));
            return 0;
        }

        private static int Error(JavaScriptSerializer json, int exitCode, string code, string usage = null)
        {
            Console.WriteLine(json.Serialize(new { schemaVersion = 1, ok = false, error = code, usage = usage }));
            return exitCode;
        }

        private static bool ParseArguments(string[] args, out string slot, out string directory)
        {
            slot = directory = null;
            if (args.Length == 0 || args[0] != "quota" || args.Length % 2 == 0) return false;
            for (int i = 1; i < args.Length; i += 2)
            {
                string value = args[i + 1];
                if (args[i] == "--slot" && slot == null && ValidSlot(value.ToLowerInvariant()))
                    slot = value.ToLowerInvariant();
                else if (args[i] == "--data-dir" && directory == null && !String.IsNullOrWhiteSpace(value))
                    directory = value;
                else return false;
            }
            return true;
        }

        private static bool ValidSlot(string value)
        {
            return value != null && value.Length == 1 && value[0] >= 'a' && value[0] <= 'e';
        }

        private static SnapshotResult ReadSnapshot(JavaScriptSerializer json, string dataDirectory,
            out Dictionary<string, object> state)
        {
            state = null;
            if (dataDirectory.StartsWith(@"\\", StringComparison.Ordinal) || dataDirectory.StartsWith("//", StringComparison.Ordinal))
                return SnapshotResult.NonLocal;
            string directory;
            try { directory = Path.GetFullPath(dataDirectory); }
            catch (ArgumentException) { return SnapshotResult.NonLocal; }
            catch (NotSupportedException) { return SnapshotResult.NonLocal; }
            catch (PathTooLongException) { return SnapshotResult.NonLocal; }
            catch (SecurityException) { return SnapshotResult.Unreadable; }

            SnapshotResult result = SnapshotResult.Unreadable;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!LocalDataPath(directory)) return SnapshotResult.NonLocal;
                    string file = Path.Combine(directory, StatusFile);
                    FileAttributes attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return SnapshotResult.NonLocal;
                    if ((attributes & FileAttributes.Directory) != 0) return SnapshotResult.Invalid;
                    state = json.DeserializeObject(ReadStatusText(file)) as Dictionary<string, object>;
                    if (Get(state, "accounts") is object[]) return SnapshotResult.Ready;
                    result = SnapshotResult.Invalid;
                }
                catch (FileNotFoundException) { return SnapshotResult.Missing; }
                catch (DirectoryNotFoundException) { return SnapshotResult.Missing; }
                catch (UnauthorizedAccessException) { return SnapshotResult.Unreadable; }
                catch (SecurityException) { return SnapshotResult.Unreadable; }
                catch (IOException) { result = SnapshotResult.Unreadable; }
                catch (DecoderFallbackException) { result = SnapshotResult.Invalid; }
                catch (InvalidDataException) { result = SnapshotResult.Invalid; }
                catch (ArgumentException) { result = SnapshotResult.Invalid; }
                catch (InvalidOperationException) { result = SnapshotResult.Invalid; }
                catch (NotSupportedException) { return SnapshotResult.NonLocal; }
                if (attempt < 2) Thread.Sleep(25); // The tray rewrites the snapshot in place.
            }
            return result;
        }

        private static bool LocalDataPath(string directory)
        {
            string volume = Path.GetPathRoot(directory);
            if (volume == null || volume.Length != 3 || volume[1] != ':') return false;
            DriveType drive = new DriveInfo(volume).DriveType;
            if (drive == DriveType.NoRootDirectory) throw new DirectoryNotFoundException();
            if (drive == DriveType.Network || drive == DriveType.Unknown) return false;

            var parents = new Stack<DirectoryInfo>();
            for (var current = new DirectoryInfo(directory); current.Parent != null; current = current.Parent)
                parents.Push(current);
            // Walk root to leaf so a junction is rejected before touching any of its children.
            while (parents.Count > 0)
            {
                FileAttributes attributes = File.GetAttributes(parents.Pop().FullName);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if ((attributes & FileAttributes.Directory) == 0) throw new DirectoryNotFoundException();
            }
            return true;
        }

        private static string ReadStatusText(string file)
        {
            var bytes = new byte[MaxSnapshotBytes];
            int count = 0;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > bytes.Length) throw new InvalidDataException();
                while (count < bytes.Length)
                {
                    int read = stream.Read(bytes, count, bytes.Length - count);
                    if (read == 0) break;
                    count += read;
                }
                if (stream.Length > bytes.Length) throw new InvalidDataException();
            }
            int start = count >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            return Utf8.GetString(bytes, start, count - start);
        }

        private static List<QuotaAccountResult> ReadAccounts(Dictionary<string, object> state, DateTimeOffset now)
        {
            var source = (object[])Get(state, "accounts");
            if (source.Length > 5) return null;
            var accounts = new List<QuotaAccountResult>();
            var slots = new HashSet<string>(StringComparer.Ordinal);
            foreach (object item in source)
            {
                var row = item as Dictionary<string, object>;
                string slot = Get(row, "slot") as string;
                if (!ValidSlot(slot) || !slots.Add(slot)) return null;
                DateTimeOffset? lastRead = ParseTimestamp(Get(row, "lastSuccess"));
                string accountError = SafeReason(Get(row, "error"));
                bool separateTimestamps = row.ContainsKey("primaryLastSuccess") || row.ContainsKey("secondaryLastSuccess");
                var windows = new List<QuotaWindowResult>();
                AddWindow(windows, row, "primary", lastRead, separateTimestamps, accountError, now);
                AddWindow(windows, row, "secondary", lastRead, separateTimestamps, accountError, now);
                windows.Sort((left, right) => Nullable.Compare(left.windowMins, right.windowMins));
                bool anyFresh = windows.Exists(window => window.freshness == "fresh");
                QuotaWindowResult stale = windows.Find(window => window.freshness == "stale");
                accounts.Add(new QuotaAccountResult { slot = slot, plan = SafePlan(Get(row, "plan")),
                    lastSuccessUtc = lastRead.HasValue ? Timestamp(lastRead.Value) : null,
                    freshness = anyFresh ? (windows.TrueForAll(window => window.freshness == "fresh") ? "fresh" : "partial") :
                        stale != null ? "stale" : "unavailable",
                    reason = anyFresh ? null : (accountError ?? (stale != null ? stale.reason : windows.Count == 0 ? "no_quota_data" : windows[0].reason)),
                    windows = windows });
            }
            accounts.Sort((left, right) => StringComparer.Ordinal.Compare(left.slot, right.slot));
            return accounts;
        }

        private static void AddWindow(List<QuotaWindowResult> windows, Dictionary<string, object> account, string key,
            DateTimeOffset? accountRead, bool separateTimestamps, string accountError, DateTimeOffset now)
        {
            object raw = Get(account, key);
            if (raw == null) return; // Plans can legitimately omit one of the two windows.
            var window = raw as Dictionary<string, object>;
            double? minutes = Number(Get(window, "windowMins"));
            if (!(minutes > 0)) minutes = null;
            double? used = Number(Get(window, "used"));
            double? reset = Number(Get(window, "resetsAt"));
            DateTimeOffset? resetTime = reset > 0 && reset <= 253402300799 ? (DateTimeOffset?)UnixEpoch.AddSeconds(reset.Value) : null;
            DateTimeOffset? lastRead = separateTimestamps ? ParseTimestamp(Get(account, key + "LastSuccess")) : accountRead;
            string reason = account.ContainsKey(key + "Error") ? SafeReason(Get(account, key + "Error")) : accountError;
            bool hasQuota = minutes.HasValue && used >= 0 && used <= 100;
            if (!hasQuota) reason = reason ?? "no_quota_data";
            else if (reason == null)
            {
                if (resetTime.HasValue && (now - resetTime.Value).TotalSeconds >= ResetGraceSeconds) reason = "window_expired";
                else if (!lastRead.HasValue) reason = "sample_time_missing";
                else if (lastRead.Value > now) reason = "sample_time_in_future";
                else if ((now - lastRead.Value).TotalSeconds >= MaxAgeSeconds) reason = "refresh_delayed";
            }
            windows.Add(new QuotaWindowResult { kind = !minutes.HasValue ? "unknown" : minutes >= DayMinutes ? "long" : "short",
                windowMins = minutes, remainingPercent = hasQuota ? 100 - used : null,
                resetsAtUtc = resetTime.HasValue ? Timestamp(resetTime.Value) : null,
                lastSuccessUtc = lastRead.HasValue ? Timestamp(lastRead.Value) : null,
                freshness = !hasQuota ? "unavailable" : reason == null ? "fresh" : "stale", reason = reason });
        }

        private static Counts Count(List<QuotaAccountResult> accounts)
        {
            var count = new Counts { accounts = accounts.Count };
            foreach (QuotaAccountResult account in accounts)
            foreach (QuotaWindowResult window in account.windows)
            {
                count.windows++;
                if (window.freshness == "fresh") count.fresh++;
                else if (window.freshness == "stale") count.stale++;
                else count.unavailable++;
            }
            return count;
        }

        private static object Get(Dictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? value : null;
        }

        private static double? Number(object value)
        {
            if (!(value is int || value is long || value is decimal || value is double)) return null;
            double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return Double.IsNaN(number) || Double.IsInfinity(number) ? (double?)null : number;
        }

        private static string Timestamp(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
        }

        private static DateTimeOffset? ParseTimestamp(object value)
        {
            DateTimeOffset at;
            return DateTimeOffset.TryParseExact(value as string, TimestampFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at) ? (DateTimeOffset?)at : null;
        }

        private static string SafePlan(object raw)
        {
            string plan = (raw as string ?? "").ToLowerInvariant();
            switch (plan)
            {
                case "prolite": case "pro100": case "pro_100": return "pro_100";
                case "pro": case "pro200": case "pro_200": return "pro_200";
                case "promax": case "pro500": case "pro_500": return "pro_500";
                case "free": case "go": case "plus": case "team": case "business": case "enterprise": case "edu": return plan;
                default: return "unknown";
            }
        }

        private static string SafeReason(object raw)
        {
            if (raw != null && !(raw is string)) return "query_failed";
            string reason = raw as string;
            switch (reason)
            {
                case null: case "": return null;
                case "not_checked": case "network_unavailable": case "awaiting_reconnect": case "refresh_delayed":
                case "window_expired": case "window_unavailable": case "timeout": case "cancelled": case "identity_mismatch":
                case "not_connected": case "keyring_unavailable": case "busy": case "account_busy": case "store_busy":
                case "no_quota_data": case "server_error": case "invalid_response": case "node_start_failed":
                case "codex_launch_failed": case "codex_transport_closed": case "rate_limited": case "query_runtime_unavailable":
                case "auth_failed": case "client_error": return reason;
                default: return "query_failed";
            }
        }
    }
}
