// ============================================================
//  Codex 额度显示器（Windows 通知区域 / 托盘）
//
//  显示四样东西：5 小时额度、7 天额度，以及两者各自什么时候恢复。
//  悬停图标看数字；右键菜单：刷新 / 设置 / 退出。
//  注意：网关模式不随正式版发布（见项目书 2.0），切模式用桌面上的独立脚本。
//
//  数据来源：已确认绑定的 accounts.js -> codex app-server -> account/rateLimits/read
//  编译：csc /target:winexe（见 rebuild.ps1）
// ============================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Codex Quota Tray")]
[assembly: AssemblyProduct("Codex Quota Tray")]
#if !QUOTA_PUBLIC_RELEASE
[assembly: AssemblyDescription("Shows ChatGPT / Codex 5-hour and 7-day quota in the notification area")]
#endif
[assembly: AssemblyVersion(QuotaTrayApp.Program.ProductVersion)]
[assembly: AssemblyFileVersion(QuotaTrayApp.Program.ProductVersion)]
[assembly: AssemblyInformationalVersion(QuotaTrayApp.Program.DisplayVersion)]

namespace QuotaTrayApp
{
    internal static class Program
    {
        internal const string ProductVersion = "1.9.78.0";
#if QUOTA_BETA
        internal const string DisplayVersion = BetaBuild.DisplayVersion;
        internal static readonly bool IsBeta = true;
#else
        internal const string DisplayVersion = ProductVersion;
        internal static readonly bool IsBeta = false;
#endif

        // Identify distinct local builds even if the owner keeps the same beta number.
        internal static readonly string BuildId = typeof(Program).Module.ModuleVersionId.ToString("N");

        // A launch shortcut has its own cached ICO. If Explorer groups our windows
        // under that shortcut it can keep the launch image despite later WM_SETICONs.
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        internal const string LiveTaskbarId = "Hatakuwatsuki.CodexQuotaTray.LiveGauge";

        internal static bool UseLiveTaskbarIcon(string appId = LiveTaskbarId)
        {
            try { return SetCurrentProcessExplicitAppUserModelID(appId) >= 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            internal uint Size;
            internal IntPtr Reserved, Desktop, Title;
            internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
            internal ushort ShowWindow, ReservedSize;
            internal IntPtr ReservedData, Input, Output, Error;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetStartupInfoW", ExactSpelling = true)]
        private static extern void GetStartupInfo(out StartupInfo info);

        // Explorer can retain a shortcut's launch frame even after WM_SETICON and an explicit
        // AppID. On cold shortcut launch only, start the real window without that link metadata.
        // --settings skips this branch; the normal mutex still owns all account and tray work.
        internal static bool StartUnlinkedSettings(string mutexName)
        {
            const uint StartTitleIsLinkName = 0x800;
            StartupInfo info;
            GetStartupInfo(out info);
            if ((info.Flags & StartTitleIsLinkName) == 0) return false;
            try
            {
                Mutex running;
                if (Mutex.TryOpenExisting(mutexName, out running))
                {
                    running.Dispose();
                    return false;
                }
                using (Process child = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--settings")
                    { UseShellExecute = false }))
                    return child != null;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static string SettingsRequestName(string[] args)
        {
            string arg = args == null || args.Length == 0 ? "--settings" : args[0];
            switch (arg)
            {
                case "--settings": return "CodexQuotaTraySettingsRequest";
                case "--display-settings": return "CodexQuotaTrayDisplayRequest";
                case "--connect-accounts": return "CodexQuotaTrayAccountsRequest";
                case "--quota-details": return "CodexQuotaTrayDetailsRequest";
                case "--exit": return "CodexQuotaTrayExitRequest";
                case "--test-group-ui": return "CodexQuotaTrayGroupTestRequest";
                default: return null;
            }
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);

        private static int CheckAccountPaths()
        {
            try
            {
                string[] paths;
                using (var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                    paths = new JavaScriptSerializer().Deserialize<string[]>(input.ReadToEnd());
                foreach (string path in paths)
                {
                    if (!Path.IsPathRooted(path)) return 4;
                    uint attrs = GetFileAttributes(path);
                    if (attrs == UInt32.MaxValue)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != 2 && error != 3) return 4;
                    }
                    else if ((attrs & (uint)FileAttributes.ReparsePoint) != 0) return 3;
                }
                return 0;
            }
            catch (Exception) { return 4; }
        }

        [DllImport("user32.dll")] private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        internal static bool DpiAware;
        internal static void EnableDpiAwareness()
        {
            if (DpiAware) return;
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4)) != IntPtr.Zero) { DpiAware = true; return; } }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
            try { DpiAware = SetProcessDPIAware(); }
            catch { }
        }

        // Use the tray menu's own actions and layout, with no effect on the running tray.
        internal static void ShowMenuPreview(int timeoutMilliseconds)
        {
            using (var menu = (UiTrayMenu)TrayContext.CreateTrayMenu(delegate { }, delegate { }, delegate { }))
            using (var timeout = new System.Windows.Forms.Timer())
            {
                var popup = menu.OpenPopup(delegate {
                    Point at = Cursor.Position;
                    return new Rectangle(at.X - 24, at.Y - 24, 48, 48);
                });
                if (timeoutMilliseconds > 0)
                {
                    timeout.Interval = timeoutMilliseconds;
                    timeout.Tick += delegate { popup.Close(); };
                    timeout.Start();
                }
                Application.Run(popup);
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
#if QUOTA_TOAST_PREVIEW
            if (args.Length < 2 || args[0] != "--demo-toast") return;
#endif
            EnableDpiAwareness();
            if (args != null && args.Length == 1 && args[0] == "--feedback")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                UiTheme.RefreshSystem();
                L.AutoDetect();
                UseLiveTaskbarIcon("Hatakuwatsuki.CodexQuotaTray.Feedback");
                var journal = new FeedbackJournal(FeedbackJournal.Root);
                bool beta = BetaConsent.UseBetaFeedback;
                FeedbackForm.ShowFor(null, beta ? journal.BetaPreview(TrayContext.ResolveDataDir()) : journal.Preview(), null, beta);
                return;
            }
            if (args != null && args.Length == 1 && args[0] == "--check-account-paths")
            {
                Environment.ExitCode = CheckAccountPaths();
                return;
            }

            if (args != null && args.Length > 0 && args[0] == "--preview-detail")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                UiTheme.RefreshSystem();
                L.AutoDetect();
                var now = DateTimeOffset.Now;
                var row = new SettingsAccount {
                    Slot = "a", DisplayNumber = 1, Visible = true, Plan = "Plus", LastSuccess = now.LocalDateTime,
                    IdentityKey = "preview", EmailMask = "a***@example.org",
                    Primary = new WindowInfo { windowMins = 300, used = 3, resetsAt = now.AddHours(2).ToUnixTimeSeconds() },
                    Secondary = new WindowInfo { windowMins = 10080, used = 82, resetsAt = now.AddDays(3).ToUnixTimeSeconds() }
                };
                var actions = new SettingsActions {
                    Read = () => new SettingsSnapshot { Accounts = new List<SettingsAccount> { row }, DesktopSlot = "auto" },
                    Insights = new QuotaInsights(), Exit = Application.ExitThread
                };
                using (var preview = new QuotaSettingsForm(actions, "accounts")) Application.Run(preview);
                return;
            }

            // 命令行模式：给构建脚本用，不启动托盘
            if (args != null && args.Length >= 1 && args[0] == "--test-menu")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                UiTheme.RefreshSystem();
                L.AutoDetect();
                ShowMenuPreview(6000);
                return;
            }
            if (args != null && args.Length >= 1 && args[0] == "--test-quota-tip")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                UiTheme.RefreshSystem();
                L.AutoDetect();
                int? pace = 68;
                int parsedPace;
                if (args.Length >= 2 && int.TryParse(args[1], out parsedPace)) pace = parsedPace < 0 ? (int?)null : parsedPace;
                UiQuotaTip.ShowPreview("账号 1  |  Plus", new QuotaTipLine[] {
                    new QuotaTipLine { Label = L.T("5 小时"), Remaining = 91, Detail = L.T("1 小时 45 分后恢复"), Superseded = true },
                    new QuotaTipLine { Label = L.F("{0} 天", 7), Remaining = 0, Detail = L.T("18 小时 5 分后恢复") }
                }, 6000, pace);
                return;
            }
            if (args != null && args.Length >= 2)
            {
                if (args[0] == "--make-ico")
                {
                    TrayContext.WriteIco(args[1], 0, 0, false);
                    return;
                }
                if (args[0] == "--icon-preview")
                {
                    // 用法：--icon-preview <目录> [上段已用%] [下段已用%]
                    // 不传就沿用 14 / 68。加这两个参数是为了能按指定状态做对比图。
                    double pu = 14, su = 68;
                    if (args.Length >= 4)
                    {
                        double tmp1, tmp2;
                        if (double.TryParse(args[2], out tmp1)) pu = tmp1;
                        if (double.TryParse(args[3], out tmp2)) su = tmp2;
                    }
                    foreach (int s in new int[] { 16, 32, 48, 64, 256 })
                    {
                        using (var bmp = TrayContext.RenderGauge(s, pu, su, true))
                        {
                            bmp.Save(Path.Combine(args[1], "preview-" + s + ".png"), ImageFormat.Png);
                        }
                    }
                    return;
                }
                if (args[0] == "--icon-variants")
                {
                    using (var bmp = TrayContext.RenderGauge(256, 14, 68, true))
                    {
                        bmp.Save(Path.Combine(args[1], "variant-0.png"), ImageFormat.Png);
                    }
                    return;
                }
                if (args[0] == "--preview-pro")
                {
                    // 用法：--preview-pro <目录>
                    // 生成 Pro 单环示意，并排一张现版双环做对照（浅色 / 深色各一行）。
                    TrayContext.WriteProPreview(args[1]);
                    return;
                }
                if (args[0] == "--test-notify")
                {
                    // 用法：--test-notify <输出文件>；只跑提醒逻辑、写文本，不弹窗
                    Environment.ExitCode = TrayContext.WriteNotifySelfTest(args[1]) ? 0 : 1;
                    return;
                }
                if (args[0] == "--test-toast" && args.Length >= 3)
                {
                    // 用法：--test-toast <目录> <wav路径>；出弹窗截图 + 播一次提示音
                    TrayContext.WriteToastPreview(args[1], args[2]);
                    return;
                }
                if (args[0] == "--test-toast-live")
                {
                    // 用法：--test-toast-live <wav路径>；真弹一次通知，让人看进场/退场动画
                    TrayContext.RunToastLive(args.Length >= 2 ? args[1] : null);
                    return;
                }
                if (args[0] == "--find-codex")
                {
                    // 用法：--find-codex <输出文件>；只跑一次查找，把结果写下来
                    TrayContext.WriteCodexProbe(args[1], args.Length >= 3 ? args[2] : null);
                    return;
                }
                if (args[0] == "--preview-locate" && args.Length >= 3)
                {
                    // 用法：--preview-locate <目录> <png>；出识别界面的截图
                    TrayContext.WriteLocatePreview(args[1], args[2]);
                    return;
                }
                if (args[0] == "--demo-toast" && args.Length >= 2)
                {
                    TrayContext.RunToastDemo(args[1], args.Length >= 3 ? args[2] : "a",
                        args.Length >= 4 ? args[3] : null, args.Length >= 5 ? args[4] : null);
                    return;
                }
            }

            if (args != null && args.Length == 2 && args[0] == "--update-window")
            {
                ReleaseUpdates.RunWindow(Application.ExecutablePath, args[1]);
                return;
            }
            if (args != null && args.Length > 0 && args[0] == "--update-silent")
            {
                if (args.Length == 7)
                    ReleaseUpdates.RunSilent(Application.ExecutablePath, args[1], args[2], args[3], args[4], args[5], args[6]);
                return;
            }
            const string instanceName = "CodexQuotaTrayAppMutex";
            if (args == null || args.Length == 0)
            {
                if (PortableUpgrade.TryRun(Application.ExecutablePath)) return;
                if (StartUnlinkedSettings(instanceName)) return;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, instanceName, out createdNew))
            {
                if (!createdNew)
                {
                    string eventName = SettingsRequestName(args);
                    if (eventName != null)
                    {
                        try { using (var request = EventWaitHandle.OpenExisting(eventName)) request.Set(); }
                        catch (WaitHandleCannotBeOpenedException) { }
                    }
                    return;
                }
                if (args != null && args.Length > 0 && args[0] == "--exit") return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Environment.SetEnvironmentVariable("QUOTA_PATH_CHECKER", Application.ExecutablePath);
                using (var context = new TrayContext())
                using (var ready = PortableUpgrade.SignalStartupReady())
                    Application.Run(context);
            }
        }
    }

    internal static class QuotaWindowText
    {
        internal static string Text(string zh, string ja, string en)
        {
            return L.Lang == "ja" ? ja : L.Lang == "en" ? en : zh;
        }

        internal static TimeSpan Until(double unixSeconds, DateTimeOffset now)
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds) - now;
        }

        internal static string Title(WindowInfo window)
        {
            double minutes = window == null ? 0 : window.windowMins;
            if (minutes == QuotaWindow.FiveHourMinutes) return L.T("5 小时");
            if (minutes == 1440 && L.Lang == "en") return "1 day";
            if (minutes > 0 && minutes % 1440 == 0) return L.F("{0} 天", minutes / 1440);
            if (minutes > 0 && minutes % 60 == 0)
                return String.Format(Text("{0} 小时", "{0} 時間", "{0} h"), minutes / 60);
            return String.Format(Text("{0} 分钟", "{0} 分", "{0} min"), minutes);
        }
    }

    internal class WindowInfo
    {
        public double used = -1;
        public double windowMins;
        public double resetsAt;
    }

    internal class ResetCreditItem
    {
        public string id;
        public double grantedAt;
        public double usedAt;
        public double expiresAt;
        public string status;
    }

    internal class ResetCreditsInfo
    {
        public int availableCount;
        public bool hasDetails, detailsIncomplete;
        public ResetCreditItem[] credits;
    }

    internal static class L
    {
        public static string Lang = "zh";

        private static readonly System.Collections.Generic.Dictionary<string, string> En =
            new System.Collections.Generic.Dictionary<string, string>();
        private static readonly System.Collections.Generic.Dictionary<string, string> Ja =
            new System.Collections.Generic.Dictionary<string, string>();

        static L()
        {
            string[,] accountTexts = new string[,] {
                { "账号", "Accounts", "アカウント" },
                { "设置", "Settings", "設定" },
                { "尚未绑定账号", "No accounts connected", "未接続" },
                { "未绑定任何账号", "No linked accounts", "連携済みアカウントなし" },
                { "未识别到 Codex", "Codex not found", "Codex が見つかりません" },
                { "连接运行时无法启动。请重新选择 Codex 查询程序，或安装 Node.js 后重试。", "Could not start the connection runtime. Re-select Codex or install Node.js and retry.", "接続用ランタイムを起動できません。Codex を選び直すか、Node.js をインストールして再試行してください。" },
                { "无法启动所选的 Codex 查询程序，请重新选择。", "Could not start the selected Codex executable. Select it again.", "指定された Codex を起動できません。選び直してください。" },
                { "Codex 查询服务启动或握手失败。请检查 Codex 是否能正常运行。", "Could not start or connect to the Codex service. Check that Codex runs normally.", "Codex サービスを開始できないか接続できません。Codex が正常に動作するか確認してください。" },
                { "当前绑定的登录不可用，请重新绑定账号。", "The sign-in for this account is unavailable. Bind the account again.", "連携先にログインできません。アカウントを連携し直してください。" },
                { "额度查询组件暂不可用，正在自动重试。", "The quota query helper is temporarily unavailable. Retrying automatically.", "利用枠の確認に必要なプログラムを利用できません。自動的に再試行します。" },
                { "正在读取本地绑定…", "Reading local bindings…", "連携情報を読み込み中…" },
                { "已保存，两端在线时自动发送。", "Queued. Sends when both devices are online.", "保存しました。両方がオンラインになると自動送信します。" },
                { "本地绑定文件无法读取，请检查文件权限后重试。", "Cannot read bindings. Check file access and retry.", "連携情報のアクセス権を確認して再試行してください。" },
                { "本地绑定正在使用中，请稍后重试。", "Bindings are busy. Please retry shortly.", "連携情報を使用中です。後でもう一度お試しください。" },
                { "无法读取本地绑定，请手动刷新。", "Could not read local bindings. Refresh to retry.", "連携情報を読み取れません。手動で更新してください。" },
                { "账号连接", "Account connections", "アカウント接続" },
                { "托盘额度显示设置…", "Tray quota display settings…", "トレイ残量の表示設定…" },
                { "托盘额度显示设置", "Tray quota display settings", "トレイ残量の表示設定" },
                { "桌面快捷方式图标", "Desktop shortcut icon", "デスクトップショートカットのアイコン" },
                { "选择桌面额度图标跟随的账号。", "Choose which account the desktop quota icon follows.", "デスクトップの残量アイコンに表示するアカウントを選びます。" },
                { "Codex 查询程序…", "Codex query program…", "照会用の Codex を指定…" },
                { "Codex 查询程序", "Codex query program", "照会用の Codex" },
                { "仅定位查询程序，不会登录或切换账号。", "Only locates the query program. Does not sign in or switch accounts.", "照会プログラムの場所のみ指定します。ログインやアカウント切替は行いません。" },
                { "最多连接五个账号，不切换 Codex 当前登录。", "Connect up to five accounts without switching the current Codex login.", "Codex の現在のログインを切り替えずに最大5つのアカウントを接続できます。" },
                { "当前读取：已连接账号", "Reading: connected accounts", "読み取り元：接続済みアカウント" },
                { "当前读取：Codex 当前登录", "Reading: current Codex login", "読み取り元：Codex の現在のログイン" },
                { "使用各账号的独立登录，不读取 Codex 当前登录。", "Uses each account's separate sign-in, not the current Codex login.", "各アカウントの個別ログインを使用し、Codex の現在のログインは読み取りません。" },
                { "连接账号后自动改读已连接账号。", "After connecting an account, reads the connected accounts instead.", "アカウント接続後は接続済みアカウントの読み取りに切り替わります。" },
                { "账号列表读取失败，请重新打开窗口。", "Cannot read accounts. Close and reopen this window.", "アカウント一覧を取得できません。ウィンドウを開き直してください。" },
                { "账号连接…", "Account connections…", "アカウント接続…" },
                { "账号 {0}", "Account {0}", "アカウント {0}" },
                { "显示设置…", "Display settings…", "表示設定…" },
                { "账号显示设置", "Account display settings", "アカウント表示設定" },
                { "托盘显示账号", "Accounts shown in the tray", "トレイに表示するアカウント" },
                { "桌面来源", "Desktop icon follows", "デスクトップアイコンの参照先" },
                { "托盘至少保留一个账号", "Keep at least one account in the tray.", "トレイに少なくとも1つのアカウントを残してください。" },
                { "账号列表已变化，请重新打开设置。", "The account list changed. Reopen settings.", "アカウント一覧が変わりました。設定を開き直してください。" },
                { "暂时无法读取设置，正在自动重试。", "Settings are unavailable. Retrying automatically.", "設定を読み込めません。自動で再試行しています。" },
                { "保存设置失败", "Could not save settings.", "設定を保存できませんでした。" },
                { "账号列表读取失败，正在重试。", "Cannot read accounts. Retrying.", "アカウント一覧を取得できません。再試行中です。" },
                { "请先关闭账号连接窗口。", "Close the account connections window first.", "先にアカウント接続ウィンドウを閉じてください。" },
                { "账号连接组件加载失败，正在重试。", "Cannot load account connections. Retrying.", "アカウント接続を読み込めません。再試行中です。" },
                { "所选账号暂未取得最新额度。", "Current quota is not available for the selected account.", "選択したアカウントの最新残量を取得できていません。" },
                { "额度查询失败", "Quota update failed", "残量の更新に失敗しました" },
                { "本轮查询失败，显示上次额度", "Update failed · last quota", "更新失敗 · 前回の残量を表示" },
                { "查询失败 · 上次额度 {0}", "Update failed · cached {0}", "更新失敗 · 前回の残量 {0}" },
                { "请检查网络", "Check internet", "ネット接続を確認" },
                { "刷新失败 · 请检查网络 · 上次额度 {0}", "Update failed · Check internet · Cached {0}", "更新失敗 · ネット接続を確認 · 前回の残量 {0}" },
                { "刷新失败 · 请检查网络", "Update failed · Check internet", "更新失敗 · ネット接続を確認" },
                { "账号核对失败", "Account check failed", "アカウント確認に失敗" },
                { "额度服务暂不可用", "Quota service unavailable", "残量サービスを利用できません" },
                { "额度查询超时", "Quota request timed out", "残量の確認がタイムアウト" },
                { "额度查询暂时受限", "Quota requests temporarily limited", "残量の確認が一時的に制限" },
                { "网络未连接", "Offline", "ネットワーク未接続" },
                { "等待刷新额度", "Waiting for fresh quota", "残量の更新待ち" },
                { "额度尚未更新", "Quota update delayed", "残量の更新が遅れています" },
                { "等待确认重置", "Waiting for reset", "リセットの確認待ち" },
                { "暂未读到该额度", "Quota window unavailable", "この利用枠を読み取れません" },
                { "最后成功", "Last success", "最終成功" },
                { "上次额度", "Last known quota", "前回の残量" },
                { "暂无", "None yet", "まだありません" },
                { "更新失败", "Update failed", "更新失敗" },
                { "保存", "Save", "保存" },
                { "{0}天 剩{1}%", "{0}d {1}% left", "{0}日 残り{1}%" },
                { "5小时 剩{0}%", "5h {0}% left", "5時間 残り{0}%" },
                { "5 小时 剩余 {0}%", "5h {0}% left", "5時間 残り{0}%" },
                { "{0} 天 剩余 {1}%", "{0}d {1}% left", "{0}日 残り{1}%" },
                { "最多连接五个账号，不切换 Codex 当前登录。托盘显示和桌面来源在显示设置中选择。", "Connect up to five accounts without switching the current Codex login. Choose tray accounts and desktop source in Display settings.", "Codex の現在のログインを切り替えずに最大5つのアカウントを接続できます。トレイ表示とデスクトップの参照先は表示設定で選びます。" },
                { "未连接", "Not connected", "未接続" },
                { "连接", "Connect", "接続" },
                { "检查额度", "Check quota", "残量を確認" },
                { "确认此账号", "Confirm account", "このアカウントを確認" },
                { "重新选择", "Choose again", "選び直す" },
                { "取消操作", "Cancel", "操作を中止" },
                { "正在取消…", "Cancelling…", "中止しています…" },
                { "正在检查…", "Checking…", "確認中…" },
                { "待确认", "Awaiting confirmation", "確認待ち" },
                { "已连接", "Connected", "接続済み" },
                { "本次未读到额度", "Quota unavailable for this check", "今回は残量を取得できませんでした" },
                { "连接失败，请重试。", "Connection failed. Try again.", "接続に失敗しました。再試行してください。" },
                { "连接超时，请重试。", "Connection timed out. Try again.", "接続がタイムアウトしました。再試行してください。" },
                { "操作已取消。", "Operation cancelled.", "操作を中止しました。" },
                { "账号已连接，正在检查额度…", "Connected. Checking quota…", "接続しました。残量を確認中…" },
                { "已取消，请重新连接。", "Cancelled. Connect again.", "中止しました。再接続してください。" },
                { "已核对账号并读到额度。", "Account verified and quota received.", "アカウントと残量を確認しました。" },
                { "暂无额度窗口数据", "No quota window data", "残量ウィンドウのデータがありません" },
                { "{0} 小时", "{0} hours", "{0} 時間" },
                { "{0}剩余 {1}%", "{0}: {1}% left", "{0} 残り {1}%" },
                { "账号身份变化，已停止读取。", "Account identity changed. Reading stopped.", "アカウントが変わったため読み取りを停止しました。" },
                { "这个账号已在另一处连接，请选择另一个。", "This account is already connected in the other slot. Choose another.", "このアカウントはもう一方に接続済みです。別のアカウントを選んでください。" },
                { "另一个连接操作正在进行，请稍后重试。", "Another connection operation is running. Try again shortly.", "別の接続操作中です。しばらくして再試行してください。" },
                { "请先连接此账号。", "Connect this account first.", "先にこのアカウントを接続してください。" },
                { "Windows 凭据库不可用，已停止连接。", "Windows credential store unavailable. Connection stopped.", "Windows 資格情報ストアを使えないため接続を停止しました。" },
                { "登录地址不可信，已取消。", "Untrusted sign-in URL. Cancelled.", "信頼できないログイン先のため中止しました。" },
                { "无法打开官方登录页，请重试。", "Cannot open the official sign-in page. Try again.", "公式ログインページを開けません。再試行してください。" },
                { "无法打开账号连接，请重试。", "Cannot open account connections. Try again.", "アカウント接続を開けません。再試行してください。" },
                { "分别登录两个账号，不切换 Codex 当前登录。图标与原详情暂不改变。", "Sign in to each account separately. The current Codex login, icon and quota details stay unchanged.", "各アカウントに個別にログインします。Codex の現在のログイン、アイコン、残量の詳細は変更しません。" },
                { "请在官方网页完成登录，然后回到这里核对账号。", "Sign in on the official page, then return here to verify the account.", "公式ページでログインし、ここでアカウントを確認してください。" },
                { "请核对账号；正确就点“确认此账号”，否则点“重新选择”。", "Check the account, then confirm it or choose again.", "アカウントを確認し、正しければ確定、違えば選び直してください。" },
                { "授权保存在本机 Windows 凭据库，不随程序复制。", "Authorization stays in this PC's Windows credential store; copying the app does not copy it.", "認証情報はこの PC の Windows 資格情報ストアに保存され、アプリと一緒にはコピーされません。" }
            };
            for (int i = 0; i < accountTexts.GetLength(0); i++)
            {
                En[accountTexts[i, 0]] = accountTexts[i, 1];
                Ja[accountTexts[i, 0]] = accountTexts[i, 2];
            }
            // ---------- 菜单与窗口 ----------
            En["额度显示器"] = "Quota Tray";
            En["有可用补丁"] = "Patch available";
            En["补丁已安装"] = "Patch installed";
            En["有新版本"] = "Update available";
            En["最新版本 {0}"] = "Latest version {0}";
            En["正在更新"] = "Updating";
            En["正在检查更新…"] = "Checking for updates…";
            En["未找到可以应用的更新。"] = "No update is available to install.";
            En["正在下载补丁…"] = "Downloading patch…";
            En["正在下载 {0}…"] = "Downloading {0}…";
            En["正在替换程序文件…"] = "Replacing application files…";
            En["更新已完成"] = "Update completed";
            En["更新失败"] = "Update failed";
            En["已更新到 {0}"] = "Updated to {0}";
            En["正在启动额度显示器…"] = "Starting Quota Tray…";
            En["刷新"] = "Refresh";
            En["额度详情"] = "Quota details";
            En["额度提醒"] = "Quota alerts";
            En["关闭提醒"] = "Off";
            En["低档"] = "Low";
            En["中档"] = "Medium";
            En["高档"] = "High";
            En["开机自启动"] = "Start with Windows";
            En["开启开机自启动"] = "Enable autostart";
            En["关闭开机自启动"] = "Disable autostart";
            En["创建桌面快捷方式"] = "Create desktop shortcut";
            En["退出"] = "Exit";
            En["语言"] = "Language";
            En["自动"] = "Auto";

            Ja["额度显示器"] = "クォータトレイ";
            Ja["有可用补丁"] = "パッチがあります";
            Ja["补丁已安装"] = "パッチを適用しました";
            Ja["有新版本"] = "新しいバージョンがあります";
            Ja["最新版本 {0}"] = "最新バージョン {0}";
            Ja["正在更新"] = "更新中";
            Ja["正在检查更新…"] = "更新を確認中…";
            Ja["未找到可以应用的更新。"] = "適用できる更新がありません。";
            Ja["正在下载补丁…"] = "パッチをダウンロード中…";
            Ja["正在下载 {0}…"] = "{0} をダウンロード中…";
            Ja["正在替换程序文件…"] = "プログラムファイルを置き換え中…";
            Ja["更新已完成"] = "更新が完了しました";
            Ja["更新失败"] = "更新できませんでした";
            Ja["已更新到 {0}"] = "{0} に更新しました";
            Ja["正在启动额度显示器…"] = "クォータトレイを起動中…";
            Ja["刷新"] = "更新";
            Ja["额度详情"] = "残量の詳細";
            Ja["额度提醒"] = "残量アラート";
            Ja["关闭提醒"] = "オフ";
            Ja["低档"] = "低";
            Ja["中档"] = "中";
            Ja["高档"] = "高";
            Ja["开机自启动"] = "起動時に開始";
            Ja["开启开机自启动"] = "自動起動を有効化";
            Ja["关闭开机自启动"] = "自動起動を無効化";
            Ja["创建桌面快捷方式"] = "デスクトップにショートカットを作成";
            Ja["退出"] = "終了";
            Ja["语言"] = "言語";
            Ja["自动"] = "自動";

            // ---------- 档位悬停说明（触发时额度还剩多少） ----------
            En["不弹任何提醒"] = "No alerts";
            En["剩 25% 和 10% 时各提醒一次"] = "Alerts once at 25% left and once at 10% left";
            En["剩 75%、25%、10% 时各提醒一次"] = "Alerts at 75%, 25% and 10% left";
            En["剩 75%、50%、25%、10% 时各提醒一次"] = "Alerts at 75%, 50%, 25% and 10% left";
            En["7 天额度固定剩 25%、10%"] = "The 7-day quota always alerts at 25% and 10% left";

            Ja["不弹任何提醒"] = "通知しません";
            Ja["剩 25% 和 10% 时各提醒一次"] = "残り25%と10%の時に一度ずつ通知します";
            Ja["剩 75%、25%、10% 时各提醒一次"] = "残り75%・25%・10%の時に通知します";
            Ja["剩 75%、50%、25%、10% 时各提醒一次"] = "残り75%・50%・25%・10%の時に通知します";
            Ja["7 天额度固定剩 25%、10%"] = "7日間の残量は常に残り25%・10%で通知します";

            // ---------- 托盘提示 ----------
            En["额度显示器｜正在读取额度…"] = "Quota Tray | Reading quota…";
            En["正在读取额度…"] = "Reading quota…";
            En["（右键可退出）"] = "(right-click to exit)";
            En["5 小时"] = "5-hour";
            En["{0} 天"] = "{0}-day";
            En["5 小时 剩余 {0}%｜{1}"] = "5-hour: {0}% left · {1}";
            En["{0} 天 剩余 {1}%｜{2}"] = "{0}-day: {1}% left · {2}";
            En["5 小时 不限制"] = "5-hour: unlimited";
            En["{0} 天 暂无数据"] = "{0}-day: no data";

            Ja["额度显示器｜正在读取额度…"] = "クォータトレイ｜残量を読み込み中…";
            Ja["正在读取额度…"] = "残量を読み込み中…";
            Ja["（右键可退出）"] = "(右クリックで終了)";
            Ja["5 小时"] = "5時間";
            Ja["{0} 天"] = "{0}日";
            Ja["5 小时 剩余 {0}%｜{1}"] = "5時間: 残り{0}%・{1}";
            Ja["{0} 天 剩余 {1}%｜{2}"] = "{0}日: 残り{1}%・{2}";
            Ja["5 小时 不限制"] = "5時間: 制限なし";
            Ja["{0} 天 暂无数据"] = "{0}日: データなし";

            // ---------- 倒计时 ----------
            En["恢复时间未知"] = "reset time unknown";
            En["即将恢复"] = "resetting now";
            En["{0} 天 {1} 小时后恢复"] = "resets in {0}d {1}h";
            En["{0} 小时 {1} 分后恢复"] = "resets in {0}h {1}m";
            En["{0} 分钟后恢复"] = "resets in {0}m";

            Ja["恢复时间未知"] = "リセット時刻は不明";
            Ja["即将恢复"] = "まもなくリセット";
            Ja["{0} 天 {1} 小时后恢复"] = "あと{0}日{1}時間でリセット";
            Ja["{0} 小时 {1} 分后恢复"] = "あと{0}時間{1}分でリセット";
            Ja["{0} 分钟后恢复"] = "あと{0}分でリセット";

            // ---------- 弹窗正文 ----------
            En["{0}额度还剩 {1}%｜{2}"] = "{0} quota: {1}% left · {2}";
            En["{0}额度只剩 {1}%｜{2}"] = "{0} quota: only {1}% left · {2}";
            En["{0}额度已耗尽"] = "{0} quota used up";
            En["{0}额度已恢复"] = "{0} quota restored";
            En["7天额度提前重置"] = "7-day quota reset early";
            En["今日推荐用量已到"] = "Daily pace reached";
            En["已达今日推荐用量"] = "Daily pace reached";
            En["今日推荐用量"] = "Today's pace";
            En["等待额度对比"] = "Waiting for readings";
            En["近 {0}消耗 {1}%"] = "Used {1}% in {0}";
            En["近 {0} 额度未变化"] = "No change in {0}";
            En["{0} 秒"] = "{0}s";
            En["{0} 小时"] = "{0}h";
            En["近 {0} 天消耗 {1}%"] = "Used {1}% in {0}d";
            En["近 {0} 天额度未变化"] = "No change in {0}d";
            En[DailyPaceBar.PeriodHint] = "Each 24-hour period follows your 7-day quota schedule. An early reset starts a new period from the recorded reset time.";
            En[DailyPaceBar.PeriodEndHint] = "This period ends at {0} (local time).";
            En["仅参考"] = "Guide";
            En["按 7 天剩余额度与距重置天数计算的今日参考用量，非硬性上限。"] = "Suggested daily share based on your 7-day quota and days until reset. Advisory only, not a hard limit.";

            Ja["{0}额度还剩 {1}%｜{2}"] = "{0}の残量: {1}%・{2}";
            Ja["{0}额度只剩 {1}%｜{2}"] = "{0}の残量: 残りわずか{1}%・{2}";
            Ja["{0}额度已耗尽"] = "{0}の残量を使い切りました";
            Ja["{0}额度已恢复"] = "{0}の残量が回復しました";
            Ja["7天额度提前重置"] = "7日の利用枠が予定より早くリセットされました";
            Ja["今日推荐用量已到"] = "本日の推奨使用量に到達";
            Ja["已达今日推荐用量"] = "本日の推奨使用量に到達";
            Ja["今日推荐用量"] = "本日の推奨目安";
            Ja["等待额度对比"] = "比較用の取得待ち";
            Ja["近 {0}消耗 {1}%"] = "直近{0}で{1}%消費";
            Ja["近 {0} 额度未变化"] = "直近{0}は変化なし";
            Ja["{0} 秒"] = "{0}秒";
            Ja["{0} 小时"] = "{0}時間";
            Ja["近 {0} 天消耗 {1}%"] = "直近{0}日で{1}%消費";
            Ja["近 {0} 天额度未变化"] = "直近{0}日は変化なし";
            Ja[DailyPaceBar.PeriodHint] = "7日枠の回復時刻を基準に24時間ごとに区切ります。早期リセット時は、記録したリセット時刻から計算し直します。";
            Ja[DailyPaceBar.PeriodEndHint] = "この期間は{0}に終了します（現地時刻）。";
            Ja["仅参考"] = "目安";
            Ja["按 7 天剩余额度与距重置天数计算的今日参考用量，非硬性上限。"] = "7日間の残量とリセットまでの日数から算出した1日の目安です。実際の上限ではありません。";

            // ---------- 详情窗 ----------
            En["Codex 额度"] = "Codex quota";
            En["套餐：{0}"] = "Plan: {0}";
            En["5 小时额度"] = "5-hour quota";
            En["{0} 天额度"] = "{0}-day quota";
            En["剩余"] = "Remaining";
            En["暂无"] = "No data";
            En["（{0}月{1}日 {2}）"] = "({0}/{1} {2})";
            En["（{0}年{1}月{2}日 {3}）"] = "({0}/{1}/{2} {3})";
            En["{0}月{1}日 {2}"] = "{0}/{1} {2}";
            En["{0}年{1}月{2}日 {3}"] = "{0}/{1}/{2} {3}";
            En["重置券提醒"] = "Reset pass alerts";
            En["官方发放新重置券或临近过期时提醒，也可在下方按账号单独调整。"] = "Alerts when a new reset pass arrives or nears expiry; you can still toggle each account below.";
            En["收到新重置券"] = "New reset pass";
            En["重置券即将过期"] = "Reset pass expiring soon";
            En["{0} 过期"] = "Expires {0}";
            En["{0}后过期"] = "Expires in {0}";
            En["可在 Codex 中手动使用"] = "Redeem manually in Codex";
            En["重置券：{0} 张"] = "Reset passes: {0}";
            En["重置券：{0} 张 · 最近 {1} 过期"] = "Reset passes: {0} · next expires {1}";
            En["剩余 {0}%"] = "{0}% left";
            En["剩余不足 1%"] = "<1% left";
            En["已耗尽"] = "used up";
            En["恢复：{0}"] = "Resets: {0}";
            En["暂无数据"] = "No data";
            En["不限制（当前套餐不含这项限额）"] = "Unlimited in this plan";
            En["关闭"] = "Close";
            En["正在读取额度，请稍等一下。"] = "Reading quota, one moment.";
            En["还没拿到额度数据。\r\n\r\n原因：{0}"] = "No quota data yet.\r\n\r\nReason: {0}";
            En["未知"] = "unknown";
            En["{0}（已到期）"] = "{0} (expired)";
            En["{0}（还有 {1}）"] = "{0} (in {1})";
            En["{0} 天 {1} 小时"] = "{0}d {1}h";
            En["{0} 小时 {1} 分"] = "{0}h {1}m";
            En["{0} 分钟"] = "{0}m";

            Ja["Codex 额度"] = "Codex クォータ";
            Ja["套餐：{0}"] = "プラン: {0}";
            Ja["5 小时额度"] = "5時間の残量";
            Ja["{0} 天额度"] = "{0}日の残量";
            Ja["剩余"] = "残量";
            Ja["暂无"] = "データなし";
            Ja["（{0}月{1}日 {2}）"] = "（{0}月{1}日 {2}）";
            Ja["（{0}年{1}月{2}日 {3}）"] = "（{0}年{1}月{2}日 {3}）";
            Ja["{0}月{1}日 {2}"] = "{0}月{1}日 {2}";
            Ja["{0}年{1}月{2}日 {3}"] = "{0}年{1}月{2}日 {3}";
            Ja["重置券提醒"] = "リセット券アラート";
            Ja["官方发放新重置券或临近过期时提醒，也可在下方按账号单独调整。"] = "新しいリセット券の付与や期限間近を通知します。下のアカウント別に個別の変更もできます。";
            Ja["收到新重置券"] = "新しいリセット券";
            Ja["重置券即将过期"] = "リセット券の期限間近";
            Ja["{0} 过期"] = "{0} まで";
            Ja["{0}后过期"] = "あと{0}で失効";
            Ja["可在 Codex 中手动使用"] = "Codex から手動で使用できます";
            Ja["重置券：{0} 张"] = "リセット券：{0}枚";
            Ja["重置券：{0} 张 · 最近 {1} 过期"] = "リセット券：{0}枚・最短 {1} まで";
            Ja["剩余 {0}%"] = "残り{0}%";
            Ja["剩余不足 1%"] = "残り1%未満";
            Ja["已耗尽"] = "使い切り";
            Ja["恢复：{0}"] = "リセット: {0}";
            Ja["暂无数据"] = "データなし";
            Ja["不限制（当前套餐不含这项限额）"] = "このプランでは制限なし";
            Ja["关闭"] = "閉じる";
            Ja["正在读取额度，请稍等一下。"] = "残量を読み込み中です。少々お待ちください。";
            Ja["还没拿到额度数据。\r\n\r\n原因：{0}"] = "残量データを取得できませんでした。\r\n\r\n理由: {0}";
            Ja["未知"] = "不明";
            Ja["{0}（已到期）"] = "{0} (期限切れ)";
            Ja["{0}（还有 {1}）"] = "{0} (あと {1})";
            Ja["{0} 天 {1} 小时"] = "{0}日{1}時間";
            Ja["{0} 小时 {1} 分"] = "{0}時間{1}分";
            Ja["{0} 分钟"] = "{0}分";

            // ---------- 气泡提示 ----------
            En["设置失败"] = "Settings failed";
            En["写注册表没成功，可能是权限问题。"] = "Could not write the registry. This may be a permissions problem.";
            En["已开启开机自启动"] = "Autostart enabled";
            En["已关闭开机自启动"] = "Autostart disabled";
            En["下次登录 Windows 就会自动启动。"] = "It will start the next time you sign in.";
            En["下次登录不会再自动启动。"] = "It will not start automatically next time.";
            En["已创建"] = "Created";
            En["桌面快捷方式已就位，图标会跟着额度变化。"] = "Desktop shortcut is ready. Its icon follows your quota.";
            En["额度显示器已就绪"] = "Quota Tray is ready";
            En["悬停查看额度，双击刷新，右键打开菜单。"] = "Hover for quota, double-click to refresh, right-click for the menu.";
            En["已关闭，不再弹通知。"] = "Alerts turned off.";
            En["已设为{0}。"] = "Set to {0}.";

            Ja["设置失败"] = "設定に失敗しました";
            Ja["写注册表没成功，可能是权限问题。"] = "レジストリに書き込めませんでした。権限の問題かもしれません。";
            Ja["已开启开机自启动"] = "自動起動を有効にしました";
            Ja["已关闭开机自启动"] = "自動起動を無効にしました";
            Ja["下次登录 Windows 就会自动启动。"] = "次回サインイン時に自動で起動します。";
            Ja["下次登录不会再自动启动。"] = "次回からは自動起動しません。";
            Ja["已创建"] = "作成しました";
            Ja["桌面快捷方式已就位，图标会跟着额度变化。"] = "デスクトップにショートカットを作成しました。アイコンは残量に合わせて変わります。";
            Ja["额度显示器已就绪"] = "クォータトレイの準備ができました";
            Ja["悬停查看额度，双击刷新，右键打开菜单。"] = "マウスを合わせて残量を表示、ダブルクリックで更新、右クリックでメニューを開きます。";
            Ja["已关闭，不再弹通知。"] = "アラートをオフにしました。";
            Ja["已设为{0}。"] = "{0} に設定しました。";

            // ---------- 错误 ----------
            En["找不到 quota.js"] = "quota.js not found";
            En["查询超时"] = "Query timed out";
            En["查询无输出"] = "Query returned nothing";
            En["返回格式异常"] = "Unexpected response format";
            En["查询失败，稍后重试"] = "Query failed, will retry";
            En["额度服务已限流，稍后重试。"] = "The quota service has limited requests. Try again later.";

            Ja["找不到 quota.js"] = "quota.js が見つかりません";
            Ja["查询超时"] = "タイムアウトしました";
            Ja["查询无输出"] = "応答がありません";
            Ja["返回格式异常"] = "応答の形式が想定外です";
            Ja["查询失败，稍后重试"] = "取得に失敗しました。後で再試行します";
            Ja["额度服务已限流，稍后重试。"] = "利用枠の取得が制限されています。しばらくしてから再試行してください。";

            // ---------- 桌面快捷方式 ----------
            En["额度显示器.lnk"] = "Codex Quota.lnk";
            En["Codex 额度显示器，右下角托盘"] = "Codex quota in the notification area";

            Ja["额度显示器.lnk"] = "クォータトレイ.lnk";
            Ja["Codex 额度显示器，右下角托盘"] = "Codex のクォータを通知領域に表示";

            // ---------- 测试台弹窗 ----------
            En["5 小时额度已耗尽"] = "5-hour quota used up";
            En["7 天额度已耗尽"] = "7-day quota used up";
            En["5 小时额度只剩 10%｜30 分后恢复"] = "5-hour quota: only 10% left · resets in 30m";
            En["5 小时额度还剩 75%｜2 小时后恢复"] = "5-hour quota: 75% left · resets in 2h";
            En["5 小时额度只剩 10%｜1 小时 51 分后恢复"] = "5-hour quota: only 10% left · resets in 1h 51m";
            En["5 小时额度还剩 19%｜2 小时 22 分后恢复"] = "5-hour quota: 19% left · resets in 2h 22m";

            Ja["5 小时额度已耗尽"] = "5時間の残量を使い切りました";
            Ja["7 天额度已耗尽"] = "7日の残量を使い切りました";
            Ja["5 小时额度只剩 10%｜30 分后恢复"] = "5時間の残量: 残りわずか10%・あと30分でリセット";
            Ja["5 小时额度还剩 75%｜2 小时后恢复"] = "5時間の残量: 75%・あと2時間でリセット";
            Ja["5 小时额度只剩 10%｜1 小时 51 分后恢复"] = "5時間の残量: 残りわずか10%・あと1時間51分でリセット";
            Ja["5 小时额度还剩 19%｜2 小时 22 分后恢复"] = "5時間の残量: 19%・あと2時間22分でリセット";
            En["找不到 Codex"] = "Codex not found";
            En["请先打开 Codex 桌面版并登录，然后点「自动搜寻」；找不到就点「浏览」手动指定 codex.exe。"] = "Open the Codex desktop app and sign in, then click Auto-detect. If that fails, click Browse and pick codex.exe yourself.";
            En["浏览…"] = "Browse…";
            En["自动搜寻"] = "Auto-detect";
            En["正在搜寻…"] = "Searching…";
            En["没找到，请点「浏览」手动指定"] = "Not found. Use Browse to pick it manually.";
            En["已找到"] = "Found";
            En["已选择"] = "Selected";
            En["选择 codex.exe"] = "Select codex.exe";
            En["所有程序"] = "All programs";
            En["确定"] = "OK";
            En["取消"] = "Cancel";
            En["这个路径不存在，请重新选择 codex.exe。"] = "That path doesn't exist. Pick codex.exe again.";
            En["识别 Codex…"] = "Locate Codex…";
            Ja["找不到 Codex"] = "Codex が見つかりません";
            Ja["请先打开 Codex 桌面版并登录，然后点「自动搜寻」；找不到就点「浏览」手动指定 codex.exe。"] = "Codex デスクトップ版を起動してサインインし、「自動検索」を押してください。見つからない場合は「参照」で codex.exe を指定してください。";
            Ja["浏览…"] = "参照…";
            Ja["自动搜寻"] = "自動検索";
            Ja["正在搜寻…"] = "検索中…";
            Ja["没找到，请点「浏览」手动指定"] = "見つかりません。「参照」で指定してください。";
            Ja["已找到"] = "見つかりました";
            Ja["已选择"] = "選択済み";
            Ja["选择 codex.exe"] = "codex.exe を選択";
            Ja["所有程序"] = "すべてのプログラム";
            Ja["确定"] = "OK";
            Ja["取消"] = "キャンセル";
            Ja["这个路径不存在，请重新选择 codex.exe。"] = "そのパスは存在しません。codex.exe を選び直してください。";
            En["找不到 codex.exe（Codex 桌面端没装？）"] = "codex.exe not found. Is the Codex desktop app installed?";
            En["查询超时（Codex 没响应或网络不通）"] = "Query timed out. Codex is not responding, or the network is down.";
            En["接口没返回额度数据"] = "Codex returned no quota data";
            En["启动 codex 失败"] = "Could not start Codex";
            Ja["找不到 codex.exe（Codex 桌面端没装？）"] = "codex.exe が見つかりません。Codex デスクトップ版は入っていますか？";
            Ja["查询超时（Codex 没响应或网络不通）"] = "タイムアウトしました。Codex が応答しないか、ネットワークに繋がっていません。";
            Ja["接口没返回额度数据"] = "Codex がクォータ情報を返しませんでした";
            Ja["启动 codex 失败"] = "Codex を起動できませんでした";
            En["点「自动搜寻」；不行就选 Codex 的安装文件夹，或直接选 codex.exe。"] = "Click Auto-detect. If that fails, pick the Codex install folder or the exe itself.";
            En["选文件夹…"] = "Folder…";
            En["选程序…"] = "Program…";
            En["选择 Codex 的安装文件夹"] = "Select the Codex install folder";
            En["这个文件夹里没找到 codex.exe"] = "No codex.exe in that folder";
            En["没找到，选个文件夹或直接选程序"] = "Not found. Pick a folder or the program.";
            Ja["点「自动搜寻」；不行就选 Codex 的安装文件夹，或直接选 codex.exe。"] = "「自動検索」を押してください。だめなら Codex のインストールフォルダか exe を選んでください。";
            Ja["选文件夹…"] = "フォルダ…";
            Ja["选程序…"] = "プログラム…";
            Ja["选择 Codex 的安装文件夹"] = "Codex のインストールフォルダを選択";
            Ja["这个文件夹里没找到 codex.exe"] = "そのフォルダに codex.exe はありません";
            En["选择 Codex 的安装文件夹或 Codex.exe 以连接程序。"] = "Pick the Codex install folder or Codex.exe to connect.";
            En["选择…"] = "Choose…";
            En["选择 Codex 的安装文件夹或 Codex.exe"] = "Pick the Codex install folder or Codex.exe";
            En["选择此文件夹"] = "Select this folder";
            En["所有文件"] = "All files";
            En["这里没找到 codex.exe"] = "No codex.exe here";
            En["这里没找到 codex.exe，换个位置试试。"] = "No codex.exe here. Try another location.";
            Ja["选择 Codex 的安装文件夹或 Codex.exe 以连接程序。"] = "Codex のインストールフォルダか Codex.exe を選んで接続します。";
            Ja["选择…"] = "選択…";
            Ja["选择 Codex 的安装文件夹或 Codex.exe"] = "Codex のフォルダまたは Codex.exe を選択";
            Ja["选择此文件夹"] = "このフォルダを選択";
            Ja["所有文件"] = "すべてのファイル";
            Ja["这里没找到 codex.exe"] = "ここに codex.exe はありません";
            Ja["这里没找到 codex.exe，换个位置试试。"] = "ここに codex.exe はありません。別の場所を試してください。";

            Ja["没找到，选个文件夹或直接选程序"] = "見つかりません。フォルダかプログラムを選んでください。";


            Ja["识别 Codex…"] = "Codex を指定…";

        }

        private static string Lookup(System.Collections.Generic.Dictionary<string, string> d, string zh)
        {
            string v;
            return d.TryGetValue(zh, out v) ? v : zh;
        }

        public static string T(string zh)
        {
            if (zh == null || Lang == "zh") return zh;
            return Lang == "ja" ? Lookup(Ja, zh) : Lookup(En, zh);
        }

        public static string F(string zh, params object[] args)
        {
            return string.Format(T(zh), args);
        }

        // 没有 TrayContext 的场合（测试台、预览）用它定语言：先看 settings.txt，再看系统语言
        public static void AutoDetect()
        {
            Lang = Guess("auto");
            try
            {
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                AppSettings s = AppSettings.Load(dir);
                Lang = Guess(s.language);
            }
            catch { }
        }

        // 自动 = 跟随系统；其余按设置来
        public static string Guess(string setting)
        {
            if (setting == "zh" || setting == "ja" || setting == "en") return setting;
            string c = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            if (c == "zh") return "zh";
            if (c == "ja") return "ja";
            return "en";
        }
    }

    // A deferred automatic change belongs to precisely the file it was computed from.
    // Manual saves remain transactional: a failed click never reappears next startup.
    internal sealed class PreferenceFile
    {
        private string original, staged;
        internal bool Pending { get { return staged != null; } }

        private static string Fingerprint(string before, string after)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(before + "\0" + after)));
        }

        internal string Read(string path)
        {
            original = staged = null;
            try { original = File.ReadAllText(path, Encoding.UTF8); }
            catch (FileNotFoundException) { return null; }
            string pending;
            try { pending = File.ReadAllText(path + ".pending", Encoding.UTF8); }
            catch (FileNotFoundException) { return original; }
            int cut = pending.IndexOf('\n');
            if (cut <= 0) return original;
            string next = pending.Substring(cut + 1);
            if (pending.Substring(0, cut) == Fingerprint(original, next)) staged = next;
            return staged ?? original;
        }

        internal bool Save(string path, string next, bool retry)
        {
            if (Replace(path, next))
            {
                original = next;
                if (Pending)
                {
                    try { File.Delete(path + ".pending"); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    staged = null;
                }
                return true;
            }
            if (retry && next != staged && original != null &&
                Replace(path + ".pending", Fingerprint(original, next) + "\n" + next)) staged = next;
            return false;
        }

        private static bool Replace(string path, string contents)
        {
            string scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(scratch, contents, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(scratch, path, null); else File.Move(scratch, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { if (File.Exists(scratch)) File.Delete(scratch); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // 提醒档位：-1 关，0 低，1 中，2 高。默认低档（剩 25% 和剩 10% 各一次）。
    internal class AppSettings
    {
        public int notifyLevel = 0;
        public bool notifySound = true;
        internal const int DefaultNotifyVolume = 50;
        public int notifyVolume = DefaultNotifyVolume;
        public bool dailyPaceDefault = true;
        public bool resetCreditDefault = true;
        public bool autoUpdate = true;
        public string theme = "auto";
        public string language = "auto";   // auto / zh / ja / en
        public string codexPath = "";      // 手动指定或自动找到的 codex.exe
        public bool codexLookupAttempted;
        public bool bindingSetupDone;
        private string lastSettingsPage = "accounts";
        private string savedSettingsPage = "accounts";
        internal bool ReadBlocked { get; private set; }
        private bool migrationPending;
        private readonly PreferenceFile file = new PreferenceFile();

        internal string ResolveSettingsPage(string requestedPage)
        {
            return QuotaSettingsForm.PageOrAccounts(requestedPage ?? lastSettingsPage);
        }

        internal void RememberSettingsPage(string root, string page)
        {
            if (ReadBlocked) return;
            lastSettingsPage = QuotaSettingsForm.PageOrAccounts(page);
            if (lastSettingsPage != savedSettingsPage) Save(root);
        }
        internal bool HasCodex { get { return !String.IsNullOrEmpty(codexPath) && File.Exists(codexPath); } }

        internal string DetectCodexOnce(string root, Func<string> find)
        {
            if (!RetryRead(root)) return null;
            // A saved MSIX path may disappear when the Store updates Codex.
            if (HasCodex || (codexLookupAttempted && String.IsNullOrEmpty(codexPath))) return null;
            codexLookupAttempted = true;
            codexPath = find() ?? "";
            Save(root);
            return codexPath;
        }
        private readonly System.Collections.Generic.Dictionary<string, int> accountLevels = new System.Collections.Generic.Dictionary<string, int>();
        private readonly System.Collections.Generic.Dictionary<string, bool> accountDailyPace = new System.Collections.Generic.Dictionary<string, bool>();
        private readonly System.Collections.Generic.Dictionary<string, bool> accountResetCredit = new System.Collections.Generic.Dictionary<string, bool>();
        // Only a validated binding snapshot can associate a legacy slot with an identity.
        // Persist neither raw account identifiers nor the slot-to-identity mapping.
        private readonly Dictionary<string, string> preferenceKeys = new Dictionary<string, string>();
        private string PreferenceKey(string slot)
        {
            string key;
            return slot != null && preferenceKeys.TryGetValue(slot, out key) ? key : slot;
        }
        private static bool PreferenceKeyValid(string key)
        {
            return DisplayPolicy.ValidSlot(key) || Regex.IsMatch(key, @"\Aid-[0-9a-f]{64}\z");
        }
        private static bool MigrateSlot<T>(Dictionary<string, T> values, string slot, string owner)
        {
            T value;
            if (!values.TryGetValue(slot, out value)) return false;
            if (owner != null && !values.ContainsKey(owner)) values.Add(owner, value);
            values.Remove(slot);
            return true;
        }
        internal bool BindAlertPreferences(string root, IEnumerable<ConnectedSlot> accounts, QuotaReminderHistory history = null)
        {
            if (!RetryRead(root)) return false;
            preferenceKeys.Clear();
            bool changed = false;
            foreach (ConnectedSlot account in accounts)
            {
                string owner = null;
                if (account.connected)
                {
                    string identity = QuotaReminderHistory.IdentityKey(account.identity);
                    owner = "id-" + BitConverter.ToString(Convert.FromBase64String(identity)).Replace("-", "").ToLowerInvariant();
                    preferenceKeys[account.slot] = owner;
                    if (history != null && history.DifferentOwner(account.slot, identity)) owner = null;
                }
                changed |= MigrateSlot(accountLevels, account.slot, owner);
                changed |= MigrateSlot(accountDailyPace, account.slot, owner);
                changed |= MigrateSlot(accountResetCredit, account.slot, owner);
            }
            migrationPending |= changed;
            return FlushMigration(root);
        }
        internal bool FlushMigration(string root)
        {
            return !migrationPending || SaveSettings(root, true);
        }
        internal bool HasAccountLevel(string slot) { return slot != null && accountLevels.ContainsKey(PreferenceKey(slot)); }
        internal bool HasAccountDailyPace(string slot) { return slot != null && accountDailyPace.ContainsKey(PreferenceKey(slot)); }
        internal bool HasAccountResetCredit(string slot) { return slot != null && accountResetCredit.ContainsKey(PreferenceKey(slot)); }
        private bool Choice(Dictionary<string, bool> choices, string slot)
        {
            bool value;
            return slot == null || !choices.TryGetValue(PreferenceKey(slot), out value) || value;
        }
        internal bool DailyPaceChoice(string slot) { return Choice(accountDailyPace, slot); }
        internal bool ResetCreditChoice(string slot) { return Choice(accountResetCredit, slot); }
        internal bool DailyPaceFor(string slot) { return dailyPaceDefault && DailyPaceChoice(slot); }
        internal bool ResetCreditFor(string slot) { return resetCreditDefault && ResetCreditChoice(slot); }

        private bool SetChoice(string root, Dictionary<string, bool> choices, string slot, bool enabled)
        {
            if (!DisplayPolicy.ValidSlot(slot)) return false;
            string key = PreferenceKey(slot);
            bool previous;
            bool hadPrevious = choices.TryGetValue(key, out previous);
            choices[key] = enabled;
            if (Save(root)) return true;
            if (hadPrevious) choices[key] = previous;
            else choices.Remove(key);
            return false;
        }
        internal bool SetAccountResetCredit(string root, string slot, bool enabled)
        {
            return SetChoice(root, accountResetCredit, slot, enabled);
        }
        internal bool SetAccountDailyPace(string root, string slot, bool enabled)
        {
            return SetChoice(root, accountDailyPace, slot, enabled);
        }
        private bool SaveGate(string root, ref bool gate, bool enabled)
        {
            bool previous = gate;
            gate = enabled;
            if (Save(root)) return true;
            gate = previous;
            return false;
        }
        internal bool ApplyGlobalResetCredit(string root, bool enabled)
        {
            return SaveGate(root, ref resetCreditDefault, enabled);
        }
        internal bool ApplyGlobalDailyPace(string root, bool enabled)
        {
            return SaveGate(root, ref dailyPaceDefault, enabled);
        }
        internal int LevelFor(string slot)
        {
            int value;
            return slot != null && accountLevels.TryGetValue(PreferenceKey(slot), out value) ? value : notifyLevel;
        }
        internal bool SetAccountLevel(string root, string slot, int level)
        {
            if (!DisplayPolicy.ValidSlot(slot) || level < -1 || level > 2) return false;
            slot = PreferenceKey(slot);
            int previous;
            bool hadOverride = accountLevels.TryGetValue(slot, out previous);
            accountLevels[slot] = level;
            if (Save(root)) return true;
            if (hadOverride) accountLevels[slot] = previous;
            else accountLevels.Remove(slot);
            return false;
        }
        internal bool ApplyGlobalLevel(string root, int level)
        {
            if (level < -1 || level > 2) return false;
            int previousDefault = notifyLevel;
            var previousLevels = new System.Collections.Generic.Dictionary<string, int>(accountLevels);
            notifyLevel = level;
            accountLevels.Clear();
            if (Save(root)) return true;
            notifyLevel = previousDefault;
            foreach (var previous in previousLevels) accountLevels.Add(previous.Key, previous.Value);
            return false;
        }

        internal bool SetNotifySound(string root, bool enabled)
        {
            bool previous = notifySound;
            notifySound = enabled;
            if (Save(root)) return true;
            notifySound = previous;
            return false;
        }

        internal bool SetNotifyVolume(string root, int volume)
        {
            if (volume < 0 || volume > 100) return false;
            int previous = notifyVolume;
            notifyVolume = volume;
            if (Save(root)) return true;
            notifyVolume = previous;
            return false;
        }

        internal bool SetAutoUpdate(string root, bool enabled)
        {
            bool previous = autoUpdate;
            autoUpdate = enabled;
            if (Save(root)) return true;
            autoUpdate = previous;
            return false;
        }

        private static int ParseLevel(string value)
        {
            switch (value) { case "off": case "none": case "-1": return -1; case "medium": case "mid": case "1": return 1; case "high": case "2": return 2; default: return 0; }
        }
        private static string LevelKey(int value) { return value < 0 ? "off" : value == 1 ? "medium" : value >= 2 ? "high" : "low"; }

        // Old "off + individual on" meant that only named slots were enabled.
        // Preserve the effective choices for existing accounts on the first successful list.
        private static void UpgradeGate(ref bool gate, Dictionary<string, bool> choices)
        {
            if (gate || !choices.ContainsValue(true)) return;
            gate = true;
            foreach (char id in "abcde")
                if (!choices.ContainsKey(id.ToString())) choices[id.ToString()] = false;
        }

        public static AppSettings Load(string root)
        {
            AppSettings s = new AppSettings { ReadBlocked = true };
            s.RetryRead(root);
            return s;
        }

        // A missing file is a first run. A sharing/permission failure is not.
        // Read all bytes before changing anything, including automatic path detection.
        internal bool RetryRead(string root)
        {
            if (!ReadBlocked) return true;
            string text;
            try { text = file.Read(Path.Combine(root, "settings.txt")); }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            ParseSettings(this, (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            migrationPending = file.Pending;
            ReadBlocked = false;
            return true;
        }

        private static void ParseSettings(AppSettings s, string[] lines)
        {
            bool legacyAlerts = true;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim().ToLowerInvariant();
                if (k == "alertgates" && v == "1") legacyAlerts = false;
                else if (k == "codexpath")
                {
                    s.codexPath = line.Substring(eq + 1).Trim();
                }
                else if (k == "theme") s.theme = UiTheme.Normalize(v);
                else if (k == "lastsettingspage") s.savedSettingsPage = s.lastSettingsPage = QuotaSettingsForm.PageOrAccounts(v);
                else if (k == "bindingsetupdone") s.bindingSetupDone = v == "true";
                else if (k == "codexlookupattempted") s.codexLookupAttempted = v == "true";
                else if (k == "notifysound" && (v == "true" || v == "false")) s.notifySound = v == "true";
                else if (k == "dailypace" && (v == "true" || v == "false")) s.dailyPaceDefault = v == "true";
                else if (k == "resetcredit" && (v == "true" || v == "false")) s.resetCreditDefault = v == "true";
                else if (k == "autoupdate" && (v == "true" || v == "false")) s.autoUpdate = v == "true";
                else if (k == "notifyvolume")
                {
                    int volume;
                    if (Int32.TryParse(v, out volume) && volume >= 0 && volume <= 100) s.notifyVolume = volume;
                }
                else if (k.StartsWith("dailypace.") && PreferenceKeyValid(k.Substring(10)) && (v == "true" || v == "false"))
                    s.accountDailyPace[k.Substring(10)] = v == "true";
                else if (k.StartsWith("resetcredit.") && PreferenceKeyValid(k.Substring(12)) && (v == "true" || v == "false"))
                    s.accountResetCredit[k.Substring(12)] = v == "true";
                else if (k.StartsWith("notify.") && PreferenceKeyValid(k.Substring(7))) s.accountLevels[k.Substring(7)] = ParseLevel(v);
                else if (k == "language")
                {
                    if (v == "zh" || v == "ja" || v == "en" || v == "auto") s.language = v;
                }
                else if (k == "notifylevel")
                {
                    if (v == "off" || v == "none" || v == "-1") s.notifyLevel = -1;
                    else if (v == "low" || v == "0") s.notifyLevel = 0;
                    else if (v == "medium" || v == "mid" || v == "1") s.notifyLevel = 1;
                    else if (v == "high" || v == "2") s.notifyLevel = 2;
                }
            }
            if (legacyAlerts)
            {
                UpgradeGate(ref s.dailyPaceDefault, s.accountDailyPace);
                UpgradeGate(ref s.resetCreditDefault, s.accountResetCredit);
            }
        }

        public string Key() { return LevelKey(notifyLevel); }

        public string Display()
        {
            if (notifyLevel < 0) return L.T("关闭提醒");
            if (notifyLevel >= 2) return L.T("高档");
            if (notifyLevel == 1) return L.T("中档");
            return L.T("低档");
        }

        public bool Save(string root) { return SaveSettings(root, false); }
        private bool SaveSettings(string root, bool migration)
        {
            if (ReadBlocked || String.IsNullOrEmpty(root)) return false;
            string text = "# 额度提醒档位：off / low / medium / high" + Environment.NewLine
                        + "notifyLevel=" + Key() + Environment.NewLine
                        + "notifySound=" + (notifySound ? "true" : "false") + Environment.NewLine
                        + "notifyVolume=" + notifyVolume + Environment.NewLine
                        + "alertGates=1" + Environment.NewLine
                        + "dailyPace=" + (dailyPaceDefault ? "true" : "false") + Environment.NewLine
                        + "resetCredit=" + (resetCreditDefault ? "true" : "false") + Environment.NewLine
                        + "autoUpdate=" + (autoUpdate ? "true" : "false") + Environment.NewLine
                        + "# 语言：auto / zh / ja / en" + Environment.NewLine
                        + "language=" + language + Environment.NewLine
                        + "# 找不到 Codex 时可手填 codex.exe 完整路径" + Environment.NewLine
                        + (string.IsNullOrEmpty(codexPath) ? "" : "codexPath=" + codexPath + Environment.NewLine);
            text += "theme=" + UiTheme.Normalize(theme) + Environment.NewLine;
            text += "lastSettingsPage=" + lastSettingsPage + Environment.NewLine;
            text += "bindingSetupDone=" + bindingSetupDone.ToString().ToLowerInvariant() + Environment.NewLine;
            text += "codexLookupAttempted=" + codexLookupAttempted.ToString().ToLowerInvariant() + Environment.NewLine;
            foreach (string slot in accountLevels.Keys.OrderBy(key => key, StringComparer.Ordinal))
                text += "notify." + slot + "=" + LevelKey(accountLevels[slot]) + Environment.NewLine;
            foreach (string slot in accountDailyPace.Keys.OrderBy(key => key, StringComparer.Ordinal))
                text += "dailyPace." + slot + "=" + (accountDailyPace[slot] ? "true" : "false") + Environment.NewLine;
            foreach (string slot in accountResetCredit.Keys.OrderBy(key => key, StringComparer.Ordinal))
                text += "resetCredit." + slot + "=" + (accountResetCredit[slot] ? "true" : "false") + Environment.NewLine;
            if (!file.Save(Path.Combine(root, "settings.txt"), text, migration)) return false;
            savedSettingsPage = lastSettingsPage;
            migrationPending = false;
            return true;
        }
    }

    // 触发阈值。数组里是"已用百分比"，但用户是按"还剩多少"来描述的，两者必须换算清楚：
    //   低档  剩 25% / 剩 10%              → 已用 75 / 90
    //   中档  剩 75% / 剩 25% / 剩 10%     → 已用 25 / 75 / 90
    //   高档  剩 75% / 50% / 25% / 10%     → 已用 25 / 50 / 75 / 90
    // 别再照着"用掉 25%"去写低档——2026-11-13 就是这么错的，低档在剩 75% 就提前弹了。
    internal static class NotifyRules
    {
        public static int[] Tier(int level)
        {
            if (level >= 2) return new int[] { 25, 50, 75, 90 };
            if (level == 1) return new int[] { 25, 75, 90 };
            return new int[] { 75, 90 };
        }

        // 7天独立规则；5小时的Tier保持原样。100%耗尽由NotifyWindow单独处理。
        internal static bool IsLargePro(string plan)
        {
            string key = PlanNames.Normalize(plan);
            return key == "pro_200" || key == "pro_500";
        }

        internal static int WeeklyTier(int level, string plan)
        {
            if (level < 0) return -1;
            return Math.Min(level, 2) + (IsLargePro(plan) ? 1 : 0);
        }

        internal static int WeeklyStep(int level, string plan)
        {
            int tier = WeeklyTier(level, plan);
            return tier == 3 ? 1 : tier == 2 ? 10 : 0;
        }

        public static int[] LongTier(int level) { return LongTier(level, null); }
        public static int[] LongTier(int level, string plan)
        {
            if (level < 0) return new int[0];
            int step = WeeklyStep(level, plan);
            if (step > 0)
            {
                int[] thresholds = new int[99 / step];
                for (int i = 0; i < thresholds.Length; i++) thresholds[i] = (i + 1) * step;
                return thresholds;
            }
            if (WeeklyTier(level, plan) == 1) return new int[] { 25, 50, 75, 90 };
            return new int[] { 85, 95 };
        }
        public static int[] LongFixed() { return LongTier(0); }

        internal static bool CanShowRecovery(string plan, int days)
        {
            return !PlanNames.Normalize(plan).StartsWith("pro_", StringComparison.Ordinal) || days == 7;
        }

        internal static string RecoveryBody(int days, bool early = false)
        {
            return early && days == 7 ? L.T("7天额度提前重置") :
                L.F("{0}额度已恢复", days == 0 ? L.T("5 小时") : L.F("{0} 天", days));
        }

        internal static string DailyPaceBody()
        {
            return L.T("已达今日推荐用量");
        }

        internal static string LocalDateAndTime(double unixSec)
        {
            if (Double.IsNaN(unixSec) || Double.IsInfinity(unixSec) || unixSec <= 0 || unixSec > 253402300799) return "";
            DateTime at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unixSec).ToLocalTime();
            string clock = at.ToString("HH:mm");
            if (at.Year != DateTime.Now.Year) return L.F("{0}年{1}月{2}日 {3}", at.Year, at.Month, at.Day, clock);
            return L.F("{0}月{1}日 {2}", at.Month, at.Day, clock);
        }

        internal static string ResetCreditCountdown(double unixSec)
        {
            if (Double.IsNaN(unixSec) || Double.IsInfinity(unixSec) || unixSec <= 0 || unixSec > 253402300799) return "";
            DateTime at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unixSec);
            TimeSpan left = at - DateTime.UtcNow;
            if (left.TotalMinutes < 1) return L.F("{0} 分钟", 1);
            if (left.TotalDays >= 1) return L.F("{0} 天 {1} 小时", (int)left.TotalDays, left.Hours);
            if (left.TotalHours >= 1) return L.F("{0} 小时 {1} 分", (int)left.TotalHours, left.Minutes);
            return L.F("{0} 分钟", Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)));
        }

        internal static string ResetCreditNewBody(double soonestExpiresAt)
        {
            string line1 = L.T("收到新重置券");
            string clock = LocalDateAndTime(soonestExpiresAt);
            string line2 = String.IsNullOrEmpty(clock) ? L.T("可在 Codex 中手动使用") : L.F("{0} 过期", clock);
            return line1 + "\n" + line2;
        }

        internal static string ResetCreditExpiringBody(double soonestExpiresAt)
        {
            string line1 = L.T("重置券即将过期");
            string left = ResetCreditCountdown(soonestExpiresAt);
            string line2 = String.IsNullOrEmpty(left) ? L.T("可在 Codex 中手动使用") : L.F("{0}后过期", left);
            return line1 + "\n" + line2;
        }
    }

    // 一个额度窗口的提醒状态。
    // 关键：查询是跳着走的（7 天额度 5 分钟才一次），所以用"跨过"判断而不是"等于"；
    // 额度重置后重新上膛；程序刚启动时先静默记基线，不立刻弹。
    internal class NotifyWindow
    {
        public string name = "";
        public int[] thresholds = new int[0];
        internal double WindowMinutes;

        private double ResetToleranceSeconds { get { return QuotaWindow.WindowDeadlineTolerance(WindowMinutes); } }

        private const double MinUsedForRecovery = 1.0;
        private double lastUsed = -1;
        private double lastReset = -1;
        private double lastReadAt;
        internal bool HadUsage { get { return usedInWindow; } }
        internal double ReadAt { get { return lastReadAt; } }
        internal bool AwaitingHistory;
        internal void MergeDelivery(SavedSample sample)
        {
            if (sample.ReadAt != lastReadAt || sample.Reset != lastReset) return;
            if (sample.Fired != null) fired.UnionWith(sample.Fired);
            usedInWindow |= sample.UsedInWindow;
            emptyFired |= sample.EmptyFired;
        }
        internal void ReleaseUndelivered(int step)
        {
            if (step == 100) emptyFired = false;
            else fired.Remove(step);
        }
        internal double CorrectedFrom { get; private set; }
        private bool emptyFired;
        private bool usedInWindow;
        private readonly System.Collections.Generic.HashSet<int> fired =
            new System.Collections.Generic.HashSet<int>();

        internal sealed class SavedSample
        {
            public double Used, Reset, ReadAt;
            public bool EmptyFired, UsedInWindow;
            public int[] Fired;
        }

        internal bool HasSample { get { return lastUsed >= 0; } }

        internal SavedSample Capture()
        {
            var sent = new int[fired.Count];
            fired.CopyTo(sent);
            return new SavedSample { Used = lastUsed, Reset = lastReset, ReadAt = lastReadAt, EmptyFired = emptyFired,
                UsedInWindow = usedInWindow, Fired = sent };
        }

        internal void Restore(SavedSample sample, double currentReset)
        {
            if (HasSample || sample == null || !(sample.Used >= 0 && sample.Used <= 100) ||
                !(currentReset > 0 && sample.Reset > 0 && Math.Abs(currentReset - sample.Reset) <= ResetToleranceSeconds)) return;
            lastUsed = sample.Used;
            lastReset = sample.Reset;
            lastReadAt = sample.ReadAt;
            emptyFired = sample.EmptyFired;
            usedInWindow = sample.UsedInWindow;
            // 旧版周额度记录只保存了整十的提醒。升级后不要因读数短暂回退再补响。
            if (WindowMinutes == QuotaWindow.WeeklyMinutes && thresholds.Length > 0 && thresholds[0] == 1)
                foreach (int threshold in thresholds)
                    if (threshold <= lastUsed) fired.Add(threshold);
            if (sample.Fired != null)
                foreach (int threshold in sample.Fired)
                    // Delivery history belongs to the period, including steps in a temporarily inactive tier.
                    if (threshold > 0 && threshold < 100) fired.Add(threshold);
        }

        internal void CorrectDeadline(double previousReset, double correctedReset)
        {
            if (lastReset <= 0 || Math.Abs(lastReset - previousReset) <= ResetToleranceSeconds)
                lastReset = correctedReset;
        }

        // 本次采样是否刚跨到"用光"。由调用方决定发不发耗尽提示。
        public bool Exhausted;
        public bool Recovered { get; private set; }

        // 返回本次触发的阈值；0 表示没触发
        public int Fire(double used, double resetsAt, bool confirmedNewWindow = false)
        {
            return FireAt(used, resetsAt, confirmedNewWindow, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        internal bool ShortRollover(double previous, double current, double now)
        {
            return WindowMinutes == QuotaWindow.FiveHourMinutes && previous > 0 && previous <= now &&
                current > now && current - previous > ResetToleranceSeconds &&
                current <= now + 60 * WindowMinutes + ResetToleranceSeconds;
        }

        internal bool ShortCorrection(double previous, double current, double now, double readAt)
        {
            // Both deadlines still cover the preceding sample. A moving clock alone
            // must not rearm exhaustion, suppress a crossing or announce a recovery.
            return WindowMinutes > 0 && !QuotaWindow.IsLong(WindowMinutes) &&
                previous > now && current > now && readAt > 0 && readAt <= now &&
                current - WindowMinutes * 60 <= readAt;
        }

        internal int FireAt(double used, double resetsAt, bool confirmedNewWindow, double now)
        {
            Exhausted = false;
            Recovered = false;
            CorrectedFrom = 0;
            if (used < 0)
            {
                lastUsed = -1;
                return 0;
            }

            bool hasResetTimes = lastReset > 0 && resetsAt > 0;
            bool shortWindow = WindowMinutes > 0 && !QuotaWindow.IsLong(WindowMinutes);
            bool largeDrop = !hasResetTimes && WindowMinutes != QuotaWindow.WeeklyMinutes && lastUsed >= 0 && used + 30 < lastUsed;
            bool cleared = hasResetTimes && shortWindow && lastUsed > 0 && used == 0;
            bool moved = hasResetTimes && Math.Abs(resetsAt - lastReset) > ResetToleranceSeconds;
            if (moved && !cleared && !confirmedNewWindow && ShortCorrection(lastReset, resetsAt, now, lastReadAt))
            {
                CorrectedFrom = lastReset;
                moved = false;
            }
            lastReadAt = now;
            // A short window can cross thresholds while offline. Require a known
            // elapsed cutoff and a plausible new one, never just a date correction.
            bool shortRollover = lastUsed >= 0 && ShortRollover(lastReset, resetsAt, now);
            bool reset = confirmedNewWindow || moved || largeDrop || cleared;
            if (reset)
            {
                Recovered = confirmedNewWindow || (usedInWindow && lastUsed > used &&
                    (cleared || (hasResetTimes ? resetsAt > lastReset + ResetToleranceSeconds : largeDrop)));
                fired.Clear();
                emptyFired = false;
                usedInWindow = used >= MinUsedForRecovery;
                // A verified new window starts at zero, including when its first read already has usage.
                lastUsed = confirmedNewWindow || shortRollover ? 0 : used;
                lastReset = resetsAt;
                if (shortRollover && QuotaWindow.IsExhausted(used)) Recovered = false;
                if (!confirmedNewWindow && !shortRollover) return 0;
            }

            if (used >= MinUsedForRecovery) usedInWindow = true;
            bool baseline = lastUsed < 0;
            double prev = lastUsed;
            lastUsed = used;
            lastReset = resetsAt;
            // A corrected reading after exhaustion must not rearm a newly selected tier.
            if (baseline || emptyFired) return 0;

            // 用光了：单独一档，不走阈值表，因为文案和提示音都不一样
            if (!QuotaWindow.IsExhausted(prev) && QuotaWindow.IsExhausted(used))
            {
                emptyFired = true;
                Exhausted = true;
                fired.UnionWith(thresholds);
                return 0;
            }

            int best = 0;
            foreach (int t in thresholds)
            {
                if (prev < t && used >= t && fired.Add(t)) best = Math.Max(best, t);
            }
            return best;
        }
    }

    // 自绘提醒小窗：跟随设置窗采用系统 DWM 亚克力材质与圆角（老系统自动回退为实色圆角），
    // 不走系统通知中心，也不抢焦点。
    internal class ToastForm : Form
    {
        private const int CardW = 320, CardH = 88;
        private const int TextInset = 27;
        private const int CornerRadius = UiTheme.WindowRadius;

        private readonly float dpiScale;
        private readonly string titleText;
        private readonly int accountNumber;
        private readonly string titleSuffix;
        private readonly string bodyText;
        private readonly string resetText;
        private readonly string emailMask;
        private readonly bool updateNotice;
        private readonly int? dailyPaceRemaining;
        private readonly QuotaActivity activity;
        private readonly Color accountColor;
        private bool layered = true;
        private readonly UiLiveBackdrop backdrop;
        internal bool GlassEnabled { get { return layered && backdrop.Frame != null; } }
        private readonly EventHandler themeChanged;
        private readonly Font smallFont;
        private readonly Font titleFont;
        private readonly Font titleBoldFont;
        private readonly Font bodyFont;
        private readonly System.Windows.Forms.Timer life;

        // 进场/退场动画：从屏幕右边缘滑进来，停 7 秒，再原路滑回去
        private System.Windows.Forms.Timer anim;
        private int animElapsed;
        private int animDuration;
        private bool animIn;
        private bool dismissing;
        private int endX;
        private int yPos;
        private const int SlideInMs = 260;
        private const int SlideOutMs = 200;
        private const int FrameMs = 15;

        internal Action<Action> SynchronizeSlideIn { private get; set; }
        internal Action EnteredWorkArea { private get; set; }

        public ToastForm(string title, string body, string slot = null, string email = null)
            : this(title, body, slot, email, null)
        {
        }

        internal ToastForm(string title, string body, string slot, string email, int? dailyPaceRemaining,
            bool updateNotice = false, float? scale = null, QuotaActivity activity = null)
        {
            this.updateNotice = updateNotice;
            this.activity = activity != null && activity.Bars > 0 ? activity : null;
            this.dailyPaceRemaining = dailyPaceRemaining.HasValue ? (int?)Math.Max(0, Math.Min(100, dailyPaceRemaining.Value)) : null;
            dpiScale = scale ?? UiTheme.SystemDpiScale();
            accountNumber = UiTheme.AccountNumber(slot);
            titleSuffix = accountNumber > 0 && !String.IsNullOrEmpty(title) ? " · " + title : "";
            titleText = accountNumber > 0 ? L.F("账号 {0}", accountNumber) + titleSuffix : title;
            string[] lines = body.Split(new[] { '\n', '｜' }, 2);
            bodyText = lines[0].Trim();
            resetText = lines.Length > 1 ? lines[1].Trim() : "";
            accountColor = UiTheme.AccountColor(slot);
            emailMask = AccountEmailMask.Safe(email, "");
            smallFont = UiTheme.UiFont(8.5f);
            titleFont = UiTheme.UiFont(9.25f);
            titleBoldFont = UiTheme.UiFont(9.25f, FontStyle.Bold);
            bodyFont = UiTheme.UiFont(12f, FontStyle.Bold);

            Text = titleText;
            AccessibleName = titleText + " " + emailMask + " " + body;
            if (this.activity != null) AccessibleDescription = QuotaActivityVisual.Describe(this.activity);
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(UiTheme.S(updateNotice ? 188 : CardW, dpiScale),
                UiTheme.S(updateNotice ? 73 : CardH, dpiScale));
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : UiTheme.Surface;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            life = new System.Windows.Forms.Timer();
            life.Interval = 7000;
            life.Tick += delegate { life.Stop(); Dismiss(); };

            // 位置固定：右下角，离屏幕边和任务栏各 16px；进场前先藏在屏幕右边缘外面
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int edge = UiTheme.S(16, dpiScale);
            yPos = wa.Bottom - Height - edge;
            endX = wa.Right - Width - edge;
            Location = new Point(wa.Right, yPos);

            backdrop = new UiLiveBackdrop(delegate { return Bounds; }, PresentLayeredSurface);
            themeChanged = delegate { ApplyWindowTheme(); };
            UiTheme.Changed += themeChanged;
        }

        // 不抢焦点：弹出来的时候仍然可以继续打字
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiLayeredSurface.SetTopmostWithoutActivation(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            // Windows can ask despite WS_EX_NOACTIVATE when active window tracking is enabled.
            if (m.Msg == 0x0021) // WM_MOUSEACTIVATE
            {
                m.Result = (IntPtr)3; // MA_NOACTIVATE, keep the click that dismisses the toast.
                return;
            }
            base.WndProc(ref m);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE
                if (layered) cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        private void ApplyWindowTheme()
        {
            BackColor = SystemInformation.HighContrast ? SystemColors.Window : UiTheme.Surface;
            if (IsHandleCreated && Visible && layered) PresentLayeredSurface();
            else Invalidate();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            backdrop.CaptureInitial(new Rectangle(endX, yPos, Width, Height));
            PresentLayeredSurface();
            if (layered && Environment.GetEnvironmentVariable("QUOTA_TOAST_STATIC") != "1") backdrop.Start(this);
            Action slideIn = delegate { if (!IsDisposed && !dismissing) StartAnim(true); };
            if (SynchronizeSlideIn == null) slideIn();
            else SynchronizeSlideIn(slideIn);
        }

        private void PresentLayeredSurface()
        {
            using (Bitmap surface = RenderSurface(backdrop.Frame))
                if (UiLayeredSurface.Present(Handle, surface, Location, 255)) return;

            backdrop.Stop();
            layered = false;
            RecreateHandle();
            UiTheme.ClipRoundedWindow(this, UiTheme.S(CornerRadius, dpiScale));
            Invalidate();
        }

        // 缓出曲线：起步快、收尾慢，跟系统通知的手感接近
        private void StartAnim(bool slideIn)
        {
            animIn = slideIn;
            animElapsed = 0;
            animDuration = slideIn ? SlideInMs : SlideOutMs;
            if (anim == null)
            {
                anim = new System.Windows.Forms.Timer();
                anim.Interval = FrameMs;
                anim.Tick += OnAnimTick;
            }
            anim.Start();
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            animElapsed += FrameMs;
            double t = animElapsed >= animDuration ? 1.0 : (double)animElapsed / animDuration;
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);

            if (animIn)
            {
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                int x = (int)Math.Round(work.Right + (endX - work.Right) * eased);
                Location = new Point(x, yPos);
                if (EnteredWorkArea != null && Visible && work.IntersectsWith(Bounds))
                {
                    Action entered = EnteredWorkArea;
                    EnteredWorkArea = null;
                    entered();
                }
                if (t >= 1.0)
                {
                    anim.Stop();
                    Location = new Point(endX, yPos);
                    life.Start();
                }
            }
            else
            {
                int from = endX;
                int to = Screen.PrimaryScreen.WorkingArea.Right;
                Location = new Point((int)Math.Round(from + (to - from) * eased), yPos);
                if (t >= 1.0)
                {
                    anim.Stop();
                    Close();
                }
            }
        }

        private void Dismiss()
        {
            if (dismissing) return;
            dismissing = true;
            life.Stop();
            backdrop.Stop();
            StartAnim(false);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Dismiss();
        }

        private Color CardBorderColor()
        {
            if (accountNumber <= 0) return UiTheme.Border;
            return UiTheme.Dark
                ? Color.FromArgb(156, UiTheme.Blend(UiTheme.Border, accountColor, 165))
                : Color.FromArgb(170, UiTheme.Blend(UiTheme.Border, accountColor, 145));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (layered) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var outline = UiTheme.Round(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), UiTheme.S(CornerRadius, dpiScale)))
            using (var edge = new Pen(SystemInformation.HighContrast ? SystemColors.WindowFrame : CardBorderColor(), 1f))
                e.Graphics.DrawPath(edge, outline);
            PaintContent(e.Graphics);
        }

        internal Bitmap RenderSurface(Bitmap backdrop = null)
        {
            Rectangle area = new Rectangle(0, 0, Width, Height);
            using (var plate = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                plate.SetResolution(96f * dpiScale, 96f * dpiScale);
                using (Graphics graphics = Graphics.FromImage(plate))
                {
                    if (backdrop != null && !SystemInformation.HighContrast) UiBackdrop.PaintOverlay(graphics, area, backdrop);
                    else graphics.Clear(BackColor);
                }
                int radius = UiTheme.S(CornerRadius, dpiScale);
                using (Graphics graphics = Graphics.FromImage(plate))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    RectangleF outline = new RectangleF(1, 1, Width - 2, Height - 2);
                    if (!SystemInformation.HighContrast)
                    {
                        UiBackdrop.DrawGlassEdge(graphics, outline, radius - 1);
                        if (accountNumber > 0)
                        {
                            using (var shape = UiTheme.Round(outline, radius - 1))
                            using (var rim = new Pen(CardBorderColor(), Math.Max(1f, dpiScale)))
                                graphics.DrawPath(rim, shape);
                        }
                    }
                    else
                    {
                        using (var shape = UiTheme.Round(outline, radius - 1))
                        using (var edge = new Pen(SystemColors.WindowFrame))
                            graphics.DrawPath(edge, shape);
                    }
                    PaintContent(graphics);
                }

                var surface = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (Graphics alpha = Graphics.FromImage(surface))
                using (var shape = UiTheme.Round(area, radius))
                using (var fill = new TextureBrush(plate, WrapMode.Clamp))
                {
                    alpha.SmoothingMode = SmoothingMode.AntiAlias;
                    alpha.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    alpha.FillPath(fill, shape);
                }
                return surface;
            }
        }

        internal Bitmap RenderCurrentSurface() { return RenderSurface(layered ? backdrop.Frame : null); }

        private void PaintContent(Graphics g)
        {
            Color detailColor = SystemInformation.HighContrast ? SystemColors.WindowText :
                (UiTheme.Dark ? UiBackdrop.PopupTextColor : UiTheme.GlassMuted);
            Color textColor = SystemInformation.HighContrast ? SystemColors.WindowText : UiBackdrop.PopupTextColor;
            int textLeft;
            if (dailyPaceRemaining.HasValue)
            {
                int barX = UiTheme.S(13, dpiScale), barW = Math.Max(4, UiTheme.S(5, dpiScale)), barY = UiTheme.S(16, dpiScale);
                int barH = Math.Max(barW * 2, ClientSize.Height - barY * 2);
                RectangleF trackRect = new RectangleF(barX, barY, barW, barH);
                Color trackBg = UiTheme.Dark ? Color.FromArgb(48, 255, 255, 255) : Color.FromArgb(36, 28, 36, 48);
                Color trackRim = dailyPaceRemaining.Value <= 0
                    ? Color.FromArgb(145, 211, 83, 96)
                    : (UiTheme.Dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(28, 28, 36, 48));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath trackPath = UiTheme.Round(trackRect, barW / 2f))
                using (var trackBrush = new SolidBrush(trackBg))
                using (var rimPen = new Pen(trackRim, 1f))
                {
                    g.FillPath(trackBrush, trackPath);
                    g.DrawPath(rimPen, trackPath);
                }
                if (dailyPaceRemaining.Value > 0)
                {
                    float fillH = Math.Min(barH, Math.Max(barW, (float)Math.Round(barH * dailyPaceRemaining.Value / 100.0)));
                    RectangleF fillRect = new RectangleF(barX, barY + barH - fillH, barW, fillH);
                    Color fillColor = UiTheme.QuotaColor(dailyPaceRemaining.Value);
                    Color fillTop = ControlPaint.Light(fillColor, .18f);
                    Color fillBottom = ControlPaint.Dark(fillColor, .14f);
                    using (GraphicsPath fillPath = UiTheme.Round(fillRect, barW / 2f))
                    using (var fillBrush = new LinearGradientBrush(fillRect, fillTop, fillBottom, 90f))
                        g.FillPath(fillBrush, fillPath);
                }
                textLeft = UiTheme.S(TextInset, dpiScale);
            }
            else
            {
                textLeft = UiTheme.S(16, dpiScale);
            }

            int rightPad = UiTheme.S(29, dpiScale), tailPad = UiTheme.S(16, dpiScale);
            int headerY = UiTheme.S(9, dpiScale), headerH = UiTheme.S(21, dpiScale);
            int rightLimit = ClientSize.Width - rightPad;
            int cursorX = textLeft;
            int emailGap = UiTheme.S(8, dpiScale), measurePad = UiTheme.S(2, dpiScale);
            int emailSpace = emailMask.Length > 0
                ? emailGap + MeasureToastText(g, emailMask.Substring(0, emailMask.IndexOf('@')) + "…", smallFont) + measurePad : 0;

            if (accountNumber > 0)
            {
                int dotSize = Math.Max(6, UiTheme.S(7, dpiScale));
                int dotY = headerY + (headerH - dotSize) / 2;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var dotBrush = new SolidBrush(accountColor))
                    g.FillEllipse(dotBrush, cursorX, dotY, dotSize, dotSize);
                cursorX += dotSize + UiTheme.S(6, dpiScale);

                string acctLabel = L.F("账号 {0}", accountNumber);
                int acctW = MeasureToastText(g, acctLabel, titleBoldFont) + measurePad;
                acctW = Math.Min(Math.Max(1, rightLimit - cursorX), acctW);
                DrawToastText(g, acctLabel, titleBoldFont, new Rectangle(cursorX, headerY, acctW, headerH), accountColor);
                cursorX += acctW;

                if (!String.IsNullOrEmpty(titleSuffix) && cursorX < rightLimit)
                {
                    int sufW = MeasureToastText(g, titleSuffix, titleFont) + measurePad;
                    sufW = Math.Min(Math.Max(1, rightLimit - cursorX - emailSpace), sufW);
                    DrawToastText(g, titleSuffix, titleFont, new Rectangle(cursorX, headerY, sufW, headerH), textColor, fit: true);
                    cursorX += sufW;
                }
            }
            else
            {
                int titleWidth = Math.Min(Math.Max(1, rightLimit - textLeft),
                    MeasureToastText(g, titleText, titleFont) + UiTheme.S(3, dpiScale));
                DrawToastText(g, titleText, titleFont, new Rectangle(textLeft, headerY, titleWidth, headerH), textColor);
                cursorX = textLeft + titleWidth;
            }

            int emailLeft = cursorX + emailGap;
            int emailWidth = rightLimit - emailLeft;
            if (emailSpace > 0 && emailWidth > 0)
            {
                string emailLabel = FitEmailLabel(g, smallFont, emailMask, emailWidth - measurePad);
                DrawToastText(g, emailLabel, smallFont, new Rectangle(emailLeft, headerY, emailWidth, headerH), detailColor);
            }

            int contentWidth = ClientSize.Width - textLeft - tailPad;
            bool hasDetail = !String.IsNullOrEmpty(resetText);
            int bodyY = updateNotice ? 33 : hasDetail ? 30 : 37;
            int cx = ClientSize.Width - UiTheme.S(17, dpiScale), cy = UiTheme.S(19, dpiScale), arm = UiTheme.S(4, dpiScale);
            int closeRight = cx + arm;
            int detailTop = UiTheme.S(updateNotice ? 65 : 57, dpiScale);
            int detailHeight = UiTheme.S(18, dpiScale);
            int detailWidth = contentWidth;
            if (activity != null)
            {
                Func<int, int> s = delegate(int value) { return UiTheme.S(value, dpiScale); };
                int glyphLeft = closeRight - s(QuotaActivityVisual.GlyphWidth);
                detailWidth = Math.Min(contentWidth, glyphLeft - s(10) - textLeft);
                QuotaActivityVisual.DrawBars(g, glyphLeft, detailTop + detailHeight / 2, s, activity.Bars);
            }
            DrawToastText(g, bodyText, bodyFont, new Rectangle(textLeft, UiTheme.S(bodyY, dpiScale),
                contentWidth, UiTheme.S(28, dpiScale)), textColor, fit: true);
            if (hasDetail)
                DrawToastText(g, resetText, smallFont, new Rectangle(textLeft, detailTop, detailWidth, detailHeight),
                    detailColor, fit: true);

            using (Pen pen = new Pen(detailColor, Math.Max(1.1f, 1.2f * dpiScale)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawLine(pen, cx - arm, cy - arm, closeRight, cy + arm);
                g.DrawLine(pen, cx - arm, cy + arm, closeRight, cy - arm);
            }
        }

        internal static string FitEmailLabel(Graphics graphics, Font font, string email, int width)
        {
            if (MeasureToastText(graphics, email, font) <= width) return email;

            int maskStart = email.IndexOf("***", StringComparison.Ordinal);
            string prefix = email.Substring(0, maskStart);
            string domain = email.Substring(maskStart + 3);
            for (int count = 2; count >= 1; count--)
            {
                string shortened = prefix + new string('*', count) + domain;
                if (MeasureToastText(graphics, shortened, font) <= width) return shortened;
            }

            const string ellipsis = "…";
            if (MeasureToastText(graphics, ellipsis, font) > width) return "";
            int low = 0, high = email.Length - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (MeasureToastText(graphics, email.Substring(0, mid) + ellipsis, font) <= width) low = mid;
                else high = mid - 1;
            }
            return email.Substring(0, low) + ellipsis;
        }

        internal static int MeasureToastText(Graphics graphics, string text, Font font)
        {
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                format.FormatFlags |= StringFormatFlags.NoWrap;
                return (int)Math.Ceiling(graphics.MeasureString(text, font, PointF.Empty, format).Width);
            }
        }

        private static void DrawToastText(Graphics graphics, string text, Font font, Rectangle bounds, Color color, bool fit = false)
        {
            PixelOffsetMode previousOffset = graphics.PixelOffsetMode;
            graphics.PixelOffsetMode = PixelOffsetMode.Default;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            try
            {
                using (var format = new StringFormat(StringFormat.GenericTypographic))
                using (var brush = new SolidBrush(color))
                {
                    format.LineAlignment = StringAlignment.Center;
                    format.Trimming = StringTrimming.EllipsisCharacter;
                    format.FormatFlags |= StringFormatFlags.NoWrap;
                    if (fit && !String.IsNullOrEmpty(text))
                    {
                        float width = graphics.MeasureString(text, font, PointF.Empty, format).Width;
                        if (width > bounds.Width)
                        {
                            using (var fitted = new Font(font.FontFamily, font.Size * (bounds.Width - 1) / width, font.Style))
                                graphics.DrawString(text, fitted, brush, bounds, format);
                            return;
                        }
                    }
                    graphics.DrawString(text, font, brush, bounds, format);
                }
            }
            finally { graphics.PixelOffsetMode = previousOffset; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                UiTheme.Changed -= themeChanged;
                backdrop.Dispose();
                life.Dispose();
                if (anim != null) { anim.Dispose(); anim = null; }
                smallFont.Dispose();
                titleFont.Dispose();
                titleBoldFont.Dispose();
                bodyFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // 找本机的 codex.exe。顺序：环境变量 → 正在运行的进程 → LocalAppData → 商店应用 → PATH。
    // 正在运行的进程排第二，是因为 Codex 桌面版开着的时候这是最准的一条线索。
    internal static class CodexFinder
    {
        private const string StorePackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
        private const int InsufficientBuffer = 122;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr names, ref uint length, IntPtr buffer);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

        public static string Find()
        {
            string p;
            p = FromEnv(); if (p != null) return p;
            p = FromRunning(); if (p != null) return p;
            p = FromLocalAppDataBin(); if (p != null) return p;
            p = FindPackagedCli(); if (p != null) return p;
            p = FromPath(); if (p != null) return p;
            return "";
        }

        private static string FromEnv()
        {
            string v = Environment.GetEnvironmentVariable("CODEX_CLI_PATH");
            return (!string.IsNullOrEmpty(v) && File.Exists(v)) ? v : null;
        }

        private static string FromRunning()
        {
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.ProcessName.IndexOf("codex", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string path = null;
                        try { path = p.MainModule.FileName; } catch { }
                        if (!string.IsNullOrEmpty(path)
                            && String.Equals(Path.GetFileName(path), "codex.exe", StringComparison.OrdinalIgnoreCase)
                            && !File.Exists(Path.Combine(Path.GetDirectoryName(path), "resources", "codex.exe"))
                            && File.Exists(path))
                        {
                            return path;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return null;
        }

        private static string FromLocalAppDataBin()
        {
            try
            {
                string root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"OpenAI\Codex\bin");
                return NewestIn(root);
            }
            catch { return null; }
        }

        internal static string FindPackagedCli()
        {
            IntPtr names = IntPtr.Zero, buffer = IntPtr.Zero;
            try
            {
                // Registered locations also cover non-default drives and restricted WindowsApps listings.
                uint count = 0, length = 0;
                if (GetPackagesByPackageFamily(StorePackageFamily, ref count, IntPtr.Zero, ref length, IntPtr.Zero) != InsufficientBuffer)
                    return null;
                names = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
                buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
                if (GetPackagesByPackageFamily(StorePackageFamily, ref count, names, ref length, buffer) != 0) return null;
                string best = null;
                Version newest = new Version();
                for (int i = 0; i < count; i++)
                {
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                    if (String.IsNullOrEmpty(name)) continue;
                    string[] parts = name.Split('_');
                    Version version;
                    if (parts.Length < 5 || !Version.TryParse(parts[1], out version) || version < newest) continue;
                    uint size = 0;
                    if (GetPackagePathByFullName(name, ref size, null) != InsufficientBuffer || size == 0) continue;
                    var path = new StringBuilder((int)size);
                    if (GetPackagePathByFullName(name, ref size, path) != 0) continue;
                    string candidate = Path.Combine(path.ToString(), @"app\resources\codex.exe");
                    if (!File.Exists(candidate)) continue;
                    best = candidate;
                    newest = version;
                }
                return best;
            }
            catch (EntryPointNotFoundException) { return null; }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (names != IntPtr.Zero) Marshal.FreeHGlobal(names);
            }
        }

        internal static string BundledNode(string codexPath)
        {
            if (String.IsNullOrEmpty(codexPath) || !Path.IsPathRooted(codexPath) || !File.Exists(codexPath)) return null;
            string candidate = Path.Combine(Path.GetDirectoryName(codexPath), @"cua_node\bin\node.exe");
            return File.Exists(candidate) ? candidate : null;
        }

        // 用户指定一个文件夹时用：本层 → app\resources（商店版布局）→ 下一层子目录，取最新的
        public static string FindInFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

            string[] direct =
            {
                Path.Combine(dir, @"app\resources\codex.exe"),
                Path.Combine(dir, @"resources\codex.exe"),
                Path.Combine(dir, "codex.exe"),
            };
            foreach (string cand in direct)
            {
                if (File.Exists(cand)) return cand;
            }

            // 往下扫两层：够覆盖 bin\<hash>\codex.exe 和 商店版 app\resources\codex.exe，
            // 又不会在用户误选 C:\ 的时候把整块盘翻一遍
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            int visited = 0;
            DateTime deadline = DateTime.Now.AddSeconds(5);
            System.Collections.Generic.Queue<string> queue = new System.Collections.Generic.Queue<string>();
            queue.Enqueue(dir);
            for (int depth = 0; depth <= 2 && queue.Count > 0; depth++)
            {
                int count = queue.Count;
                for (int i = 0; i < count; i++)
                {
                    if (visited++ > 800 || DateTime.Now > deadline) break;
                    string cur = queue.Dequeue();
                    string cand = Path.Combine(cur, "codex.exe");
                    if (File.Exists(cand))
                    {
                        DateTime time = File.GetLastWriteTimeUtc(cand);
                        if (time > bestTime) { bestTime = time; best = cand; }
                        continue;
                    }
                    try
                    {
                        foreach (string d in Directory.GetDirectories(cur)) queue.Enqueue(d);
                    }
                    catch { }
                }
            }
            return best;
        }

        private static string FromPath()
        {
            try
            {
                string pathVar = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrEmpty(pathVar)) return null;
                foreach (string part in pathVar.Split(';'))
                {
                    string dir = part.Trim();
                    if (dir.Length == 0) continue;
                    string cand = Path.Combine(dir, "codex.exe");
                    if (File.Exists(cand)) return cand;
                }
            }
            catch { }
            return null;
        }

        private static string NewestIn(string root)
        {
            if (!Directory.Exists(root)) return null;
            string best = null;
            DateTime bestTime = DateTime.MinValue;
            string direct = Path.Combine(root, "codex.exe");
            if (File.Exists(direct)) { best = direct; bestTime = File.GetLastWriteTimeUtc(direct); }
            try
            {
                foreach (string d in Directory.GetDirectories(root))
                {
                    string cand = Path.Combine(d, "codex.exe");
                    if (!File.Exists(cand)) continue;
                    DateTime time = File.GetLastWriteTimeUtc(cand);
                    if (time > bestTime) { bestTime = time; best = cand; }
                }
            }
            catch { }
            return best;
        }
    }

    // Resolve the bridge and its Node runtime together so an app update can replace
    // either binary while the existing account controller and bindings stay alive.
    internal sealed class AccountQueryRuntime
    {
        internal sealed class Paths
        {
            internal readonly string Codex, Node;
            internal Paths(string codex, string node) { Codex = codex; Node = node; }
        }

        private readonly object gate = new object();
        private readonly Func<string> findCodex;
        private readonly Func<string, string> findNode;
        private string configuredCodex, configuredNode;
        private volatile Paths current;
        // The UI reads the last completed probe while the worker resolves paths under gate.
        private volatile bool hasKnownHelper;

        internal AccountQueryRuntime(string codex, string node, Func<string> findCodex = null,
            Func<string, string> findNode = null)
        {
            this.findCodex = findCodex;
            this.findNode = findNode;
            Configure(codex, node);
        }

        internal void Configure(string codex, string node)
        {
            lock (gate)
            {
                configuredCodex = codex;
                configuredNode = node;
                current = null;
                hasKnownHelper = IsExecutable(codex);
            }
        }

        internal string EffectiveCodex
        {
            get
            {
                Paths seen = current;
                if (seen != null && IsExecutable(seen.Codex)) return seen.Codex;
                return IsExecutable(configuredCodex) ? configuredCodex : null;
            }
        }
        internal bool HasKnownHelper
        {
            get { return hasKnownHelper; }
        }

        private static bool IsExecutable(string path)
        {
            try { return !String.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && File.Exists(path); }
            catch (ArgumentException) { return false; }
        }

        internal Paths Resolve()
        {
            lock (gate)
            {
                string helper = IsExecutable(configuredCodex) ? configuredCodex :
                    current != null && IsExecutable(current.Codex) ? current.Codex : null;
                try
                {
                    if (helper == null && findCodex != null)
                    {
                        string found = findCodex();
                        if (IsExecutable(found)) helper = found;
                    }
                }
                finally { hasKnownHelper = helper != null; }
                if (current != null && current.Codex == helper &&
                    (IsExecutable(current.Node) || (findNode == null && !String.IsNullOrEmpty(current.Node)))) return current;
                string node = findNode == null ? configuredNode : findNode(helper);
                current = new Paths(helper, node);
                return current;
            }
        }
    }

    // 找不到 Codex 时弹的识别界面：自动搜寻 或 手动指定 codex.exe
    internal class CodexLocateForm : UiWindow
    {
        public string SelectedPath = "";

        private readonly TextBox pathBox;
        private readonly Label status;
        private readonly Color bg;
        private readonly Color fg;
        private readonly Color sub;

        public CodexLocateForm(string current, bool previousInvalid = false)
        {
            bg = SystemColors.Control;
            fg = SystemColors.ControlText;
            sub = SystemColors.GrayText;

            Text = "Codex";
            CanResize = false;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            Font = UiTheme.UiFont(SystemFonts.MessageBoxFont.SizeInPoints);

            int inset = S(24), actionHeight = S(38), buttonGap = S(8), groupGap = S(40);
            int cap = ScaledCaptionHeight;

            string autoLabel = L.T("自动搜寻");
            string chooseLabel = L.T("选择…");
            string okLabel = L.T("确定");
            string cancelLabel = L.T("取消");
            int leftWidth = Math.Max(LogicalButtonWidth(autoLabel, Font, UiScale), LogicalButtonWidth(chooseLabel, Font, UiScale));
            int rightWidth = Math.Max(LogicalButtonWidth(okLabel, Font, UiScale), LogicalButtonWidth(cancelLabel, Font, UiScale));
            int clientWidth = Math.Max(S(520), 2 * inset + 2 * leftWidth + 2 * rightWidth + 2 * buttonGap + groupGap);
            int contentWidth = clientWidth - 2 * inset;

            BackColor = bg;
            ForeColor = fg;

            Label title = new UiLabel();
            title.Text = L.T(string.IsNullOrEmpty(current) || !File.Exists(current) ? "找不到 Codex" : "Codex 查询程序");
            title.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
            title.Location = new Point(inset, S(14));
            title.AutoSize = true;
            title.BackColor = bg;
            title.ForeColor = fg;
            Controls.Add(title);

            Label hint = new UiLabel();
            hint.Name = "page-caption";
            hint.Text = previousInvalid ? QuotaWindowText.Text("旧路径已失效，下方是当前使用的程序。", "以前のパスは無効です。現在のパスを表示しています。", "The saved path is unavailable. Showing the active program.") : L.T("选择 Codex 的安装文件夹或 Codex.exe 以连接程序。");
            hint.Location = new Point(inset, S(42));
            hint.Size = new Size(contentWidth, S(22));
            hint.BackColor = bg;
            hint.ForeColor = sub;
            Controls.Add(hint);

            pathBox = new AlphaTextBox();
            pathBox.BorderStyle = BorderStyle.None;
            pathBox.Text = current == null ? "" : current;
            pathBox.BackColor = SystemColors.Window;
            pathBox.ForeColor = fg;
            UiCard pathFrame = new UiCard();
            int boxFrameH = S(38);
            pathFrame.SetBounds(inset, S(72), contentWidth, boxFrameH);
            int boxHeight = pathBox.PreferredHeight;
            int boxPad = S(12);
            pathBox.Location = new Point(boxPad, Math.Max(S(4), (boxFrameH - boxHeight) / 2));
            pathBox.Width = contentWidth - boxPad * 2;
            pathFrame.Controls.Add(pathBox);
            Controls.Add(pathFrame);

            status = new UiLabel();
            status.Name = "page-caption";
            status.Text = "";
            status.Location = new Point(inset, S(118));
            status.AutoSize = true;
            status.MaximumSize = new Size(contentWidth, 0);
            status.BackColor = bg;
            status.ForeColor = sub;
            Controls.Add(status);

            int footerY = S(154);
            ClientSize = new Size(clientWidth, footerY + actionHeight + S(22) + cap);

            Button auto = new UiButton();
            auto.Name = "locate-auto";
            auto.Text = autoLabel;
            auto.Location = new Point(inset, footerY);
            auto.Size = new Size(leftWidth, actionHeight);
            auto.Click += delegate { AutoFind(); };
            Controls.Add(auto);

            Button choose = new UiButton();
            choose.Name = "locate-choose";
            choose.Text = chooseLabel;
            choose.Location = new Point(inset + leftWidth + buttonGap, footerY);
            choose.Size = new Size(leftWidth, actionHeight);
            choose.Click += delegate { Browse(); };
            Controls.Add(choose);

            Button ok = new UiButton();
            ok.Name = "locate-ok";
            ok.Text = okLabel;
            ok.Location = new Point(clientWidth - inset - 2 * rightWidth - buttonGap, footerY);
            ok.Size = new Size(rightWidth, actionHeight);
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { ValidateAndClose(); };
            Controls.Add(ok);

            Button cancel = new UiButton();
            cancel.Name = "locate-cancel";
            cancel.Text = cancelLabel;
            cancel.Location = new Point(clientWidth - inset - rightWidth, footerY);
            cancel.Size = new Size(rightWidth, actionHeight);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;

            foreach(Control child in Controls) if(child != TitleBar) child.Top += cap;
            ((UiButton)ok).Accent = true;
            UiTheme.Hook(this);
        }

        private static int LogicalButtonWidth(string text, Font font, float dpiScale)
        {
            int px = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            return Math.Max(UiTheme.S(88, dpiScale), px + UiTheme.S(32, dpiScale));
        }

        private void AutoFind()
        {
            status.Text = L.T("正在搜寻…");
            Application.DoEvents();
            string found = CodexFinder.Find();
            if (string.IsNullOrEmpty(found))
            {
                status.Text = L.T("没找到，选个文件夹或直接选程序");
                return;
            }
            pathBox.Text = found;
            status.Text = L.T("已找到");
        }

        // 用户可能给文件夹，也可能给 exe。判断出来再处理，不给用户出选择题。
        // 路径合法返回 codex.exe 的完整路径，不合法返回 null
        private string Resolve(string input)
        {
            string p = input == null ? "" : input.Trim().Trim('"');
            if (p.Length == 0) return null;
            if (Directory.Exists(p)) return CodexFinder.FindInFolder(p);
            if (File.Exists(p)) return p;
            return null;
        }

        // 一个对话框同时收文件和文件夹：
        // 选中 exe 就直接返回它；进入某个文件夹后直接点「打开」，返回的是目录路径。
        private void Browse()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = L.T("选择 Codex 的安装文件夹或 Codex.exe");
                dlg.Filter = "codex.exe|codex.exe|" + L.T("所有程序") + "|*.exe|" + L.T("所有文件") + "|*.*";
                dlg.CheckFileExists = false;    // 允许选中文件夹
                dlg.CheckPathExists = true;
                dlg.ValidateNames = false;
                dlg.FileName = L.T("选择此文件夹");

                string cur = pathBox.Text == null ? "" : pathBox.Text.Trim();
                if (cur.Length > 0)
                {
                    string dir = null;
                    try { dir = Directory.Exists(cur) ? cur : Path.GetDirectoryName(cur); } catch { }
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                }

                if (dlg.ShowDialog() != DialogResult.OK) return;

                string resolved = Resolve(dlg.FileName);
                if (string.IsNullOrEmpty(resolved))
                {
                    status.Text = L.T("这里没找到 codex.exe");
                    return;
                }
                pathBox.Text = resolved;
                status.Text = L.T("已找到");
            }
        }

        private void ValidateAndClose()
        {
            string resolved = Resolve(pathBox.Text);
            if (string.IsNullOrEmpty(resolved))
            {
                MessageBox.Show(this, L.T("这里没找到 codex.exe，换个位置试试。"),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }
            SelectedPath = resolved;
        }
    }

    internal static class TaskbarIdentity
    {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey { public Guid format; public uint id; }
        [StructLayout(LayoutKind.Explicit)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort type;
            [FieldOffset(8)] public IntPtr value;
            [FieldOffset(16)] public IntPtr reserved;
        }
        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            void GetValue(ref PropertyKey key, out PropVariant value);
            void SetValue(ref PropertyKey key, ref PropVariant value);
            void Commit();
        }
        [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, out IPropertyStore store);
        private static readonly Guid appModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static void Set(IPropertyStore store, uint id, string text)
        {
            PropertyKey key = new PropertyKey { format = appModel, id = id };
            PropVariant v = new PropVariant();
            if (text != null) { v.type = 31; v.value = Marshal.StringToCoTaskMemUni(text); }
            try { store.SetValue(ref key, ref v); }
            finally { Marshal.FreeCoTaskMem(v.value); }
        }
        // Read the saved file in one Shell Link object. Resolving its ID
        // through a separate Explorer folder view can outlive a frame and
        // can mix the saved path with a cached property from an older link.
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, IntPtr data, uint flags);
            void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription();
            void GetWorkingDirectory(); void SetWorkingDirectory();
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
            void SetArguments(); void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd();
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
        }

        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

        // Read the ID, target, arguments and icon from the same file. The shell
        // folder view may still refer to a previous pin with the same name.
        private static string PinIcon(IShellLinkW link, string executable)
        {
            var id = new PropertyKey { format = appModel, id = 5 };
            PropVariant value;
            ((IPropertyStore)link).GetValue(ref id, out value);
            try
            {
                if (value.type != 31 || value.value == IntPtr.Zero ||
                    Marshal.PtrToStringUni(value.value) != Program.LiveTaskbarId) return null;
            }
            finally { PropVariantClear(ref value); }
            var text = new StringBuilder(32768);
            const uint rawPath = 4;
            link.GetPath(text, text.Capacity, IntPtr.Zero, rawPath);
            if (!String.Equals(text.ToString(), executable, StringComparison.OrdinalIgnoreCase)) return null;
            link.GetArguments(text.Clear(), text.Capacity);
            string args = text.ToString();
            if (!String.IsNullOrWhiteSpace(args) && args != "--settings") return null;
            int index;
            link.GetIconLocation(text.Clear(), text.Capacity, out index);
            if (index != 0) return null;
            string icon = text.ToString();
            if (icon.Length == 0 || String.Equals(icon, executable, StringComparison.OrdinalIgnoreCase)) return icon;
            string folder = Path.Combine(Path.GetDirectoryName(executable), "quota-icons") + Path.DirectorySeparatorChar;
            if (!icon.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ||
                !icon.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)) return null;
            try { return String.Equals(Path.GetFullPath(icon), icon, StringComparison.OrdinalIgnoreCase) ? icon : null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static bool SamePinFile(string path, DateTime stamp)
        {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                File.GetLastWriteTimeUtc(path) == stamp;
        }

        internal static string AccessPin(string path, string executable, DateTime stamp, string expected = null,
            string replacement = null, Func<bool> beforeSave = null, Func<bool> current = null)
        {
            if (!SamePinFile(path, stamp)) return null;
            // Staging can outlast an unpin/re-pin. Timestamp alone does not
            // distinguish a replacement from the original or an in-place edit.
            var before = replacement == null ? null : TrayContext.DesktopIconStorage.ReadProof(path);
            if (replacement != null && (before == null || beforeSave == null || current == null)) return null;
            var link = (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046")));
            try
            {
                var file = (System.Runtime.InteropServices.ComTypes.IPersistFile)link;
                file.Load(path, replacement == null ? 0 : 2);
                string icon = PinIcon(link, executable);
                if (icon == null || !SamePinFile(path, stamp)) return null;
                if (replacement == null) return icon;
                if (!String.Equals(expected, icon, StringComparison.OrdinalIgnoreCase)) return null;
                link.SetIconLocation(replacement, 0);
                if (!beforeSave() || !SamePinFile(path, stamp) ||
                    !before.Matches(TrayContext.DesktopIconStorage.ReadProof(path)) || !current()) return null;
                file.Save(path, true);
                return replacement;
            }
            finally { Marshal.ReleaseComObject(link); }
        }

        internal static bool SavedPinMatches(string path, string executable, string icon, DateTime stamp)
        {
            return !String.IsNullOrEmpty(icon) &&
                String.Equals(AccessPin(path, executable, stamp), icon, StringComparison.OrdinalIgnoreCase);
        }

        internal static void ApplyIfChanged(ref string current, string icon, Action<string> write)
        {
            if (current == icon) return;
            // A COM setter can fail after changing the resource. Only a
            // completed write may be reused, including when clearing it.
            current = String.Empty;
            write(icon);
            current = icon;
        }

        internal static void Apply(IntPtr hwnd, string icon, string exe)
        {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store;
            SHGetPropertyStoreForWindow(hwnd, ref iid, out store);
            try
            {
                Set(store, 2, icon == null ? null : "\"" + exe + "\"");
                Set(store, 4, icon == null ? null : "Codex Quota Tray");
                Set(store, 3, icon == null ? null : icon + ",0");
                // Set the ID last: this is what asks Explorer to read the other properties.
                Set(store, 5, icon == null ? null : Program.LiveTaskbarId);
            }
            finally { Marshal.ReleaseComObject(store); }
        }
    }

    // Explorer can clear the button while resolving a cold icon. During the
    // exchange, keep one native sample. Explorer alone reveals the new
    // reading, so a delayed shell redraw cannot undo an early replacement.
    internal sealed class PinFrame : NativeWindow, IDisposable
    {
        private const int NoRedirect = 0x00200000, ToolLayer = 0x080800A0;
        private const int TransitionsForcedDisabled = 3;
        private const uint ShowInactive = 0x53;
        private IDevice device;
        private ITarget target;
        private IVisual visual, first, second;
        private IEffect effect, firstEffect, secondEffect;
        private IAnimation clock, firstClock, secondClock, writeClock;
        private IVisual stationary;
        private IEffect stationaryEffect;
        private IAnimation stationaryClock, passingClock;
        private volatile bool extended;
        internal bool Extended { get { return extended; } }
        private IntPtr bitmap;
        private int sourceLimit = 3;
        [StructLayout(LayoutKind.Sequential)]
        private struct FrameStats
        {
            public long Last;
            public uint Rate, Scale;
            public long Now, Frequency, Next;
        }
        internal long Period;

        internal static bool Unavailable(Exception ex)
        {
            return ex is ExternalException || ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                ex is BadImageFormatException || ex is NotSupportedException || ex is InvalidCastException ||
                ex is ArgumentException || ex is UnauthorizedAccessException;
        }

        internal static double HandoffSeconds(long period, bool intermediate = false)
        {
            // A cold reload may still need sample 2T. During a burst, the
            // source or the first verified stop can be reassigned at 2T.
            if (period <= 0 || period > 500000) return 0.001;
            return (intermediate ? 1.5 : 2.5) * period / TimeSpan.TicksPerSecond;
        }

        internal static double StationarySeconds(long period)
        {
            return period <= 0 || period > 500000 ? 0.001 : 4.5 * period / TimeSpan.TicksPerSecond;
        }

        internal bool Prepare(IntPtr source, IntPtr bar, Rectangle box, int margin, bool shortMove, bool allowExtension)
        {
            CreateHandle(new CreateParams { Parent = bar, Style = unchecked((int)0x80000000),
                ExStyle = NoRedirect | ToolLayer,
                X = box.X - margin, Y = box.Y, Width = box.Width + 2 * margin, Height = box.Height });
            int disable = 1;
            if (DwmSetWindowAttribute(Handle, TransitionsForcedDisabled, ref disable, 4) < 0 ||
                !SetLayeredWindowAttributes(Handle, 0, 255, 2)) return false;
            Guid iid = typeof(IDevice).GUID;
            DCompositionCreateDevice(IntPtr.Zero, ref iid, out device);
            FrameStats timing;
            device.GetFrameStatistics(out timing);
            if (timing.Rate != 0 && timing.Scale != 0)
                Period = 10000000L * timing.Scale / timing.Rate;
            device.CreateTargetForHwnd(Handle, true, out target);
            device.CreateVisual(out visual);
            if (allowExtension)
            {
                // Share one absolute deadline between a delayed launch
                // and a verified destination. Moving cannot reset it.
                device.CreateVisual(out stationary);
                stationary.AddVisual(visual, true, null);
                device.CreateEffectGroup(out stationaryEffect);
                stationaryClock = CreateClock(StationarySeconds(Period));
                if (shortMove) passingClock = CreateClock(PassingSeconds(Period));
                else if (PairBudget(Period) > 0)
                    pairClock = CreateClock(PairBudget(Period) / (double)TimeSpan.TicksPerSecond);
            }
            visual.SetOffsetX(margin);
            device.CreateSurfaceFromHwnd(source, out bitmap);
            // The layers all reuse one captured bitmap. Individual deadlines
            // let us revoke just the last sample without restarting a clock.
            visual.SetContent(bitmap);
            device.CreateVisual(out first);
            first.SetContent(bitmap);
            visual.AddVisual(first, true, null);
            if (shortMove)
            {
                device.CreateVisual(out second);
                second.SetContent(bitmap);
                visual.AddVisual(second, false, first);
                device.CreateEffectGroup(out secondEffect);
                secondClock = CreateClock(HandoffSeconds(Period, true));
            }
            device.CreateEffectGroup(out firstEffect);
            firstClock = CreateClock(0.001);
            device.CreateEffectGroup(out effect);
            clock = CreateClock(HandoffSeconds(Period));
            // Explorer can start reloading on Save, before the explicit
            // notification. Cover the same short gap in either path.
            writeClock = CreateClock(HandoffSeconds(Period));
            device.Commit();
            return SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, ShowInactive);
        }

        private IAnimation CreateClock(double duration)
        {
            IAnimation value;
            device.CreateAnimation(out value);
            try
            {
                value.AddCubic(0, 1, 0, 0, 0);
                value.End(duration, 0);
                return value;
            }
            catch
            {
                Release(ref value);
                throw;
            }
        }

        internal void ObserveClock()
        {
            FrameStats at;
            try { device.GetFrameStatistics(out at); }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                return;
            }
            moveBefore = FrameDeadline(Period, at.Frequency, at.Now, at.Next);
        }

        internal bool Present(bool beforeWrite, long? writeStarted)
        {
            try
            {
                if (!beforeWrite)
                {
                    firstEffect.SetOpacity(firstClock);
                    first.SetEffect(firstEffect);
                    if (stationary != null)
                    {
                        stationaryEffect.SetOpacity(stationaryClock);
                        stationary.SetEffect(stationaryEffect);
                    }
                    if (second != null)
                    {
                        secondEffect.SetOpacity(secondClock);
                        second.SetEffect(secondEffect);
                    }
                }
                effect.SetOpacity(beforeWrite ? writeClock : clock);
                visual.SetEffect(effect);
                // Moving the visual never restarts this clock.
                target.SetRoot(stationary ?? visual);
                // A previous monitor or the link check can consume the
                // remaining budget. Do not resume expired pixels here.
                if (writeStarted.HasValue && PinnedGauge.RenewSample(Period,
                    Stopwatch.GetTimestamp() - writeStarted.Value)) return false;
                if (!beforeWrite) shownAt = Stopwatch.GetTimestamp();
                device.Commit();
                return true;
            }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                return false;
            }
        }

        // A reflow can reach the original slot or the first confirmed
        // stop before the WinEvent pump gets the new geometry. Only
        // withdraw this surface. Never draw, move or extend it here.
        private readonly object batch = new object();
        private volatile object watcher;
        internal bool Watching { get { return watcher != null; } }

        internal static bool WithinSource(long period, long elapsed, bool stationary = false)
        {
            return period > 0 && period <= 500000 && elapsed >= 0 &&
                elapsed < (stationary ? 9L : 5L) * period * Stopwatch.Frequency / (2L * TimeSpan.TicksPerSecond);
        }

        // Two simultaneous launches can leave a running group in its
        // original slot for longer than the shell call. Keep only that
        // source, bounded by its first presentation and exact geometry.
        private IAnimation pairClock;
        // Reserve before SetOpacity. Expiry and the shortcut worker can
        // close the opportunity, but cannot strand an in-flight extension.
        internal sealed class PairLease
        {
            private const int Available = 0, Held = 1, Closed = 2;
            private int state;
            private volatile bool retired;

            internal bool TryHold()
            {
                return Interlocked.CompareExchange(ref state, Held, Available) == Available;
            }

            internal bool Seal()
            {
                return Interlocked.CompareExchange(ref state, Closed, Available) == Held;
            }

            internal void Retire()
            {
                if (Seal()) retired = true;
            }

            internal bool Retired { get { return retired; } }
        }

        private readonly PairLease pair = new PairLease();
        internal void RetireWindow() { pair.Retire(); }

        internal static long PairBudget(long period)
        {
            return period <= 0 || period > 500000 ? 0 : Math.Min(3200000L, 21L * period / 2);
        }

        // A relative opacity clock can start a frame after Commit.
        // Continue a pin's withdrawal check through that last sample.
        // This must never extend a visible clock or allow another move.
        internal bool InSourceWindow(long elapsed, bool clipOnly = false)
        {
            return WithinSource(Period, elapsed, Extended || clipOnly) ||
                (elapsed >= 0 && pair.Seal() &&
                elapsed < PairBudget(Period) * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        }

        internal bool WaitingForPair
        {
            get { return Watching && pair.Seal() && !pair.Retired && InSourceWindow(Stopwatch.GetTimestamp() - shownAt); }
        }

        internal void OnSecondOpen()
        {
            if (!Watching || !Extended || pairClock == null) return;
            lock (batch)
            {
                if (!Watching || !WithinSource(Period, Stopwatch.GetTimestamp() - shownAt, true) ||
                    !pair.TryHold()) return;
                try
                {
                    pairClock.SetAbsoluteBeginTime(shownAt);
                    stationaryEffect.SetOpacity(pairClock);
                    // COM setup can itself consume the old clock. Clearing
                    // the root also discards this uncommitted opacity.
                    if (pair.Retired || !Watching ||
                        !WithinSource(Period, Stopwatch.GetTimestamp() - shownAt, true))
                    {
                        Clear();
                        return;
                    }
                    device.Commit();
                }
                catch (Exception ex)
                {
                    if (!Unavailable(ex)) throw;
                    Clear();
                }
            }
        }

        internal bool CanArmSource
        {
            get { return PinnedGauge.Glyph.CanHoldSource(Period, Stopwatch.GetTimestamp() - shownAt); }
        }

        internal bool WithinLaunch() { return Watching && CanArmSource; }

        internal void WatchSource(Func<bool> unchanged, int clipWidth = 0)
        {
            long start = shownAt;
            if (start <= 0 || !WithinSource(Period, Stopwatch.GetTimestamp() - start, Extended)) return;
            object token = new object();
            // Only the window pump starts a watch. A returning probe from
            // the previous slot must not disarm the new one.
            if (Watching) return;
            watcher = token;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    // 1.2 ms between checks. The same original clock
                    // also bounds a second, batched window opening.
                    PinnedGaugeHost.WaitWhile(12000L, delegate
                    {
                        if (watcher != token || !InSourceWindow(Stopwatch.GetTimestamp() - start, clipWidth > 0)) return false;
                        if (!pair.Retired && unchanged()) return true;
                        lock (batch)
                        {
                            if (watcher == token && InSourceWindow(Stopwatch.GetTimestamp() - start, clipWidth > 0))
                            {
                                if (clipWidth > 0)
                                {
                                    // Clip the original. Only a fresh UIA reading
                                    // can move it to a confirmed first stop.
                                    visual.SetOffsetX(-clipWidth);
                                    device.Commit();
                                }
                                else DetachSource();
                            }
                        }
                        return false;
                    });
                }
                catch (Exception ex)
                {
                    // The original compositor clock and WinEvents still
                    // expire the image if the timer or device is unavailable.
                    if (!Unavailable(ex)) throw;
                }
                finally { lock (batch) if (watcher == token) watcher = null; }
            });
        }

        // A Commit submits the entire device batch. Drain a withdrawal
        // before changing the source, moving it or releasing its COM objects.
        private void StopWatching()
        {
            lock (batch) watcher = null;
        }

        private void DetachSource()
        {
            target.SetRoot(null);
            device.Commit();
        }

        internal void LimitSource(bool keepSecond)
        {
            StopWatching();
            int count = keepSecond && second != null ? 2 : 1;
            if (count >= sourceLimit) return;
            sourceLimit = count;
            try
            {
                visual.SetContent(IntPtr.Zero);
                if (!keepSecond && second != null) second.SetContent(IntPtr.Zero);
                device.Commit();
            }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                Clear();
            }
        }

        internal void Suspend(int width)
        {
            StopWatching();
            sourceLimit = 0;
            // Clip while UIA confirms the new position. Keep the same visual
            // and its original clock running, including if the provider stalls.
            visual.SetOffsetX(-width);
            device.Commit();
        }

        internal static bool CanExtend(long period, long elapsed)
        {
            // Reserve the final quarter of a period before the 2.5T clock.
            return period > 0 && period <= 500000 && elapsed >= 0 &&
                elapsed <= 9L * period * Stopwatch.Frequency / (4L * TimeSpan.TicksPerSecond);
        }

        // A slow shell reply may still precede a blank on sample 3 or 4.
        // Only lift the inner deadline. The stationary parent was armed
        // on the original commit and expires even if this thread stalls.
        internal void HoldStationary()
        {
            if (stationary == null || sourceLimit != 3 || Extended) return;
            try
            {
                lock (batch)
                {
                    // The worker can hold this lock across a compositor
                    // call. Never lift a clock that could already be over.
                    if (!CanExtend(Period, Stopwatch.GetTimestamp() - shownAt)) return;
                    visual.SetEffect(null);
                    if (!CanExtend(Period, Stopwatch.GetTimestamp() - shownAt))
                    {
                        Clear();
                        return;
                    }
                    extended = true;
                    device.Commit();
                }
            }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                Clear();
            }
        }

        internal enum Move { Skip, Brief, Full, Landed, Passing }

        private long shownAt, moveBefore;
        internal bool Clocked { get { return moveBefore > 0; } }

        // The compositor estimate can veto a late landing. It can never
        // extend a sample or authorize drawing at an unverified location.
        internal static long FrameDeadline(long period, long frequency, long now, long next)
        {
            if (period <= 0 || period > 500000 || frequency != Stopwatch.Frequency ||
                now <= 0 || next <= now) return 0;
            return next - now <= 2L * period * frequency / TimeSpan.TicksPerSecond ? next : 0;
        }

        internal static bool MissedLanding(Move move, long deadline, long now)
        {
            // A running group can already show the new value at its
            // destination when the closing neighbor finally moves.
            return (move == Move.Full || move == Move.Passing || move == Move.Landed) &&
                deadline > 0 && now >= deadline;
        }

        internal static double PassingSeconds(long period)
        {
            return period <= 0 || period > 500000 ? 0.001 : 3.5 * period / TimeSpan.TicksPerSecond;
        }

        // A second launch makes this position temporary. The compositor
        // must release it even if the next geometry callback is late. Use
        // the original presentation time, never the arrival of the warning.
        private bool LimitLanding()
        {
            if (passingClock == null || shownAt <= 0) return false;
            passingClock.SetAbsoluteBeginTime(shownAt);
            stationaryEffect.SetOpacity(passingClock);
            return true;
        }

        internal bool ShortenLanding()
        {
            try
            {
                lock (batch)
                {
                    if (!Extended || !LimitLanding()) return false;
                    device.Commit();
                    return true;
                }
            }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                return false;
            }
        }

        internal static bool CanEnter(long period, long elapsed, bool closing = false, bool reacquired = false)
        {
            // After a reflow forced a new sample of the saved pin, Explorer
            // can expose the refreshed icon on the very next close. A
            // late replay of the old sample would overwrite that frame.
            long tenths = !closing ? 19L : (reacquired ? 10L : 15L);
            return period > 0 && period <= 500000 && elapsed >= 0 &&
                elapsed <= tenths * period * Stopwatch.Frequency / (10L * TimeSpan.TicksPerSecond);
        }

        internal bool Follow(int offset, Move move, long started, Func<bool> isCurrent,
            bool closing = false, bool reacquired = false)
        {
            StopWatching();
            // Never restart the original clocks. A late request can safely
            // move a short visual. Its first presentation may lag the CPU
            // timestamp, and an expired surface stays transparent.
            bool brief = move == Move.Brief;
            if (Extended || move == Move.Skip || (brief && second == null)) return false;
            visual.SetOffsetX(offset);
            if (move == Move.Passing && !LimitLanding()) return false;
            if ((move == Move.Landed || move == Move.Passing) && stationary != null)
            {
                extended = true;
                visual.SetEffect(null);
            }
            visual.SetContent(brief ? IntPtr.Zero : bitmap);
            if (second != null) second.SetContent(brief ? bitmap : IntPtr.Zero);
            // A pending clip, an effect change or the final shell read
            // may cost a frame. Do not restore a stale slot even when
            // GetFrameStatistics did not supply a valid deadline.
            if (isCurrent != null && !isCurrent()) return false;
            if ((move == Move.Passing || move == Move.Landed) &&
                !CanEnter(Period, Stopwatch.GetTimestamp() - started, closing, reacquired)) return false;
            if (MissedLanding(move, moveBefore, Stopwatch.GetTimestamp())) return false;
            device.Commit();
            return true;
        }

        internal void Clear()
        {
            StopWatching();
            if (target == null) return;
            try
            {
                DetachSource();
            }
            catch (Exception ex)
            {
                if (!Unavailable(ex)) throw;
                ShowWindow(Handle, 0);
            }
        }

        public void Dispose()
        {
            StopWatching();
            if (bitmap != IntPtr.Zero) { Marshal.Release(bitmap); bitmap = IntPtr.Zero; }
            Release(ref stationary);
            Release(ref stationaryEffect);
            Release(ref pairClock);
            Release(ref passingClock);
            Release(ref stationaryClock);
            Release(ref second);
            Release(ref secondEffect);
            Release(ref secondClock);
            Release(ref first);
            Release(ref firstClock);
            Release(ref writeClock);
            Release(ref firstEffect);
            Release(ref clock);
            Release(ref effect);
            Release(ref visual);
            Release(ref target);
            Release(ref device);
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        private static void Release<T>(ref T value) where T : class
        {
            if (value == null) return;
            Marshal.ReleaseComObject(value);
            value = null;
        }

        [DllImport("dcomp.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void DCompositionCreateDevice(IntPtr dxgi, ref Guid iid, out IDevice device);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int key, ref int value, int size);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, int flags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr order, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);

        // dcomp.h and dcompanimation.h. Keep the unused vtable slots in ABI order.
        [ComImport, Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDevice
        {
            void Commit();
            void WaitForCommitCompletion(); void GetFrameStatistics(out FrameStats stats);
            void CreateTargetForHwnd(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out ITarget target);
            void CreateVisual(out IVisual visual);
            void CreateSurface(); void CreateVirtualSurface(); void CreateSurfaceFromHandle();
            void CreateSurfaceFromHwnd(IntPtr hwnd, out IntPtr surface);
            void CreateTranslateTransform(); void CreateScaleTransform(); void CreateRotateTransform();
            void CreateSkewTransform(); void CreateMatrixTransform(); void CreateTransformGroup();
            void CreateTranslateTransform3D(); void CreateScaleTransform3D(); void CreateRotateTransform3D();
            void CreateMatrixTransform3D(); void CreateTransform3DGroup();
            void CreateEffectGroup(out IEffect effect);
            void CreateRectangleClip();
            void CreateAnimation(out IAnimation animation);
        }
        [ComImport, Guid("EACDD04C-117E-4E17-88F4-D1B12B0E3D89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITarget { void SetRoot(IVisual visual); }
        [ComImport, Guid("4D93059D-097B-4651-9A60-F0F25116E2F3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IVisual
        {
            void SetOffsetXAnimation(); void SetOffsetX(float offset); void SetOffsetYAnimation(); void SetOffsetY();
            void SetTransform(); void SetTransformMatrix(); void SetTransformParent();
            void SetEffect(IEffect effect);
            void SetBitmapInterpolationMode(); void SetBorderMode(); void SetClip(); void SetClipRect();
            void SetContent(IntPtr surface);
            void AddVisual(IVisual child, [MarshalAs(UnmanagedType.Bool)] bool above, IVisual reference);
        }
        [ComImport, Guid("A7929A74-E6B2-4BD6-8B95-4040119CA34D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEffect { void SetOpacity(IAnimation animation); }
        [ComImport, Guid("CBFD91D9-51B2-45E4-B3DE-D19CCFB863C5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAnimation
        {
            void Reset(); void SetAbsoluteBeginTime(long beginTime);
            void AddCubic(double start, float constant, float linear, float quadratic, float cubic);
            void AddSinusoidal(); void AddRepeat();
            void End(double time, float value);
        }
    }

    // Explorer owns the icon and all movement. On a cold ICO load Windows
    // can clear its image for one compositor frame. Only the shortcut worker
    // waits for the stationary button to be protected, never the settings UI.
    internal sealed class PinnedGaugeHost : IDisposable
    {
        internal enum SampleMode { First, Retry, RetryAfterSave, RetryAfterRepair }

        internal static SampleMode RetryMode(bool saved, bool repair)
        {
            if (!saved) return SampleMode.Retry;
            // A repair also wrote the link, but cannot start another
            // alignment or extend the ordinary bounds retry budget.
            return repair ? SampleMode.RetryAfterRepair : SampleMode.RetryAfterSave;
        }

        private sealed class Swap
        {
            internal bool Ready, Revealed, Cancelled, Committed, EndOfRow, BeforeWrite, PinOnly;
            internal SampleMode Mode;
            internal bool SinglePin, Clocked;
            internal bool FastBounds { get { return PinOnly && Mode == SampleMode.RetryAfterSave; } }
            internal bool Reacquired { get { return FastBounds || (PinOnly && Mode == SampleMode.RetryAfterRepair); } }
            internal string Key, PreviousKey;
            internal long GuardStart, Revealing;
            internal volatile Func<bool> IsCurrent;
            internal long Period;
            internal PinnedGauge.Reading[] Samples;
            internal PinFrame Source;

            // Visual invalidation can race the handoff. Once the link is
            // committed it is revalidated at each native call independently.
            internal void DropFrame() { if (!Committed) Cancelled = true; }
        }

        private readonly object gate = new object();
        private Swap current;
        private Swap attached; // accessed only on the surface thread
        private bool running, stopped;
        private SynchronizationContext context;
        private PinnedGauge gauge;

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr security, string name, uint flags, uint access);
        [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period,
            IntPtr callback, IntPtr state, bool resume);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        // Align a single publication on the shortcut worker. The period and
        // relative timer use 100 ns units. No system timer changes.
        internal static long FrameDelay(long period, bool endOfRow = false, bool pinOnly = false)
        {
            if (period <= 0 || period > 500000) return 0;
            // A standalone pin with a right neighbor can reflow one sample
            // later than a running group. Give it more of the same cycle.
            if (endOfRow) return period / 3;
            return period / (pinOnly ? 2 : 4);
        }

        internal static bool AlignSavedPin(long period, bool endOfRow, Func<bool> valid,
            Action flush, Action<long> pause, bool alignedForWrite = false, bool pinOnly = false)
        {
            if (!valid()) return false;
            // GuardWrite already aligned the saved link. Waiting a second
            // frame here separates the two shell reloads during a press.
            // Only a new sample or an unchanged link needs alignment.
            if (period <= 0 || alignedForWrite) return true;
            flush();
            if (!valid()) return false;
            long delay = FrameDelay(period, endOfRow, pinOnly);
            if (delay > 0) pause(delay);
            return valid();
        }

        private static void WaitForHandoff(long delay)
        {
            WaitWhile(delay, null);
        }

        // Reuse one high-resolution timer for a short check. A failed
        // wait must end the check, never fall back to a spin loop.
        internal static void WaitWhile(long delay, Func<bool> pending)
        {
            long due = -delay;
            const uint highResolution = 2, modifyAndSynchronize = 0x100002;
            IntPtr timer = CreateWaitableTimerExW(IntPtr.Zero, null, highResolution, modifyAndSynchronize);
            if (timer == IntPtr.Zero) return;
            try
            {
                do
                {
                    if (pending != null && !pending()) return;
                    if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false) ||
                        WaitForSingleObject(timer, 24) != 0) return;
                }
                while (pending != null);
            }
            finally { CloseHandle(timer); }
        }

        internal static void FlushFrame()
        {
            try { DwmFlush(); }
            catch (DllNotFoundException) { }
        }

        internal bool Stage(Func<bool> isCurrent, string key, string previousKey, SampleMode mode = SampleMode.First,
            Func<bool> pressed = null)
        {
            if (pressed == null) pressed = PinnedGauge.PointerDown;
            if (pressed() || !isCurrent()) return false;
            bool ready;
            var job = new Swap { IsCurrent = isCurrent, Key = key, PreviousKey = previousKey };
            lock (gate)
            {
                if (stopped) return false;
                job.PinOnly = PinOnly;
                job.Mode = mode;
                Swap previous = current;
                if (previous != null && context != null) context.Post(delegate { Detach(previous); }, null);
                current = job;
                if (!running)
                {
                    var worker = new Thread(Run) { Name = "Quota taskbar surface", IsBackground = true };
                    // Only this window pump and its short withdrawal check
                    // share composition objects. Shell links stay on the STA.
                    worker.SetApartmentState(ApartmentState.MTA);
                    worker.Start();
                    running = true;
                }
                else if (context != null) context.Post(Apply, job);
                ready = Monitor.Wait(gate, 1700) && !stopped && job.Ready && !job.Cancelled;
            }
            // The surface pump can defer the entire sampling window on
            // a drag. Report that press to the owner of the reservation
            // even when no Ready callback made it through.
            return CanWrite(pressed) && ready && isCurrent();
        }

        internal bool CanWrite(Func<bool> pressed)
        {
            return !pressed() && ReadyToPublish();
        }

        private bool ReadyToPublish()
        {
            lock (gate) return !stopped && current != null && current.Ready && !current.Cancelled;
        }

        // Finish alignment before Save. An early read by Explorer and our
        // own notification then share a protected interval, even on a press.
        internal bool AlignForWrite(Func<bool> valid, Func<bool> pressed)
        {
            Swap job;
            lock (gate) job = current;
            if (job == null) return false;
            Func<uint, uint> clock = null;
            if (job.SinglePin) clock = WaitForClock;
            return GuardWrite(job.Period, job.EndOfRow, delegate { return CanWrite(pressed) && valid(); },
                FlushFrame, WaitForHandoff, delegate(bool clocked)
                {
                    job.Clocked = clocked;
                    return ShowFrame(job, pressed);
                }, job.PinOnly, clock);
        }

        internal static bool GuardWrite(long period, bool endOfRow, Func<bool> valid, Action flush,
            Action<long> pause, Func<bool, bool> cover, bool pinOnly = false, Func<uint, uint> clock = null)
        {
            // A single centered pin can align both the write and the
            // notification to one clock. Preserve the ordinary alignment
            // when the clock is unavailable or multiple screens are in play.
            bool clocked = false;
            if (pinOnly && clock != null)
            {
                if (!valid()) return false;
                clocked = TryAlignClock(period, clock);
            }
            if (clocked)
            {
                if (!valid()) return false;
                if (!endOfRow)
                {
                    // With a right neighbor, a close can reach the next
                    // layout before the new bounds are available. Keep the
                    // write nearer that boundary without another frame wait.
                    pause(Math.Min(220000L, period * 2 / 3));
                    if (!valid()) return false;
                }
            }
            else if (!AlignSavedPin(period, endOfRow, valid, flush, pause, false, pinOnly)) return false;
            return period <= 0 || (cover(clocked) && valid());
        }

        // Observe the start of a layout change on a standalone pin only.
        // The clock starts before Save. File verification uses this budget
        // too, so a slow shell call cannot add another full interval.
        internal static long LayoutDelay(long period, long elapsed, bool lastPin, bool clocked = false)
        {
            if (period <= 0 || period > 500000 || elapsed < 0 || elapsed >= Stopwatch.Frequency) return 0;
            // With the write already clocked, the next boundary gives Explorer
            // one full cycle. Adding half a cycle can put the reload in the
            // first movement frame of a newly arriving neighbor.
            long budget = lastPin && !clocked ? period * 3 / 2 : period;
            long spent = elapsed * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
            return Math.Max(0L, Math.Min(650000L, budget) - spent);
        }

        private void ObserveLayout(Swap job)
        {
            // Use at most three cancellable slices on the shortcut worker.
            // The high resolution timer returns after at most 24 ms.
            for (int i = 0; i < 3 && ReadyToPublish(); i++)
            {
                long delay = LayoutDelay(job.Period, Stopwatch.GetTimestamp() - job.GuardStart, job.EndOfRow, job.Clocked);
                if (delay <= 0) return;
                WaitForHandoff(Math.Min(220000L, delay));
            }
        }

        internal static bool RetryLayout(bool written, long since, long now)
        {
            // Never restart the retry budget after a slow verification.
            // Only the first half of the sample lifetime may start another
            // lookup. The lookup must acquire an entirely new sample.
            return written && since > 0 && now >= since &&
                now - since < 240L * Stopwatch.Frequency / 1000;
        }

        internal bool PrepareSavedPin(Func<bool> isCurrent, string key, Func<PinnedGauge.Reading[], bool> confirm)
        {
            Swap saved;
            lock (gate) saved = current;
            if (saved == null || !isCurrent()) return false;
            // Reveal consumes BeforeWrite even when it rejects an expired
            // sample. Remember which link has already been aligned.
            SampleMode retry = RetryMode(saved.BeforeWrite, confirm != null);
            bool written = retry == SampleMode.RetryAfterSave;
            if (written && saved.PinOnly) ObserveLayout(saved);
            if (RevealIfCurrent(isCurrent)) return true;

            // Re-read identity, bounds and pixels for the exact saved link.
            // Never repeat Save or notify twice during these attempts.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt != 0 && !RetryLayout(written, saved.GuardStart, Stopwatch.GetTimestamp())) break;
                if (!isCurrent() || PinnedGauge.PointerDown()) return false;
                string previous = written && saved.PinOnly == PinOnly ? saved.PreviousKey : null;
                // Every reacquisition needs the input check. Only the
                // already-aligned write needs the extra presentation wait.
                if (!Stage(isCurrent, key, previous, retry)) continue;
                if (confirm != null && !confirm(Observed)) return false;
                if (RevealIfCurrent(isCurrent, written)) return true;
            }
            return false;
        }

        internal bool RevealIfCurrent(Func<bool> isCurrent, bool alreadyAligned = false)
        {
            Swap job;
            lock (gate)
            {
                job = current;
                if (stopped || job == null || job.Cancelled || !job.Ready) return false;
                job.IsCurrent = isCurrent;
            }
            if (!AlignSavedPin(job.Period, job.EndOfRow, delegate { return ReadyToPublish() && job.IsCurrent(); },
                FlushFrame, WaitForHandoff, job.BeforeWrite || alreadyAligned, job.PinOnly)) return false;
            // A reflow after Save creates a fresh surface. Let the compositor
            // pick it up before revealing it. Waiting on the surface thread
            // would also stall the events that can revoke this swap.
            bool aligned = alreadyAligned && TryAlignClock(job.Period, WaitForClock);
            if (alreadyAligned && !IsLive(job)) return false;
            if (!ShowFrame(job, null)) return false;
            // Keep the original short head start on systems without a clock.
            long delay = ReplacementDelay(job.Period, alreadyAligned && !aligned, Stopwatch.GetTimestamp() - job.Revealing);
            if (delay == 0) return true;
            WaitForHandoff(delay);
            return IsLive(job);
        }

        [DllImport("dcomp.dll", ExactSpelling = true)]
        private static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeoutInMs);

        private static uint WaitForClock(uint timeout)
        {
            return DCompositionWaitForCompositorClock(0, IntPtr.Zero, timeout);
        }

        internal static bool TryAlignClock(long period, Func<uint, uint> wait)
        {
            if (period <= 0 || period > 500000) return false;
            // One period rounded up to milliseconds, capped at 48 ms.
            const long ms = TimeSpan.TicksPerMillisecond;
            uint timeout = (uint)Math.Min(48L, (period + ms - 1) / ms);
            try { return wait(timeout) == 0; }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }

        internal static long ReplacementDelay(long period, bool replaced, long elapsed)
        {
            if (!replaced || period <= 0 || period > 500000 || elapsed < 0 || elapsed >= Stopwatch.Frequency) return 0;
            long spent = elapsed * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
            return Math.Max(0L, Math.Min(220000L, period / 2) - spent);
        }

        private bool ShowFrame(Swap job, Func<bool> pressed)
        {
            bool beforeWrite = pressed != null;
            lock (gate)
            {
                if (stopped || current != job || job.Cancelled || (beforeWrite && pressed())) return false;
                if (beforeWrite) job.GuardStart = Stopwatch.GetTimestamp();
                job.BeforeWrite = beforeWrite;
                job.Revealed = false;
                context.Post(Reveal, job);
                if (!Monitor.Wait(gate, 220)) job.Cancelled = true;
                return job.Revealed && !job.Cancelled && !stopped && current == job;
            }
        }

        private void Reveal(object state)
        {
            var job = (Swap)state;
            job.Revealing = Stopwatch.GetTimestamp();
            bool ok = attached == job && IsLive(job) && gauge.Reveal(job.BeforeWrite, job.Clocked);
            lock (gate)
            {
                if (current == job)
                {
                    job.Revealed = ok && !job.Cancelled && !stopped;
                    Monitor.PulseAll(gate);
                    if (job.Revealed) return;
                }
            }
            // A close or timeout can arrive inside a native call. Withdraw
            // this job on its own thread before processing the next reading.
            Detach(job);
        }

        private bool IsLive(Swap job)
        {
            // File verification can block. Check cancellation *after* it
            // without holding the gate across any file or compositor call.
            if (!job.IsCurrent()) return false;
            lock (gate) return current == job && !job.Cancelled && !stopped;
        }

        internal PinnedGauge.Reading[] Observed
        {
            get { lock (gate) return current == null ? null : current.Samples; }
        }

        // On a fast display, 1.5 periods can be shorter than the 15 ms
        // UI timer. A second bar may also run faster than the first one.
        // Take one extra sample at commit without a faster polling loop.
        internal static bool CheckPressOnCommit(long period, int bars = 1)
        {
            return bars > 1 || (period > 0 && period <= 10 * TimeSpan.TicksPerMillisecond);
        }

        internal bool Commit()
        {
            Swap pending;
            lock (gate) pending = current;
            // The extra wait for a replacement surface can overlap a new
            // drag. Defer the notification until the taskbar releases it.
            if (pending == null || (pending.Mode != SampleMode.First && PinnedGauge.PointerDown())) return false;
            lock (gate)
            {
                if (stopped || current != pending || current.BeforeWrite || !current.Revealed || current.Cancelled || current.Committed)
                    return false;
                current.Committed = true;
                int bars = current.Samples == null ? 0 : current.Samples.Length;
                if (context != null && CheckPressOnCommit(current.Period, bars))
                    context.Post(delegate(object state)
                    {
                        var job = (Swap)state;
                        if (attached == job && IsLive(job)) gauge.CheckPress();
                    }, current);
                return true;
            }
        }

        internal bool CommitSavedPin(bool allowRetry)
        {
            if (Commit()) return true;
            Swap saved;
            lock (gate)
            {
                saved = current;
                if (!allowRetry || stopped || saved == null || !saved.PinOnly || !PinOnly ||
                    saved.Committed || !saved.Cancelled || saved.Mode != SampleMode.First ||
                    !RetryLayout(true, saved.GuardStart, Stopwatch.GetTimestamp())) return false;
            }
            // A layout event won the race after the readback but before
            // commit. Reacquire once, without another Save or notification.
            Func<bool> valid = saved.IsCurrent;
            return valid() && Stage(valid, saved.Key, null, SampleMode.RetryAfterSave) && PinOnly &&
                RevealIfCurrent(valid, true) && valid() && Commit();
        }

        internal void Complete()
        {
            Swap job;
            lock (gate) job = current;
            // A fast return from the shell may precede the last display sample.
            // Wait only on the shortcut worker, never in a WinEvent callback.
            if (job == null || job.Period <= 0) return;
            lock (gate)
            {
                if (current != job || stopped || context == null) return;
                context.Post(delegate
                {
                    lock (gate) if (current != job || stopped) return;
                    gauge.Announced();
                }, null);
            }
            FlushFrame();
            if (job.Period > 500000 || !CanPublish()) return;
            FlushFrame();
            if (CanPublish()) FlushFrame();
            // Only a single verified end button can have a pending pair.
            // Wait on the shortcut worker while that same frame stays live.
            PinFrame source = job.Source;
            if (source != null && source.WaitingForPair)
                WaitWhile(40000L, delegate { return source.WaitingForPair && CanPublish(); });
        }

        internal bool CanPublish()
        {
            lock (gate)
                return !stopped && current != null && current.Committed && !current.Cancelled;
        }

        private void Run()
        {
            try
            {
                using (gauge = new PinnedGauge())
                using (var pump = new WindowsFormsSynchronizationContext())
                {
                    lock (gate)
                    {
                        if (stopped) return;
                        context = pump;
                        if (current != null) pump.Post(Apply, current);
                    }
                    Application.Run();
                }
            }
            finally
            {
                lock (gate)
                {
                    running = false;
                    context = null;
                    if (current != null) current.Cancelled = true;
                    Monitor.PulseAll(gate);
                }
            }
        }

        private void Apply(object state)
        {
            var job = (Swap)state;
            lock (gate) if (stopped || current != job || job.Cancelled) return;
            attached = job;
            gauge.PinOnly = job.PinOnly;
            // Only a saved standalone pin needs the faster bounds check.
            gauge.Recheck = job.FastBounds;
            gauge.Reacquired = job.Reacquired;
            gauge.PreviousKey = job.PinOnly ? null : job.PreviousKey;
            gauge.Begin(job.Key, delegate { return IsLive(job); }, delegate
            {
                lock (gate) return current == job && job.Committed;
            }, delegate(bool ready)
            {
                lock (gate)
                {
                    if (current != job) return;
                    if (ready)
                    {
                        job.Ready = true;
                        job.Period = gauge.Period;
                        job.EndOfRow = gauge.EndOfRow;
                        job.SinglePin = gauge.SinglePin;
                        job.Samples = gauge.Observed;
                        job.Source = gauge.LastSource;
                    }
                    else job.DropFrame();
                    Monitor.PulseAll(gate);
                }
            });
        }

        internal void Finish()
        {
            lock (gate)
            {
                Swap job = current;
                current = null;
                if (job != null && !stopped && context != null) context.Post(delegate { Detach(job); }, null);
            }
        }

        private void Detach(Swap job)
        {
            if (attached != job) return;
            attached = null;
            gauge.Finish();
        }

        private volatile object windowLifetime;

        private volatile bool windowOpen;
        internal bool PinOnly { get { return !windowOpen; } }
        internal object VisibleWindow { get { return windowOpen ? windowLifetime : null; } }
        internal void WindowOpening() { SetWindowState(true); }
        internal void LastWindowClosed() { SetWindowState(false); }

        private void SetWindowState(bool open)
        {
            lock (gate)
            {
                if (open) windowLifetime = new object();
                windowOpen = open;
                if (current != null && current.Source != null) current.Source.RetireWindow();
                // Never publish a sample prepared for a different button.
                // A notification already sent to Explorer must finish once.
                if (current == null || current.Committed || current.PinOnly == PinOnly) return;
                current.Cancelled = true;
                Monitor.PulseAll(gate);
            }
        }

        internal Action LastWindowClosing()
        {
            lock (gate)
            {
                Swap job = current;
                if (stopped || job == null || job.Cancelled) return null;
                if (!job.Committed)
                {
                    job.Cancelled = true;
                    Monitor.PulseAll(gate);
                    return null;
                }
                // The HWND still exists during FormClosing. Defer the check
                // until disposal and discard it if a new window has opened,
                // even if that window inherited the very same reading.
                object lifetime = windowLifetime;
                return delegate
                {
                    lock (gate)
                    {
                        if (stopped || context == null || current != job || windowLifetime != lifetime) return;
                        context.Post(delegate
                        {
                            if (attached == job && windowLifetime == lifetime && IsLive(job))
                                gauge.VerifyClosingButton(delegate { return windowLifetime == lifetime; });
                        }, null);
                    }
                };
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                stopped = true;
                Monitor.PulseAll(gate);
                if (context != null) context.Post(delegate { Application.ExitThread(); }, null);
            }
        }
    }

    // A short in-place hold, scoped to our exact AppID. No surface, hooks
    // or polling between changes. Follow at most one verified move.
    internal sealed class PinnedGauge : IDisposable
    {
        internal const string ButtonId = "Appid: " + Program.LiveTaskbarId;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Dictionary<IntPtr, Glyph> glyphs = new Dictionary<IntPtr, Glyph>();
        private SynchronizationContext ui;
        private LayoutEvents events;
        private Action<bool> signal;
        private volatile bool locating;
        private bool disposed;
        private int generation, started;
        private long frameStarted;
        private Func<bool> pendingClose;
        private bool staged;
        private int? visibleSince;

        private Point? cursorBeforePress;
        internal static bool YieldOnPress(Rectangle button, Point? origin, Point cursor, bool right)
        {
            // A press at rest only scales the icon inside the same button.
            // The captured disc covers it until the original clock expires.
            // Yield on drag, unknown origin, or opening the context menu.
            if (!button.Contains(cursor)) return origin.HasValue && button.Contains(origin.Value);
            return right || !origin.HasValue || !button.Contains(origin.Value) ||
                Math.Abs((long)cursor.X - origin.Value.X) > 2 || Math.Abs((long)cursor.Y - origin.Value.Y) > 2;
        }

        internal void CheckPress()
        {
            if (signal != null && staged && visibleSince.HasValue) YieldPressedButton();
        }

        private void YieldPressedButton()
        {
            bool right = GetAsyncKeyState(2) < 0;
            Point cursor;
            bool known = GetCursorPos(out cursor);
            if (!right && GetAsyncKeyState(1) >= 0)
            {
                cursorBeforePress = known ? (Point?)cursor : null;
                return;
            }
            foreach (var pair in glyphs)
            {
                Glyph glyph = pair.Value;
                if (!known || YieldOnPress(glyph.Button, cursorBeforePress, cursor, right))
                    glyph.CancelDragSample(signal);
                else if (glyph.Button.Contains(cursor) && visibleSince.HasValue && committed())
                    glyph.HoldPress(pair.Key, frameStarted);
            }
        }

        private struct Target
        {
            internal Rectangle Bounds;
            internal uint Dpi;
            internal object Peer;
            internal Rectangle Button;
            internal bool? HasRightButton;
        }

        private sealed class Sample
        {
            internal readonly Dictionary<IntPtr, Target> Targets = new Dictionary<IntPtr, Target>();
            internal readonly int Started = Environment.TickCount;
            internal bool Failed, MissingBounds;
        }

        // Explorer may report a button's final rectangle first, then move
        // back to the original rectangle and animate through intermediate ones.
        // During that transition only the native icon can follow every frame.
        internal sealed class Motion
        {
            private Rectangle previous;
            private int changed;
            private bool moving;
            private int? invalidated;
            internal bool Pending { get { return moving; } }

            internal bool Rejects(int sampled)
            {
                if (!invalidated.HasValue) return false;
                if (unchecked(sampled - invalidated.Value) <= 0) return true;
                invalidated = null;
                return false;
            }

            internal void Invalidate(int now)
            {
                invalidated = now;
                moving = true;
                changed = now;
                previous = Rectangle.Empty;
            }

            internal bool Hold(Rectangle box, int now, bool recheck = false)
            {
                if (box != previous)
                {
                    moving = true;
                    previous = box;
                    changed = now;
                }
                // Wait for matching bounds across probes. The transparent
                // surface is still subject to a compositor fence and can be
                // invalidated until the exact instant of the refresh.
                if (moving && unchecked((uint)(now - changed)) < (recheck ? 24U : 48U)) return true;
                moving = false;
                return false;
            }
        }

        // A new top-level window can shift every centered button before
        // their accessibility bounds change. Track just window handles for
        // this swap, without enumerating process paths or window titles.
        internal enum LayoutChange { Opened, Closed, Replaced, Geometry }
        internal enum SnapshotAction { Hold, FirstOnly, FirstTwo, Suspend, Revoke }

        private sealed class LayoutEvents : NativeWindow, IDisposable
        {
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int RegisterWindowMessage(string name);
            [DllImport("user32.dll")] private static extern bool RegisterShellHookWindow(IntPtr hwnd);
            [DllImport("user32.dll")] private static extern bool DeregisterShellHookWindow(IntPtr hwnd);
            private delegate bool EnumProc(IntPtr window, IntPtr data);
            [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc visit, IntPtr data);
            [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
            private delegate void WinEvent(IntPtr hook, uint code, IntPtr window, int obj, int child, uint thread, uint time);
            [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
                WinEvent callback, uint process, uint thread, uint flags);
            [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
            private readonly Dictionary<IntPtr, IntPtr> hooks = new Dictionary<IntPtr, IntPtr>();
            private readonly HashSet<IntPtr> windows = new HashSet<IntPtr>();
            private readonly WinEvent callback;
            private readonly Action<IntPtr, LayoutChange, long> changed;
            private readonly int message = RegisterWindowMessage("SHELLHOOK");
            private IntPtr visibility;

            internal LayoutEvents(Action<IntPtr, LayoutChange, long> notify)
            {
                changed = notify;
                callback = OnWindowEvent;
                try
                {
                    CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
                    if (message != 0) RegisterShellHookWindow(Handle);
                    const uint destroy = 0x8001, hide = 0x8003;
                    visibility = SetWinEventHook(destroy, hide, IntPtr.Zero, callback, 0, 0, 0);
                    EnumWindows(delegate(IntPtr window, IntPtr unused)
                    {
                        if (IsWindowVisible(window)) Remember(window);
                        return true;
                    }, IntPtr.Zero);
                }
                catch { Dispose(); throw; }
            }

            [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

            private bool Remember(IntPtr window)
            {
                // Our own windows share the button. Their visibility alone
                // does not predict a reflow. Actual taskband movement is still
                // observed, including removal of the last unpinned window.
                uint process;
                if (GetAncestor(window, 2) != window || GetWindowThreadProcessId(window, out process) == 0)
                    return false;
                return IsTaskWindow(GetWindowLong(window, -20), GetWindow(window, 4) != IntPtr.Zero,
                    process == GetCurrentProcessId()) && windows.Add(window);
            }

            internal void Watch(IntPtr bar)
            {
                if (hooks.ContainsKey(bar)) return;
                uint process;
                uint thread = GetWindowThreadProcessId(bar, out process);
                const uint location = 0x800B, skipOwnProcess = 2;
                if (thread != 0 && process != 0)
                    hooks[bar] = SetWinEventHook(location, location, IntPtr.Zero, callback, process, thread, skipOwnProcess);
            }

            private void OnWindowEvent(IntPtr hook, uint code, IntPtr window, int obj, int child, uint thread, uint time)
            {
                if (window == IntPtr.Zero || obj != 0 || child != 0) return;
                long received = Stopwatch.GetTimestamp();
                if (hook == visibility)
                {
                    if (code == 0x8002 ? Remember(window) : windows.Remove(window))
                        changed(IntPtr.Zero, code == 0x8002 ? LayoutChange.Opened : LayoutChange.Closed, received);
                    return;
                }
                IntPtr current, bar = GetAncestor(window, 2);
                if (hooks.TryGetValue(bar, out current) && current == hook) changed(bar, LayoutChange.Geometry, received);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == message && m.LParam != IntPtr.Zero)
                {
                    // HSHELL_WINDOWCREATED, WINDOWDESTROYED, WINDOWREPLACED, WINDOWREPLACING.
                    long received = Stopwatch.GetTimestamp();
                    int code = (int)m.WParam;
                    if (code == 1 && Remember(m.LParam)) changed(IntPtr.Zero, LayoutChange.Opened, received);
                    else if (code == 2 && windows.Remove(m.LParam)) changed(IntPtr.Zero, LayoutChange.Closed, received);
                    else if (code == 13 || code == 14) changed(IntPtr.Zero, LayoutChange.Replaced, received);
                }
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (visibility != IntPtr.Zero) UnhookWinEvent(visibility);
                visibility = IntPtr.Zero;
                foreach (IntPtr hook in hooks.Values)
                    if (hook != IntPtr.Zero) UnhookWinEvent(hook);
                hooks.Clear();
                GC.KeepAlive(callback);
                if (Handle == IntPtr.Zero) return;
                DeregisterShellHookWindow(Handle);
                DestroyHandle();
            }
        }

        internal static bool IsTaskWindow(int extendedStyle, bool owned, bool sameProcess = false)
        {
            if (sameProcess) return false;
            const int appWindow = 0x40000, toolWindow = 0x80, noActivate = 0x08000000;
            return (extendedStyle & appWindow) != 0 ||
                (!owned && (extendedStyle & (toolWindow | noActivate)) == 0);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThread
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal WindowRect CaretRect;
        }

        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point cursor);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThread info);

        internal static bool BlocksSwap(Rectangle bounds, Point cursor, bool captured)
        {
            return captured || bounds.Width <= 0 || bounds.Height <= 0 || bounds.Contains(cursor);
        }

        internal static bool PointerDown()
        {
            if (GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0) return false;
            // Clicking Close or Refresh outside the taskbar must not drop a
            // frame already needed by Explorer. Keep deferring actual presses
            // and drags, including a captured drag that has left either bar.
            Point cursor;
            if (!GetCursorPos(out cursor)) return true;
            bool found = false;
            var info = new GuiThread { Size = Marshal.SizeOf(typeof(GuiThread)) };
            foreach (string name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            {
                IntPtr bar = IntPtr.Zero;
                while ((bar = FindWindowEx(IntPtr.Zero, bar, name, null)) != IntPtr.Zero)
                {
                    uint pid;
                    WindowRect r;
                    uint thread = GetWindowThreadProcessId(bar, out pid);
                    if (thread == 0 || !GetWindowRect(bar, out r) || !GetGUIThreadInfo(thread, ref info) ||
                        BlocksSwap(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), cursor, info.Capture != IntPtr.Zero))
                        return true;
                    found = true;
                }
            }
            return !found;
        }

        internal PinnedGauge() { timer.Tick += Tick; }

        private Func<bool> currentReading, committed;

        private string nextKey;
        internal void Begin(string key, Func<bool> isCurrent, Func<bool> inFlight, Action<bool> callback)
        {
            if (disposed) { callback(false); return; }
            Stop();
            nextKey = key;
            currentReading = isCurrent;
            committed = inFlight;
            signal = callback;
            started = Environment.TickCount;
            ui = SynchronizationContext.Current;
            try { events = new LayoutEvents(LayoutChanged); }
            catch (System.ComponentModel.Win32Exception) { } // Native updates still work without a surface.
            timer.Interval = Recheck ? 15 : 25;
            timer.Start();
            Tick(null, EventArgs.Empty);
        }

        internal void Finish() { Stop(); }

        internal static bool RenewSample(long period, long elapsed)
        {
            // Never cover an already refreshed button with a late replay of
            // the pre-Save sample. Leave half a display period for the commit.
            return period > 0 && (period > 500000 || elapsed < 0 ||
                elapsed >= 2L * period * Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        }

        internal bool Reveal(bool beforeWrite = false, bool clocked = false)
        {
            if (signal == null || !staged || (beforeWrite && PointerDown())) return false;
            long? writeStarted = !beforeWrite && visibleSince.HasValue ? (long?)frameStarted : null;
            // A running group may already have refreshed when a neighbor
            // closes. A fresh sample after Save needs the same deadline as
            // a retained one. Read the clock before the final safety checks.
            if (!beforeWrite)
                foreach (Glyph g in glyphs.Values)
                    if ((writeStarted.HasValue && clocked) ||
                        (!g.PinOnly && !g.LeftAligned && g.HasRightButton == true))
                        g.ObserveClock();
            if (writeStarted.HasValue)
            {
                long elapsed = Stopwatch.GetTimestamp() - writeStarted.Value;
                // A press blocks re-staging. Drop expired pixels and let
                // Explorer finish the verified native update in this swap.
                foreach (Glyph g in glyphs.Values)
                {
                    if (!RenewSample(g.Period, elapsed)) continue;
                    if (!PointerDown()) return false;
                    g.Conceal();
                }
            }
            YieldPressedButton();
            visibleSince = Environment.TickCount;
            frameStarted = Stopwatch.GetTimestamp();
            foreach (var pair in glyphs)
            {
                if (!pair.Value.StillVisible(pair.Key) || !currentReading()) return false;
                if (!pair.Value.Reveal(beforeWrite, writeStarted)) pair.Value.Close();
            }
            return true;
        }

        internal static bool InvalidateFrame(bool committed, bool taskbarMoved, bool pointer)
        {
            return !committed || taskbarMoved || pointer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { internal int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);

        private static Rectangle TaskBand(IntPtr bar)
        {
            IntPtr band = FindWindowEx(bar, IntPtr.Zero, "ReBarWindow32", null);
            WindowRect r;
            return band != IntPtr.Zero && GetWindowRect(band, out r)
                ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
        }

        internal static bool Resized(Rectangle from, Rectangle to, int size)
        {
            // Limit the extra sample to one centered resize. A translation
            // alone does not identify which button moved.
            return size > 0 && from.Width > 0 && from.Height > 0 && from.Y == to.Y &&
                from.Height == to.Height && to.Width > 0 && from.Width != to.Width &&
                Math.Abs((long)to.Width - from.Width) <= 2 * size &&
                Math.Abs(2L * (to.Left - (long)from.Left) + to.Width - from.Width) <= 1;
        }

        internal static int CenteredStep(Rectangle from, Rectangle to, int size, int buttonWidth)
        {
            if (Resized(from, to, size)) return to.Width - from.Width;
            // With several neighbors Explorer can move the band by half a
            // button while keeping its width unchanged. This is permission
            // to read our peer again, never a coordinate to draw at.
            long shift = 2L * (to.X - (long)from.X);
            if (size <= 0 || buttonWidth < size || buttonWidth > 2L * size + 2 ||
                from.Width <= 0 || from.Height <= 0 || from.Size != to.Size || from.Y != to.Y ||
                shift == 0 || Math.Abs(Math.Abs(shift) - buttonWidth) > 1) return 0;
            return shift < 0 ? buttonWidth : -buttonWidth;
        }

        internal static bool FirstSampleOnly(bool? hasRightButton, long period, long elapsed)
        {
            // A new window in the first half-cycle can reach the old location
            // in the second sample, even at the end of the row. Let the
            // native button move until its new position has been confirmed.
            return hasRightButton != false || (period > 0 && period <= 500000 && elapsed >= 0 &&
                elapsed <= period * Stopwatch.Frequency / (2L * TimeSpan.TicksPerSecond));
        }

        internal static bool ClipSecondSample(bool endOfRow, bool notified, long period, long elapsed)
        {
            if (!endOfRow) return true;
            return !notified && elapsed < PinnedGaugeHost.FrameDelay(period, true) *
                Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        }

        private bool announced;
        internal void Announced()
        {
            if (signal == null) return;
            announced = true;
            foreach (var pair in glyphs)
            {
                Glyph item = pair.Value;
                item.RunProbe();
                item.FinishSlowOpen(pair.Key, frameStarted);
            }
        }

        internal static bool ProbeOnMove(bool leftAligned, bool? hasRight, long period, long elapsed)
        {
            return !leftAligned && hasRight.HasValue && FirstSampleOnly(false, period, elapsed);
        }

        private void StartProbe(IntPtr bar, Glyph item, long elapsed)
        {
            if (!ProbeOnMove(item.LeftAligned, item.HasRightButton, item.Period, elapsed)) return;
            item.QueueProbe(delegate(object peer, Rectangle before)
            {
                LocateStep(bar, item, peer, before, Rectangle.Empty);
            });
            if (announced) item.RunProbe();
        }

        // The first button on a left-aligned bar can stay still as the
        // band grows. This only changes when we clip. We always require
        // fresh bounds for our own app before moving the frame.
        internal static bool NearStart(Rectangle bar, Rectangle band, int buttonWidth)
        {
            long left = (long)band.Left - bar.Left;
            return buttonWidth > 0 && band.Width > 0 && band.Height > 0 && bar.Width > 0 &&
                band.Top == bar.Top && left >= 0 && left <= 2L * buttonWidth;
        }

        internal static bool LeftAligned(Rectangle bar, Rectangle band, int buttonWidth)
        {
            long left = (long)band.Left - bar.Left;
            long right = (long)bar.X + bar.Width - band.X - band.Width;
            return NearStart(bar, band, buttonWidth) && right > left + 2L * buttonWidth;
        }

        // Failure to prove left alignment is not proof of a centered row.
        // The task band can exclude the Start button at one end.
        internal static bool CenteredBand(Rectangle bar, Rectangle band, int buttonWidth)
        {
            long left = (long)band.Left - bar.Left;
            long right = (long)bar.X + bar.Width - band.X - band.Width;
            return buttonWidth > 0 && bar.Width > 0 && bar.Height > 0 && band.Width > 0 &&
                band.Top == bar.Top && band.Height == bar.Height && left >= 0 && right >= 0 &&
                Math.Abs(left - right) <= buttonWidth + 1L;
        }

        internal static bool LeftResize(Rectangle from, Rectangle to, int buttonWidth)
        {
            return buttonWidth > 0 && from.Location == to.Location && from.Height == to.Height && from.Height > 0 &&
                from.Width > 0 && to.Width > 0 && from.Width != to.Width &&
                Math.Abs((long)to.Width - from.Width) <= buttonWidth + 1L;
        }

        internal static SnapshotAction OnWindowChange(LayoutChange change, bool leftAligned, bool? hasRight,
            bool endOfRow, bool notified, long period, long elapsed, bool pinOnly = false,
            bool replacement = false, bool clocked = false, bool nearStart = false)
        {
            // On a crowded row even a full slot can change hands without
            // resizing the band. A small leading margin can veto a hold,
            // but cannot authorize a full-slot move.
            if ((leftAligned || nearStart) && change == LayoutChange.Closed) return SnapshotAction.Revoke;
            if (leftAligned) return SnapshotAction.Hold;
            if (!FirstSampleOnly(hasRight, period, elapsed)) return SnapshotAction.Hold;
            if (hasRight == false && change == LayoutChange.Opened)
            {
                // A standalone end pin can move before Explorer reports
                // its new bounds. A later launch can leave the old slot
                // blank for a whole sample, so keep that slot protected.
                long fraction = pinOnly && endOfRow ? 4L : 6L;
                long instant = period * Stopwatch.Frequency / (fraction * TimeSpan.TicksPerSecond);
                if (elapsed > instant) return SnapshotAction.Hold;
                // A clocked write still has one original sample before
                // reflow. Keep it only until the band actually moves.
                return clocked && pinOnly && endOfRow ? SnapshotAction.FirstOnly : SnapshotAction.Suspend;
            }
            if (hasRight == true)
            {
                // With a right neighbor, either an opening or a close can
                // move our button before the first geometry event. Suspend
                // the source immediately and wait for verified bounds.
                // A close can move the button before sample 2T, even
                // when the geometry notification arrives after that frame.
                bool early = FirstSampleOnly(false, period, elapsed);
                if (change == LayoutChange.Opened && early) return SnapshotAction.Suspend;
                // A fresh source acquired during reflow is already at
                // an intermediate position. A second close can move the
                // native pin before the next geometry event.
                if (change == LayoutChange.Closed)
                {
                    if (!pinOnly || early || !notified) return SnapshotAction.Suspend;
                    return replacement || clocked ? SnapshotAction.FirstOnly : SnapshotAction.FirstTwo;
                }
            }
            return ClipSecondSample(endOfRow, notified, period, elapsed)
                ? SnapshotAction.FirstOnly : SnapshotAction.Hold;
        }

        private void LayoutChanged(IntPtr bar, LayoutChange change, long received)
        {
            if (signal == null) return;
            bool sent = committed(), down = PointerDown();
            if (!InvalidateFrame(sent, bar != IntPtr.Zero, down))
            {
                // A window event warns about motion. It does not identify
                // a new location and cannot extend the original frame clock.
                // Classify the event as it arrived. Window checks and the
                // first callback can take most of a frame. Follow still uses
                // the actual time after querying Explorer.
                long elapsed = Math.Max(0L, received - frameStarted);
                foreach (var pair in glyphs)
                {
                    Glyph item = pair.Value;
                    // Window events can arrive while the geometry query owns
                    // Peer. Still count them before accepting its answer.
                    if (item.Period <= 0 || (item.Settled && item.MovedAt == 0)) continue;
                    item.RecordChange(change, announced, FirstSampleOnly(false, item.Period, elapsed));
                    SnapshotAction action = OnWindowChange(change, item.LeftAligned, item.HasRightButton,
                        item.EndOfRow, announced, item.Period, elapsed, item.PinOnly, Recheck, item.Clocked, item.NearEdge);
                    // A pending bounds read cannot reclaim a revoked slot.
                    if (action == SnapshotAction.Revoke) { item.Conceal(); continue; }
                    if (item.Peer == null || item.Settled) continue;
                    if (action == SnapshotAction.Suspend) { if (!item.Suspend()) item.Conceal(); }
                    else if (action == SnapshotAction.FirstOnly || action == SnapshotAction.FirstTwo)
                        item.LimitSource(action == SnapshotAction.FirstTwo);
                    else if (change == LayoutChange.Opened) item.WatchEnd(pair.Key, LastSource);
                    // A window can move our button before the second sample.
                    // Queue one identity + bounds read ahead of the geometry event.
                    StartProbe(pair.Key, item, elapsed);
                }
                return;
            }
            if (!sent || down) { InvalidateLayout(bar); return; }

            // After commit a reflow changes the coordinates only. Keep the
            // existing notification. Republishing can blank the icon twice.
            Glyph glyph;
            if (!glyphs.TryGetValue(bar, out glyph) || glyph.Period <= 0) return;
            if (!glyph.LeftAligned && glyph.Peer != null && !glyph.Suspend()) { glyph.Conceal(); return; }
            Rectangle band = TaskBand(bar);
            if (glyph.Peer == null)
            {
                // The same pass reports several child HWNDs. A second
                // geometry, even back to the original one, revokes this move.
                if (glyph.Band != band) glyph.Conceal();
                return;
            }
            Rectangle before = glyph.Band;
            if (!MayFollow(glyph.Period, Stopwatch.GetTimestamp() - frameStarted, glyph.AllowLateMove) ||
                before.IsEmpty)
            {
                glyph.Conceal();
                return;
            }
            // A child HWND can report a move before the band itself changes.
            // Keep the peer for the actual resize within this same exchange.
            if (band == before) return;
            if (glyph.LeftAligned ? !LeftResize(before, band, glyph.ButtonWidth) :
                CenteredStep(before, band, glyph.Size, glyph.ButtonWidth) == 0)
            {
                glyph.Conceal();
                return;
            }
            // Explorer sends several child events for a single layout pass.
            // The peer is consumed once and belongs only to this staged button.
            // Geometry can arrive before the window message. Register the
            // same one-shot check while the original peer is still available.
            if (!announced && band.Left < before.Left)
                StartProbe(bar, glyph, Stopwatch.GetTimestamp() - frameStarted);
            object peer = glyph.Peer;
            glyph.Peer = null;
            glyph.Band = band;
            LocateStep(bar, glyph, peer, before, band);
        }

        private void LocateStep(IntPtr bar, Glyph glyph, object peer, Rectangle before, Rectangle expected)
        {
            bool probe = expected.IsEmpty;
            bool allowLate = glyph.AllowLateMove;
            long start = frameStarted, period = glyph.Period;
            int epoch = generation;
            var context = ui;
            ThreadPool.QueueUserWorkItem(delegate
            {
                var box = Rectangle.Empty;
                uint dpi = 0;
                lock (glyph.ReadGate)
                {
                    // Never block the event thread on UIA. An actual move
                    // and the one queued check share a deadline and a winner.
                    if (glyph.Settled ||
                        !MayFollow(period, Stopwatch.GetTimestamp() - start, allowLate)) return;
                    try
                    {
                        dpi = GetDpiForWindow(bar);
                        box = ButtonGlyph(RefreshButton(peer), dpi);
                        // Explorer may publish the new band one event before
                        // updating the button. Retry a stale coordinate once.
                        if (!probe && glyph.Matches(box, dpi) && !glyph.Settled &&
                            MayFollow(period, Stopwatch.GetTimestamp() - start, allowLate))
                            box = ButtonGlyph(RefreshButton(peer), dpi);
                    }
                    catch (Exception) { } // Explorer may have replaced the peer.
                }
                try
                {
                    context.Post(delegate
                    {
                        if (disposed || epoch != generation || signal == null || glyph.Settled) return;
                        Rectangle band = TaskBand(bar);
                        if (!currentReading() || PointerDown() || (!probe && band != expected))
                        {
                            glyph.Conceal();
                            return;
                        }
                        if (glyph.RejectResizedButton(box, dpi)) return;
                        // The first matching answer wins. On a miss keep the
                        // suspended surface clipped. An earlier read can still
                        // arrive out of order before the same expiry.
                        Func<bool> stillHere = delegate
                        {
                            return currentReading() && !PointerDown() && band == TaskBand(bar);
                        };
                        if (glyph.LeftAligned)
                        {
                            if (glyph.Matches(box, dpi))
                            {
                                // No movement. A later resize or close can
                                // still revoke the original position.
                                glyph.Peer = peer;
                                return;
                            }
                            if (!glyph.Follow(bar, box, dpi, band.Width - before.Width, start, announced, stillHere))
                            { glyph.Conceal(); return; }
                        }
                        else
                        {
                            int step = CenteredStep(before, band, glyph.Size, glyph.ButtonWidth);
                            if (step == 0 || (glyph.Peer == null && glyph.Band != band) ||
                                !glyph.Follow(bar, box, dpi, step, start, announced, stillHere)) return;
                        }
                        glyph.Peer = null;
                        glyph.Band = band;
                        glyph.Settled = true;
                        glyph.WatchLanding(bar);
                    }, null);
                }
                catch (System.ComponentModel.InvalidAsynchronousStateException) { }
                catch (InvalidOperationException) { }
            });
        }

        // Do not follow a stale layout, even if the event pump was blocked.
        internal static bool MayFollow(long period, long elapsed, bool endOfRow = false)
        {
            if (period <= 0 || period > 500000) return false;
            // At a possible row end Explorer can answer just after 2T.
            // The compositor still enforces the original visibility limit.
            long remaining = 2 * period - PinnedGaugeHost.FrameDelay(period, endOfRow);
            if (endOfRow) remaining += period / 2;
            return elapsed >= 0 && elapsed <= remaining * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
        }

        internal static bool SingleStep(Rectangle from, Rectangle to, int widthChange, int leftStep = 0)
        {
            // A centered row moves by half a button. On a left-aligned
            // bar only changes ahead of our button move it, by a full step.
            long dx = (long)to.Left - from.Left;
            if (from.Width <= 0 || from.Height <= 0 || from.Size != to.Size || from.Top != to.Top ||
                widthChange == 0 || dx == 0) return false;
            if (leftStep > 0) return Math.Abs(dx) <= leftStep &&
                Math.Sign(dx) == Math.Sign(widthChange) && Math.Abs(dx - widthChange) <= 1;
            return Math.Abs(dx) <= from.Width && Math.Abs(2 * Math.Abs(dx) - Math.Abs((long)widthChange)) <= 2;
        }

        private void InvalidateLayout(IntPtr bar)
        {
            if (signal == null) return;
            generation++;
            started = Environment.TickCount;
            if (staged)
            {
                // Invalidate the worker's permission before touching any HWND.
                // Unaffected monitors retain their frame until Finish.
                signal(false);
            }
            foreach (var pair in glyphs)
            {
                if (bar != IntPtr.Zero && pair.Key != bar) continue;
                pair.Value.Conceal();
                pair.Value.Movement.Invalidate(started);
            }
        }

        private void Stop()
        {
            signal = null;
            currentReading = committed = null;
            timer.Stop();
            generation++;
            if (events != null) { events.Dispose(); events = null; }
            foreach (Glyph glyph in glyphs.Values) glyph.Close();
            glyphs.Clear();
            staged = false;
            announced = false;
            cursorBeforePress = null;
            LastSource = null;
            visibleSince = null;
            pendingClose = null;
        }

        public void Dispose() { Stop(); disposed = true; timer.Dispose(); }

        internal static bool Expired(int now, int? visibleSince)
        {
            // Looking up a cold shortcut can itself take longer than 480 ms.
            // Before Reveal there are no pixels to expire.
            return visibleSince.HasValue && unchecked((uint)(now - visibleSince.Value)) >= 480;
        }

        internal static bool CheckCoverage(Dictionary<IntPtr, Glyph> buttons, Func<bool> sent, Action<bool> signal)
        {
            foreach (var pair in buttons)
            {
                if (pair.Value.StillVisible(pair.Key)) continue;
                // Before commit all screens must still agree. DropFrame
                // and Commit share the gate. Recheck who won that race.
                if (!sent())
                {
                    signal(false);
                    if (!sent()) return false;
                }
                // A monitor that is still valid keeps its own deadline.
                pair.Value.Conceal();
            }
            return true;
        }

        private void Tick(object sender, EventArgs args)
        {
            if (signal == null) { Stop(); return; }
            if (!currentReading()) { signal(false); Stop(); return; }
            int now = Environment.TickCount;
            if (staged)
            {
                // A blocked shell notification must never leave an old surface
                // covering this or another application.
                CheckPress();
                if ((!visibleSince.HasValue && PointerDown()) || Expired(now, visibleSince))
                {
                    signal(false);
                    Stop();
                }
                else if (!CheckCoverage(glyphs, committed, signal)) Stop();
                else if (pendingClose != null && !locating) VerifyClosingButton(pendingClose);
                return;
            }
            if (PointerDown()) { started = now; return; }
            // An unavailable UIA provider must not freeze the pin forever.
            // No substitute button, no guessed coordinates, no extra worker:
            // after a quiet interval only the verified native shortcut changes.
            if (CanUseNative(now, started))
            {
                Ready(true);
                return;
            }
            if (locating) return;
            locating = true;
            int epoch = generation;
            ThreadPool.QueueUserWorkItem(delegate { Locate(epoch); });
        }

        internal static bool CanUseNative(int now, int quietSince)
        {
            return unchecked((uint)(now - quietSince)) >= 1100;
        }

        internal long Period
        {
            get
            {
                // One notification serves every monitor. Never budget the
                // wait against a slower display just because it came first.
                long shortest = 0;
                foreach (Glyph glyph in glyphs.Values)
                    if (glyph.Period > 0 && (shortest == 0 || glyph.Period < shortest)) shortest = glyph.Period;
                return shortest;
            }
        }

        internal bool EndOfRow { get; private set; }
        internal bool SinglePin { get; private set; }
        internal bool PinOnly, Recheck, Reacquired;
        internal string PreviousKey;

        internal struct Reading
        {
            internal IntPtr Bar;
            internal int Size;
            internal uint Difference;
            internal bool MatchesPrevious;
        }

        internal Reading[] Observed { get; private set; }

        internal PinFrame LastSource { get; private set; }

        internal static Reading[] ReadButtons(ICollection<Glyph> buttons, bool missingBounds = false)
        {
            // Preserve a slot for a covered or unavailable monitor. It cannot
            // confirm stale pixels, but it must veto an item-only refresh.
            // A confirmed button with no safe bounds has no Glyph at all.
            var result = new Reading[buttons.Count + (missingBounds ? 1 : 0)];
            int index = 0;
            foreach (var button in buttons)
                result[index++] = button.Period > 0 ? button.Sample : new Reading();
            return result;
        }

        private void Ready(bool missingBounds)
        {
            Observed = ReadButtons(glyphs.Values, missingBounds);
            Glyph only = glyphs.Count == 1 ? glyphs.Values.First() : null;
            EndOfRow = only != null && only.EndOfRow;
            LastSource = EndOfRow && !missingBounds ? only.Source : null;
            SinglePin = PinOnly && !missingBounds && only != null && only.Centered && !only.LeftAligned &&
                only.HasRightButton.HasValue && only.Period > 0;
            staged = true;
            timer.Interval = 15;
            signal(true);
        }

        private void Present(Sample sample)
        {
            if (signal == null || staged || PointerDown() || !currentReading()) return;
            int now = Environment.TickCount;
            if (sample.Failed || unchecked((uint)(now - sample.Started)) > 300) return;
            // UIA can temporarily return no button during a reflow. A single
            // missing sample is not evidence that the button has disappeared.
            bool stable = unchecked((uint)(now - started)) >= (sample.Targets.Count == 0 ? 192U : 20U);
            foreach (var item in sample.Targets)
            {
                Glyph glyph;
                if (!glyphs.TryGetValue(item.Key, out glyph))
                {
                    if (events != null) events.Watch(item.Key);
                    glyphs[item.Key] = glyph = new Glyph();
                }
                if (glyph.Movement.Rejects(sample.Started) || glyph.Movement.Hold(item.Value.Bounds, sample.Started, Recheck))
                {
                    started = now;
                    stable = false;
                }
            }
            if (!stable) return;
            // All displays must agree before showing anything. Do not hold
            // an already-completed display while waiting for a second one.
            foreach (var item in sample.Targets)
            {
                bool ok;
                Glyph buttonGlyph = glyphs[item.Key];
                buttonGlyph.Band = TaskBand(item.Key);
                WindowRect r;
                buttonGlyph.Button = item.Value.Button;
                Rectangle bar = GetWindowRect(item.Key, out r)
                    ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
                buttonGlyph.LeftAligned = LeftAligned(bar, buttonGlyph.Band, buttonGlyph.ButtonWidth);
                buttonGlyph.NearEdge = NearStart(bar, buttonGlyph.Band, buttonGlyph.ButtonWidth);
                buttonGlyph.Centered = CenteredBand(bar, buttonGlyph.Band, buttonGlyph.ButtonWidth);
                buttonGlyph.Peer = item.Value.Peer;
                buttonGlyph.HasRightButton = item.Value.HasRightButton;
                buttonGlyph.PinOnly = PinOnly;
                buttonGlyph.Reacquired = Reacquired;
                buttonGlyph.EndOfRow = glyphs.Count == 1 && buttonGlyph.HasRightButton == false;
                try { ok = buttonGlyph.Hold(item.Key, item.Value.Bounds, item.Value.Dpi, nextKey, PreviousKey); }
                catch (Exception ex)
                {
                    if (!PinFrame.Unavailable(ex)) throw;
                    // The link can still be refreshed by the shell on older
                    // Windows, remote sessions and a lost compositor device.
                    glyphs[item.Key].Close();
                    ok = true;
                }
                if (!ok || PointerDown())
                {
                    foreach (Glyph g in glyphs.Values) g.Conceal();
                    return;
                }
            }
            Ready(sample.MissingBounds);
        }

        // Resolve the live peer afresh on the MTA. A cached element may
        // continue to report an old rectangle after pinning or Explorer restart.
        private Type element;
        private object filter, scope, idProperty, boundsProperty, classProperty;
        private Type requestType;
        private MethodInfo read, addProperty, refresh, cached;
        // When a group follows this button, an extra stationary frame
        // can cover its left edge as the row compresses. Read geometry and
        // control class only. Do not request any other application's title.
        private bool? ReadRightButton(object button, Rectangle bounds)
        {
            try
            {
                var walkerType = element.Assembly.GetType("System.Windows.Automation.TreeWalker", true);
                var walker = walkerType.GetField("RawViewWalker").GetValue(null);
                var next = walkerType.GetMethod("GetNextSibling", new[] { element }).Invoke(walker, new[] { button });
                if (next == null) return false;
                string ownClass = read.Invoke(button, new[] { classProperty }) as string;
                if (String.IsNullOrEmpty(ownClass)) return null;
                string nextClass = read.Invoke(next, new[] { classProperty }) as string;
                if (String.IsNullOrEmpty(nextClass)) return null;
                if (!ownClass.Equals(nextClass)) return false;
                Rectangle other = ReadBox(next);
                if (other.Width <= 0 || other.Height <= 0) return null;
                return Adjacent(bounds, other);
            }
            catch (Exception) { return null; }
        }

        internal static bool Adjacent(Rectangle current, Rectangle next)
        {
            return current.Width > 0 && next.Width > 0 && current.Height > 0 && next.Height > 0 &&
                Math.Abs((long)current.Left + current.Width - next.Left) <= 2 &&
                Math.Abs((long)current.Top - next.Top) <= 2 && Math.Abs(current.Height - next.Height) <= 2;
        }

        // Ask the provider for identity and bounds in one transaction. Reading
        // the two properties on either side of a reflow can mix two positions.
        private Rectangle RefreshButton(object peer)
        {
            var request = Activator.CreateInstance(requestType);
            addProperty.Invoke(request, new[] { idProperty });
            addProperty.Invoke(request, new[] { boundsProperty });
            object snapshot = refresh.Invoke(peer, new[] { request });
            return snapshot != null && ButtonId.Equals(cached.Invoke(snapshot, new[] { idProperty }))
                ? Box(cached.Invoke(snapshot, new[] { boundsProperty })) : Rectangle.Empty;
        }

        private Rectangle ReadBox(object button)
        {
            return Box(read.Invoke(button, new[] { boundsProperty }));
        }

        private static Rectangle Box(object r)
        {
            Type rect = r.GetType();
            Rectangle bounds = new Rectangle(
                (int)(double)rect.GetProperty("X").GetValue(r, null), (int)(double)rect.GetProperty("Y").GetValue(r, null),
                (int)(double)rect.GetProperty("Width").GetValue(r, null), (int)(double)rect.GetProperty("Height").GetValue(r, null));
            return bounds;
        }

        internal void VerifyClosingButton(Func<bool> stillClosed)
        {
            if (!staged || glyphs.Count == 0) return;
            if (locating) { pendingClose = stillClosed; return; }
            pendingClose = null;
            if (!stillClosed()) return;
            // An implicit shortcut may survive unpinning. Once Explorer
            // processes the close, confirm the actual button by ID, even
            // when its old coordinates still lie inside the taskbar.
            locating = true;
            int epoch = generation;
            // The final UIA check waits for a composition tick. A still
            // pinned button can lose its image during that very tick.
            // Check the original slot once before waiting. Never skip
            // the post-flush confirmation, even if the first read fails.
            bool early = LastSource != null && LastSource.CanArmSource && !LastSource.Extended;
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (early && stillClosed()) Locate(epoch, stillClosed, true);
                Locate(epoch, stillClosed);
            });
        }

        internal static bool SingleCloseTarget(int bars, bool failed, bool missing, int targets, bool? right)
        {
            return bars == 1 && !failed && !missing && targets == 1 && right == false;
        }

        private void GuardClosingSource(Sample sample, Func<bool> stillClosed)
        {
            if (LastSource == null || glyphs.Count != 1 || !LastSource.CanArmSource) return;
            var pair = glyphs.First();
            Target target;
            if (pair.Value.Source == LastSource && sample.Targets.TryGetValue(pair.Key, out target) &&
                SingleCloseTarget(glyphs.Count, sample.Failed, sample.MissingBounds, sample.Targets.Count, target.HasRightButton) &&
                pair.Value.Matches(target.Bounds, target.Dpi) && currentReading() && stillClosed())
                pair.Value.AfterClose(pair.Key, stillClosed);
        }

        private void Locate(int epoch, Func<bool> stillClosed = null, bool early = false)
        {
            var sample = new Sample();
            long readStarted = 0;
            try
            {
                if (stillClosed != null && !early)
                {
                    PinnedGaugeHost.FlushFrame();
                    readStarted = Stopwatch.GetTimestamp();
                }
                if (filter == null)
                {
                    Assembly a = Assembly.Load("UIAutomationClient, Version=3.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35");
                    element = a.GetType("System.Windows.Automation.AutomationElement", true);
                    idProperty = element.GetField("AutomationIdProperty").GetValue(null);
                    boundsProperty = element.GetField("BoundingRectangleProperty").GetValue(null);
                    classProperty = element.GetField("ClassNameProperty").GetValue(null);
                    var property = new[] { idProperty.GetType() };
                    read = element.GetMethod("GetCurrentPropertyValue", property);
                    requestType = a.GetType("System.Windows.Automation.CacheRequest", true);
                    addProperty = requestType.GetMethod("Add", property);
                    refresh = element.GetMethod("GetUpdatedCache", new[] { requestType });
                    cached = element.GetMethod("GetCachedPropertyValue", property);
                    scope = Enum.Parse(element.GetMethod("FindFirst").GetParameters()[0].ParameterType, "Descendants");
                    filter = Activator.CreateInstance(a.GetType("System.Windows.Automation.PropertyCondition", true), idProperty, ButtonId);
                }
                foreach (string name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
                {
                    IntPtr bar = IntPtr.Zero;
                    while ((bar = FindWindowEx(IntPtr.Zero, bar, name, null)) != IntPtr.Zero)
                    {
                        object root = element.GetMethod("FromHandle").Invoke(null, new object[] { bar });
                        object button = element.GetMethod("FindFirst").Invoke(root, new object[] { scope, filter });
                        if (button == null) continue;
                        Rectangle bounds = RefreshButton(button);
                        uint dpi = GetDpiForWindow(bar);
                        Rectangle box = ButtonGlyph(bounds, dpi);
                        if (box.IsEmpty) { sample.MissingBounds = true; continue; }
                        sample.Targets.Add(bar, new Target { Bounds = box, Button = bounds, Dpi = dpi, Peer = button, HasRightButton = ReadRightButton(button, bounds) });
                    }
                }
            }
            catch (Exception) { sample.Failed = true; }
            finally
            {
                try
                {
                    ui.Post(delegate
                    {
                        if (disposed || epoch != generation) return;
                        if (stillClosed == null) { Present(sample); return; }
                        if (!stillClosed()) return;
                        if (early)
                        {
                            GuardClosingSource(sample, stillClosed);
                            return;
                        }
                        foreach (var pair in glyphs)
                        {
                            Target target;
                            var button = pair.Value;
                            bool found = sample.Targets.TryGetValue(pair.Key, out target);
                            if (button.CoveringClose && (!found || button.Source != LastSource ||
                                !SingleCloseTarget(glyphs.Count, sample.Failed, sample.MissingBounds,
                                    sample.Targets.Count, target.HasRightButton) ||
                                !button.Matches(target.Bounds, target.Dpi) || !currentReading() || !stillClosed()))
                                button.Conceal();
                            else if (!found) button.ClipClosingButton();
                            else if (!button.Matches(target.Bounds, target.Dpi)) button.ClipClosingButton(readStarted);
                        }
                    }, null);
                }
                catch (System.ComponentModel.InvalidAsynchronousStateException) { }
                catch (InvalidOperationException) { }
                if (!early) locating = false;
            }
        }

        internal static Rectangle ButtonGlyph(Rectangle b, uint dpi)
        {
            if (dpi < 96 || dpi > 480 || b.Width < 24 || b.Height < 24) return Rectangle.Empty;
            double scale = dpi / 96.0;
            if (b.Width > 52 * scale || b.Height > 60 * scale) return Rectangle.Empty;
            int size = (int)Math.Round((b.Width <= 34 * scale || b.Height <= 38 * scale ? 16 : 24) * scale);
            if (b.Width < size || b.Height < size) return Rectangle.Empty;
            // Explorer rounds the inset up on odd-width buttons (55px at
            // 125%). Floor division exposes a column of the cached icon.
            return new Rectangle(b.Left + (b.Width - size + 1) / 2, b.Top + (b.Height - size + 1) / 2, size, size);
        }

        // This cloaked source is immutable. Move the compositor visual,
        // never the window that supplied its native pixels.
        private sealed class FrameSource : NativeWindow
        {
            internal bool Prepare(IntPtr bar, Rectangle box, IntPtr dc)
            {
                Close();
                CreateHandle(new CreateParams { Parent = bar, Style = unchecked((int)0x80000000), ExStyle = 0x080800A0 });
                int enabled = 1;
                const int disableTransitions = 3, cloak = 13;
                DwmSetWindowAttribute(Handle, disableTransitions, ref enabled, 4);
                if (DwmSetWindowAttribute(Handle, cloak, ref enabled, 4) < 0) return false;
                Point at = box.Location, origin = Point.Empty;
                Size size = box.Size;
                // AC_SRC_ALPHA + full source opacity. Transparent pixels must
                // leave the live focus/hover background entirely to Explorer.
                uint blend = (1u << 24) | (255u << 16);
                return UpdateLayeredWindow(Handle, IntPtr.Zero, ref at, ref size, dc, ref origin, 0, ref blend, 2) &&
                    SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x53);
            }

            internal void Close()
            {
                if (Handle != IntPtr.Zero) DestroyHandle();
            }

            [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int key, ref int data, int len);
        }

        internal sealed class Glyph
        {
            internal readonly Motion Movement = new Motion();
            private Rectangle box;
            private uint dpi;
            private bool visible;
            private IntPtr dc, bits, old;

            // No desktop image is retained. Copy only the exact native button
            // glyph into a temporary GDI surface, with no scaling or re-drawing.
            private static bool OnBar(IntPtr bar, int x, int y)
            {
                return GetAncestor(WindowFromPoint(new Point(x, y)), 2) == bar;
            }

            private static bool Uncovered(IntPtr bar, Rectangle r)
            {
                return OnBar(bar, r.Left + r.Width / 2, r.Top + r.Height / 2) &&
                    OnBar(bar, r.Left, r.Top) && OnBar(bar, r.Right - 1, r.Top) &&
                    OnBar(bar, r.Left, r.Bottom - 1) && OnBar(bar, r.Right - 1, r.Bottom - 1);
            }

            [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
            [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);

            private static bool SameScale(IntPtr bar, uint dpi)
            {
                const int perMonitor = 2;
                return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()) == perMonitor &&
                    GetDpiForWindow(bar) == dpi;
            }

            internal bool StillVisible(IntPtr bar)
            {
                return !visible || ((!frame.Extended || Band == TaskBand(bar)) &&
                    SameScale(bar, dpi) && Uncovered(bar, box));
            }

            internal bool Matches(Rectangle bounds, uint scale) { return box == bounds && dpi == scale; }

            internal bool RejectResizedButton(Rectangle bounds, uint scale)
            {
                // A missing rectangle can be retried. A measured size or
                // scale change invalidates even a still-visible source.
                if ((scale == 0 || scale == dpi) && (bounds.IsEmpty || box.Size == bounds.Size)) return false;
                Conceal();
                return true;
            }

            private readonly FrameSource original = new FrameSource();
            internal Reading Sample { get; private set; }

            internal bool Hold(IntPtr bar, Rectangle r, uint sampledDpi, string key, string previousKey = null)
            {
                Close();
                Sample = new Reading();
                Settled = probed = closePending = earlyClose = CoveringClose = false;
                pendingProbe = null;
                openings = closings = 0;
                MovedAt = 0;
                dpi = sampledDpi;
                if (r.Width <= 0 || r.Width > 256 || r.Height != r.Width) return false;
                if (!SameScale(bar, dpi) || !Uncovered(bar, r)) return true; // auto-hidden or covered by another app
                IntPtr from = GetDC(IntPtr.Zero);
                if (from == IntPtr.Zero) return false;
                try
                {
                    dc = CreateCompatibleDC(from);
                    if (dc == IntPtr.Zero) return false;
                    IntPtr data;
                    var header = new DibHeader { Size = (uint)Marshal.SizeOf(typeof(DibHeader)),
                        Width = r.Width, Height = -r.Height, Planes = 1, BitCount = 32 };
                    bits = CreateDIBSection(from, ref header, 0, out data, IntPtr.Zero, 0);
                    if (bits == IntPtr.Zero || data == IntPtr.Zero) return false;
                    old = SelectObject(dc, bits);
                    if (old == IntPtr.Zero || old == new IntPtr(-1)) return false;
                    const int copy = 0x00CC0020;
                    if (!BitBlt(dc, 0, 0, r.Width, r.Height, from, r.Left, r.Top, copy) ||
                        !TrayContext.IsGaugeCenter(GetPixel(dc, r.Width / 2, r.Height / 2)) ||
                        !Uncovered(bar, r) || PointerDown()) return false;
                    box = r;
                    using (var shape = TrayContext.RenderSingleGauge(r.Width, 0, false, false))
                    using (var icon = TrayContext.ReadyFrame(r.Width, key))
                    using (var previous = TrayContext.ReadyFrame(r.Width, previousKey))
                    {
                        if (icon == null || !ApplyShape(data, shape, bar, icon, previous) || !original.Prepare(bar, r, dc)) return true;
                        frame = new PinFrame();
                    }
                    bool shortMove = !LeftAligned && HasRightButton.HasValue && (PinOnly || HasRightButton.Value);
                    Point cursor;
                    bool hovering = GetCursorPos(out cursor) && Button.Contains(cursor);
                    bool stationary = !LeftAligned && (EndOfRow || (PinOnly && HasRightButton == true));
                    if (!frame.Prepare(original.Handle, bar, box, Margin, shortMove, stationary || hovering))
                        return true;
                    visible = true;
                    return true;
                }
                finally
                {
                    ReleaseDC(IntPtr.Zero, from);
                    ReleaseFrame();
                    if (!visible) Close();
                }
            }

            // The single-ring silhouette covers either plan, including the
            // ends of both arcs. Never carry the button's old rectangular
            // focus plate into its new position. Native edge pixels are
            // already antialiased. Compositing them twice thickens the ring.
            internal static void KeepInk(int[] pixels, Bitmap shape)
            {
                int pos = 0;
                for (int y = 0; y < shape.Height; y++)
                for (int x = 0; x < shape.Width; x++, pos++)
                {
                    // Keep the native background inside the ring. On press,
                    // Explorer shrinks its own icon behind this sample.
                    int dx = 2 * x + 1 - shape.Width, dy = 2 * y + 1 - shape.Height;
                    int limit = shape.Width - 2;
                    pixels[pos] = shape.GetPixel(x, y).A == 0 && dx * dx + dy * dy > limit * limit
                        ? 0 : pixels[pos] | unchecked((int)0xFF000000);
                }
            }

            // Reuse the verified button sample. Only the positions of solid
            // ring pixels that disagree survive this pass, never screen data.
            // Ignore the diamond, translucent edges and small scaling errors.
            internal static uint RingDifference(int[] pixels, Bitmap icon)
            {
                int d = icon.Width;
                uint difference = 0;
                const int tolerance = 31;
                for (int y = 0, i = 0; y < d; y++)
                for (int x = 0; x < d; x++, i++)
                {
                    int dx = 2 * x + 1 - d, dy = 2 * y + 1 - d;
                    if (9 * (dx * dx + dy * dy) < 4 * d * d) continue;
                    Color wanted = icon.GetPixel(x, y);
                    if (wanted.A != 255) continue;
                    int rgb = pixels[i];
                    if (Math.Abs((rgb >> 16 & 255) - wanted.R) > tolerance ||
                        Math.Abs((rgb >> 8 & 255) - wanted.G) > tolerance ||
                        Math.Abs((rgb & 255) - wanted.B) > tolerance)
                        difference = unchecked(difference * 31 + (uint)i + 1);
                }
                return difference;
            }

            private bool ApplyShape(IntPtr data, Bitmap shape, IntPtr bar, Bitmap icon, Bitmap previous)
            {
                if (!GdiFlush()) return false;
                int[] pixels = new int[shape.Width * shape.Height];
                Marshal.Copy(data, pixels, 0, pixels.Length);
                // Re-pinning can reuse an implicit shortcut, even its timestamp.
                // Trust it only if the button still shows the prior reading.
                Sample = new Reading { Bar = bar, Size = shape.Width, Difference = RingDifference(pixels, icon),
                    MatchesPrevious = previous != null && RingDifference(pixels, previous) == 0 };
                KeepInk(pixels, shape);
                Marshal.Copy(pixels, 0, data, pixels.Length);
                return true;
            }

            private PinFrame frame;
            internal long Period { get { return visible && frame != null ? frame.Period : 0L; } }
            internal void ObserveClock()
            {
                if (visible && frame != null) frame.ObserveClock();
            }

            internal bool Reveal(bool beforeWrite = false, long? writeStarted = null)
            {
                return !visible || frame.Present(beforeWrite, writeStarted);
            }
            internal bool Clocked { get { return visible && frame != null && frame.Clocked; } }
            internal volatile object Peer;
            internal bool EndOfRow, LeftAligned, Centered, PinOnly, NearEdge, Reacquired;
            private bool probed;
            private Action pendingProbe;

            // A geometry event can consume Peer and replace Band before the
            // shell call returns. If both reads still saw the old rectangle,
            // keep one check of this same button within the original deadline.
            internal void QueueProbe(Action<object, Rectangle> locate)
            {
                object peer = Peer;
                Rectangle before = Band;
                if (probed || Settled || peer == null || before.IsEmpty) return;
                probed = true;
                pendingProbe = delegate { locate(peer, before); };
            }

            internal void RunProbe()
            {
                Action check = pendingProbe;
                pendingProbe = null;
                if (check != null && !Settled) check();
            }

            // Terminal for the bounds request, not proof that the sample
            // was displayed. Only the compositor knows when its clock began.
            internal volatile bool Settled;
            internal readonly object ReadGate = new object();
            internal bool? HasRightButton;
            // Events are deduplicated per HWND. They constrain the lifetime
            // of this sample, never its coordinates.
            private int openings, closings;
            private bool closePending, earlyClose;

            internal void RecordChange(LayoutChange change, bool notified, bool early)
            {
                // A second launch is a warning, not a new location. Keep
                // the first confirmed stop of a standalone end pin only
                // while its exact band holds. Every resize revokes it.
                bool keepStop = change == LayoutChange.Opened && CanHoldLanding(frame != null && frame.Extended);
                if (keepStop && !frame.ShortenLanding()) { Conceal(); return; }
                // A second open may be batched with the first. Keep
                // only a still-watched, unmoved source until reflow.
                bool keepSource = change == LayoutChange.Opened && WatchLastSource && frame != null && frame.Watching;
                if (!keepStop && !keepSource && frame != null && frame.Extended) { Conceal(); return; }
                if (change == LayoutChange.Opened)
                {
                    // The first move may already be settled when a second
                    // window opens. Its destination is now an intermediate
                    // stop, even if the second geometry event is still queued.
                    openings++;
                    if (!keepStop && ReleaseIntermediate) Conceal();
                    return;
                }
                if (change != LayoutChange.Closed || Settled) return;
                closings++;
                if (closings > 1) return;
                closePending = !notified;
                earlyClose = early;
            }

            private bool WaitingAtEnd
            {
                get
                {
                    return !LeftAligned && Centered && EndOfRow && HasRightButton == false &&
                        closings == 0 && !Settled && Band.Width > 0 && Band.Height > 0;
                }
            }
            internal bool CanWatchSource { get { return !PinOnly && WaitingAtEnd; } }
            internal bool CanClipPin { get { return PinOnly && WaitingAtEnd && openings == 1; } }

            internal bool WatchLastSource { get { return CanWatchSource && openings == 1; } }
            internal PinFrame Source { get { return CanWatchSource && visible ? frame : null; } }

            internal void WatchEnd(IntPtr bar, PinFrame eligible)
            {
                if (!visible || frame == null) return;
                if (CanClipPin && !frame.Extended)
                {
                    Rectangle source = Band;
                    frame.WatchSource(delegate { return TaskBand(bar) == source; }, box.Width);
                    return;
                }
                if (frame == eligible && CanWatchSource && openings == 2 && frame.Watching && frame.Extended)
                {
                    if (StillVisible(bar) && !PointerDown() && Band == TaskBand(bar)) frame.OnSecondOpen();
                    return;
                }
                if (WatchLastSource && !frame.Extended) WatchStationary(bar);
            }

            internal bool CoveringClose { get; private set; }
            internal bool CanGuardClose { get { return CanWatchSource && openings == 0; } }

            internal void AfterClose(IntPtr bar, Func<bool> stillClosed)
            {
                // The shortcut alone is not evidence. Only the original
                // button found again after disposal can stay covered.
                if (!visible || !CanGuardClose || Peer == null || frame == null || frame.Extended ||
                    !frame.CanArmSource) return;
                WatchStationary(bar, stillClosed);
                CoveringClose = frame.Extended;
            }

            private void WatchStationary(IntPtr bar, Func<bool> stillClosed = null)
            {
                Rectangle before = Band;
                if (frame.Watching || (stillClosed != null && !stillClosed())) return;
                frame.WatchSource(delegate { return TaskBand(bar) == before && (stillClosed == null || stillClosed()); });
                // Explorer may leave the button in place but blank for
                // another frame. Use only the already-armed parent clock.
                if (frame.WithinLaunch() && Band == TaskBand(bar) && !PointerDown() &&
                    (stillClosed == null || stillClosed()) &&
                    StillVisible(bar) && frame.WithinLaunch()) frame.HoldStationary();
            }

            private bool FirstStop
            {
                get
                {
                    return Settled && MovedAt > 0 && PinOnly && !LeftAligned && EndOfRow &&
                        HasRightButton == false && closings == 0;
                }
            }

            internal bool CanHoldLanding(bool extended)
            {
                return extended && FirstStop && openings == 1;
            }

            // A second neighbor may already be taking the first stop
            // while its WinEvent is still queued. Only the destination
            // of our own, confirmed first move can be withdrawn here.
            internal bool WatchFirstStop
            {
                get
                {
                    return FirstStop && Centered && (openings == 1 || openings == 2) &&
                        Band.Width > 0 && Band.Height > 0;
                }
            }

            internal void WatchLanding(IntPtr bar)
            {
                if (!visible || frame == null || !frame.Extended || !WatchFirstStop) return;
                Rectangle landed = Band;
                frame.WatchSource(delegate { return TaskBand(bar) == landed; });
            }

            internal bool ReleaseIntermediate
            {
                get { return Settled && MovedAt > 0 && EndOfRow && !LeftAligned && openings > 1; }
            }

            internal static bool AwaitingLastFrame(long period, long elapsed)
            {
                if (period <= 0 || period > 500000) return false;
                long cycle = period * Stopwatch.Frequency / TimeSpan.TicksPerSecond;
                return elapsed >= cycle * 7 / 4 && elapsed <= 2 * cycle + cycle / 4;
            }

            // A click or opening can leave the native icon blank one
            // composition later than usual. Only lift the inner limit
            // while the original frame still has a full cycle left.
            internal static bool CanHoldSource(long period, long elapsed)
            {
                return period > 0 && period <= 500000 && elapsed >= 0 &&
                    elapsed < 3L * period * Stopwatch.Frequency / (2L * TimeSpan.TicksPerSecond);
            }

            internal void HoldPress(IntPtr bar, long started)
            {
                if (!visible) return;
                // A press can arrive between the native commit and the
                // next coverage tick. Revoke just this screen immediately.
                if (!StillVisible(bar)) { Conceal(); return; }
                if (Settled || Peer == null || frame.Extended || openings != 0 || closings != 0 ||
                    Band.IsEmpty || Band != TaskBand(bar)) return;
                if (CanHoldSource(Period, Stopwatch.GetTimestamp() - started)) frame.HoldStationary();
            }

            internal void FinishSlowOpen(IntPtr bar, long started)
            {
                if (!visible || Settled || Peer == null || !EndOfRow || LeftAligned ||
                    openings != 1 || closings != 0 || Band.IsEmpty) return;
                if (!AwaitingLastFrame(Period, Stopwatch.GetTimestamp() - started) ||
                    Band != TaskBand(bar) || PointerDown() || !StillVisible(bar)) return;
                if (AwaitingLastFrame(Period, Stopwatch.GetTimestamp() - started)) frame.HoldStationary();
            }

            // A single early close can make this the last button before
            // the provider reports new bounds. Only extend lookup time.
            // A second event withdraws this allowance, even during a read.
            private bool PendingSingleClose
            {
                get { return earlyClose && closePending && closings == 1 && openings == 0; }
            }

            internal bool AllowLateMove
            {
                get { return EndOfRow || (!LeftAligned && HasRightButton == true && PendingSingleClose); }
            }

            internal PinFrame.Move SelectMove(int widthChange, bool notified, long period = 0, long elapsed = 0)
            {
                // The shell can still be loading an inactive pin when it
                // reaches its new position. Allow the original outer clock
                // only on a single verified step, before the old frame can
                // have been replaced. The acknowledgement alone is too early.
                if (PinOnly && !LeftAligned && period > 0 && period <= 500000 && elapsed >= 0)
                {
                    bool enter = widthChange > 0 && EndOfRow && HasRightButton == false &&
                        openings >= 1 && openings <= 2 && closings == 0;
                    bool leave = widthChange < 0 && HasRightButton == true && PendingSingleClose;
                    if ((enter && PinFrame.CanEnter(period, elapsed)) ||
                        (leave && PinFrame.CanEnter(period, elapsed, true, Reacquired)))
                        return openings == 2 ? PinFrame.Move.Passing : PinFrame.Move.Landed;
                }

                // With only a pin, the native image can already be at
                // its destination before the notification returns. Neither
                // a late close nor a time-out may fall through to Full.
                if (PinOnly && !LeftAligned && (widthChange < 0 ||
                    (widthChange > 0 && EndOfRow && HasRightButton == false && openings > 0)))
                    return PinFrame.Move.Skip;

                // A late closing event can beat the shell acknowledgement
                // even though the new icon is already visible. The first
                // early close still gets its verified move.
                if (widthChange < 0)
                {
                    if (!LeftAligned)
                        return PendingSingleClose ? PinFrame.Move.Full : PinFrame.Move.Skip;
                    if (closings > 1 || (notified && !closePending)) return PinFrame.Move.Skip;
                }
                if (LeftAligned || widthChange <= 0) return PinFrame.Move.Full;
                // When another window opens before the first move is
                // composed, the intermediate slot can be reused at 2T.
                // Release it early even if UIA won the race with event #2.
                if (HasRightButton == true) return PinFrame.Move.Brief;
                // A running last button can update before the call returns.
                // Neighbors are known per screen, even on a second taskbar.
                if (openings > 1 || (!PinOnly && HasRightButton == false))
                    return PinFrame.Move.Skip;
                if (!notified) return PinFrame.Move.Full;
                // A running group may already have shown its new image.
                // A standalone pin can still be empty at its first stop.
                return PinOnly && HasRightButton == false ? PinFrame.Move.Brief : PinFrame.Move.Skip;
            }

            internal Rectangle Band;
            internal int Size { get { return box.Width; } }
            internal Rectangle Button;
            internal int ButtonWidth { get { return Button.Width; } }
            private int Margin { get { return LeftAligned ? ButtonWidth + 1 : Size; } }

            internal void LimitSource(bool keepSecond) { if (visible) frame.LimitSource(keepSecond); }

            internal long MovedAt;
            internal SnapshotAction ClosingAction(long? readStarted)
            {
                // Centered moves already clipped their source before the read.
                // Once Follow has landed, only a mismatch read after that
                // move can revoke it. Never replay it at a second stop.
                if (Settled && readStarted.HasValue)
                    return MovedAt >= readStarted.Value ? SnapshotAction.Hold : SnapshotAction.Revoke;
                if (!LeftAligned) return !Settled && Peer != null ? SnapshotAction.Suspend : SnapshotAction.Hold;
                return readStarted.HasValue ? SnapshotAction.Suspend : SnapshotAction.Revoke;
            }

            internal void ClipClosingButton(long? readStarted = null)
            {
                if (!visible) return;
                SnapshotAction action = ClosingAction(readStarted);
                if (action == SnapshotAction.Revoke || (action == SnapshotAction.Suspend && !Suspend())) Conceal();
            }

            internal bool Suspend()
            {
                // Another monitor can have a frame even when this one
                // was obscured or composition was unavailable.
                if (!visible || frame == null) return false;
                try { frame.Suspend(box.Width); return true; }
                catch (Exception ex)
                {
                    if (!PinFrame.Unavailable(ex)) throw;
                    return false;
                }
            }

            internal bool Follow(IntPtr bar, Rectangle next, uint scale, int widthChange, long started, bool notified,
                Func<bool> isCurrent = null)
            {
                if (!visible || frame == null || dpi != scale || !SingleStep(box, next, widthChange, LeftAligned ? Margin : 0) ||
                    !SameScale(bar, dpi) || !Uncovered(bar, next)) return false;
                try
                {
                    // Check both deadlines after the last cross-process call.
                    long elapsed = Stopwatch.GetTimestamp() - started;
                    if (!MayFollow(Period, elapsed, AllowLateMove) ||
                        !frame.Follow(Margin + next.Left - box.Left, SelectMove(widthChange, notified, Period, elapsed),
                            started, isCurrent, widthChange < 0, Reacquired))
                    {
                        Conceal();
                        return false;
                    }
                    Button.Offset(next.Left - box.Left, next.Top - box.Top);
                    box = next;
                    MovedAt = Stopwatch.GetTimestamp();
                    return true;
                }
                catch (Exception ex)
                {
                    if (!PinFrame.Unavailable(ex)) throw;
                    Conceal();
                    return false;
                }
            }

            private void ReleaseFrame()
            {
                if (old != IntPtr.Zero && old != new IntPtr(-1)) SelectObject(dc, old);
                if (dc != IntPtr.Zero) DeleteDC(dc);
                if (bits != IntPtr.Zero) DeleteObject(bits);
                old = dc = bits = IntPtr.Zero;
            }

            internal void CancelDragSample(Action<bool> signal)
            {
                // Clearing the visual can block while the pointer is
                // released. DropFrame and Commit arbitrate under one lock
                // before we touch the compositor. An earlier commit stands.
                if (Period > 0) signal(false);
                Conceal();
            }

            // Cancel without allocating or reading any more desktop pixels.
            internal void Conceal()
            {
                if (!visible) return;
                Settled = true;
                visible = false;
                if (frame != null) frame.Clear();
            }

            internal void Close()
            {
                Conceal();
                if (frame != null) { frame.Dispose(); frame = null; }
                original.Close();
            }

            [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
            [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
            [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
            [StructLayout(LayoutKind.Sequential)]
            private struct DibHeader
            {
                public uint Size;
                public int Width, Height;
                public ushort Planes, BitCount;
                public uint Compression, SizeImage;
                public int XPelsPerMeter, YPelsPerMeter;
                public uint ClrUsed, ClrImportant;
            }

            [DllImport("gdi32.dll")] private static extern bool GdiFlush();
            [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref DibHeader info, uint usage,
                out IntPtr pixels, IntPtr section, uint offset);
            [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int sx, int sy, int op);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, int which);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr z, int x, int y, int w, int height, int flags);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref Point at, ref Size size, IntPtr src, ref Point origin, uint color, ref uint blend, uint flags);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr bits);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    }

    internal class TrayContext : ApplicationContext
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        internal static bool IsDarkMode()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k =
                    Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v is int) return ((int)v) == 0;
                    }
                }
            }
            catch { }
            return false;
        }

        // 开机自启动：写在 HKCU\...\Run 里，指向当前 exe
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "CodexQuotaTray";

        private static string AutoStartValue()
        {
            return "\"" + Application.ExecutablePath + "\" --background";
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k =
                    Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    if (k == null) return false;
                    object v = k.GetValue(RunValueName);
                    if (v == null) return false;
                    string current = Convert.ToString(v).Trim();
                    return string.Equals(current, AutoStartValue(), StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(current, "\"" + Application.ExecutablePath + "\"", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool SetAutoStart(bool on)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k =
                    Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (k == null) return false;
                    if (on)
                    {
                        k.SetValue(RunValueName, AutoStartValue());
                    }
                    else if (k.GetValue(RunValueName) != null)
                    {
                        k.DeleteValue(RunValueName, false);
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static ContextMenuStrip CreateNativeContextMenu()
        {
            ContextMenuStrip menu = new UiTrayMenu { ShowImageMargin = false, ShowItemToolTips = true, Font = UiTheme.UiFont(9.5f) };
            return menu;
        }

        internal static ContextMenuStrip CreateTrayMenu(Action refresh, Action display, Action exit)
        {
            ContextMenuStrip menu = CreateNativeContextMenu();
            menu.Items.Add(new ToolStripMenuItem { Name = "tray-refresh" });
            menu.Items.Add(new ToolStripMenuItem { Name = "tray-settings" });
            menu.Items.Add(new ToolStripMenuItem { Name = "tray-exit" });
            menu.Items["tray-refresh"].Click += delegate { refresh(); };
            menu.Items["tray-settings"].Click += delegate { display(); };
            menu.Items["tray-exit"].Click += delegate { exit(); };
            LocalizeTrayMenu(menu);
            return menu;
        }

        internal static void LocalizeTrayMenu(ContextMenuStrip menu)
        {
            menu.Items["tray-refresh"].Text = L.T("刷新");
            menu.Items["tray-settings"].Text = L.T("设置");
            menu.Items["tray-exit"].Text = L.T("退出");
        }

        private readonly string root;
        private readonly string logPath;
        private string nodeExe;
        private readonly AccountQueryRuntime queryRuntime;

        private readonly NotifyIcon tray;
        private readonly System.Windows.Forms.Timer uiTimer;
        private Icon currentIcon;

        // 额度提醒
        private AppSettings settings = new AppSettings();

        private AccountConnectionForm accountForm;
        private QuotaSettingsForm quotaSettingsForm;
        private readonly ReleaseUpdates releaseUpdates;
        internal readonly QuotaInsights Insights;
        private MultiAccountController multiAccounts;
        private volatile bool multiMode;
        private bool accountDiscoveryPending;
        private bool pendingDetails;
        private bool contextDisposed;
        private string multiDiscoveryError;
        private readonly AccountToastQueue accountToasts = new AccountToastQueue();
        private readonly EventWaitHandle accountsRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTrayAccountsRequest");
        private readonly EventWaitHandle settingsRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTraySettingsRequest");
        private readonly EventWaitHandle displayRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTrayDisplayRequest");
        private readonly EventWaitHandle detailsRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTrayDetailsRequest");
        private readonly EventWaitHandle exitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTrayExitRequest");
        private readonly EventWaitHandle groupTestRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "CodexQuotaTrayGroupTestRequest");

        // 自绘提醒窗与提示音
        private ToastForm toast;
        private static System.Collections.Generic.Dictionary<string, System.Media.SoundPlayer> players;
        private static System.Media.SoundPlayer fallbackToastSound;

        // 调试预览模式：绝不碰桌面快捷方式和桌面图标
        private bool noDesktopTouch;

        // 桌面图标同步
        private volatile string desktopIconKey = "";
        private string desktopIconLink;
        private volatile string windowIconKey;
        private volatile int gaugeRevision;
        private Icon windowQuotaIcon;
        private DateTime desktopLinkStampUtc;
        private string currentDesktopIco;
        private DesktopIconStorage desktopIconStorage;
        private readonly DesktopUpdateQueue desktopUpdates = new DesktopUpdateQueue();
        private readonly object logGate = new object();

        public TrayContext()
        {
            // 绿色版：数据优先放 exe 同目录（真便携）；目录不可写才退到 %APPDATA%。
            // 当前安装的 exe 本来就在 ~/.codex/quota-tray 下，所以这对老部署完全兼容。
            root = ResolveDataDir();
            releaseUpdates = new ReleaseUpdates(Application.ExecutablePath, root, Log);
            try { Directory.CreateDirectory(root); } catch { }
            logPath = Path.Combine(root, "tray.log");
            // Set a stable process identity before creating any tray or settings window.
            if (!Program.UseLiveTaskbarIcon()) Log("无法设置任务栏标识，Windows 可能沿用快捷方式图标。");
            settings = AppSettings.Load(root);
            Insights = new QuotaInsights(root, Log);
            UiTheme.Set(settings.theme);
            if (IsAutoStartEnabled()) SetAutoStart(true);
            ApplyLanguageSetting();
            PrepareCodexPath();
            if (settings.HasCodex || AccountConnectionForm.HasBindingStore()) nodeExe = FindNode(settings.codexPath);
            queryRuntime = new AccountQueryRuntime(settings.codexPath, nodeExe,
                delegate { return CodexFinder.FindPackagedCli() ?? CodexFinder.Find(); }, FindNode);

            tray = new NotifyIcon();
            tray.Visible = true;
            tray.Icon = DrawIcon(0, 0, false);
            currentIcon = tray.Icon;
            tray.Text = ClampTray(L.T("未绑定任何账号"));

            var menu = CreateTrayMenu(
                delegate { if (multiAccounts != null) multiAccounts.ReloadAndRefresh(); else RestartMultiAccounts(); },
                delegate { ShowSettingsPage(); }, Shutdown);
            trayMenu = (UiTrayMenu)menu;
            ApplyLanguage();

            menu.Opening += delegate { HideQuotaTip(); };
            tray.ContextMenuStrip = menu;
            ((UiTrayMenu)menu).Track(tray);

            // 调试用：--preview-menu <png> 把右键菜单展开并截图，检查深色下的对比度
            string[] menuArgv = Environment.GetCommandLineArgs();
            if (menuArgv.Length > 2 && menuArgv[1] == "--preview-menu")
            {
                string shotPath = menuArgv[2];
                System.Windows.Forms.Timer t1 = new System.Windows.Forms.Timer();
                t1.Interval = 500;
                t1.Tick += delegate
                {
                    t1.Stop();
                    menu.Show(new Point(220, 220));
                    System.Windows.Forms.Timer t2 = new System.Windows.Forms.Timer();
                    t2.Interval = 600;
                    t2.Tick += delegate
                    {
                        t2.Stop();
                        try
                        {
                            Rectangle r = menu.Bounds;
                            r.Inflate(12, 12);
                            int x = Math.Max(0, r.Left), y = Math.Max(0, r.Top);
                            int w = Math.Min(r.Width, 1600), h = Math.Min(r.Height, 1200);
                            using (var bmp = new Bitmap(w, h))
                            using (var g = Graphics.FromImage(bmp))
                            {
                                g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                                bmp.Save(shotPath, ImageFormat.Png);
                            }
                        }
                        catch { }
                        ExitThread();
                    };
                    t2.Start();
                };
                t1.Start();
            }

            // 双击图标 = 刷新
            tray.DoubleClick += delegate { if (multiAccounts != null) multiAccounts.RefreshAll(); else RestartMultiAccounts(); };

            Log(StartupMessage(nodeExe));

            string[] argv = Environment.GetCommandLineArgs();

            // 第一次运行时自动建桌面快捷方式（绿色版的"开箱即用"）：
            // 仅成功后标记首次运行，删除后可从通用设置重新创建。
            string firstRunMark = Path.Combine(root, ".first-run-done");
            // 预览模式跑在临时目录里，绝不能让桌面快捷方式指过去
            noDesktopTouch = argv.Length > 1 && argv[1] == "--preview-menu";
            if (!noDesktopTouch && !File.Exists(firstRunMark))
            {
                if (EnsureDesktopShortcut(false))
                {
                    ShowBalloon(L.T("额度显示器已就绪"), L.T("悬停查看额度，双击刷新，右键打开菜单。"));
                    try { File.WriteAllText(firstRunMark, DateTime.Now.ToString("s")); }
                    catch (IOException e) { Log("首次运行标记未写入：" + e.Message); }
                    catch (UnauthorizedAccessException e) { Log("首次运行标记未写入：" + e.Message); }
                }
            }

            // 开机/重启时先看上次的桌面图标还能不能直接用：
            // 数值没变就不重画、不改快捷方式、不通知 Shell，桌面一个像素都不动。
            LoadDesktopIconState();
            if (!noDesktopTouch)
            {
                Feedback = new FeedbackJournal(FeedbackJournal.Root, true);
                Feedback.Record("startup", "", true, null);
                feedbackDelivery = new FeedbackDelivery(FeedbackJournal.Root);
                feedbackDelivery.RecordEvent = Feedback.RecordDelivery;
                feedbackDelivery.Start();
                RestartMultiAccounts();
            }

            uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Interval = 1000;
            uiTimer.Tick += delegate
            {
                if (exitRequest.WaitOne(0)) { Shutdown(); return; }
                if (settings.ReadBlocked && settings.RetryRead(root))
                {
                    UiTheme.Set(settings.theme);
                    ApplyLanguageSetting();
                    PrepareCodexPath();
                    nodeExe = FindNode(settings.codexPath);
                    queryRuntime.Configure(settings.codexPath, nodeExe);
                    ApplyLanguage();
                    if (!noDesktopTouch) RestartMultiAccounts();
                    if (quotaSettingsForm != null && !quotaSettingsForm.IsDisposed) quotaSettingsForm.Reload();
                }
                if (multiAccounts != null) multiAccounts.Pump();
                if (accountsRequest.WaitOne(0)) ShowAccountConnections();
                if (settingsRequest.WaitOne(0)) ShowSettingsPage();
                if (displayRequest.WaitOne(0)) ShowDisplaySettings();
                if (groupTestRequest.WaitOne(0) && multiAccounts != null) multiAccounts.RunGroupUiTest();
                if (detailsRequest.WaitOne(0)) pendingDetails = true;
                if (pendingDetails && !accountDiscoveryPending)
                {
                    pendingDetails = false;
                    if (multiMode) multiAccounts.ShowAllDetails(); else ShowSettingsPage("accounts");
                }
                PumpAccountToasts();
                if (!noDesktopTouch)
                {
                    if (releaseUpdates.AcceptSilentExitIfIdle(!AutomaticUpdates || IsUiBusyForUpdate())) { Shutdown(); return; }
                    PumpPins();
                    PumpReleaseUpdates();
                }
            };
            uiTimer.Start();
            if (!noDesktopTouch)
            {
                ConsumeUpdatedNotice();
                releaseUpdates.Check(false);
            }

            if (argv.Length > 1 && argv[1] == "--connect-accounts") accountsRequest.Set();
            if (argv.Length == 1 || (argv.Length > 1 && argv[1] == "--settings")) settingsRequest.Set();
            if (argv.Length > 1 && argv[1] == "--display-settings") displayRequest.Set();
            if (argv.Length > 1 && argv[1] == "--quota-details") detailsRequest.Set();
            if (argv.Length > 1 && argv[1] == "--test-group-ui") groupTestRequest.Set();
        }

        private void ShowDisplaySettings() { ShowSettingsPage("display"); }
        private void ConsumeUpdatedNotice()
        {
            bool patch;
            Version updated = ReleaseUpdates.ConsumeUpdatedVersion(root, Assembly.GetExecutingAssembly().GetName().Version, out patch);
            if (updated == null) return;
            accountToasts.Enqueue(null, L.T("额度显示器"), patch ? L.T("补丁已安装") : L.F("已更新到 {0}", Program.ProductVersion), NoSound, updateNotice: true);
        }
        private bool IsUiBusyForUpdate()
        {
            if ((quotaSettingsForm != null && !quotaSettingsForm.IsDisposed) ||
                (accountForm != null && !accountForm.IsDisposed) ||
                (trayMenu != null && trayMenu.PopupVisible) ||
                (tray != null && tray.ContextMenuStrip != null && tray.ContextMenuStrip.Visible) ||
                (quotaTip != null && !quotaTip.IsDisposed && quotaTip.Visible) ||
                (toast != null && !toast.IsDisposed)) return true;
            foreach (Form form in Application.OpenForms)
                if (form != null && !form.IsDisposed && form.Visible) return true;
            return false;
        }
        // A private beta can discover stable releases without silently leaving the beta.
        private bool AutomaticUpdates { get { return !settings.ReadBlocked && !Program.IsBeta && settings.autoUpdate; } }

        private void PumpReleaseUpdates()
        {
            releaseUpdates.Check(false);
            releaseUpdates.StartAutoDownload(AutomaticUpdates);
            bool uiBusy = IsUiBusyForUpdate();
            releaseUpdates.RecheckBeforeAutoInstall(AutomaticUpdates, uiBusy);
            if (releaseUpdates.TryAutoInstall(AutomaticUpdates, uiBusy)) return;
            if (!AutomaticUpdates)
            {
                Version found = releaseUpdates.TakeNotification();
                if (found == null) return;
                try
                {
                    if (found.ToString() == Program.DisplayVersion) ShowBalloon(L.T("额度显示器"), L.T("有可用补丁"));
                    else ShowBalloon(L.T("有新版本"), L.F("最新版本 {0}", found));
                }
                catch (Exception error) { Log("版本通知失败：" + error.Message); }
            }
        }
        internal void RefreshSettingsAccounts()
        {
            if (quotaSettingsForm != null && !quotaSettingsForm.IsDisposed) quotaSettingsForm.RefreshAccounts();
            RefreshConnectionForm();
        }

        internal FeedbackJournal Feedback;
        private FeedbackDelivery feedbackDelivery;
        private Func<string,string> FeedbackSubmit()
        {
            if (feedbackDelivery == null || !feedbackDelivery.CanSubmit) return null;
            return delegate(string body) {
                feedbackDelivery.Enqueue(body);
                return L.T("已保存，两端在线时自动发送。");
            };
        }

        private void RefreshConnectionForm()
        {
            if (accountForm == null || accountForm.IsDisposed) return;
            if (multiAccounts == null)
            {
                if (multiDiscoveryError != null) accountForm.SyncBindings(null, multiDiscoveryError);
                return;
            }
            accountForm.SyncBindings(multiAccounts.BindingSnapshot, multiDiscoveryError);
            accountForm.SyncQuotaRefresh(multiAccounts.RefreshStatus, multiAccounts.SettingsAccounts());
        }
        internal void ShowSettingsPage(string page = null)
        {
            releaseUpdates.Check(false);
            if (quotaSettingsForm != null && !quotaSettingsForm.IsDisposed)
            {
                if (page != null) quotaSettingsForm.Navigate(page);
                UiTheme.Present(quotaSettingsForm);
                return;
            }
            var actions = new SettingsActions { Insights = Insights };
            if (Feedback != null)
            {
                actions.FeedbackSnapshot = Feedback.Preview;
                if (Program.IsBeta) actions.BetaFeedbackSnapshot = delegate { return Feedback.BetaPreview(root); };
                actions.SubmitFeedback = FeedbackSubmit();
            }
            actions.PreferencesChanged = delegate
            {
                HideQuotaTip();
                if (multiAccounts != null) multiAccounts.ApplyLanguage();
            };
            AccountRefreshStatus refreshWithoutController = AccountRefreshStatus.Idle;
            actions.Read = delegate {
                return new SettingsSnapshot { Accounts = multiAccounts == null ? new System.Collections.Generic.List<SettingsAccount>() : multiAccounts.SettingsAccounts(),
                    AccountsLoading = accountDiscoveryPending, DesktopSlot = multiAccounts == null ? "auto" : multiAccounts.DesktopPreference,
                    CodexMissing = !queryRuntime.HasKnownHelper, AccountReadError = multiDiscoveryError,
                    AccountRefresh = multiAccounts == null ? refreshWithoutController : multiAccounts.RefreshStatus,
                    Language = settings.language, Theme = settings.theme, DefaultNotifyLevel = settings.notifyLevel,
                    NotifySound = settings.notifySound, NotifyVolume = settings.notifyVolume,
                    DefaultDailyPace = settings.dailyPaceDefault,
                    DefaultResetCredit = settings.resetCreditDefault,
                    AutoUpdate = settings.autoUpdate, AutoStart = IsAutoStartEnabled() };
            };
            actions.ConnectAccounts = delegate { ShowAccountConnections(); };
            actions.RefreshAll = delegate
            {
                if (multiAccounts == null) RestartMultiAccounts();
                if (multiAccounts != null) multiAccounts.RefreshAll();
                else refreshWithoutController = new AccountRefreshStatus(AccountRefreshPhase.Failed,
                    multiDiscoveryError == null ? "not_connected" : "query_runtime_unavailable");
            };
            actions.LocateCodex = delegate { ShowLocateDialog(); };
            actions.CreateShortcut = delegate { if (multiMode && multiAccounts != null) multiAccounts.CreateDesktopShortcut(); else EnsureDesktopShortcut(true); };
            actions.Exit = delegate { Shutdown(); };
            actions.SaveDisplay = delegate(string[] slots, string desktop) { return multiAccounts != null && multiAccounts.SaveDisplay(slots, desktop); };
            actions.SetAccountLevel = ApplyAccountNotifyLevel;
            actions.ApplyGlobalLevel = ApplyGlobalNotifyLevel;
            actions.ApplyGlobalDailyPace = delegate(bool enabled)
            {
                if (!settings.ApplyGlobalDailyPace(root, enabled)) return false;
                if (!enabled) accountToasts.RemoveDailyPace(null);
                return true;
            };
            actions.SetAccountDailyPace = delegate(string slot, bool enabled)
            {
                if (!settings.SetAccountDailyPace(root, slot, enabled)) return false;
                if (!enabled) accountToasts.RemoveDailyPace(slot);
                return true;
            };
            actions.ApplyGlobalResetCredit = delegate(bool enabled)
            {
                if (!settings.ApplyGlobalResetCredit(root, enabled)) return false;
                if (!enabled) accountToasts.RemoveVouchers(null);
                return true;
            };
            actions.SetAccountResetCredit = delegate(string slot, bool enabled)
            {
                if (!settings.SetAccountResetCredit(root, slot, enabled)) return false;
                if (!enabled) accountToasts.RemoveVouchers(slot);
                return true;
            };
            actions.SetNotifySound = delegate(bool enabled)
            {
                if (!settings.SetNotifySound(root, enabled)) return false;
                if (!enabled) StopToastSound();
                return true;
            };
            actions.SetNotifyVolume = delegate(int volume)
            {
                if (!settings.SetNotifyVolume(root, volume)) return false;
                if (volume == 0) StopToastSound();
                return true;
            };
            actions.TestNotifyVolume = delegate(int volume) { PlayNotifySample(root, volume, Log); };
            actions.TrySetLanguage = delegate(string language)
            {
                if (!SetLanguage(language)) return false;
                QuotaSettingsForm target = quotaSettingsForm;
                if (target != null && !target.IsDisposed && target.IsHandleCreated)
                    target.BeginInvoke((Action)delegate { if (!target.IsDisposed) target.Reload(); });
                return true;
            };
            actions.TrySetTheme = delegate(string theme)
            {
                string old = settings.theme;
                settings.theme = UiTheme.Normalize(theme);
                if (!settings.Save(root)) { settings.theme = old; return false; }
                UiTheme.Set(settings.theme);
                return true;
            };
            actions.RetryFailedAccounts = delegate { return multiAccounts != null && multiAccounts.RetryFailedAccounts(); };
            actions.SetAutoStart = delegate(bool enabled) { return SetAutoStart(enabled); };
            actions.SetAutoUpdate = delegate(bool enabled) { return settings.SetAutoUpdate(root, enabled); };
            actions.ReadUpdate = delegate { return releaseUpdates.State; };
            actions.CheckUpdate = delegate { releaseUpdates.Check(true); };
            actions.ApplyUpdate = releaseUpdates.Install;
            quotaSettingsForm = new QuotaSettingsForm(actions, settings.ResolveSettingsPage(page));
            if (windowQuotaIcon != null) quotaSettingsForm.Icon = windowQuotaIcon;
            BindTaskbarIcon(quotaSettingsForm);
            quotaSettingsForm.FormClosed += delegate(object sender, FormClosedEventArgs e)
            {
                settings.RememberSettingsPage(root, ((QuotaSettingsForm)sender).CurrentPage);
                quotaSettingsForm = null;
            };
            UiTheme.Present(quotaSettingsForm);
        }

        private void ShowAccountConnections()
        {
            if (accountForm != null && !accountForm.IsDisposed)
            {
                UiTheme.Present(accountForm);
                return;
            }
            try
            {
                if (nodeExe == null) nodeExe = FindNode(settings.codexPath);
                accountForm = new AccountConnectionForm(nodeExe, settings.codexPath, root,
                    null, queryRuntime,
                    delegate(string slot) { return multiAccounts != null && multiAccounts.RequestAccountCheck(slot); });
                if (windowQuotaIcon != null) accountForm.Icon = windowQuotaIcon;
                BindTaskbarIcon(accountForm);
                if (quotaSettingsForm != null && quotaSettingsForm.Visible) accountForm.Owner = quotaSettingsForm;
                accountForm.InitialSetup = !settings.bindingSetupDone;
                accountForm.Feedback = Feedback;
                if (Feedback != null) accountForm.FeedbackRequested += delegate
                {
                    bool beta = BetaConsent.UseBetaFeedback;
                    FeedbackForm.ShowFor(accountForm, beta ? Feedback.BetaPreview(root) : Feedback.Preview(), FeedbackSubmit(), beta);
                };
                accountForm.RetryBindingsRequested += delegate {
                    multiDiscoveryError = null;
                    accountDiscoveryPending = true;
                    if (multiAccounts == null)
                    {
                        RestartMultiAccounts();
                        if (multiAccounts == null && multiDiscoveryError == null)
                            accountForm.SyncBindings(new ConnectedSlot[0], null);
                    }
                    else { multiAccounts.ReloadCandidates(); PublishAccountStatus(); }
                };
                RefreshConnectionForm();
                accountForm.BindingInvalidated += delegate(string slot)
                {
                    HideQuotaTip();
                    if (multiAccounts != null) multiAccounts.InvalidateBinding(slot, false);
                };
                accountForm.BindingChanged += delegate { if (multiAccounts != null) multiAccounts.ReloadBindings(); else RestartMultiAccounts(); };
                accountForm.CandidatesChanged += delegate
                {
                    if (multiAccounts != null) multiAccounts.ReloadCandidates();
                    else RestartMultiAccounts();
                };
                accountForm.LocateRequested += delegate { ShowLocateDialog(true); };
                accountForm.FormClosed += delegate
                {
                    bool reconcile = accountForm.BindingListDirty;
                    accountForm = null;
                    if (contextDisposed || !reconcile) return;
                    if (multiAccounts != null) multiAccounts.ReloadCandidates();
                    else if (AccountConnectionForm.HasBindingStore()) RestartMultiAccounts();
                };
                UiTheme.Present(accountForm);
            }
            catch
            {
                ShowBalloon(L.T("账号连接"), L.T("无法打开账号连接，请重试。"));
            }
        }

        private QuotaLedger quotaHistory;
        private void RestartMultiAccounts()
        {
            if (settings.ReadBlocked)
            {
                accountDiscoveryPending = false;
                multiDiscoveryError = "暂时无法读取设置，正在自动重试。";
                PublishAccountStatus();
                return;
            }
            multiDiscoveryError = null;
            if (multiAccounts != null)
            {
                SetMultiMode(false);
                try { multiAccounts.Dispose(); } catch { }
                multiAccounts = null;
            }
            if (!AccountConnectionForm.HasBindingStore())
            {
                MultiDiscoveryComplete();
                // As with a verified empty list, retire a restored gauge.
                // An inaccessible binding store never enters this branch.
                SyncMultiDesktop(null);
                return;
            }
            accountDiscoveryPending = true;
            if (nodeExe == null) nodeExe = FindNode(settings.codexPath);
            try
            {
                if (quotaHistory == null) quotaHistory = new QuotaLedger(root);
                multiAccounts = new MultiAccountController(this, root, nodeExe, settings.codexPath, settings, tray.ContextMenuStrip, queryRuntime, quotaHistory);
                multiAccounts.AccountAliasFor = Insights.Alias;
                multiAccounts.HideAddressFor = id => Insights.Preferences(id).HideAddress;
            }
            catch
            {
                ReportMultiDiscoveryFailure();
            }
        }

        private string AccountStatusKey()
        {
            if (accountDiscoveryPending) return "正在读取本地绑定…";
            return multiDiscoveryError ?? "未绑定任何账号";
        }

        private void PublishAccountStatus()
        {
            if (!multiMode) tray.Text = ClampTray(L.T(AccountStatusKey()) +
                (queryRuntime.HasKnownHelper ? "" : "\n" + L.T("未识别到 Codex")));
            RefreshSettingsAccounts();
        }

        internal void MultiDiscoveryComplete()
        {
            accountDiscoveryPending = false;
            multiDiscoveryError = null;
            if (multiMode && !settings.bindingSetupDone) { settings.bindingSetupDone = true; settings.Save(root); }
            PublishAccountStatus();
        }

        internal void ReportMultiDiscoveryFailure(bool runtimeUnavailable = false, string reason = null)
        {
            accountDiscoveryPending = false;
            multiDiscoveryError = runtimeUnavailable ? "额度查询组件暂不可用，正在自动重试。" :
                reason == "storage_error" || reason == "unsafe_path" ? "本地绑定文件无法读取，请检查文件权限后重试。" :
                reason == "busy" || reason == "account_busy" || reason == "store_busy" ? "本地绑定正在使用中，请稍后重试。" :
                "无法读取本地绑定，请手动刷新。";
            PublishAccountStatus();
        }

        private void PumpAccountToasts()
        {
            AccountToastEntry next = accountToasts.Take(toast != null && !toast.IsDisposed);
            if (next == null) return;
            string title = next.Slot == null && !next.UpdateNotice ? next.Label + " · " + L.T("额度提醒") : next.Label;
            if (next.Pending != null && !next.Pending.CanShow(DateTimeOffset.UtcNow))
            {
                next.Pending.Cancel();
                return;
            }
            if (Insights != null) Insights.PreparePopup(next.IdentityKey, ref title, ref next.EmailMask);
            Action enteredWorkArea = null;
            if (DisplayPolicy.ValidSlot(next.Slot))
                enteredWorkArea = delegate
                {
                    if (next.Pending != null) next.Pending.Confirm(DateTimeOffset.UtcNow);
                    if (next.SaveSuspended != null) next.SaveSuspended(false);
                    Log("quota-toast-shown " + next.Slot + " " + next.Kind + " " +
                        (next.LongWindow.HasValue ? (next.LongWindow.Value ? "long" : "short") : "account"));
                };
            ShowToast(title, next.Body, next.Sound, next.Slot, next.EmailMask, next.DailyPaceRemaining, next.UpdateNotice,
                next.Activity, enteredWorkArea, next.Pending);
        }

        internal void SetMultiMode(bool enabled, bool preservePendingToasts = false)
        {
            multiMode = enabled;
            if (enabled) MultiDiscoveryComplete();
            if (!enabled)
            {
                SetMultiTrayAvailable(false);
                if (!preservePendingToasts) accountToasts.Clear();
            }
        }

        internal void SetMultiTrayAvailable(bool available) { tray.Visible = !available; }

        // Decode the two windows independently. A missing cutoff is not a missing balance.
        internal static ConnectionReply ReadAccountReply(string json)
        {
            var serializer = new JavaScriptSerializer();
            var fields = serializer.DeserializeObject(json) as IDictionary<string, object>;
            if (fields == null) return null;
            WindowInfo primary = ReadWindow(fields, "primary");
            WindowInfo secondary = ReadWindow(fields, "secondary");
            fields.Remove("additional");
            var reply = serializer.ConvertToType<ConnectionReply>(fields);
            reply.primary = primary;
            reply.secondary = secondary;
            return reply;
        }

        private static WindowInfo ReadWindow(IDictionary<string, object> fields, string name)
        {
            object data;
            if (!fields.TryGetValue(name, out data)) return null;
            fields.Remove(name);
            var window = data as IDictionary<string, object>;
            if (window == null) return null;
            object deadline;
            var parsed = new WindowInfo();
            if (!ReadNumber(window, "used", out parsed.used) || !ReadNumber(window, "windowMins", out parsed.windowMins) ||
                (window.TryGetValue("resetsAt", out deadline) && deadline != null && !ReadNumber(window, "resetsAt", out parsed.resetsAt)))
                return null;
            return ValidMultiWindow(parsed) ? parsed : null;
        }

        private static bool ReadNumber(IDictionary<string, object> fields, string key, out double number)
        {
            number = 0;
            object value;
            if (!fields.TryGetValue(key, out value) || value == null || value is bool) return false;
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            return Double.TryParse(Convert.ToString(value, culture), System.Globalization.NumberStyles.Float, culture, out number);
        }

        private static bool ValidMultiWindow(WindowInfo value)
        {
            return value != null && !double.IsNaN(value.used) && !double.IsInfinity(value.used) && value.used >= 0 && value.used <= 100 &&
                !double.IsNaN(value.windowMins) && !double.IsInfinity(value.windowMins) && value.windowMins > 0 &&
                !double.IsNaN(value.resetsAt) && !double.IsInfinity(value.resetsAt) && value.resetsAt >= 0 && value.resetsAt <= 253402300799;
        }

        private static void MultiWindows(ConnectionReply reply, out WindowInfo shortWindow, out WindowInfo longWindow)
        {
            shortWindow = null;
            longWindow = null;
            if (reply == null || !reply.ok) return;
            foreach (WindowInfo value in new WindowInfo[] { reply.primary, reply.secondary, reply.additional })
            {
                if (!ValidMultiWindow(value)) continue;
                if (QuotaWindow.IsLong(value.windowMins))
                {
                    if (PreferWindow(value, longWindow, true)) longWindow = value;
                }
                else if (PreferWindow(value, shortWindow, false)) shortWindow = value;
            }
        }

        private static bool PreferWindow(WindowInfo next, WindowInfo previous, bool longer)
        {
            if (previous == null) return true;
            if (next.used != previous.used) return next.used > previous.used;
            return longer ? next.windowMins > previous.windowMins : next.windowMins < previous.windowMins;
        }

        internal static ConnectionReply NormalizeMultiReply(ConnectionReply reply)
        {
            WindowInfo shortWindow, longWindow;
            MultiWindows(reply, out shortWindow, out longWindow);
            WindowInfo extra = null;
            if (reply != null && reply.ok)
                foreach (WindowInfo candidate in new[] { reply.primary, reply.secondary, reply.additional })
                    if (ValidMultiWindow(candidate) && candidate != shortWindow && candidate != longWindow &&
                        (shortWindow == null || longWindow == null)) { extra = candidate; break; }
            return new ConnectionReply
            {
                @event = "result", ok = shortWindow != null || longWindow != null,
                slot = reply == null ? null : reply.slot,
                identity = reply == null ? null : reply.identity,
                planFromBinding = reply != null && reply.planFromBinding,
                genericPro = reply != null && reply.genericPro,
                at = reply == null ? 0 : reply.at,
                primary = shortWindow, secondary = longWindow, additional = extra,
                resetCredits = reply == null ? null : reply.resetCredits,
                code = shortWindow == null && longWindow == null ? "no_quota_data" : null
            };
        }

        private static string ReplyPlan(ConnectionReply reply)
        {
            return reply == null || reply.identity == null ? null : reply.identity.plan;
        }

        private static bool IsProGaugePlan(string plan)
        {
            return PlanNames.Normalize(plan).StartsWith("pro_", StringComparison.Ordinal);
        }

        internal static bool IsMirroredMultiGauge(ConnectionReply reply)
        {
            if (!IsProGaugePlan(ReplyPlan(reply))) return false;
            WindowInfo shortWindow, longWindow;
            MultiWindows(reply, out shortWindow, out longWindow);
            return (shortWindow == null) != (longWindow == null);
        }

        internal static Icon MakeMultiIcon(ConnectionReply reply)
        {
            WindowInfo shortWindow, longWindow;
            MultiWindows(reply, out shortWindow, out longWindow);
            if (shortWindow == null && longWindow == null) return DrawIcon(0, 0, false);
            if (shortWindow == null || longWindow == null)
                return DrawSingleIcon((shortWindow ?? longWindow).used, true, IsProGaugePlan(ReplyPlan(reply)), true);
            return DrawIcon(shortWindow.used, longWindow.used, true, true);
        }

        internal static Bitmap RenderMultiTrayGauge(ConnectionReply reply, int size)
        {
            WindowInfo shortWindow, longWindow;
            MultiWindows(reply, out shortWindow, out longWindow);
            if (shortWindow == null && longWindow == null) return RenderTrayGauge(size, 0, 0, false);
            if (shortWindow == null || longWindow == null)
                return RenderSingleGauge(size, (shortWindow ?? longWindow).used, true, true, IsProGaugePlan(ReplyPlan(reply)), true);
            return RenderTrayGauge(size, shortWindow.used, longWindow.used, true, true);
        }

        internal static string MultiCountdown(double reset)
        {
            if (double.IsNaN(reset) || double.IsInfinity(reset) || reset <= 0 || reset > 253402300799) return "?";
            if (reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return QuotaWindowText.Text("核对中", "確認中", "checking");
            string text = CountdownTray(reset);
            return L.Lang == "zh" ? text.Replace("后恢复", "后").Replace(" ", "") : text;
        }

        internal static string MultiTooltipCountdown(double reset)
        {
            if (double.IsNaN(reset) || double.IsInfinity(reset) || reset <= 0 || reset > 253402300799) return L.Lang == "zh" ? L.T("恢复时间未知") : CountdownTray(0);
            if (reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return QuotaWindowText.Text("已到恢复时间，正在核对", "リセットを確認中", "Checking reset");
            return L.Lang == "zh" ? Countdown(reset) : CountdownTray(reset);
        }

        internal static string QuotaLastSuccess(DateTime at)
        {
            return L.T("最后成功") + " " + (at == DateTime.MinValue ? L.T("暂无") : at.ToString("MM-dd HH:mm"));
        }

        internal static string QuotaReadStatus(string error)
        {
            if (error == "query_runtime_unavailable") return L.T("额度查询组件暂不可用，正在自动重试。");
            if (error == "network_unavailable") return L.T("网络未连接");
            if (error == "awaiting_reconnect") return L.T("等待刷新额度");
            if (error == "refresh_delayed") return L.T("额度尚未更新");
            if (error == "window_expired") return L.T("等待确认重置");
            if (error == "window_unavailable") return L.T("暂未读到该额度");
            return L.T("更新失败");
        }

        internal static string QuotaWindowLastRead(string error, DateTime lastSuccess)
        {
            return L.T("上次额度") + " · " + QuotaReadStatus(error) + " · " + QuotaLastSuccess(lastSuccess);
        }

        internal static bool KeepCachedQuotaDetails(string error)
        {
            return error == "server_error" || error == "timeout" || error == "rate_limited" || error == "codex_transport_closed" ||
                error == "network_unavailable" || error == "awaiting_reconnect" || error == "refresh_delayed" || error == "window_unavailable";
        }

        internal static bool CanShowCachedCountdown(WindowInfo window, string error)
        {
            return window != null && KeepCachedQuotaDetails(error) &&
                window.resetsAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && window.resetsAt <= 253402300799d;
        }

        internal static bool SuggestCheckingNetwork(string error)
        {
            return error == "server_error" || error == "timeout" || error == "network_unavailable" || error == "awaiting_reconnect";
        }

        internal static string QuotaNetworkWarning(DateTime lastSuccess, bool cached)
        {
            if (!cached) return L.T("刷新失败 · 请检查网络");
            string time = lastSuccess == DateTime.MinValue ? L.T("暂无") :
                lastSuccess.ToString(lastSuccess.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");
            return L.F("刷新失败 · 请检查网络 · 上次额度 {0}", time);
        }

        internal static string QuotaFailureFootnote(string error, DateTime lastSuccess, bool cached, string phase, string reasonOverride = null)
        {
            string text = L.T(cached ? "本轮查询失败，显示上次额度" : "额度查询失败");
            string reason = reasonOverride ?? (error == "timeout" ? L.T("额度查询超时") : error == "rate_limited" ? L.T("额度查询暂时受限") :
                error == "server_error" ? L.T(phase == "identity_before" || phase == "identity_after" ? "账号核对失败" : "额度服务暂不可用") :
                QuotaReadStatus(error));
            if (reason != L.T("更新失败")) text += " · " + reason;
            return text + (SuggestCheckingNetwork(error) ? " · " + L.T("请检查网络") : "") + " · " + QuotaLastSuccess(lastSuccess);
        }

        internal void SyncMultiDesktop(ConnectionReply reply)
        {
            WindowInfo shortWindow, longWindow;
            MultiWindows(reply, out shortWindow, out longWindow);
            UpdateDesktopIcon(shortWindow == null ? -1 : shortWindow.used, longWindow == null ? -1 : longWindow.used, ReplyPlan(reply));
        }

        internal void ShowMultiToasts(string slot, IList<AccountToastEntry> alerts, QuotaToastReading shortReading,
            QuotaToastReading longReading, bool vouchersEmpty, QuotaToastReading extra = null, QuotaToastReading daily = null)
        {
            accountToasts.AddAccountSample(slot, alerts, shortReading, longReading, vouchersEmpty, extra, daily);
        }

        internal void SuspendPendingQuotaToasts(string slot, bool? longWindow = null) { accountToasts.SuspendQuota(slot, longWindow); }
        internal void RemovePendingAccountToasts(string slot) { accountToasts.Remove(slot); }
        internal void UpdatePendingPlan(string slot, string plan) { accountToasts.UpdatePlan(slot, plan); }

        private UiQuotaTip quotaTip;
        private UiTrayMenu trayMenu;
        // 右键菜单优先：菜单开着的时候不弹悬停提示，否则提示窗口会把菜单顶掉。
        internal bool QuotaTipBlockedByMenu()
        {
            return trayMenu != null && trayMenu.PopupVisible;
        }
        internal static string QuotaRemainingText(double used)
        {
            return QuotaWindow.RoundsToZeroRemaining(used) ? L.T("剩余不足 1%") : L.F("剩余 {0}%", QuotaWindow.Remaining(used));
        }

        internal static QuotaTipLine[] BuildQuotaTipLines(ConnectionReply reply, string error, DateTime lastSuccess,
            QuotaActivities activities = null, QuotaWindowFreshness freshness = null, string failedPhase = null,
            int failureCount = MultiAccountController.RefreshFailureNoticeThreshold)
        {
            var rows = new System.Collections.Generic.List<QuotaTipLine>();
            bool failed = error != null && error != "not_checked";
            if (reply != null)
            {
                bool longExhausted = false;
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                    if (w != null && QuotaWindow.IsLong(w.windowMins) && QuotaWindow.IsExhausted(w.used) &&
                        (failed || freshness == null || freshness.LongError == null))
                        longExhausted = true;
                foreach (WindowInfo w in new WindowInfo[] { reply.primary, reply.secondary })
                {
                    if (w == null) continue;
                    bool isLong = QuotaWindow.IsLong(w.windowMins);
                    string windowError = freshness == null ? null : freshness.ErrorFor(isLong);
                    bool keepDetails = CanShowCachedCountdown(w, failed ? error : windowError);
                    bool historical = !failed && windowError != null && !keepDetails;
                    bool showDetails = keepDetails || (!failed && !historical);
                    rows.Add(new QuotaTipLine
                    {
                        Label = QuotaWindowText.Title(w),
                        Remaining = QuotaWindow.Remaining(w.used),
                        RoundedZero = QuotaWindow.RoundsToZeroRemaining(w.used),
                        Detail = showDetails ? MultiTooltipCountdown(w.resetsAt) :
                            historical ? QuotaWindowLastRead(windowError, freshness.LastSuccessFor(isLong)) : null,
                        Superseded = !historical && !isLong && longExhausted,
                        Historical = historical,
                        Activity = showDetails && activities != null ? activities.For(isLong) : null
                    });
                }
            }
            if (failed && rows.Count > 0 && failureCount > 0 && failureCount < MultiAccountController.RefreshFailureNoticeThreshold)
            {
                foreach (var row in rows)
                    if (row.Detail == null) row.Detail = QuotaLastSuccess(lastSuccess);
            }
            if (failed && failureCount >= MultiAccountController.RefreshFailureNoticeThreshold)
            {
                bool cached = rows.Count > 0;
                string time = lastSuccess == DateTime.MinValue ? L.T("暂无") :
                    lastSuccess.ToString(lastSuccess.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");
                string notice = SuggestCheckingNetwork(error)
                    ? QuotaNetworkWarning(lastSuccess, cached)
                    : (cached ? L.F("查询失败 · 上次额度 {0}", time) : L.T("额度查询失败"));
                rows.Add(new QuotaTipLine { Label = notice,
                    Remaining = -1, Warning = true, AccessibleText = QuotaFailureFootnote(error, lastSuccess, cached, failedPhase) });
            }
            return rows.ToArray();
        }
        internal bool ShowQuotaTip(NativeTrayIcon icon, string header, ConnectionReply reply, string error, DateTime lastSuccess,
            int? dailyPaceRemaining = null, QuotaActivities activities = null, QuotaWindowFreshness freshness = null,
            string failedPhase = null, int failureCount = MultiAccountController.RefreshFailureNoticeThreshold)
        {
            if (QuotaTipBlockedByMenu()) return true;
            try
            {
                QuotaTipLine[] rows = BuildQuotaTipLines(reply, error, lastSuccess, activities, freshness, failedPhase, failureCount);
                if (rows.Length == 0) { HideQuotaTip(); return true; }
                if (quotaTip == null || quotaTip.IsDisposed) quotaTip = new UiQuotaTip();
                quotaTip.Present(icon, header, rows, null, dailyPaceRemaining);
                return true;
            }
            catch
            {
                // Fall back to the native tooltip rather than losing hover info.
                if (quotaTip != null) { try { quotaTip.Dispose(); } catch { } quotaTip = null; }
                return false;
            }
        }
        internal void HideQuotaTip() { if (quotaTip != null && !quotaTip.IsDisposed) quotaTip.Dismiss(); }
        internal bool RefreshQuotaTip(NativeTrayIcon icon, string header, ConnectionReply reply, string error, DateTime lastSuccess,
            int? dailyPaceRemaining = null, QuotaActivities activities = null, QuotaWindowFreshness freshness = null,
            string failedPhase = null, int failureCount = MultiAccountController.RefreshFailureNoticeThreshold)
        {
            if (quotaTip == null || quotaTip.IsDisposed || !quotaTip.PrepareRefresh(icon)) return true;
            return ShowQuotaTip(icon, header, reply, error, lastSuccess, dailyPaceRemaining, activities, freshness, failedPhase, failureCount);
        }

        internal void EnsureMultiShortcut(ConnectionReply reply)
        {
            if (EnsureDesktopShortcut(true))
            {
                desktopIconKey = "";
                SyncMultiDesktop(reply);
                ShowBalloon(L.T("已创建"), L.T("桌面快捷方式已就位，图标会跟着额度变化。"));
            }
        }

        // ---------- 找 Codex ----------
        // 已经认过的路径还在就直接用；配置里没有就先自动找一个，找不到再等界面提示
        private void PrepareCodexPath()
        {
            string found = settings.DetectCodexOnce(root, CodexFinder.Find);
            if (!string.IsNullOrEmpty(found)) Log("自动识别到 Codex：" + found);
        }

        private void ShowLocateDialog() { ShowLocateDialog(false); }

        private void ShowLocateDialog(bool fromConnections)
        {
            if (!fromConnections && accountForm != null && !accountForm.IsDisposed)
            {
                UiTheme.Present(accountForm);
                ShowBalloon(L.T("账号连接"), L.T("请先关闭账号连接窗口。"));
                return;
            }
            string effectivePath = queryRuntime.EffectiveCodex;
            using (CodexLocateForm f = new CodexLocateForm(effectivePath ?? settings.codexPath, effectivePath != null &&
                !String.IsNullOrEmpty(settings.codexPath) && !File.Exists(settings.codexPath)))
            {
                if (f.ShowDialog(fromConnections ? accountForm : null) != DialogResult.OK) return;
                string oldPath = settings.codexPath;
                bool oldLookup = settings.codexLookupAttempted;
                settings.codexPath = f.SelectedPath;
                settings.codexLookupAttempted = true;
                if (!settings.Save(root))
                {
                    settings.codexPath = oldPath;
                    settings.codexLookupAttempted = oldLookup;
                    ShowBalloon(L.T("设置失败"), L.T("保存失败，请重试。"));
                    return;
                }
                nodeExe = FindNode(settings.codexPath);
                if (fromConnections && accountForm != null) accountForm.SetCodexPath(settings.codexPath, nodeExe);
                else queryRuntime.Configure(settings.codexPath, nodeExe);
                Log("手动识别 Codex：" + settings.codexPath);
                if (multiAccounts == null) RestartMultiAccounts();
                else multiAccounts.ReloadBindings(true);
            }
        }

        // ---------- 语言 ----------
        private void ApplyLanguageSetting()
        {
            L.Lang = L.Guess(settings.language);
        }

        private bool SetLanguage(string v)
        {
            string old = settings.language;
            settings.language = v;
            if (!settings.Save(root)) { settings.language = old; return false; }
            ApplyLanguageSetting();
            if (trayMenu != null)
            {
                Font oldMenuFont = trayMenu.Font;
                trayMenu.Font = UiTheme.UiFont(9.5f);
                if (oldMenuFont != null) oldMenuFont.Dispose();
            }
            ApplyLanguage();
            Log("语言 -> " + v);
            return true;
        }

        // 就地换掉所有菜单文字，不重建菜单
        private void ApplyLanguage()
        {
            if (trayMenu == null) return;
            LocalizeTrayMenu(trayMenu);
            if (multiMode && multiAccounts != null) multiAccounts.ApplyLanguage();
            else PublishAccountStatus();
        }

        // ---------- 额度提醒 ----------
        internal bool ApplyAccountNotifyLevel(string slot, int level)
        {
            if (!settings.SetAccountLevel(root, slot, level)) return false;
            accountToasts.RemoveQuotaTiers(slot, level < 0);
            if (level < 0 && multiAccounts != null) multiAccounts.ResetReminder(slot);
            return true;
        }

        private bool ApplyGlobalNotifyLevel(int level)
        {
            if (!settings.ApplyGlobalLevel(root, level)) return false;
            accountToasts.RemoveQuotaTiers(null, level < 0);
            if (level < 0 && multiAccounts != null)
                foreach (string slot in new[] { "a", "b", "c", "d", "e" }) multiAccounts.ResetReminder(slot);
            Log("全局额度提醒档位 -> " + settings.Key());
            return true;
        }

        internal const string NoSound = "";

        // 自绘弹窗，按设置决定是否在滑入时播放提示音
        private void ShowToast(string title, string body, string soundFile, string slot = null, string emailMask = null,
            int? dailyPaceRemaining = null, bool updateNotice = false, QuotaActivity activity = null, Action enteredWorkArea = null,
            PendingQuotaNotice pending = null)
        {
            try
            {
                if (toast != null)
                {
                    try { toast.Close(); toast.Dispose(); } catch { }
                    toast = null;
                }
                toast = new ToastForm(title, body, slot, emailMask, dailyPaceRemaining, updateNotice, activity: activity);
                toast.EnteredWorkArea = enteredWorkArea;
                if (pending != null) toast.Disposed += delegate { pending.Cancel(); };
                if (soundFile != NoSound) AttachToastSound(toast, root, soundFile, Log, settings.notifySound, settings.notifyVolume);
                toast.Show();
            }
            catch (Exception ex)
            {
                if (pending != null) pending.Cancel();
                if (toast != null) { try { toast.Dispose(); } catch { } toast = null; }
                Log("弹窗失败：" + ex.Message);
            }
        }

        internal static void StopToastSound()
        {
            ToastSound.Stop();
            if (fallbackToastSound == null) return;
            fallbackToastSound.Stop();
            fallbackToastSound = null;
        }

        internal static void AttachToastSound(ToastForm form, string dir, string soundFile, Action<string> report,
            bool enabled = true, int volume = AppSettings.DefaultNotifyVolume)
        {
            if (enabled && volume > 0 && soundFile != NoSound) form.SynchronizeSlideIn = PrepareToastSound(dir, soundFile, volume, report);
        }

        internal static void PlayNotifySample(string dir, int volume, Action<string> report)
        {
            if (volume == 0) { StopToastSound(); return; }
            Action<Action> play = PrepareToastSound(dir, "notify.wav", volume, report);
            if (play != null) play(null);
        }

        private static Action<Action> PrepareToastSound(string dir, string soundFile, int volume, Action<string> report)
        {
            try
            {
                System.Media.SoundPlayer player = LoadNotifySound(dir, soundFile);
                if (player == null) return null;
                ToastSound.Format format;
                byte[] samples = CopyToastPcm(player, out format);
                if (volume < 100 && samples == null)
                {
                    // Use the same built-in alert if a custom WAV cannot be attenuated as PCM.
                    player = LoadNotifySound(dir, soundFile, true);
                    if (player != null) samples = CopyToastPcm(player, out format);
                    if (samples == null) throw new InvalidOperationException("No adjustable PCM alert is available.");
                }
                if (samples != null) ToastSound.ScalePcm(samples, format, volume);
                return delegate(Action slideIn)
                {
                    try
                    {
                        StopToastSound();
                        if (samples != null && ToastSound.TryPlay(format, samples, slideIn)) return;
                        fallbackToastSound = volume == 100 ? player : new System.Media.SoundPlayer(ToastSound.PcmWave(format, samples));
                        fallbackToastSound.Play();
                    }
                    catch (Exception ex) { report("提示音失败：" + ex.Message); }
                    if (slideIn != null) slideIn();
                };
            }
            catch (Exception ex)
            {
                report("提示音失败：" + ex.Message);
                return null;
            }
        }

        private static byte[] CopyToastPcm(System.Media.SoundPlayer player, out ToastSound.Format format)
        {
            player.Stream.Position = 0;
            using (var source = new MemoryStream())
            {
                player.Stream.CopyTo(source);
                source.Position = 0;
                return ToastSound.ReadPcm(source, out format);
            }
        }

        internal const string RecoverySound = "notify-restored.wav";
        internal const string DailyPaceSound = "credit-recommendation.wav";
        internal const string ResetVoucherSound = "reset-voucher.wav";
        internal static string RecoverySoundFor(bool early) { return early ? ResetVoucherSound : RecoverySound; }
        internal static readonly string[] NotifySoundFiles = new string[] { "notify.wav", "notify-5h-empty.wav", "notify-7d-empty.wav", RecoverySound, DailyPaceSound, ResetVoucherSound };
        internal static System.Media.SoundPlayer LoadNotifySound(string dir,string soundFile,bool embeddedOnly=false)
        {
            string requested=String.IsNullOrEmpty(soundFile)?"notify.wav":soundFile;
            string path=Path.Combine(dir,requested);
            string key=path;
            Stream stream=null;
            bool fromFile = !embeddedOnly && File.Exists(path);
            if (!fromFile) key = "resource:" + requested;
            if (players == null) players = new System.Collections.Generic.Dictionary<string,System.Media.SoundPlayer>();
            System.Media.SoundPlayer player;
            if (players.TryGetValue(key, out player)) return player;
            stream = fromFile ? new MemoryStream(File.ReadAllBytes(path), false) :
                Assembly.GetExecutingAssembly().GetManifestResourceStream(requested);
            if (stream == null)
                return requested == "notify.wav" ? null : LoadNotifySound(dir, "notify.wav", embeddedOnly);
            player = new System.Media.SoundPlayer(stream);
            player.Load(); players[key]=player; return player;
        }

        // ---------- 绿色版：数据目录 / 内嵌 js / 找 node ----------

        // 优先用 exe 所在目录（便携）；写不进去（比如放在 Program Files）就退到 %APPDATA%
        internal static string ResolveDataDir()
        {
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
                {
                    string probe = Path.Combine(exeDir, ".quota-write-" + Guid.NewGuid().ToString("N"));
                    using (var test = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                        test.WriteByte(1);
                    return exeDir;
                }
            }
            catch { }
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CodexQuotaTray");
            try { Directory.CreateDirectory(appData); } catch { }
            return appData;
        }

        // 先找与查询程序配套的 Node，再查便携目录、系统安装和其他运行时。
        internal static string FindNode(string codexPath)
        {
            string bundled = CodexFinder.BundledNode(codexPath);
            if (bundled != null) return bundled;
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                string local = Path.Combine(exeDir, "node.exe");
                if (File.Exists(local)) return local;
            }
            catch { }

            string p = @"C:\Program Files\nodejs\node.exe";
            if (File.Exists(p)) return p;

            // Codex 桌面版自带的 node 运行时（多个版本时取最新那个）
            try
            {
                string rt = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"OpenAI\Codex\runtimes\cua_node");
                if (Directory.Exists(rt))
                {
                    string best = null;
                    DateTime bestTime = DateTime.MinValue;
                    foreach (string d in Directory.GetDirectories(rt))
                    {
                        string cand = Path.Combine(d, @"bin\node.exe");
                        if (!File.Exists(cand)) continue;
                        DateTime t = File.GetLastWriteTimeUtc(cand);
                        if (t > bestTime) { bestTime = t; best = cand; }
                    }
                    if (best != null) return best;
                }
            }
            catch { }

            string alt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @".cache\codex-runtimes\codex-primary-runtime\dependencies\node\bin\node.exe");
            if (File.Exists(alt)) return alt;
            return "node.exe";
        }

        // Publish completed ICO files only. Never tell the shell to use an
        // incomplete image, the generic executable icon or another account.
        internal sealed class GaugeImage
        {
            private readonly string key, path;

            internal GaugeImage(string key, string path)
            {
                this.key = key;
                this.path = path;
            }

            internal string ForReading(string currentKey)
            {
                return currentKey == key ? path : null;
            }
        }

        // The UI and the shortcut worker can be on two different samples.
        // Publish the key and its verified file together, never separately.
        private volatile GaugeImage taskbarImage;

        private string taskbarIconPath
        {
            get
            {
                GaugeImage image = taskbarImage;
                return image == null ? null : image.ForReading(windowIconKey);
            }
        }

        private bool IsCurrentGauge(string key)
        {
            return !desktopUpdates.IsStopped && windowIconKey == key;
        }

        private event Action<string> publishTaskbarIcon;

        private void BindTaskbarIcon(Form window)
        {
            string current = null;
            Action<string> write = path => TaskbarIdentity.Apply(window.Handle, path, Application.ExecutablePath);
            Action<string> apply = delegate(string icon)
            {
                if (window.IsDisposed || !window.IsHandleCreated) return;
                try { TaskbarIdentity.ApplyIfChanged(ref current, icon, write); }
                catch (COMException e) { Log("任务栏窗口属性更新失败：" + e.ErrorCode); }
                catch (EntryPointNotFoundException) { }
            };
            pinnedGauge.WindowOpening();
            publishTaskbarIcon += apply;
            window.HandleCreated += delegate { current = null; apply(taskbarIconPath); };
            bool retiring = false;
            Action afterClose = null;
            window.FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                retiring = !e.Cancel && publishTaskbarIcon == apply;
                if (retiring) afterClose = pinnedGauge.LastWindowClosing();
            };
            bool detached = false;
            Action detach = delegate
            {
                if (detached) return;
                detached = true;
                publishTaskbarIcon -= apply;
                if (publishTaskbarIcon == null) pinnedGauge.LastWindowClosed();
                // An owned dialog and its owner can both finish FormClosing
                // before either FormClosed handler has removed its callback.
                if (!retiring && publishTaskbarIcon == null) afterClose = pinnedGauge.LastWindowClosing();
                apply(null);
            };
            window.FormClosed += delegate { detach(); };
            window.Disposed += delegate
            {
                // Direct disposal can skip FormClosed.
                detach();
                if (afterClose != null && publishTaskbarIcon == null) afterClose();
            };
            apply(taskbarIconPath);
        }

        private readonly PinnedGaugeHost pinnedGauge = new PinnedGaugeHost();
        private readonly string taskbarFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        private Action checkPins;
        private int pinTick, lastPinScan, pinRevision;
        private bool implicitPin;
        private volatile bool pinRetry;
        private DateTime pinDirectoryStamp, implicitDirectoryStamp;
        private readonly string implicitFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\ImplicitAppShortcuts");
        private string pinPath, pinKey;
        private DateTime pinStamp;
        private long publishedPinLayout;
        private DesktopIconStorage pinStorage;

        // A pin may be added or removed without a quota change. Never enqueue
        // an old gauge in place of a pending desktop update.
        private void PumpPins()
        {
            if (checkPins == null || accountDiscoveryPending || multiDiscoveryError != null) return;
            string icon = taskbarIconPath;
            // Each HWND has its own last successful publication. A new
            // window can have seen an intermediate icon between ticks.
            if (icon != null && publishTaskbarIcon != null) publishTaskbarIcon(icon);
            if (pinRetry || (confirmation.CheckWhileOpen && !pinnedGauge.PinOnly) || pinTick++ % 3 == 0)
            {
                pinRetry = false;
                desktopUpdates.Submit(checkPins, true);
            }
        }

        // The queue may discard B from A -> B -> A. The second A still
        // owns a new publication and a new confirmation budget.
        internal static bool SamePinReading(string previousKey, int previousRevision, string key, int revision)
        {
            return previousRevision == revision && previousKey == key;
        }

        internal static bool NeedsPinRefresh(string previousPath, string previousKey, DateTime previousStamp,
            string path, string key, DateTime stamp, string linked, string target)
        {
            return !String.Equals(previousPath, path, StringComparison.OrdinalIgnoreCase) ||
                previousStamp != stamp || previousKey != key ||
                !String.Equals(linked, target, StringComparison.OrdinalIgnoreCase);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int Shell_GetCachedImageIndexW(string file, int indexInFile, uint flags);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHUpdateImageW(string file, int indexInFile, uint flags, int systemIndex);

        [DllImport("shell32.dll", EntryPoint = "SHChangeNotify", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void NotifyPin(int eventId, uint flags, string first, string second);

        // Resolve the icon location, not the file type of the ICO. The
        // source is a verified, immutable quota image at index zero.
        private static int PinImageIndex(string file)
        {
            return Shell_GetCachedImageIndexW(file, 0, 0);
        }

        internal static int PreparePinImage(string target, Func<string, int> resolve, Func<bool> isCurrent)
        {
            if (!isCurrent()) return -1;
            int index = resolve(target);
            return index > 0 && isCurrent() ? index : -1;
        }

        private static void UpdatePinImage(string file, int index)
        {
            // An icon at offset zero in a shortcut to a plain .ico has
            // GIL_PERINSTANCE. Use the icon location of the indexed link.
            const uint perInstance = 2;
            SHUpdateImageW(file, 0, perInstance, index);
        }

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegQueryInfoKeyW(Microsoft.Win32.SafeHandles.SafeRegistryHandle key,
            IntPtr className, IntPtr length, IntPtr reserved, IntPtr subKeys, IntPtr longestKey, IntPtr longestClass,
            IntPtr values, IntPtr longestValue, IntPtr longestData, IntPtr securitySize, out long lastWrite);

        // Explorer can re-pin the very same implicit link without touching
        // the file or the old pixels. The key's write time can invalidate
        // old evidence but never authorizes a Save. No list values are read.
        private static long PinLayoutStamp()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband", false))
                {
                    if (key == null) return 0;
                    IntPtr n = IntPtr.Zero;
                    long time;
                    return RegQueryInfoKeyW(key.Handle, n, n, n, n, n, n, n, n, n, n, out time) == 0 ? time : 0;
                }
            }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return 0;
        }

        internal static bool SamePinLayout(long published, long observed)
        {
            return published > 0 && published == observed;
        }

        // Keep the group live when only the image of an observed button
        // changed. Unknown readings, changed links and confirmation all
        // use the full refresh, even if the path has been reused.
        internal static bool CanUpdateItem(bool pinOnly, bool confirm, string previous, DateTime saved,
            string path, DateTime modified, string linked, string target, PinnedGauge.Reading[] samples,
            bool fromImplicit = false)
        {
            // Explorer can keep using its implicit shortcut after Unpin.
            // An item-only notification does not reload that group.
            if (fromImplicit || pinOnly || confirm || samples == null || samples.Length == 0 || saved != modified ||
                String.IsNullOrEmpty(previous) || !String.Equals(previous, path, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(linked, target, StringComparison.OrdinalIgnoreCase)) return false;
            // Only take the smaller refresh path with a baseline to verify
            // afterwards. A stale button on any screen triggers a full retry.
            foreach (var sample in samples)
                if (sample.Bar == IntPtr.Zero || sample.Size <= 0 ||
                    !sample.MatchesPrevious || sample.Difference == 0) return false;
            return true;
        }

        private static void RefreshPinItem(string path)
        {
            const int updateItem = 0x2000;
            const uint pathAndFlush = 0x0005 | 0x1000;
            NotifyPin(updateItem, pathAndFlush, path, null);
        }

        private static void RefreshPinGroup(string path)
        {
            const int renameItem = 0x0001;
            const uint pathAndFlush = 0x0005 | 0x1000;
            // Pinning a running window can reuse the implicit link. When
            // an item refresh is not enough, reload just this group without
            // renaming a file or invalidating unrelated buttons.
            NotifyPin(renameItem, pathAndFlush, path, path);
        }

        internal static bool StagePinImage(string file, int index, Func<bool> valid, Action<string, int> update)
        {
            if (index <= 0 || !valid()) return false;
            // The file is immutable and held open. Updating its image-list
            // entry can block, so do it before exposing a changed link.
            update(file, index);
            return valid();
        }

        internal static bool RefreshNativePin(string path, Func<bool> isCurrent, Action<string> refreshGroup,
            Func<bool> prepare, Func<bool> commit, Func<bool> canPublish)
        {
            // The saved link has been read back. Commit immediately before
            // the one group notification. Explorer owns the new image.
            if (!isCurrent() || !prepare() || !isCurrent() || !commit() || !canPublish() || !isCurrent()) return false;
            refreshGroup(path);
            return isCurrent() && canPublish();
        }

        // A successful shortcut write does not prove that Explorer accepted
        // the image. Use existing scan ticks, never a permanent screen poll.
        internal sealed class PinConfirmation
        {
            // Evidence belongs to a particular taskbar and icon size. A
            // successful screen must not hide an unchanged second screen.
            private readonly Dictionary<IntPtr, PinnedGauge.Reading> before =
                new Dictionary<IntPtr, PinnedGauge.Reading>();
            private int since, attempts, repairs, revision;
            private long observedLayout;
            private bool CanCheck { get { return attempts < 3 && repairs < 3; } }
            // A publication while Settings is closed can see no button at
            // all. Only the shortcut worker changes the evidence or budget.
            // The UI may request a normal scan on its existing timer.
            private readonly HashSet<IntPtr> learned = new HashSet<IntPtr>();
            private object learnedWindow;
            private bool implicitLink;
            private volatile bool wake;
            internal bool CheckWhileOpen { get { return wake; } }
            internal void StopWaking() { wake = false; }

            private void UpdateWake()
            {
                wake = implicitLink && CanCheck && (gap != Gap.None || before.Count != 0);
            }

            // A zero-length set means no button. An empty slot means
            // UIA found one but it was covered or had no reliable bounds.
            // Only the latter can merit another check with Settings closed.
            private enum Gap { None, NoButton, Covered }
            private Gap gap;
            private bool noPinObserved;
            private int? previousTick;

            private void ObserveAvailability(PinnedGauge.Reading[] samples)
            {
                if (!implicitLink) return;
                if (samples == null || samples.Length == 0)
                {
                    gap = Gap.NoButton;
                    noPinObserved = true;
                }
                else
                {
                    if (learnedWindow == null) noPinObserved = false;
                    gap = samples.Any(s => s.Bar == IntPtr.Zero || s.Size <= 0) ? Gap.Covered : Gap.None;
                }
            }

            // Only baselines acquired after the original publication have
            // this lifetime. Preserve independent evidence of a real pin.
            private void AfterWindowChange(object window)
            {
                if (learned.Count == 0 || learnedWindow == window) return;
                foreach (IntPtr bar in learned) before.Remove(bar);
                // A window change invalidates learned samples only.
                // It does not disprove an independently observed pin.
                if (gap == Gap.None && before.Count == 0) gap = noPinObserved ? Gap.NoButton : Gap.Covered;
                learned.Clear();
                learnedWindow = null;
                UpdateWake();
            }

            private DateTime? pendingWrite;
            private int savedRevision;
            private string savedPath;
            private DateTime savedStamp;
            private PinnedGauge.Reading[] beforeSave;

            internal void CheckRevision(int reading)
            {
                if (savedRevision != reading) beforeSave = null;
                if (revision != reading) wake = false;
            }

            // Save may succeed before a drag cancels publication. A retry
            // can reuse only the pre-save evidence for that exact write.
            internal PinnedGauge.Reading[] RememberSave(int reading, string path, DateTime stamp,
                bool wrote, PinnedGauge.Reading[] samples)
            {
                if (wrote)
                {
                    savedRevision = reading;
                    savedPath = path;
                    savedStamp = stamp;
                    beforeSave = samples;
                }
                else if (reading != savedRevision || savedStamp != stamp ||
                    !String.Equals(path, savedPath, StringComparison.OrdinalIgnoreCase)) beforeSave = null;
                return beforeSave ?? samples;
            }

            // Re-staging after Save can already see the new image. Retain
            // proof of the old pixels on that very button for the bounded
            // recheck. This proof cannot authorize drawing or another Save.
            internal void BeginAfterSwap(int reading, int now, PinnedGauge.Reading[] original,
                PinnedGauge.Reading[] latest)
            {
                Begin(reading, now, latest);
                if (original == null || latest == null || original == latest) return;
                foreach (var prior in original)
                {
                    if (prior.Bar == IntPtr.Zero || prior.Size <= 0 || prior.Difference == 0) continue;
                    foreach (var seen in latest)
                        if (seen.Bar == prior.Bar && seen.Size == prior.Size && seen.Difference == 0)
                            before[prior.Bar] = prior;
                }
            }

            internal void Begin(int reading, int now, params PinnedGauge.Reading[] samples)
            {
                // A transient miss, a re-pin or a failed read-back can force
                // another normal publication. Only new data earns a new budget.
                beforeSave = null;
                if (revision != reading) attempts = repairs = 0;
                wake = implicitLink = false;
                observedLayout = 0;
                revision = reading;
                ResetSamples(now);
                if (samples != null)
                    foreach (var sample in samples)
                        if (sample.Bar != IntPtr.Zero && sample.Size > 0 && sample.Difference != 0)
                            before[sample.Bar] = sample;
                pendingWrite = null;
            }

            private void ResetSamples(int now)
            {
                before.Clear();
                gap = Gap.None;
                noPinObserved = false;
                previousTick = null;
                learned.Clear();
                learnedWindow = null;
                since = now;
            }

            internal void FollowImplicit(bool value, PinnedGauge.Reading[] latest)
            {
                implicitLink = value;
                ObserveAvailability(latest);
                UpdateWake();
            }

            internal bool ObserveLayout(long layout, int now)
            {
                if (!implicitLink) return true;
                if (layout <= 0) return observedLayout == 0;
                if (layout == observedLayout) return true;
                long prior = observedLayout;
                observedLayout = layout;
                if (prior == 0) return true;
                // Explorer can reuse both the implicit path and its exact
                // timestamp. A changed layout requires fresh evidence on
                // each screen, not a Save. Keep the total write limit.
                ResetSamples(now);
                gap = Gap.Covered;
                attempts = 0;
                UpdateWake();
                return false;
            }

            internal bool TryTake(int reading, int now, object window = null, Func<bool> pressed = null)
            {
                if (revision != reading || !CanCheck) return false;
                AfterWindowChange(window);
                if ((before.Count == 0 && gap == Gap.None) ||
                    (window == null && gap == Gap.NoButton)) return false;
                // For an unknown button, first collect a baseline on the
                // next pump. Space real retries beyond Explorer's short
                // coalescing interval. A baseline uses the same total budget.
                uint delay = !implicitLink ? 4200U << attempts :
                    before.Count == 0 ? 420U << attempts : 2200U << Math.Max(0, attempts - 1);
                if (unchecked((uint)(now - since)) < delay || (pressed != null && pressed())) return false;
                // A busy link or failed lookup counts. A user holding a
                // button must not spend the entire budget before lookup.
                previousTick = since;
                attempts++;
                if (attempts == 3) wake = false;
                since = now;
                return true;
            }

            // A reserved check found a sharing violation before it could
            // even read the link. Back off on the regular scan timer. Only
            // an actual visual check may consume the three attempts.
            internal void LinkBusy(int now)
            {
                ReturnAttempt();
                since = now;
                StopWaking();
            }

            // A press before Save or discovery of a changed shortcut
            // means the reserved check did not actually run to completion.
            internal void ReturnAttempt()
            {
                if (!previousTick.HasValue) return;
                attempts--;
                since = previousTick.Value;
                previousTick = null;
                UpdateWake();
            }

            internal bool CancelOnPress(bool down)
            {
                if (down) ReturnAttempt();
                return down;
            }

            // A new, different or resized sample can only be a baseline.
            // It cannot authorize this Save, or the post-Save recheck.
            internal bool Confirm(PinnedGauge.Reading[] samples, object window)
            {
                AfterWindowChange(window);
                // Save may require a new sample. It belongs to the same
                // window lifetime, checked by the shortcut worker.
                learnedWindow = window;
                return StillOld(samples);
            }

            internal void Wrote(DateTime stamp)
            {
                pendingWrite = stamp;
                previousTick = null;
                repairs++;
                UpdateWake();
            }
            internal bool NeedsReadBack(int reading, DateTime stamp)
            {
                return revision == reading && pendingWrite == stamp;
            }
            internal void Verified() { pendingWrite = null; }

            internal bool StillOld(params PinnedGauge.Reading[] samples)
            {
                ObserveAvailability(samples);
                if (samples == null) { UpdateWake(); return false; }
                bool stale = false;
                foreach (var sample in samples)
                {
                    PinnedGauge.Reading prior;
                    if (!before.TryGetValue(sample.Bar, out prior) || prior.Size != sample.Size) continue;
                    if (sample.Difference == prior.Difference) stale = true;
                    else
                    {
                        before.Remove(sample.Bar);
                        learned.Remove(sample.Bar);
                    }
                }
                // An alternative image seen after Save also needs a
                // baseline. Collect it only when this check has stopped
                // publication. A retry in the same swap cannot use it.
                if (implicitLink && !stale)
                {
                    foreach (var sample in samples)
                    {
                        if (sample.Bar == IntPtr.Zero || sample.Size <= 0) continue;
                        if (sample.Difference == 0)
                        {
                            before.Remove(sample.Bar);
                            learned.Remove(sample.Bar);
                            continue;
                        }
                        learned.Add(sample.Bar);
                        before[sample.Bar] = sample;
                    }
                }
                UpdateWake();
                return stale;
            }
        }

        private readonly PinConfirmation confirmation = new PinConfirmation();

        private bool PublishPin(string path, string executable, DateTime modified, string linked,
            string target, string key, string previousKey, int revision, bool confirm, bool fromImplicit, out DateTime verified)
        {
            verified = modified;
            object window = pinnedGauge.VisibleWindow;
            Func<bool> current = delegate
            {
                return gaugeRevision == revision && IsCurrentGauge(key) &&
                    (!confirm || !fromImplicit || window == pinnedGauge.VisibleWindow);
            };
            if (!current()) return false;
            Func<bool> pressed = PinnedGauge.PointerDown;
            if (confirm) pressed = delegate { return confirmation.CancelOnPress(PinnedGauge.PointerDown()); };
            if (pressed()) return false;
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) != modified) return false;
            FileStream pinnedImage = null;
            try
            {
                // Resolve before touching the link. Explorer can independently
                // reload it during a slow lookup and beat our own notification.
                int index = PreparePinImage(target, PinImageIndex, current);
                if (index <= 0) return false;
                if (!pinnedGauge.Stage(current, key, previousKey, pressed: pressed) || !current()) return false;
                PinnedGauge.Reading[] original = pinnedGauge.Observed;
                if (confirm && !confirmation.Confirm(original, window)) return true;
                pinnedImage = pinStorage.HoldForPin(target, key);
                if (pinnedImage == null || !File.Exists(path) || File.GetLastWriteTimeUtc(path) != modified) return false;
                if (!StagePinImage(target, index, delegate { return current() && pinnedGauge.CanWrite(pressed); }, UpdatePinImage))
                    return false;
                bool write = confirm || !String.Equals(target, linked, StringComparison.OrdinalIgnoreCase);
                if (write && TaskbarIdentity.AccessPin(path, executable, modified, linked, target,
                        delegate
                        {
                            if (!pinnedGauge.AlignForWrite(current, pressed)) return false;
                            if (confirm && fromImplicit && !confirmation.ObserveLayout(PinLayoutStamp(), Environment.TickCount))
                                return false;
                            return true;
                        }, delegate { return current() && pinnedGauge.CanWrite(pressed); }) == null) return false;

                DateTime stamp = verified = File.GetLastWriteTimeUtc(path);
                if (confirm) confirmation.Wrote(stamp);
                else original = confirmation.RememberSave(revision, path, stamp, write, original);
                if (!TaskbarIdentity.SavedPinMatches(path, executable, target, stamp)) return false;
                // A cancelled confirmation must not mistake its own verified
                // write for a new pin and restart the attempt budget.
                if (confirm) { pinStamp = stamp; confirmation.Verified(); }
                Func<bool> valid = delegate
                {
                    // Also called from the frame thread while Explorer can remove or replace the link.
                    if (!current()) return false;
                    try { return File.Exists(path) && File.GetLastWriteTimeUtc(path) == stamp && current(); }
                    catch (IOException) { return false; }
                    catch (UnauthorizedAccessException) { return false; }
                };
                // A stale sample cannot authorize a repeat after a reflow.
                Func<PinnedGauge.Reading[], bool> recheck = null;
                if (confirm) recheck = confirmation.StillOld;
                bool itemOnly = false;
                Action<string> refresh = delegate(string file)
                {
                    if (itemOnly) RefreshPinItem(file);
                    else RefreshPinGroup(file);
                };
                bool sent = RefreshNativePin(path, valid, refresh,
                    delegate { return pinnedGauge.PrepareSavedPin(valid, key, recheck); },
                    delegate
                    {
                        if (!pinnedGauge.CommitSavedPin(!confirm)) return false;
                        // Choose the notice before the last file and window
                        // check. Reading the layout stamp can block too.
                        itemOnly = CanUpdateItem(pinnedGauge.PinOnly, confirm, pinPath, pinStamp, path, modified,
                            linked, target, pinnedGauge.Observed, fromImplicit) &&
                            SamePinLayout(publishedPinLayout, PinLayoutStamp());
                        return true;
                    },
                    delegate { return pinnedGauge.CanPublish() && current(); });
                if (sent)
                {
                    if (!confirm)
                    {
                        confirmation.BeginAfterSwap(revision, Environment.TickCount, original, pinnedGauge.Observed);
                        confirmation.FollowImplicit(fromImplicit, pinnedGauge.Observed);
                    }
                    pinnedGauge.Complete();
                }
                return sent;
            }
            finally
            {
                try { if (pinnedImage != null) pinnedImage.Dispose(); }
                finally { pinnedGauge.Finish(); }
            }
        }

        // An implicit shortcut lives one level below the watched directory.
        // A transient read failure during (re)pinning must not cache a miss forever.
        internal static bool CanReusePinScan(bool explicitLink, int now, int scanned)
        {
            return explicitLink || unchecked((uint)(now - scanned)) < 15000;
        }

        private void CheckPinnedShortcut(double p, double s, string plan, string key, int revision)
        {
            try
            {
                Func<bool> isCurrent = delegate { return gaugeRevision == revision && IsCurrentGauge(key); };
                if (!isCurrent()) return;
                confirmation.CheckRevision(revision);
                DateTime stamp = Directory.GetLastWriteTimeUtc(taskbarFolder);
                DateTime implicitStamp = Directory.GetLastWriteTimeUtc(implicitFolder);
                bool same = SamePinReading(pinKey, pinRevision, key, revision);
                bool due = same && pinPath != null &&
                    (!implicitPin || confirmation.ObserveLayout(PinLayoutStamp(), Environment.TickCount)) &&
                    confirmation.TryTake(revision, Environment.TickCount, pinnedGauge.VisibleWindow, PinnedGauge.PointerDown);
                if (!due && same && pinDirectoryStamp == stamp && implicitDirectoryStamp == implicitStamp &&
                    CanReusePinScan(pinPath != null && !implicitPin, Environment.TickCount, lastPinScan) &&
                    (pinPath == null || (File.Exists(pinPath) &&
                        File.GetLastWriteTimeUtc(pinPath) == pinStamp))) return;

                string executable = Application.ExecutablePath;
                PinFile file;
                if (!TryFindPin(taskbarFolder, executable, false, implicitPin ? null : pinPath, out file))
                {
                    if (due) confirmation.LinkBusy(Environment.TickCount);
                    return;
                }
                bool direct = file != null;
                if (!direct && !TryFindPin(implicitFolder, executable, true, implicitPin ? pinPath : null, out file))
                {
                    if (due) confirmation.LinkBusy(Environment.TickCount);
                    return;
                }
                string path = file == null ? null : file.Path;
                if (!isCurrent()) return;
                // An optional check must not discard a known pin when the
                // shell is locking it. Normal scans still handle removal.
                if (due && path == null) return;
                DateTime nextStamp = pinStamp;
                GaugeImage nextImage = null;
                if (path == null && (desktopIconKey != key || taskbarIconPath == null))
                {
                    // Pinning must also work when the user removed the desktop link.
                    if (pinStorage == null) pinStorage = new DesktopIconStorage(root);
                    string icon = pinStorage.Select(p, s, plan, key, isCurrent);
                    if (icon == null || !isCurrent()) return;
                    nextImage = new GaugeImage(key, icon);
                }
                if (path != null)
                {
                    DateTime modified = file.Stamp;
                    string linked = file.Icon;
                    if (pinStorage == null) pinStorage = new DesktopIconStorage(root);
                    string icon = desktopIconKey == key && pinStorage.Restore(currentDesktopIco) == key ? currentDesktopIco : null;
                    if (icon == null && pinStorage.Restore(linked) != key)
                    {
                        icon = pinStorage.Select(p, s, plan, key, delegate { return isCurrent() &&
                            File.Exists(path) && File.GetLastWriteTimeUtc(path) == modified; });
                        if (icon == null) return;
                    }
                    string target = icon ?? linked;
                    // A previous confirmation saved the same icon but the
                    // immediate read-back failed. Verify the exact write, not
                    // just its timestamp, before accepting it without a resend.
                    if (same && confirmation.NeedsReadBack(revision, modified) &&
                        String.Equals(pinPath, path, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(linked, target, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TaskbarIdentity.SavedPinMatches(path, executable, target, modified)) return;
                        pinStamp = nextStamp = modified;
                        confirmation.Verified();
                    }
                    bool changed = !same || NeedsPinRefresh(pinPath, pinKey, pinStamp, path, key, modified, linked, target);
                    if (changed || due)
                    {
                        // A cancelled A -> B -> A may have saved B even though the
                        // shell handoff did not complete. Never reuse A's old scan.
                        long layout = changed ? PinLayoutStamp() : 0;
                        string previousKey = SamePinLayout(publishedPinLayout, layout) &&
                            pinDirectoryStamp == stamp && implicitDirectoryStamp == implicitStamp ? pinKey : null;
                        if (changed)
                        {
                            if (due) confirmation.ReturnAttempt();
                            pinKey = null;
                        }
                        if (!PublishPin(path, executable, modified, linked, target, key, previousKey,
                            revision, !changed, !direct, out nextStamp))
                        {
                            if (changed) pinRetry = true;
                            return;
                        }
                        // A scan or a confirmation must not consume a re-pin.
                        if (changed)
                        {
                            publishedPinLayout = layout;
                            confirmation.ObserveLayout(layout, Environment.TickCount);
                        }
                    }
                    nextImage = new GaugeImage(key, target);
                }
                // One worker owns this scan. Keep the stamp and key in the same revision.
                if (!isCurrent()) return;
                if (nextImage != null) taskbarImage = nextImage;
                if (path == null) confirmation.StopWaking();
                pinStamp = nextStamp;
                lastPinScan = Environment.TickCount;
                implicitPin = !direct && path != null;
                implicitDirectoryStamp = implicitStamp;
                pinDirectoryStamp = stamp;
                pinPath = path;
                pinKey = key;
                pinRevision = revision;
            }
            catch (Exception ex)
            {
                // PublishPin invalidates its cache before a real change.
                // A failed scan alone must not force a new publication.
                Log("固定图标同步失败：" + ex.Message);
            }
        }

        private const string ImplicitLinkName = "Codex Quota Tray.lnk";

        private static IEnumerable<string> PinCandidates(string folder, bool fromImplicit)
        {
            if (!fromImplicit)
            {
                foreach (string path in Directory.EnumerateFiles(folder, "*.lnk"))
                    if (String.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase)) yield return path;
                yield break;
            }
            // Explorer creates a child folder for each group. A matching
            // executable beside the relaunch link is not the group's link.
            foreach (string directory in Directory.EnumerateDirectories(folder))
                yield return Path.Combine(directory, ImplicitLinkName);
        }

        internal sealed class PinFile
        {
            internal string Path, Icon;
            internal DateTime Stamp;
        }

        // False means the preferred pin is temporarily unreadable. Do not
        // replace it with an older duplicate or cache an unpinned result.
        internal static bool TryFindPin(string folder, string executable, bool fromImplicit, string preferred, out PinFile found)
        {
            found = null;
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            IEnumerable<string> candidates = PinCandidates(folder, fromImplicit);
            if (preferred != null)
                candidates = candidates.OrderByDescending(file => String.Equals(file, preferred, StringComparison.OrdinalIgnoreCase));
            // The only hint we trust is a path actually enumerated here.
            // At cold start the newest valid implicit file may be busy.
            // Do not promote an older copy until its ownership is known.
            DateTime? unreadable = null;
            foreach (string path in candidates)
            {
                bool priority = String.Equals(preferred, path, StringComparison.OrdinalIgnoreCase);
                DateTime stamp = DateTime.MaxValue;
                try
                {
                    if (fromImplicit && (File.GetAttributes(Path.GetDirectoryName(path)) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                    stamp = File.GetLastWriteTimeUtc(path);
                    if (!priority && found != null && found.Stamp > stamp) continue;
                    string icon = TaskbarIdentity.AccessPin(path, executable, stamp);
                    if (icon == null)
                    {
                        if (File.GetLastWriteTimeUtc(path) == stamp) continue;
                    }
                    else
                    {
                        found = new PinFile { Path = path, Stamp = stamp, Icon = icon };
                        if (priority || !fromImplicit) return true;
                        continue;
                    }
                }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                catch (COMException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (priority) return false;
                if (fromImplicit && (!unreadable.HasValue || unreadable.Value < stamp)) unreadable = stamp;
            }
            if (!unreadable.HasValue || (found != null && found.Stamp > unreadable.Value)) return true;
            found = null;
            return false;
        }

        internal static bool IsGaugeCenter(uint pixel)
        {
            if (pixel == UInt32.MaxValue) return false;
            // GetPixel returns COLORREF (BGR). Allow small compositor rounding.
            return Math.Abs((int)(pixel & 255) - TrackColor.R) < 12 &&
                Math.Abs((int)(pixel >> 8 & 255) - TrackColor.G) < 12 &&
                Math.Abs((int)(pixel >> 16 & 255) - TrackColor.B) < 12;
        }


        private void StopDesktopUpdates()
        {
            desktopUpdates.Stop();
            pinnedGauge.Dispose();
        }

        // 窗口图标属于 UI 线程。桌面文件和快捷方式由独立 STA 串行处理。
        private void UpdateDesktopIcon(double pUsed, double sUsed, string gaugePlan)
        {
            if (noDesktopTouch || accountDiscoveryPending) return;
            try { UpdateWindowGauge(pUsed, sUsed, gaugePlan); }
            catch (Exception ex) { Log("任务栏图标同步失败：" + ex.Message); }
            Action pins = checkPins;
            desktopUpdates.Submit(delegate
            {
                ApplyDesktopIcon(pUsed, sUsed, gaugePlan);
                if (pins != null) pins();
            });
        }

        private void ApplyDesktopIcon(double pUsed, double sUsed, string gaugePlan)
        {
            try
            {
                if (desktopUpdates.IsStopped || File.Exists(Path.Combine(root, "disable-desktop-icon.txt"))) return;
                bool single = (pUsed >= 0) != (sUsed >= 0);
                string key = DesktopGaugeKey(pUsed, sUsed, single, single && IsProGaugePlan(gaugePlan));
                if (!IsCurrentGauge(key)) return;
                if (key == desktopIconKey && File.Exists(desktopIconLink) &&
                    File.GetLastWriteTimeUtc(desktopIconLink) == desktopLinkStampUtc &&
                    desktopIconStorage.Restore(currentDesktopIco) == key) return;

                string executable = Application.ExecutablePath;
                string lnkPath = FindDesktopShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), executable);
                if (lnkPath == null) return;
                DateTime stamp = File.GetLastWriteTimeUtc(lnkPath);
                string linkedIco = AccessDesktopShortcutIcon(lnkPath, executable, stamp, null, null);
                string linkedKey = desktopIconStorage.Restore(linkedIco);
                string icoPath = linkedIco;
                if (linkedKey != key)
                {
                    if (!IsCurrentGauge(key)) return;
                    icoPath = desktopIconStorage.Select(pUsed, sUsed, gaugePlan, key, delegate
                    {
                        return IsCurrentGauge(key) && File.Exists(lnkPath) && File.GetLastWriteTimeUtc(lnkPath) == stamp;
                    });
                    if (icoPath == null) return;
                    if (AccessDesktopShortcutIcon(lnkPath, executable, stamp, icoPath, desktopUpdates,
                        delegate { return IsCurrentGauge(key); }) == null) return;
                    if (!IsCurrentGauge(key)) return;
                    stamp = File.GetLastWriteTimeUtc(lnkPath);
                    if (!String.Equals(AccessDesktopShortcutIcon(lnkPath, executable, stamp, null, null),
                        icoPath, StringComparison.OrdinalIgnoreCase) || !IsCurrentGauge(key)) return;
                    SHChangeNotify(0x2000, 0x0005, icoPath, IntPtr.Zero);
                    SHChangeNotify(0x2000, 0x0005, lnkPath, IntPtr.Zero);
                    Log("桌面图标已同步：" + key + "（" + Path.GetFileName(icoPath) + "）");
                }
                if (!IsCurrentGauge(key)) return;
                desktopIconKey = key;
                desktopIconLink = lnkPath;
                currentDesktopIco = icoPath;
                taskbarImage = new GaugeImage(key, icoPath);
                desktopLinkStampUtc = stamp;
            }
            catch (Exception ex)
            {
                Log("桌面图标同步失败：" + ex.Message);
            }
        }

        internal sealed class DesktopUpdateQueue
        {
            private readonly object gate = new object();
            private volatile bool stopped;
            private Thread thread;
            private Action pending;

            internal bool IsStopped { get { return stopped; } }

            internal void Submit(Action work, bool onlyIfIdle = false)
            {
                lock (gate)
                {
                    if (stopped || (onlyIfIdle && pending != null)) return;
                    pending = work;
                    if (thread == null)
                    {
                        var worker = new Thread(Run) { IsBackground = true, Name = "Desktop icon updates" };
                        worker.SetApartmentState(ApartmentState.STA);
                        worker.Start();
                        thread = worker;
                    }
                    Monitor.Pulse(gate);
                }
            }

            internal void Stop()
            {
                lock (gate)
                {
                    stopped = true;
                    pending = null;
                    Monitor.Pulse(gate);
                }
            }

            private void Run()
            {
                while (true)
                {
                    Action work;
                    lock (gate)
                    {
                        while (!stopped && pending == null) Monitor.Wait(gate);
                        if (stopped) return;
                        work = pending;
                        pending = null;
                    }
                    if (!stopped) work();
                }
            }
        }

        private const string DesktopGaugeCachePrefix = "v5:";
        private const string PreviousGaugeCachePrefix = "v4:";
        private const string ProNotchCachePrefix = "v6:";

        internal static string GaugeUsageKey(double used)
        {
            if (used < 0) return "-1";
            return QuotaWindow.DisplayUsed(used).ToString();
        }

        private static string DesktopGaugeKey(double pUsed, double sUsed, bool single, bool mirror)
        {
            bool notch = mirror && HasProNotch(QuotaWindow.DisplayUsed(pUsed < 0 ? sUsed : pUsed));
            return (notch ? ProNotchCachePrefix : DesktopGaugeCachePrefix) + (mirror ? "M" : single ? "S" : "D")
                + GaugeUsageKey(pUsed) + "/" + GaugeUsageKey(sUsed);
        }

        // Old files still prove ownership and the reading. Only affected Pro
        // readings need a different cache key for the new cap geometry.
        private static bool TryParseDesktopGaugeKey(string key, out int primary, out int secondary, out bool mirror)
        {
            primary = secondary = -1;
            mirror = false;
            if (String.IsNullOrEmpty(key)) return false;
            bool notch = key.StartsWith(ProNotchCachePrefix, StringComparison.Ordinal);
            if (!notch && !key.StartsWith(PreviousGaugeCachePrefix, StringComparison.Ordinal) &&
                !key.StartsWith(DesktopGaugeCachePrefix, StringComparison.Ordinal)) return false;
            if (key.Length <= DesktopGaugeCachePrefix.Length + 1) return false;

            string[] values = key.Substring(DesktopGaugeCachePrefix.Length + 1).Split('/');
            if (values.Length != 2 || !Int32.TryParse(values[0], out primary) || !Int32.TryParse(values[1], out secondary) ||
                primary < -1 || primary > 100 || secondary < -1 || secondary > 100) return false;
            bool single = (primary < 0) != (secondary < 0);
            mirror = key[DesktopGaugeCachePrefix.Length] == 'M';
            if (mirror && !single) return false;
            string current = DesktopGaugeKey(primary, secondary, single, mirror);
            return notch ? current == key :
                current.Substring(DesktopGaugeCachePrefix.Length) == key.Substring(DesktopGaugeCachePrefix.Length);
        }

        internal static Bitmap ReadyFrame(int size, string key)
        {
            int primary, secondary;
            bool mirror;
            if (!TryParseDesktopGaugeKey(key, out primary, out secondary, out mirror)) return null;
            bool hasQuota = primary >= 0 || secondary >= 0;
            bool single = hasQuota && (primary < 0 || secondary < 0);
            return RenderShortcutGauge(size, Math.Max(0, primary),
                Math.Max(0, single && secondary < 0 ? primary : secondary), single, hasQuota, mirror, true);
        }

        private void RestoreWindowGauge(string key)
        {
            int primary, secondary;
            bool mirror;
            if (TryParseDesktopGaugeKey(key, out primary, out secondary, out mirror))
                UpdateWindowGauge(primary, secondary, mirror ? "pro" : null);
        }

        private void UpdateWindowGauge(double pUsed, double sUsed, string plan)
        {
            bool hasQuota = pUsed >= 0 || sUsed >= 0;
            bool single = hasQuota && (pUsed < 0 || sUsed < 0);
            bool mirror = single && IsProGaugePlan(plan);
            string key = DesktopGaugeKey(pUsed, sUsed, single, mirror);
            if (key == windowIconKey) return;
            Icon next;
            using (Bitmap frame = RenderShortcutGauge(32, Math.Max(0, pUsed),
                Math.Max(0, single && sUsed < 0 ? pUsed : sUsed), single, hasQuota, mirror, true)) next = CopyBitmapIcon(frame);
            if (quotaSettingsForm != null && !quotaSettingsForm.IsDisposed) quotaSettingsForm.Icon = next;
            if (accountForm != null && !accountForm.IsDisposed) accountForm.Icon = next;
            if (windowQuotaIcon != null) windowQuotaIcon.Dispose();
            windowQuotaIcon = next;
            int revision = unchecked(gaugeRevision + 1);
            gaugeRevision = revision;
            windowIconKey = key;
            checkPins = delegate { CheckPinnedShortcut(pUsed, sUsed, plan, key, revision); };
        }

        internal static string WriteDesktopGaugeIfChanged(string path, double pUsed, double sUsed, string plan, string cachedKey)
        {
            bool hasQuota = pUsed >= 0 || sUsed >= 0;
            bool single = hasQuota && (pUsed < 0 || sUsed < 0);
            bool mirror = single && IsProGaugePlan(plan);
            // 配色更新后，即使额度未变化也重绘桌面图标。
            string key = DesktopGaugeKey(pUsed, sUsed, single, mirror);
            if (key == cachedKey) return null;
            WriteDesktopGauge(path, pUsed, sUsed, plan, null);
            return key;
        }

        private static void WriteDesktopGauge(string path, double pUsed, double sUsed, string plan, Stream output)
        {
            bool hasQuota = pUsed >= 0 || sUsed >= 0;
            bool single = hasQuota && (pUsed < 0 || sUsed < 0);
            bool mirror = single && IsProGaugePlan(plan);
            WriteIco(path, Math.Max(0, pUsed), Math.Max(0, single && sUsed < 0 ? pUsed : sUsed),
                single, hasQuota, mirror, true, FileMode.CreateNew, output);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

        internal static string FindDesktopShortcut(string desktop, string executable)
        {
            foreach (var shortcut in ReadDesktopShortcuts(desktop))
                if (String.Equals(shortcut.Value, executable, StringComparison.OrdinalIgnoreCase)) return shortcut.Key;
            return null;
        }

        internal static IEnumerable<KeyValuePair<string, string>> ReadDesktopShortcuts(string desktop)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null || string.IsNullOrEmpty(desktop)) yield break;
            object shell = Activator.CreateInstance(shellType);
            try
            {
                // The program language can change while an existing shortcut keeps its original name.
                foreach (string name in new[] { "额度显示器.lnk", "Codex Quota.lnk", "クォータトレイ.lnk" })
                {
                    string path = Path.Combine(desktop, name);
                    if (!File.Exists(path)) continue;
                    object link = null;
                    string target;
                    try
                    {
                        link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                        target = (string)link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null);
                    }
                    catch (COMException) { continue; }
                    catch (TargetInvocationException) { continue; }
                    finally { if (link != null) Marshal.ReleaseComObject(link); }
                    if (!String.IsNullOrEmpty(target)) yield return new KeyValuePair<string, string>(path, target);
                }
            }
            finally { Marshal.ReleaseComObject(shell); }
        }

        // 启动时按快捷方式实际指向的图标恢复上次状态。
        private void LoadDesktopIconState()
        {
            desktopIconStorage = new DesktopIconStorage(root);
            if (noDesktopTouch || !Directory.Exists(Path.Combine(root, "quota-icons"))) return;
            try
            {
                string executable = Application.ExecutablePath;
                string lnkPath = FindDesktopShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), executable);
                if (lnkPath == null) return;
                DateTime stamp = File.GetLastWriteTimeUtc(lnkPath);
                string ico = AccessDesktopShortcutIcon(lnkPath, executable, stamp, null, null);
                string key = desktopIconStorage.Restore(ico, true);
                if (key == null) return;
                desktopIconKey = key;
                desktopIconLink = lnkPath;
                currentDesktopIco = ico;
                desktopLinkStampUtc = stamp;
                RestoreWindowGauge(key);
                if (key == windowIconKey)
                {
                    taskbarImage = new GaugeImage(key, ico);
                    Log("桌面图标沿用上次状态：" + key + "（不重绘）");
                }
                else Log("已恢复上次读数，等账号确认后更新图标配色。");
            }
            catch (Exception ex)
            {
                Log("读取桌面图标状态失败：" + ex.Message);
            }
        }

        internal static string AccessDesktopShortcutIcon(string path, string executable, DateTime stamp,
            string replacement, DesktopUpdateQueue updates,
            Func<bool> beforeSave = null, Func<bool> stillCurrent = null)
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            object shell = Activator.CreateInstance(shellType);
            object link = null;
            try
            {
                link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Type type = link.GetType();
                string target = (string)type.InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null);
                if (!String.Equals(target, executable, StringComparison.OrdinalIgnoreCase) ||
                    File.GetLastWriteTimeUtc(path) != stamp) return null;
                if (replacement != null)
                {
                    type.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { replacement + ",0" });
                    // Do not overwrite a concurrent change or a newer reading.
                    if ((beforeSave != null && !beforeSave()) || (updates != null && updates.IsStopped) ||
                        File.GetLastWriteTimeUtc(path) != stamp ||
                        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                        (stillCurrent != null && !stillCurrent())) return null;
                    type.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
                    return replacement;
                }
                string location = (string)type.InvokeMember("IconLocation", BindingFlags.GetProperty, null, link, null);
                if (String.IsNullOrEmpty(location)) return null;
                int comma = location.LastIndexOf(',');
                if (comma < 0) return location.Trim().Trim('"');
                return location.Substring(comma + 1).Trim() == "0" ? location.Substring(0, comma).Trim().Trim('"') : null;
            }
            finally
            {
                if (link != null) Marshal.ReleaseComObject(link);
                Marshal.ReleaseComObject(shell);
            }
        }

        internal sealed class DesktopIconStorage
        {
            // The journal keeps the current link and recent rollback proofs, not the whole image cache.
            private const int SlotCount = 3;
            private const string Header = "CodexQuotaTray desktop icon publication 2";
            private const string StateName = "published.state";
            private readonly string directory;
            private string pool;
            private string unpublishedPool;
            private string currentIcon;

            internal sealed class Proof
            {
                internal string Identity;
                internal string Digest;

                internal bool Matches(Proof other)
                {
                    return other != null && Identity == other.Identity && Digest == other.Digest;
                }
            }

            private sealed class Entry
            {
                internal string Name;
                internal string Key;
                internal Proof File;
            }

            private sealed class State
            {
                internal Proof File;
                internal readonly List<Entry> Entries = new List<Entry>();
            }

            internal DesktopIconStorage(string root)
            {
                directory = Path.GetFullPath(Path.Combine(root, "quota-icons"));
            }

            internal string Restore(string path, bool allowLegacy = false)
            {
                currentIcon = path;
                try
                {
                    string candidate = PoolOf(path);
                    if (candidate == null) return null;
                    if (pool == null) pool = candidate;

                    State state = LoadState(candidate);
                    if (state == null) return null;
                    pool = candidate;
                    string name = Path.GetFileName(path);
                    Proof actual = ReadProof(path);
                    foreach (Entry entry in state.Entries)
                        if (SamePath(entry.Name, name) && entry.File.Matches(actual) &&
                            (allowLegacy || IsContentName(entry))) return entry.Key;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                return null;
            }

            // The UIA wait can outlive an icon file. Hold it read-only and
            // recheck the manifest, file identity and digest before saving.
            internal FileStream HoldForPin(string path, string key)
            {
                if (String.IsNullOrEmpty(key) || PoolOf(path) == null) return null;
                FileStream file = OpenRegular(path);
                if (file == null) return null;
                try
                {
                    if (Restore(path) == key) return file;
                }
                catch { file.Dispose(); throw; }
                file.Dispose();
                return null;
            }

            internal string Select(double primary, double secondary, string plan, string key, Func<bool> canPublish = null)
            {
                State state = pool == null ? null : LoadState(pool);
                if (state == null)
                {
                    if (pool == null || !SamePath(pool, unpublishedPool) ||
                        File.Exists(Path.Combine(pool, StateName)) || Directory.Exists(Path.Combine(pool, StateName)))
                    {
                        Directory.CreateDirectory(directory);
                        if (!IsRegularDirectory(directory)) return null;
                        pool = Path.Combine(directory, Guid.NewGuid().ToString("N"));
                        if (Directory.Exists(pool) || File.Exists(pool)) return null;
                        Directory.CreateDirectory(pool);
                        unpublishedPool = pool;
                    }
                    if (!IsRegularDirectory(directory) || !IsRegularDirectory(pool)) return null;
                }

                // Explorer caches the pixels by ICO path, even after SHCNE_UPDATEITEM.
                // An ICO path must never identify a different frame, including after restart.
                var recent = state == null ? new List<Entry>() : state.Entries;
                foreach (Entry entry in recent)
                {
                    if (key != entry.Key || !IsContentName(entry)) continue;
                    string path = Path.Combine(pool, entry.Name);
                    Proof cached;
                    if (TryReadCachedIcon(path, out cached) && entry.File.Matches(cached)) return path;
                }

                using (var image = new Draft(pool))
                using (var manifest = new Draft(pool))
                {
                    image.Write(delegate(FileStream stream) { WriteDesktopGauge(null, primary, secondary, plan, stream); });
                    // Keep the existing 32-hex filename format. Check the entire SHA-256 before
                    // reusing an older image, and never replace a conflicting file.
                    for (int offset = 0; offset <= 32; offset += 32)
                    {
                        string name = ContentName(image.File, offset);
                        string destination = Path.Combine(pool, name);
                        Proof existing;
                        if (!TryReadCachedIcon(destination, out existing)) continue;
                        if (existing != null && (existing.Digest != image.File.Digest ||
                            recent.Any(item => SamePath(item.Name, name) && !item.File.Matches(existing)))) continue;

                        var entry = new Entry { Name = name, Key = key, File = existing ?? image.File };
                        // Keep the active proof even if several publications in a row are canceled.
                        // Legacy journals may have two proofs for one rotating slot.
                        var previous = recent.Where(item => !SamePath(item.Name, name) &&
                            (IsContentName(item) || IsCurrentLegacyIcon(item)))
                            .OrderByDescending(item => SamePath(Path.Combine(pool, item.Name), currentIcon))
                            .Take(SlotCount - 1).ToList();
                        manifest.Write(delegate(FileStream stream)
                        {
                            SaveState(stream, manifest.File.Identity, pool, entry, previous);
                        });
                        if (!Publish(manifest, Path.Combine(pool, StateName), state == null ? null : state.File, canPublish)) return null;
                        unpublishedPool = null;
                        if (existing == null && !Publish(image, destination, null, canPublish)) return null;
                        return entry.File.Matches(ReadProof(destination)) ? destination : null;
                    }
                    throw new IOException("Conflicting desktop icon cache paths.");
                }
            }

            private bool IsCurrentLegacyIcon(Entry entry)
            {
                Proof actual;
                return SamePath(Path.Combine(pool, entry.Name), currentIcon) &&
                    TryReadCachedIcon(currentIcon, out actual) && entry.File.Matches(actual);
            }

            // A locked or unreadable cache entry is a conflict, never permission to replace it.
            private static bool TryReadCachedIcon(string path, out Proof file)
            {
                file = null;
                try
                {
                    file = ReadProof(path);
                    return file != null || (!File.Exists(path) && !Directory.Exists(path));
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }

            private static string ContentName(Proof file, int offset)
            {
                return file.Digest.Substring(offset, 32) + ".ico";
            }

            private static bool IsContentName(Entry entry)
            {
                return SamePath(entry.Name, ContentName(entry.File, 0)) || SamePath(entry.Name, ContentName(entry.File, 32));
            }

            private static bool Publish(Draft draft, string destination, Proof previous, Func<bool> canPublish)
            {
                for (int attempt = 0; ; attempt++)
                {
                    if (canPublish != null && !canPublish()) return false;
                    try
                    {
                        if (!IsRegularDirectory(Path.GetDirectoryName(destination)) || !draft.File.Matches(ReadProof(draft.Path)))
                            throw new IOException("Desktop icon publication changed before commit.");
                        if (previous == null)
                        {
                            File.Move(draft.Path, destination);
                            return true;
                        }

                        if (!previous.Matches(ReadProof(destination)) || (File.GetAttributes(destination) & FileAttributes.ReadOnly) != 0)
                            throw new IOException("Desktop icon destination changed before commit.");
                        File.Replace(draft.Path, destination, null);
                        return true;
                    }
                    catch (IOException error)
                    {
                        // Explorer or a scanner can briefly hold the inactive slot without delete sharing.
                        int code = error.HResult & 0xffff;
                        const int sharingViolation = 32, lockViolation = 33, unableToRemoveReplaced = 1175;
                        if (attempt >= 3 || (code != sharingViolation && code != lockViolation && code != unableToRemoveReplaced)) throw;
                        Thread.Sleep(20 << attempt);
                    }
                }
            }

            private static void SaveState(Stream stream, string identity, string poolPath, Entry entry, List<Entry> previous)
            {
                var state = new StringBuilder().AppendLine(Header).AppendLine(identity);
                AppendEntry(state, entry);
                foreach (Entry older in previous) AppendEntry(state, older);
                byte[] bytes = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(state.ToString()),
                    Entropy(poolPath), System.Security.Cryptography.DataProtectionScope.CurrentUser);
                stream.Write(bytes, 0, bytes.Length);
            }

            private static void AppendEntry(StringBuilder state, Entry entry)
            {
                state.Append(entry.Name).Append('\t').Append(entry.Key).Append('\t').Append(entry.File.Identity)
                    .Append('\t').AppendLine(entry.File.Digest);
            }

            private State LoadState(string poolPath)
            {
                if (!IsRegularDirectory(directory) || !IsRegularDirectory(poolPath)) return null;
                using (FileStream stream = OpenRegular(Path.Combine(poolPath, StateName)))
                {
                    if (stream == null || stream.Length == 0 || stream.Length > 16384) return null;
                    Proof file = GetProof(stream);
                    if (file == null) return null;
                    byte[] bytes = new byte[(int)stream.Length];
                    stream.Position = 0;
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int count = stream.Read(bytes, offset, bytes.Length - offset);
                        if (count == 0) return null;
                        offset += count;
                    }

                    try
                    {
                        bytes = System.Security.Cryptography.ProtectedData.Unprotect(bytes, Entropy(poolPath),
                            System.Security.Cryptography.DataProtectionScope.CurrentUser);
                    }
                    catch (System.Security.Cryptography.CryptographicException) { return null; }

                    var state = new State { File = file };
                    using (var reader = new StringReader(Encoding.UTF8.GetString(bytes)))
                    {
                        if (reader.ReadLine() != Header || reader.ReadLine() != file.Identity) return null;
                        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            string[] fields = line.Split('\t');
                            if (state.Entries.Count >= SlotCount + 1 || fields.Length != 4 || !IsIconName(fields[0]) ||
                                !IsIconKey(fields[1]) || !Regex.IsMatch(fields[2], "\\A[0-9A-F]{24}\\z") ||
                                !Regex.IsMatch(fields[3], "\\A[0-9A-F]{64}\\z")) return null;
                            if (!names.Add(fields[0]) && (!SamePath(fields[0], state.Entries[0].Name) ||
                                state.Entries.Exists(item => SamePath(item.Name, fields[0]) && item.File.Identity == fields[2]))) return null;
                            state.Entries.Add(new Entry { Name = fields[0], Key = fields[1],
                                File = new Proof { Identity = fields[2], Digest = fields[3] } });
                        }
                        if (names.Count == 0 || names.Count > SlotCount) return null;
                    }
                    return state;
                }
            }

            private string PoolOf(string path)
            {
                if (String.IsNullOrEmpty(path) || !IsIconName(Path.GetFileName(path))) return null;
                string folder = Path.GetDirectoryName(path);
                string name = Path.GetFileName(folder);
                Guid tag;
                return Guid.TryParseExact(name, "N", out tag) && SamePath(folder, Path.Combine(directory, name)) ? folder : null;
            }

            private static bool SamePath(string first, string second)
            {
                return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
            }

            private static bool IsRegularDirectory(string path)
            {
                return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
            }

            private static byte[] Entropy(string path)
            {
                return Encoding.UTF8.GetBytes(Header + "\n" + path.ToUpperInvariant());
            }

            private static bool IsIconName(string name)
            {
                Guid tag;
                return name.Length == 36 && name.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(name.Substring(0, 32), "N", out tag);
            }

            private static bool IsIconKey(string key)
            {
                int primary, secondary;
                bool mirror;
                return TryParseDesktopGaugeKey(key, out primary, out secondary, out mirror);
            }

            private static FileStream OpenRegular(string path)
            {
                try
                {
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
                    return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            }

            internal static Proof ReadProof(string path)
            {
                using (FileStream stream = OpenRegular(path))
                    return stream == null ? null : GetProof(stream);
            }

            private static Proof GetProof(FileStream stream)
            {
                string identity = FileIdentity(stream);
                if (identity == null || stream.Length == 0 || stream.Length > 1024 * 1024) return null;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    stream.Position = 0;
                    string digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                    return new Proof { Identity = identity, Digest = digest };
                }
            }

            private sealed class Draft : IDisposable
            {
                internal readonly string Path;
                internal Proof File;

                internal Draft(string poolPath)
                {
                    Path = System.IO.Path.Combine(poolPath, Guid.NewGuid().ToString("N") + ".tmp");
                }

                internal void Write(Action<FileStream> write)
                {
                    using (var stream = new FileStream(Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        string identity = FileIdentity(stream);
                        if (identity == null) throw new IOException("Cannot identify the desktop icon draft.");
                        File = new Proof { Identity = identity };
                        write(stream);
                        stream.Flush(true);
                        Proof verified = GetProof(stream);
                        if (verified == null) throw new IOException("Cannot verify the desktop icon draft.");
                        File = verified;
                    }
                }

                public void Dispose()
                {
                    if (File == null) return;
                    try
                    {
                        if (!IsRegularDirectory(System.IO.Path.GetDirectoryName(Path))) return;
                        bool owned;
                        using (FileStream stream = OpenRegular(Path))
                            owned = stream != null && (File.Digest == null ? File.Identity == FileIdentity(stream) : File.Matches(GetProof(stream)));
                        if (owned) System.IO.File.Delete(Path);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct FileInformation
            {
                internal FileAttributes Attributes;
                internal System.Runtime.InteropServices.ComTypes.FILETIME Created;
                internal System.Runtime.InteropServices.ComTypes.FILETIME Accessed;
                internal System.Runtime.InteropServices.ComTypes.FILETIME Written;
                internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
            }

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInformation info);

            private static string FileIdentity(FileStream stream)
            {
                FileInformation info;
                if (!GetFileInformationByHandle(stream.SafeFileHandle, out info) || info.Links != 1 ||
                    (info.IndexHigh == 0 && info.IndexLow == 0) ||
                    (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
                return info.Volume.ToString("X8") + info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
            }
        }

        // 绿色版开箱即用：确保桌面有指向本 exe 的快捷方式。
        internal static string ShortcutDestination(string desktop, string matchingLink, string fileName)
        {
            if (!String.IsNullOrEmpty(matchingLink)) return matchingLink;
            string candidate = Path.Combine(desktop, fileName);
            return File.Exists(candidate) || Directory.Exists(candidate) ? null : candidate;
        }
        private bool EnsureDesktopShortcut(bool force)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnkPath = ShortcutDestination(desktop, FindDesktopShortcut(desktop, Application.ExecutablePath), L.T("额度显示器.lnk"));
                if (lnkPath == null)
                {
                    ShowBalloon(L.T("额度显示器"), QuotaWindowText.Text("同名快捷方式指向其他程序。请先重命名原快捷方式。",
                        "同名のショートカットを先に変更してください。", "A different shortcut uses this name. Rename it first."));
                    return false;
                }
                if (File.Exists(lnkPath) && !force) return true;

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;

                object sh = Activator.CreateInstance(shellType);
                try
                {
                    object lnk = shellType.InvokeMember("CreateShortcut",
                        BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
                    Type lt = lnk.GetType();
                    lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk,
                        new object[] { Application.ExecutablePath });
                    lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk,
                        new object[] { root });
                    lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk,
                        new object[] { Application.ExecutablePath + ",0" });
                    lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk,
                        new object[] { L.T("Codex 额度显示器，右下角托盘") });
                    lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                    Marshal.ReleaseComObject(lnk);
                }
                finally
                {
                    Marshal.ReleaseComObject(sh);
                }

                Log("桌面快捷方式已创建：" + lnkPath);
                return true;
            }
            catch (Exception ex)
            {
                Log("创建桌面快捷方式失败：" + ex.Message);
                ShowBalloon(L.T("额度显示器"), QuotaWindowText.Text("无法创建快捷方式，请检查桌面写入权限。", "デスクトップの書き込み権限を確認してください。", "Cannot create the shortcut. Check desktop write access."));
                return false;
            }
        }

        private void ShowBalloon(string title, string text)
        {
            if (multiMode && multiAccounts != null && multiAccounts.ShowBalloon(title, text)) return;
            try
            {
                tray.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);
            }
            catch { }
        }

        private static string ClampTray(string s)
        {
            if (s == null) return "";
            if (s.Length <= 63) return s;
            return s.Substring(0, 62) + "…";
        }

        private static readonly Color TrackColor = Color.FromArgb(84, 96, 108);    // 冷灰蓝 #54606C

        private static Color LevelColor(double used)
        {
            return UiTheme.QuotaColor(QuotaWindow.Remaining(used));
        }

        private struct GaugeArc
        {
            public double Start, Span, Direction, StartX, StartY, EndX, EndY;
        }

        private static GaugeArc MakeGaugeArc(double radius, double startDeg, double spanDeg, double direction)
        {
            double start = startDeg * Math.PI / 180.0;
            double span = spanDeg * Math.PI / 180.0;
            double end = start + direction * span;
            return new GaugeArc { Start = start, Span = span, Direction = direction,
                StartX = radius * Math.Cos(start), StartY = radius * Math.Sin(start),
                EndX = radius * Math.Cos(end), EndY = radius * Math.Sin(end) };
        }

        // 到圆弧中心线的距离；端点采用真圆帽，与原版细线描边一致。
        private static double ArcDistanceSquared(GaugeArc arc, double x, double y, double angle, double radialDistance2)
        {
            double traveled = arc.Direction * (angle - arc.Start);
            while (traveled < 0.0) traveled += Math.PI * 2.0;
            while (traveled >= Math.PI * 2.0) traveled -= Math.PI * 2.0;
            if (traveled <= arc.Span) return radialDistance2;
            double sx = x - arc.StartX, sy = y - arc.StartY;
            double ex = x - arc.EndX, ey = y - arc.EndY;
            return Math.Min(sx * sx + sy * sy, ex * ex + ey * ey);
        }

        public static Bitmap RenderGauge(int size, double pUsed, double sUsed, bool hasData)
        {
            return RenderGaugeCore(size, pUsed, sUsed, hasData, false);
        }

        internal static Bitmap RenderTrayGauge(int size, double pUsed, double sUsed, bool hasData, bool roundUsage = false)
        {
            return RenderGaugeCore(size, pUsed, sUsed, hasData, true, roundUsage);
        }

        private static Bitmap RenderGaugeCore(int size, double pUsed, double sUsed, bool hasData, bool tray, bool roundUsage = false)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            double center = size / 2.0;
            // 托盘使用 32px 后由系统缩小，和 16/24px 资源一并做小尺寸光学校正。
            // 加粗时向内收，外径保持原样，避免裁边或把原版造型撑大。
            double halfStroke = size * (tray ? 1.5 : size <= 32 ? 1.3 : 1.15) / 24.0;
            double radius = size * (tray ? 12.0 : 11.9) / 24.0 - halfStroke;
            double halfStroke2 = halfStroke * halfStroke;
            double diamond = size * (tray ? 5.4 : 5.1) / 24.0;
            double p = NormalizeUsed(pUsed, hasData), s = NormalizeUsed(sUsed, hasData);
            // 托盘和桌面按整数绘制已用弧。
            if (roundUsage)
            {
                p = Math.Round(p);
                s = Math.Round(s);
            }
            // 截图中的上弧约 100°、下弧约 200°；两侧角间隔各约 30°。
            GaugeArc top = MakeGaugeArc(radius, -40.0, 100.0, -1.0);
            GaugeArc bottom = MakeGaugeArc(radius, -10.0, 200.0, 1.0);
            GaugeArc topColor = MakeGaugeArc(radius, -40.0 - 100.0 * p / 100.0, 100.0 * (1.0 - p / 100.0), -1.0);
            GaugeArc bottomColor = MakeGaugeArc(radius, -10.0 + 200.0 * s / 100.0, 200.0 * (1.0 - s / 100.0), 1.0);
            Color pColor = LevelColor(p), sColor = LevelColor(s);
            int samples = size <= 48 ? 8 : 4;
            int count = samples * samples;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int coverage = 0, red = 0, green = 0, blue = 0;
                for (int sy = 0; sy < samples; sy++)
                for (int sx = 0; sx < samples; sx++)
                {
                    double dx = x + (sx + 0.5) / samples - center;
                    double dy = y + (sy + 0.5) / samples - center;
                    Color color;
                    if (Math.Abs(dx) + Math.Abs(dy) <= diamond) color = TrackColor;
                    else
                    {
                        double r = Math.Sqrt(dx * dx + dy * dy);
                        if (Math.Abs(r - radius) > halfStroke) continue;
                        double angle = Math.Atan2(dy, dx);
                        double radial2 = (r - radius) * (r - radius);
                        bool upper = ArcDistanceSquared(top, dx, dy, angle, radial2) <= halfStroke2;
                        if (!upper && ArcDistanceSquared(bottom, dx, dy, angle, radial2) > halfStroke2) continue;
                        bool colored = hasData && (upper ? p < 100.0 && ArcDistanceSquared(topColor, dx, dy, angle, radial2) <= halfStroke2
                            : s < 100.0 && ArcDistanceSquared(bottomColor, dx, dy, angle, radial2) <= halfStroke2);
                        color = colored ? (upper ? pColor : sColor) : TrackColor;
                    }
                    coverage++; red += color.R; green += color.G; blue += color.B;
                }
                if (coverage != 0) bmp.SetPixel(x, y, Color.FromArgb(
                    (coverage * 255 + count / 2) / count,
                    (red + coverage / 2) / coverage, (green + coverage / 2) / coverage, (blue + coverage / 2) / coverage));
            }
            return bmp;
        }

        private static double NormalizeUsed(double used, bool hasData)
        {
            if (!hasData || double.IsNaN(used) || double.IsInfinity(used)) return 100.0;
            return Math.Max(0.0, Math.Min(100.0, used));
        }

        // ---------- 单额度：整圈一个环 ----------
        // 线宽、半径、中心菱形、额度配色全部沿用双环那套算式，一个参数都不另设。
        // 唯一区别：上下两段之间那两条 30° 断口被接上，变成连续的 360° 整圈。
        // 消耗从 12 点开始，Pro 逆时针，其他套餐保留顺时针。灰色为已用，彩色为剩余。
        private static bool HasProNotch(double used) { return used > 0 && used < 20; }

        private struct ProNotch
        {
            private readonly double radius, halfStroke, span, roundness, offset;

            private static double Smooth(double x)
            {
                x = Math.Max(0, Math.Min(1, x));
                return x * x * (3 - 2 * x);
            }

            internal ProNotch(int size, bool tray, double radius, double halfStroke, double used)
            {
                this.radius = radius;
                this.halfStroke = halfStroke;
                // The shell receives a 32px tray icon and typically displays it at 16px.
                int display = tray ? Math.Min(size, 16) : size;
                double minStep = Math.Max(1, Math.Sqrt(display / 18.0)) * size / display;
                double percent = 2 * Math.PI / 100;
                double boost = Math.Max(0, minStep / radius - percent);
                span = percent * used + boost * Math.Pow(Math.Max(0, (5 - used) / 4), 2);
                roundness = 0.18 + 0.82 * Smooth((used - 1) / 4);
                offset = roundness * Math.Asin(halfStroke / radius) * (1 - Smooth((used - 5) / 15));
            }

            internal bool InGap(double angle, double r)
            {
                // Work before mirroring. Only samples near 12 o'clock need cap math.
                double fromTop = angle + Math.PI / 2;
                if (fromTop <= -offset || fromTop >= span + offset) return false;
                double cosine = (radius * radius + r * r - halfStroke * halfStroke) / (2 * radius * r);
                double corner = roundness * Math.Acos(Math.Min(1, cosine));
                return fromTop > corner - offset && fromTop < span + offset - corner;
            }
        }

        internal static Bitmap RenderSingleGauge(int size, double used, bool hasData, bool tray, bool mirror = false, bool roundUsage = false)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            double center = size / 2.0;
            double halfStroke = size * (tray ? 1.5 : size <= 32 ? 1.3 : 1.15) / 24.0;
            double radius = size * (tray ? 12.0 : 11.9) / 24.0 - halfStroke;
            double halfStroke2 = halfStroke * halfStroke;
            double diamond = size * (tray ? 5.4 : 5.1) / 24.0;
            double u = NormalizeUsed(used, hasData);
            if (roundUsage) u = Math.Round(u);
            bool showNotch = hasData && mirror && HasProNotch(u);
            ProNotch notch = showNotch ? new ProNotch(size, tray, radius, halfStroke, u) : default(ProNotch);
            // 整圈从 12 点（-90°）顺时针；已用多少度，剩余就从那里开始画多少度。
            GaugeArc remain = MakeGaugeArc(radius, -90.0 + 360.0 * u / 100.0, 360.0 * (1.0 - u / 100.0), 1.0);
            Color levelColor = LevelColor(u);
            int samples = size <= 48 ? 8 : 4;
            int count = samples * samples;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int coverage = 0, red = 0, green = 0, blue = 0;
                for (int sy = 0; sy < samples; sy++)
                for (int sx = 0; sx < samples; sx++)
                {
                    double dx = x + (sx + 0.5) / samples - center;
                    double dy = y + (sy + 0.5) / samples - center;
                    Color color;
                    if (Math.Abs(dx) + Math.Abs(dy) <= diamond) color = TrackColor;
                    else
                    {
                        double r = Math.Sqrt(dx * dx + dy * dy);
                        if (Math.Abs(r - radius) > halfStroke) continue;
                        double angle = Math.Atan2(dy, dx);
                        double radial2 = (r - radius) * (r - radius);
                        bool colored = showNotch ? !notch.InGap(angle, r) :
                            hasData && u < 100.0 && ArcDistanceSquared(remain, dx, dy, angle, radial2) <= halfStroke2;
                        color = colored ? levelColor : TrackColor;
                    }
                    coverage++; red += color.R; green += color.G; blue += color.B;
                }
                if (coverage != 0) bmp.SetPixel(mirror ? size - 1 - x : x, y, Color.FromArgb(
                    (coverage * 255 + count / 2) / count,
                    (red + coverage / 2) / coverage, (green + coverage / 2) / coverage, (blue + coverage / 2) / coverage));
            }
            return bmp;
        }

        // 自检：用假数据把三档 × 两种套餐的触发过程跑一遍，写进文本，不弹任何窗口。
        internal static bool WriteNotifySelfTest(string path)
        {
            var report = new StringBuilder();
            report.AppendLine("额度提醒自检  " + Program.DisplayVersion + "  仅验证逻辑，不弹窗或播放声音");
            report.AppendLine("阈值按已用百分比列出，100% 耗尽单独检查。");
            var names = new[] { "低档", "中档", "高档" };
            var shortSteps = new[] { new[] { 75, 90 }, new[] { 25, 75, 90 }, new[] { 25, 50, 75, 90 } };
            var weeklySteps = new[] { new[] { 85, 95 }, new[] { 25, 50, 75, 90 },
                Enumerable.Range(1, 9).Select(i => i * 10).ToArray(), Enumerable.Range(1, 99).ToArray() };
            bool ok = true;
            for (int level = 0; level < 3; ++level)
            {
                report.AppendLine(names[level]);
                ok &= CheckNotifySteps(report, "Plus 5 小时", 300, NotifyRules.Tier(level), shortSteps[level]);
                foreach (string plan in new[] { "plus", "pro_100", "pro_200", "pro_500" })
                {
                    bool large = plan == "pro_200" || plan == "pro_500";
                    ok &= CheckNotifySteps(report, PlanNames.Title(plan) + " 7 天", 10080,
                        NotifyRules.LongTier(level, plan), weeklySteps[level + (large ? 1 : 0)]);
                }
            }
            report.AppendLine(ok ? "全部通过" : "发现异常");
            File.WriteAllText(path, report.ToString(), new UTF8Encoding(false));
            return ok;
        }

        private static bool CheckNotifySteps(StringBuilder report, string name, int minutes, int[] actual, int[] expected)
        {
            var rule = new NotifyWindow { thresholds = actual, WindowMinutes = minutes };
            double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), deadline = now + minutes * 60;
            bool ok = actual.SequenceEqual(expected) && rule.FireAt(0, deadline, false, now) == 0;
            for (int used = 1; used < 100; used++)
            {
                int step = Array.IndexOf(expected, used) >= 0 ? used : 0;
                ok &= rule.FireAt(used, deadline, false, ++now) == step && !rule.Exhausted;
                if (step == 0) continue;
                // Cross again after a small correction. A delivered step must stay silent.
                ok &= rule.FireAt(used - 0.1, deadline, false, ++now) == 0 &&
                    rule.FireAt(used, deadline, false, ++now) == 0;
            }
            ok &= rule.FireAt(100, deadline, false, ++now) == 0 && rule.Exhausted;
            ok &= rule.FireAt(100, deadline, false, ++now) == 0 && !rule.Exhausted;
            now = deadline + 1;
            deadline += minutes * 60;
            ok &= rule.FireAt(0, deadline, true, now) == 0 && rule.Recovered;
            ok &= rule.FireAt(expected[0], deadline, false, ++now) == expected[0];
            ok &= rule.FireAt(100, deadline, false, ++now) == 0 && rule.Exhausted;
            var cold = new NotifyWindow { thresholds = actual, WindowMinutes = minutes };
            ok &= cold.FireAt(100, deadline, false, now) == 0 && !cold.Exhausted;
            report.AppendLine("  " + name + "  [" + String.Join(",", actual) + "]  " +
                "首次静默、跨档去重、耗尽、重置后再提醒  " + (ok ? "通过" : "失败"));
            return ok;
        }

        // 桌面测试脚本用：按类型弹一次，配上对应的提示音
        internal static void RunToastDemo(string kind, string slot, string theme = null, string settingsDir = null)
        {
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            AppSettings prefs = AppSettings.Load(settingsDir ?? dir);
            L.AutoDetect();
            if (prefs.language != "auto") L.Lang = prefs.language;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            UiTheme.Set(theme == "light" || theme == "dark" ? theme : prefs.theme);

            string body, sound;
            bool dailyPaceDemo = kind == "daily-pace";
            bool resetCreditNew = kind == "reset-credit-new";
            bool resetCreditExpiring = kind == "reset-credit-expiring";
            bool earlyRecovery = kind == "7d-restored-early";
            bool restored = kind == "5h-restored" || kind == "7d-restored" || earlyRecovery;
            bool exhausted = kind == "5h-empty" || kind == "7d-empty";
            bool weekly = kind == "7d-empty" || kind == "7d-25" || kind == "7d-restored" || earlyRecovery;
            string window = weekly ? L.F("{0} 天", 7) : L.T("5 小时");
            if (resetCreditNew)
            {
                body = NotifyRules.ResetCreditNewBody(DateTimeOffset.UtcNow.AddDays(18).ToUnixTimeSeconds());
                sound = ResetVoucherSound;
            }
            else if (resetCreditExpiring)
            {
                body = NotifyRules.ResetCreditExpiringBody(DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds());
                sound = NoSound;
            }
            else if (dailyPaceDemo)
            {
                body = NotifyRules.DailyPaceBody();
                sound = DailyPaceSound;
            }
            else if (restored)
            {
                body = NotifyRules.RecoveryBody(weekly ? 7 : 0, earlyRecovery);
                sound = RecoverySoundFor(earlyRecovery);
            }
            else if (exhausted)
            {
                body = L.F("{0}额度已耗尽", window);
                sound = weekly ? "notify-7d-empty.wav" : "notify-5h-empty.wav";
            }
            else
            {
                int remaining = kind == "10" ? 10 : 25;
                body = L.F("{0}剩余 {1}%", window, remaining) + "\n" +
                    MultiTooltipCountdown(DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds());
                sound = "notify.wav";
            }

            int? demoPace = null;
            if (kind == "5h-empty") demoPace = 24;
            else if (kind == "7d-empty") demoPace = 0;
            else if (kind == "25") demoPace = 64;
            else if (kind == "10") demoPace = 18;
            else if (kind == "7d-25") demoPace = 32;

            string demoPlan = weekly || dailyPaceDemo || resetCreditNew || resetCreditExpiring ? "Pro500" : "Plus";
            QuotaActivity demoActivity = null;
            if (kind == "25") demoActivity = new QuotaActivity(300, 2, TimeSpan.FromMinutes(5));
            else if (kind == "10") demoActivity = new QuotaActivity(300, 2, TimeSpan.FromMinutes(1));
            else if (kind == "7d-25") demoActivity = new QuotaActivity(10080, 2, TimeSpan.FromMinutes(1));
            using (ToastForm form = new ToastForm(demoPlan, body, slot, ToastDemoEmail(slot), demoPace, activity: demoActivity))
            {
                AttachToastSound(form, dir, sound, Console.Error.WriteLine, prefs.notifySound, prefs.notifyVolume);
                Application.Run(form);
            }
        }

        internal static string ToastDemoEmail(string slot)
        {
            if (slot == "e") return "22***@department.product-development.example.com";
            if (slot != "d") return "22***@qq.com";
            // Match the different title and email font metrics in the borderline sample.
            if (L.Lang == "ja") return "22***@business.com";
            if (L.Lang == "en") return "22***@department.com";
            return "22***@regional-service.com";
        }

        // 探测本机 codex.exe 落在哪，写进文本，方便远程排查
        internal static void WriteCodexProbe(string path, string folder)
        {
            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrEmpty(folder))
            {
                sb.AppendLine("folder=" + folder + " exists=" + Directory.Exists(folder));
                string inFolder = CodexFinder.FindInFolder(folder);
                sb.AppendLine("inFolder=" + (string.IsNullOrEmpty(inFolder) ? "(none)" : inFolder));
            }
            string found = CodexFinder.Find();
            sb.AppendLine("found=" + (string.IsNullOrEmpty(found) ? "(none)" : found));
            sb.AppendLine("CODEX_CLI_PATH=" + (Environment.GetEnvironmentVariable("CODEX_CLI_PATH") ?? "(unset)"));

            string bin = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"OpenAI\Codex\bin");
            sb.AppendLine("localappdata-bin=" + bin + " exists=" + Directory.Exists(bin));

            string apps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            sb.AppendLine("windowsapps=" + apps + " exists=" + Directory.Exists(apps));

            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.ProcessName.IndexOf("codex", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string exe = null;
                        try { exe = p.MainModule.FileName; } catch { }
                        sb.AppendLine("proc " + p.ProcessName + " pid=" + p.Id + " exe=" + (exe ?? "(denied)"));
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }

            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        // 出识别界面的截图
        internal static void WriteLocatePreview(string dir, string pngPath)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Directory.CreateDirectory(dir);
            CodexLocateForm f = new CodexLocateForm("");
            f.Show();
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(30); }

            Rectangle r = f.Bounds;
            int pad = 16;
            double scale = 1.0;
            if (!Program.DpiAware)
            {
                try
                {
                    uint dpi = GetDpiForWindow(f.Handle);
                    if (dpi >= 96) scale = dpi / 96.0;
                }
                catch { }
            }

            int pw = (int)Math.Round((r.Width + pad * 2) * scale);
            int ph = (int)Math.Round((r.Height + pad * 2) * scale);
            int px = (int)Math.Round((r.Left - pad) * scale);
            int py = (int)Math.Round((r.Top - pad) * scale);
            using (Bitmap bmp = new Bitmap(pw, ph))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(px, py, 0, 0, new Size(pw, ph));
                bmp.Save(pngPath, ImageFormat.Png);
            }
            f.Close();
            f.Dispose();
        }

        // 真弹一次，让人看动画：滑进来 → 停 7 秒 → 滑回去
        internal static void RunToastLive(string wavPath)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            L.AutoDetect();
            UiTheme.Set("auto");
            ToastForm f = new ToastForm(L.T("额度提醒"), L.T("5 小时额度只剩 10%｜1 小时 51 分后恢复"), "a");
            AttachToastSound(f, Path.GetDirectoryName(Application.ExecutablePath), Path.GetFileName(wavPath), Console.Error.WriteLine);
            f.Show();
            DateTime until = DateTime.Now.AddSeconds(9);
            while (DateTime.Now < until)
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
        }

        // 出图：把自绘弹窗显示出来截图，同时放一次提示音，用于检查效果
        internal static void WriteToastPreview(string dir, string wavPath)
        {
            Directory.CreateDirectory(dir);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            L.AutoDetect();
            UiTheme.Set("auto");
            ToastForm f = new ToastForm(L.T("额度提醒"), L.T("5 小时额度还剩 19%｜2 小时 22 分后恢复"), "a");
            AttachToastSound(f, Path.GetDirectoryName(Application.ExecutablePath), Path.GetFileName(wavPath), Console.Error.WriteLine);
            f.Show();
            for (int i = 0; i < 24; i++)
            {
                Application.DoEvents();
                Thread.Sleep(30);
            }

            Rectangle r = f.Bounds;
            int pad = 16;
            // 本进程没声明 DPI 感知，窗体坐标是逻辑像素；截屏要用物理像素，
            // 所以按窗口 DPI 换算一下，否则截出来的位置会整体偏移。
            double scale = 1.0;
            if (!Program.DpiAware)
            {
                try
                {
                    uint dpi = GetDpiForWindow(f.Handle);
                    if (dpi >= 96) scale = dpi / 96.0;
                }
                catch { }
            }

            int pw = (int)Math.Round((r.Width + pad * 2) * scale);
            int ph = (int)Math.Round((r.Height + pad * 2) * scale);
            int px = (int)Math.Round((r.Left - pad) * scale);
            int py = (int)Math.Round((r.Top - pad) * scale);
            using (Bitmap bmp = new Bitmap(pw, ph))
            using (Graphics g = Graphics.FromImage(bmp))
            using (Bitmap toast = f.RenderCurrentSurface())
            {
                g.CopyFromScreen(px, py, 0, 0, new Size(pw, ph));
                // Live notifications are excluded from desktop capture to keep the backdrop clean.
                g.DrawImageUnscaled(toast, (int)Math.Round(pad * scale), (int)Math.Round(pad * scale));
                bmp.Save(Path.Combine(dir, "弹窗效果.png"), ImageFormat.Png);
            }

            f.Close();
            f.Dispose();
        }

        // 出图：现版双环 + Pro 单环的消耗过程，浅色与深色各一行，用于对照。
        internal static void WriteProPreview(string dir)
        {
            Directory.CreateDirectory(dir);
            string[] labels = new string[] { "现版 双环 40/40", "Pro 已用 40%", "Pro 已用 0%",
                "Pro 已用 25%", "Pro 已用 50%", "Pro 已用 75%", "Pro 已用 100%" };
            int cell = 200, gap = 16, labelH = 34;
            int cols = labels.Length;
            int width = cols * (cell + gap) + gap;
            int rowH = cell + labelH;
            int height = rowH * 2 + gap * 3;
            Color[] bgs = new Color[] { Color.FromArgb(244, 245, 247), Color.FromArgb(32, 34, 38) };
            Color[] fgs = new Color[] { Color.FromArgb(40, 44, 52), Color.FromArgb(228, 232, 238) };

            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var font = new Font("Microsoft YaHei", 10.5f))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                for (int row = 0; row < 2; row++)
                {
                    int top = gap + row * (rowH + gap);
                    using (var bg = new SolidBrush(bgs[row]))
                        g.FillRectangle(bg, 0, top - gap / 2, width, rowH + gap);
                    for (int i = 0; i < cols; i++)
                    {
                        int left = gap + i * (cell + gap);
                        double used = i == 1 ? 40.0 : (i - 2) * 25.0;
                        using (Bitmap tile = i == 0
                            ? RenderGauge(cell, 40, 40, true)
                            : RenderSingleGauge(cell, used, true, false, true))
                        {
                            g.DrawImageUnscaled(tile, left, top);
                        }
                        using (var fg = new SolidBrush(fgs[row]))
                            g.DrawString(labels[i], font, fg, left, top + cell + 6);
                    }
                }
                bmp.Save(Path.Combine(dir, "Pro单环预览.png"), ImageFormat.Png);
            }

            // 托盘实际就是 32px，放大 6 倍看一眼：整圈在小尺寸下会不会糊成一坨。
            int s32 = 32, zoom = 6, tw = s32 * zoom, tgap = 14, tlabel = 30;
            string[] tlabels = new string[] { "现版 32px", "Pro 0%", "Pro 25%", "Pro 50%", "Pro 75%", "Pro 100%" };
            int tcols = tlabels.Length;
            int twidth = tcols * (tw + tgap) + tgap;
            int theight = tw + tlabel + tgap * 2;
            using (var tb = new Bitmap(twidth, theight, PixelFormat.Format32bppArgb))
            using (var tg = Graphics.FromImage(tb))
            using (var tfont = new Font("Microsoft YaHei", 9.5f))
            {
                tg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                tg.Clear(Color.FromArgb(32, 34, 38));
                tg.InterpolationMode = InterpolationMode.NearestNeighbor;
                tg.PixelOffsetMode = PixelOffsetMode.Half;
                for (int i = 0; i < tcols; i++)
                {
                    int left = tgap + i * (tw + tgap);
                    double tu = (i - 1) * 25.0;
                    using (Bitmap t = i == 0
                        ? RenderTrayGauge(s32, 40, 40, true)
                        : RenderSingleGauge(s32, tu, true, true, true))
                    {
                        tg.DrawImage(t, new Rectangle(left, tgap, tw, tw));
                    }
                    using (var fg = new SolidBrush(Color.FromArgb(228, 232, 238)))
                        tg.DrawString(tlabels[i], tfont, fg, left, tgap + tw + 4);
                }
                tb.Save(Path.Combine(dir, "Pro单环-托盘尺寸.png"), ImageFormat.Png);
            }
        }

        // 单额度（Pro）：托盘上就是一个环
        private static Icon DrawSingleIcon(double used, bool hasData, bool mirror, bool roundUsage = false)
        {
            using (var bmp = RenderSingleGauge(32, used, hasData, true, mirror, roundUsage))
                return CopyBitmapIcon(bmp);
        }

        private static Icon DrawIcon(double pUsed, double sUsed, bool hasData, bool roundUsage = false)
        {
            using (var bmp = RenderTrayGauge(32, pUsed, sUsed, hasData, roundUsage))
                return CopyBitmapIcon(bmp);
        }

        private static Icon CopyBitmapIcon(Bitmap bitmap)
        {
            IntPtr handle = bitmap.GetHicon();
            try
            {
                using (Icon icon = Icon.FromHandle(handle))
                    return (Icon)icon.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }
        }

        private static Bitmap RenderShortcutGauge(int size, double pUsed, double sUsed, bool single, bool hasQuota, bool mirror, bool roundUsage)
        {
            return single ? RenderSingleGauge(size, sUsed, hasQuota, false, mirror, roundUsage)
                : RenderGaugeCore(size, pUsed, sUsed, hasQuota, false, roundUsage);
        }

        /// <summary>把同一个图案写成多尺寸 .ico，供 exe 和桌面快捷方式使用。</summary>
        public static void WriteIco(string path, double pUsed, double sUsed, bool single, bool hasQuota = true, bool mirror = false, bool roundUsage = false)
        {
            WriteIco(path, pUsed, sUsed, single, hasQuota, mirror, roundUsage, FileMode.Create);
        }

        private static void WriteIco(string path, double pUsed, double sUsed, bool single, bool hasQuota, bool mirror, bool roundUsage,
            FileMode mode, Stream output = null)
        {
            int[] sizes = new int[] { 16, 24, 32, 48, 64, 128, 256 };
            var pngs = new System.Collections.Generic.List<byte[]>();

            foreach (int s in sizes)
            {
                using (var bmp = RenderShortcutGauge(s, pUsed, sUsed, single, hasQuota, mirror, roundUsage))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    pngs.Add(ms.ToArray());
                }
            }

            using (var fs = output == null ? new FileStream(path, mode, FileAccess.Write, FileShare.None) : null)
            using (var bw = new BinaryWriter(output ?? fs, Encoding.UTF8, true))
            {
                bw.Write((short)0);                 // reserved
                bw.Write((short)1);                 // type = icon
                bw.Write((short)sizes.Length);      // count

                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int s = sizes[i];
                    bw.Write((byte)(s >= 256 ? 0 : s));   // width
                    bw.Write((byte)(s >= 256 ? 0 : s));   // height
                    bw.Write((byte)0);                    // palette
                    bw.Write((byte)0);                    // reserved
                    bw.Write((short)1);                   // color planes
                    bw.Write((short)32);                  // bpp
                    bw.Write(pngs[i].Length);
                    bw.Write(offset);
                    offset += pngs[i].Length;
                }
                for (int i = 0; i < sizes.Length; i++)
                {
                    bw.Write(pngs[i]);
                }
                bw.Flush();
            }
        }

        // 托盘专用：英文去掉 "resets in" 前缀，否则两条加起来超过 63 字符
        private static string CountdownTray(double unixSec)
        {
            if (L.Lang == "zh") return Countdown(unixSec);
            bool ja = L.Lang == "ja";
            if (unixSec <= 0) return ja ? "不明" : "unknown";
            TimeSpan left = QuotaWindowText.Until(unixSec, DateTimeOffset.UtcNow);
            if (left.TotalSeconds <= 0) return ja ? "まもなく" : "now";
            if (left.TotalDays >= 1)
                return ja
                    ? "あと" + (int)left.TotalDays + "日" + left.Hours + "時間"
                    : (int)left.TotalDays + "d " + left.Hours + "h";
            if (left.TotalHours >= 1)
                return ja
                    ? "あと" + left.Hours + "時間" + left.Minutes + "分"
                    : left.Hours + "h " + left.Minutes + "m";
            return ja
                ? "あと" + Math.Max(1, (int)left.TotalMinutes) + "分"
                : Math.Max(1, (int)left.TotalMinutes) + "m";
        }

        // 悬停提示用：距离恢复还有多久（不带刷新频率）
        private static string Countdown(double unixSec)
        {
            if (unixSec <= 0) return L.T("恢复时间未知");
            TimeSpan left = QuotaWindowText.Until(unixSec, DateTimeOffset.UtcNow);
            if (left.TotalSeconds <= 0) return L.T("即将恢复");

            if (left.TotalDays >= 1) return L.F("{0} 天 {1} 小时后恢复", (int)left.TotalDays, left.Hours);
            if (left.TotalHours >= 1) return L.F("{0} 小时 {1} 分后恢复", left.Hours, left.Minutes);
            return L.F("{0} 分钟后恢复", Math.Max(1, (int)left.TotalMinutes));
        }

        internal static string StartupMessage(string node)
        {
            return "启动（pid=" + Process.GetCurrentProcess().Id + "，version=" + Program.DisplayVersion +
                "，build=" + Program.BuildId + "，node=" + node + "）";
        }

        private void Log(string msg)
        {
            try
            {
                lock (logGate)
                {
                    // Keep the most recent complete lines, without overwriting a neighbouring backup.
                    const int limit = 2 * 1024 * 1024;
                    if (File.Exists(logPath) && new FileInfo(logPath).Length >= limit)
                    {
                        using (var file = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                        {
                            file.Seek(-limit / 2, SeekOrigin.End);
                            byte[] tail = new byte[limit / 2];
                            int n = file.Read(tail, 0, tail.Length);
                            int offset = Array.IndexOf(tail, (byte)10, 0, n) + 1;
                            file.Position = 0;
                            file.Write(tail, offset, n - offset);
                            file.SetLength(n - offset);
                        }
                    }
                    File.AppendAllText(logPath, DateTime.Now.ToString("MM-dd HH:mm:ss") + " " + msg + "\r\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        private void Shutdown()
        {
            if (contextDisposed) return;
            if (tray != null) tray.Visible = false;
            if (quotaSettingsForm != null) quotaSettingsForm.Hide();
            if (accountForm != null) accountForm.Hide();
            Dispose();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !contextDisposed)
            {
                contextDisposed = true;
                if (feedbackDelivery != null) feedbackDelivery.Dispose();
                StopDesktopUpdates();
                try { if (accountForm != null && !accountForm.IsDisposed) accountForm.StopForExit(); } catch { }
                try { if (multiAccounts != null) multiAccounts.Dispose(); } catch { }
                try { if (quotaTip != null && !quotaTip.IsDisposed) quotaTip.Dispose(); } catch { }
                try { if (quotaSettingsForm != null && !quotaSettingsForm.IsDisposed) quotaSettingsForm.Close(); } catch { }
                try { if (accountForm != null && !accountForm.IsDisposed) accountForm.Close(); } catch { }
                if (windowQuotaIcon != null) windowQuotaIcon.Dispose();
                try { accountsRequest.Dispose(); settingsRequest.Dispose(); displayRequest.Dispose(); detailsRequest.Dispose(); exitRequest.Dispose(); groupTestRequest.Dispose(); } catch { }
                try { uiTimer.Stop(); uiTimer.Dispose(); } catch { }
                try { if (tray != null) { tray.Visible = false; tray.Dispose(); } } catch { }
                try { if (currentIcon != null) currentIcon.Dispose(); } catch { }
                Log("已退出");
            }
            base.Dispose(disposing);
        }
    }
}
