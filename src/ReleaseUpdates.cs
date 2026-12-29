using System;
using System.Diagnostics;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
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
        private static readonly Version FirstBetaSeries = new Version(1, 9, 77, 0);

        internal static bool TryRun(string source)
        {
            Version incoming = Assembly.GetExecutingAssembly().GetName().Version;
            if (!IsReleaseName(Path.GetFileName(source), incoming) || !IsReleaseBuild(source, incoming)) return false;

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
                        bool patch = incoming == previous && CanPatch(target, source, previous);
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

        // The two public binaries shipped before release stamps existed. Recognize
        // only these exact bytes when bootstrapping via a manual download.
        internal static bool IsOriginalBuild(string path, Version version)
        {
            if (version != new Version(1, 9, 76, 0) || ReadVersion(path) != version) return false;
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                string digest = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
                return IsOriginalDigest(digest);
            }
        }

        internal static bool IsOriginalDigest(string digest)
        {
            return String.Equals(digest, "D734147033F1CF685B43CFF758F97B3023BB5C804621AE90A76B41D8B6EAD76B", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(digest, "76528AB6E17A9B36017E3B88CDC42070C4E91939D0BD11DDC4B75B819908A4CD", StringComparison.OrdinalIgnoreCase);
        }

        internal static DateTime ReleaseTime(string file)
        {
            const string prefix = "Codex Quota Tray | Release UTC ";
            if (String.IsNullOrEmpty(file) || !File.Exists(file)) return DateTime.MinValue;
            string value = FileVersionInfo.GetVersionInfo(file).Comments;
            DateTime time;
            return value != null && value.StartsWith(prefix, StringComparison.Ordinal) &&
                DateTime.TryParseExact(value.Substring(prefix.Length), "o", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out time) && time.Kind == DateTimeKind.Utc
                ? time : DateTime.MinValue;
        }

        internal static bool IsReleaseVersion(Version version)
        {
            // Preserve historical four-part releases, including 1.9.76.1.
            return version != null && version.Revision >= 0 &&
                (version.Revision == 0 || version < FirstBetaSeries);
        }

        internal static bool IsReleaseBuild(string path, Version version)
        {
            return IsReleaseVersion(version) && ReadVersion(path) == version &&
                FileVersionInfo.GetVersionInfo(path).ProductVersion == version.ToString() &&
                (version < FirstBetaSeries || ReleaseTime(path) != DateTime.MinValue);
        }

        internal static bool IsBetaBuild(string path, Version version)
        {
            if (version == null || version < FirstBetaSeries || version.Revision != 0 || ReadVersion(path) != version ||
                ReleaseTime(path) != DateTime.MinValue) return false;
            string product = FileVersionInfo.GetVersionInfo(path).ProductVersion;
            string prefix = version.ToString(3) + " beta ";
            int number;
            return product != null && product.StartsWith(prefix, StringComparison.Ordinal) &&
                Int32.TryParse(product.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                number > 0 && product == prefix + number.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool CanPatch(string target, string source, Version version)
        {
            if (!IsReleaseBuild(source, version) || ReadVersion(target) != version) return false;
            DateTime previous = ReleaseTime(target);
            // A local Beta has no public stamp. Promotion still requires a stamped
            // source, and must not opt ordinary unstamped builds into patching.
            return ReleaseTime(source) > previous &&
                (previous != DateTime.MinValue || IsBetaBuild(target, version) || IsOriginalBuild(target, version));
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
            try
            {
                if (!EventWaitHandle.TryOpenExisting(StartupReadyName(process.Id, version), out ready)) return false;
            }
            catch (UnauthorizedAccessException) { return false; }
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

        private sealed class StartupTimeoutException : IOException
        {
            internal readonly int ChildId;
            internal StartupTimeoutException(int childId)
                : base("The updated executable did not signal startup readiness in time.")
            { ChildId = childId; }
        }

        private static void StartTarget(string target, string argument, Version readyVersion = null)
        {
            using (Process process = Process.Start(new ProcessStartInfo(target, argument) {
                WorkingDirectory = Path.GetDirectoryName(target), UseShellExecute = false }))
            {
                var elapsed = Stopwatch.StartNew();
                // Keep the early crash check, including for backups that predate the ready event.
                if (process == null || (argument == "--startup" && process.WaitForExit(1200)))
                    throw new IOException("Could not restart the updated executable.");
                if (readyVersion == null) return;

                // Only the launched process can prove its own startup here. A timeout is
                // not permission to terminate a slow copy or signal the shared exit event.
                while (!HasStartupSignal(process, readyVersion))
                {
                    if (elapsed.ElapsedMilliseconds >= 15000)
                        throw new StartupTimeoutException(process.Id);
                    if (process.WaitForExit(50))
                        throw new IOException("The updated executable exited before it was ready.");
                }
            }
        }

        private static void StartUpdatedTarget(string target, Version version)
        {
            if (WaitForReadyInstance(target, version, 0)) return;
            try { StartTarget(target, "--startup", version); }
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
            if (expected.Version < previous) throw new InvalidDataException("Cannot install an older version.");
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
                            beforeRestart, expected, onRollback, silentToken, expected.Version == previous);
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
                    if (incoming == null || incoming < previous ||
                        (incoming > previous && !IsReleaseBuild(pending, incoming)) ||
                        (incoming == previous && !sameVersionPatch &&
                            FileVersionInfo.GetVersionInfo(pending).ProductVersion != incoming.ToString()))
                        throw new InvalidDataException("The staged EXE is not an eligible release.");
                    if (sameVersionPatch && (incoming != previous || !CanPatch(target, pending, previous) ||
                        (expected != null && !ReleaseUpdates.SameAsRunningBuild(target))))
                        throw new IOException("The original installation changed before patching.");
                    if (!StopTarget(process, previous, exitSignal, silentToken, ref requestedExit)) return false;
                    if (ReadVersion(target) != previous || (sameVersionPatch && (!CanPatch(target, pending, previous) ||
                        (expected != null && !ReleaseUpdates.SameAsRunningBuild(target)))))
                        throw new IOException("The target executable changed during update.");
                }
                File.Replace(pending, target, backup);
                using (var installed = expected == null ? null : new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (installed != null) ReleaseUpdates.VerifyAsset(installed, expected);
                    canAcceptExisting = true;
                    if (beforeRestart != null) beforeRestart();
                    StartUpdatedTarget(target, incoming);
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
                        {
                            // A timed-out child may still own the singleton while unwinding.
                            // Wait only for that launch. Never stop a competing instance.
                            var timeout = error as StartupTimeoutException;
                            using (Process child = timeout == null ? null : FindRunning(target, targetPid: timeout.ChildId))
                                if (child != null && !child.WaitForExit(5000))
                                    throw new IOException("The previous executable was restored. Reopen it after the pending startup exits.");
                            StartTarget(target, "--startup");
                        }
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

    internal static class ResultNotice
    {
        internal static int RemainingMilliseconds(long createdAt, long now)
        {
            double elapsed = Math.Max(0, now - createdAt) * 1000.0 / Stopwatch.Frequency;
            return (int)Math.Max(0, Math.Ceiling(15000 - elapsed));
        }
    }

    internal sealed class UpdateStatus
    {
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
            return ResultNotice.RemainingMilliseconds(createdAt, now);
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
        private const string Releases = "https://github.com/" + Repository + "/releases/";
        private const string PageCheckVariable = "CODEX_QUOTA_TRAY_RELEASE_PAGE";
        private const string WaitVariable = "CODEX_QUOTA_TRAY_UPDATE_WAIT";
        private static long apiNotBeforeTicks;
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
        private string lastNotifiedDigest;
        private readonly Func<DateTime> utcNow;
        private DateTime retryAt, serverNotBefore;
        private int networkFailures; // Release checks, independent of package transfers.
        private int downloadFailures;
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
            try
            {
                if (File.Exists(notice))
                {
                    string[] lines = File.ReadAllLines(notice);
                    if (lines.Length > 0) Version.TryParse(lines[0].Trim(), out lastNotified);
                    if (lines.Length == 2 && IsDigest(lines[1])) lastNotifiedDigest = lines[1];
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Settings offers an install button whenever a version is present. Keep the
        // actual candidate, but suppress that action until the server permits it.
        private static readonly UpdateStatus WaitingToInstall = new UpdateStatus(UpdatePhase.InstallFailed);
        private static readonly UpdateStatus WaitingToCheck = new UpdateStatus(UpdatePhase.CheckFailed);
        internal UpdateStatus State
        {
            get
            {
                lock (gate)
                {
                    if (state.Version == null || utcNow() >= serverNotBefore) return state;
                    if (state.Phase == UpdatePhase.CheckFailed) return WaitingToCheck;
                    return state.Phase == UpdatePhase.InstallFailed ? WaitingToInstall : state;
                }
            }
        }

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

        private static DateTime ServerDeadline(int code, WebHeaderCollection headers, DateTime now)
        {
            DateTime until = RetryLimit(headers, now);
            return (code == 403 || code == 429) && until <= now ? now.AddMinutes(1) : until;
        }

        // Called under gate. A failed download must go through a fresh release
        // check before another attempt, including when the version is unchanged.
        private void ScheduleRetry(Exception error, ref int failures)
        {
            var web = error as WebException;
            if (web == null && !(error is EndOfStreamException)) return;
            DateTime now = utcNow();
            using (var response = web == null ? null : web.Response as HttpWebResponse)
            {
                if (response != null)
                {
                    int code = (int)response.StatusCode;
                    serverNotBefore = ServerDeadline(code, response.Headers, now);
                    if (code < 500 && code != 403 && code != 408 && code != 429 && serverNotBefore <= now) return;
                }
            }
            failures = Math.Min(4, failures + 1);
            retryAt = now.AddMinutes(failures == 1 ? 5 : failures == 2 ? 15 : failures == 3 ? 30 : 60);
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
                        networkFailures = 0;
                        if (!MatchesRelease(asset, available) || reusable != null)
                            downloadFailures = 0;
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
                        ScheduleRetry(error, ref networkFailures);
                        state = asset == null ? new UpdateStatus(UpdatePhase.CheckFailed)
                            : new UpdateStatus(UpdatePhase.CheckFailed, asset.Version);
                    }
                }
            });
        }

        internal Version TakeNotification()
        {
            Version found;
            string digest;
            lock (gate)
            {
                if (state.Phase != UpdatePhase.Available || asset == null ||
                    (lastNotified != null && (asset.Version < lastNotified ||
                    (asset.Version == lastNotified && String.Equals(asset.Digest, lastNotifiedDigest,
                        StringComparison.OrdinalIgnoreCase))))) return null;
                lastNotified = found = asset.Version;
                lastNotifiedDigest = digest = asset.Digest;
            }
            try { File.WriteAllLines(notice, new[] { found.ToString(), digest }); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return found;
        }

        internal static Version ConsumeUpdatedVersion(string root, Version runningVersion)
        {
            bool patch;
            return ConsumeUpdatedVersion(root, runningVersion, out patch);
        }

        internal static Version ConsumeUpdatedVersion(string root, Version runningVersion, out bool patch)
        {
            patch = false;
            if (String.IsNullOrEmpty(root)) return null;
            string mark = Path.Combine(root, UpdatedMarkerName);
            if (!File.Exists(mark)) return null;
            try
            {
                string raw = File.ReadAllText(mark).Trim();
                patch = raw.StartsWith("patch ", StringComparison.Ordinal);
                if (patch) raw = raw.Substring(6);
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

        // Read our own EXE only on the background check. The helper is a byte
        // copy of this binary; a changed installation must not be overwritten.
        private static readonly string RunningFile = typeof(ReleaseUpdates).Assembly.Location;
        private static readonly Lazy<DateTime> BuildTime = new Lazy<DateTime>(() => PortableUpgrade.ReleaseTime(RunningFile));
        private static readonly Lazy<bool> RunningBeta = new Lazy<bool>(() =>
            PortableUpgrade.IsBetaBuild(RunningFile, typeof(ReleaseUpdates).Assembly.GetName().Version));
        private static readonly Lazy<string> RunningDigest = new Lazy<string>(delegate
        {
            using (var file = File.OpenRead(RunningFile)) return ComputeDigest(file);
        });

        internal static bool SameAsRunningBuild(string target)
        {
            using (var file = File.OpenRead(target))
                return String.Equals(ComputeDigest(file), RunningDigest.Value, StringComparison.OrdinalIgnoreCase);
        }

        private static bool AcceptVersion(Version current, Version offered)
        {
            return PortableUpgrade.IsReleaseVersion(offered) && (offered > current || (offered == current &&
                current == typeof(ReleaseUpdates).Assembly.GetName().Version &&
                (BuildTime.Value != DateTime.MinValue || RunningBeta.Value)));
        }

        // The HTML fallback can serve a cached asset without its upload time.
        // Ignore a stale digest only after verifying the actual package bytes.
        private static volatile string staleDigest;

        private static bool DifferentBuild(Version current, Version offered, string digest)
        {
            return offered != current || (!PortableUpgrade.IsOriginalDigest(digest) &&
                !String.Equals(staleDigest, digest, StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(RunningDigest.Value, digest, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool CanRunAutoInstall(bool autoEnabled, bool uiBusy, UpdateStatus status,
            Version currentVersion, ReleaseAsset available, ReleaseAsset staged, string file, bool downloading, bool installed)
        {
            return autoEnabled && !uiBusy && !downloading && !installed && status != null &&
                status.Phase == UpdatePhase.Available && MatchesRelease(staged, available) &&
                currentVersion != null && AcceptVersion(currentVersion, staged.Version) &&
                DifferentBuild(currentVersion, staged.Version, staged.Digest) && status.Version == available.Version &&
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

            private void VerifyPackage(string path)
            {
                using (var bytes = File.OpenRead(path))
                {
                    VerifyAsset(bytes, Asset);
                    // Recovered downloads can predate the current download checks.
                    if (PortableUpgrade.IsBetaBuild(path, Asset.Version))
                        throw new InvalidDataException("A Beta cannot be installed from the release channel.");
                    if (Asset.Version == typeof(ReleaseUpdates).Assembly.GetName().Version &&
                        !PortableUpgrade.CanPatch(RunningFile, path, Asset.Version))
                    {
                        staleDigest = Asset.Digest;
                        throw new InvalidDataException("The downloaded patch is not newer than this build.");
                    }
                }
            }

            private bool CanReuse()
            {
                try
                {
                    if (!IsRegularFile(PackageFile)) return false;
                    VerifyPackage(PackageFile);
                    return true;
                }
                catch (InvalidDataException) { return false; }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }

            internal void Complete()
            {
                if (!IsRegularFile(PartialFile)) throw new IOException("The staged download is missing or redirected.");
                VerifyPackage(PartialFile);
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
                        downloadFailures = 0;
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
                        if (selected.Version == current && String.Equals(staleDigest, selected.Digest, StringComparison.OrdinalIgnoreCase))
                        {
                            asset = null;
                            state = new UpdateStatus(UpdatePhase.Current);
                            return;
                        }
                        ScheduleRetry(error, ref downloadFailures);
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
                previous != typeof(ReleaseUpdates).Assembly.GetName().Version || !AcceptVersion(previous, nextVersion) ||
                !DifferentBuild(previous, nextVersion, digest))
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
                    try { File.WriteAllText(updatedMark, (nextVersion == previous && !RunningBeta.Value ? "patch " : "") + nextVersion); }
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
                if (state.Busy || asset == null || utcNow() < serverNotBefore) return;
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
                    var start = new ProcessStartInfo(helper, "--update-window \"" + executable + "\"")
                        { WorkingDirectory = cache, UseShellExecute = false };
                    // The manual helper rechecks in a separate process. Do not spend another API request.
                    start.EnvironmentVariables[PageCheckVariable] = ApiPaused() ? "1" : "0";
                    // One per invocation. The helper writes an absolute UTC deadline before
                    // showing the error, so time spent reading it counts toward the wait.
                    string channel = @"Local\CqtWait-" + Guid.NewGuid().ToString("N");
                    start.EnvironmentVariables[WaitVariable] = channel;
                    using (var wait = MemoryMappedFile.CreateNew(channel, sizeof(long)))
                    using (Process next = Process.Start(start))
                    {
                        if (next == null) throw new IOException("Could not start the update.");
                        next.WaitForExit();
                        using (var view = wait.CreateViewAccessor(0, sizeof(long), MemoryMappedFileAccess.Read))
                        {
                            DateTime until = new DateTime(view.ReadInt64(0), DateTimeKind.Utc);
                            if (until != DateTime.MinValue)
                            {
                                lock (gate)
                                {
                                    if (until > serverNotBefore && until > utcNow())
                                        retryAt = serverNotBefore = until;
                                    state = new UpdateStatus(UpdatePhase.InstallFailed, selected.Version);
                                }
                                if (log != null) log("GitHub 更新：服务器要求等待至 " + until.ToString("o"));
                                return;
                            }
                        }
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

        internal static string ManualWaitMessage(int code, WebHeaderCollection headers, DateTime now)
        {
            DateTime until = ServerDeadline(code, headers, now);
            if (until <= now) return null;
            string channel = Environment.GetEnvironmentVariable(WaitVariable);
            if (channel != null && channel.StartsWith(@"Local\CqtWait-", StringComparison.Ordinal))
            {
                try
                {
                    using (var wait = MemoryMappedFile.OpenExisting(channel, MemoryMappedFileRights.Write))
                    using (var view = wait.CreateViewAccessor(0, sizeof(long), MemoryMappedFileAccess.Write))
                        view.Write(0, until.Ticks);
                }
                catch (FileNotFoundException) { } // The parent has already exited.
            }
            string time = until.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return "HTTP " + code + "\r\n" + (L.Lang == "en" ? "Try again after " + time + "." :
                L.Lang == "ja" ? time + " 以降に再試行してください。" : "请在 " + time + " 后重试。");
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
                            ReleaseAsset selected = Environment.GetEnvironmentVariable(PageCheckVariable) == "1"
                                ? CheckReleasePage(previous) : CheckLatest(previous);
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
                            var web = error as WebException;
                            string message = null;
                            using (var response = web == null ? null : web.Response as HttpWebResponse)
                                if (response != null)
                                    message = ManualWaitMessage((int)response.StatusCode, response.Headers, DateTime.UtcNow);
                            dialog.Post(delegate { dialog.SetFailure(message ?? error.Message); });
                        }
                    });
                };
                Application.Run(dialog);
            }
        }

        private static bool ApiPaused()
        {
            return DateTime.UtcNow.Ticks < Interlocked.Read(ref apiNotBeforeTicks);
        }

        internal static bool IsApiQuotaExhausted(HttpStatusCode status, WebHeaderCollection headers, DateTime now)
        {
            return status == HttpStatusCode.Forbidden && headers["Retry-After"] == null &&
                headers["X-RateLimit-Resource"] == "core" && RetryLimit(headers, now) > now;
        }

        internal static ReleaseAsset CheckLatest(Version current)
        {
            if (ApiPaused()) return CheckReleasePage(current);
            Uri url = new Uri("https://api.github.com/repos/" + Repository + "/releases/latest");
            HttpWebRequest request = Request(url);
            request.Accept = "application/vnd.github+json";
            HttpWebResponse response;
            try { response = GetReleaseResponse(request); }
            catch (WebException error)
            {
                var denied = error.Response as HttpWebResponse;
                DateTime now = DateTime.UtcNow;
                if (denied == null || !IsApiQuotaExhausted(denied.StatusCode, denied.Headers, now)) throw;
                // Only the REST core quota is exhausted. Retry-After and other denials go to ScheduleRetry.
                Interlocked.Exchange(ref apiNotBeforeTicks, RetryLimit(denied.Headers, now).Ticks);
                denied.Close();
                return CheckReleasePage(current);
            }
            using (response)
            {
                if (response.Headers["X-RateLimit-Remaining"] == "0")
                    Interlocked.Exchange(ref apiNotBeforeTicks, RetryLimit(response.Headers, DateTime.UtcNow).Ticks);
                return ParseRelease(ReadMetadata(response), current);
            }
        }

        private static string ReadMetadata(HttpWebResponse response)
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Unexpected release response.");
            using (Stream stream = response.GetResponseStream())
            using (var data = new MemoryStream())
            {
                CopyBounded(stream, data, MaxMetadataSize);
                return new UTF8Encoding(false, true).GetString(data.ToArray());
            }
        }

        internal static Version LatestRedirect(HttpStatusCode status, string location)
        {
            const string prefix = Releases + "tag/";
            if (status != HttpStatusCode.Found || location == null || !location.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected latest release redirect.");
            return ReleaseVersion(location.Substring(prefix.Length));
        }

        internal static ReleaseAsset CheckReleasePage(Version current)
        {
            Version version;
            var request = Request(new Uri(Releases + "latest"));
            using (HttpWebResponse response = GetReleaseResponse(request))
                version = LatestRedirect(response.StatusCode, response.Headers[HttpResponseHeader.Location]);
            if (!AcceptVersion(current, version)) return null;

            string tag = "v" + version;
            string name = "CodexQuotaTray-" + version + ".exe";
            Uri url = new Uri(Releases + "download/" + tag + "/" + name);
            request = Request(new Uri(Releases + "expanded_assets/" + tag));
            request.Accept = "text/html";
            string digest;
            using (HttpWebResponse response = GetReleaseResponse(request))
                digest = PageDigest(ReadMetadata(response), url);
            if (!DifferentBuild(current, version, digest)) return null;
            // The page rounds MB. Ask the same allowlisted download chain for the exact byte count.
            using (HttpWebResponse head = OpenDownload(url, 0, 0, true))
            {
                if (head.StatusCode != HttpStatusCode.OK || !IsAssetHost(head.ResponseUri) ||
                    !ValidAssetSize(head.ContentLength) || !String.IsNullOrEmpty(head.ContentEncoding))
                    throw new InvalidDataException("Unexpected release asset length.");
                return new ReleaseAsset { Version = version, Url = url, Size = head.ContentLength, Digest = digest };
            }
        }

        internal static string PageDigest(string html, Uri expected)
        {
            // Match the exact download and its checksum inside one complete asset row only.
            string href = "href=\"" + expected.AbsolutePath + "\"";
            string digest = null;
            int start = -1;
            Match list = Regex.Match(html, @"<ul\b[^<>]*>");
            int end = html.IndexOf("</ul>", StringComparison.Ordinal);
            if (!list.Success || end < list.Index + list.Length)
                throw new InvalidDataException("Missing release asset list.");
            foreach (Match tag in Regex.Matches(html, @"</?li\b[^<>]*>"))
            {
                bool closing = tag.Value == "</li>";
                if (tag.Index < list.Index || tag.Index >= end || closing != (start >= 0))
                    throw new InvalidDataException("Malformed release asset list.");
                if (!closing) { start = tag.Index + tag.Length; continue; }
                string row = html.Substring(start, tag.Index - start);
                start = -1;
                if (!row.Contains(href)) continue;
                MatchCollection links = Regex.Matches(row, @"<a\s[^<>]*>");
                MatchCollection hashes = Regex.Matches(row, @"<span\b[^<>]*>sha256:([^<]*)</span>");
                MatchCollection copies = Regex.Matches(row, @"<clipboard-copy\s[^<>]*>");
                if (digest != null || links.Count != 1 || !links[0].Value.Contains(" " + href) ||
                    Regex.Matches(links[0].Value, @"\shref\s*=").Count != 1 || hashes.Count != 1 || copies.Count != 1)
                    throw new InvalidDataException("Ambiguous release asset.");
                digest = hashes[0].Groups[1].Value;
                if (!IsDigest(digest) || !copies[0].Value.Contains(" value=\"sha256:" + digest + "\""))
                    throw new InvalidDataException("Inconsistent release digest.");
            }
            if (start >= 0 || digest == null)
                throw new InvalidDataException("Missing release asset or digest.");
            return digest;
        }

        private static Version ReleaseVersion(string tag)
        {
            Version version;
            if (String.IsNullOrEmpty(tag) || tag[0] != 'v' ||
                !Version.TryParse(tag.Substring(1), out version) || !PortableUpgrade.IsReleaseVersion(version) || tag != "v" + version)
                throw new InvalidDataException("The public release has an unexpected version tag.");
            return version;
        }

        internal static ReleaseAsset ParseRelease(string json, Version current)
        {
            ReleaseDto release = new JavaScriptSerializer().Deserialize<ReleaseDto>(json);
            if (release == null || release.draft || release.prerelease)
                throw new InvalidDataException("Unexpected public release.");
            Version version = ReleaseVersion(release.tag_name);
            if (!AcceptVersion(current, version)) return null;

            string name = "CodexQuotaTray-" + version + ".exe";
            Uri expected = new Uri(Releases + "download/" + release.tag_name + "/" + name);
            foreach (AssetDto file in release.assets ?? new AssetDto[0])
            {
                if (file == null || file.name != name) continue;
                if (file.state != "uploaded" || !ValidAssetSize(file.size) ||
                    !String.Equals(file.browser_download_url, expected.AbsoluteUri, StringComparison.OrdinalIgnoreCase) ||
                    file.digest == null || !file.digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                    !IsDigest(file.digest.Substring(7)))
                    break;
                string digest = file.digest.Substring(7);
                if (!DifferentBuild(current, version, digest)) return null;
                DateTime uploaded;
                if (version == current && DateTime.TryParse(file.created_at, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out uploaded) &&
                    uploaded.AddSeconds(1) <= BuildTime.Value) return null;
                return new ReleaseAsset { Version = version, Url = expected, Size = file.size, Digest = digest };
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
            if (!PortableUpgrade.IsReleaseBuild(path, selected.Version))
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

        internal static bool ValidAssetSize(long size)
        {
            return size > 0 && size <= MaxAssetSize;
        }

        private static bool IsDigest(string digest)
        {
            return digest != null && Regex.IsMatch(digest, @"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
        }

        private static HttpWebResponse OpenDownload(Uri url, long start, long total, bool head = false)
        {
            for (int hop = 0; hop < 5; hop++)
            {
                var request = Request(url);
                if (head) request.Method = "HEAD";
                if (start > 0) request.AddRange((int)start);
                HttpWebResponse response;
                try { response = GetReleaseResponse(request); }
                catch (WebException error)
                {
                    var rejected = error.Response as HttpWebResponse;
                    if (start == 0 || rejected == null || (int)rejected.StatusCode != 416 ||
                        rejected.Headers["Retry-After"] != null) throw;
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

        private static HttpWebResponse GetReleaseResponse(HttpWebRequest request)
        {
            var response = (HttpWebResponse)request.GetResponse();
            // A redirect can also specify a delay. Leave the response for ScheduleRetry.
            if (response.Headers["Retry-After"] != null && RetryLimit(response.Headers, DateTime.UtcNow) != DateTime.MinValue)
                throw new WebException("GitHub requested a delay.", null, WebExceptionStatus.ProtocolError, response);
            return response;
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
            public string created_at { get; set; }
            public string digest { get; set; }
            public long size { get; set; }
        }
    }
}
