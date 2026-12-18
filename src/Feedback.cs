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
        readonly Queue<string> events = new Queue<string>();
        const int Limit = 80;
        const string Stamp = "yyyy-MM-ddTHH:mm:ssZ";
        static readonly HashSet<string> Operations = new HashSet<string>(
            "startup list query login discover bind-current confirm cancel unbind retry update".Split(' '));

        internal FeedbackJournal(string root)
        {
            file = Path.Combine(root, "events.txt");
            accounts = Path.Combine(Path.GetDirectoryName(root), "accounts");
            try
            {
                using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(input))
                {
                    if (input.Length > 16384) return;
                    for (int i = 0; i < Limit && !reader.EndOfStream; i++)
                    {
                        string line = reader.ReadLine();
                        if (line == null || line.Length > 90) continue;
                        string[] parts = line.Split(' ');
                        DateTime date;
                        if (parts.Length == 4 && DateTime.TryParseExact(parts[0], Stamp, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out date) && Operations.Contains(parts[1]) &&
                            Regex.IsMatch(parts[2], @"\A[a-e-]\z") &&
                            (parts[3] == "ok" || MultiAccountController.SafeCode(parts[3]) == parts[3]))
                            events.Enqueue(line);
                    }
                }
            }
            catch (Exception) { } // The diagnostic file is optional.
        }

        internal void Record(string operation, string slot, bool ok, string code)
        {
            if (!Operations.Contains(operation)) return;
            string line = DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture) + " " + operation + " " +
                (DisplayPolicy.ValidSlot(slot) ? slot : "-") + " " + (ok ? "ok" : MultiAccountController.SafeCode(code));
            lock (events)
            {
                if (events.Count >= Limit) events.Dequeue();
                events.Enqueue(line);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var output = new StreamWriter(stream)) foreach (string entry in events) output.WriteLine(entry);
                        if (File.Exists(file)) File.Replace(tmp, file, null);
                        else File.Move(tmp, file);
                    }
                    finally { File.Delete(tmp); }
                }
                catch (Exception) { } // Keep the in-memory history when storage is unavailable.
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
            string s = Regex.Replace((text ?? "").Trim(), @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\u202a-\u202e\u2066-\u2069]", "");
            if (s.Length > 2000) s = s.Substring(0, 2000);
            if (s.Length > 0 && Char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1);
            s = Regex.Replace(s, @"(?i)(?:https?://|[a-z]:[\\/]|\\\\|(?:authorization|cookie|password|access_token|refresh_token|id_token|api[_-]?key|bearer|密码|密钥)[""'\s:=：]+)[^\r\n]*", "[…]");
            s = Regex.Replace(s, @"[^\s@]+@[^\s@]+|(?i:sk-[\w-]+)|[a-zA-Z0-9_+/=-]{28,}", "[…]");
            return s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        }

        // A read-only probe for older installs that have no event journal yet.
        string LockOperation()
        {
            string dir = Path.Combine(accounts, ".lock");
            if (Probe(accounts) != "directory" || Probe(dir) != "directory") return "-";
            try
            {
                string owner = Path.Combine(dir, "owner.json");
                if (Probe(owner) != "file") return "unknown";
                using (var stream = File.OpenRead(owner))
                using (var reader = new StreamReader(stream))
                {
                    if (stream.Length > 4096) return "unknown";
                    var parser = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = 4096, RecursionLimit = 5 };
                    var fields = parser.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                    string op = fields["command"] as string;
                    if (!Operations.Contains(op)) return "unknown";
                    return op + (fields["childPid"] == null ? "/no-child-id" : "/child-id");
                }
            }
            catch (Exception) { return "unknown"; }
        }

        // Snapshot once per dialog, not on each keystroke.
        internal Func<string,string> Preview()
        {
            var info = new StringBuilder();
            info.AppendLine("CodexQuotaTray " + Application.ProductVersion + " | Windows " + Environment.OSVersion.Version +
                " | " + (Environment.Is64BitOperatingSystem ? "64" : "32") + " bit | CLR " + Environment.Version);
            info.AppendLine("UTC " + DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture));
            info.AppendLine("accounts=" + Probe(accounts) + " bindings=" + Probe(Path.Combine(accounts, "accounts.json")) +
                " lock=" + Probe(Path.Combine(accounts, ".lock")) + " owner=" + LockOperation() +
                " recovery=" + Probe(Path.Combine(accounts, ".lock-recovery")));
            lock (events) foreach (string entry in events) info.AppendLine(entry);
            string snapshot = info.ToString();
            string title = L.Lang == "ja" ? "診断ログ" : L.Lang == "en" ? "Diagnostic log" : "诊断日志";
            return delegate(string text) {
                string description = Clean(text);
                return (description.Length == 0 ? "" : description + "\r\n\r\n") + title + "\r\n" + snapshot;
            };
        }
    }
}
