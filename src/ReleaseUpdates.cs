using System;
using System.Diagnostics;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    internal static class PortableUpgrade
    {
        private static readonly string[] StableNames = { "额度显示器.exe", "CodexQuotaTray.exe" };

        internal static bool TryRun(string source)
        {
            Version incoming = Assembly.GetExecutingAssembly().GetName().Version;
            if (!IsReleaseName(Path.GetFileName(source), incoming)) return false;

            using (var guard = new Mutex(false, "CodexQuotaTrayPortableUpgrade"))
            {
                try { if (!guard.WaitOne(0)) return true; }
                catch (AbandonedMutexException) { }

                try
                {
                    using (Process active = FindRunning(null))
                    {
                        string activePath = active == null ? null : active.MainModule.FileName;
                        string target = ResolveTarget(source, activePath, ReadDesktopTargets());
                        if (target == null) return false;
                        if (activePath != null && !SamePath(activePath, target))
                            throw new IOException("Another copy of Codex Quota Tray is running from " + activePath);

                        Version previous = ReadVersion(target);
                        if (previous == null) throw new IOException("The target executable changed during update.");
                        bool patch = incoming == previous && IsOriginalBuild(target, previous);
                        if (incoming < previous || (incoming == previous && !patch))
                        {
                            StartTarget(target, "--settings");
                            return true;
                        }

                        using (Process running = FindRunning(target))
                            Replace(running, source, target, previous, Program.SettingsRequestName(new[] { "--exit" }),
                                sameVersionPatch: patch);
                        return true;
                    }
                }
                catch (Exception error)
                {
                    string language = L.Guess("auto");
                    string explanation = language == "zh" ? "更新未完成。请确认打开的是要升级的额度显示器。"
                        : language == "ja" ? "更新できませんでした。更新対象のアプリを確認してください。"
                        : "The update could not finish. Check which copy of Codex Quota Tray you want to update.";
                    MessageBox.Show(explanation + "\n\n" + error.Message, "Codex Quota Tray",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return true;
                }
                finally { guard.ReleaseMutex(); }
            }
        }

        // A manual download can replace only the initial public 1.9.76.0 binary.
        // Automatic updates, locally built copies and newer versions keep their normal rules.
        internal static bool IsOriginalBuild(string path, Version version)
        {
            if (version != new Version(1, 9, 76, 0) || ReadVersion(path) != version) return false;
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return file.Length == 4055552 && BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") ==
                    "D734147033F1CF685B43CFF758F97B3023BB5C804621AE90A76B41D8B6EAD76B";
        }

        internal static bool IsReleaseName(string name, Version version)
        {
            string prefix = "CodexQuotaTray-" + version;
            return Regex.IsMatch(name, "^" + Regex.Escape(prefix) + @"(?: ?\([1-9]\d*\))?\.exe$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        internal static string ResolveTarget(string source, string active, IEnumerable<string> desktopTargets)
        {
            string directory = Path.GetDirectoryName(source);
            if (!IsCandidate(active, source)) active = null;
            if (active != null && SamePath(Path.GetDirectoryName(active), directory)) return active;

            var linked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var linkedHere = new List<string>();
            foreach (string path in desktopTargets)
            {
                if (!IsCandidate(path, source) || !linked.Add(path)) continue;
                if (SamePath(Path.GetDirectoryName(path), directory)) linkedHere.Add(path);
            }
            if (linkedHere.Count > 0) return OnlyCandidate(linkedHere);

            var local = new List<string>();
            foreach (string name in StableNames)
            {
                string path = Path.Combine(directory, name);
                if (IsCandidate(path, source)) local.Add(path);
            }
            if (local.Count > 0) return OnlyCandidate(local);

            if (active != null) linked.Add(active);
            if (linked.Count > 0) return OnlyCandidate(linked);
            if (!File.Exists(Path.Combine(directory, "settings.txt")) &&
                !File.Exists(Path.Combine(directory, "multi-account-status.json"))) return null;

            foreach (string path in Directory.EnumerateFiles(directory, "CodexQuotaTray-*.exe"))
            {
                if (Regex.IsMatch(Path.GetFileName(path), @"^CodexQuotaTray-\d+(?:\.\d+){3}(?: ?\([1-9]\d*\))?\.exe$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && IsCandidate(path, source))
                    local.Add(path);
            }
            return OnlyCandidate(local);
        }

        private static string OnlyCandidate(IEnumerable<string> paths)
        {
            string selected = null;
            foreach (string path in paths)
            {
                if (selected != null)
                    throw new IOException("More than one copy was found. Open the copy you want to update, then run the download from its folder.");
                selected = path;
            }
            return selected;
        }

        private static IEnumerable<string> ReadDesktopTargets()
        {
            foreach (var shortcut in TrayContext.ReadDesktopShortcuts(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)))
                yield return shortcut.Value;
        }

        private static bool SamePath(string left, string right) { return String.Equals(left, right, StringComparison.OrdinalIgnoreCase); }

        private static bool IsCandidate(string path, string source)
        {
            return !SamePath(path, source) && ReadVersion(path) != null;
        }

        internal static Version ReadVersion(string path)
        {
            if (!File.Exists(path)) return null;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            Version version;
            return info.ProductName == "Codex Quota Tray" && Version.TryParse(info.FileVersion, out version)
                && version.Major >= 1 ? version : null;
        }

        private static Process FindRunning(string target, Version readyVersion = null, int? targetPid = null)
        {
            int session, id;
            using (Process current = Process.GetCurrentProcess()) { session = current.SessionId; id = current.Id; }
            Process match = null;
            Process[] processes = target == null ? Process.GetProcesses() : Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target));
            foreach (Process process in processes)
            {
                try
                {
                    if (match != null || process.Id == id || (targetPid.HasValue && process.Id != targetPid.Value) ||
                        process.SessionId != session) continue;
                    if (target == null)
                    {
                        string name = process.ProcessName;
                        if (!SamePath(name, "额度显示器") && !SamePath(name, "CodexQuotaTray") &&
                            !Regex.IsMatch(name, @"^CodexQuotaTray-[0-9]", RegexOptions.IgnoreCase)) continue;
                    }
                    string path = process.MainModule.FileName;
                    if (target == null ? ReadVersion(path) == null : !SamePath(path, target)) continue;
                    if (readyVersion != null && !HasStartupSignal(process, readyVersion)) continue;
                    match = process;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
                catch (IOException) { }
                finally { if (process != match) process.Dispose(); }
            }
            return match;
        }

        private static string StartupReadyName(int pid, Version version)
        {
            return "CodexQuotaTrayStartupReady-" + pid + "-" + version;
        }

        internal static EventWaitHandle SignalStartupReady()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                try
                {
                    return new EventWaitHandle(true, EventResetMode.ManualReset,
                        StartupReadyName(process.Id, typeof(PortableUpgrade).Assembly.GetName().Version));
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }
        }

        private static bool HasStartupSignal(Process process, Version version)
        {
            EventWaitHandle ready;
            if (!EventWaitHandle.TryOpenExisting(StartupReadyName(process.Id, version), out ready)) return false;
            using (ready) return ready.WaitOne(0) && !process.HasExited;
        }

        private static bool WaitForReadyInstance(string target, Version version, int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                using (Process match = FindRunning(target, version))
                    if (match != null) return true;
                if (elapsed.ElapsedMilliseconds >= milliseconds) return false;
                Thread.Sleep(50);
            } while (true);
        }

        private static bool StopTarget(Process process, Version previous, string exitSignal,
            string silentToken, ref bool requestedExit)
        {
            if (silentToken != null)
            {
                if (process == null || process.HasExited)
                    throw new IOException("The running copy could not authorize the silent update.");
                try
                {
                    if (!SilentUpdateHandoff.RequestExit(process, silentToken)) return false;
                }
                catch (WaitHandleCannotBeOpenedException error)
                {
                    throw new IOException("The running copy closed its silent update handoff.", error);
                }
                requestedExit = true;
                if (!process.WaitForExit(30000))
                    throw new IOException("The running version did not exit after approving the silent update.");
                return true;
            }
            if (process == null || process.HasExited) return true;
            EventWaitHandle exit;
            if (previous >= new Version(1, 8, 1, 0))
            {
                if (!EventWaitHandle.TryOpenExisting(exitSignal, out exit))
                {
                    if (process.HasExited) return true;
                    throw new IOException("The running version is not ready to accept an exit request.");
                }
                using (exit) exit.Set();
                requestedExit = true;
                if (!process.WaitForExit(30000))
                    throw new IOException("The running version did not respond to the exit request.");
                return true;
            }

            requestedExit = true;
            process.CloseMainWindow();
            if (process.WaitForExit(2200)) return true;
            process.Kill();
            if (!process.WaitForExit(6000)) throw new IOException("The old process did not exit.");
            return true;
        }

        private static void StartTarget(string target, string argument)
        {
            using (Process process = Process.Start(new ProcessStartInfo(target, argument) {
                WorkingDirectory = Path.GetDirectoryName(target), UseShellExecute = false }))
            {
                if (process == null || (argument == "--startup" && process.WaitForExit(1200)))
                    throw new IOException("Could not restart the updated executable.");
            }
        }

        private static void StartUpdatedTarget(string target, Version version)
        {
            if (WaitForReadyInstance(target, version, 0)) return;
            try { StartTarget(target, "--startup"); }
            catch (IOException)
            {
                // A launch from the fixed entry point may have won the single-instance race.
                if (!WaitForReadyInstance(target, version, 5000)) throw;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                if (!WaitForReadyInstance(target, version, 5000)) throw;
            }
        }

        internal static bool ApplyVerified(string source, string target, Version previous, ReleaseAsset expected,
            Action beforeRestart, Action onRollback = null, string silentToken = null)
        {
            if (expected == null) throw new ArgumentNullException("expected");
            using (var guard = new Mutex(false, "CodexQuotaTrayPortableUpgrade"))
            {
                try
                {
                    if (!guard.WaitOne(0)) throw new IOException("Another update is in progress.");
                }
                catch (AbandonedMutexException) { }
                try
                {
                    int pid;
                    int? targetPid = null;
                    if (silentToken != null)
                    {
                        if (!SilentUpdateHandoff.TryGetTargetPid(silentToken, out pid))
                            throw new ArgumentException("Invalid silent update handoff.", "silentToken");
                        targetPid = pid;
                    }
                    using (Process running = FindRunning(target, targetPid: targetPid))
                        return Replace(running, source, target, previous, Program.SettingsRequestName(new[] { "--exit" }),
                            beforeRestart, expected, onRollback, silentToken);
                }
                finally { guard.ReleaseMutex(); }
            }
        }

        internal static bool Replace(Process process, string source, string target, Version previous, string exitSignal,
            Action beforeRestart = null, ReleaseAsset expected = null, Action onRollback = null, string silentToken = null,
            bool sameVersionPatch = false)
        {
            string pending = target + "." + Guid.NewGuid().ToString("N") + ".update";
            string backup = pending + ".backup";
            bool requestedExit = false;
            bool canAcceptExisting = false;
            Version incoming = null;
            try
            {
                File.Copy(source, pending);
                using (var candidate = new FileStream(pending, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    incoming = ReadVersion(pending);
                    if (expected != null)
                    {
                        ReleaseUpdates.VerifyAsset(candidate, expected);
                        if (incoming != expected.Version)
                            throw new InvalidDataException("The staged EXE version does not match the release.");
                    }
                    if (sameVersionPatch && (incoming != previous || !IsOriginalBuild(target, previous)))
                        throw new IOException("The original installation changed before patching.");
                    if (!StopTarget(process, previous, exitSignal, silentToken, ref requestedExit)) return false;
                    if (ReadVersion(target) != previous || (sameVersionPatch && !IsOriginalBuild(target, previous)))
                        throw new IOException("The target executable changed during update.");
                }
                File.Replace(pending, target, backup);
                using (var installed = expected == null ? null : new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (installed != null) ReleaseUpdates.VerifyAsset(installed, expected);
                    canAcceptExisting = incoming != null;
                    if (beforeRestart != null) beforeRestart();
                    if (canAcceptExisting) StartUpdatedTarget(target, incoming);
                    else StartTarget(target, "--startup");
                }
            }
            catch (Exception error)
            {
                bool keepUpdated = canAcceptExisting && WaitForReadyInstance(target, incoming, 0);
                if (!keepUpdated)
                {
                    try
                    {
                        if (File.Exists(backup))
                        {
                            if (File.Exists(target)) File.Replace(backup, target, null);
                            else File.Move(backup, target);
                            // This also covers failure of the post-replacement hash check,
                            // before the new version has written its startup notice.
                            if (onRollback != null) onRollback();
                        }
                        if (requestedExit && process != null && process.HasExited && File.Exists(target))
                            StartTarget(target, "--startup");
                    }
                    catch (Exception restoreError)
                    {
                        keepUpdated = canAcceptExisting && File.Exists(backup) &&
                            WaitForReadyInstance(target, incoming, 5000);
                        if (!keepUpdated)
                            throw new IOException(error.Message + "\n" + restoreError.Message +
                                (File.Exists(backup) ? "\nBackup: " + backup : ""), error);
                    }
                }
                if (!keepUpdated) throw;
            }
            finally
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            RetainLatestBackup(target, backup);
            return true;
        }

        private const string BackupRecordHeader = "CodexQuotaTray automatic rollback backup v1:";
        private const string BackupRecordSuffix = ".owner";

        private static string BackupRecordPrefix(string backup)
        {
            return BackupRecordHeader + Path.GetFileName(backup) + "\n";
        }

        private static void RetainLatestBackup(string target, string backup)
        {
            string currentRecord = backup + BackupRecordSuffix;
            try
            {
                using (var bytes = File.OpenRead(backup))
                using (var record = new StreamWriter(new FileStream(currentRecord, FileMode.CreateNew)))
                    record.Write(BackupRecordPrefix(backup) + ReleaseUpdates.ComputeDigest(bytes));

                string targetName = Path.GetFileName(target);
                foreach (string record in Directory.EnumerateFiles(Path.GetDirectoryName(target),
                    targetName + ".*.update.backup" + BackupRecordSuffix))
                {
                    if (SamePath(currentRecord, record) ||
                        !Regex.IsMatch(Path.GetFileName(record), @"\A" + Regex.Escape(targetName) +
                            @"\.[0-9a-f]{32}\.update\.backup\.owner\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        continue;
                    PruneOwnedBackup(record);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void PruneOwnedBackup(string record)
        {
            string backup = record.Substring(0, record.Length - BackupRecordSuffix.Length);
            try
            {
                string prefix = BackupRecordPrefix(backup);
                if ((File.GetAttributes(record) & FileAttributes.ReparsePoint) != 0 ||
                    new FileInfo(record).Length != Encoding.UTF8.GetByteCount(prefix) + 64 ||
                    (File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0) return;
                string proof = File.ReadAllText(record);
                using (var bytes = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (proof != prefix + ReleaseUpdates.ComputeDigest(bytes)) return;
                    File.Delete(backup);
                }
                File.Delete(record);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class SilentUpdateHandoff : IDisposable
    {
        private const string Prefix = "CodexQuotaTraySilentExit-";
        private readonly EventWaitHandle request;
        private readonly EventWaitHandle accepted;
        private readonly EventWaitHandle deferred;
        internal readonly string Token;
        internal bool WasDeferred { get; private set; }

        internal SilentUpdateHandoff(int pid)
        {
            Token = pid.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            try
            {
                request = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + Token + "-request");
                accepted = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + Token + "-accept");
                deferred = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + Token + "-defer");
            }
            catch { Dispose(); throw; }
        }

        internal static bool TryGetTargetPid(string token, out int pid)
        {
            pid = 0;
            if (String.IsNullOrEmpty(token)) return false;
            int separator = token.IndexOf('-');
            Guid nonce;
            return separator > 0 && Int32.TryParse(token.Substring(0, separator),
                NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0 &&
                Guid.TryParseExact(token.Substring(separator + 1), "N", out nonce);
        }

        internal bool AcceptIfIdle(bool busy)
        {
            if (!request.WaitOne(0)) return false;
            if (busy)
            {
                WasDeferred = true;
                deferred.Set();
                return false;
            }
            accepted.Set();
            return true;
        }

        internal static bool RequestExit(Process target, string token)
        {
            using (var request = EventWaitHandle.OpenExisting(Prefix + token + "-request"))
            using (var accepted = EventWaitHandle.OpenExisting(Prefix + token + "-accept"))
            using (var deferred = EventWaitHandle.OpenExisting(Prefix + token + "-defer"))
            {
                request.Set();
                var reply = new WaitHandle[] { accepted, deferred };
                var elapsed = Stopwatch.StartNew();
                int result;
                do
                {
                    result = WaitHandle.WaitAny(reply, 200);
                    if (result != WaitHandle.WaitTimeout) return result == 0;
                    if (target.HasExited) throw new IOException("The running copy exited before authorizing the silent update.");
                } while (elapsed.ElapsedMilliseconds < 30000);
                if (result == WaitHandle.WaitTimeout)
                {
                    // Withdraw an unread request. If the tray already took it, finish reading its reply.
                    if (!request.WaitOne(0)) result = WaitHandle.WaitAny(reply, 5000);
                    if (result == WaitHandle.WaitTimeout)
                        throw new IOException("The running copy did not answer the silent update request.");
                }
                return result == 0;
            }
        }

        public void Dispose()
        {
            if (request != null) request.Dispose();
            if (accepted != null) accepted.Dispose();
            if (deferred != null) deferred.Dispose();
        }
    }

    internal enum UpdatePhase { Idle, Checking, Current, Available, Downloading, Installing, CheckFailed, InstallFailed }

    internal sealed class UpdateStatus
    {
        private const int CurrentNoticeMilliseconds = 15000;
        private readonly long createdAt = Stopwatch.GetTimestamp();
        internal readonly UpdatePhase Phase;
        internal readonly Version Version;
        internal readonly bool Manual;
        internal UpdateStatus(UpdatePhase phase, Version version = null, bool manual = false)
        { Phase = phase; Version = version; Manual = manual; }
        internal bool Busy { get { return Phase == UpdatePhase.Checking || Phase == UpdatePhase.Downloading || Phase == UpdatePhase.Installing; } }

        internal int CurrentNoticeRemaining(long now)
        {
            if (Phase != UpdatePhase.Current || !Manual) return 0;
            double elapsed = Math.Max(0, now - createdAt) * 1000.0 / Stopwatch.Frequency;
            return (int)Math.Max(0, Math.Ceiling(CurrentNoticeMilliseconds - elapsed));
        }
    }

    internal sealed class ReleaseAsset
    {
        internal Version Version;
        internal Uri Url;
        internal long Size;
        internal string Digest;
    }

    internal sealed class ReleaseUpdates
    {
        internal const string Repository = "Hatakuwatsuki/codex-quota-tray";
        internal const string HelperName = "QuotaDisplayUpdate.exe";
        internal const string UpdatedMarkerName = "release-updated.txt";
        internal static readonly TimeSpan AutomaticInterval = TimeSpan.FromHours(1);
        private const int MaxAssetSize = 32 * 1024 * 1024;
        private const int MaxMetadataSize = 256 * 1024;
        private readonly object gate = new object();
        private readonly string executable;
        private readonly string cache;
        private readonly string notice;
        private readonly Action<string> log;
        private readonly Version current;
        private readonly Func<Version, ReleaseAsset> checkLatest;
        private readonly Action<ReleaseAsset, string> downloadRelease;
        private UpdateStatus state = new UpdateStatus(UpdatePhase.Idle);
        private DateTime lastCheck;
        private ReleaseAsset asset;
        private Version lastNotified;
        private readonly Func<DateTime> utcNow;
        private DateTime retryAt, serverNotBefore;
        private int networkFailures;
        private StagedUpdate staged;
        private bool installRechecked;
        private long installWindow;
        private bool autoDownloading;
        private bool autoInstalled;
        private SilentUpdateHandoff silentHandoff;

        internal ReleaseUpdates(string executable, string root, Action<string> log,
            Func<Version, ReleaseAsset> checkLatest = null, Action<ReleaseAsset, string> downloadRelease = null,
            Func<DateTime> utcNow = null)
        {
            this.executable = executable;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.checkLatest = checkLatest ?? CheckLatest;
            this.downloadRelease = downloadRelease ?? delegate(ReleaseAsset selected, string file) { Download(selected, file); };
            cache = Path.Combine(root, ".release-update");
            notice = Path.Combine(root, "release-notified.txt");
            current = typeof(ReleaseUpdates).Assembly.GetName().Version;
            try { if (File.Exists(notice)) Version.TryParse(File.ReadAllText(notice).Trim(), out lastNotified); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal UpdateStatus State { get { lock (gate) return state; } }

        internal static bool IsCheckDue(bool busy, bool manual, DateTime last, DateTime now)
        {
            return !busy && (manual || now < last || now - last >= AutomaticInterval);
        }

        internal void Check(bool manual)
        {
            lock (gate)
            {
                DateTime now = utcNow();
                if (state.Busy || now < serverNotBefore) return;
                if (!manual && retryAt != DateTime.MinValue && now >= lastCheck)
                {
                    if (now < retryAt) return;
                }
                else if (!IsCheckDue(state.Busy, manual, lastCheck, now)) return;
                QueueCheck(manual, false);
            }
        }

        // The release endpoint and the asset host can both ask us to wait.
        internal static DateTime RetryLimit(WebHeaderCollection headers, DateTime now)
        {
            DateTime limit = DateTime.MinValue;
            string after = headers["Retry-After"];
            int seconds;
            DateTime date;
            if (Int32.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                limit = now.AddSeconds(seconds);
            else if (DateTime.TryParseExact(after, "r", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date))
                limit = date;
            long reset;
            if (headers["X-RateLimit-Remaining"] == "0" &&
                Int64.TryParse(headers["X-RateLimit-Reset"], NumberStyles.None, CultureInfo.InvariantCulture, out reset) &&
                reset <= 253402300799L)
            {
                DateTime until = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(reset);
                if (until > limit) limit = until;
            }
            return limit > now ? limit : DateTime.MinValue;
        }

        // Called under gate. A failed download must go through a fresh release
        // check before another attempt, including when the version is unchanged.
        private void ScheduleRetry(Exception error)
        {
            var web = error as WebException;
            if (web == null && !(error is EndOfStreamException)) return;
            DateTime now = utcNow();
            using (var response = web == null ? null : web.Response as HttpWebResponse)
            {
                if (response != null)
                {
                    serverNotBefore = RetryLimit(response.Headers, now);
                    int code = (int)response.StatusCode;
                    if (code < 500 && code != 403 && code != 408 && code != 429 && serverNotBefore <= now) return;
                }
            }
            networkFailures = Math.Min(4, networkFailures + 1);
            retryAt = now.AddMinutes(networkFailures == 1 ? 5 : networkFailures == 2 ? 15 : networkFailures == 3 ? 30 : 60);
            if (retryAt < serverNotBefore) retryAt = serverNotBefore;
        }

        internal void RecheckBeforeAutoInstall(bool autoEnabled, bool uiBusy)
        {
            lock (gate)
            {
                if (!autoEnabled || uiBusy)
                {
                    installWindow++;
                    installRechecked = false;
                    return;
                }
                if (!installRechecked && HasInstallCandidate(autoEnabled, uiBusy)) QueueCheck(false, true);
            }
        }

        private void QueueCheck(bool manual, bool forInstall)
        {
            long checkWindow = installWindow;
            installRechecked = false;
            lastCheck = utcNow();
            retryAt = DateTime.MinValue;
            state = new UpdateStatus(UpdatePhase.Checking);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ReleaseAsset available = checkLatest(current);
                    bool rolledBack = available != null && File.Exists(RollbackMarker(cache, available));
                    StagedUpdate reusable = StagedUpdate.Recover(cache, rolledBack ? null : available);
                    lock (gate)
                    {
                        if (available == null || !MatchesRelease(asset, available) || forInstall)
                            networkFailures = 0;
                        staged = reusable;
                        installRechecked = forInstall && checkWindow == installWindow && reusable != null;
                        asset = available;
                        state = available == null ? new UpdateStatus(UpdatePhase.Current, null, manual)
                            : new UpdateStatus(rolledBack ? UpdatePhase.InstallFailed : UpdatePhase.Available, available.Version);
                    }
                }
                catch (Exception error)
                {
                    Report(error);
                    lock (gate)
                    {
                        ScheduleRetry(error);
                        state = asset == null ? new UpdateStatus(UpdatePhase.CheckFailed)
                            : new UpdateStatus(UpdatePhase.CheckFailed, asset.Version);
                    }
                }
            });
        }

        internal Version TakeNotification()
        {
            Version found;
            lock (gate)
            {
                if (state.Phase != UpdatePhase.Available || asset == null ||
                    (lastNotified != null && asset.Version <= lastNotified)) return null;
                lastNotified = found = asset.Version;
            }
            try { File.WriteAllText(notice, found.ToString()); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return found;
        }

        internal static Version ConsumeUpdatedVersion(string root, Version runningVersion)
        {
            if (String.IsNullOrEmpty(root)) return null;
            string mark = Path.Combine(root, UpdatedMarkerName);
            if (!File.Exists(mark)) return null;
            try
            {
                string raw = File.ReadAllText(mark).Trim();
                File.Delete(mark);
                Version parsed;
                return Version.TryParse(raw, out parsed) && parsed == runningVersion ? parsed : null;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        internal static bool ShouldStartAutoDownload(bool autoEnabled, UpdateStatus status, ReleaseAsset available,
            ReleaseAsset staged, bool downloading, bool installed)
        {
            return autoEnabled && !downloading && !installed && status != null && !status.Busy &&
                status.Phase == UpdatePhase.Available && available != null &&
                !MatchesRelease(staged, available);
        }

        internal static bool CanRunAutoInstall(bool autoEnabled, bool uiBusy, UpdateStatus status,
            Version currentVersion, ReleaseAsset available, ReleaseAsset staged, string file, bool downloading, bool installed)
        {
            return autoEnabled && !uiBusy && !downloading && !installed && status != null &&
                status.Phase == UpdatePhase.Available && MatchesRelease(staged, available) &&
                currentVersion != null && staged.Version > currentVersion && status.Version == available.Version &&
                !String.IsNullOrEmpty(file) && File.Exists(file);
        }

        private static bool MatchesRelease(ReleaseAsset left, ReleaseAsset right)
        {
            return left != null && right != null && left.Version == right.Version && left.Size == right.Size &&
                String.Equals(left.Digest, right.Digest, StringComparison.OrdinalIgnoreCase);
        }

        private sealed class StagedUpdate
        {
            private const string FolderPrefix = "staged-";
            private const string RecordHeader = "CodexQuotaTray staged update v1";
            private const string RecordName = "owner.txt";
            private const int MaxRecordSize = 256;
            private readonly string folder;
            internal readonly string PackageFile;
            internal readonly string PartialFile;
            internal readonly ReleaseAsset Asset;

            private StagedUpdate(string folder, ReleaseAsset asset)
            {
                this.folder = folder;
                PackageFile = Path.Combine(folder, "package.exe");
                PartialFile = Path.Combine(folder, "download.part");
                Asset = asset;
            }

            private static bool IsOwnedDirectory(string path)
            {
                return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) ==
                    FileAttributes.Directory;
            }

            internal static bool IsRegularFile(string path)
            {
                return File.Exists(path) &&
                    (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
            }

            internal static StagedUpdate Create(string cache, ReleaseAsset asset)
            {
                cache = Path.GetFullPath(cache);
                Directory.CreateDirectory(cache);
                if (!IsOwnedDirectory(cache)) throw new IOException("The update cache is a redirected directory.");
                string name = FolderPrefix + Guid.NewGuid().ToString("N");
                string folder = Path.Combine(cache, name);
                Directory.CreateDirectory(folder);
                if (!IsOwnedDirectory(folder)) throw new IOException("The staging directory is redirected.");
                using (var stream = new FileStream(Path.Combine(folder, RecordName), FileMode.CreateNew))
                using (var writer = new StreamWriter(stream))
                {
                    writer.WriteLine(RecordHeader);
                    writer.WriteLine(name);
                    writer.WriteLine(asset.Version);
                    writer.WriteLine(asset.Size.ToString(CultureInfo.InvariantCulture));
                    writer.WriteLine(asset.Digest);
                }
                return new StagedUpdate(folder, asset);
            }

            internal static StagedUpdate Open(string cache, string folder)
            {
                cache = Path.GetFullPath(cache);
                if (String.IsNullOrEmpty(folder) ||
                    !String.Equals(Path.GetDirectoryName(folder), cache, StringComparison.OrdinalIgnoreCase)) return null;
                string name = Path.GetFileName(folder);
                Guid id;
                if (!name.StartsWith(FolderPrefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name.Substring(FolderPrefix.Length), "N", out id)) return null;
                try
                {
                    string record = Path.Combine(folder, RecordName);
                    if (!IsOwnedDirectory(cache) || !IsOwnedDirectory(folder) || !IsRegularFile(record) ||
                        new FileInfo(record).Length > MaxRecordSize) return null;
                    string[] lines = File.ReadAllLines(record);
                    Version version;
                    long size;
                    if (lines.Length != 5 || lines[0] != RecordHeader || lines[1] != name ||
                        !Version.TryParse(lines[2], out version) || version.Revision < 0 ||
                        !Int64.TryParse(lines[3], NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
                        size <= 0 || size > MaxAssetSize || !IsDigest(lines[4])) return null;
                    return new StagedUpdate(folder, new ReleaseAsset { Version = version, Size = size, Digest = lines[4] });
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }

            internal static StagedUpdate Recover(string cache, ReleaseAsset available, bool includePartial = false)
            {
                StagedUpdate reusable = null, partial = null;
                long retained = 0;
                try
                {
                    cache = Path.GetFullPath(cache);
                    if (!Directory.Exists(cache) || !IsOwnedDirectory(cache)) return null;
                    foreach (string folder in Directory.EnumerateDirectories(cache, FolderPrefix + "*"))
                    {
                        StagedUpdate candidate = Open(cache, folder);
                        if (candidate == null) continue;
                        if (reusable == null && MatchesRelease(candidate.Asset, available))
                        {
                            if (candidate.CanReuse())
                            {
                                reusable = candidate;
                                if (partial != null) partial.Discard();
                                continue;
                            }
                            if (!File.Exists(candidate.PackageFile) && IsRegularFile(candidate.PartialFile))
                            {
                                long length = new FileInfo(candidate.PartialFile).Length;
                                if (length > retained && length <= available.Size)
                                {
                                    if (partial != null) partial.Discard();
                                    partial = candidate;
                                    retained = length;
                                    continue;
                                }
                            }
                        }
                        candidate.Discard();
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return reusable ?? (includePartial ? partial : null);
            }

            // Only a fully checked package can be returned to an installer.
            // Both manual and silent downloads use the same owned staging area.
            internal static StagedUpdate Acquire(string cache, ReleaseAsset selected, Action<ReleaseAsset, string> download)
            {
                StagedUpdate pending = Recover(cache, selected, true) ?? Create(cache, selected);
                if (pending.CanReuse()) return pending;
                try
                {
                    download(selected, pending.PartialFile);
                    pending.Complete();
                    return pending;
                }
                catch (InvalidDataException)
                {
                    pending.Discard();
                    throw;
                }
            }

            private bool CanReuse()
            {
                try
                {
                    if (!IsRegularFile(PackageFile)) return false;
                    using (var bytes = File.OpenRead(PackageFile)) VerifyAsset(bytes, Asset);
                    return true;
                }
                catch (InvalidDataException) { return false; }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }

            internal void Complete()
            {
                if (!IsRegularFile(PartialFile)) throw new IOException("The staged download is missing or redirected.");
                using (var bytes = File.OpenRead(PartialFile)) VerifyAsset(bytes, Asset);
                File.Move(PartialFile, PackageFile);
            }

            private static bool CanRemove(string path)
            {
                try { return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0; }
                catch (FileNotFoundException) { return true; }
            }

            internal void Discard()
            {
                try
                {
                    StagedUpdate registered = Open(Path.GetDirectoryName(folder), folder);
                    if (registered == null || !MatchesRelease(Asset, registered.Asset)) return;
                    if (!CanRemove(PackageFile) || !CanRemove(PartialFile)) return;
                    File.Delete(PackageFile);
                    File.Delete(PartialFile);
                    File.Delete(Path.Combine(folder, RecordName));
                    Directory.Delete(folder);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private bool HasInstallCandidate(bool autoEnabled, bool uiBusy)
        {
            return CanRunAutoInstall(autoEnabled, uiBusy, state, current, asset,
                staged == null ? null : staged.Asset, staged == null ? null : staged.PackageFile, autoDownloading, autoInstalled);
        }

        internal void StartAutoDownload(bool autoEnabled)
        {
            ReleaseAsset selected;
            lock (gate)
            {
                if (!ShouldStartAutoDownload(autoEnabled, state, asset,
                    staged == null ? null : staged.Asset, autoDownloading, autoInstalled))
                    return;
                selected = asset;
                autoDownloading = true;
                state = new UpdateStatus(UpdatePhase.Downloading, selected.Version);
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                StagedUpdate pending = null;
                try
                {
                    pending = StagedUpdate.Acquire(cache, selected, downloadRelease);
                    lock (gate)
                    {
                        autoDownloading = false;
                        networkFailures = 0;
                        staged = pending;
                        state = new UpdateStatus(UpdatePhase.Available, selected.Version);
                    }
                }
                catch (Exception error)
                {
                    Report(error);
                    lock (gate)
                    {
                        autoDownloading = false;
                        ScheduleRetry(error);
                        state = new UpdateStatus(UpdatePhase.InstallFailed, selected.Version);
                    }
                }
            });
        }

        internal bool AcceptSilentExitIfIdle(bool busy)
        {
            lock (gate) return silentHandoff != null && silentHandoff.AcceptIfIdle(busy);
        }

        internal bool TryAutoInstall(bool autoEnabled, bool uiBusy)
        {
            ReleaseAsset selected;
            StagedUpdate pending;
            lock (gate)
            {
                if (!installRechecked || !HasInstallCandidate(autoEnabled, uiBusy))
                    return false;
                installRechecked = false;
                autoInstalled = true;
                pending = staged;
                selected = pending.Asset;
                state = new UpdateStatus(UpdatePhase.Installing, selected.Version);
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool deferred = false;
                try
                {
                    Directory.CreateDirectory(cache);
                    if ((File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("The update cache is a redirected directory.");
                    string helper = Path.Combine(cache, HelperName);
                    File.Copy(executable, helper, true);
                    using (Process currentProcess = Process.GetCurrentProcess())
                    using (var handoff = new SilentUpdateHandoff(currentProcess.Id))
                    {
                        lock (gate) silentHandoff = handoff;
                        try
                        {
                            string arguments = "--update-silent \"" + executable + "\" \"" + pending.PackageFile + "\" " +
                                selected.Version + " " + selected.Size.ToString(CultureInfo.InvariantCulture) + " " +
                                selected.Digest + " " + handoff.Token;
                            using (Process next = Process.Start(new ProcessStartInfo(helper, arguments)
                                { WorkingDirectory = cache, UseShellExecute = false }))
                            {
                                if (next == null) throw new IOException("Could not start the silent update.");
                                next.WaitForExit();
                                lock (gate) deferred = handoff.WasDeferred && File.Exists(pending.PackageFile);
                                if (!deferred)
                                    throw new IOException("The update closed before the running copy was replaced.");
                            }
                        }
                        finally { lock (gate) silentHandoff = null; }
                    }
                }
                catch (Exception error) { Report(error); }
                finally
                {
                    lock (gate)
                    {
                        autoInstalled = false;
                        if (!deferred)
                        {
                            staged = null;
                        }
                        state = new UpdateStatus(deferred ? UpdatePhase.Available : UpdatePhase.InstallFailed, selected.Version);
                    }
                }
            });
            return true;
        }

        private static string RollbackMarker(string directory, ReleaseAsset asset)
        {
            return Path.Combine(directory, "rolled-back-" + asset.Digest.ToLowerInvariant());
        }

        // A binary that could not start after replacement must not cause a
        // restart loop. A different digest or a manual install is still allowed.
        internal static void MarkRolledBack(string directory, ReleaseAsset asset)
        {
            try
            {
                if (!IsDigest(asset.Digest) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                using (File.Open(RollbackMarker(directory, asset), FileMode.CreateNew, FileAccess.Write)) { }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void RunSilent(string helper, string target, string file, string versionText, string sizeText,
            string digest, string silentToken)
        {
            Version nextVersion;
            long size;
            int targetPid;
            if (String.IsNullOrEmpty(helper) || String.IsNullOrEmpty(target) || String.IsNullOrEmpty(file) ||
                !SilentUpdateHandoff.TryGetTargetPid(silentToken, out targetPid) ||
                !Version.TryParse(versionText, out nextVersion) ||
                !Int64.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
                size <= 0 || size > MaxAssetSize || !IsDigest(digest))
                return;
            Version previous = Path.IsPathRooted(target) ? PortableUpgrade.ReadVersion(target) : null;
            if (Path.GetFileName(helper) != HelperName || previous == null ||
                previous != typeof(ReleaseUpdates).Assembly.GetName().Version || nextVersion <= previous)
                return;
            string directory = Path.GetDirectoryName(helper);
            string rootDir = Path.GetDirectoryName(directory);
            string updatedMark = Path.Combine(rootDir, UpdatedMarkerName);
            bool marked = false;
            try
            {
                string fullFile = Path.GetFullPath(file);
                var expected = new ReleaseAsset { Version = nextVersion, Size = size, Digest = digest };
                StagedUpdate registered = StagedUpdate.Open(directory, Path.GetDirectoryName(fullFile));
                if (registered == null || !String.Equals(registered.PackageFile, fullFile, StringComparison.OrdinalIgnoreCase) ||
                    !MatchesRelease(registered.Asset, expected) || !StagedUpdate.IsRegularFile(fullFile)) return;
                bool installed = PortableUpgrade.ApplyVerified(fullFile, target, previous, expected, delegate
                {
                    marked = true;
                    try { File.WriteAllText(updatedMark, nextVersion.ToString()); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }, delegate
                {
                    MarkRolledBack(directory, expected);
                    if (marked) DeleteDownload(updatedMark);
                }, silentToken);
                if (installed) registered.Discard();
            }
            catch (Exception error)
            {
                try { File.AppendAllText(Path.Combine(rootDir, "tray.log"), DateTime.Now.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                    " GitHub 更新：" + error.Message + Environment.NewLine); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal void Install()
        {
            ReleaseAsset selected;
            lock (gate)
            {
                if (state.Busy || asset == null) return;
                selected = asset;
                state = new UpdateStatus(UpdatePhase.Downloading, selected.Version);
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Directory.CreateDirectory(cache);
                    if ((File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("The update cache is a redirected directory.");
                    string helper = Path.Combine(cache, HelperName);
                    File.Copy(executable, helper, true);
                    using (Process next = Process.Start(new ProcessStartInfo(helper, "--update-window \"" + executable + "\"")
                        { WorkingDirectory = cache, UseShellExecute = false }))
                    {
                        if (next == null) throw new IOException("Could not start the update.");
                        next.WaitForExit();
                        // A successful handoff has already closed this process.
                        throw new IOException("The update closed before the running copy was replaced.");
                    }
                }
                catch (Exception error)
                {
                    Report(error);
                    lock (gate) state = new UpdateStatus(UpdatePhase.InstallFailed, selected.Version);
                }
            });
        }

        private void Report(Exception error)
        {
            if (log != null) log("GitHub 更新：" + error.Message);
        }

        internal static void DeleteDownload(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void RunWindow(string helper, string target)
        {
            Version previous = Path.IsPathRooted(target) ? PortableUpgrade.ReadVersion(target) : null;
            if (Path.GetFileName(helper) != HelperName || previous != typeof(ReleaseUpdates).Assembly.GetName().Version) return;
            string directory = Path.GetDirectoryName(helper);
            AppSettings settings = AppSettings.Load(Path.GetDirectoryName(directory));
            L.AutoDetect();
            if (settings.language != "auto") L.Lang = settings.language;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            UiTheme.Set(settings.theme);
            using (var restart = new ManualResetEvent(false))
            using (var dialog = new ReleaseUpdateDialog())
            {
                dialog.Shown += delegate
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            ReleaseAsset selected = CheckLatest(previous);
                            if (selected == null) throw new IOException(L.T("未找到可以应用的更新。"));
                            dialog.Post(delegate { dialog.SetDownloading(selected.Version, 0); });
                            StagedUpdate pending = StagedUpdate.Acquire(directory, selected, delegate(ReleaseAsset asset, string path)
                            {
                                Download(asset, path, percent => dialog.Post(delegate { dialog.SetDownloading(asset.Version, percent); }));
                            });
                            dialog.Post(dialog.SetInstalling);
                            bool installed = PortableUpgrade.ApplyVerified(pending.PackageFile, target, previous, selected, delegate
                            {
                                dialog.Post(delegate { dialog.SetComplete(selected.Version, delegate { restart.Set(); }); });
                                restart.WaitOne();
                            });
                            if (installed) pending.Discard();
                            dialog.Post(dialog.Finish);
                        }
                        catch (Exception error)
                        {
                            dialog.Post(delegate { dialog.SetFailure(error.Message); });
                        }
                    });
                };
                Application.Run(dialog);
            }
        }

        internal static ReleaseAsset CheckLatest(Version current)
        {
            Uri url = new Uri("https://api.github.com/repos/" + Repository + "/releases/latest");
            HttpWebRequest request = Request(url);
            request.Accept = "application/vnd.github+json";
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (var json = new MemoryStream())
            {
                CopyBounded(stream, json, MaxMetadataSize);
                return ParseRelease(Encoding.UTF8.GetString(json.ToArray()), current);
            }
        }

        internal static ReleaseAsset ParseRelease(string json, Version current)
        {
            ReleaseDto release = new JavaScriptSerializer().Deserialize<ReleaseDto>(json);
            Version version;
            if (release == null || release.draft || release.prerelease ||
                String.IsNullOrEmpty(release.tag_name) || release.tag_name[0] != 'v' ||
                !Version.TryParse(release.tag_name.Substring(1), out version) || version.Revision < 0 ||
                release.tag_name != "v" + version)
                throw new InvalidDataException("The public release has an unexpected version tag.");
            if (version <= current) return null;

            string name = "CodexQuotaTray-" + version + ".exe";
            Uri expected = new Uri("https://github.com/" + Repository + "/releases/download/" + release.tag_name + "/" + name);
            foreach (AssetDto file in release.assets ?? new AssetDto[0])
            {
                if (file == null || file.name != name) continue;
                if (file.state != "uploaded" || file.size <= 0 || file.size > MaxAssetSize ||
                    !String.Equals(file.browser_download_url, expected.AbsoluteUri, StringComparison.OrdinalIgnoreCase) ||
                    file.digest == null || !file.digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                    !IsDigest(file.digest.Substring(7)))
                    break;
                return new ReleaseAsset { Version = version, Url = expected, Size = file.size, Digest = file.digest.Substring(7) };
            }
            throw new InvalidDataException("The public release does not contain a verifiable EXE.");
        }

        internal static void Download(ReleaseAsset selected, string path, Action<int> progress = null)
        {
            bool resume = StagedUpdate.IsRegularFile(path);
            using (var file = new FileStream(path, resume ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (file.Length < selected.Size)
                {
                    if (progress != null) progress((int)(file.Length * 100 / selected.Size));
                    using (HttpWebResponse response = OpenDownload(selected.Url, file.Length, selected.Size))
                    using (Stream source = response.GetResponseStream())
                        ReceiveAsset(selected, file, source, response.StatusCode, response.ContentLength,
                            response.Headers["Content-Range"], progress);
                }
                file.Position = 0;
                VerifyAsset(file, selected);
            }
            if (PortableUpgrade.ReadVersion(path) != selected.Version)
                throw new InvalidDataException("The downloaded EXE version does not match the release.");
            if (progress != null) progress(100);
        }

        internal static bool MatchesRange(string range, long offset, long total)
        {
            string expected = String.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}", offset, total - 1, total);
            return String.Equals(range, expected, StringComparison.OrdinalIgnoreCase);
        }

        internal static void ReceiveAsset(ReleaseAsset selected, Stream file, Stream source, HttpStatusCode status,
            long contentLength, string range, Action<int> progress = null)
        {
            long start = file.Length;
            if (status == HttpStatusCode.PartialContent)
            {
                if (!MatchesRange(range, start, selected.Size))
                    throw new IOException("Unexpected release byte range.");
            }
            else if (status == HttpStatusCode.OK) start = 0;
            else throw new IOException("Unexpected release download response.");
            if (contentLength >= 0 && contentLength != selected.Size - start)
                throw new IOException("The release response size does not match.");
            // A server ignoring Range returns 200 and a fresh copy, never a tail.
            if (start == 0) file.SetLength(0);
            file.Position = start;
            int previous = -1;
            CopyBounded(source, file, selected.Size - start, delegate(long bytes)
            {
                int percent = (int)Math.Min(99, (start + bytes) * 100 / selected.Size);
                if (progress == null || percent == previous) return;
                previous = percent;
                progress(percent);
            });
            if (file.Length < selected.Size) throw new EndOfStreamException("The release download was interrupted.");
        }

        internal static void VerifyAsset(Stream file, ReleaseAsset selected)
        {
            if (file.Length != selected.Size) throw new InvalidDataException("The release download is incomplete.");
            if (!String.Equals(ComputeDigest(file), selected.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The release download failed its SHA-256 check.");
        }

        internal static string ComputeDigest(Stream file)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        private static bool IsDigest(string digest)
        {
            return digest != null && Regex.IsMatch(digest, @"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
        }

        private static HttpWebResponse OpenDownload(Uri url, long start, long total)
        {
            for (int hop = 0; hop < 5; hop++)
            {
                var request = Request(url);
                if (start > 0) request.AddRange((int)start);
                HttpWebResponse response;
                try { response = (HttpWebResponse)request.GetResponse(); }
                catch (WebException error)
                {
                    var rejected = error.Response as HttpWebResponse;
                    if (start == 0 || rejected == null || (int)rejected.StatusCode != 416) throw;
                    rejected.Close();
                    start = 0;
                    continue;
                }
                if (start > 0 && response.StatusCode == HttpStatusCode.PartialContent &&
                    (!MatchesRange(response.Headers["Content-Range"], start, total) ||
                     (response.ContentLength >= 0 && response.ContentLength != total - start)))
                {
                    // An inconsistent CDN range must not trap the next retry on the same offset.
                    response.Close();
                    start = 0;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.PartialContent)
                    return response;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    Uri next;
                    if ((status != 301 && status != 302 && status != 303 && status != 307 && status != 308) ||
                        !Uri.TryCreate(url, response.Headers[HttpResponseHeader.Location], out next) ||
                        !IsAssetHost(next))
                        throw new IOException("Unexpected release download redirect.");
                    url = next;
                }
            }
            throw new IOException("Too many release download redirects.");
        }

        internal static bool IsAssetHost(Uri url)
        {
            return url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && String.IsNullOrEmpty(url.UserInfo) &&
                (url.Host == "release-assets.githubusercontent.com" || url.Host == "objects.githubusercontent.com");
        }

        private static HttpWebRequest Request(Uri url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2 under .NET Framework 4
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "CodexQuotaTray";
            request.Timeout = 15000;
            request.ReadWriteTimeout = 15000;
            request.AllowAutoRedirect = false;
            return request;
        }

        private static void CopyBounded(Stream source, Stream target, long max, Action<long> progress = null)
        {
            var buffer = new byte[32768];
            long total = 0;
            while (true)
            {
                int bytes;
                try { bytes = source.Read(buffer, 0, buffer.Length); }
                catch (IOException error) { throw new WebException("Release transfer interrupted.", error, WebExceptionStatus.ReceiveFailure, null); }
                if (bytes == 0) break;
                total += bytes;
                if (total > max) throw new InvalidDataException("The release response exceeded its expected size.");
                target.Write(buffer, 0, bytes);
                if (progress != null) progress(total);
            }
        }

        private sealed class ReleaseDto
        {
            public string tag_name { get; set; }
            public bool draft { get; set; }
            public bool prerelease { get; set; }
            public AssetDto[] assets { get; set; }
        }

        private sealed class AssetDto
        {
            public string name { get; set; }
            public string state { get; set; }
            public string browser_download_url { get; set; }
            public string digest { get; set; }
            public long size { get; set; }
        }
    }
}
