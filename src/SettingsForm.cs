using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    internal sealed class SettingsAccount { internal string Slot, Source, Label, Plan, EmailMask, Quota, ReadError, ReadPhase, IdentityKey; internal int DisplayNumber; internal WindowInfo Primary, Secondary, AdditionalWindow; internal ResetCreditsInfo ResetCredits; internal DailyPaceProgress DailyPaceProgress; internal QuotaActivities Activities; internal DateTime LastSuccess; internal QuotaWindowFreshness Freshness; internal bool Failed; internal bool Visible; internal int NotifyLevel; internal int RefreshFailureCount = MultiAccountController.RefreshFailureNoticeThreshold; internal bool DailyPace = true; internal bool ResetCredit = true; }
    internal sealed class SettingsSnapshot
    {
        internal List<SettingsAccount> Accounts;
        internal string DesktopSlot, Language, Theme, AccountReadError;
        internal int DefaultNotifyLevel;
        internal bool NotifySound = true;
        internal int NotifyVolume = AppSettings.DefaultNotifyVolume;
        internal bool DefaultDailyPace = true;
        internal bool DefaultResetCredit = true;
        internal bool AutoUpdate = true;
        internal bool AutoStart, AccountsLoading, CodexMissing;
        internal AccountRefreshStatus AccountRefresh;
    }
    internal sealed partial class SettingsActions
    {
        internal Func<SettingsSnapshot> Read;
        internal Func<string,string> FeedbackReport;
        internal Func<Func<string,string>> FeedbackSnapshot;
        internal Func<Func<string,string>> BetaFeedbackSnapshot;
        internal Func<string,string> SubmitFeedback;
        internal Action ConnectAccounts, RefreshAll, LocateCodex, CreateShortcut, Exit;
        internal Func<string[], string, bool> SaveDisplay;
        internal Func<bool> RetryFailedAccounts;
        internal Func<string, bool> TrySetLanguage, TrySetTheme;
        internal Func<string, int, bool> SetAccountLevel;
        internal Func<int, bool> ApplyGlobalLevel;
        internal Func<bool, bool> ApplyGlobalDailyPace;
        internal Func<string, bool, bool> SetAccountDailyPace;
        internal Func<bool, bool> ApplyGlobalResetCredit;
        internal Func<string, bool, bool> SetAccountResetCredit;
        internal Func<bool, bool> SetNotifySound;
        internal Func<int, bool> SetNotifyVolume;
        internal Action<int> TestNotifyVolume;
        internal Action<string> SetLanguage, SetTheme;
        internal Func<bool, bool> SetAutoStart, SetAutoUpdate;
        internal Func<UpdateStatus> ReadUpdate;
        internal Action CheckUpdate, ApplyUpdate;
        internal Func<Version> ReadVersion;
    }

    internal sealed partial class QuotaSettingsForm : UiWindow
    {
        private readonly SettingsActions actions;
        private readonly UiFlowPanel sidebar, content;
        private readonly UiScrollBar scrollBar;
        private readonly WheelFilter wheelFilter;
        private readonly System.Windows.Forms.Timer scrollTimer = new System.Windows.Forms.Timer { Interval = 15 };
        private readonly Dictionary<Control, int> baseChildTops = new Dictionary<Control, int>();
        private double scrollTarget, scrollCurrent, overscroll;
        private int maxScroll, totalContentHeight, lastAppliedOffset = int.MinValue;
        private bool applyingScroll, restoringContentFocus;
        [DllImport("user32.dll")] private static extern IntPtr BeginDeferWindowPos(int numWindows);
        [DllImport("user32.dll")] private static extern IntPtr DeferWindowPos(IntPtr winPosInfo, IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool EndDeferWindowPos(IntPtr winPosInfo);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rectUpdate, IntPtr regionUpdate, uint flags);
        private readonly RadioButton[] navigation = new RadioButton[4];
        private bool updatingNavigation, resizingCards, restoringPage;
        private readonly Dictionary<string, SavedPage> inactivePages = new Dictionary<string, SavedPage>();
        private object[] pageInputs;
        private int choiceWidth;

        private sealed class SavedPage
        {
            internal Control[] Roots;
            internal object[] Inputs;
            internal SettingsSnapshot Data;
            internal int Width;
            internal void Dispose() { foreach (Control root in Roots) root.Dispose(); }
        }
        private readonly System.Windows.Forms.Timer themeTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer currentNoticeTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer refreshNoticeTimer = new System.Windows.Forms.Timer();
        private readonly ToolTip tips = new ToolTip();
        private Label versionLabel;
        private UpdateVersionRange versionRange;
        private Button updateButton, checkUpdateButton;
        private Label updateMessage;
        private UpdateStatus updateStatus;
        private bool cardLayoutQueued;
        private int? pendingGlobalLevel;
        private readonly Dictionary<string, FlowLayoutPanel> accountQuotaRows = new Dictionary<string, FlowLayoutPanel>();
        private Button accountRefreshButton;
        private Button retryRefreshButton;
        private UiLabel accountRefreshLabel, batchFailureLabel;
        private bool retryRequestRejected;
        private string page;
        private SettingsSnapshot snapshot;
        private readonly List<CheckBox> displayToggles = new List<CheckBox>();
        private UiComboBox desktop;
        private Label error;
        private Button saveDisplayButton;
        private string displayFeedback;
        private bool displayFeedbackWarning;
        private readonly Dictionary<string, KeyValuePair<string, bool>> displayDraft =
            new Dictionary<string, KeyValuePair<string, bool>>(StringComparer.Ordinal);
        private string desktopDraftSlot, desktopDraftIdentity;
        private readonly List<string> desktopSlots = new List<string>();
        private static readonly string[] Pages = { "accounts", "display", "notifications", "general" };
        private static readonly string[] PageNames = { "账号", "显示", "额度提醒", "通用" };
        private static readonly string[] Levels = { "关闭", "低档", "中档", "高档" };
        private static readonly string[] Appearances = { "跟随系统", "浅色", "深色" };
        // Settings layout uses one baseline gap for ordinary controls.  Small
        // explanatory captions may opt into a tighter margin explicitly.
        private int LayoutGap { get { return S(10); } }
        private int CardInset { get { return S(12); } }
        private int ControlHeight { get { return S(33); } }
        private int ShortSelectWidth { get { return S(184); } }
        private int LongSelectWidth { get { return S(252); } }
        private int CardPaddingSize { get { return CardInset; } }
        private const string DailyPaceHelpKey = "达到每日推荐用量时提醒。可按账号设置，关闭总开关会保留各账号的选择。";
        private const string DailyPaceTipKey = "根据 7 天剩余额度和距重置时间计算每日推荐用量。\n按重置时间划分额度日，提前重置后重新计时。每个账号每个额度日最多提醒一次。\n周额度耗尽或进入最后 24 小时后不再提醒。关闭提醒不影响计算和显示。";
        private const string ResetCreditHelpKey = "新券到账或临期时提醒。可按账号设置，关闭总开关会保留各账号的选择。";
        private const string ResetCreditTipKey = "收到新重置券时提醒，距过期 24 小时以内时静默提醒。\n关闭提醒后，仍可在「账号」页查看重置券数量和有效期。";
        private const string SoundTipKey = "控制所有账号的额度消耗、耗尽、恢复、提前重置、推荐用量和新券到账提示音。\n关闭声音或将音量调至 0% 仍会显示已开启的弹窗。重置券临期提醒始终静音。";
        private const string LevelOffKey = "关闭额度消耗、耗尽、恢复和提前重置提醒。\n推荐用量和重置券提醒由各自的开关控制。";
        private const string LevelEventsKey = "额度耗尽、恢复或提前重置时单独提醒。";
        private const string LevelSkipKey = "一次刷新跨过多个提醒点时，只提示最新余量。";
        private const string LevelHelpKey = "应用后会覆盖所有账号的额度档位，并设为新账号的默认档位。";

        private static readonly Dictionary<string, string[]> Translations = new Dictionary<string, string[]> {
            { "外观", new string[] { "外観", "Appearance" } },
            { "立即生效", new string[] { "すぐに適用", "Applies instantly" } },
            { "账号已更改，已清除该账号的未保存选择。", new string[] { "アカウントが変更されたため、そのアカウントの未保存の選択を解除しました。", "The account changed. Its unsaved selections were cleared." } },
            { "账号 {0}", new string[] { "アカウント {0}", "Account {0}" } },
            { "跟随系统", new string[] { "システム設定", "System" } },
            { "浅色", new string[] { "ライト", "Light" } },
            { "深色", new string[] { "ダーク", "Dark" } },
            { "连接账号后显示实时额度", new string[] { "連携後に最新の使用量を表示", "Connect an account to see live quota" } },
            { "账号与额度", new string[] { "アカウントと使用量", "Accounts & quota" } },
            { "选择通知区域与桌面显示的账号", new string[] { "トレイとデスクトップのアカウントを選択", "Choose accounts for the tray and desktop" } },
            { "管理各账号的弹窗与声音", new string[] { "アカウント別の通知と共通の通知音", "Account alerts and shared sounds" } },
            { "语言与系统", new string[] { "言語とシステム", "Language & system" } },
            { "程序与快捷方式", new string[] { "アプリとショートカット", "App & shortcuts" } },
            { "问题反馈", new string[] { "問題の報告", "Feedback" } },
            { "请勿填写密码、验证码或密钥。", new string[] { "パスワード、認証コード、API キーは入力しないでください。", "Leave out passwords, verification codes and API keys." } },
            { "文件仅保存在本机。请核对预览，确认后自行分享。", new string[] { "この PC にのみ保存します。内容を確認し、ご自身で共有してください。", "Saved on this PC. Check before sharing." } },
            { "问题描述", new string[] { "問題の説明", "Description" } },
            { "选填", new string[] { "任意", "Optional" } },
            { "已达 2000 字上限，请核对预览。", new string[] { "2000 文字に達しました。プレビューをご確認ください。", "2000-character limit reached. Please check the preview." } },
            { "报告预览", new string[] { "レポートのプレビュー", "Report preview" } },
            { "已自动脱敏，请核对内容", new string[] { "個人情報のマスクを確認してください", "Review the redacted text" } },
            { "保存为文本…", new string[] { "テキストで保存…", "Save as text…" } },
            { "发送反馈", new string[] { "報告を送信", "Send feedback" } },
            { "检查正式版", new string[] { "正式版を確認", "Check stable" } },
            { "安装正式版", new string[] { "正式版を入手", "Get stable" } },
            { "暂无可安装的正式版", new string[] { "インストールできる正式版はありません", "No eligible stable release is available." } },
            { "Beta 计划", new string[] { "ベータプログラム", "Beta program" } },
            { "请先加入 Beta 计划。", new string[] { "先にベータへ参加してください。", "Join the Beta program first." } },
            { "可直接编辑全文", new string[] { "全文を編集できます", "Edit the full report" } },
            { "只读 · 请在下方修改全文", new string[] { "読み取り専用 · 下で編集", "Read only · Edit below" } },
            { "环境和时间信息未脱敏。\n可先删改，发送时开发者将收到预览全文。", new string[] { "環境や日時がそのまま含まれます。送信すると開発者にプレビュー全文が届きます。不要な情報は先に削除できます。", "System details and times are visible. Sending shares the entire preview with the developer. Edit or remove private details first." } },
            { "报告含环境和时间信息。可编辑全文，保存只写入本机。", new string[] { "環境や日時が含まれます。編集してこの PC にのみ保存できます。", "Includes system details and times. Edit before saving locally." } },
            { "请先删除敏感信息或无效字符。", new string[] { "機密情報や無効な文字を削除してください。", "Remove sensitive details or invalid characters first." } },
            { "报告超过 16 KB，请删减后再试。", new string[] { "16 KB 以下に短くしてください。", "Shorten the report to 16 KB or less." } },
            { "报告不能为空。", new string[] { "レポートを入力してください。", "The report is empty." } },
            { "Beta 试用协定", new string[] { "ベータ利用規約", "Beta agreement" } },
            { "已参与计划", new string[] { "参加中", "Enrolled" } },
            { "参与计划", new string[] { "ベータに参加", "Join Beta" } },
            { "退出计划", new string[] { "ベータを退会", "Leave Beta" } },
            { "参与与退出", new string[] { "参加と退会", "Joining and leaving" } },
            { "点击「参与计划」即同意本协定。", new string[] { "「ベータに参加」を押すと本規約に同意します。", "Joining means you agree to these terms." } },
            { "参与状态保存在本机，可随时退出。正式版仍使用普通反馈，不会自动安装 Beta。", new string[] { "参加状況はこの PC に保存されます。正式版は通常の報告を使い、ベータは自動でインストールされません。", "Enrollment is saved on this PC. The stable build keeps standard feedback and won't install Beta automatically." } },
            { "无法保存选择，请稍后重试。", new string[] { "設定を保存できません。もう一度お試しください。", "Could not save your choice. Try again." } },
            { "额外诊断信息", new string[] { "追加の診断情報", "Additional diagnostics" } },
            { "加入后，仅在 Beta 版打开反馈时才会在本机汇总系统版本、开机和程序启动时间、近期查询与故障、各账号位置的额度重置记录。这些时间可能透露你的使用习惯。", new string[] { "参加後、ベータ版の報告画面を開いた時に OS、起動時刻、最近の照会や障害、各アカウント枠の使用枠リセット履歴をこの PC で集計します。時刻から利用習慣がわかる場合があります。", "After joining, opening feedback in Beta compiles OS details, boot and app start times, recent requests, failures and quota resets by account slot on this PC. Times may reveal usage patterns." } },
            { "发送前由你决定", new string[] { "送信前に確認", "You decide what to share" } },
            { "可编辑或删除预览中的任何内容。保存只写入本机。点击发送才会把预览全文发给开发者，离线时在本机暂存并重试。请勿填写密码、验证码或密钥。", new string[] { "プレビューは自由に編集できます。保存先はこの PC です。送信を押すと全文が開発者に届き、オフラインなら端末に保存して再試行します。パスワードや認証コード、鍵を入力しないでください。", "Edit or delete anything in the preview. Saving is local. Only Send shares the preview with the developer. Offline reports wait on this PC and retry. Leave out passwords, codes and keys." } },
            { "退出与版本切换", new string[] { "退会と正式版への切り替え", "Leaving and switching builds" } },
            { "可随时在「通用」退出，随即恢复普通反馈，已提交的报告仍会送达。退出不会替换程序。可检查并手动安装同系列或更高的正式版。", new string[] { "「一般」でいつでも退会できます。通常の報告に戻り、送信済みの依頼は継続します。アプリは変わりません。同じ系列か新しい正式版は手動で確認しインストールできます。", "Leave anytime in General to restore standard feedback. Submitted reports still go through. Leaving keeps this build installed. Check for a matching or newer stable release to install it manually." } },
            { "无法提交反馈，请稍后重试。", new string[] { "送信できません。後でもう一度お試しください。", "Could not submit feedback. Try again later." } },
            { "已提交此反馈。", new string[] { "この内容は送信手続き済みです。", "This feedback has already been submitted." } },
            { "文本文件", new string[] { "テキスト ファイル", "Text files" } },
            { "无法生成预览，请重试。", new string[] { "プレビューを作成できません。再試行してください。", "Preview unavailable. Try again." } },
            { "保存失败，请换个位置重试。", new string[] { "保存できません。別の場所をお試しください。", "Could not save. Try another location." } },
            { "软件更新", new string[] { "アプリの更新", "App updates" } },
            { "检查更新", new string[] { "更新を確認", "Check for updates" } },
            { "更新", new string[] { "更新", "Update" } },
            { "正在检查更新…", new string[] { "更新を確認中…", "Checking for updates…" } },
            { "已是最新版本", new string[] { "最新バージョンです", "You’re up to date" } },
            { "安装补丁", new string[] { "パッチを適用", "Install patch" } },
            { "有可用补丁", new string[] { "パッチがあります", "Patch available" } },
            { "可更新到 {0}", new string[] { "{0} に更新できます", "Version {0} is available" } },
            { "正在下载补丁…", new string[] { "パッチをダウンロード中…", "Downloading patch…" } },
            { "正在下载 {0}…", new string[] { "{0} をダウンロード中…", "Downloading {0}…" } },
            { "正在重启并应用更新…", new string[] { "再起動して更新を適用中…", "Restarting to apply the update…" } },
            { "检查失败，请重试。", new string[] { "更新を確認できませんでした。再試行してください。", "Could not check for updates. Try again." } },
            { "更新失败，请重试。", new string[] { "更新できませんでした。再試行してください。", "Could not update. Try again." } },
            { "额度显示器设置", new string[] { "使用量表示の設定", "Quota Display Settings" } },
            { "额度显示器", new string[] { "使用量表示", "Quota Display" } },
            { "设置", new string[] { "設定", "Settings" } },
            { "账号", new string[] { "アカウント", "Accounts" } },
            { "显示", new string[] { "表示", "Display" } },
            { "额度提醒", new string[] { "使用量の通知", "Quota Alerts" } },
            { "通用", new string[] { "一般", "General" } },
            { "关闭", new string[] { "オフ", "Off" } },
            { "低档", new string[] { "低", "Low" } },
            { "中档", new string[] { "中", "Medium" } },
            { "高档", new string[] { "高", "High" } },
            { LevelOffKey, new string[] {
                "消費、使い切り、回復、早期リセットの通知をオフにします。\n推奨使用量とリセット券の通知は個別に設定できます。",
                "Turn off usage, exhaustion, recovery and early reset alerts.\nRecommended usage and reset passes have separate switches." } },
            { "仅对本账号立即生效。", new string[] { "このアカウントにすぐ反映されます。", "Applies immediately to this account." } },
            { "点击「应用到全部账号」后生效。", new string[] { "「すべてに適用」を押すと反映されます。", "Select “Apply to all” to save this level." } },
            { "5小时：", new string[] { "5時間：", "5-hour: " } },
            { "7天：", new string[] { "7日間：", "7-day: " } },
            { "剩{0}时提醒", new string[] { "残り{0}で通知", "Alert at {0} remaining" } },
            { "每消耗{0}%提醒一次", new string[] { "{0}%消費ごとに通知", "Alert for each {0}% used" } },
            { LevelEventsKey, new string[] { "使い切った時、回復時、早期リセット時は別途通知します。", "Separate alerts when quota is exhausted, restored or reset early." } },
            { LevelSkipKey, new string[] { "複数の通知基準を一度に超えた場合は最新の残量のみ通知します。", "If one refresh crosses several thresholds, only the latest balance is shown." } },
            { "其他账号", new string[] { "その他のアカウント", "Other accounts" } },
            { "{0}、{1}", new string[] { "{0}、{1}", "{0} and {1}" } },
            { "、", new string[] { "、", ", " } },
            { "本地绑定正在使用中，请稍后重试。", new string[] { "連携情報を使用中です。後でもう一度お試しください。", "Bindings are busy. Please retry shortly." } },
            { "本地绑定文件无法读取，请检查文件权限后重试。", new string[] { "連携情報のアクセス権を確認して再試行してください。", "Cannot read bindings. Check file access and retry." } },
            { "正在读取账号…", new string[] { "アカウントを読み込み中…", "Loading accounts…" } },
            { "未绑定任何账号", new string[] { "連携済みアカウントなし", "No linked accounts" } },
            { "未识别到 Codex", new string[] { "Codex が見つかりません", "Codex not found" } },
            { "本机 Codex 暂不可用", new string[] { "この PC の Codex は現在利用できません", "Local Codex is temporarily unavailable" } },
            { "无法读取本地绑定，请手动刷新。", new string[] { "連携情報を読み取れません。手動で更新してください。", "Could not read local bindings. Refresh to retry." } },
            { "尚未绑定账号", new string[] { "アカウントがまだ接続されていません", "No accounts connected yet" } },
            { "刷新额度", new string[] { "使用量を更新", "Refresh quota" } },
            { "正在刷新", new string[] { "更新中", "Refreshing" } },
            { "刷新成功", new string[] { "更新完了", "Refreshed" } },
            { "部分刷新失败", new string[] { "一部更新失敗", "Some failed" } },
            { "刷新失败", new string[] { "更新失敗", "Refresh failed" } },
            { "重试失败账号", new string[] { "失敗したアカウントを再試行", "Retry failed accounts" } },
            { "未能开始重试，请再次尝试。", new string[] { "再試行を開始できませんでした。もう一度お試しください。", "Could not start the retry. Try again." } },
            { "未更新：{0}", new string[] { "未更新：{0}", "Not updated: {0}" } },
            { "上次成功 {0}", new string[] { "前回の成功 {0}", "Last successful at {0}" } },
            { "上次额度", new string[] { "前回の残量", "Last known" } },
            { "绑定账号", new string[] { "アカウントを連携", "Connect an account" } },
            { "重试读取", new string[] { "再読み込み", "Retry loading" } },
            { "检查网络后再刷新。", new string[] { "ネット接続を確認して再試行してください。", "Check your connection and try again." } },
            { "服务暂时限制刷新，请稍后再试。", new string[] { "更新が一時的に制限されています。しばらくしてから再試行してください。", "Refresh is temporarily rate limited. Try again shortly." } },
            { "其他账号操作尚未完成，请稍后再刷新。", new string[] { "別のアカウント操作が終わってから、もう一度更新してください。", "Wait for the other account operation to finish, then refresh again." } },
            { "额度查询组件暂时不可用，可再次尝试刷新。", new string[] { "利用枠の確認プログラムを利用できません。再試行できます。", "The quota query helper is unavailable. You can try again." } },
            { "请先绑定账号。", new string[] { "先にアカウントを連携してください。", "Connect an account first." } },
            { "查询超时，可以再次点击刷新。", new string[] { "確認がタイムアウトしました。更新を再試行できます。", "The query timed out. You can refresh again." } },
            { "可以再次点击刷新。", new string[] { "更新を再試行できます。", "You can refresh again." } },
            { "绑定或更改账号", new string[] { "アカウント管理", "Manage accounts" } },
            { "选择要显示的账号", new string[] { "表示するアカウントを選択", "Choose accounts to display" } },
            { "桌面快捷方式图标", new string[] { "デスクトップのショートカットアイコン", "Desktop shortcut icon" } },
            { "自动", new string[] { "自動", "Automatic" } },
            { "保存显示设置", new string[] { "表示設定を保存", "Save display settings" } },
            { "请至少选择一个显示账号。", new string[] { "表示するアカウントを1つ以上選択してください。", "Select at least one account to display." } },
            { "保存失败，请重试。", new string[] { "保存できませんでした。もう一度お試しください。", "Could not save. Try again." } },
            { "已保存。", new string[] { "保存しました。", "Saved." } },
            { "应用到全部账号", new string[] { "すべてに適用", "Apply to all" } },
            { LevelHelpKey, new string[] { "全アカウントに適用し、新規アカウントの既定値にします。", "Apply replaces all account levels and sets the default for new accounts." } },
            { "默认额度提醒档位", new string[] { "既定の使用量通知レベル", "Default quota alert level" } },
            { "已暂停", new string[] { "一時停止中", "Paused" } },
            { "待应用", new string[] { "未適用", "Not applied" } },
            { "推荐用量提醒", new string[] { "推奨使用量アラート", "Recommended usage alert" } },
            { DailyPaceHelpKey, new string[] {
                "1日の目安で通知。オフでも個別設定は保持されます。",
                "Daily target alert. Turning it off keeps account settings." } },
            { DailyPaceTipKey, new string[] {
                "7日間の残量とリセットまでの時間から1日の目安を計算します。\nリセット時刻を基準に各アカウントで1日1回まで通知します。早期リセットで新しい日が始まります。\n残量ゼロまたはリセットまで24時間以内は通知しません。オフでも計算と表示は続きます。",
                "The daily guide uses remaining 7-day quota and time until reset.\nEach account gets at most one alert per quota day, based on reset time.\nAn early reset starts a new day. No alert at zero or in the final 24 hours.\nTurning alerts off keeps the guide visible and up to date." } },
            { "重置券提醒", new string[] { "リセット券アラート", "Reset pass alerts" } },
            { ResetCreditHelpKey, new string[] {
                "新規付与と期限間近に通知。オフでも個別設定は保持されます。",
                "New or expiring passes. Turning it off keeps account settings." } },
            { ResetCreditTipKey, new string[] {
                "新しいリセット券の付与時に通知し、期限まで24時間以内になると無音で通知します。\nオフでも「アカウント」で枚数と有効期限を確認できます。",
                "Alerts for new reset passes. Expiry alerts within 24h are always silent.\nPass counts and expiry dates remain visible in Accounts with alerts off." } },
            { "全局提醒声音", new string[] { "全アカウント共通の通知音", "Global alert sounds" } },
            { SoundTipKey, new string[] {
                "全アカウントの消費、使い切り、回復、早期リセット、推奨使用量、新しいリセット券の通知音を設定します。\nオフや音量0%でも有効な通知は表示されます。リセット券の期限通知は常に無音です。",
                "Controls sounds for all accounts, including usage, exhaustion, recovery,\nearly resets, recommended usage and new reset passes.\nTurning sounds off or setting volume to 0% keeps enabled pop-ups visible.\nPass expiry alerts are always silent." } },
            { "试听普通额度提醒音效，不同提醒的音效可能不同。", new string[] {
                "通常の使用量通知の音を試聴します。通知の種類によって音が異なります。",
                "Preview the standard quota alert sound. Other alerts may sound different." } },
            { "提醒音量", new string[] { "通知音量", "Alert volume" } },
            { "试听", new string[] { "試聴", "Test" } },
            { "静音", new string[] { "消音", "Mute" } },
            { "轻声", new string[] { "小", "Soft" } },
            { "适中", new string[] { "中", "Mid" } },
            { "响亮", new string[] { "大", "Loud" } },
            { "最大", new string[] { "最大", "Max" } },
            { "各账号提醒设置", new string[] { "アカウント別の通知設定", "Per-account alert settings" } },
            { "语言", new string[] { "言語", "Language" } },
            { "开机启动", new string[] { "Windowsの起動時に開始", "Start with Windows" } },
            { "有更新时自动更新", new string[] { "自動更新", "Auto-update" } },
            { "创建桌面快捷方式", new string[] { "デスクトップにショートカットを作成", "Create desktop shortcut" } },
            { "手动选择 Codex", new string[] { "Codex を選択", "Locate Codex" } },
            { "退出程序", new string[] { "アプリを終了", "Exit application" } },
            { "今日推荐用量", new string[] { "本日の推奨目安", "Today's pace" } },
            { "仅参考", new string[] { "目安", "Guide" } },
            { "按 7 天剩余额度与距重置天数计算的今日参考用量，非硬性上限。", new string[] { "7日間の残量とリセットまでの日数から算出した1日の目安です。実際の上限ではありません。", "Suggested daily share based on your 7-day quota and days until reset. Advisory only, not a hard limit." } }
        };
        private string T(string text)
        {
            return Translate(text, CurrentLanguage);
        }
        internal string CurrentLanguage { get { return snapshot == null ? "zh" : snapshot.Language; } }
        internal static string Translate(string text, string lang)
        {
            if (text == null) return "";
            if (String.IsNullOrEmpty(lang) || lang == "auto") lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            string[] values;
            if (!Translations.TryGetValue(text, out values)) return text;
            if (lang == "ja") return values[0];
            if (lang == "en") return values[1];
            return text;
        }
        private string VersionCaption()
        {
            return actions.ReadVersion == null ? Program.DisplayVersion : actions.ReadVersion().ToString(4);
        }

        internal QuotaSettingsForm(SettingsActions actions, string page)
        {
            if (actions == null || actions.Read == null) throw new ArgumentNullException("actions");
            this.actions = actions;
            tips.AutoPopDelay = 12000;
            tips.InitialDelay = 350;
            tips.ReshowDelay = 150;
            tips.ShowAlways = true;
            Text = "额度显示器设置";
            TitlePrimary = "额度显示器"; TitleSecondary = "设置";
            ShowIcon = true;
            Size area = Screen.FromPoint(Cursor.Position).WorkingArea.Size;
            Size = new Size(Math.Min(S(800), area.Width), Math.Min(S(520), area.Height));
            MinimumSize = new Size(Math.Min(S(680), area.Width), Math.Min(S(430), area.Height));
            Font = UiTheme.UiFont(10.5f);
            StartPosition = FormStartPosition.CenterScreen;
            sidebar = new UiFlowPanel();
            sidebar.Name = "sidebar";
            sidebar.Dock = DockStyle.Left;
            sidebar.Width = S(152);
            sidebar.Padding = new Padding(S(10), S(8), S(10), S(8));
            sidebar.FlowDirection = FlowDirection.TopDown;
            sidebar.WrapContents = false;
            for (int i = 0; i < Pages.Length; i++)
            {
                string target = Pages[i];
                RadioButton nav = new UiNavigation();
                nav.Name = "nav-" + target;
                nav.Appearance = Appearance.Button;
                nav.TextAlign = ContentAlignment.MiddleLeft;
                nav.Size = new Size(S(132), S(36));
                nav.Margin = new Padding(0, 0, 0, S(4));
                nav.CheckedChanged += delegate { if (!updatingNavigation && nav.Checked) Navigate(target); };
                navigation[i] = nav;
                sidebar.Controls.Add(nav);
            }
            content = new UiFlowPanel();
            content.Name = "content";
            content.Dock = DockStyle.Fill;
            content.FlowDirection = FlowDirection.TopDown;
            content.WrapContents = false;
            content.AutoScroll = false;
            // Keep the scrollbar outside the fill panel's paint area, within the right inset.
            Padding = new Padding(0, ScaledCaptionHeight, S(16), 0);
            content.Padding = new Padding(S(18), S(15), S(18) - Padding.Right, S(14));
            content.GetCustomScroll = delegate { return new Point(0, -(int)Math.Round(scrollCurrent)); };
            content.SetCustomScroll = delegate(Point pt)
            {
                int target = pt.Y < 0 ? -pt.Y : pt.Y;
                scrollTarget = scrollCurrent = Math.Max(0, Math.Min(maxScroll, target));
                overscroll = 0;
                scrollTimer.Stop();
                ApplyCustomScroll();
            };
            content.AfterCustomLayout = delegate { CaptureBasePositionsAndApplyScroll(); };
            content.ControlAdded += delegate(object sender, ControlEventArgs args) { if (!restoringPage) TrackContentFocus(args.Control); };
            scrollBar = new UiScrollBar();
            scrollBar.Name = "content-scrollbar";
            scrollBar.Visible = false;
            scrollBar.Scrolled += delegate(double value)
            {
                scrollTarget = scrollCurrent = Math.Max(0, Math.Min(maxScroll, value));
                overscroll = 0;
                scrollTimer.Stop();
                ApplyCustomScroll(true);
            };
            scrollBar.WheelDelta += delegate(int delta) { HandleWheelDelta(delta); };
            scrollTimer.Tick += delegate { StepScrollAnimation(); };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) StopQuotaRefills(); };
            VisibleChanged += delegate { if (!Visible) StopQuotaRefills(); };
            wheelFilter = new WheelFilter(this);
            Application.AddMessageFilter(wheelFilter);
            Controls.Add(content);
            Controls.Add(sidebar);
            Controls.Add(scrollBar);
            scrollBar.BringToFront();
            versionLabel = new UiLabel();
            versionLabel.Name = "version-label";
            versionLabel.AutoSize = true;
            versionLabel.Text = VersionCaption();
            Font versionFont = UiTheme.UiFont(8.5f);
            versionLabel.Font = versionFont;
            versionLabel.Disposed += delegate { versionFont.Dispose(); };
            versionLabel.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            versionLabel.Location = new Point(S(18), Math.Max(0, ClientSize.Height - versionLabel.PreferredHeight - S(11)));
            Controls.Add(versionLabel);
            versionLabel.BringToFront();
            if (actions.ApplyUpdate != null)
            {
                versionRange = new UpdateVersionRange { Name = "update-version-range", Font = versionFont };
                Controls.Add(versionRange);
                versionRange.BringToFront();
                updateButton = Button("更新", true, delegate { Call(actions.ApplyUpdate); RefreshReleaseStatus(); });
                updateButton.Name = "version-update";
                updateButton.AutoSize = false;
                updateButton.Size = new Size(S(116), ControlHeight);
                updateButton.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
                updateButton.Visible = false;
                Controls.Add(updateButton);
                updateButton.BringToFront();
                ClientSizeChanged += delegate { PositionVersionFooter(); };
                versionLabel.SizeChanged += delegate { PositionVersionFooter(); };
            }
            content.SizeChanged += delegate
            {
                ResizeCards();
                if (cardLayoutQueued || !content.IsHandleCreated) return;
                cardLayoutQueued = true;
                // The scroll panel finishes its own resize after SizeChanged.
                content.BeginInvoke((MethodInvoker)delegate
                {
                    cardLayoutQueued = false;
                    if (!content.IsDisposed) content.PerformLayout();
                });
            };
            Navigate(page);
            Shown += delegate { ResizeCards(); pageInputs = PageInputs(snapshot); };
            UiTheme.Hook(this);
            themeTimer.Interval = 2000;
            themeTimer.Tick += delegate { UiTheme.RefreshSystem(); RefreshReleaseStatus(); };
            themeTimer.Start();
            currentNoticeTimer.Tick += delegate { RefreshReleaseStatus(true); };
            refreshNoticeTimer.Tick += delegate
            {
                refreshNoticeTimer.Stop();
                if (page == "accounts" && UpdateAccountRefresh()) ResizeCards();
            };
        }

        internal string CurrentPage { get { return page; } }

        internal static string PageOrAccounts(string page)
        {
            return Array.IndexOf(Pages, page) >= 0 ? page : "accounts";
        }

        internal void Navigate(string page)
        {
            string nextPage = PageOrAccounts(page);
            bool samePage = this.page == nextPage;
            if (samePage && nextPage == "display" && desktop != null) return;
            if (samePage && nextPage == "accounts" && snapshot != null) { RefreshAccounts(); return; }
            if (!samePage && snapshot != null)
            {
                if (this.page == "accounts") StopQuotaRefills();
                refreshNoticeTimer.Stop();
                EndRename(true, false);
                // Detaching should not make the entire tree inherit the system font twice.
                foreach (Control root in content.Controls)
                    if (root.Font == Font) root.Font = Font;
                inactivePages[this.page] = new SavedPage { Inputs = pageInputs, Data = snapshot,
                    Roots = content.Controls.Cast<Control>().ToArray(), Width = content.ClientSize.Width };
            }
            this.page = nextPage;
            Reload(samePage);
        }

        internal void Reload() { Reload(true); }

        private SettingsSnapshot ReadSnapshot()
        {
            SettingsSnapshot current = actions.Read() ?? new SettingsSnapshot();
            if (current.Accounts == null) current.Accounts = new List<SettingsAccount>();
            return current;
        }

        internal void RefreshAccounts()
        {
            if (page == "general") return;
            SettingsSnapshot current = ReadSnapshot();
            bool sameAccounts = current.Accounts.Count == snapshot.Accounts.Count &&
                current.AccountsLoading == snapshot.AccountsLoading && current.CodexMissing == snapshot.CodexMissing &&
                current.AccountReadError == snapshot.AccountReadError;
            for (int i = 0; sameAccounts && i < current.Accounts.Count; i++)
            {
                SettingsAccount before = snapshot.Accounts[i], after = current.Accounts[i];
                sameAccounts = before.Slot == after.Slot && before.Source == after.Source && before.DisplayNumber == after.DisplayNumber &&
                    before.Plan == after.Plan && before.EmailMask == after.EmailMask && before.IdentityKey == after.IdentityKey &&
                    (page != "display" || before.Visible == after.Visible) &&
                    (page != "notifications" || AlertWindows(before) == AlertWindows(after));
            }
            if (page == "display") sameAccounts &= current.DesktopSlot == snapshot.DesktopSlot;
            if (page == "accounts")
                sameAccounts &= current.Accounts.Count == accountQuotaRows.Count &&
                    current.Accounts.All(account => accountQuotaRows.ContainsKey(account.Slot));
            if (!sameAccounts)
            {
                Reload(true, current);
                return;
            }

            if (page != "accounts") return;
            snapshot = current;
            RefreshAccountReadings(CaptureQuotaBars());
        }

        private void StopQuotaRefills()
        {
            foreach (var row in accountQuotaRows.Values)
                foreach (QuotaMeter meter in row.Controls) meter.StopRefill();
        }

        // The account list can rebuild, or another duration can move a meter to a different row.
        // Keep one frame of the visible page only, keyed by the binding and the actual duration.
        private Dictionary<object, QuotaMeter.BarState> CaptureQuotaBars()
        {
            if (page != "accounts" || !Visible || WindowState == FormWindowState.Minimized) return null;
            var bars = new Dictionary<object, QuotaMeter.BarState>();
            foreach (var row in accountQuotaRows.Values)
                foreach (QuotaMeter meter in row.Controls)
                    if (meter.Visible && meter.BarKey != null) bars[meter.BarKey] = meter.Bar;
            return bars;
        }

        private void RefreshAccountReadings(Dictionary<object, QuotaMeter.BarState> previous = null)
        {
            bool layoutChanged = UpdateAccountRefresh();
            layoutChanged |= RefreshAvailability();
            foreach (SettingsAccount account in snapshot.Accounts)
                layoutChanged |= UpdateAccountQuota(accountQuotaRows[account.Slot], account, previous);
            if (layoutChanged) ResizeCards();
        }

        // Keep at most one control tree per tab. Compare values, not mutable account objects.
        // Quota readings are deliberately absent: returning to Accounts updates its meters in place.
        private object[] PageInputs(SettingsSnapshot data)
        {
            var key = new List<object> { L.Lang, data.Language, data.Theme, UiTheme.Dark, GlassEnabled,
                SystemInformation.HighContrast, UiScale };
            if (page == "general")
            {
                key.Add(data.AutoStart);
                key.Add(data.AutoUpdate);
                return key.ToArray();
            }
            key.Add(data.AccountsLoading);
            key.Add(data.AccountReadError);
            key.Add(data.CodexMissing);
            if (page == "display") key.Add(data.DesktopSlot);
            if (page == "notifications")
                key.Add(new { data.DefaultNotifyLevel, data.DefaultDailyPace, data.DefaultResetCredit,
                    data.NotifySound, data.NotifyVolume });
            foreach (var row in data.Accounts)
            {
                key.Add(new { row.Slot, row.IdentityKey, row.DisplayNumber, row.Source, row.Plan, row.EmailMask,
                    Name = AccountNumber(row, true) });
                if (page == "display") key.Add(new { row.Label, row.Visible });
                if (page == "notifications") key.Add(new { row.NotifyLevel, row.DailyPace, row.ResetCredit, Windows = AlertWindows(row) });
            }
            return key.ToArray();
        }

        private void ResetPageControls()
        {
            if (page == "accounts")
            {
                accountQuotaRows.Clear();
                accountRefreshButton = retryRefreshButton = null;
                accountRefreshLabel = batchFailureLabel = null;
            }
            if (page == "general") { checkUpdateButton = null; updateMessage = null; }
            if (page == "display")
            {
                displayToggles.Clear(); desktopSlots.Clear();
                desktop = null; error = null; saveDisplayButton = null;
            }
        }

        private void Reload(bool preserveScroll, SettingsSnapshot current = null)
        {
            var previous = preserveScroll ? CaptureQuotaBars() : null;
            // A structural refresh may rebuild these controls. Restore only the same binding.
            var draft = CaptureNameDraft(preserveScroll && page == "accounts");
            double oldScrollY = scrollCurrent;
            Control priorFocus = preserveScroll ? FocusedContentDescendant(content) : null;
            string focusName = priorFocus == null ? null : priorFocus.Name;
            snapshot = current ?? ReadSnapshot();
            FontFamily targetFamily = UiTheme.FontFamilyFor(snapshot.Language);
            if (!Equals(Font.FontFamily, targetFamily))
            {
                choiceWidth = 0;
                Font oldFont = Font;
                Font = new Font(targetFamily, 10.5f);
                foreach (RadioButton nav in navigation) nav.Font = Font;
                if (versionLabel != null)
                {
                    Font oldVerFont = versionLabel.Font;
                    Font newVerFont = new Font(targetFamily, 8.5f);
                    versionLabel.Font = newVerFont;
                    if (versionRange != null) versionRange.Font = newVerFont;
                    versionLabel.Disposed += delegate { newVerFont.Dispose(); };
                    if (oldVerFont != null && !ReferenceEquals(oldVerFont, oldFont)) oldVerFont.Dispose();
                }
                if (oldFont != null) oldFont.Dispose();
                PositionVersionFooter();
            }
            object[] nextInputs = PageInputs(snapshot);
            SavedPage cached;
            inactivePages.TryGetValue(page, out cached);
            inactivePages.Remove(page);
            // A callback may also have modified the old snapshot since the controls were built.
            if (cached != null && (!cached.Inputs.SequenceEqual(nextInputs) ||
                (page != "accounts" && !cached.Inputs.SequenceEqual(PageInputs(cached.Data)))))
            {
                cached.Dispose();
                cached = null;
            }
            Text = T("额度显示器设置");
            TitlePrimary = T("额度显示器"); TitleSecondary = T("设置"); TitleBar.Invalidate();
            if (versionLabel != null) versionLabel.Text = VersionCaption();
            content.SuspendLayout();
            if (preserveScroll)
            {
                while (content.Controls.Count > 0) content.Controls[0].Dispose();
            }
            else content.Controls.Clear();
            pageInputs = nextInputs;
            baseChildTops.Clear();
            lastAppliedOffset = int.MinValue;
            updatingNavigation = true;
            for (int i = 0; i < Pages.Length; i++)
            {
                navigation[i].Text = T(PageNames[i]);
                navigation[i].Checked = Pages[i] == page;
            }
            updatingNavigation = false;
            scrollTarget = scrollCurrent = preserveScroll ? oldScrollY : 0;
            overscroll = 0;
            scrollTimer.Stop();
            if (cached != null)
            {
                restoringPage = true;
                try { content.Controls.AddRange(cached.Roots); }
                finally { restoringPage = false; }
                // Preference handlers close over the same rows as their page.
                if (page != "accounts") snapshot = cached.Data;
                content.ResumeLayout(true);
                if (page == "accounts") RefreshAccountReadings();
                if (page == "general") RefreshReleaseStatus(true);
                if (cached.Width != content.ClientSize.Width) ResizeCards();
                content.PerformLayout();
                ApplyCustomScroll();
                return;
            }
            // Build and size each control before it receives a native window. This avoids
            // creating, resizing and repainting every intermediate FlowLayoutPanel layout.
            content.Visible = false;
            try
            {
                ResetPageControls();
                AddPageHeader();
                if (page == "accounts") AccountsPage(previous);
                else if (page == "display") DisplayPage();
                else if (page == "notifications") NotificationsPage();
                else GeneralPage();
                RefreshReleaseStatus(true);
                UiTheme.Apply(this);
                content.ResumeLayout(false);
                ResizeCards();
            }
            finally { content.Visible = true; }
            content.PerformLayout();
            scrollTarget = scrollCurrent = preserveScroll ? Math.Max(0, Math.Min(maxScroll, oldScrollY)) : 0;
            ApplyCustomScroll();
            if (draft != null) draft();
            else if (!String.IsNullOrEmpty(focusName))
            {
                Control replacement = content.Controls.Find(focusName, true).FirstOrDefault(c => c.CanSelect);
                if (replacement != null)
                {
                    restoringContentFocus = true;
                    try { replacement.Select(); }
                    finally { restoringContentFocus = false; }
                }
            }
        }

        private void AddPageHeader()
        {
            var header = new UiPanel { Name = "page-header", Margin = new Padding(0, 0, 0, LayoutGap) };
            var titleFont = new Font(Font.FontFamily, 17f, FontStyle.Bold);
            var heading = TextLine(PageNames[Array.IndexOf(Pages, page)], false);
            heading.Name = "page-heading";
            heading.Font = titleFont;
            heading.Disposed += delegate { titleFont.Dispose(); };
            string subtitle = page == "accounts" ? "账号与额度" : page == "display" ? "选择通知区域与桌面显示的账号"
                : page == "notifications" ? "管理各账号的弹窗与声音" : "语言与系统";
            var caption = TextLine(subtitle, false);
            caption.Name = "page-caption";
            header.Controls.Add(heading);
            header.Controls.Add(caption);
            content.Controls.Add(header);
        }

        private static int TextBaseline(Font font)
        {
            var family = font.FontFamily;
            return (int)Math.Round((double)font.Height * family.GetCellAscent(font.Style) / family.GetLineSpacing(font.Style));
        }

        private void LayoutPageHeader(Control header, int width)
        {
            var heading = header.Controls["page-heading"];
            var caption = header.Controls["page-caption"];
            heading.MaximumSize = caption.MaximumSize = new Size(width, 0);
            // Label already includes horizontal text padding. Align the two font baselines.
            int x = heading.Right;
            int y = Math.Max(0, TextBaseline(heading.Font) - TextBaseline(caption.Font));
            caption.Location = x + caption.Width <= width
                ? new Point(x, y) : new Point(0, heading.Bottom + S(2));
            header.Size = new Size(width, Math.Max(heading.Bottom, caption.Bottom));
        }

        private GroupBox Card(string slot = null)
        {
            GroupBox card = new UiCard { AccountSlot = slot }; card.AutoSize = false;
            card.Padding = new Padding(CardPaddingSize);
            card.Margin = new Padding(0, 0, 0, LayoutGap);
            FlowLayoutPanel inner = new UiFlowPanel(); inner.Name = "inner"; inner.AutoSize = false; inner.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            inner.FlowDirection = FlowDirection.TopDown;
            inner.WrapContents = false; inner.Location = new Point(CardPaddingSize, CardPaddingSize); card.Controls.Add(inner); content.Controls.Add(card);
            return card;
        }
        private FlowLayoutPanel ActionRow()
        {
            FlowLayoutPanel row = new UiFlowPanel(); row.Name = "action-row"; row.AutoSize = true; row.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            row.FlowDirection = FlowDirection.LeftToRight; row.WrapContents = true; row.Margin = new Padding(0); return row;
        }
        private FlowLayoutPanel Inner(GroupBox card) { return (FlowLayoutPanel)card.Controls["inner"]; }
        private void ResizeCards()
        {
            if (resizingCards || content == null) return;
            resizingCards = true;
            content.SuspendLayout();
            try
            {
                // The gutter is reserved even when the page fits, so the card edges stay fixed.
                int width = Math.Max(S(250), content.ClientSize.Width - content.Padding.Horizontal);
                foreach (Control c in content.Controls)
                {
                    if (c.Name == "page-header") { LayoutPageHeader(c, width); continue; }
                    GroupBox card = c as GroupBox;
                    if (card == null) { c.MaximumSize = new Size(width, 0); continue; }
                    FlowLayoutPanel inner = Inner(card);
                    int innerWidth = Math.Max(S(100), width - card.Padding.Horizontal);
                    foreach (Control child in inner.Controls)
                    {
                        Label label = child as Label;
                        if (label != null) label.MaximumSize = new Size(innerWidth - S(8), 0);
                        FlowLayoutPanel row = child as FlowLayoutPanel;
                        if (row != null)
                        {
                            row.MaximumSize = new Size(innerWidth, 0);
                            if (row.Name == "general-actions" && row.Controls.Count == 2)
                            {
                                Control shortcut = row.Controls[0], exit = row.Controls[1];
                                int minimum = TextRenderer.MeasureText(shortcut.Text, Font, Size.Empty,
                                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width + S(44);
                                int preferred = TextRenderer.MeasureText(shortcut.Text, Font).Width + S(58);
                                shortcut.Width = Math.Max(minimum, Math.Min(preferred, (innerWidth - LayoutGap) / 2));
                                int exitMin = TextRenderer.MeasureText(exit.Text, Font).Width + S(52);
                                exit.Width = Math.Min(shortcut.Width, Math.Max(exitMin, innerWidth - LayoutGap - shortcut.Width));
                            }
                            if (row.Name == "update-actions" && row.Controls.ContainsKey("feedback"))
                            {
                                Control entry = row.Controls["feedback"];
                                int left = 0;
                                foreach (Control item in row.Controls)
                                {
                                    if (item == entry) break;
                                    left += item.Margin.Horizontal + (item.AutoSize ? item.GetPreferredSize(Size.Empty).Width : item.Width);
                                }
                                int gap = innerWidth - left - entry.Width;
                                entry.Margin = gap >= LayoutGap ? new Padding(gap, 0, 0, 0)
                                    : new Padding(Math.Max(0, innerWidth - entry.Width), LayoutGap, 0, 0);
                            }
                            if (row.Name == "global-level-actions")
                            {
                                Control options = row.Controls["default-level"];
                                Control apply = row.Controls["apply-global-level"];
                                options.MaximumSize = new Size(innerWidth, 0);
                                // Measure the translated caption after the button inherits the page font.
                                int caption = TextRenderer.MeasureText(apply.Text, apply.Font, Size.Empty,
                                    TextFormatFlags.SingleLine).Width;
                                int space = innerWidth - options.GetPreferredSize(Size.Empty).Width;
                                int preferredWidth = Math.Min(caption + S(20), space - LayoutGap);
                                apply.Width = Math.Max(apply.MinimumSize.Width, Math.Max(caption + S(8), preferredWidth));
                                int gap = space - apply.Width;
                                apply.Margin = gap >= S(6)
                                    ? new Padding(gap, 0, 0, 0)
                                    : new Padding(Math.Max(0, innerWidth - Math.Max(0, space) - apply.Width), S(6), 0, 0);
                            }
                            if (row.Name == "account-header") LayoutAccountHeader(row, innerWidth);
                            if (row.Name == "account-actions") LayoutAccountActions(row, innerWidth);
                            if (row.Name == "display-actions")
                                desktop.Width = Math.Max(S(150), Math.Min(LongSelectWidth, innerWidth - saveDisplayButton.Width - LayoutGap));
                            if (row.Name == "display-account")
                            {
                                Control toggle = row.Controls[0];
                                Size preferred = toggle.GetPreferredSize(Size.Empty);
                                toggle.Size = new Size(Math.Min(innerWidth, preferred.Width), preferred.Height);
                                tips.SetToolTip(toggle, toggle.Width < preferred.Width ? toggle.Text : "");
                            }
                        }
                        if (child.Name == "account-quota-summary") LayoutAccountSummary(child, innerWidth);
                    }
                    inner.Width = innerWidth;
                    inner.PerformLayout();
                    int height = inner.GetPreferredSize(new Size(innerWidth, 0)).Height;
                    foreach (Control child in inner.Controls)
                        if (child.Visible) height = Math.Max(height, child.Top + Math.Max(child.Height, child.MinimumSize.Height) + child.Margin.Bottom);
                    inner.Size = new Size(innerWidth, height);
                    card.Size = new Size(width, height + card.Padding.Vertical);
                }
            }
            finally
            {
                content.ResumeLayout(false);
                resizingCards = false;
            }
            // ResumeLayout(true) can skip layout when no card changed size. Only
            // AfterCustomLayout may capture positions, before applying the scroll offset.
            content.PerformLayout();
        }
        private void TrackContentFocus(Control control)
        {
            control.GotFocus += delegate { RevealContentFocus(control); };
            control.ControlAdded += delegate(object sender, ControlEventArgs args) { TrackContentFocus(args.Control); };
            foreach (Control child in control.Controls) TrackContentFocus(child);
        }

        private static Control FocusedContentDescendant(Control parent)
        {
            if (parent.Focused) return parent;
            foreach (Control child in parent.Controls)
                if (child.ContainsFocus) return FocusedContentDescendant(child);
            return null;
        }

        private void RevealContentFocus(Control control)
        {
            if (restoringContentFocus || maxScroll == 0 || lastAppliedOffset == int.MinValue || !control.IsHandleCreated ||
                !content.IsHandleCreated || !content.Contains(control)) return;
            Rectangle focus = content.RectangleToClient(control.RectangleToScreen(control.ClientRectangle));
            int viewHeight = content.ClientSize.Height;
            if (focus.Top >= 0 && focus.Bottom <= viewHeight) return;
            int inset = S(5);
            int delta = focus.Top < 0 || focus.Height > viewHeight
                ? focus.Top - inset : focus.Bottom - viewHeight + inset;
            scrollTarget = scrollCurrent = Math.Max(0, Math.Min(maxScroll, lastAppliedOffset + delta));
            overscroll = 0;
            scrollTimer.Stop();
            ApplyCustomScroll(true);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool pageKey = keyData == Keys.PageUp || keyData == Keys.PageDown;
            bool edgeKey = keyData == Keys.Home || keyData == Keys.End;
            if (maxScroll == 0 || (!pageKey && !edgeKey) || ActiveControl is UiPillSlider ||
                ActiveControl is TextBoxBase || (edgeKey && ActiveControl is UiComboBox) || HasOpenComboPopup(content))
                return base.ProcessCmdKey(ref msg, keyData);

            bool forward = keyData == Keys.PageDown || keyData == Keys.End;
            int step = Math.Max(1, content.ClientSize.Height - ControlHeight);
            int target = edgeKey ? (forward ? maxScroll : 0) : (int)Math.Round(scrollCurrent) + (forward ? step : -step);
            UiInput.Keyboard = true;
            content.AutoScrollPosition = new Point(0, Math.Max(0, target));

            Control focused = FocusedContentDescendant(content);
            if (focused != null && !InViewport(focused))
            {
                // A page can have only read-only meters. Keep keyboard focus visible there too.
                bool fromTop = pageKey ? forward : !forward;
                Control next = content.GetNextControl(null, fromTop);
                while (next != null && (!next.TabStop || !next.CanSelect || !InViewport(next)))
                    next = content.GetNextControl(next, fromTop);
                (next ?? scrollBar).Select();
            }
            return true;
        }

        private bool InViewport(Control control)
        {
            return content.ClientRectangle.Contains(content.RectangleToClient(control.RectangleToScreen(control.ClientRectangle)));
        }

        private void CaptureBasePositionsAndApplyScroll()
        {
            if (content == null || scrollBar == null || applyingScroll || resizingCards) return;
            baseChildTops.Clear();
            lastAppliedOffset = int.MinValue;
            int bottom = content.Padding.Top;
            foreach (Control child in content.Controls)
            {
                baseChildTops[child] = child.Top;
                if (child.Visible) bottom = Math.Max(bottom, child.Top + child.Height + child.Margin.Bottom);
            }
            int viewHeight = Math.Max(1, content.ClientSize.Height);
            totalContentHeight = Math.Max(viewHeight, bottom + content.Padding.Bottom);
            maxScroll = Math.Max(0, totalContentHeight - viewHeight);
            scrollTarget = Math.Max(0, Math.Min(maxScroll, scrollTarget));
            scrollCurrent = Math.Max(0, Math.Min(maxScroll, scrollCurrent));
            if (maxScroll == 0) overscroll = Math.Max(-S(36), Math.Min(S(36), overscroll));
            int barWidth = S(12);
            scrollBar.SetBounds(Math.Max(0, ClientSize.Width - Padding.Right),
                ScaledCaptionHeight + S(4), barWidth, Math.Max(1, ClientSize.Height - ScaledCaptionHeight - S(8)));
            scrollBar.BringToFront();
            ApplyCustomScroll();
        }
        private bool MoveScrollChildren(int offset)
        {
            List<Control> targets = new List<Control>();
            List<int> tops = new List<int>();
            bool allHandles = content.IsHandleCreated;
            foreach (KeyValuePair<Control, int> entry in baseChildTops)
            {
                Control child = entry.Key;
                if (child == null || child.IsDisposed) continue;
                int targetTop = entry.Value - offset;
                if (child.Top == targetTop) continue;
                targets.Add(child);
                tops.Add(targetTop);
                if (!child.IsHandleCreated) allHandles = false;
            }
            if (targets.Count == 0) return false;
            if (allHandles)
            {
                const uint flags = 0x0001 | 0x0004 | 0x0008 | 0x0010 | 0x0100; // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW | SWP_NOCOPYBITS
                IntPtr hdwp = BeginDeferWindowPos(targets.Count);
                if (hdwp != IntPtr.Zero)
                {
                    for (int i = 0; i < targets.Count && hdwp != IntPtr.Zero; i++)
                        hdwp = DeferWindowPos(hdwp, targets[i].Handle, IntPtr.Zero, targets[i].Left, tops[i], 0, 0, flags);
                    if (hdwp != IntPtr.Zero && EndDeferWindowPos(hdwp)) return true;
                }
            }
            for (int i = 0; i < targets.Count; i++) targets[i].Top = tops[i];
            return true;
        }
        private void ApplyCustomScroll(bool immediatePaint = false)
        {
            if (content == null || applyingScroll) return;
            applyingScroll = true;
            content.SuspendLayout();
            bool moved = false;
            try
            {
                int offset = (int)Math.Round(scrollCurrent + overscroll);
                content.SuppressLayout = true;
                if (offset != lastAppliedOffset)
                {
                    moved = MoveScrollChildren(offset);
                    lastAppliedOffset = offset;
                }
                int viewHeight = Math.Max(1, content.ClientSize.Height);
                bool canScroll = maxScroll > 0;
                if (scrollBar != null)
                {
                    scrollBar.Visible = canScroll;
                    if (canScroll) scrollBar.UpdateMetrics(viewHeight, totalContentHeight, scrollCurrent, overscroll, maxScroll);
                }
            }
            finally
            {
                content.SuppressLayout = false;
                content.ResumeLayout(false);
                applyingScroll = false;
            }
            if (moved && content.IsHandleCreated && content.Visible && Visible)
            {
                if (immediatePaint)
                {
                    const uint flags = 0x0001 | 0x0004 | 0x0080 | 0x0100; // RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW
                    RedrawWindow(content.Handle, IntPtr.Zero, IntPtr.Zero, flags);
                    if (scrollBar != null && scrollBar.Visible && scrollBar.IsHandleCreated) scrollBar.Update();
                }
                else
                {
                    content.Invalidate(true);
                }
            }
        }
        private void StepScrollAnimation()
        {
            double diff = scrollTarget - scrollCurrent;
            if (Math.Abs(diff) < 0.35) scrollCurrent = scrollTarget;
            else scrollCurrent += diff * 0.32;

            if (Math.Abs(overscroll) < 0.35) overscroll = 0;
            else overscroll *= 0.80;

            ApplyCustomScroll(true);
            if (Math.Abs(scrollTarget - scrollCurrent) < 0.35 && Math.Abs(overscroll) < 0.35)
            {
                scrollCurrent = scrollTarget;
                overscroll = 0;
                scrollTimer.Stop();
                ApplyCustomScroll(true);
            }
        }
        internal void HandleWheelDelta(int delta)
        {
            if (delta == 0 || (page == "general" && maxScroll == 0)) return;
            double step = -(delta / 120.0) * S(54);
            double desired = scrollTarget + step;
            double maxBounce = S(40);
            if (desired < 0)
            {
                double excess = desired; // negative
                scrollTarget = 0;
                double resistance = 1.0 + Math.Abs(overscroll) / S(16);
                overscroll = Math.Max(-maxBounce, overscroll + excess * 0.45 / resistance);
            }
            else if (desired > maxScroll)
            {
                double excess = desired - maxScroll; // positive
                scrollTarget = maxScroll;
                double resistance = 1.0 + Math.Abs(overscroll) / S(16);
                overscroll = Math.Min(maxBounce, overscroll + excess * 0.45 / resistance);
            }
            else
            {
                scrollTarget = desired;
            }
            if (IsHandleCreated && !scrollTimer.Enabled) scrollTimer.Start();
            ApplyCustomScroll(true);
        }
        internal void SimulateWheelForTest(int delta) { HandleWheelDelta(delta); }
        internal void StepScrollForTest(int steps = 1) { for (int i = 0; i < steps; i++) StepScrollAnimation(); }
        internal int ScrollMax { get { return maxScroll; } }
        internal double OverscrollForTest { get { return overscroll; } }
        internal UiScrollBar ScrollBarForTest { get { return scrollBar; } }
        internal string ToolTipForTest(Control control) { return control == null ? "" : tips.GetToolTip(control); }
        private bool IsInsideViewport(Control hit)
        {
            for (Control c = hit; c != null; c = c.Parent)
            {
                if (ReferenceEquals(c, content) || ReferenceEquals(c, scrollBar)) return true;
                if (c is Form && !ReferenceEquals(c, this)) return false;
            }
            return false;
        }
        private bool CanHandleWheel()
        {
            if (!Visible || (!ContainsFocus && Form.ActiveForm != this)) return false;
            return !HasOpenComboPopup(this);
        }
        private static bool HasOpenComboPopup(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                UiComboBox combo = c as UiComboBox;
                if (combo != null && combo.PopupOpen) return true;
                if (c.Controls.Count > 0 && HasOpenComboPopup(c)) return true;
            }
            return false;
        }
        private sealed class WheelFilter : IMessageFilter
        {
            private readonly QuotaSettingsForm owner;
            [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point pt);
            internal WheelFilter(QuotaSettingsForm owner) { this.owner = owner; }
            public bool PreFilterMessage(ref Message m)
            {
                // A click on a static caption or meter does not move keyboard focus in WinForms.
                if (m.Msg == 0x0201 && owner.nameEditor != null && owner.nameEditor.Handle != m.HWnd &&
                    owner.nameEditor.Parent != null && owner.nameEditor.Parent.Handle != m.HWnd &&
                    !owner.IsDisposed && owner.Contains(Control.FromChildHandle(m.HWnd)))
                    owner.EndRename(true, false);
                if (m.Msg != 0x020A || owner.IsDisposed || !owner.Visible || !owner.CanHandleWheel()) return false;
                long lp = m.LParam.ToInt64();
                Point pt = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
                Control hit = Control.FromChildHandle(WindowFromPoint(pt));
                if (!owner.IsInsideViewport(hit)) return false;
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                owner.HandleWheelDelta(delta);
                return true;
            }
        }
        private Label TextLine(string text, bool bold)
        {
            Label l = new UiLabel { Text = T(text), UseMnemonic = false, AutoSize = true, MaximumSize = new Size(S(760), 0) };
            l.Margin = new Padding(0, 0, 0, LayoutGap); if (bold) l.Font = new Font(Font, FontStyle.Bold); return l;
        }
        private Button Button(string text, bool accent, EventHandler click)
        {
            UiButton b = new UiButton(); b.Accent = accent; b.Text = T(text); b.AutoSize = true;
            b.MinimumSize = new Size(S(100), ControlHeight); b.Height = ControlHeight; b.Margin = new Padding(0, 0, LayoutGap, 0); b.Click += click; return b;
        }
        private FlowLayoutPanel Row()
        {
            FlowLayoutPanel row = new UiFlowPanel(); row.AutoSize = true; row.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            row.WrapContents = true; row.Margin = new Padding(0); return row;
        }
        private void Call(Action action) { if (action != null) action(); }
        private void Reading(FlowLayoutPanel target)
        {
            string status = snapshot.AccountsLoading ? "正在读取账号…" :
                String.IsNullOrEmpty(snapshot.AccountReadError) ? "未绑定任何账号" : snapshot.AccountReadError;
            target.Controls.Add(TextLine(status, false));
            if (snapshot.CodexMissing && !snapshot.AccountsLoading && String.IsNullOrEmpty(snapshot.AccountReadError))
                AddMissingCodex(target);
        }

        private void AddMissingCodex(FlowLayoutPanel target)
        {
            Label missing = TextLine("未识别到 Codex", false);
            missing.Name = "account-status-warning";
            target.Controls.Add(missing);
        }

        private string AccountNumber(SettingsAccount account, bool includeAlias = false)
        {
            if (includeAlias && actions.Insights != null) return actions.Insights.Name(account);
            return String.Format(T("账号 {0}"), account.DisplayNumber > 0 ? account.DisplayNumber : UiTheme.AccountNumber(account.Slot));
        }
        private string AccountSummary(SettingsAccount account)
        {
            if (String.IsNullOrEmpty(account.Plan) && String.IsNullOrEmpty(account.EmailMask) && !String.IsNullOrEmpty(account.Label)) return account.Label;
            string plan = String.IsNullOrEmpty(account.Plan) ? "" : account.Plan;
            string email = String.IsNullOrEmpty(account.EmailMask) ? "" : account.EmailMask;
            string tail = String.IsNullOrEmpty(plan) ? email : plan + (String.IsNullOrEmpty(email) ? "" : "  |  " + email);
            return AccountNumber(account, true) + (String.IsNullOrEmpty(tail) ? "" : "  |  " + tail);
        }
        private Label HeaderPart(string name, string text, Font font)
        {
            var part = new UiLabel
            {
                Name = name, Text = text, AccessibleName = text, Font = font,
                AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 0, S(8), 0)
            };
            tips.SetToolTip(part, text);
            return part;
        }

        private Control AccountHeader(SettingsAccount account)
        {
            FlowLayoutPanel row = Row();
            row.Name = "account-header";
            row.WrapContents = false;
            row.Margin = new Padding(0, 0, 0, LayoutGap);
            var bold = new Font(Font, FontStyle.Bold);
            row.Disposed += delegate { bold.Dispose(); };
            Label number = HeaderPart("account-number", AccountNumber(account, true), bold);
            number.Tag = account.Slot;
            number.MinimumSize = new Size(TextRenderer.MeasureText(AccountNumber(account), bold).Width, 0);
            row.Controls.Add(number);
            if (page == "accounts" && actions.Insights != null && !String.IsNullOrEmpty(account.IdentityKey))
                EnableRename((UiLabel)number, account);
            if (!String.IsNullOrWhiteSpace(account.Plan) || !String.IsNullOrWhiteSpace(account.EmailMask))
                row.Controls.Add(new UiLabel { Name = "account-divider", Text = "|", AutoSize = true, Margin = number.Margin });
            if (!String.IsNullOrWhiteSpace(account.Plan))
                row.Controls.Add(HeaderPart("account-plan", account.Plan, bold));
            if (!String.IsNullOrWhiteSpace(account.EmailMask))
                row.Controls.Add(HeaderPart("account-email", account.EmailMask, Font));
            row.Controls[row.Controls.Count - 1].Margin = Padding.Empty;
            return row;
        }

        private void LayoutAccountHeader(FlowLayoutPanel row, int width)
        {
            Control number = row.Controls["account-number"], plan = row.Controls["account-plan"], email = row.Controls["account-email"];
            Control divider = row.Controls["account-divider"];
            int available = width - row.Controls.Cast<Control>().Sum(part => part.Margin.Horizontal);
            if (divider != null) available -= divider.GetPreferredSize(Size.Empty).Width;
            Size nameSize = number.GetPreferredSize(Size.Empty);
            if (nameEditor != null && nameEditor.Parent == number)
                nameSize.Width = Math.Max(nameSize.Width, NameTextWidth(nameEditor));
            Size emailSize = email == null ? Size.Empty : email.GetPreferredSize(Size.Empty);
            Size planSize = plan == null ? Size.Empty : plan.GetPreferredSize(Size.Empty);
            int height = Math.Max(nameSize.Height, Math.Max(planSize.Height, emailSize.Height));
            // Budget actual displayed widths. A long alias can otherwise consume the email's space twice.
            int planWidth = Math.Min(planSize.Width, available / 3);
            int remaining = available - planWidth;
            int nameLimit = Math.Max(number.MinimumSize.Width, remaining - Math.Min(emailSize.Width, remaining / 2));
            number.Size = new Size(Math.Min(nameSize.Width, nameLimit), height);
            if (plan != null) plan.Size = new Size(planWidth, height);
            if (email != null) email.Size = new Size(Math.Max(1, Math.Min(emailSize.Width, remaining - number.Width)), height);
        }

        private void AccountsPage(Dictionary<object, QuotaMeter.BarState> previous)
        {
            AddAvailability();
            if (snapshot.Accounts.Count == 0)
            {
                FlowLayoutPanel empty = Inner(Card());
                Reading(empty);
                FlowLayoutPanel entry = ActionRow();
                Button connect = Button("绑定账号", true, delegate { Call(actions.ConnectAccounts); });
                connect.Name = "account-connect";
                entry.Controls.Add(connect);
                if (!snapshot.AccountsLoading && !String.IsNullOrEmpty(snapshot.AccountReadError))
                    entry.Controls.Add(Button("重试读取", false, delegate { Call(actions.RefreshAll); RefreshAccounts(); }));
                if (!snapshot.AccountsLoading && snapshot.CodexMissing)
                    entry.Controls.Add(Button("手动选择 Codex", false, delegate { Call(actions.LocateCodex); }));
                EqualizeActions(entry);
                empty.Controls.Add(entry);
                return;
            }
            AddAccountActions();
            foreach (SettingsAccount account in snapshot.Accounts)
            {
                GroupBox card = Card(account.Slot); FlowLayoutPanel inner = Inner(card);
                inner.Controls.Add(AccountHeader(account));
                var summary = new UiPanel { Name = "account-quota-summary", Margin = Padding.Empty };
                inner.Controls.Add(summary);
                FlowLayoutPanel meters = Row();
                meters.Name = "meters";
                meters.AutoSize = false;
                meters.FlowDirection = FlowDirection.TopDown;
                meters.WrapContents = false;
                summary.Controls.Add(meters);
                var insights = new UiPanel { Name = "account-insights" };
                summary.Controls.Add(insights);
                var paceBar = new DailyPaceBar();
                paceBar.Visible = false;
                insights.Controls.Add(paceBar);
                Label creditLine = TextLine("", false);
                creditLine.Name = "reset-credits-line";
                creditLine.Visible = false;
                creditLine.Margin = Padding.Empty;
                creditLine.TextAlign = ContentAlignment.MiddleLeft;
                Font creditFont = new Font(Font.FontFamily, 9.2f);
                creditLine.Font = creditFont;
                creditLine.Disposed += delegate { creditFont.Dispose(); };
                insights.Controls.Add(creditLine);
                Label errorLine = HelpText("", "quota-error");
                errorLine.Margin = new Padding(0, S(5), 0, 0);
                inner.Controls.Add(errorLine);
                accountQuotaRows[account.Slot] = meters;
                UpdateAccountQuota(meters, account, previous);
            }
        }

        private void AddAccountActions()
        {
            FlowLayoutPanel actionCard = Inner(Card());
            FlowLayoutPanel row = ActionRow();
            row.Name = "account-actions";
            accountRefreshButton = Button("刷新额度", true, delegate
            {
                if (snapshot.AccountRefresh != null && snapshot.AccountRefresh.Phase == AccountRefreshPhase.Refreshing) return;
                retryRequestRejected = false;
                Call(actions.RefreshAll);
                RefreshAccounts();
            });
            accountRefreshButton.Name = "account-refresh";
            row.Controls.Add(accountRefreshButton);
            Button bind = Button("绑定或更改账号", false, delegate { Call(actions.ConnectAccounts); });
            bind.Name = "account-connect";
            row.Controls.Add(bind);
            if (snapshot.Accounts.Any(account => account.Source == "current"))
                row.Controls.Add(Button("手动选择 Codex", false, delegate { Call(actions.LocateCodex); }));
            EqualizeActions(row, 20);
            row.Controls[row.Controls.Count - 1].Margin = accountRefreshButton.Margin;
            accountRefreshButton.MaximumSize = new Size(accountRefreshButton.Width, 0);
            bind.AccessibleName = bind.Text;
            actionCard.Controls.Add(row);

            // Reserve the longest short message even while idle so refresh never moves the cards.
            int feedbackWidth = new[] { T("正在刷新"), T("刷新成功"), T("刷新失败") }
                .Max(text => TextRenderer.MeasureText(text, Font).Width);
            FlowLayoutPanel statusRow = ActionRow();
            statusRow.Name = "account-refresh-group";
            accountRefreshLabel = new UiLabel
            {
                Name = "account-refresh-status", AutoSize = true, UseMnemonic = false,
                AccessibleRole = AccessibleRole.StaticText, TextAlign = ContentAlignment.MiddleLeft,
                MinimumSize = new Size(feedbackWidth, ControlHeight), Margin = Padding.Empty
            };
            statusRow.Controls.Add(accountRefreshLabel);
            retryRefreshButton = Button("重试失败账号", false, delegate
            {
                retryRequestRejected = !actions.RetryFailedAccounts();
                RefreshAccounts();
            });
            retryRefreshButton.Name = "retry-failed-accounts";
            retryRefreshButton.Margin = new Padding(LayoutGap, 0, LayoutGap, 0);
            statusRow.Controls.Add(retryRefreshButton);
            batchFailureLabel = (UiLabel)HelpText("", "batch-refresh-failure");
            batchFailureLabel.MinimumSize = new Size(0, ControlHeight);
            batchFailureLabel.TextAlign = ContentAlignment.MiddleLeft;
            batchFailureLabel.Margin = Padding.Empty;
            statusRow.Controls.Add(batchFailureLabel);
            row.Controls.Add(statusRow);
            UpdateAccountRefresh();
        }

        private void LayoutAccountActions(FlowLayoutPanel row, int innerWidth)
        {
            accountRefreshLabel.Parent.MaximumSize = batchFailureLabel.MaximumSize = new Size(innerWidth, 0);
            int buttonCount = row.Controls.Count - 1;
            if (buttonCount < 3) return;
            int available = (innerWidth - accountRefreshLabel.MinimumSize.Width) / buttonCount;
            int width = Math.Max(accountRefreshButton.MinimumSize.Width,
                Math.Min(accountRefreshButton.MaximumSize.Width, available - accountRefreshButton.Margin.Horizontal));
            if (width == accountRefreshButton.Width) return;
            Control bind = row.Controls["account-connect"];
            bool compact = width < TextRenderer.MeasureText(bind.AccessibleName, Font).Width + S(5);
            bind.Text = compact ? T("账号") : bind.AccessibleName;
            tips.SetToolTip(bind, compact ? bind.AccessibleName : "");
            for (int i = 0; i < buttonCount; i++) row.Controls[i].Width = width;
        }

        private static bool ShowRefreshFailure(SettingsAccount account)
        {
            return account.Failed && account.RefreshFailureCount >= MultiAccountController.RefreshFailureNoticeThreshold;
        }

        private bool UpdateAccountRefresh()
        {
            refreshNoticeTimer.Stop();
            if (accountRefreshButton == null) return false;
            AccountRefreshStatus status = snapshot.AccountRefresh;
            AccountRefreshPhase phase = status == null ? AccountRefreshPhase.Idle : status.Phase;
            // Page changes and background polls reuse the same completed batch.
            if (phase != AccountRefreshPhase.Idle && phase != AccountRefreshPhase.Refreshing)
            {
                int remaining = ResultNotice.RemainingMilliseconds(status.CreatedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                if (remaining == 0) phase = AccountRefreshPhase.Idle;
                else
                {
                    refreshNoticeTimer.Interval = remaining;
                    refreshNoticeTimer.Start();
                }
            }
            string text, detail = "";
            string[] failedAccounts = new string[0];
            switch (phase)
            {
                case AccountRefreshPhase.Refreshing: text = T("正在刷新"); break;
                case AccountRefreshPhase.Succeeded: text = T("刷新成功"); break;
                case AccountRefreshPhase.PartiallyFailed:
                case AccountRefreshPhase.Failed:
                    // Manual results outlive their batch. Recheck the current streak after each background poll.
                    bool named = status.FailedSlots.Length > 0;
                    var visible = snapshot.Accounts.Where(account => ShowRefreshFailure(account) &&
                        (!named || status.FailedSlots.Contains(account.Slot))).ToArray();
                    if (visible.Length == 0)
                    {
                        phase = AccountRefreshPhase.Idle;
                        text = "";
                        break;
                    }
                    if (named) failedAccounts = visible.Select(account => AccountNumber(account, true)).ToArray();
                    text = T(phase == AccountRefreshPhase.Failed ? "刷新失败" : "部分刷新失败");
                    detail = RefreshFailureDetail(visible[0].ReadError ?? status.Error);
                    break;
                default: text = ""; break;
            }
            // Keep keyboard focus on the button. Its click handler joins the request
            // already in progress by ignoring additional clicks until it finishes.
            string separator = snapshot.Language == "en" ? ", " : "、";
            string batchText = failedAccounts.Length == 0 ? "" : String.Format(T("未更新：{0}"), String.Join(separator, failedAccounts));
            bool canRetry = failedAccounts.Length > 0 && actions.RetryFailedAccounts != null;
            if (canRetry && retryRequestRejected) batchText += "\n" + T("未能开始重试，请再次尝试。");
            bool layoutChanged = accountRefreshLabel.Text != text || batchFailureLabel.Text != batchText || retryRefreshButton.Visible != canRetry;
            batchFailureLabel.Text = batchText;
            batchFailureLabel.Visible = batchText.Length > 0;
            if (!canRetry && retryRefreshButton.Focused) accountRefreshButton.Select();
            retryRefreshButton.Visible = canRetry;
            accountRefreshLabel.Parent.Visible = text.Length > 0;
            if (accountRefreshLabel.Text == text && accountRefreshLabel.AccessibleDescription == detail) return layoutChanged;
            accountRefreshLabel.Text = text;
            accountRefreshLabel.AccessibleName = text;
            accountRefreshLabel.AccessibleDescription = detail;
            accountRefreshLabel.Tag = phase;
            accountRefreshLabel.Visible = text.Length > 0;
            accountRefreshButton.AccessibleDescription = detail.Length == 0 ? text : text + " · " + detail;
            tips.SetToolTip(accountRefreshLabel, detail);
            tips.SetToolTip(accountRefreshButton, detail);
            UiTheme.Apply(accountRefreshLabel);
            accountRefreshLabel.NotifyTextChanged();
            return layoutChanged;
        }

        private string RefreshFailureDetail(string error)
        {
            switch (error)
            {
                case "network_unavailable": return T("检查网络后再刷新。");
                case "rate_limited": return T("服务暂时限制刷新，请稍后再试。");
                case "account_busy": case "busy": case "store_busy": return T("其他账号操作尚未完成，请稍后再刷新。");
                case "query_runtime_unavailable": return T("额度查询组件暂时不可用，可再次尝试刷新。");
                case "no_accounts": case "not_connected": return T("请先绑定账号。");
                case "timeout": case "refresh_timeout": return T("查询超时，可以再次点击刷新。");
                default: return T("可以再次点击刷新。");
            }
        }

        private void LayoutAccountSummary(Control summary, int width)
        {
            Control meters = summary.Controls["meters"];
            Control insights = summary.Controls["account-insights"];
            var pace = (DailyPaceBar)insights.Controls["daily-pace-bar"];
            Control credits = insights.Controls["reset-credits-line"];
            bool stack = width < S(430);
            int gap = S(20);
            int left = stack ? width : (int)Math.Round((width - gap) * .54);
            int right = stack ? width : width - gap - left;
            int metersHeight = 0;
            for (int i = 0; i < meters.Controls.Count; i++)
            {
                var meter = (QuotaMeter)meters.Controls[i];
                int after = i + 1 < meters.Controls.Count ? S(8) : 0;
                meter.Size = new Size(left, meter.HeightForWidth(left));
                meter.Margin = new Padding(0, 0, 0, after);
                metersHeight += meter.Height + after;
            }
            meters.Bounds = new Rectangle(0, 0, left, metersHeight);
            pace.Bounds = new Rectangle(0, 0, right, S(37));
            credits.MaximumSize = new Size(right, 0);
            credits.MinimumSize = new Size(0, S(20));
            credits.Location = new Point(0, pace.Available ? pace.Bottom : 0);
            int insightsHeight = String.IsNullOrEmpty(credits.Text) ? (pace.Available ? pace.Bottom : 0) : credits.Bottom;
            insights.Bounds = new Rectangle(stack ? 0 : left + gap, stack ? meters.Bottom + S(10) : 0,
                right, insightsHeight);
            summary.Size = new Size(width, insightsHeight > 0 ? Math.Max(meters.Bottom, insights.Bottom) : meters.Bottom);
        }

        private bool UpdateAccountQuota(FlowLayoutPanel row, SettingsAccount account,
            Dictionary<object, QuotaMeter.BarState> previous)
        {
            Control inner = row.Parent.Parent;
            Control insights = row.Parent.Controls["account-insights"];
            Control errorLine = inner.Controls["quota-error"];
            bool hasQuota = QuotaMeter.Valid(account.Primary) || QuotaMeter.Valid(account.Secondary) || QuotaMeter.Valid(account.AdditionalWindow);
            bool showFailure = ShowRefreshFailure(account);
            AccountRefreshStatus refresh = snapshot.AccountRefresh;
            bool batchFailed = refresh != null && refresh.FailedSlots != null && refresh.FailedSlots.Contains(account.Slot) &&
                (refresh.Phase == AccountRefreshPhase.Failed || refresh.Phase == AccountRefreshPhase.PartiallyFailed);
            string reason = account.ReadError == "query_runtime_unavailable" && account.Source == "current" && snapshot.CodexMissing
                ? T("本机 Codex 暂不可用") : null;
            string detail = showFailure
                ? TrayContext.QuotaFailureFootnote(account.ReadError, account.LastSuccess, hasQuota, account.ReadPhase, reason) : "";
            string errorText = showFailure && TrayContext.SuggestCheckingNetwork(account.ReadError)
                ? TrayContext.QuotaNetworkWarning(account.LastSuccess, hasQuota) : detail;
            bool changed = errorLine.Text != errorText;
            errorLine.Text = errorText;
            errorLine.Visible = errorText.Length > 0;
            errorLine.Tag = showFailure;
            UiTheme.Apply(errorLine);
            if (errorLine.AccessibleDescription != detail)
            {
                errorLine.AccessibleDescription = detail;
                tips.SetToolTip(errorLine, detail == errorText ? "" : detail);
            }

            var paceBar = (DailyPaceBar)insights.Controls["daily-pace-bar"];
            bool wasAvailable = paceBar.Available;
            bool keepDetails = TrayContext.KeepCachedQuotaDetails(account.ReadError);
            DailyPaceProgress progress = !account.Failed || keepDetails ? account.DailyPaceProgress : null;
            string periodEnd = progress == null ? "" : NotifyRules.LocalDateAndTime(progress.PeriodEndsAt);
            string explanation = L.T(DailyPaceBar.PeriodHint);
            if (periodEnd.Length > 0) explanation += "\n" + L.F(DailyPaceBar.PeriodEndHint, periodEnd);
            if (paceBar.AccessibleDescription != explanation)
            {
                paceBar.AccessibleDescription = explanation;
                tips.SetToolTip(paceBar, explanation);
            }
            paceBar.UpdateProgress(progress, T("今日推荐用量"));
            paceBar.Visible = paceBar.Available;
            changed |= wasAvailable != paceBar.Available;
            Label creditLine = insights.Controls["reset-credits-line"] as Label;
            if (creditLine != null)
            {
                string creditText = "";
                bool creditWarning = false;
                if (account.ResetCredits != null && account.ResetCredits.availableCount > 0)
                {
                    double soonest = account.Failed && !keepDetails ? 0.0 : ResetCreditTracker.SoonestExpiry(account.ResetCredits, DateTimeOffset.UtcNow);
                    string clock = NotifyRules.LocalDateAndTime(soonest);
                    creditText = String.IsNullOrEmpty(clock)
                        ? L.F("重置券：{0} 张", account.ResetCredits.availableCount)
                        : L.F("重置券：{0} 张 · 最近 {1} 过期", account.ResetCredits.availableCount, clock);
                    creditWarning = soonest > 0 && (soonest - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) <= ResetCreditTracker.ExpiringSoonSeconds;
                }
                bool showCredit = creditText.Length > 0;
                if (creditLine.Text != creditText || creditLine.Visible != showCredit)
                {
                    creditLine.Text = creditText;
                    creditLine.Visible = showCredit;
                    changed = true;
                }
                creditLine.Tag = creditWarning;
                creditLine.ForeColor = creditWarning
                    ? UiTheme.WarningText
                    : UiTheme.Accent;
            }

            WindowInfo shortWindow = null, longWindow = null;
            foreach (WindowInfo window in new[] { account.Primary, account.Secondary })
            {
                if (!QuotaMeter.Valid(window)) continue;
                if (QuotaWindow.IsLong(window.windowMins)) longWindow = window; else shortWindow = window;
            }
            QuotaWindowFreshness freshness = account.Freshness;
            bool hasWindowErrors = freshness != null &&
                (!String.IsNullOrEmpty(freshness.ShortError) || !String.IsNullOrEmpty(freshness.LongError));
            bool longExhausted = longWindow != null && !account.Failed &&
                (freshness == null || String.IsNullOrEmpty(freshness.LongError)) && QuotaWindow.IsExhausted(longWindow.used);
            var windows = new[] { account.Primary, account.Secondary, account.AdditionalWindow }
                .Where(QuotaMeter.Valid).Distinct().OrderBy(window => window.windowMins).ToList();
            if (windows.Count == 0) windows.Add(null);
            int count = windows.Count;
            changed |= row.Controls.Count != count;
            while (row.Controls.Count > count) row.Controls[row.Controls.Count - 1].Dispose();
            for (int i = 0; i < count; i++)
            {
                WindowInfo window = windows[i];
                bool isLong = window != null && QuotaWindow.IsLong(window.windowMins);
                bool hasWindowHistory = window != null && (window == shortWindow || window == longWindow);
                // A successful short window and a retained long window can share the same account.
                bool specificError = hasWindowHistory && hasWindowErrors;
                string windowError = specificError ? freshness.ErrorFor(isLong) : account.ReadError;
                bool stale = window != null && (specificError ? !String.IsNullOrEmpty(windowError) : account.Failed);
                bool superseded = !stale && window != null && window == shortWindow && longExhausted && !QuotaWindow.IsExhausted(window.used);
                string title = window == null ? L.T(account.Failed || batchFailed ? "暂无数据" : "正在读取额度…") :
                    window.windowMins == QuotaWindow.FiveHourMinutes ? L.T("5 小时额度") :
                    window.windowMins == QuotaWindow.WeeklyMinutes ? L.F("{0} 天额度", 7) : QuotaWindowText.Title(window);
                string staleTime = null, hint = "";
                if (stale)
                {
                    DateTime stamp = hasWindowHistory && freshness != null ? freshness.LastSuccessFor(isLong) : DateTime.MinValue;
                    if (stamp == DateTime.MinValue && !specificError) stamp = account.LastSuccess;
                    if (stamp.Kind == DateTimeKind.Utc) stamp = stamp.ToLocalTime();
                    staleTime = stamp == DateTime.MinValue ? null :
                        String.Format(T("上次成功 {0}"), stamp.ToString(stamp.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm"));
                    bool waiting = windowError == "window_expired" || windowError == "window_unavailable" ||
                        windowError == "refresh_delayed" || windowError == "awaiting_reconnect";
                    if (showFailure || (!account.Failed && waiting))
                        hint = title + " · " + (waiting ? TrayContext.QuotaWindowLastRead(windowError, stamp) :
                            TrayContext.QuotaFailureFootnote(windowError, stamp, true, account.ReadPhase,
                                windowError == account.ReadError ? reason : null));
                    else if (staleTime != null) hint = title + " · " + staleTime;
                }
                QuotaActivity activity = !hasWindowHistory ? null : (account.Activities ?? QuotaActivities.Empty).For(isLong);
                if (i == row.Controls.Count)
                {
                    row.Controls.Add(new QuotaMeter(window, title, superseded) { BackColor = row.BackColor });
                }
                var meter = (QuotaMeter)row.Controls[i];
                meter.UpdateQuota(window, title, superseded, activity, stale, stale ? T("上次额度") : null, staleTime, account.Failed);
                // Two windows of the same duration cannot be identified reliably by their order.
                object key = window == null || String.IsNullOrEmpty(account.IdentityKey) ||
                    windows.Count(w => w.windowMins == window.windowMins) != 1 ? null :
                    new { account.Slot, account.IdentityKey, account.Source, account.Plan, window.windowMins };
                meter.UpdateBar(key, previous, stale);
                if (tips.GetToolTip(meter) != hint) tips.SetToolTip(meter, hint);
                changed |= meter.Height != meter.HeightForWidth(meter.Width);
            }
            return changed;
        }

        private void DisplayPage()
        {
            ReconcileDisplayDraft();
            GroupBox card = Card(); FlowLayoutPanel inner = Inner(card);
            var appearance = ActionRow();
            FlowLayoutPanel appearanceTitle = Row();
            appearanceTitle.FlowDirection = FlowDirection.TopDown;
            appearanceTitle.WrapContents = false;
            appearanceTitle.Margin = new Padding(0, 0, LayoutGap, 0);
            Label heading = TextLine("外观", true);
            heading.Margin = Padding.Empty;
            Label instant = HelpText("立即生效", "theme-help");
            instant.Margin = Padding.Empty;
            appearanceTitle.Controls.Add(heading);
            appearanceTitle.Controls.Add(instant);
            appearance.Controls.Add(appearanceTitle);
            string[] themes = { "auto", "light", "dark" };
            Label themeError = PreferenceError("theme-error");
            FlowLayoutPanel themeChoices = null;
            bool restoringTheme = false;
            themeChoices = ChoiceRow("theme", Appearances,
                Array.IndexOf(themes, UiTheme.Normalize(snapshot.Theme)),
                delegate(int choice)
                {
                    if (restoringTheme) return;
                    bool saved = TryPreference(themes[choice], actions.TrySetTheme, actions.SetTheme);
                    if (saved) snapshot.Theme = themes[choice];
                    else
                    {
                        restoringTheme = true;
                        try { ((RadioButton)themeChoices.Controls[Array.IndexOf(themes, UiTheme.Normalize(snapshot.Theme))]).Checked = true; }
                        finally { restoringTheme = false; }
                    }
                    ShowPreferenceError(themeError, !saved);
                });
            themeChoices.Anchor = AnchorStyles.Left;
            appearance.Controls.Add(themeChoices);
            inner.Controls.Add(appearance);
            inner.Controls.Add(themeError);
            card = Card(); inner = Inner(card);
            Label trayHeading = TextLine("选择要显示的账号", true);
            trayHeading.Margin = new Padding(0, 0, 0, S(6));
            inner.Controls.Add(trayHeading);
            if (snapshot.Accounts.Count == 0)
            {
                Reading(inner);
                if (!snapshot.AccountsLoading)
                {
                    FlowLayoutPanel actionsRow = ActionRow();
                    actionsRow.Controls.Add(Button("绑定账号", true, delegate { Call(actions.ConnectAccounts); }));
                    if (!String.IsNullOrEmpty(snapshot.AccountReadError))
                        actionsRow.Controls.Add(Button("重试读取", false, delegate { Call(actions.RefreshAll); RefreshAccounts(); }));
                    inner.Controls.Add(actionsRow);
                }
                error = HelpText("", "display-error");
                inner.Controls.Add(error);
                UpdateDisplayFeedback();
                return;
            }
            for (int i = 0; i < snapshot.Accounts.Count; i++)
            {
                SettingsAccount account = snapshot.Accounts[i];
                FlowLayoutPanel row = Row(); CheckBox toggle = new UiCheckBox(); toggle.Name = "display-" + account.Slot;
                row.Name = "display-account";
                toggle.Tag = account.Slot; toggle.Text = AccountSummary(account); toggle.AutoSize = false;
                toggle.AccessibleName = toggle.Text;
                KeyValuePair<string, bool> edited;
                toggle.Checked = snapshot.Accounts.Count == 1 || (displayDraft.TryGetValue(account.Slot, out edited) ? edited.Value : account.Visible);
                toggle.Enabled = snapshot.Accounts.Count > 1; toggle.Margin = new Padding(0);
                toggle.CheckedChanged += delegate
                {
                    if (toggle.Checked == account.Visible) displayDraft.Remove(account.Slot);
                    else displayDraft[account.Slot] = new KeyValuePair<string, bool>(DisplayIdentity(account), toggle.Checked);
                    SetDisplayFeedback(null);
                };
                row.Margin = new Padding(0, 0, 0, i == snapshot.Accounts.Count - 1 ? 0 : LayoutGap);
                row.Controls.Add(toggle); inner.Controls.Add(row); displayToggles.Add(toggle);
            }
            if (snapshot.Accounts.Count == 1)
            {
                Label hint = HelpText("请至少选择一个显示账号。", "min-visible-accounts");
                hint.Margin = new Padding(0, 8, 0, 0);
                inner.Controls.Add(hint);
            }
            Label desktopHeading = TextLine("桌面快捷方式图标", true);
            desktopHeading.Margin = new Padding(0, LayoutGap, 0, S(6));
            inner.Controls.Add(desktopHeading);
            desktop = new UiComboBox(); desktop.Name = "desktop-source";  desktop.Width = LongSelectWidth;
            desktop.Items.Add(T("自动")); desktopSlots.Add("auto");
            foreach (SettingsAccount account in snapshot.Accounts) { desktop.Items.Add(AccountSummary(account)); desktopSlots.Add(account.Slot); }
            int selected = desktopSlots.IndexOf(desktopDraftSlot ?? snapshot.DesktopSlot ?? "auto");
            desktop.SelectedIndex = selected < 0 ? 0 : selected;
            desktop.SelectedIndexChanged += delegate
            {
                if (desktop.SelectedIndex < 0) return;
                string slot = desktopSlots[desktop.SelectedIndex];
                desktopDraftSlot = slot == (snapshot.DesktopSlot ?? "auto") ? null : slot;
                desktopDraftIdentity = desktopDraftSlot == null ? null : DisplayIdentity(snapshot.Accounts.Find(account => account.Slot == slot));
                SetDisplayFeedback(null);
            };
            FlowLayoutPanel displayActions = ActionRow();
            displayActions.Name = "display-actions";
            desktop.Margin = new Padding(0, 0, LayoutGap, 0);
            displayActions.Controls.Add(desktop);
            saveDisplayButton = Button("保存显示设置", true, SaveDisplay);
            saveDisplayButton.Name = "save-display";
            saveDisplayButton.AutoSize = false;
            saveDisplayButton.Size = new Size(Math.Max(S(100), TextRenderer.MeasureText(saveDisplayButton.Text, Font).Width + S(24)), ControlHeight);
            saveDisplayButton.Margin = Padding.Empty;
            displayActions.Controls.Add(saveDisplayButton);
            inner.Controls.Add(displayActions);
            error = HelpText("", "display-error");
            error.Margin = new Padding(0, S(6), 0, 0);
            inner.Controls.Add(error);
            card.Margin = Padding.Empty;
            UpdateDisplayFeedback();
        }

        private static string DisplayIdentity(SettingsAccount account)
        {
            return account == null ? null : account.IdentityKey ?? (account.Source + "|" + account.EmailMask);
        }

        private void ReconcileDisplayDraft()
        {
            if (snapshot.AccountsLoading || !String.IsNullOrEmpty(snapshot.AccountReadError)) return;
            bool invalidated = false;
            foreach (string slot in displayDraft.Keys.ToArray())
            {
                SettingsAccount account = snapshot.Accounts.Find(item => item.Slot == slot);
                var edited = displayDraft[slot];
                if (account == null || DisplayIdentity(account) != edited.Key)
                {
                    displayDraft.Remove(slot);
                    invalidated = true;
                }
                else if (snapshot.Accounts.Count == 1 || edited.Value == account.Visible) displayDraft.Remove(slot);
            }
            if (desktopDraftSlot != null && desktopDraftSlot != "auto" &&
                DisplayIdentity(snapshot.Accounts.Find(account => account.Slot == desktopDraftSlot)) != desktopDraftIdentity)
            {
                desktopDraftSlot = desktopDraftIdentity = null;
                invalidated = true;
            }
            if (desktopDraftSlot == (snapshot.DesktopSlot ?? "auto")) desktopDraftSlot = desktopDraftIdentity = null;
            if (invalidated)
            {
                displayFeedback = "账号已更改，已清除该账号的未保存选择。";
                displayFeedbackWarning = true;
            }
        }

        private void SetDisplayFeedback(string text, bool warning = false)
        {
            displayFeedback = text;
            displayFeedbackWarning = warning;
            UpdateDisplayFeedback();
            ResizeCards();
            if (error.Visible) RevealContentFocus(error);
        }

        private void UpdateDisplayFeedback()
        {
            if (saveDisplayButton != null)
                saveDisplayButton.Enabled = actions.SaveDisplay != null && !snapshot.AccountsLoading &&
                    String.IsNullOrEmpty(snapshot.AccountReadError) && (displayDraft.Count > 0 || desktopDraftSlot != null);
            string next = T(displayFeedback);
            bool show = !String.IsNullOrEmpty(next);
            error.Text = next;
            error.Visible = show;
            error.Tag = displayFeedbackWarning;
            UiTheme.Apply(error);
        }

        private void SaveDisplay(object sender, EventArgs e)
        {
            string[] selected = displayToggles.Where(toggle => toggle.Checked).Select(toggle => (string)toggle.Tag).ToArray();
            if (selected.Length == 0) { SetDisplayFeedback("请至少选择一个显示账号。", true); return; }
            string selectedDesktop = desktopSlots[desktop.SelectedIndex];
            if (actions.SaveDisplay == null || !actions.SaveDisplay(selected, selectedDesktop))
            { SetDisplayFeedback("保存失败，请重试。", true); return; }
            foreach (SettingsAccount account in snapshot.Accounts) account.Visible = selected.Contains(account.Slot);
            snapshot.DesktopSlot = selectedDesktop;
            displayDraft.Clear();
            desktopDraftSlot = desktopDraftIdentity = null;
            SetDisplayFeedback("已保存。");
        }
        private FlowLayoutPanel ChoiceRow(string name, string[] labels, int selected, Action<int> choose, string[] descriptions = null, string accountSlot = null, bool firstIsDanger = false)
        {
            FlowLayoutPanel row = ActionRow();
            row.Name = name;
            int width = ChoiceWidth();
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                var option = new UiChoice { AccountSlot = accountSlot, Text = T(labels[i]), Size = new Size(width, ControlHeight),
                    Checked = i == selected, Danger = firstIsDanger && i == 0 };
                option.Margin = new Padding(0, 0, i == labels.Length - 1 ? 0 : 6, 3);
                if (descriptions != null)
                {
                    option.AccessibleDescription = T(descriptions[i]);
                    tips.SetToolTip(option, option.AccessibleDescription);
                }
                option.CheckedChanged += delegate { if (option.Checked && choose != null) choose(index); };
                row.Controls.Add(option);
            }
            return row;
        }

        private int ChoiceWidth()
        {
            if (choiceWidth > 0) return choiceWidth;
            int width = S(88);
            int pad = S(16);
            using (Font zhFont = UiTheme.UiFont(Font.SizeInPoints, Font.Style, "zh"))
            using (Font sansFont = UiTheme.UiFont(Font.SizeInPoints, Font.Style, "en"))
            {
                foreach (string label in Levels.Concat(Appearances))
                {
                    width = Math.Max(width, TextRenderer.MeasureText(label, zhFont).Width + pad);
                    width = Math.Max(width, TextRenderer.MeasureText(label, sansFont).Width + pad);
                    foreach (string translation in Translations[label])
                        width = Math.Max(width, TextRenderer.MeasureText(translation, sansFont).Width + pad);
                }
            }
            return choiceWidth = width;
        }

        [Flags]
        private enum AlertWindow { None = 0, Short = 1, Weekly = 2, LargeProWeekly = 4 }

        private static AlertWindow AlertWindows(SettingsAccount account)
        {
            AlertWindow windows = AlertWindow.None;
            bool large = NotifyRules.IsLargePro(account.Plan);
            foreach (WindowInfo w in new[] { account.Primary, account.Secondary })
            {
                if (w == null) continue;
                if (w.windowMins == QuotaWindow.FiveHourMinutes) windows |= AlertWindow.Short;
                if (w.windowMins == QuotaWindow.WeeklyMinutes)
                    windows |= large ? AlertWindow.LargeProWeekly : AlertWindow.Weekly;
            }
            if (account.Primary != null || account.Secondary != null) return windows;
            // 首次读数前仅按已绑定的套餐预估，读到窗口后以实际窗口为准。
            if (large) return AlertWindow.LargeProWeekly;
            return PlanNames.Normalize(account.Plan) == "pro_100" ? AlertWindow.Weekly : AlertWindow.Short | AlertWindow.Weekly;
        }

        private string WeeklyTip(int level, string plan)
        {
            int step = NotifyRules.WeeklyStep(level, plan);
            return step > 0 ? String.Format(T("每消耗{0}%提醒一次"), step)
                : ThresholdTip(NotifyRules.LongTier(level, plan));
        }

        private string ThresholdTip(int[] used)
        {
            string[] remaining = used.Select(value => (100 - value) + "%").ToArray();
            string list = remaining.Length == 2 ? String.Format(T("{0}、{1}"), remaining[0], remaining[1])
                : String.Join(T("、"), remaining);
            return String.Format(T("剩{0}时提醒"), list);
        }

        private string[] LevelTips(SettingsAccount account)
        {
            AlertWindow windows = account != null ? AlertWindows(account) :
                snapshot.Accounts.Count == 0 ? AlertWindow.Short | AlertWindow.Weekly :
                snapshot.Accounts.Aggregate(AlertWindow.None, (all, row) => all | AlertWindows(row));
            bool regular = (windows & AlertWindow.Weekly) != 0;
            bool large = (windows & AlertWindow.LargeProWeekly) != 0;
            bool hasShort = (windows & AlertWindow.Short) != 0;
            string weeklyPrefix = hasShort ? T("7天：") : "";
            string[] descriptions = new string[4];
            string scope = T(account == null ? "点击「应用到全部账号」后生效。" : "仅对本账号立即生效。");
            descriptions[0] = T(LevelOffKey) + "\n" + scope;
            for (int level = 0; level <= 2; level++)
            {
                var lines = new List<string>();
                if (hasShort) lines.Add(T("5小时：") + ThresholdTip(NotifyRules.Tier(level)));
                if (large) lines.Add((regular ? "Pro200 / Pro500 · " : "") + weeklyPrefix + WeeklyTip(level, "pro_200"));
                if (regular) lines.Add((large ? T("其他账号") + " · " : "") + weeklyPrefix + WeeklyTip(level, null));
                if ((large && NotifyRules.WeeklyStep(level, "pro_200") > 0) ||
                    (regular && NotifyRules.WeeklyStep(level, null) > 0))
                    lines.Add(T(LevelSkipKey));
                lines.Add(T(LevelEventsKey));
                lines.Add(scope);
                descriptions[level + 1] = String.Join("\n", lines);
            }
            return descriptions;
        }

        private FlowLayoutPanel LevelChoices(string name, int level, Action<int> set, SettingsAccount account = null)
        {
            return ChoiceRow(name, Levels, Math.Max(0, Math.Min(3, level + 1)),
                delegate(int selected) { if (set != null) set(selected - 1); }, LevelTips(account),
                account == null ? null : account.Slot, firstIsDanger: true);
        }

        private Label HelpText(string text, string name)
        {
            Label help = TextLine(text, false);
            help.Name = name;
            Font small = new Font(Font.FontFamily, 9f);
            help.Font = small;
            help.Disposed += delegate { small.Dispose(); };
            return help;
        }

        private void SetAlertGate(UiCheckBox toggle, string caption, bool enabled, bool writable)
        {
            toggle.Enabled = enabled && writable;
            toggle.Text = T(caption) + (!enabled && toggle.Checked ? " · " + T("已暂停") : "");
        }

        private void NotificationsPage()
        {
            GroupBox card = Card(); FlowLayoutPanel inner = Inner(card);
            var header = ActionRow();
            header.WrapContents = false;
            var title = (UiLabel)TextLine("默认额度提醒档位", true);
            title.Name = "global-level-title";
            var pending = TextLine("待应用", true);
            pending.Name = "global-level-pending";
            pending.Margin = new Padding(S(4), 0, 0, LayoutGap);
            header.Controls.AddRange(new Control[] { title, pending });
            inner.Controls.Add(header);
            inner.Controls.Add(HelpText(LevelHelpKey, "global-level-help"));
            FlowLayoutPanel global = ActionRow();
            global.Name = "global-level-actions";
            Label applyError = HelpText("", "global-level-error");
            applyError.Visible = false;
            applyError.Margin = new Padding(0, LayoutGap, 0, 0);
            var syncLevels = new List<Func<int, bool>>();
            UiButton apply = (UiButton)Button("应用到全部账号", true, null);
            apply.Name = "apply-global-level";
            apply.AutoSize = false;
            apply.Height = ControlHeight;
            apply.AccessibleDescription = T(LevelHelpKey);
            tips.SetToolTip(apply, apply.AccessibleDescription);
            Action updatePending = delegate
            {
                if (pendingGlobalLevel == snapshot.DefaultNotifyLevel &&
                    snapshot.Accounts.All(a => a.NotifyLevel == snapshot.DefaultNotifyLevel))
                    pendingGlobalLevel = null;
                apply.Enabled = pendingGlobalLevel.HasValue && actions.ApplyGlobalLevel != null;
                pending.Visible = pendingGlobalLevel.HasValue;
            };
            Action<int> select = delegate(int level)
            {
                // RadioButton can raise Click while accepting keyboard focus. Disabling Apply
                // during that transfer would move focus again, onto the sound switch.
                if (restoringContentFocus) return;
                pendingGlobalLevel = level;
                updatePending();
                if (applyError.Visible) { applyError.Visible = false; ResizeCards(); }
            };
            var choicesRow = LevelChoices("default-level", pendingGlobalLevel ?? snapshot.DefaultNotifyLevel, select);
            for (int i = 0; i < choicesRow.Controls.Count; i++)
            {
                int level = i - 1;
                // Clicking the already selected default can still unify per-account overrides.
                choicesRow.Controls[i].Click += delegate { select(level); };
            }
            apply.Click += delegate
            {
                if (!pendingGlobalLevel.HasValue) return;
                int level = pendingGlobalLevel.Value;
                if (actions.ApplyGlobalLevel == null || !actions.ApplyGlobalLevel(level))
                {
                    applyError.Text = T("保存失败，请重试。");
                    applyError.Visible = true;
                    ResizeCards();
                    return;
                }

                // The global save already covers all accounts. Keep HWNDs, scroll and input intact.
                snapshot.DefaultNotifyLevel = level;
                bool hadError = applyError.Visible;
                if (hadError) applyError.Visible = false;
                foreach (var sync in syncLevels) hadError |= sync(level);
                if (apply.Focused)
                {
                    restoringContentFocus = true;
                    try { choicesRow.Controls[level + 1].Focus(); }
                    finally { restoringContentFocus = false; }
                }
                pendingGlobalLevel = null;
                updatePending();
                pageInputs = PageInputs(snapshot);
                if (hadError) ResizeCards();
            };
            updatePending();
            global.Controls.Add(choicesRow);
            global.Controls.Add(apply);
            inner.Controls.Add(global);
            inner.Controls.Add(applyError);

            var sound = new UiCheckBox { AlertSwitch = true, Name = "notify-sound", Text = T("全局提醒声音"), AutoSize = true,
                Checked = snapshot.NotifySound, Enabled = actions.SetNotifySound != null, Margin = new Padding(0, LayoutGap, 0, 0) };
            sound.AccessibleDescription = T(SoundTipKey);
            tips.SetToolTip(sound, sound.AccessibleDescription);
            Label soundError = HelpText("保存失败，请重试。", "notify-sound-error");
            soundError.Visible = false;
            FlowLayoutPanel volumeRow = NotifyVolumeRow(soundError);
            bool restoringSound = false;
            sound.CheckedChanged += delegate
            {
                if (restoringSound) return;
                bool saved = actions.SetNotifySound != null && actions.SetNotifySound(sound.Checked);
                if (saved)
                {
                    snapshot.NotifySound = sound.Checked;
                    volumeRow.Enabled = sound.Checked;
                }
                else
                {
                    restoringSound = true;
                    sound.Checked = snapshot.NotifySound;
                    restoringSound = false;
                }
                bool showError = !saved;
                if (soundError.Visible != showError)
                {
                    soundError.Visible = showError;
                    ResizeCards();
                }
            };
            inner.Controls.Add(sound);
            inner.Controls.Add(volumeRow);
            inner.Controls.Add(soundError);

            var accountPaceSwitches = new List<UiCheckBox>();
            bool updatingAccountPace = false;
            var defaultDailyPace = new UiCheckBox
            {
                AlertSwitch = true, Name = "default-daily-pace",
                Text = T("推荐用量提醒"),
                AutoSize = true,
                Checked = snapshot.DefaultDailyPace,
                Enabled = actions.ApplyGlobalDailyPace != null,
                Margin = new Padding(0, LayoutGap, 0, 0)
            };
            Label dailyPaceHelp = HelpText(DailyPaceHelpKey, "global-daily-pace-help");
            string dailyPaceTip = T(DailyPaceTipKey);
            defaultDailyPace.AccessibleDescription = dailyPaceTip;
            dailyPaceHelp.AccessibleDescription = dailyPaceTip;
            tips.SetToolTip(defaultDailyPace, dailyPaceTip);
            tips.SetToolTip(dailyPaceHelp, dailyPaceTip);
            Label dailyPaceError = HelpText("保存失败，请重试。", "daily-pace-error");
            dailyPaceError.Visible = false;
            bool restoringDefaultDailyPace = false;
            defaultDailyPace.CheckedChanged += delegate
            {
                if (restoringDefaultDailyPace) return;
                bool requested = defaultDailyPace.Checked;
                bool saved = actions.ApplyGlobalDailyPace != null && actions.ApplyGlobalDailyPace(requested);
                if (saved)
                {
                    snapshot.DefaultDailyPace = requested;
                    foreach (UiCheckBox toggle in accountPaceSwitches)
                        SetAlertGate(toggle, "推荐用量提醒", requested, actions.SetAccountDailyPace != null);
                }
                else
                {
                    restoringDefaultDailyPace = true;
                    defaultDailyPace.Checked = snapshot.DefaultDailyPace;
                    restoringDefaultDailyPace = false;
                }
                if (dailyPaceError.Visible == saved)
                {
                    dailyPaceError.Visible = !saved;
                    ResizeCards();
                }
            };
            inner.Controls.Add(defaultDailyPace);
            inner.Controls.Add(dailyPaceHelp);
            inner.Controls.Add(dailyPaceError);

            var accountResetCreditSwitches = new List<UiCheckBox>();
            bool updatingAccountResetCredit = false;
            var defaultResetCredit = new UiCheckBox
            {
                AlertSwitch = true, Name = "default-reset-credit",
                Text = T("重置券提醒"),
                AutoSize = true,
                Checked = snapshot.DefaultResetCredit,
                Enabled = actions.ApplyGlobalResetCredit != null,
                Margin = new Padding(0, LayoutGap, 0, 0)
            };
            Label resetCreditHelp = HelpText(ResetCreditHelpKey, "global-reset-credit-help");
            string resetCreditTip = T(ResetCreditTipKey);
            defaultResetCredit.AccessibleDescription = resetCreditTip;
            resetCreditHelp.AccessibleDescription = resetCreditTip;
            tips.SetToolTip(defaultResetCredit, resetCreditTip);
            tips.SetToolTip(resetCreditHelp, resetCreditTip);
            Label resetCreditError = HelpText("保存失败，请重试。", "reset-credit-error");
            resetCreditError.Visible = false;
            bool restoringDefaultResetCredit = false;
            defaultResetCredit.CheckedChanged += delegate
            {
                if (restoringDefaultResetCredit) return;
                bool requested = defaultResetCredit.Checked;
                bool saved = actions.ApplyGlobalResetCredit != null && actions.ApplyGlobalResetCredit(requested);
                if (saved)
                {
                    snapshot.DefaultResetCredit = requested;
                    foreach (UiCheckBox toggle in accountResetCreditSwitches)
                        SetAlertGate(toggle, "重置券提醒", requested, actions.SetAccountResetCredit != null);
                }
                else
                {
                    restoringDefaultResetCredit = true;
                    defaultResetCredit.Checked = snapshot.DefaultResetCredit;
                    restoringDefaultResetCredit = false;
                }
                if (resetCreditError.Visible == saved)
                {
                    resetCreditError.Visible = !saved;
                    ResizeCards();
                }
            };
            inner.Controls.Add(defaultResetCredit);
            inner.Controls.Add(resetCreditHelp);
            inner.Controls.Add(resetCreditError);
            if (snapshot.Accounts.Count == 0)
            {
                inner = Inner(Card());
                inner.Controls.Add(TextLine("各账号提醒设置", true));
                Reading(inner);
                inner.Controls.Add(Button("绑定或更改账号", true, delegate { Call(actions.ConnectAccounts); }));
                return;
            }

            Label group = TextLine("各账号提醒设置", true);
            group.Margin = new Padding(0, 2, 0, 10);
            content.Controls.Add(group);
            foreach (SettingsAccount account in snapshot.Accounts)
            {
                SettingsAccount current = account;
                inner = Inner(Card(current.Slot));
                inner.Controls.Add(AccountHeader(current));
                Label levelError = HelpText("保存失败，请重试。", "level-error-" + current.Slot);
                levelError.Visible = false;
                FlowLayoutPanel accountChoices = null;
                bool restoringLevel = false;
                accountChoices = LevelChoices("level-" + current.Slot, current.NotifyLevel, delegate(int value)
                {
                    if (restoringLevel) return;
                    bool saved = actions.SetAccountLevel != null && actions.SetAccountLevel(current.Slot, value);
                    if (saved)
                    {
                        current.NotifyLevel = value;
                        if (pendingGlobalLevel.HasValue) select(pendingGlobalLevel.Value);
                    }
                    else
                    {
                        restoringLevel = true;
                        ((UiChoice)accountChoices.Controls[current.NotifyLevel + 1]).Checked = true;
                        restoringLevel = false;
                    }
                    if (levelError.Visible == saved)
                    {
                        levelError.Visible = !saved;
                        ResizeCards();
                    }
                }, current);
                syncLevels.Add(delegate(int applied)
                {
                    current.NotifyLevel = applied;
                    restoringLevel = true;
                    try { ((UiChoice)accountChoices.Controls[applied + 1]).Checked = true; }
                    finally { restoringLevel = false; }
                    if (!levelError.Visible) return false;
                    levelError.Visible = false;
                    return true;
                });
                accountChoices.Enabled = actions.SetAccountLevel != null;
                inner.Controls.Add(accountChoices);
                inner.Controls.Add(levelError);
                var accountPace = new UiCheckBox
                {
                    AlertSwitch = true, Name = "daily-pace-" + current.Slot,
                    AutoSize = true,
                    Checked = current.DailyPace,
                    Margin = new Padding(0, LayoutGap, 0, 0)
                };
                SetAlertGate(accountPace, "推荐用量提醒", snapshot.DefaultDailyPace, actions.SetAccountDailyPace != null);
                accountPace.AccessibleDescription = dailyPaceTip;
                tips.SetToolTip(accountPace, dailyPaceTip);
                Label accountPaceError = HelpText("保存失败，请重试。", "daily-pace-error-" + current.Slot);
                accountPaceError.Visible = false;
                accountPace.CheckedChanged += delegate
                {
                    if (updatingAccountPace) return;
                    bool requested = accountPace.Checked;
                    bool saved = snapshot.DefaultDailyPace && actions.SetAccountDailyPace != null && actions.SetAccountDailyPace(current.Slot, requested);
                    if (saved) current.DailyPace = requested;
                    else
                    {
                        updatingAccountPace = true;
                        accountPace.Checked = current.DailyPace;
                        updatingAccountPace = false;
                    }
                    if (accountPaceError.Visible == saved)
                    {
                        accountPaceError.Visible = !saved;
                        ResizeCards();
                    }
                };
                accountPaceSwitches.Add(accountPace);
                inner.Controls.Add(accountPace);
                inner.Controls.Add(accountPaceError);

                var accountResetCredit = new UiCheckBox
                {
                    AlertSwitch = true, Name = "reset-credit-" + current.Slot,
                    AutoSize = true,
                    Checked = current.ResetCredit,
                    Margin = new Padding(0, LayoutGap, 0, 0)
                };
                SetAlertGate(accountResetCredit, "重置券提醒", snapshot.DefaultResetCredit, actions.SetAccountResetCredit != null);
                accountResetCredit.AccessibleDescription = resetCreditTip;
                tips.SetToolTip(accountResetCredit, resetCreditTip);
                Label accountResetCreditError = HelpText("保存失败，请重试。", "reset-credit-error-" + current.Slot);
                accountResetCreditError.Visible = false;
                accountResetCredit.CheckedChanged += delegate
                {
                    if (updatingAccountResetCredit) return;
                    bool requested = accountResetCredit.Checked;
                    bool saved = snapshot.DefaultResetCredit && actions.SetAccountResetCredit != null && actions.SetAccountResetCredit(current.Slot, requested);
                    if (saved) current.ResetCredit = requested;
                    else
                    {
                        updatingAccountResetCredit = true;
                        accountResetCredit.Checked = current.ResetCredit;
                        updatingAccountResetCredit = false;
                    }
                    if (accountResetCreditError.Visible == saved)
                    {
                        accountResetCreditError.Visible = !saved;
                        ResizeCards();
                    }
                };
                accountResetCreditSwitches.Add(accountResetCredit);
                inner.Controls.Add(accountResetCredit);
                inner.Controls.Add(accountResetCreditError);
            }
        }
        private FlowLayoutPanel NotifyVolumeRow(Label soundError)
        {
            FlowLayoutPanel row = ActionRow();
            row.Name = "notify-volume-row";
            row.Margin = new Padding(0, S(4), 0, 0);
            row.Enabled = snapshot.NotifySound;
            Label label = TextLine("提醒音量", false);
            label.Name = "notify-volume-label";
            label.AutoSize = false;
            int labelWidth;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
                labelWidth = (int)Math.Ceiling(g.MeasureString(label.Text, Font, int.MaxValue, fmt).Width);
            label.Size = new Size(labelWidth + S(3), ControlHeight);
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Margin = new Padding(0, 0, S(1), 0);
            var volume = new UiPillSlider(new[] { 0, 25, 50, 75, 100 },
                new[] { T("静音"), T("轻声"), T("适中"), T("响亮"), T("最大") })
            {
                Name = "notify-volume", AccessibleName = label.Text,
                Size = new Size(S(204), ControlHeight + S(18)), Margin = Padding.Empty,
                Value = snapshot.NotifyVolume, Enabled = actions.SetNotifyVolume != null,
                Font = new Font(Font.FontFamily, 8.5f)
            };
            Font scaleFont = volume.Font;
            volume.Disposed += delegate { scaleFont.Dispose(); };
            Label percent = TextLine("", false);
            percent.AutoSize = false;
            percent.Name = "notify-volume-value";
            percent.Size = new Size(S(52), ControlHeight);
            percent.TextAlign = ContentAlignment.MiddleCenter;
            // 轨道右端有 11 DIP 内缩，右侧留出等宽内边距后文字紧致且正好落在「轨道末端—试听」正中，41 DIP 够放 100%。
            percent.Padding = new Padding(0, 0, S(11), 0);
            percent.Margin = Padding.Empty;
            var test = new UiButton
            {
                Name = "test-notify-volume", Text = T("试听"), Size = new Size(S(60), ControlHeight),
                Margin = Padding.Empty, AccessibleDescription = T("试听普通额度提醒音效，不同提醒的音效可能不同。")
            };
            tips.SetToolTip(test, test.AccessibleDescription);
            Action updateVolume = delegate
            {
                percent.Text = volume.Value == 0 ? T("静音") : volume.Value + "%";
                test.Enabled = volume.Value > 0 && actions.TestNotifyVolume != null;
            };
            updateVolume();
            test.Click += delegate { if (test.Enabled && actions.TestNotifyVolume != null) actions.TestNotifyVolume(volume.Value); };

            bool restoring = false;
            Action save = delegate
            {
                if (restoring || actions.SetNotifyVolume == null || snapshot.NotifyVolume == volume.Value) return;
                bool saved = actions.SetNotifyVolume(volume.Value);
                if (saved) snapshot.NotifyVolume = volume.Value;
                else
                {
                    restoring = true;
                    volume.Value = snapshot.NotifyVolume;
                    restoring = false;
                }
                if (soundError.Visible == saved)
                {
                    soundError.Visible = !saved;
                    ResizeCards();
                }
            };
            volume.DragCompleted += delegate { save(); };
            volume.ValueChanged += delegate
            {
                updateVolume();
                if (!volume.IsDragging) save();
            };
            row.Controls.AddRange(new Control[] { label, volume, percent, test });
            return row;
        }

        private Label PreferenceError(string name)
        {
            Label feedback = HelpText("保存失败，请重试。", name);
            feedback.Visible = false;
            return feedback;
        }

        private static bool TryPreference(string value, Func<string, bool> save, Action<string> legacySave)
        {
            if (save != null) return save(value);
            if (legacySave == null) return false;
            legacySave(value);
            return true;
        }

        private void ShowPreferenceError(Label feedback, bool failed)
        {
            if (feedback.IsDisposed || feedback.Visible == failed) return;
            feedback.Visible = failed;
            if (failed) ((UiLabel)feedback).NotifyTextChanged();
            ResizeCards();
        }

        private void GeneralPage()
        {
            GroupBox card = Card(); FlowLayoutPanel inner = Inner(card);
            inner.Controls.Add(TextLine("语言", true));
            UiComboBox language = new UiComboBox(); language.Name = "language";  language.Width = ShortSelectWidth;
            string[] values = { "auto", "zh", "ja", "en" }; language.Items.AddRange(new string[] { T("自动"), "中文", "日本語", "English" });
            int index = Array.IndexOf(values, snapshot.Language ?? "auto"); language.SelectedIndex = index < 0 ? 0 : index;
            inner.Controls.Add(language);
            Label languageError = PreferenceError("language-error");
            inner.Controls.Add(languageError);
            bool changingLanguage = false;
            language.SelectedIndexChanged += delegate
            {
                if (changingLanguage || language.SelectedIndex < 0) return;
                string requested = values[language.SelectedIndex];
                bool saved = TryPreference(requested, actions.TrySetLanguage, actions.SetLanguage);
                if (saved) snapshot.Language = requested;
                else
                {
                    changingLanguage = true;
                    try { language.SelectedIndex = Math.Max(0, Array.IndexOf(values, snapshot.Language ?? "auto")); }
                    finally { changingLanguage = false; }
                }
                ShowPreferenceError(languageError, !saved);
            };
            FlowLayoutPanel row = Row();
            CheckBox startup = new UiCheckBox(); startup.Name = "auto-start"; startup.Text = T("开机启动"); startup.AutoSize = true; startup.Checked = snapshot.AutoStart;
            startup.Margin = new Padding(0, S(3), 0, S(3));
            bool changingStartup = false;
            Label startupError = PreferenceError("auto-start-error");
            startup.CheckedChanged += delegate {
                if (changingStartup) return;
                bool requested = startup.Checked;
                bool saved = actions.SetAutoStart != null && actions.SetAutoStart(requested);
                if (saved) snapshot.AutoStart = requested;
                else
                { changingStartup = true; startup.Checked = !requested; changingStartup = false; }
                ShowPreferenceError(startupError, !saved);
            };
            row.Controls.Add(startup); inner.Controls.Add(row);
            inner.Controls.Add(startupError);
            card = Card(); inner = Inner(card); inner.Controls.Add(TextLine("程序与快捷方式", true));
            FlowLayoutPanel buttons = ActionRow();
            UiButton shortcut = (UiButton)Button("创建桌面快捷方式", false, delegate { Call(actions.CreateShortcut); });
            shortcut.IconKind = "shortcut"; shortcut.CenterIconGroup = true;
            UiButton exit = (UiButton)Button("退出程序", false, delegate { Call(actions.Exit); });
            exit.Danger = true; exit.IconKind = "exit"; exit.CenterIconGroup = true;
            buttons.Name = "general-actions";
            buttons.Controls.Add(shortcut);
            var feedback = FeedbackButton();
            if (actions.CheckUpdate == null && feedback != null) buttons.Controls.Add(feedback);
            buttons.Controls.Add(exit);
            EqualizeActions(buttons);
            inner.Controls.Add(buttons);
            if (actions.CheckUpdate != null)
            {
                card = Card();
                inner = Inner(card);
                Label heading = TextLine("软件更新", true);
                heading.Margin = new Padding(0, 0, 0, LayoutGap);
                inner.Controls.Add(heading);
                FlowLayoutPanel updateRow = ActionRow();
                updateRow.Name = "update-actions";
                checkUpdateButton = Button(Program.IsBeta ? "检查正式版" : "检查更新", false, delegate { Call(actions.CheckUpdate); RefreshReleaseStatus(); });
                checkUpdateButton.Name = "check-update";
                var autoUpdate = new UiCheckBox
                {
                    Name = "auto-update",
                    Text = T("有更新时自动更新"),
                    AutoSize = true,
                    MinimumSize = new Size(0, ControlHeight),
                    Checked = snapshot.AutoUpdate,
                    Enabled = actions.SetAutoUpdate != null,
                    Margin = new Padding(0)
                };
                bool changingAutoUpdate = false;
                Label autoUpdateError = PreferenceError("auto-update-error");
                autoUpdate.CheckedChanged += delegate
                {
                    if (changingAutoUpdate) return;
                    bool requested = autoUpdate.Checked;
                    bool saved = actions.SetAutoUpdate != null && actions.SetAutoUpdate(requested);
                    if (saved)
                        snapshot.AutoUpdate = requested;
                    else
                    {
                        changingAutoUpdate = true;
                        autoUpdate.Checked = !requested;
                        changingAutoUpdate = false;
                    }
                    ShowPreferenceError(autoUpdateError, !saved);
                };
                updateRow.Controls.Add(checkUpdateButton);
                if (Program.IsBeta) autoUpdate.Dispose();
                else
                {
                    autoUpdate.Margin = new Padding(0, 0, LayoutGap, 0);
                    updateRow.Controls.Add(autoUpdate);
                }
                var plan = Button("Beta 计划", false, delegate
                {
                    using (var dialog = new BetaAgreementForm(snapshot.Language))
                    {
                        DialogResult result = dialog.ShowDialog(this);
                        if (result == DialogResult.OK) Reload();
                        if (result == DialogResult.Retry) { Call(actions.CheckUpdate); RefreshReleaseStatus(true); }
                    }
                });
                plan.Name = "beta-plan";
                plan.Margin = Padding.Empty;
                if (feedback != null && feedback.BetaBadge)
                    plan.Height = checkUpdateButton.Height = feedback.Height = S(40);
                updateRow.Controls.Add(plan);
                if (feedback != null) updateRow.Controls.Add(feedback);
                inner.Controls.Add(updateRow);
                inner.Controls.Add(autoUpdateError);
                updateMessage = HelpText("", "update-status");
                updateMessage.Margin = new Padding(0, S(5), 0, 0);
                updateMessage.AccessibleRole = AccessibleRole.StaticText;
                inner.Controls.Add(updateMessage);
            }
            card.Margin = Padding.Empty;
        }

        private void PositionVersionFooter()
        {
            if (updateButton == null) return;
            bool available = updateStatus != null && updateStatus.Version != null;
            int bottom = Math.Max(0, ClientSize.Height - S(available ? 21 : 11));
            updateButton.Location = new Point(S(18), bottom - updateButton.Height);
            if (!available)
            {
                versionLabel.Location = new Point(S(18), bottom - versionLabel.PreferredHeight);
                return;
            }
            int height = versionLabel.PreferredHeight;
            versionRange.SetBounds(updateButton.Left, updateButton.Top - S(8) - height, updateButton.Width, height);
        }

        internal void RefreshReleaseStatus(bool force = false)
        {
            if (actions.ReadUpdate == null) return;
            UpdateStatus next = actions.ReadUpdate();
            if (!force && updateStatus == next) return;
            updateStatus = next;
            currentNoticeTimer.Stop();
            bool busy = next != null && next.Busy;
            bool hasVersion = next != null && next.Version != null;
            bool patch = hasVersion && next.Version.ToString(4) == VersionCaption();
            string availableText = !hasVersion ? "" : patch ? T("有可用补丁") : String.Format(T("可更新到 {0}"), next.Version);
            if (updateButton != null)
            {
                versionLabel.Text = VersionCaption();
                versionLabel.Visible = !hasVersion;
                versionRange.Visible = hasVersion;
                if (hasVersion) versionRange.SetVersions(versionLabel.Text, next.Version.ToString(4));
                updateButton.Text = T(Program.IsBeta ? "安装正式版" : patch ? "安装补丁" : "更新");
                updateButton.Visible = hasVersion;
                updateButton.Enabled = hasVersion && !busy;
                tips.SetToolTip(updateButton, availableText);
                PositionVersionFooter();
            }
            if (page != "general") return;
            if (checkUpdateButton != null) checkUpdateButton.Enabled = !busy;
            if (updateMessage == null) return;
            string text = "";
            switch (next == null ? UpdatePhase.Idle : next.Phase)
            {
                case UpdatePhase.Checking: text = T("正在检查更新…"); break;
                case UpdatePhase.Current:
                    int remaining = next.CurrentNoticeRemaining(System.Diagnostics.Stopwatch.GetTimestamp());
                    if (remaining > 0)
                    {
                        text = T(Program.IsBeta ? "暂无可安装的正式版" : "已是最新版本");
                        currentNoticeTimer.Interval = remaining;
                        currentNoticeTimer.Start();
                    }
                    break;
                case UpdatePhase.Available: text = availableText; break;
                case UpdatePhase.Downloading:
                    text = patch ? T("正在下载补丁…") : String.Format(T("正在下载 {0}…"), next.Version);
                    break;
                case UpdatePhase.Installing: text = T("正在重启并应用更新…"); break;
                case UpdatePhase.CheckFailed: text = T("检查失败，请重试。"); break;
                case UpdatePhase.InstallFailed: text = T("更新失败，请重试。"); break;
            }
            updateMessage.Text = text;
            updateMessage.Tag = next != null && next.Phase == UpdatePhase.Available;
            updateMessage.Visible = text.Length > 0;
            UiTheme.Apply(updateMessage);
            ResizeCards();
        }
        private UiButton FeedbackButton()
        {
            if (actions.FeedbackSnapshot == null && actions.FeedbackReport == null) return null;
            UiButton entry = (UiButton)Button("问题反馈", true, delegate
            {
                Func<string,string> render;
                bool beta = actions.BetaFeedbackSnapshot != null && BetaConsent.UseBetaFeedback;
                try { render = beta ? actions.BetaFeedbackSnapshot() :
                    actions.FeedbackSnapshot != null ? actions.FeedbackSnapshot() : actions.FeedbackReport; }
                catch (Exception) { render = null; }
                FeedbackForm.ShowFor(this, render, actions.SubmitFeedback, beta);
            });
            entry.Name = "feedback";
            entry.IconKind = "feedback";
            entry.BetaBadge = actions.BetaFeedbackSnapshot != null && BetaConsent.UseBetaFeedback;
            if (entry.BetaBadge) entry.AccessibleName = entry.Text + " beta";
            entry.CenterIconGroup = true;
            entry.Width = Math.Max(S(112), TextRenderer.MeasureText(entry.Text, Font).Width + S(52));
            return entry;
        }

        private void EqualizeActions(FlowLayoutPanel row, int horizontalPadding = 32)
        {
            var buttons = row.Controls.Cast<Button>().ToList();
            int width = S(100);
            int textPad = S(horizontalPadding), iconPad = S(58);
            foreach (UiButton button in buttons)
                width = Math.Max(width, TextRenderer.MeasureText(button.Text, Font).Width + (String.IsNullOrEmpty(button.IconKind) ? textPad : iconPad));
            int wrapGap = S(6);
            foreach (Button button in buttons)
            {
                button.AutoSize = false;
                button.Size = new Size(width, ControlHeight);
                button.Margin = new Padding(0, 0, LayoutGap, wrapGap);
            }
            buttons[buttons.Count - 1].Margin = Padding.Empty;
        }

        private sealed class UpdateVersionRange : Control
        {
            private string current = "", next = "";

            internal UpdateVersionRange()
            {
                AccessibleRole = AccessibleRole.StaticText;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            internal void SetVersions(string oldVersion, string newVersion)
            {
                current = oldVersion;
                next = newVersion;
                AccessibleName = current == next ? current : current + " → " + next;
                Invalidate();
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, UiTheme.Sidebar);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics graphics = e.Graphics;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.Default;
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var format = new StringFormat(StringFormat.GenericTypographic))
                using (var oldInk = new SolidBrush(ForeColor))
                using (var newInk = new SolidBrush(UiTheme.UpdateBlue))
                {
                    format.LineAlignment = StringAlignment.Center;
                    format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
                    if (current == next)
                    {
                        format.Alignment = StringAlignment.Center;
                        graphics.DrawString(current, Font, newInk, ClientRectangle, format);
                        return;
                    }
                    float oldWidth = graphics.MeasureString(current, Font, PointF.Empty, format).Width;
                    float newWidth = graphics.MeasureString(next, Font, PointF.Empty, format).Width;
                    float gap = Math.Max(2f, Height * .16f);
                    float arrowWidth = Math.Max(11.5f, Height * .73f);
                    float left = (Width - oldWidth - arrowWidth - newWidth - gap * 2f) / 2f;
                    float arrowLeft = left + oldWidth + gap;
                    float newLeft = arrowLeft + arrowWidth + gap;
                    graphics.DrawString(current, Font, oldInk, new RectangleF(left, 0, oldWidth, Height), format);
                    graphics.DrawString(next, Font, newInk, new RectangleF(newLeft, 0, newWidth, Height), format);

                    float middle = Height / 2f;
                    float tail = arrowLeft + .8f;
                    float tip = arrowLeft + arrowWidth - .8f;
                    float head = tip - Math.Max(4.4f, arrowWidth * .43f);
                    float shaft = Math.Max(1.7f, Height * .12f);
                    float wing = Math.Max(3.3f, Height * .22f);
                    using (var pen = new Pen(UiTheme.Accent, Math.Max(1f, Height * .063f)) { LineJoin = LineJoin.Round })
                    {
                        graphics.PixelOffsetMode = PixelOffsetMode.Half;
                        graphics.DrawPolygon(pen, new[]
                        {
                            new PointF(tail, middle - shaft), new PointF(head, middle - shaft),
                            new PointF(head, middle - wing), new PointF(tip, middle),
                            new PointF(head, middle + wing), new PointF(head, middle + shaft),
                            new PointF(tail, middle + shaft)
                        });
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (wheelFilter != null) Application.RemoveMessageFilter(wheelFilter);
                foreach (var saved in inactivePages.Values) saved.Dispose();
                inactivePages.Clear();
                scrollTimer.Dispose();
                tips.Dispose();
                themeTimer.Dispose();
                currentNoticeTimer.Dispose();
                refreshNoticeTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

namespace QuotaTrayApp
{
    // Membership is local to this Windows user. A changed agreement invalidates
    // the old receipt. Missing, unreadable or malformed receipts fail closed.
    internal static class BetaConsent
    {
        const string Agreement = "quota-beta-1";
        static string FileName { get { return System.IO.Path.Combine(FeedbackJournal.Root, "beta-consent.txt"); } }
        internal static bool UseBetaFeedback { get { return Program.IsBeta && Joined; } }
        internal static bool Joined
        {
            get
            {
                try
                {
                    var info = new System.IO.FileInfo(FileName);
                    return info.Exists && info.Length < 128 && System.IO.File.ReadAllText(FileName) == Agreement;
                }
                catch (Exception) { return false; }
            }
        }

        internal static bool Choose(bool join)
        {
            try
            {
                if (join)
                {
                    System.IO.Directory.CreateDirectory(FeedbackJournal.Root);
                    System.IO.File.WriteAllText(FileName, Agreement);
                }
                else System.IO.File.Delete(FileName);
                return Joined == join;
            }
            catch (Exception) { return false; }
        }
    }

    internal sealed class BetaAgreementForm : UiWindow
    {
        readonly string language;
        readonly bool joined;
        readonly UiLabel[] copy = new UiLabel[6];
        readonly UiButton change, stable;
        readonly UiLabel membership;
        string T(string key) { return QuotaSettingsForm.Translate(key, language); }

        internal BetaAgreementForm(string language)
        {
            this.language = language;
            joined = BetaConsent.Joined;
            Name = "beta-agreement";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            Text = TitlePrimary = T(joined ? "Beta 计划" : "Beta 试用协定");
            Font = UiTheme.UiFont(10.5f, FontStyle.Regular, language);
            string[] lines = {
                "额外诊断信息",
                "加入后，仅在 Beta 版打开反馈时才会在本机汇总系统版本、开机和程序启动时间、近期查询与故障、各账号位置的额度重置记录。这些时间可能透露你的使用习惯。",
                "发送前由你决定",
                "可编辑或删除预览中的任何内容。保存只写入本机。点击发送才会把预览全文发给开发者，离线时在本机暂存并重试。请勿填写密码、验证码或密钥。",
                Program.IsBeta ? "退出与版本切换" : "参与与退出",
                Program.IsBeta ? "可随时在「通用」退出，随即恢复普通反馈，已提交的报告仍会送达。退出不会替换程序。可检查并手动安装同系列或更高的正式版。" :
                    "参与状态保存在本机，可随时退出。正式版仍使用普通反馈，不会自动安装 Beta。",
            };
            for (int i=0;i<lines.Length;i++)
            {
                string text = T(lines[i]);
                if (i == 5 && !joined) text = T("点击「参与计划」即同意本协定。") + " " + text;
                var label = new UiLabel { Name = "beta-line-" + i, Text = text, UseMnemonic = false,
                    WrapText = true, TextAlign = ContentAlignment.MiddleLeft };
                if (i%2==0) label.Font = UiTheme.UiFont(10.5f, FontStyle.Bold, language);
                Controls.Add(copy[i] = label);
            }
            if (Program.IsBeta)
            {
                stable = new UiButton { Name="beta-stable", Text=T("检查正式版"), DialogResult=DialogResult.Retry, TabIndex=0 };
                Controls.Add(stable);
            }
            if (joined)
            {
                membership = new UiLabel { Name="beta-membership", Text=T("已参与计划"), TextAlign=ContentAlignment.MiddleRight,
                    Font=UiTheme.UiFont(10.5f, FontStyle.Bold, language), AccessibleRole=AccessibleRole.StaticText };
                Controls.Add(membership);
            }
            change = new UiButton { Name="beta-choice", Text=T(joined ? "退出计划" : "参与计划"), Accent=!joined, Danger=joined, TabIndex=1 };
            change.Click += delegate {
                if (BetaConsent.Choose(!joined)) DialogResult = DialogResult.OK;
                else MessageBox.Show(this,T("无法保存选择，请稍后重试。"),Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);
            };
            Controls.Add(change);
            int width = Math.Min(S(616), Screen.FromPoint(Cursor.Position).WorkingArea.Width);
            ClientSize = new Size(width,Arrange(width));
            MinimumSize = Size;
            ClientSizeChanged += delegate { Arrange(ClientSize.Width); };
            UiTheme.Hook(this);
        }

        int Arrange(int width)
        {
            int pad=S(20), y=ScaledCaptionHeight+S(10), room=width-2*pad;
            for (int i=0;i<copy.Length;i++)
            {
                int h=copy[i].GetPreferredSize(new Size(room-S(8),0)).Height+S(4);
                copy[i].SetBounds(pad,y,room,h);
                y+=h+(i%2==0?S(2):S(12));
            }
            int w=Math.Min(S(132),(room-2*S(10))/3),hButton=S(33);
            y+=S(6);
            if (stable != null) stable.SetBounds(pad,y,w,hButton);
            if (membership != null) membership.SetBounds(width-pad-w*2-S(10),y,w,hButton);
            change.SetBounds(width-pad-w,y,w,hButton);
            return y+hButton+pad;
        }
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
            DialogResult = DialogResult.Cancel;
            return true;
        }
    }

    internal sealed class FeedbackForm : UiWindow
    {
        private readonly string language;
        private readonly Func<string,string> report, submit;
        private readonly Dictionary<string,string> submitted = new Dictionary<string,string>(StringComparer.Ordinal);
        private readonly UiLabel notice = new UiLabel(), status = new UiLabel();
        private readonly ReportEditor description = new ReportEditor(), preview = new ReportEditor();
        private readonly UiButton save = new UiButton();
        private readonly UiButton send;
        private string body;
        private bool submitting, rendering, editing;
        private readonly bool beta;

        internal static void ShowFor(IWin32Window owner, Func<string,string> report, Func<string,string> submit = null, bool beta = false)
        {
            var settings = owner as QuotaSettingsForm;
            using (var form = new FeedbackForm(report, submit, settings == null ? L.Lang : settings.CurrentLanguage, beta))
                form.ShowDialog(owner);
        }

        private string T(string text) { return QuotaSettingsForm.Translate(text, language); }

        internal FeedbackForm(Func<string,string> report, Func<string,string> submit, string language, bool beta = false)
        {
            this.report = report;
            this.submit = submit;
            this.beta = beta;
            this.language = language;
            Name = "feedback-form";
            Text = TitlePrimary = T("问题反馈");
            if (beta) TitleSecondary = "beta";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = ShowInTaskbar = false;
            Font = UiTheme.UiFont(10.5f, FontStyle.Regular, language);
            Size area = Screen.FromPoint(Cursor.Position).WorkingArea.Size;
            MinimumSize = new Size(Math.Min(area.Width, S(560)), Math.Min(area.Height, S(508)));
            ClientSize = new Size(Math.Min(area.Width, S(640)), Math.Min(area.Height, S(580)));

            notice.Name = "feedback-notice";
            notice.WrapText = status.WrapText = true;
            notice.UseMnemonic = status.UseMnemonic = false;
            notice.Text = beta ? T(submit == null ? "报告含环境和时间信息。可编辑全文，保存只写入本机。" :
                "环境和时间信息未脱敏。\n可先删改，发送时开发者将收到预览全文。") :
                submit == null ? T("文件仅保存在本机。请核对预览，确认后自行分享。") : "";
            notice.Visible = notice.Text.Length > 0;
            notice.Tag = beta;
            notice.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(notice);
            AddEditor(description, "feedback-description", T("问题描述"), 0);
            description.MaxLength = 2000;
            description.AccessibleDescription = T("选填") + " · " + T("请勿填写密码、验证码或密钥。");
            AddEditor(preview, "feedback-preview", T("报告预览"), 1);
            preview.Card.Note = T(beta ? "可直接编辑全文" : "已自动脱敏，请核对内容");
            if (beta) preview.TextChanged += delegate { if (!rendering) EditPreview(); };
            status.Name = "feedback-status";
            status.AccessibleRole = AccessibleRole.StatusBar;
            status.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(status);
            save.Name = "feedback-save";
            save.Text = T("保存为文本…");
            save.Accent = submit == null;
            save.TabIndex = 2;
            save.Click += delegate { SaveReport(ChoosePath); };
            Controls.Add(save);
            if (submit != null)
            {
                send = new UiButton { Name = "feedback-send", Text = T("发送反馈"), Accent = true, TabIndex = 3 };
                send.Click += delegate { SubmitReport(); };
                Controls.Add(send);
            }
            ClientSizeChanged += delegate { Arrange(); };
            Layout += delegate { if (TitleBar.Width != ClientSize.Width) TitleBar.Width = ClientSize.Width; };
            description.TextChanged += delegate { UpdatePreview(); };
            description.Hint = T("请勿填写密码、验证码或密钥。");
            Shown += delegate { Arrange(); description.Focus(); };
            UiTheme.Hook(this);
            UpdatePreview();
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
            Close();
            return true;
        }

        private sealed class EditorCard : UiCard
        {
            internal bool Locked;
            private string note;
            internal string Note { set { if (note != value) { note = value; Invalidate(); } } }
            protected override Color BorderColor { get { return !Locked && ContainsFocus ? UiTheme.Accent : base.BorderColor; } }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                float scale = UiTheme.DpiScaleOf(this);
                int inset = UiTheme.S(14, scale);
                UiTheme.DrawText(this, e.Graphics, note, Font,
                    new Rectangle(inset, inset, Width - 2 * inset, UiTheme.S(28, scale)),
                    SystemInformation.HighContrast ? SystemColors.WindowText : UiTheme.Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        // Keep EDIT in charge of selection, IME and wrapping. The shared rail mirrors its
        // physical (wrapped) lines, including scrolling caused by typing or selection.
        private sealed class ReportEditor : AlphaTextBox
        {
            [DllImport("user32.dll")] private static extern int SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
            private const int EM_GETLINECOUNT = 0xBA, EM_GETFIRSTVISIBLELINE = 0xCE, EM_LINESCROLL = 0xB6;
            internal readonly EditorCard Card = new EditorCard();
            internal readonly UiScrollBar Rail = new UiScrollBar();
            internal string Hint;
            private bool composing;
            private int rows = 1, wheel, lastTop = -1, lastTotal, lastRows;

            internal ReportEditor()
            {
                Rail.Scrolled += value => ScrollLines((int)Math.Round(value) - Read(EM_GETFIRSTVISIBLELINE));
                Rail.WheelDelta += Wheel;
            }

            private int Read(int msg) { return SendMessage(Handle, msg, IntPtr.Zero, IntPtr.Zero); }

            private void ScrollLines(int lines)
            {
                if (lines == 0 || !IsHandleCreated) return;
                SendMessage(Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)lines);
                SyncRail();
            }

            private void Wheel(int delta)
            {
                int step = SystemInformation.MouseWheelScrollLines;
                wheel += delta;
                int ticks = wheel / 120;
                wheel %= 120;
                ScrollLines(-ticks * (step < 0 ? rows : Math.Min(step, rows)));
            }

            internal void Fit(int x, int y, int width, int room)
            {
                int line = TextRenderer.MeasureText("Ag", Font, Size.Empty, TextFormatFlags.NoPadding).Height;
                if (IsHandleCreated && TextLength > 1)
                {
                    int second = GetFirstCharIndexFromLine(1);
                    if (second > 0 && second < TextLength)
                    {
                        int advance = GetPositionFromCharIndex(second).Y - GetPositionFromCharIndex(0).Y;
                        if (advance > line / 2 && advance < line * 2) line = advance;
                    }
                }
                rows = Math.Max(1, room / line);
                SetBounds(x, y, width, Math.Min(room, rows * line));
                SyncRail();
            }

            private void SyncRail()
            {
                if (!IsHandleCreated || IsDisposed || Rail.IsDisposed) return;
                int top = Read(EM_GETFIRSTVISIBLELINE), total = Read(EM_GETLINECOUNT);
                if (top == lastTop && total == lastTotal && rows == lastRows) return;
                lastTop = top; lastTotal = total; lastRows = rows;
                Rail.Visible = total > rows;
                Rail.UpdateMetrics(rows, total, top, 0, total - rows);
            }

            protected override void WndProc(ref Message m)
            {
                const int WM_PAINT = 15, WM_PRINTCLIENT = 0x318, WM_MOUSEWHEEL = 0x20A;
                const int WM_IME_STARTCOMPOSITION = 0x10d, WM_IME_ENDCOMPOSITION = 0x10e;
                if (m.Msg == WM_IME_STARTCOMPOSITION || m.Msg == WM_IME_ENDCOMPOSITION)
                {
                    composing = m.Msg == WM_IME_STARTCOMPOSITION;
                    if (composing) { Invalidate(); Update(); }
                    base.WndProc(ref m);
                    if (!composing) Invalidate();
                    return;
                }
                if (m.Msg == WM_MOUSEWHEEL) { Wheel((short)(m.WParam.ToInt64() >> 16)); return; }
                base.WndProc(ref m);
                if (m.Msg != WM_PAINT && m.Msg != WM_PRINTCLIENT) return;
                if (m.Msg == WM_PAINT) SyncRail();
                if (composing || ReadOnly || TextLength != 0 || String.IsNullOrEmpty(Hint) || (m.Msg == WM_PRINTCLIENT && m.WParam == IntPtr.Zero)) return;
                using (Graphics g = m.Msg == WM_PRINTCLIENT ? Graphics.FromHdc(m.WParam) : CreateGraphics())
                    TextRenderer.DrawText(g, Hint, Font, ClientRectangle,
                        SystemInformation.HighContrast ? SystemColors.GrayText : UiTheme.Muted,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
        }

        private void AddEditor(ReportEditor editor, string name, string caption, int order)
        {
            EditorCard card = editor.Card;
            card.Text = caption;
            card.TabIndex = order;
            editor.Name = name;
            editor.AccessibleName = caption;
            editor.Multiline = editor.AcceptsReturn = true;
            editor.ReadOnly = editor == preview && !beta;
            editor.MaxLength = 0;
            editor.BorderStyle = BorderStyle.None;
            editor.ScrollBars = ScrollBars.None;
            editor.GotFocus += delegate { card.Invalidate(); };
            editor.LostFocus += delegate { card.Invalidate(); };
            editor.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyData == (Keys.Control | Keys.A)) { editor.SelectAll(); e.SuppressKeyPress = true; }
            };
            editor.Rail.Name = name + "-scroll";
            editor.Rail.AccessibleName = caption;
            card.Controls.Add(editor);
            card.Controls.Add(editor.Rail);
            Controls.Add(card);
        }

        private void Arrange()
        {
            int pad = S(16), gap = S(10), width = ClientSize.Width - 2 * pad;
            // The non-client resize pass can still report the previous frame width.
            TitleBar.SetBounds(0, 0, ClientSize.Width, ScaledCaptionHeight);
            int y = ScaledCaptionHeight + S(6);
            int buttonWidth = language == "en" ? S(132) : S(120), buttonHeight = S(33);
            int left = ClientSize.Width - pad - (send == null ? buttonWidth : 2 * buttonWidth + gap);
            int noteWidth = left - pad - gap;
            int noteHeight = notice.GetPreferredSize(new Size(noteWidth - S(8), 0)).Height + S(4);
            int footerHeight = Math.Max(buttonHeight, noteHeight);
            int footer = ClientSize.Height - pad - footerHeight;
            int bottom = footer + (footerHeight - buttonHeight) / 2;
            notice.SetBounds(pad, footer, noteWidth, footerHeight);
            save.SetBounds(left, bottom, buttonWidth, buttonHeight);
            if (send != null) send.SetBounds(left + buttonWidth + gap, bottom, buttonWidth, buttonHeight);
            int statusHeight = String.IsNullOrEmpty(status.Text) ? 0 :
                Math.Min(S(70), status.GetPreferredSize(new Size(width - S(8), 0)).Height + S(6));
            status.SetBounds(pad, footer - gap - statusHeight, width, statusHeight);
            int available = status.Top - y - gap - (statusHeight == 0 ? 0 : gap);
            int first = Math.Max(S(118), Math.Min(S(144), available / 3));
            PlaceEditor(description, pad, y, width, first);
            PlaceEditor(preview, pad, y + first + gap, width, available - first);
        }

        private void PlaceEditor(ReportEditor editor, int left, int top, int width, int height)
        {
            editor.Card.SetBounds(left, top, width, height);
            int room = Math.Max(1, height - S(58));
            editor.Fit(S(11), S(46), width - S(39), room);
            editor.Rail.SetBounds(width - S(22), S(44), S(14), editor.Height + S(4));
        }

        private void Status(string text, bool error)
        {
            status.Text = text;
            status.Tag = error;
            UiTheme.Apply(status);
            status.NotifyTextChanged();
            Arrange();
        }

        private void UpdatePreview()
        {
            if (editing) return;
            description.Card.Note = T("选填") + "   " + description.TextLength + " / " + description.MaxLength;
            body = null;
            rendering = true;
            try
            {
                string result = report == null ? null : report(description.Text);
                // A native EDIT control would silently hide anything after a NUL.
                if (!String.IsNullOrWhiteSpace(result) && result.IndexOf('\0') < 0)
                {
                    preview.Text = result;
                    if (preview.Text == result) body = result;
                }
            }
            catch (Exception) { /* Never fall back to raw input or expose exception details. */ }
            if (body == null) preview.Clear();
            rendering = false;
            UpdateActions(body == null ? T("无法生成预览，请重试。") : null);
        }

        private void EditPreview()
        {
            // Once edited, the preview is the only document. Never regenerate
            // a deleted line from the immutable diagnostic snapshot.
            if (!editing)
            {
                editing = true;
                description.Card.Locked = true;
                description.ReadOnly = true;
                description.TabStop = false;
                description.ForeColor = UiTheme.Muted;
                description.Card.Note = T("只读 · 请在下方修改全文");
            }
            string value = preview.Text;
            string error = null;
            try
            {
                if (String.IsNullOrWhiteSpace(value)) error = T("报告不能为空。");
                else if (new System.Text.UTF8Encoding(false, true).GetByteCount(value) > FeedbackDelivery.BodyLimit)
                    error = T("报告超过 16 KB，请删减后再试。");
                else if (!FeedbackJournal.SafeEditedReport(value)) error = T("请先删除敏感信息或无效字符。");
            }
            catch (Exception) { error = T("请先删除敏感信息或无效字符。"); }
            body = error == null ? value : null;
            UpdateActions(error);
        }

        private void UpdateActions(string error)
        {
            save.Enabled = body != null;
            string previous = null;
            if (send != null)
                send.Enabled = !submitting && body != null && !submitted.TryGetValue(body, out previous);
            bool atLimit = !editing && description.TextLength >= description.MaxLength && previous == null;
            Status(error != null ? error :
                atLimit ? T("已达 2000 字上限，请核对预览。") : previous, body == null || atLimit);
        }

        private string ChoosePath()
        {
            using (var dialog = new SaveFileDialog {
                Title = T("保存为文本…"), Filter = T("文本文件") + " (*.txt)|*.txt",
                FileName = "feedback-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt",
                DefaultExt = "txt", AddExtension = true, OverwritePrompt = true, RestoreDirectory = true })
                return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }

        internal void SaveReport(Func<string> choosePath)
        {
            string snapshot = body;
            if (snapshot == null) return;
            if (beta && !BetaConsent.UseBetaFeedback) { Status(T("请先加入 Beta 计划。"), true); return; }
            try
            {
                string path = choosePath();
                if (String.IsNullOrEmpty(path)) return;
                System.IO.File.WriteAllText(path, snapshot, new System.Text.UTF8Encoding(false, true));
                Status(T("已保存。"), false);
            }
            catch (Exception) { Status(T("保存失败，请换个位置重试。"), true); }
        }

        private void SubmitReport()
        {
            string snapshot = body;
            if (submitting || snapshot == null || submitted.ContainsKey(snapshot)) return;
            if (beta && !BetaConsent.UseBetaFeedback) { Status(T("请先加入 Beta 计划。"), true); return; }
            submitting = true;
            send.Enabled = false;
            try
            {
                string message = submit(snapshot);
                if (String.IsNullOrWhiteSpace(message)) message = T("已提交此反馈。");
                submitted.Add(snapshot, message);
                if (body == snapshot) Status(message, false);
            }
            catch (Exception) { Status(T("无法提交反馈，请稍后重试。"), true); }
            finally
            {
                submitting = false;
                send.Enabled = body != null && !submitted.ContainsKey(body);
            }
        }
    }

    internal sealed class ReleaseUpdateDialog : UiWindow
    {
        private readonly Label detail;
        private readonly Label percent;
        private readonly UpdateTrack track;
        private readonly Button confirm;
        private Action restart;
        private bool working = true;

        internal ReleaseUpdateDialog()
        {
            Font = UiTheme.UiFont(10.5f);
            Text = L.T("正在更新");
            TitlePrimary = Text;
            ShowIcon = true;
            MinimizeBox = MaximizeBox = CanResize = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(396), S(197));

            var card = new UiCard { Bounds = new Rectangle(S(16), S(52), S(364), S(129)) };
            Controls.Add(card);
            detail = new UiLabel
            {
                Name = "update-progress-detail", Text = L.T("正在检查更新…"),
                Bounds = new Rectangle(S(16), S(13), S(332), S(62)),
                TextAlign = ContentAlignment.TopLeft
            };
            track = new UpdateTrack { Name = "update-progress-track", Bounds = new Rectangle(S(16), S(64), S(332), S(7)) };
            percent = new UiLabel
            {
                Name = "update-progress-percent", Bounds = new Rectangle(S(16), S(79), S(332), S(20)),
                TextAlign = ContentAlignment.MiddleRight
            };
            confirm = new UiButton
            {
                Name = "update-confirm", Text = L.T("确定"), Accent = true, Visible = false,
                Bounds = new Rectangle(S(238), S(84), S(110), S(32))
            };
            confirm.Click += delegate { Close(); };
            card.Controls.Add(detail);
            card.Controls.Add(track);
            card.Controls.Add(percent);
            card.Controls.Add(confirm);
            track.BringToFront();
            percent.BringToFront();
            UiTheme.Hook(this);
        }

        internal void Post(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        internal void SetDownloading(Version version, int progress)
        {
            detail.Text = version.ToString() == Program.DisplayVersion ? L.T("正在下载补丁…") : L.F("正在下载 {0}…", version);
            track.Percent = progress;
            percent.Text = progress + "%";
        }

        internal void SetInstalling()
        {
            detail.Text = L.T("正在替换程序文件…");
            track.Percent = 100;
            percent.Text = "100%";
        }

        internal void SetComplete(Version version, Action start)
        {
            restart = start;
            ShowResult(L.T("更新已完成"), version.ToString() == Program.DisplayVersion ?
                L.T("补丁已安装") : L.F("已更新到 {0}", version));
        }

        internal void SetFailure(string message)
        {
            restart = null;
            ShowResult(L.T("更新失败"), message);
        }

        private void ShowResult(string title, string message)
        {
            working = false;
            TitlePrimary = Text = title;
            detail.Text = message;
            track.Visible = percent.Visible = false;
            confirm.Visible = confirm.Enabled = true;
            AcceptButton = confirm;
            confirm.Focus();
        }

        internal void Finish()
        {
            working = false;
            restart = null;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                if (working) e.Cancel = true;
                else if (restart != null)
                {
                    Action start = restart;
                    restart = null;
                    working = e.Cancel = true;
                    confirm.Enabled = false;
                    detail.Text = L.T("正在启动额度显示器…");
                    start();
                }
            }
            base.OnFormClosing(e);
        }

        internal sealed class UpdateTrack : Control
        {
            private int percent;
            internal UpdateTrack()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }
            internal int Percent { set { percent = Math.Max(0, Math.Min(100, value)); Invalidate(); } }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, Parent == null ? UiTheme.Surface : Parent.BackColor);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                PaintProgress(e.Graphics, ClientRectangle, percent);
            }

            internal static void PaintProgress(Graphics graphics, Rectangle bounds, int percent)
            {
                RectangleF track = RectangleF.Inflate(bounds, -1f, -1f);
                if (track.Width <= 0 || track.Height <= 0) return;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                if (percent < 100) FillCapsule(graphics, track, UiTheme.Input);
                if (percent > 0)
                {
                    track.Width *= percent / 100f;
                    FillCapsule(graphics, track, UiTheme.Accent);
                }
            }

            private static void FillCapsule(Graphics graphics, RectangleF bounds, Color color)
            {
                if (bounds.Width < 1f) return;
                using (GraphicsPath shape = UiTheme.Round(bounds, bounds.Height / 2f))
                using (var brush = new LinearGradientBrush(bounds, ControlPaint.Light(color, .14f), color, 90f))
                    graphics.FillPath(brush, shape);
            }
        }
    }
}


namespace QuotaTrayApp
{
    // Shared geometry and palette for settings and its owned dialogs. Tray drawing stays separate.
    internal static class UiTheme
    {
        private static bool serifChecked;
        private static FontFamily cachedZhSerifFamily, cachedSansFamily;
        internal static FontFamily FontFamilyFor(string language = null)
        {
            string resolved = L.Guess(language ?? L.Lang);
            if (resolved == "zh")
            {
                if (!serifChecked)
                {
                    serifChecked = true;
                    foreach (string name in new[] { "Noto Serif SC", "Source Han Serif SC", "Songti SC" })
                    {
                        try
                        {
                            var family = new FontFamily(name);
                            if (family.IsStyleAvailable(FontStyle.Regular)) { cachedZhSerifFamily = family; break; }
                            family.Dispose();
                        }
                        catch { }
                    }
                }
                if (cachedZhSerifFamily != null) return cachedZhSerifFamily;
            }
            if (cachedSansFamily == null)
            {
                try { cachedSansFamily = new FontFamily("Microsoft YaHei UI"); }
                catch { cachedSansFamily = FontFamily.GenericSansSerif; }
            }
            return cachedSansFamily;
        }
        internal static Font UiFont(float size, FontStyle style = FontStyle.Regular, string language = null)
        {
            return new Font(FontFamilyFor(language), size, style);
        }

        internal const int WindowRadius = 8;
        internal const int Radius = 6;
        internal const int CardRadius = 10;
        internal const int CardInnerRadius = 9;
        private static readonly Color SelectedDangerBorder = Color.FromArgb(243, 169, 177);
        internal static string Mode = "auto";
        internal static bool Dark;
        internal static event EventHandler Changed;
        internal static Color Background { get { return Dark ? Color.FromArgb(31, 31, 31) : Color.FromArgb(244, 247, 245); } }
        internal static Color Sidebar { get { return Dark ? Color.FromArgb(38, 38, 38) : Color.FromArgb(230, 237, 232); } }
        internal static Color WarningText { get { return Dark ? Color.FromArgb(252, 154, 158) : Color.FromArgb(161, 35, 52); } }
        internal static Color PartialRefreshText { get { return Dark ? Color.FromArgb(250, 204, 126) : Color.FromArgb(125, 74, 10); } }
        internal static Color UpdateBlue { get { return Dark ? Color.FromArgb(139, 190, 255) : Color.FromArgb(18, 72, 151); } }
        internal static Color Surface { get { return Dark ? Color.FromArgb(47, 47, 47) : Color.White; } }
        internal static Color Input { get { return Dark ? Color.FromArgb(57, 57, 57) : Color.FromArgb(239, 242, 246); } }
        internal static Color TextColor { get { return Dark ? Color.FromArgb(242, 242, 242) : Color.FromArgb(14, 19, 26); } }
        internal static Color Muted { get { return Dark ? Color.FromArgb(176, 182, 190) : Color.FromArgb(52, 62, 74); } }
        internal static Color Accent { get { return Dark ? Color.FromArgb(125, 221, 184) : Color.FromArgb(12, 84, 64); } }
        internal static Color Selection { get { return Dark ? Color.FromArgb(40, 68, 58) : Color.FromArgb(204, 228, 216); } }
        internal static Color Border { get { return Dark ? Color.FromArgb(70, 74, 78) : Color.FromArgb(212, 219, 226); } }
        // Account colors belong to slots a–e and stay stable when other slots are removed.
        private static readonly Color[] DarkAccounts = {
            Color.FromArgb(125, 221, 184), Color.FromArgb(123, 191, 250), Color.FromArgb(195, 164, 251),
            Color.FromArgb(240, 193, 108), Color.FromArgb(242, 155, 199)
        };
        private static readonly Color[] LightAccounts = {
            Color.FromArgb(12, 84, 64), Color.FromArgb(20, 84, 146), Color.FromArgb(98, 56, 152),
            Color.FromArgb(122, 76, 12), Color.FromArgb(136, 44, 96)
        };
        internal static int AccountNumber(string slot)
        {
            return slot != null && slot.Length == 1 && slot[0] >= 'a' && slot[0] <= 'e' ? slot[0] - 'a' + 1 : 0;
        }
        internal static Color AccountColor(string slot)
        {
            int number = AccountNumber(slot);
            return number == 0 ? Accent : (Dark ? DarkAccounts : LightAccounts)[number - 1];
        }
        internal static string Normalize(string value) { return value == "dark" || value == "light" ? value : "auto"; }
        internal static void Set(string mode)
        {
            Mode = Normalize(mode); Dark = Mode == "dark" || (Mode == "auto" && TrayContext.IsDarkMode());
            if (Changed != null) Changed(null, EventArgs.Empty);
        }
        internal static void RefreshSystem()
        {
            if (Mode == "auto" && Dark != TrayContext.IsDarkMode()) Set(Mode);
        }
        [DllImport("uxtheme.dll", CharSet=CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd,string subApp,string subId);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionData data);
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct AccentPolicy { public int AccentState, AccentFlags; public uint GradientColor; public int AnimationId; }
        [StructLayout(LayoutKind.Sequential)] private struct WindowCompositionData { public int Attribute; public IntPtr Data; public int SizeOfData; }
        private static readonly IntPtr ZeroBrush = CreateSolidBrush(0);

        internal static float SystemDpiScale()
        {
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
            catch { return 1f; }
        }
        internal static int S(int px, float scale) { return scale == 1f ? px : (int)Math.Round(px * scale); }
        internal static float DpiScaleOf(Control control)
        {
            if (control == null) return SystemDpiScale();
            UiWindow window = control.FindForm() as UiWindow;
            return window != null ? window.UiScale : SystemDpiScale();
        }

        internal static int DarkGlassBaseAlpha = 12, LightGlassBaseAlpha = 22;
        internal static int DarkSidebarGlassAlpha = 130, LightSidebarGlassAlpha = 96;
        internal static int DarkContentGlassAlpha = 32, LightContentGlassAlpha = 78;
        internal static int DarkCardGlassAlpha = 136, LightCardGlassAlpha = 62;

        internal static Color GlassMuted { get { return Dark ? Muted : Color.FromArgb(28, 36, 46); } }
        internal static Color SettingsCaptionInk
        {
            get { return Dark ? Color.FromArgb(82, 135, 116) : Color.FromArgb(54, 89, 77); }
        }
        internal static Color SidebarGlassTint { get { return Dark ? Color.FromArgb(DarkSidebarGlassAlpha, 34, 36, 40) : Color.FromArgb(LightSidebarGlassAlpha, 247, 249, 250); } }
        internal static Color ContentGlassTint { get { return Dark ? Color.FromArgb(DarkContentGlassAlpha, 31, 31, 31) : Color.FromArgb(LightContentGlassAlpha, 245, 248, 249); } }
        internal static Color CardGlassColor(Color surface) { return Color.FromArgb(Dark ? DarkCardGlassAlpha : LightCardGlassAlpha, surface); }
        internal static bool IsGlass(Control control)
        {
            if (control == null) return false;
            Form form = control.FindForm();
            UiWindow window = form as UiWindow;
            if (window != null) return window.GlassEnabled;
            ToastForm toast = form as ToastForm;
            return toast != null && toast.GlassEnabled;
        }
        internal static void ClearGlass(Graphics g, Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            IntPtr hdc = g.GetHdc();
            try
            {
                NativeRect rc = new NativeRect { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
                FillRect(hdc, ref rc, ZeroBrush);
            }
            finally { g.ReleaseHdc(hdc); }
        }
        internal static void SetAcrylic(IntPtr hwnd, bool enabled)
        {
            uint a = (uint)Math.Max(0, Math.Min(255, Dark ? DarkGlassBaseAlpha : LightGlassBaseAlpha));
            // Light mode keeps RGB <= 200 in GradientColor because Win11 DWM triggers an ~85% white veil or dark cutoff above ~205.
            uint rgb = Dark ? 0x001D2028u : 0x00C8C6C4u;
            uint gradient = (a << 24) | rgb;
            AccentPolicy policy = new AccentPolicy { AccentState = enabled ? 4 : 0, AccentFlags = 0, GradientColor = enabled ? gradient : 0u };
            int size = Marshal.SizeOf(policy);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                WindowCompositionData data = new WindowCompositionData { Attribute = 19, Data = ptr, SizeOfData = size };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        private static bool IsVersionText(Control control)
        {
            return control.Name == "version-label" || control.Name == "update-version-range";
        }

        private static bool IsInSidebar(Control control)
        {
            for (Control c = control; c != null; c = c.Parent)
                if (c.Name == "sidebar" || IsVersionText(c) || c.Name == "version-update") return true;
            return false;
        }
        private static UiCard FindCardParent(Control control)
        {
            for (Control c = control == null ? null : control.Parent; c != null; c = c.Parent)
                if (c is UiCard) return (UiCard)c;
            return null;
        }
        static Color ContentTintFor(Control control)
        {
            return !Dark && control != null && control.FindForm() is FeedbackForm
                ? Color.FromArgb(170, ContentGlassTint) : ContentGlassTint;
        }

        internal static void PaintUnderlay(Control control, Graphics g, Rectangle rect, Color? opaqueFallback = null)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            if (!IsGlass(control))
            {
                Color fallback = opaqueFallback ?? (control != null && control.Parent != null ? control.Parent.BackColor : Background);
                using (Brush b = new SolidBrush(fallback)) g.FillRectangle(b, rect);
                return;
            }
            ClearGlass(g, rect);
            if (IsInSidebar(control))
            {
                using (Brush b = new SolidBrush(SidebarGlassTint)) g.FillRectangle(b, rect);
                return;
            }
            using (Brush content = new SolidBrush(ContentTintFor(control))) g.FillRectangle(content, rect);
            UiCard card = FindCardParent(control);
            if (card != null)
            {
                Color cardFill = card.HasTextBox ? card.SurfaceColor : CardGlassColor(card.SurfaceColor);
                using (Brush b = new SolidBrush(cardFill)) g.FillRectangle(b, rect);
            }
        }
        internal static void PaintSplitGlass(UiWindow window, Graphics g, int width, int height)
        {
            Rectangle full = new Rectangle(0, 0, width, height);
            if (width <= 0 || height <= 0) return;
            if (window == null || !window.GlassEnabled)
            {
                g.Clear(Background);
                Control sb = window == null ? null : window.Controls["sidebar"];
                if (sb != null) using (Brush fill = new SolidBrush(Sidebar)) g.FillRectangle(fill, 0, 0, sb.Right, height);
                return;
            }
            ClearGlass(g, full);
            Control sidebar = window.Controls["sidebar"];
            if (sidebar != null && sidebar.Right > 0)
            {
                int split = Math.Min(width, sidebar.Right);
                using (Brush left = new SolidBrush(SidebarGlassTint)) g.FillRectangle(left, 0, 0, split, height);
                if (split < width)
                    using (Brush right = new SolidBrush(ContentGlassTint)) g.FillRectangle(right, split, 0, width - split, height);
                if (!Dark && split > 0 && split < width)
                    using (Pen hairline = new Pen(Color.FromArgb(28, 15, 23, 42))) g.DrawLine(hairline, split - 1, 0, split - 1, height);
            }
            else
            {
                using (Brush right = new SolidBrush(ContentTintFor(window))) g.FillRectangle(right, full);
            }
        }
        internal static void DrawText(Control control, Graphics g, string text, Font font, Rectangle bounds, Color color, TextFormatFlags flags)
        {
            if (String.IsNullOrEmpty(text)) return;
            if (!IsGlass(control))
            {
                TextRenderer.DrawText(g, text, font, bounds, color, flags);
                return;
            }
            PixelOffsetMode previousOffset = g.PixelOffsetMode;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            try
            {
                using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
                using (Brush brush = new SolidBrush(color))
                {
                    fmt.Alignment = (flags & TextFormatFlags.HorizontalCenter) != 0 ? StringAlignment.Center :
                        (flags & TextFormatFlags.Right) != 0 ? StringAlignment.Far : StringAlignment.Near;
                    fmt.LineAlignment = (flags & TextFormatFlags.VerticalCenter) != 0 ? StringAlignment.Center : StringAlignment.Near;
                    fmt.Trimming = (flags & TextFormatFlags.EndEllipsis) != 0 ? StringTrimming.EllipsisCharacter : StringTrimming.None;
                    fmt.FormatFlags = (flags & TextFormatFlags.SingleLine) != 0 ? StringFormatFlags.NoWrap : 0;
                    g.DrawString(text, font, brush, bounds, fmt);
                }
            }
            finally { g.PixelOffsetMode = previousOffset; }
        }
        internal static void Present(Form form)
        {
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Show();
            // STARTUPINFO SW_HIDE can hide the first WinForms Show even though Visible is true.
            ShowWindow(form.Handle, 9);
            form.BringToFront(); form.Activate();
        }
        internal static void PaintCardGlassBackground(Graphics g, Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            ClearGlass(g, rect);
            using (Brush content = new SolidBrush(ContentGlassTint)) g.FillRectangle(content, rect);
            using (Brush card = new SolidBrush(CardGlassColor(Surface))) g.FillRectangle(card, rect);
        }
        internal static bool ApplyWindowFrame(Form form, out bool systemCorners)
        {
            systemCorners = false;
            if (form == null || !form.IsHandleCreated) return false;
            try
            {
                int dark = Dark ? 1 : 0, corner = 2;
                DwmSetWindowAttribute(form.Handle, 20, ref dark, 4);
                DwmSetWindowAttribute(form.Handle, 19, ref dark, 4);
                systemCorners = DwmSetWindowAttribute(form.Handle, 33, ref corner, 4) == 0;
                if (systemCorners)
                {
                    int borderColor = Dark ? 0x004E4A46 : 0x00C4BCB4;
                    DwmSetWindowAttribute(form.Handle, 34, ref borderColor, 4);
                }
            }
            catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
            return systemCorners && UiBackdrop.Allowed();
        }
        private static void Frame(Form form)
        {
            if (!form.IsHandleCreated) return;
            bool systemCorners;
            bool glass = ApplyWindowFrame(form, out systemCorners);
            UiWindow window = form as UiWindow;
            if (window != null)
            {
                window.UseLocalCorners(!systemCorners);
                window.ApplyGlass(glass);
            }
        }
        internal static void RefreshGlass(Form form)
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
            UiWindow window = form as UiWindow;
            if (window != null && window.GlassEnabled) SetAcrylic(window.Handle, true);
            RefreshTree(form);
        }
        private static void RefreshTree(Control root)
        {
            root.Invalidate(true);
            foreach (Control child in root.Controls) RefreshTree(child);
        }
        internal static void ClipRoundedWindow(Form form, int radius)
        {
            using (GraphicsPath shape = Round(new RectangleF(0, 0, form.Width, form.Height), radius))
                form.Region = new Region(shape);
        }
        internal static void Hook(Form form)
        {
            EventHandler apply = delegate { if (!form.IsDisposed) { Frame(form); Apply(form); } };
            Changed += apply;
            form.HandleCreated += delegate { Frame(form); Apply(form); };
            form.Disposed += delegate { Changed -= apply; };
            Apply(form);
        }
        internal static void Apply(Control root)
        {
            bool glass = IsGlass(root);
            root.ForeColor = TextColor;
            if (root is Form) root.BackColor = glass ? Color.Black : Background;
            else if (root is Label)
            {
                ((Label)root).UseCompatibleTextRendering = glass;
                root.BackColor = glass ? Color.Transparent : (IsVersionText(root) ? Sidebar : root.Parent == null ? Background : root.Parent.BackColor);
            }
            else if (root.Name == "sidebar" || root.Name == "version-label") root.BackColor = Sidebar;
            else if (root is UiCard) root.BackColor = ((UiCard)root).SurfaceColor;
            else if (root is UiComboBox) root.BackColor = Input;
            else if (root is TextBox) root.BackColor = Surface;
            else if (root is UiButton || root is UiChoice || root is UiCheckBox || root is UiPillSlider)
            {
                UiCard card = FindCardParent(root);
                root.BackColor = card != null ? card.SurfaceColor : Surface;
            }
            else root.BackColor = root.Parent == null ? Background : root.Parent.BackColor;
            if (root.Name == "page-caption" && root.FindForm() is QuotaSettingsForm)
                root.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : SettingsCaptionInk;
            else if (root.Name == "page-caption" || root.Name == "theme-help" || root.Name == "global-level-help" || root.Name == "global-level-error" || root.Name == "min-visible-accounts")
                root.ForeColor = glass ? GlassMuted : Muted;
            if (root.Name == "global-level-pending")
                root.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText :
                    Dark ? Color.FromArgb(255, 210, 86) : Color.FromArgb(126, 83, 0);
            if (root.Name == "account-number") root.ForeColor = AccountColor(root.Tag as string);
            if (root.Name == "account-status-warning" || root.Name == "notify-sound-error") root.ForeColor = WarningText;
            if (IsVersionText(root)) root.ForeColor = Dark ? Color.FromArgb(142, 146, 149) : Color.FromArgb(92, 102, 108);
            if (root.Name == "quota-error" || root.Name == "display-error" || root.Name == "feedback-status" || root.Name == "feedback-notice")
                root.ForeColor = Object.Equals(root.Tag, true) ? WarningText : (glass ? GlassMuted : Muted);
            if (root.Name == "theme-error" || root.Name == "language-error" || root.Name == "auto-start-error" || root.Name == "auto-update-error")
                root.ForeColor = WarningText;
            if (root.Name == "update-status")
                root.ForeColor = root.Tag is bool && (bool)root.Tag ? UpdateBlue : (glass ? GlassMuted : Muted);
            if (root.Name == "beta-membership")
                root.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Accent;
            if (root.Name == "account-refresh-status" && root.Tag is AccountRefreshPhase)
            {
                switch ((AccountRefreshPhase)root.Tag)
                {
                    case AccountRefreshPhase.Refreshing: root.ForeColor = UpdateBlue; break;
                    case AccountRefreshPhase.Succeeded: root.ForeColor = Accent; break;
                    case AccountRefreshPhase.PartiallyFailed: root.ForeColor = PartialRefreshText; break;
                    case AccountRefreshPhase.Failed: root.ForeColor = WarningText; break;
                }
                if (SystemInformation.HighContrast) root.ForeColor = SystemColors.WindowText;
            }
            if (root.Name == "reset-credits-line")
                root.ForeColor = root.Tag is bool && (bool)root.Tag ? WarningText : Accent;
            foreach (Control child in root.Controls) Apply(child);
            if (root.IsHandleCreated && root is ScrollableControl)
            {
                try { SetWindowTheme(root.Handle,Dark ? "DarkMode_Explorer" : "Explorer",null); } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
            }
            root.Invalidate();
        }
        internal static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
        }
        internal static GraphicsPath SmoothRound(RectangleF r, float radius)
        {
            GraphicsPath p=new GraphicsPath();
            float rr=Math.Max(1,Math.Min(radius,Math.Min(r.Width,r.Height)/2f));
            float k=.5522848f; float c=rr*k;
            p.StartFigure();
            p.AddLine(r.Left+rr,r.Top,r.Right-rr,r.Top);
            p.AddBezier(r.Right-rr,r.Top,r.Right-rr+c,r.Top,r.Right,r.Top+rr-c,r.Right,r.Top+rr);
            p.AddLine(r.Right,r.Top+rr,r.Right,r.Bottom-rr);
            p.AddBezier(r.Right,r.Bottom-rr,r.Right,r.Bottom-rr+c,r.Right-rr+c,r.Bottom,r.Right-rr,r.Bottom);
            p.AddLine(r.Right-rr,r.Bottom,r.Left+rr,r.Bottom);
            p.AddBezier(r.Left+rr,r.Bottom,r.Left+rr-c,r.Bottom,r.Left,r.Bottom-rr+c,r.Left,r.Bottom-rr);
            p.AddLine(r.Left,r.Bottom-rr,r.Left,r.Top+rr);
            p.AddBezier(r.Left,r.Top+rr,r.Left,r.Top+rr-c,r.Left+rr-c,r.Top,r.Left+rr,r.Top);
            p.CloseFigure(); return p;
        }
        internal static GraphicsPath RoundCorners(RectangleF r, float topLeft, float topRight, float bottomRight, float bottomLeft)
        {
            GraphicsPath p = new GraphicsPath();
            float max = Math.Max(1f, Math.Min(r.Width, r.Height) / 2f);
            float a = Math.Min(max, Math.Max(0f, topLeft)), b = Math.Min(max, Math.Max(0f, topRight));
            float c = Math.Min(max, Math.Max(0f, bottomRight)), d = Math.Min(max, Math.Max(0f, bottomLeft));
            float x0 = r.Left, y0 = r.Top, x1 = r.Right, y1 = r.Bottom;
            if (a > 0) p.AddArc(x0, y0, a * 2, a * 2, 180, 90);
            if (b > 0) { p.AddLine(x0 + a, y0, x1 - b, y0); p.AddArc(x1 - b * 2, y0, b * 2, b * 2, 270, 90); }
            else p.AddLine(x0 + a, y0, x1, y0);
            if (c > 0) { p.AddLine(x1, y0 + b, x1, y1 - c); p.AddArc(x1 - c * 2, y1 - c * 2, c * 2, c * 2, 0, 90); }
            else p.AddLine(x1, y0 + b, x1, y1);
            if (d > 0) { p.AddLine(x1 - c, y1, x0 + d, y1); p.AddArc(x0, y1 - d * 2, d * 2, d * 2, 90, 90); }
            else p.AddLine(x1 - c, y1, x0, y1);
            p.CloseFigure();
            return p;
        }
        internal static Color QuotaInk(double remaining)
        {
            if (remaining < 0) return Dark ? Color.FromArgb(196, 204, 216) : Color.FromArgb(104, 116, 128);
            if (remaining <= 0) return Dark ? Color.FromArgb(255, 84, 94) : Color.FromArgb(148, 18, 30);
            if (remaining <= 25) return Dark ? Color.FromArgb(255, 110, 110) : Color.FromArgb(178, 44, 60);
            if (remaining < 75) return Dark ? Color.FromArgb(248, 196, 64) : Color.FromArgb(146, 98, 8);
            return Dark ? Color.FromArgb(72, 222, 142) : Color.FromArgb(18, 118, 80);
        }
        internal static void Card(Graphics g, Rectangle r, Color fill, Color border, bool gammaCorrect = true)
        {
            if(r.Width<4||r.Height<4)return;
            g.SmoothingMode=SmoothingMode.AntiAlias; g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            g.CompositingQuality=gammaCorrect ? CompositingQuality.GammaCorrected : CompositingQuality.Default;
            RectangleF outer=new RectangleF(r.X+.5f,r.Y+.5f,r.Width-1,r.Height-1);
            using(GraphicsPath path=SmoothRound(outer,CardRadius))
            using(Brush surface=new SolidBrush(fill))
            using(Pen edge=new Pen(border,1f))
            {
                // One path, one antialias pass. The centered 1px stroke naturally creates the smaller inner radius.
                g.FillPath(surface,path); g.DrawPath(edge,path);
            }
        }

        internal static void Fill(Graphics g, Rectangle r, Color fill, Color? border)
        {
            PaintRoundedSurface(g, r, fill, fill, border);
        }
        internal static Color Blend(Color background, Color foreground, int alpha)
        {
            return Color.FromArgb((background.R*(255-alpha)+foreground.R*alpha)/255,(background.G*(255-alpha)+foreground.G*alpha)/255,(background.B*(255-alpha)+foreground.B*alpha)/255);
        }
        internal static void Material(Graphics g, Rectangle rect, Color background, bool accent, bool danger, bool hover, bool pressed, bool enabled, bool selected = false, Color? selectionColor = null)
        {
            if (rect.Width < 2 || rect.Height < 2) return;
            Color tint = Dark ? Color.White : Color.Black;
            Color top = Blend(background, tint, Dark ? 38 : 18);
            Color bottom = Blend(background, tint, Dark ? 16 : 7);
            Color edge = Border;
            if (accent || danger)
            {
                Color color = danger ? Color.FromArgb(143, 50, 66) : Accent;
                top = Blend(color, Color.White, Dark ? 35 : 18);
                bottom = Blend(color, Color.Black, Dark ? 12 : 24);
                top = Blend(background, top, 240);
                bottom = Blend(background, bottom, 228);
                edge = danger && selected ? SelectedDangerBorder : Blend(background, color, 195);
            }
            if (selected && !danger)
            {
                Color color = selectionColor ?? Accent;
                top = Blend(background, color, Dark ? 61 : 42);
                bottom = Blend(background, color, Dark ? 33 : 22);
                edge = color;
            }
            if (enabled && (hover || pressed))
            {
                Color overlay = pressed ? Color.Black : tint;
                top = Blend(top, overlay, pressed ? 28 : 16);
                bottom = Blend(bottom, overlay, pressed ? 25 : 10);
            }
            if (!enabled)
            {
                top = Blend(background, top, 140);
                bottom = Blend(background, bottom, 140);
                edge = Blend(background, edge, 140);
            }

            PaintRoundedSurface(g, rect, top, bottom, edge);
        }

        internal static void PaintGlassSurface(Graphics g, RectangleF rect, Color top, Color bottom, Color? border, float radius = Radius)
        {
            if (rect.Width < 2 || rect.Height < 2) return;
            RectangleF outer = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
            float r = Math.Min(radius, Math.Min(outer.Width, outer.Height) / 2f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using (GraphicsPath path = SmoothRound(outer, r))
            {
                using (LinearGradientBrush brush = new LinearGradientBrush(rect, top, bottom, 90f))
                    g.FillPath(brush, path);
                if (border.HasValue && border.Value.A > 0)
                    using (Pen edge = new Pen(border.Value, 1f))
                        g.DrawPath(edge, path);
            }
        }

        internal static void LightGlassMaterial(Graphics g, Rectangle rect, bool accent, bool danger, bool hover, bool pressed, bool enabled, bool selected = false, Color? selectionColor = null)
        {
            if (rect.Width < 2 || rect.Height < 2) return;
            if (accent || danger)
            {
                Color color = danger ? Color.FromArgb(143, 50, 66) : Accent;
                Color top = Blend(color, Color.White, hover ? 22 : 12);
                Color bottom = Blend(color, Color.Black, pressed ? 28 : 18);
                Color edge = danger && selected ? SelectedDangerBorder : Blend(color, Color.Black, 26);
                int fillAlpha = enabled ? 245 : 128;
                PaintGlassSurface(g, rect, Color.FromArgb(fillAlpha, top), Color.FromArgb(fillAlpha, bottom),
                    Color.FromArgb(fillAlpha, edge));
                return;
            }
            if (selected)
            {
                Color sel = selectionColor ?? Accent;
                Color top = Color.FromArgb(hover ? 132 : 112, Blend(Color.White, sel, 78));
                Color bottom = Color.FromArgb(hover ? 108 : 88, Blend(Color.White, sel, 112));
                PaintGlassSurface(g, rect, top, bottom, Color.FromArgb(185, sel));
                return;
            }
            if (!enabled)
            {
                PaintGlassSurface(g, rect, Color.FromArgb(42, 232, 238, 244), Color.FromArgb(26, 210, 218, 226), Color.FromArgb(56, 72, 84, 96));
                return;
            }
            if (pressed)
            {
                PaintGlassSurface(g, rect, Color.FromArgb(88, 178, 194, 206), Color.FromArgb(104, 160, 178, 192), Color.FromArgb(135, 24, 38, 52));
                return;
            }
            if (hover)
            {
                PaintGlassSurface(g, rect, Color.FromArgb(96, 222, 236, 231), Color.FromArgb(74, 190, 212, 205),
                    Color.FromArgb(148, 12, 84, 64));
                return;
            }
            PaintGlassSurface(g, rect, Color.FromArgb(66, 240, 245, 249), Color.FromArgb(38, 210, 220, 230),
                Color.FromArgb(92, 42, 54, 68));
        }

        private static void PaintRoundedSurface(Graphics graphics, Rectangle rect, Color top, Color bottom, Color? border)
        {
            int width = rect.Width, height = rect.Height;
            if (width < 2 || height < 2) return;
            int radius = Math.Min(Radius, Math.Min(width, height) / 2);
            var pixels = new int[width * height];
            bool outlineOnly = top.A == 0 && bottom.A == 0;
            for (int y = 0; y < height; y++)
            {
                Color fill = outlineOnly ? Color.Transparent : Blend(top, bottom, (y * 255 + (height - 1) / 2) / (height - 1));
                Color edge = border ?? fill;
                int row = y * width, edgeY = Math.Min(y, height - 1 - y);
                int center = edgeY == 0 ? edge.ToArgb() : outlineOnly ? 0 : fill.ToArgb();
                for (int x = radius; x < width - radius; x++) pixels[row + x] = center;
                for (int x = 0; x < radius; x++)
                {
                    int color = x == 0 ? edge.ToArgb() : center;
                    if (edgeY < radius)
                    {
                        double dx = radius - x - .5, dy = radius - edgeY - .5;
                        double distance = Math.Sqrt(dx * dx + dy * dy);
                        int total = PixelCoverage(radius + .5 - distance);
                        int inside = x == 0 || edgeY == 0 ? 0 : PixelCoverage(radius - .5 - distance);
                        int rim = total - inside;
                        if (outlineOnly) inside = 0;
                        // Premultiplied pixels keep corner coverage independent of the parent color.
                        color = ((rim + inside) << 24)
                            | (((edge.R * rim + fill.R * inside + 127) / 255) << 16)
                            | (((edge.G * rim + fill.G * inside + 127) / 255) << 8)
                            | ((edge.B * rim + fill.B * inside + 127) / 255);
                    }
                    pixels[row + x] = pixels[row + width - 1 - x] = color;
                }
            }
            using (var surface = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                var data = surface.LockBits(new Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, surface.PixelFormat);
                try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
                finally { surface.UnlockBits(data); }
                graphics.DrawImageUnscaled(surface, rect.Location);
            }
        }

        private static int PixelCoverage(double distance)
        {
            return (int)Math.Round(Math.Max(0, Math.Min(1, distance)) * 255);
        }
        internal static void Focus(Graphics g, Rectangle rect)
        {
            rect.Inflate(-3,-3);
            if (rect.Width < 2 || rect.Height < 2) return;
            PaintRoundedSurface(g, rect, Color.Transparent, Color.Transparent, Muted);
        }
        internal static Color QuotaColor(double remaining)
    {
        Color healthy=Color.FromArgb(100,201,164);
        Color warning=Color.FromArgb(238,180,72);
        Color danger=Color.FromArgb(211,83,96);
        if(remaining>=75)return healthy;
        if(remaining>=60)return Lerp(healthy,warning,(float)((75-remaining)/15.0));
        if(remaining>=25)return warning;
        return Lerp(warning,danger,(float)((25-remaining)/25.0));
    }
    internal static Color Lerp(Color a, Color b, float amount)
    {
        amount=Math.Max(0,Math.Min(1,amount));
        return Color.FromArgb((int)(a.R+(b.R-a.R)*amount),(int)(a.G+(b.G-a.G)*amount),(int)(a.B+(b.B-a.B)*amount));
    }
    internal static void QuotaGradient(Graphics g, Rectangle rect, Color baseColor)
    {
        if(rect.Width<2||rect.Height<2)return;
        Color top=ControlPaint.Light(baseColor,.22f), middle=baseColor, bottom=ControlPaint.Dark(baseColor,.18f);
        RectangleF shapeRect=new RectangleF(rect.X+.5f,rect.Y+.5f,rect.Width-1,rect.Height-1);
        using(GraphicsPath shape=Round(shapeRect,Math.Min(Radius,rect.Height/2f)))
        using(LinearGradientBrush fill=new LinearGradientBrush(rect,top,bottom,90f))
        {
            ColorBlend blend=new ColorBlend(); blend.Colors=new Color[]{top,middle,bottom}; blend.Positions=new float[]{0,.48f,1}; fill.InterpolationColors=blend; g.SmoothingMode=SmoothingMode.AntiAlias; g.PixelOffsetMode=PixelOffsetMode.HighQuality; g.FillPath(fill,shape);
            using(Pen edge=new Pen(Color.FromArgb(105,255,255,255),1)) g.DrawLine(edge,rect.X+Radius,rect.Top+1,rect.Right-Radius,rect.Top+1);
            using(Pen border=new Pen(ControlPaint.Dark(baseColor,.22f),1)) g.DrawPath(border,shape);
        }
    }
    }

    internal sealed class UiMenuRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(UiTheme.Surface); }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(GraphicsPath p=UiTheme.Round(new RectangleF(.5f,.5f,e.ToolStrip.Width-1,e.ToolStrip.Height-1),UiTheme.Radius))
            using(Pen pen=new Pen(UiTheme.Border)) e.Graphics.DrawPath(pen,p);
        }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if(e.Item.Selected) UiTheme.Fill(e.Graphics,new Rectangle(4,1,e.Item.Width-8,e.Item.Height-2),UiTheme.Selection,null);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor=e.Item.Enabled ? UiTheme.TextColor : UiTheme.Muted; base.OnRenderItemText(e); }
    }
    internal class UiCard : GroupBox
    {
        private Font cachedBoldFont;
        private Font cachedBoldSource;
        internal UiCard() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); }
        internal string AccountSlot { get; set; }
        internal bool HasTextBox { get { foreach (Control c in Controls) if (c is TextBox) return true; return false; } }
        internal virtual Color SurfaceColor
        {
            get { return AccountSlot == null ? UiTheme.Surface : UiTheme.Blend(UiTheme.Surface, UiTheme.AccountColor(AccountSlot), UiTheme.Dark ? 16 : 12); }
        }
        protected virtual Color BorderColor
        {
            get
            {
                if (AccountSlot != null) return UiTheme.Blend(UiTheme.Border, UiTheme.AccountColor(AccountSlot), UiTheme.IsGlass(this) && !UiTheme.Dark ? 96 : 132);
                return UiTheme.IsGlass(this) && !UiTheme.Dark ? Color.FromArgb(145, 165, 178, 190) : UiTheme.Border;
            }
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (UiTheme.IsGlass(this))
            {
                UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
                Color fill = HasTextBox ? SurfaceColor : UiTheme.CardGlassColor(SurfaceColor);
                UiTheme.Card(e.Graphics, ClientRectangle, fill, BorderColor, false);
                return;
            }
            e.Graphics.Clear(Parent == null ? UiTheme.Background : Parent.BackColor);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (!UiTheme.IsGlass(this)) UiTheme.Card(e.Graphics,ClientRectangle,SurfaceColor,BorderColor);
            if (!String.IsNullOrEmpty(Text))
            {
                if (cachedBoldFont == null || !ReferenceEquals(cachedBoldSource, Font))
                {
                    if (cachedBoldFont != null) cachedBoldFont.Dispose();
                    cachedBoldSource = Font;
                    cachedBoldFont = new Font(Font, FontStyle.Bold);
                }
                float s = UiTheme.DpiScaleOf(this);
                int inset = UiTheme.S(14, s);
                UiTheme.DrawText(this, e.Graphics, Text, cachedBoldFont,
                    new Rectangle(inset, inset, Width - inset * 2, UiTheme.S(28, s)),
                    UiTheme.TextColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && cachedBoldFont != null) { cachedBoldFont.Dispose(); cachedBoldFont = null; cachedBoldSource = null; }
            base.Dispose(disposing);
        }
    }
    internal sealed class UiFlowPanel : FlowLayoutPanel
    {
        internal Func<Point> GetCustomScroll;
        internal Action<Point> SetCustomScroll;
        internal Action AfterCustomLayout;
        internal bool SuppressLayout;
        internal UiFlowPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        public new Point AutoScrollPosition
        {
            get { return GetCustomScroll != null ? GetCustomScroll() : base.AutoScrollPosition; }
            set { if (SetCustomScroll != null) SetCustomScroll(value); else base.AutoScrollPosition = value; }
        }
        protected override void OnLayout(LayoutEventArgs levent)
        {
            if (SuppressLayout) return;
            SuppressLayout = true;
            try
            {
                base.OnLayout(levent);
                if (AfterCustomLayout != null) AfterCustomLayout();
            }
            finally { SuppressLayout = false; }
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (UiTheme.IsGlass(this))
            {
                UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
                if (Name == "sidebar" && !UiTheme.Dark && Width > 0)
                    using (Pen hairline = new Pen(Color.FromArgb(28, 15, 23, 42))) e.Graphics.DrawLine(hairline, Width - 1, 0, Width - 1, Height);
            }
            else base.OnPaintBackground(e);
        }
        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            if (UiTheme.IsGlass(this)) Invalidate();
        }
    }
    internal sealed class UiScrollBar : Control
    {
        private int viewport = 1, total = 1, maxScroll;
        private double current, overscroll;
        private bool hover, dragging;
        private int dragStartY, dragTravel;
        private double dragStartScroll;
        internal event Action<double> Scrolled;
        internal event Action<int> WheelDelta;

        internal UiScrollBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            TabStop = false;
            AccessibleRole = AccessibleRole.ScrollBar;
        }

        internal void UpdateMetrics(int viewHeight, int totalHeight, double currentScroll, double bounceOffset, int maximum)
        {
            viewport = Math.Max(1, viewHeight);
            total = Math.Max(viewport, totalHeight);
            current = currentScroll;
            overscroll = bounceOffset;
            maxScroll = Math.Max(0, maximum);
            Invalidate();
        }

        private int BaseThumbHeight(int trackH)
        {
            float s = UiTheme.DpiScaleOf(this);
            int minH = UiTheme.S(26, s);
            double ratio = Math.Min(1.0, (double)viewport / total);
            return Math.Max(minH, (int)Math.Round(trackH * ratio));
        }

        internal Rectangle ThumbBounds()
        {
            float s = UiTheme.DpiScaleOf(this);
            int padY = UiTheme.S(2, s);
            int trackH = Math.Max(1, Height - padY * 2);
            int thumbH = BaseThumbHeight(trackH);
            int squeeze = Math.Min(Math.Max(0, thumbH - UiTheme.S(16, s)), (int)Math.Round(Math.Abs(overscroll) * 0.45));
            thumbH = Math.Max(UiTheme.S(16, s), thumbH - squeeze);
            int travel = Math.Max(0, trackH - thumbH);
            double frac = maxScroll <= 0 ? 0.0 : Math.Max(0.0, Math.Min(1.0, current / maxScroll));
            int y = padY + (int)Math.Round(travel * frac);
            if (overscroll < -0.5) y = padY;
            else if (overscroll > 0.5) y = padY + trackH - thumbH;
            int w = UiTheme.S(hover || dragging || Focused ? 8 : 6, s);
            int x = (Width - w) / 2;
            return new Rectangle(Math.Max(0, x), y, w, Math.Min(trackH, thumbH));
        }

        private void BeginDragAt(int y, bool captureMouse)
        {
            if (maxScroll <= 0) return;
            float s = UiTheme.DpiScaleOf(this);
            int padY = UiTheme.S(2, s);
            int trackH = Math.Max(1, Height - padY * 2);
            int baseThumbH = BaseThumbHeight(trackH);
            int travel = Math.Max(1, trackH - baseThumbH);
            Rectangle thumb = ThumbBounds();
            dragging = true;
            dragStartY = y;
            dragTravel = travel;
            if (captureMouse) Capture = true;
            if (y >= thumb.Top && y <= thumb.Bottom)
            {
                dragStartScroll = Math.Max(0.0, Math.Min((double)maxScroll, current));
                if (Math.Abs(overscroll) > 0.01 && Scrolled != null) Scrolled(dragStartScroll);
            }
            else
            {
                double frac = Math.Max(0.0, Math.Min(1.0, (double)(y - padY - baseThumbH / 2.0) / travel));
                double target = frac * maxScroll;
                dragStartScroll = target;
                if (Scrolled != null) Scrolled(target);
            }
            Invalidate();
        }

        private void MoveDragTo(int y)
        {
            if (!dragging || maxScroll <= 0) return;
            double target = Math.Max(0.0, Math.Min((double)maxScroll, dragStartScroll + ((double)(y - dragStartY) / Math.Max(1, dragTravel)) * maxScroll));
            if (Math.Abs(target - current) < 0.25 && Math.Abs(overscroll) <= 0.01) return;
            if (Scrolled != null) Scrolled(target);
        }

        private void EndDrag(bool releaseCapture)
        {
            if (!dragging) return;
            dragging = false;
            if (releaseCapture && Capture) Capture = false;
            Invalidate();
        }

        internal void SimulateDragStartForTest(int y) { BeginDragAt(y, false); }
        internal void SimulateDragMoveForTest(int y) { MoveDragTo(y); }
        internal void SimulateDragEndForTest() { EndDrag(false); }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            BeginDragAt(e.Y, true);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            MoveDragTo(e.Y);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            EndDrag(true);
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragging) EndDrag(false);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (WheelDelta != null) WheelDelta(e.Delta);
            base.OnMouseWheel(e);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (total <= viewport) return;
            Rectangle thumb = ThumbBounds();
            if (thumb.Width < 2 || thumb.Height < 4) return;
            bool active = dragging || Focused;
            Color track = UiTheme.Dark ? Color.FromArgb(54, 64, 61) : Color.FromArgb(224, 232, 229);
            Color fill = UiTheme.Dark ? Color.FromArgb(165, 184, 176) : Color.FromArgb(93, 115, 106);
            if (active || hover) fill = active ? UiTheme.Accent : UiTheme.TextColor;
            if (SystemInformation.HighContrast)
            {
                track = SystemColors.Window;
                fill = active ? SystemColors.Highlight : SystemColors.WindowText;
            }

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            int pad = UiTheme.S(2, UiTheme.DpiScaleOf(this));
            using (GraphicsPath rail = UiTheme.Round(new RectangleF(thumb.X, pad, thumb.Width, Height - 2 * pad), thumb.Width / 2f))
            using (Brush brush = new SolidBrush(track))
                e.Graphics.FillPath(brush, rail);
            using (GraphicsPath pill = UiTheme.Round(new RectangleF(thumb.X, thumb.Y, thumb.Width, thumb.Height), thumb.Width / 2f))
            using (Brush brush = new SolidBrush(fill))
                e.Graphics.FillPath(brush, pill);
        }
    }
    internal sealed class UiPanel : Panel
    {
        internal UiPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (UiTheme.IsGlass(this))
            {
                UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
                if (Name == "sidebar" && !UiTheme.Dark && Width > 0)
                    using (Pen hairline = new Pen(Color.FromArgb(28, 15, 23, 42))) e.Graphics.DrawLine(hairline, Width - 1, 0, Width - 1, Height);
            }
            else base.OnPaintBackground(e);
        }
        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            if (UiTheme.IsGlass(this)) Invalidate();
        }
    }
    internal sealed partial class UiLabel : Label
    {
        internal bool WrapText { get; set; }

        internal void NotifyTextChanged()
        {
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        }

        internal void EnableNameEditing()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            GotFocus += delegate { Invalidate(); };
            LostFocus += delegate { Invalidate(); };
        }

        internal UiLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (UiTheme.IsGlass(this)) UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
            else base.OnPaintBackground(e);
        }
        // 和标准 Label 一样把 Padding 算进文字区域，自绘时才不会忽略内边距。
        private Rectangle TextBounds()
        {
            if (Padding == Padding.Empty) return ClientRectangle;
            return new Rectangle(ClientRectangle.X + Padding.Left, ClientRectangle.Y + Padding.Top,
                Math.Max(1, ClientRectangle.Width - Padding.Horizontal), Math.Max(1, ClientRectangle.Height - Padding.Vertical));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (PaintAccountNameEditor(e)) return;
            if (TabStop && Focused && UiInput.Keyboard)
                ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle, ForeColor, BackColor);
            if (!UiTheme.IsGlass(this)) { base.OnPaint(e); return; }
            PixelOffsetMode previousOffset = e.Graphics.PixelOffsetMode;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Default;
            e.Graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Color color = Enabled ? ForeColor : UiTheme.Muted;
            try
            {
                using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
                using (Brush brush = new SolidBrush(color))
                {
                    fmt.HotkeyPrefix = UseMnemonic ? HotkeyPrefix.Show : HotkeyPrefix.None;
                    if (!AutoSize && !WrapText && Text.IndexOf('\n') < 0) fmt.FormatFlags |= StringFormatFlags.NoWrap;
                    if (AutoEllipsis) fmt.Trimming = StringTrimming.EllipsisCharacter;
                    if (TextAlign == ContentAlignment.MiddleLeft || TextAlign == ContentAlignment.MiddleCenter || TextAlign == ContentAlignment.MiddleRight)
                        fmt.LineAlignment = StringAlignment.Center;
                    else if (TextAlign == ContentAlignment.BottomLeft || TextAlign == ContentAlignment.BottomCenter || TextAlign == ContentAlignment.BottomRight)
                        fmt.LineAlignment = StringAlignment.Far;
                    if (TextAlign == ContentAlignment.TopCenter || TextAlign == ContentAlignment.MiddleCenter || TextAlign == ContentAlignment.BottomCenter)
                        fmt.Alignment = StringAlignment.Center;
                    else if (TextAlign == ContentAlignment.TopRight || TextAlign == ContentAlignment.MiddleRight || TextAlign == ContentAlignment.BottomRight)
                        fmt.Alignment = StringAlignment.Far;
                    e.Graphics.DrawString(Text, Font, brush, TextBounds(), fmt);
                }
            }
            finally { e.Graphics.PixelOffsetMode = previousOffset; }
        }
    }
    internal class AlphaTextBox : TextBox
    {
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        private bool painting;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x000F && !painting && UiTheme.IsGlass(this))
            {
                painting = true;
                try
                {
                    base.WndProc(ref m);
                    int w = Math.Max(1, ClientSize.Width), h = Math.Max(1, ClientSize.Height);
                    using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics gb = Graphics.FromImage(bmp))
                        {
                            IntPtr hdc = gb.GetHdc();
                            try { SendMessage(Handle, 0x0318, hdc, new IntPtr(4)); }
                            finally { gb.ReleaseHdc(hdc); }
                        }
                        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                        try
                        {
                            int n = Math.Abs(bd.Stride) * h;
                            byte[] buf = new byte[n];
                            Marshal.Copy(bd.Scan0, buf, 0, n);
                            for (int i = 3; i < n; i += 4) buf[i] = 255;
                            Marshal.Copy(buf, 0, bd.Scan0, n);
                        }
                        finally { bmp.UnlockBits(bd); }
                        using (Graphics g = Graphics.FromHwnd(Handle)) g.DrawImageUnscaled(bmp, 0, 0);
                    }
                    return;
                }
                finally { painting = false; }
            }
            base.WndProc(ref m);
        }
    }
    internal sealed class UiButton : Button
    {
        internal bool BetaBadge;
        internal bool Accent, Danger;
        internal string IconKind;
        internal bool CenterIconGroup;
        private bool hover, pressed;
        internal UiButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hover=true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover=pressed=false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed=true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed=false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
            if (BetaBadge)
                UiTheme.Material(e.Graphics, ClientRectangle, BackColor, false, false, hover, pressed, Enabled, true, UiTheme.UpdateBlue);
            else if (UiTheme.IsGlass(this) && !UiTheme.Dark)
                UiTheme.LightGlassMaterial(e.Graphics, ClientRectangle, Accent, Danger, hover, pressed, Enabled);
            else
                UiTheme.Material(e.Graphics,ClientRectangle,BackColor,Accent,Danger,hover,pressed,Enabled);
            Color foreground = !Enabled ? UiTheme.Muted : Accent ? (UiTheme.Dark ? Color.FromArgb(14,33,42) : Color.White) : Danger ? Color.White : UiTheme.TextColor;
            if (BetaBadge && Enabled) foreground = UiTheme.TextColor;
            Rectangle textRect = ClientRectangle;
            if (!String.IsNullOrEmpty(IconKind))
            {
                Rectangle icon, label;
                ActionLayout(e.Graphics, out icon, out textRect, out label);
                UiSymbols.Action(e.Graphics, IconKind, icon, foreground);
                var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
                if (IconKind == "feedback") flags |= TextFormatFlags.NoPadding;
                if (BetaBadge)
                {
                    using (var f = new Font("Segoe UI", UiTheme.S(12,UiTheme.DpiScaleOf(this)), FontStyle.Bold, GraphicsUnit.Pixel))
                        UiTheme.DrawText(this,e.Graphics,"beta",f,label,UiTheme.UpdateBlue,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                }
                UiTheme.DrawText(this,e.Graphics,Text,Font,textRect,foreground,flags);
            }
            else UiTheme.DrawText(this,e.Graphics,Text,Font,textRect,foreground,TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if(Focused && ShowFocusCues && UiInput.Keyboard) UiTheme.Focus(e.Graphics,ClientRectangle);
        }
        // Center the icon and caption as one line, then center beta under the whole line.
        internal void ActionLayout(Graphics g, out Rectangle icon, out Rectangle caption, out Rectangle badge)
        {
            icon = badge = Rectangle.Empty;
            caption = ClientRectangle;
            if (String.IsNullOrEmpty(IconKind)) return;
            float s = UiTheme.DpiScaleOf(this);
            int iconSize = UiTheme.S(16, s), gap = UiTheme.S(6, s), pad = UiTheme.S(12, s);
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            int textWidth;
            // Match DrawText's renderer. The context-free GDI overload adds side bearings.
            if (IconKind == "feedback" && UiTheme.IsGlass(this))
            {
                using (var fmt = StringFormat.GenericTypographic)
                    textWidth = (int)Math.Round(g.MeasureString(Text, Font, PointF.Empty, fmt).Width);
            }
            else if (IconKind == "feedback")
                textWidth = TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags).Width;
            else textWidth = TextRenderer.MeasureText(Text, Font, Size.Empty, flags).Width;
            int groupWidth = iconSize + gap + textWidth;
            int iconLeft = CenterIconGroup ? Math.Max(pad, (Width - groupWidth) / 2) : pad;
            int rowHeight = Height, top = 0;
            if (BetaBadge)
            {
                int badgeHeight = UiTheme.S(14, s);
                rowHeight = Math.Max(iconSize, UiTheme.S(18, s));
                top = (Height - rowHeight - badgeHeight) / 2;
                badge = new Rectangle(0, top + rowHeight, Width, badgeHeight);
            }
            icon = new Rectangle(iconLeft, top + (rowHeight - iconSize) / 2, iconSize, iconSize);
            caption = new Rectangle(icon.Right + gap, top, Math.Max(1, Width - icon.Right - gap * 2), rowHeight);
        }
        internal Rectangle IconBounds()
        {
            Rectangle icon, caption, badge;
            using (Graphics g = CreateGraphics()) ActionLayout(g, out icon, out caption, out badge);
            return icon;
        }
        internal Rectangle TextBounds()
        {
            Rectangle icon, caption, badge;
            using (Graphics g = CreateGraphics()) ActionLayout(g, out icon, out caption, out badge);
            return caption;
        }
    }
    internal sealed class UiChoice : RadioButton
    {
        internal string AccountSlot { get; set; }
        internal bool Danger { get; set; }
        private bool hover, pressed;

        internal UiChoice()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, BackColor);
            if (UiTheme.IsGlass(this) && !UiTheme.Dark)
                UiTheme.LightGlassMaterial(e.Graphics, ClientRectangle, false, Danger, hover, pressed, Enabled, Checked, UiTheme.AccountColor(AccountSlot));
            else
                UiTheme.Material(e.Graphics, ClientRectangle, BackColor, false, Danger, hover, pressed, Enabled, Checked, UiTheme.AccountColor(AccountSlot));
            Rectangle text = ClientRectangle;
            text.Inflate(-8, 0);
            Color foreground = !Enabled ? UiTheme.Muted : Danger ? Color.White : UiTheme.TextColor;
            UiTheme.DrawText(this, e.Graphics, Text, Font, text, foreground,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (Focused && ShowFocusCues && UiInput.Keyboard) UiTheme.Focus(e.Graphics, ClientRectangle);
        }
    }

    internal sealed class UiNavigation : RadioButton
    {
        private bool hover;
        internal UiNavigation() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Cursor=Cursors.Hand; }
        protected override void OnMouseEnter(EventArgs e) { hover=true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover=false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
            bool lightGlass = UiTheme.IsGlass(this) && !UiTheme.Dark;
            if(Checked || hover)
            {
                if (lightGlass)
                {
                    if (Checked)
                        UiTheme.PaintGlassSurface(e.Graphics, ClientRectangle,
                            Color.FromArgb(hover ? 136 : 114, 198, 229, 215),
                            Color.FromArgb(hover ? 112 : 90, 174, 214, 196),
                            Color.FromArgb(105, 12, 84, 64));
                    else
                        UiTheme.PaintGlassSurface(e.Graphics, ClientRectangle,
                            Color.FromArgb(28, 15, 23, 42), Color.FromArgb(42, 15, 23, 42),
                            Color.FromArgb(52, 15, 23, 42));
                }
                else
                {
                    Color pill = Checked ? UiTheme.Selection : UiTheme.Input;
                    if (UiTheme.IsGlass(this)) pill = Color.FromArgb(Checked ? 215 : 175, pill);
                    UiTheme.Fill(e.Graphics,ClientRectangle,pill,null);
                }
            }
            Color iconColor = Checked ? UiTheme.Accent : (lightGlass ? Color.FromArgb(24, 32, 42) : UiTheme.Muted);
            float s = UiTheme.DpiScaleOf(this);
            int iconLeft = UiTheme.S(9, s), iconSize = UiTheme.S(16, s), textLeft = UiTheme.S(30, s);
            UiSymbols.Navigation(e.Graphics,Name,new Rectangle(iconLeft,(Height-iconSize)/2,iconSize,iconSize),iconColor);
            UiTheme.DrawText(this,e.Graphics,Text,Font,new Rectangle(textLeft,0,Width-textLeft-UiTheme.S(6, s),Height),Checked ? UiTheme.Accent : UiTheme.TextColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            if(Focused && ShowFocusCues && UiInput.Keyboard) UiTheme.Focus(e.Graphics,ClientRectangle);
        }
    }
    internal sealed class UiCheckBox : CheckBox
    {
        private readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer();
        private float position,from,to;private DateTime start;
        internal bool AlertSwitch;
        internal UiCheckBox()
        {
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
            timer.Interval=15;timer.Tick+=delegate {float t=Math.Min(1,(float)(DateTime.UtcNow-start).TotalMilliseconds/180);position=from+(to-from)*(1-(float)Math.Pow(1-t,3));Invalidate();if(t>=1)timer.Stop();};
        }
        public override Size GetPreferredSize(Size proposedSize){Size sz=TextRenderer.MeasureText(Text,Font); float s=UiTheme.DpiScaleOf(this); return new Size(sz.Width+UiTheme.S(54,s),Math.Max(UiTheme.S(29,s),sz.Height+UiTheme.S(7,s)));}
        protected override void OnCheckedChanged(EventArgs e)
        {
            from=position;to=Checked?1:0;start=DateTime.UtcNow;if(IsHandleCreated)timer.Start();else position=to;base.OnCheckedChanged(e);Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float s = UiTheme.DpiScaleOf(this);
            int tw = UiTheme.S(36, s), th = UiTheme.S(20, s), pad = UiTheme.S(3, s), ks = UiTheme.S(14, s), textLeft = UiTheme.S(48, s);
            // The track starts on the control's left edge so every switch lines up with the
            // card content guide (dropdowns, sliders, headings) instead of sitting 3 DIP in.
            Rectangle track = new Rectangle(0, (Height - th) / 2, tw, th);
            Color accent = UiTheme.AccountColor(Tag as string);
            Color offTop, offBottom, offEdge, onTop, onBottom, onEdge;
            if (UiTheme.Dark)
            {
                Color off = UiTheme.Blend(BackColor, Color.White, Enabled ? 47 : 25);
                offTop = ControlPaint.Light(off, .10f);
                offBottom = off;
                offEdge = Color.FromArgb(Enabled ? 190 : 120, UiTheme.Border);
                Color on = UiTheme.Blend(BackColor, accent, Enabled ? 210 : 105);
                onTop = ControlPaint.Light(on, .10f);
                onBottom = on;
                onEdge = Color.FromArgb(Enabled ? 160 : 88, UiTheme.Blend(on, Color.Black, 38));
            }
            else
            {
                offTop = Color.FromArgb(Enabled ? 128 : 78, 178, 190, 200);
                offBottom = Color.FromArgb(Enabled ? 152 : 90, 148, 162, 176);
                offEdge = Color.FromArgb(Enabled ? 115 : 64, 42, 54, 68);
                onTop = Color.FromArgb(Enabled ? 242 : 136, UiTheme.Blend(accent, Color.White, 16));
                onBottom = Color.FromArgb(Enabled ? 242 : 136, UiTheme.Blend(accent, Color.Black, 16));
                onEdge = Color.FromArgb(Enabled ? 210 : 112, UiTheme.Blend(accent, Color.Black, 28));
            }
            if (AlertSwitch && !Enabled)
            {
                // Keep the saved thumb position, but reserve accent colour for enabled switches.
                onTop = offTop; onBottom = offBottom; onEdge = offEdge;
            }
            UiTheme.PaintGlassSurface(e.Graphics, track, BlendArgb(offTop, onTop, position),
                BlendArgb(offBottom, onBottom, position), BlendArgb(offEdge, onEdge, position), th / 2f);
            Rectangle knob = new Rectangle(track.Left + pad + (int)Math.Round(position * Math.Max(1, tw - ks - pad * 2)), track.Top + pad, ks, ks);
            using (Brush shadow = new SolidBrush(Color.FromArgb(Enabled ? 60 : 30, 0, 0, 0)))
                e.Graphics.FillEllipse(shadow, knob.X, knob.Y + 1, knob.Width, knob.Height);
            Color knobBottom = UiTheme.Dark ? Color.FromArgb(219, 224, 229) : Color.FromArgb(236, 240, 244);
            using (LinearGradientBrush brush = new LinearGradientBrush(knob, Color.White, knobBottom, 90))
                e.Graphics.FillEllipse(brush, knob);
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
            if (Parent != null && Parent.Name == "display-account") flags |= TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            UiTheme.DrawText(this, e.Graphics, Text, Font, new Rectangle(textLeft, 0, Width - textLeft, Height),
                Enabled ? UiTheme.TextColor : UiTheme.Muted, flags);
            if (Focused && UiInput.Keyboard)
            {
                int left = AlertSwitch ? textLeft - UiTheme.S(9, s) : 0;
                UiTheme.Focus(e.Graphics, new Rectangle(left, 0, Width - left, Height));
            }
        }
        private static Color BlendArgb(Color a, Color b, float t)
        {
            int k = (int)Math.Round(Math.Max(0f, Math.Min(1f, t)) * 255f);
            return Color.FromArgb((a.A * (255 - k) + b.A * k) / 255, (a.R * (255 - k) + b.R * k) / 255,
                (a.G * (255 - k) + b.G * k) / 255, (a.B * (255 - k) + b.B * k) / 255);
        }
        protected override void Dispose(bool disposing){if(disposing)timer.Dispose();base.Dispose(disposing);}
    }
    internal sealed class UiPillSlider : Control
    {
        // Distances in DIPs. A slightly wider exit band keeps a captured tick stable.
        private const double SnapDistance = 5.5, BreakawayDistance = 7.5;
        private readonly int[] stops;
        private readonly string[] labels;
        private double position;
        private float grabOffset;
        private int value, lastPointerX;
        private bool hover, dragging, snapped;
        internal event EventHandler ValueChanged, DragCompleted;

        internal UiPillSlider(int[] stops, string[] labels)
        {
            this.stops = stops;
            this.labels = labels;
            AccessibleRole = AccessibleRole.Slider;
            TabStop = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        internal int Value
        {
            get { return value; }
            set
            {
                int next = Math.Max(0, Math.Min(100, value));
                if (!dragging) position = next;
                Invalidate();
                if (next == this.value) return;
                this.value = next;
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                if (IsHandleCreated && !IsDisposed) AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            }
        }
        internal bool IsDragging { get { return dragging; } }

        private int D(int pixels) { return UiTheme.S(pixels, UiTheme.DpiScaleOf(this)); }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled)
            {
                Focus();
                float distance = e.X - ValueX(position);
                bool onThumb = Math.Abs(distance) <= D(9) && Math.Abs(e.Y - D(18)) <= D(13);
                grabOffset = onThumb ? distance : 0;
                lastPointerX = e.X;
                dragging = true;
                Capture = true;
                // Re-grabbing the thumb preserves precise values, including 49% and 51%.
                if (!onThumb) MoveThumb(e.X, true);
                Invalidate();
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) MoveThumb(e.X);
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && dragging)
            {
                MoveThumb(e.X);
                FinishDrag();
            }
            base.OnMouseUp(e);
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && dragging) FinishDrag();
            base.OnMouseCaptureChanged(e);
        }

        private int ClosestStop(double target)
        {
            int closest = stops[0];
            foreach (int stop in stops)
                if (Math.Abs(stop - target) < Math.Abs(closest - target)) closest = stop;
            return closest;
        }
        private void MoveThumb(int pointerX, bool trackPress = false)
        {
            if (!trackPress && pointerX == lastPointerX) return;
            lastPointerX = pointerX;
            float start = ValueX(0), span = ValueX(100) - start;
            double target = Math.Max(0, Math.Min(100, (pointerX - grabOffset - start) * 100.0 / span));
            int stop = ClosestStop(target);
            double distance = Math.Abs(target - stop);
            double dip = distance * span / (100 * UiTheme.DpiScaleOf(this));

            // Approach a mark to engage it. Starting on a mark and dragging away stays 1:1.
            // A large move can skip marks entirely, or land directly on a different one.
            if (snapped && position == stop && dip <= BreakawayDistance) return;
            snapped = dip <= SnapDistance && (trackPress || distance < Math.Abs(position - stop));
            position = snapped ? stop : target;
            Value = (int)Math.Round(position);
        }
        private void FinishDrag()
        {
            // Commit exactly the percentage already displayed. No second snap on mouse-up.
            dragging = snapped = false;
            position = value;
            Capture = false;
            Invalidate();
            if (DragCompleted != null) DragCompleted(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End: return true;
                default: return base.IsInputKey(keyData);
            }
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!Enabled) return;
            switch (e.KeyCode)
            {
                case Keys.Left: case Keys.Down: Value--; break;
                case Keys.Right: case Keys.Up: Value++; break;
                case Keys.PageDown: Value -= 10; break;
                case Keys.PageUp: Value += 10; break;
                case Keys.Home: Value = 0; break;
                case Keys.End: Value = 100; break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            base.OnKeyDown(e);
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new SliderAccessible(this); }
        private sealed class SliderAccessible : ControlAccessibleObject
        {
            private readonly UiPillSlider slider;
            internal SliderAccessible(UiPillSlider slider) : base(slider) { this.slider = slider; }
            public override string Value
            {
                get { return slider.Value + "%"; }
                set
                {
                    int number;
                    if (slider.Enabled && value != null && Int32.TryParse(value.Trim().TrimEnd('%'), out number))
                        slider.Value = number;
                }
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) dragging = false;
            base.Dispose(disposing);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, BackColor);
        }

        internal Rectangle ChannelBounds()
        {
            int inset = D(11);
            // 轨道和滑钮整体比控件顶边低 2 DIP，才和左侧「提醒音量」文字的中线对齐。
            return new Rectangle(inset, D(15), Math.Max(1, Width - inset * 2), D(6));
        }
        internal float ValueX(double value)
        {
            Rectangle rail = ChannelBounds();
            int halfThumb = D(5);
            return rail.Left + halfThumb + (float)(Math.Max(1, rail.Width - halfThumb * 2) * value / 100);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            float scale = UiTheme.DpiScaleOf(this);
            Rectangle rail = ChannelBounds();
            int center = D(18);
            int thumbWidth = UiTheme.S(10, scale), thumbHeight = UiTheme.S(18, scale);
            float x = ValueX(position);
            RectangleF thumb = new RectangleF(x - thumbWidth / 2f, center - thumbHeight / 2f, thumbWidth, thumbHeight);
            if (SystemInformation.HighContrast)
            {
                Color state = Enabled ? SystemColors.Highlight : SystemColors.GrayText;
                PaintRail(e.Graphics, rail, x, SystemColors.Window, SystemColors.Window, SystemColors.WindowText,
                    state, state);
                UiTheme.PaintGlassSurface(e.Graphics, thumb, state, state, SystemColors.WindowText, UiTheme.S(4, scale));
            }
            else
            {
                bool dark = UiTheme.Dark;
                Color accent = Enabled ? UiTheme.Accent : Color.FromArgb(128, 128, 128);
                Color railTop = Tint(dark ? 158 : 112, dark ? Color.FromArgb(20, 25, 27) : Color.FromArgb(105, 124, 119));
                Color railBottom = Tint(dark ? 86 : 51, dark ? Color.FromArgb(106, 118, 116) : Color.FromArgb(159, 180, 172));
                Color railEdge = Tint(dark ? 60 : 64, dark ? Color.White : Color.FromArgb(71, 99, 89));
                PaintRail(e.Graphics, rail, x, railTop, railBottom, railEdge,
                    Tint(219, UiTheme.Blend(accent, Color.White, dark ? 81 : 86)),
                    Tint(179, UiTheme.Blend(accent, Color.Black, dark ? 52 : 22)));

                int radius = UiTheme.S(4, scale);
                RectangleF shadow = thumb;
                shadow.Offset(0, UiTheme.S(1, scale));
                UiTheme.PaintGlassSurface(e.Graphics, shadow, Tint(74, Color.Black), Tint(24, Color.Black), null, radius);
                int light = snapped ? 82 : hover || dragging ? 38 : 25;
                Color front = UiTheme.Blend(dark ? Color.FromArgb(131, 171, 158) : Color.FromArgb(238, 249, 245), Color.White, light);
                Color baseColor = dark ? Color.FromArgb(39, 75, 64) : Color.FromArgb(144, 193, 174);
                if (!Enabled)
                {
                    int upperGray = dark ? 143 : 192, lowerGray = dark ? 74 : 133;
                    front = Color.FromArgb(upperGray, upperGray, upperGray);
                    baseColor = Color.FromArgb(lowerGray, lowerGray, lowerGray);
                }
                UiTheme.PaintGlassSurface(e.Graphics, thumb, Tint(231, front), Tint(204, baseColor),
                    Tint(235, UiTheme.Blend(accent, Color.White, dark ? 54 : 36)), radius);
                RectangleF shine = RectangleF.Inflate(thumb, -UiTheme.S(2, scale), -UiTheme.S(2, scale));
                shine.Height = UiTheme.S(7, scale);
                UiTheme.PaintGlassSurface(e.Graphics, shine, Tint(147, Color.White), Tint(0, Color.White), null, UiTheme.S(2, scale));
            }
            PaintScale(e.Graphics);
            if (Focused && ShowFocusCues && UiInput.Keyboard) UiTheme.Focus(e.Graphics, ClientRectangle);
        }

        private Color Tint(int opacity, Color color) { return Color.FromArgb(Enabled ? opacity : opacity * 55 / 100, color); }

        private void PaintRail(Graphics graphics, RectangleF bounds, float thumbX,
            Color top, Color bottom, Color edge, Color filledTop, Color filledBottom)
        {
            UiTheme.PaintGlassSurface(graphics, bounds, top, bottom, edge, bounds.Height / 2);
            if (position <= 0) return;
            float width = position >= 100 ? bounds.Width : thumbX - bounds.Left;
            if (width < 2) return;
            bounds.Width = width;
            UiTheme.PaintGlassSurface(graphics, bounds, filledTop, filledBottom, null, bounds.Height / 2);
        }
        internal Rectangle ScaleCaptionBounds(int index)
        {
            int x = (int)Math.Round(ValueX(stops[index]));
            int width;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                width = TextRenderer.MeasureText(g, labels[index], Font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + 2;
            return new Rectangle(x - width / 2, D(34), width, Height - D(34));
        }
        private void PaintScale(Graphics graphics)
        {
            Color normal = SystemInformation.HighContrast ? SystemColors.WindowText : UiTheme.IsGlass(this) ? UiTheme.GlassMuted : UiTheme.Muted;
            Color active = SystemInformation.HighContrast ? SystemColors.Highlight : UiTheme.Accent;
            if (!Enabled)
                normal = SystemInformation.HighContrast ? SystemColors.GrayText :
                    UiTheme.IsGlass(this) ? Color.FromArgb(145, normal) : UiTheme.Blend(BackColor, normal, 145);
            int top = D(29), bottom = D(32);
            for (int i = 0; i < labels.Length; i++)
            {
                float x = ValueX(stops[i]);
                bool selected = Enabled && Value == stops[i];
                Color ink = selected ? active : normal;
                bool caught = snapped && selected;
                using (var pen = new Pen(Color.FromArgb(selected ? 225 : 146, ink), caught ? D(2) : 1))
                    graphics.DrawLine(pen, x, caught ? top - D(2) : top, x, bottom);
                UiTheme.DrawText(this, graphics, labels[i], Font, ScaleCaptionBounds(i), ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
        }
    }

    internal sealed class QuotaMeter : Control
    {
        private WindowInfo quota;
        private System.Windows.Forms.Timer refillTimer;
        private BarState bar;
        internal object BarKey { get; private set; }
        internal BarState Bar { get { return bar; } }

        // A value copy survives disposal of the old control. Only the bar is interpolated,
        // never the percentage, accessibility text, reset time or underlying reading.
        internal struct BarState
        {
            internal WindowInfo Reading;
            internal QuotaRefill Motion;
            internal System.Diagnostics.Stopwatch Clock;
            internal double Value
            {
                get { return Motion != null ? Motion.ValueAt(Clock.ElapsedMilliseconds) :
                    Reading == null ? 0 : QuotaWindow.Remaining(Reading.used); }
            }
        }

        internal void UpdateBar(object key, Dictionary<object, BarState> previous, bool stale)
        {
            BarState before = new BarState();
            if (key != null && previous != null) previous.TryGetValue(key, out before);
            // An expired window can wait for confirmation before the next poll. An unchanged
            // cached value may carry its verified baseline, but cannot introduce a new one.
            BarKey = stale && (before.Reading == null || before.Reading.used != quota.used) ? null : key;
            bar = new BarState { Reading = quota };
            if (before.Reading != null && !stale && !superseded)
            {
                if (QuotaRefill.CanPlay(before.Reading, quota) && QuotaRefill.Enabled)
                {
                    bar.Motion = new QuotaRefill(before.Value, QuotaWindow.Remaining(quota.used));
                    bar.Clock = new System.Diagnostics.Stopwatch();
                }
                else if (before.Motion != null && before.Motion.Target == QuotaWindow.Remaining(quota.used) &&
                    before.Clock.ElapsedMilliseconds < before.Motion.Duration && QuotaRefill.Enabled)
                {
                    bar.Motion = before.Motion;
                    bar.Clock = before.Clock;
                }
            }
            if (bar.Motion == null) StopRefill();
            else if (Visible) StartRefill();
        }

        private void StartRefill()
        {
            bar.Clock.Start();
            if (refillTimer == null)
            {
                refillTimer = new System.Windows.Forms.Timer { Interval = 15 };
                refillTimer.Tick += StepRefill;
            }
            refillTimer.Start();
        }

        internal void StopRefill()
        {
            bar.Motion = null;
            bar.Clock = null;
            if (refillTimer == null) return;
            refillTimer.Dispose();
            refillTimer = null;
            if (!Disposing && IsHandleCreated) Invalidate(BarBounds(UiTheme.DpiScaleOf(this)));
        }

        private Rectangle BarBounds(float scale)
        {
            return new Rectangle(0, UiTheme.S(29, scale), Width, Math.Max(4, UiTheme.S(5, scale)));
        }

        private void PaintBar(Graphics g, Rectangle track, float scale, int remaining)
        {
            UiTheme.QuotaGradient(g, track, UiTheme.Input);
            if (quota == null) return;
            double fill = bar.Motion == null ? remaining : bar.Value;
            int width = (int)Math.Round(track.Width * fill / 100.0);
            if (width <= 1) return;
            Color color = historical ? UiTheme.Muted : superseded ?
                (UiTheme.Dark ? Color.FromArgb(102, 110, 122) : Color.FromArgb(158, 168, 178)) : UiTheme.QuotaColor(fill);
            UiTheme.QuotaGradient(g, new Rectangle(track.X, track.Y, width, track.Height), color);

            // A soft glint follows the advancing edge, inside the original rounded track.
            if (bar.Motion == null) return;
            int length = Math.Min(width - track.Height, UiTheme.S(16, scale));
            double progress = bar.Motion.ProgressAt(bar.Clock.ElapsedMilliseconds);
            int alpha = (int)(65 * Math.Min(1, progress * 10) * (1 - progress));
            if (length < 3 || alpha == 0) return;
            var front = new Rectangle(track.X + width - track.Height / 2 - length, track.Y + 1, length, track.Height - 2);
            using (var light = new LinearGradientBrush(front, Color.FromArgb(0, Color.White), Color.FromArgb(alpha, Color.White), 0f))
                g.FillEllipse(light, front);
        }

        private void StepRefill(object sender, EventArgs e)
        {
            if (bar.Motion == null || bar.Clock.ElapsedMilliseconds >= bar.Motion.Duration || !Visible || !QuotaRefill.Enabled)
                StopRefill();
            else Invalidate(BarBounds(UiTheme.DpiScaleOf(this)));
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            // A rebuild creates handles while the content panel is still hidden. Arm on
            // its first visible frame and cancel only a timer that actually started.
            if (Visible && bar.Motion != null) StartRefill();
            else if (!Visible && refillTimer != null) StopRefill();
            base.OnVisibleChanged(e);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            StopRefill();
            base.OnHandleDestroyed(e);
        }

        private string title, reset, resetClock, staleMarker, lastRead;
        private bool superseded, historical;
        private QuotaActivity activity;
        internal bool HasSecondDetailLine { get { return HeightForWidth(Width) > UiTheme.S(60, UiTheme.DpiScaleOf(this)); } }
        private Font largeFont, activityFont;
        private FontFamily largeFontFamily;
        internal static bool Valid(WindowInfo w) { return w!=null && !Double.IsNaN(w.used) && !Double.IsInfinity(w.used) && w.used>=0 && w.used<=100 && w.windowMins>0 && !Double.IsInfinity(w.windowMins); }
        // 设置页空间够用，倒计时后面补一条具体日期时间，免得机主要自己算到哪天几点。
        internal static string ResetClock(double unixSec)
        {
            if (Double.IsNaN(unixSec) || Double.IsInfinity(unixSec) || unixSec <= 0 || unixSec > 253402300799) return "";
            DateTime at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unixSec).ToLocalTime();
            string clock = at.ToString("HH:mm");
            if (at.Year != DateTime.Now.Year) return L.F("（{0}年{1}月{2}日 {3}）", at.Year, at.Month, at.Day, clock);
            return L.F("（{0}月{1}日 {2}）", at.Month, at.Day, clock);
        }
        internal string ResetClockForTest { get { return resetClock; } }
        internal QuotaMeter(WindowInfo quota, string title, bool superseded = false)
        {
            float s=UiTheme.SystemDpiScale();
            Name="quota-meter"; Size=new Size(UiTheme.S(280,s),UiTheme.S(60,s)); Margin=new Padding(0);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
            AccessibleRole = AccessibleRole.Graphic;
            UpdateQuota(quota, title, superseded);
        }

        internal void UpdateQuota(WindowInfo window, string label, bool superseded = false, QuotaActivity recent = null,
            bool stale = false, string staleStatus = null, string staleTime = null, bool keepColor = false)
        {
            if (!Valid(window)) window = null;
            bool nextHistorical = stale && !keepColor;
            bool nextSuperseded = window != null && superseded;
            string nextMarker = stale && window != null ? staleStatus ?? L.T("上次额度") : null;
            // The last successful read and the window's reset are separate timestamps.
            string nextReset = window == null ? L.T("暂无") : TrayContext.MultiTooltipCountdown(window.resetsAt);
            string nextClock = window == null ? "" : ResetClock(window.resetsAt);
            string nextText = label + (nextMarker == null ? "" : " · " + nextMarker) +
                " · " + (window == null ? L.T("暂无") : TrayContext.QuotaRemainingText(window.used));
            if (Text == nextText && title == label && staleMarker == nextMarker && reset == nextReset && resetClock == nextClock &&
                this.superseded == nextSuperseded && historical == nextHistorical && activity == recent && lastRead == staleTime &&
                (quota == null ? window == null : window != null && quota.used == window.used && quota.windowMins == window.windowMins)) return;
            quota = window == null ? null : new WindowInfo { used = window.used, windowMins = window.windowMins, resetsAt = window.resetsAt };
            title = label; reset = nextReset; resetClock = nextClock; this.superseded = nextSuperseded;
            staleMarker = nextMarker;
            lastRead = staleTime;
            historical = nextHistorical;
            activity = recent;
            Text = nextText;
            AccessibleName = Text + (String.IsNullOrEmpty(reset) || quota == null ? "" : " · " + reset) +
                (String.IsNullOrEmpty(resetClock) ? "" : " · " + resetClock) +
                (String.IsNullOrEmpty(lastRead) ? "" : " · " + lastRead);
            AccessibleDescription = recent == null ? null : QuotaActivityVisual.Describe(recent);
            Invalidate();
        }

        private const TextFormatFlags DetailFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        private int DetailWidth(Graphics graphics, string value)
        {
            if (String.IsNullOrEmpty(value)) return 0;
            int width = TextRenderer.MeasureText(graphics, value, Font, Size.Empty, DetailFlags).Width;
            if (UiTheme.IsGlass(this))
                using (var format = new StringFormat(StringFormat.GenericTypographic))
                    width = Math.Max(width, (int)Math.Ceiling(graphics.MeasureString(value, Font, PointF.Empty, format).Width));
            return width + UiTheme.S(2, UiTheme.DpiScaleOf(this));
        }

        private bool SplitResetDetails(int width, int resetWidth, int clockWidth)
        {
            return resetWidth > 0 && clockWidth > 0 && resetWidth + clockWidth + UiTheme.S(8, UiTheme.DpiScaleOf(this)) > width;
        }

        internal int HeightForWidth(int width)
        {
            float scale = UiTheme.DpiScaleOf(this);
            int lines = 1 + (activity == null ? 0 : 1);
            if (!String.IsNullOrEmpty(resetClock) && !String.IsNullOrEmpty(reset))
                using (Graphics graphics = CreateGraphics())
                    if (SplitResetDetails(width, DetailWidth(graphics, reset), DetailWidth(graphics, resetClock))) lines++;
            return UiTheme.S(60 + (lines - 1) * 21, scale);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, Parent == null ? UiTheme.Surface : Parent.BackColor);
            float s=UiTheme.DpiScaleOf(this);
            int remaining=quota==null ? 0 : QuotaWindow.Remaining(quota.used);
            Rectangle track = BarBounds(s);
            if (track.Contains(e.ClipRectangle))
            {
                PaintBar(e.Graphics, track, s, remaining);
                return;
            }
            Color mutedInk = superseded ? (UiTheme.Dark ? Color.FromArgb(128, 136, 148) : Color.FromArgb(106, 114, 124)) : (UiTheme.IsGlass(this) ? UiTheme.GlassMuted : UiTheme.Muted);
            int amountWidth = Math.Min(UiTheme.S(String.IsNullOrEmpty(staleMarker) ? 68 : 60, s), Width / 3);
            Rectangle titleRow = new Rectangle(0, 0, Width - amountWidth, UiTheme.S(26, s));
            if (!String.IsNullOrEmpty(staleMarker))
            {
                int gap = UiTheme.S(6, s);
                int markerWidth = Math.Min(DetailWidth(e.Graphics, staleMarker), titleRow.Width / 2);
                Rectangle marker = new Rectangle(titleRow.Right - markerWidth, 0, markerWidth, titleRow.Height);
                UiTheme.DrawText(this, e.Graphics, staleMarker, Font, marker, UiTheme.TextColor,
                    DetailFlags | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                titleRow.Width = Math.Max(1, marker.Left - gap);
            }
            UiTheme.DrawText(this, e.Graphics, title, Font, titleRow, mutedInk,
                DetailFlags | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            string amount = quota == null ? "—" : QuotaWindow.RoundsToZeroRemaining(quota.used) ? "<1%" : remaining + "%";
            if (largeFont == null || !Equals(largeFontFamily, Font.FontFamily))
            {
                if (largeFont != null) largeFont.Dispose();
                largeFontFamily = Font.FontFamily;
                largeFont = new Font(largeFontFamily, 15f, FontStyle.Bold);
            }
            Rectangle amountRect = new Rectangle(Width - amountWidth, 0, amountWidth, UiTheme.S(26, s));
            Color amountColor = superseded || historical ? mutedInk : (quota != null && QuotaWindow.IsExhausted(quota.used) ? UiTheme.QuotaInk(0) : UiTheme.TextColor);
            UiTheme.DrawText(this, e.Graphics, amount, largeFont, amountRect, amountColor, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            if (superseded && quota != null)
            {
                float textWidth;
                if (UiTheme.IsGlass(this))
                    using (var fmt = new StringFormat(StringFormat.GenericTypographic))
                        textWidth = e.Graphics.MeasureString(amount, largeFont, PointF.Empty, fmt).Width;
                else
                    textWidth = TextRenderer.MeasureText(e.Graphics, amount, largeFont, amountRect.Size, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
                float strikeY = (float)Math.Round(amountRect.Top + amountRect.Height * 0.50f) + 0.5f;
                Color strikeColor = UiTheme.Dark ? Color.FromArgb(215, 144, 152, 164) : Color.FromArgb(210, 92, 100, 110);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var strikePen = new Pen(strikeColor, Math.Max(1.8f, 2f * s)))
                    e.Graphics.DrawLine(strikePen, Math.Max(amountRect.Left, amountRect.Right - textWidth - UiTheme.S(2, s)),
                        strikeY, amountRect.Right, strikeY);
            }
            PaintBar(e.Graphics, track, s, remaining);
            Rectangle resetRow = new Rectangle(0, UiTheme.S(37, s), Width, UiTheme.S(20, s));
            int clockWidth = DetailWidth(e.Graphics, resetClock);
            bool split = SplitResetDetails(Width, DetailWidth(e.Graphics, reset), clockWidth);
            int clockLeft = String.IsNullOrEmpty(reset) ? 0 : Math.Max(0, Width - clockWidth);
            if (!split && clockWidth > 0) resetRow.Width = Math.Max(1, clockLeft - UiTheme.S(8, s));
            TextFormatFlags resetFlags = DetailFlags | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
            UiTheme.DrawText(this, e.Graphics, reset, Font, resetRow, mutedInk, resetFlags);
            if (clockWidth > 0)
            {
                Rectangle clockRow = split ? new Rectangle(0, UiTheme.S(58, s), Width, resetRow.Height) :
                    new Rectangle(clockLeft, resetRow.Top, Width - clockLeft, resetRow.Height);
                UiTheme.DrawText(this, e.Graphics, resetClock, Font, clockRow, mutedInk, resetFlags);
            }
            if (activity != null)
            {
                if (activityFont == null) activityFont = QuotaActivityVisual.CreateDetailFont(Font);
                Func<int, int> scale = delegate(int value) { return UiTheme.S(value, s); };
                var rateRow = new Rectangle(0, scale(split ? 79 : 58), Width, scale(20));
                int iconLeft = rateRow.Right - scale(QuotaActivityVisual.GlyphWidth);
                QuotaActivityVisual.DrawBars(e.Graphics, iconLeft, rateRow.Top + rateRow.Height / 2, scale, activity.Bars);
                rateRow.Width = Math.Max(1, iconLeft - scale(7));
                UiTheme.DrawText(this, e.Graphics, AccessibleDescription, activityFont, rateRow, QuotaActivityVisual.AccountDetailInk(mutedInk),
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }
        protected override void OnFontChanged(EventArgs e)
        {
            if (activityFont != null) { activityFont.Dispose(); activityFont = null; }
            base.OnFontChanged(e);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) StopRefill();
            if (disposing && largeFont != null) { largeFont.Dispose(); largeFont = null; largeFontFamily = null; }
            if (disposing && activityFont != null) { activityFont.Dispose(); activityFont = null; }
            base.Dispose(disposing);
        }
    }

    internal sealed class DailyPaceBar : Control
    {
        internal const string PeriodHint = "每 24 小时一段。按 7 天恢复时间划分，额度提前重置后从记录到的重置时刻重算。";
        internal const string PeriodEndHint = "本段结束于 {0}（本地时间）。";
        private DailyPaceProgress progress;
        private string titleText = "", valueText = "";
        private Font rowFont, boldFont;
        private FontFamily cachedFamily;
        private Rectangle lastTrackBounds;

        internal DailyPaceBar()
        {
            float s = UiTheme.SystemDpiScale();
            Name = "daily-pace-bar";
            Size = new Size(UiTheme.S(260, s), UiTheme.S(38, s));
            Margin = Padding.Empty;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AccessibleRole = AccessibleRole.Graphic;
        }

        internal bool Available { get { return progress != null && progress.Available; } }
        internal int RemainingForTest { get { return Available ? progress.RemainingPercent : -1; } }
        internal Rectangle TrackBoundsForTest()
        {
            if (!lastTrackBounds.IsEmpty) return lastTrackBounds;
            float s = UiTheme.DpiScaleOf(this);
            int th = Math.Max(4, UiTheme.S(5, s));
            return new Rectangle(0, UiTheme.S(29, s), Width, th);
        }

        internal void UpdateProgress(DailyPaceProgress next, string title)
        {
            string nextTitle = title ?? "";
            string nextValue = "";
            if (next != null && next.Available)
            {
                nextValue = next.RemainingPercent <= 0 ? "0%" : L.F("剩余 {0}%", next.RemainingPercent);
            }
            bool same = titleText == nextTitle && valueText == nextValue &&
                ((progress == null && next == null) ||
                 (progress != null && next != null && progress.Available == next.Available && progress.RemainingPercent == next.RemainingPercent));
            if (same) return;
            progress = next;
            titleText = nextTitle;
            valueText = nextValue;
            Text = String.IsNullOrEmpty(valueText) ? titleText : titleText + " · " + valueText;
            AccessibleName = Text;
            Invalidate();
        }

        private void EnsureFonts()
        {
            FontFamily fam = Font.FontFamily;
            if (rowFont != null && boldFont != null && Equals(cachedFamily, fam)) return;
            if (rowFont != null) rowFont.Dispose();
            if (boldFont != null) boldFont.Dispose();
            cachedFamily = fam;
            rowFont = new Font(fam, 9.2f, FontStyle.Regular);
            boldFont = new Font(fam, 9.2f, FontStyle.Bold);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, Parent == null ? UiTheme.Surface : Parent.BackColor);
            if (progress == null || !progress.Available) { lastTrackBounds = Rectangle.Empty; return; }
            float s = UiTheme.DpiScaleOf(this);
            EnsureFonts();

            int remain = Math.Max(0, Math.Min(100, progress.RemainingPercent));
            Color mutedInk = UiTheme.IsGlass(this) ? UiTheme.GlassMuted : UiTheme.Muted;
            Color valueInk = remain <= 0 ? UiTheme.QuotaInk(0) : UiTheme.TextColor;
            Font valFont = remain <= 0 ? boldFont : rowFont;
            int valW;
            using (var fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.FormatFlags |= StringFormatFlags.NoWrap;
                valW = Math.Min(Width / 2, (int)Math.Ceiling(e.Graphics.MeasureString(valueText, valFont, PointF.Empty, fmt).Width) + UiTheme.S(5, s));
            }
            int textHeight = UiTheme.S(26, s);
            UiTheme.DrawText(this, e.Graphics, titleText, rowFont, new Rectangle(0, 0, Math.Max(1, Width - valW - UiTheme.S(6, s)), textHeight),
                mutedInk, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            UiTheme.DrawText(this, e.Graphics, valueText, valFont, new Rectangle(Width - valW, 0, valW, textHeight),
                valueInk, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            int trackH = Math.Max(4, UiTheme.S(5, s));
            Rectangle track = new Rectangle(0, UiTheme.S(29, s), Width, trackH);
            lastTrackBounds = track;
            UiTheme.QuotaGradient(e.Graphics, track, UiTheme.Input);
            if (remain > 0)
            {
                int filled = (int)Math.Round(track.Width * remain / 100.0);
                if (filled > 1)
                    UiTheme.QuotaGradient(e.Graphics, new Rectangle(track.X, track.Y, filled, track.Height), UiTheme.QuotaColor(remain));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (rowFont != null) { rowFont.Dispose(); rowFont = null; }
                if (boldFont != null) { boldFont.Dispose(); boldFont = null; }
                cachedFamily = null;
            }
            base.Dispose(disposing);
        }
    }

    internal static class QuotaActivityVisual
    {
        internal const int GlyphWidth = 18;

        internal static Font CreateDetailFont(Font reference)
        {
            return new Font(reference.FontFamily, Math.Max(1f, reference.SizeInPoints - 1f), FontStyle.Regular);
        }

        internal static Color AccountDetailInk(Color adjacent)
        {
            return SystemInformation.HighContrast ? SystemColors.WindowText : UiTheme.Blend(adjacent, UiTheme.TextColor, 102);
        }

        internal static Color TipDetailInk(Color adjacent)
        {
            if (SystemInformation.HighContrast) return SystemColors.WindowText;
            Color surface = UiTheme.Dark ? Color.FromArgb(44, 46, 50) : Color.FromArgb(223, 226, 230);
            return UiTheme.Blend(surface, adjacent, 184);
        }

        internal static string Describe(QuotaActivity reading)
        {
            if (reading == null || reading.Elapsed <= TimeSpan.Zero) return L.T("等待额度对比");
            double seconds = reading.Elapsed.TotalSeconds;
            int delta = (int)Math.Round(reading.UsedPoints, MidpointRounding.AwayFromZero);
            bool unchanged = reading.UsedPoints <= 0;
            bool underOne = !unchanged && reading.UsedPoints < 1;
            if (seconds >= 86400)
            {
                int days = (int)Math.Round(reading.Elapsed.TotalDays, MidpointRounding.AwayFromZero);
                if (underOne) return DescribeUnderOne(L.Lang == "en" ? days + "d" : L.F("{0} 天", days));
                return unchanged ? L.F("近 {0} 天额度未变化", days) : L.F("近 {0} 天消耗 {1}%", days, delta);
            }
            string duration = seconds >= 3600 ? L.F("{0} 小时", (int)Math.Round(reading.Elapsed.TotalHours, MidpointRounding.AwayFromZero)) :
                seconds >= 60 ? L.F("{0} 分钟", (int)Math.Round(reading.Elapsed.TotalMinutes, MidpointRounding.AwayFromZero)) :
                L.F("{0} 秒", Math.Max(1, (int)Math.Round(seconds, MidpointRounding.AwayFromZero)));
            if (underOne) return DescribeUnderOne(duration);
            return unchanged ? L.F("近 {0} 额度未变化", duration) : L.F("近 {0}消耗 {1}%", duration, delta);
        }

        private static string DescribeUnderOne(string duration)
        {
            if (L.Lang == "en") return "Used less than 1% in " + duration;
            if (L.Lang == "ja") return "直近" + duration + "の消費は1%未満";
            return "近 " + duration + "消耗不足 1%";
        }

        internal static void DrawBars(Graphics g, int x, int centerY, Func<int, int> scale, int level)
        {
            Color inactive = UiTheme.Dark ? Color.FromArgb(112, 180, 192, 194) : Color.FromArgb(76, 65, 81, 83);
            Color lit = SystemInformation.HighContrast ? SystemColors.Highlight : LevelColor(level);
            int bottom = centerY + scale(6);
            using (var activeBrush = new SolidBrush(lit))
            using (var quietBrush = new SolidBrush(inactive))
                for (int i = 0; i < 3; i++)
                {
                    int h = scale(5 + 4 * i);
                    int left = i == 0 ? 0 : scale(7 * i);
                    g.FillRectangle(i < level ? activeBrush : quietBrush,
                        x + left, bottom - h, scale(7 * i + 4) - left, h);
                }
        }
        internal static Color LevelColor(int level)
        {
            return level >= 3 ? UiTheme.QuotaInk(0) : level == 2 ? UiTheme.QuotaInk(50) : UiTheme.QuotaInk(85);
        }
    }
}


namespace QuotaTrayApp
{
    internal sealed class UiInput : IMessageFilter
    {
        internal static bool Keyboard;
        private static bool installed;
        internal static void Install() { if(!installed) { Application.AddMessageFilter(new UiInput()); installed=true; } }
        public bool PreFilterMessage(ref Message m)
        {
            if(m.Msg==0x100 || m.Msg==0x104) Keyboard=true;
            if(m.Msg==0x201 || m.Msg==0x204) Keyboard=false;
            return false;
        }
    }
    internal static class UiSymbols
    {
        private static float S(float v, float scale) { return v * scale; }
        internal static void Action(Graphics g, string kind, Rectangle r, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float sc = r.Width / 16f;
            using (Pen p = new Pen(color, Math.Max(1.4f, 1.6f * sc)))
            {
                if (kind == "shortcut")
                {
                    g.DrawRectangle(p, r.X + S(1, sc), r.Y + S(2, sc), S(12, sc), S(9, sc));
                    g.DrawLine(p, r.X + S(4, sc), r.Y + S(14, sc), r.X + S(10, sc), r.Y + S(14, sc));
                    g.DrawLine(p, r.X + S(7, sc), r.Y + S(11, sc), r.X + S(7, sc), r.Y + S(14, sc));
                    g.DrawLine(p, r.X + S(10, sc), r.Y + S(3, sc), r.X + S(14, sc), r.Y + S(3, sc));
                    g.DrawLine(p, r.X + S(14, sc), r.Y + S(3, sc), r.X + S(14, sc), r.Y + S(7, sc));
                    g.DrawLine(p, r.X + S(14, sc), r.Y + S(3, sc), r.X + S(10, sc), r.Y + S(7, sc));
                }
                else if (kind == "feedback")
                {
                    p.LineJoin = LineJoin.Round;
                    float x = r.X, y = r.Y;
                    g.DrawPolygon(p, new[] {
                        new PointF(x + sc, y + 2*sc), new PointF(x + 15*sc, y + 2*sc),
                        new PointF(x + 15*sc, y + 11*sc), new PointF(x + 8*sc, y + 11*sc),
                        new PointF(x + 4*sc, y + 14*sc), new PointF(x + 4*sc, y + 11*sc),
                        new PointF(x + sc, y + 11*sc) });
                    g.DrawLine(p, x + 4*sc, y + 6.5f*sc, x + 12*sc, y + 6.5f*sc);
                }
                else if (kind == "codex")
                {
                    g.DrawRectangle(p, r.X + S(1, sc), r.Y + S(1, sc), S(13, sc), S(13, sc));
                    g.DrawLine(p, r.X + S(4, sc), r.Y + S(7, sc), r.X + S(6, sc), r.Y + S(9, sc));
                    g.DrawLine(p, r.X + S(6, sc), r.Y + S(9, sc), r.X + S(10, sc), r.Y + S(5, sc));
                }
                else
                {
                    g.DrawRectangle(p, r.X + S(5, sc), r.Y + S(1, sc), S(9, sc), S(13, sc));
                    g.DrawLine(p, r.X + S(1, sc), r.Y + S(8, sc), r.X + S(9, sc), r.Y + S(8, sc));
                    g.DrawLine(p, r.X + S(6, sc), r.Y + S(5, sc), r.X + S(9, sc), r.Y + S(8, sc));
                    g.DrawLine(p, r.X + S(6, sc), r.Y + S(11, sc), r.X + S(9, sc), r.Y + S(8, sc));
                }
            }
        }
        internal static void Navigation(Graphics g,string name,Rectangle r,Color color)
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float sc = r.Width / 16f;
            using(Pen p=new Pen(color, Math.Max(1.4f, 1.6f * sc)))
            {
                float x=r.X,y=r.Y,w=r.Width;
                if(name.Contains("accounts")) { g.DrawEllipse(p,x+S(4,sc),y+S(1,sc),S(8,sc),S(8,sc)); g.DrawArc(p,x+S(1,sc),y+S(9,sc),S(14,sc),S(9,sc),180,180); }
                else if(name.Contains("display")) { g.DrawRectangle(p,x+S(1,sc),y+S(2,sc),w-S(2,sc),S(10,sc)); g.DrawLine(p,x+S(8,sc),y+S(12,sc),x+S(8,sc),y+S(15,sc)); g.DrawLine(p,x+S(4,sc),y+S(15,sc),x+S(12,sc),y+S(15,sc)); }
                else if(name.Contains("notifications")) { g.DrawArc(p,x+S(4,sc),y+S(1,sc),S(8,sc),S(10,sc),180,180); g.DrawLine(p,x+S(4,sc),y+S(6,sc),x+S(2,sc),y+S(12,sc)); g.DrawLine(p,x+S(12,sc),y+S(6,sc),x+S(14,sc),y+S(12,sc)); g.DrawLine(p,x+S(2,sc),y+S(12,sc),x+S(14,sc),y+S(12,sc)); g.DrawArc(p,x+S(6,sc),y+S(12,sc),S(4,sc),S(4,sc),0,180); }
                else if(name.Contains("refresh")) { g.DrawArc(p,x+S(2,sc),y+S(2,sc),S(12,sc),S(12,sc),30,290); g.DrawLines(p,new PointF[] {new PointF(x+S(11,sc),y),new PointF(x+S(14,sc),y+S(4,sc)),new PointF(x+S(9,sc),y+S(4,sc))}); }
                else { g.DrawEllipse(p,x+S(3,sc),y+S(3,sc),S(10,sc),S(10,sc)); g.DrawEllipse(p,x+S(6,sc),y+S(6,sc),S(4,sc),S(4,sc)); for(int i=0;i<8;i++) { double a=i*Math.PI/4;g.DrawLine(p,x+S(8,sc)+(float)Math.Cos(a)*S(6,sc),y+S(8,sc)+(float)Math.Sin(a)*S(6,sc),x+S(8,sc)+(float)Math.Cos(a)*S(8,sc),y+S(8,sc)+(float)Math.Sin(a)*S(8,sc)); } }
            }
        }
    }
    internal class UiWindow : Form
    {
        internal const int CaptionHeight=42;
        internal readonly UiTitleBar TitleBar;
        internal string TitlePrimary, TitleSecondary;
        internal readonly float UiScale;
        internal int S(int px) { return UiTheme.S(px, UiScale); }
        internal int ScaledCaptionHeight { get { return S(CaptionHeight); } }

        internal bool CanResize = true;
        internal bool GlassEnabled { get; private set; }
        private bool localCorners;
        private UiCornerEdges cornerEdges;
        [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X,Y; }
        [StructLayout(LayoutKind.Sequential)] private struct MinMax { public PointNative Reserved,MaxSize,MaxPosition,MinTrack,MaxTrack; }
        [DllImport("user32.dll")] internal static extern bool ReleaseCapture();
        [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr hwnd,int msg,IntPtr w,IntPtr l);
        internal UiWindow()
        {
            UiScale = UiTheme.SystemDpiScale();
            FormBorderStyle=FormBorderStyle.None;
            UiInput.Install(); SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
            AutoScaleMode=AutoScaleMode.None;
            Padding=new Padding(0,ScaledCaptionHeight,0,0);
            try { Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { Icon=SystemIcons.Application; }
            TitleBar=new UiTitleBar(this); TitleBar.Name="window-title"; Controls.Add(TitleBar);
            SizeChanged+=delegate { TitleBar.SetBounds(0,0,ClientSize.Width,ScaledCaptionHeight); TitleBar.BringToFront(); };
            TextChanged+=delegate { TitleBar.Invalidate(); };
        }
        protected override CreateParams CreateParams { get { CreateParams p=base.CreateParams; p.Style |= 0x00040000; return p; } }
        protected override void OnShown(EventArgs e) { TitleBar.SetBounds(0,0,ClientSize.Width,ScaledCaptionHeight); TitleBar.BringToFront(); base.OnShown(e); }
        internal void ApplyGlass(bool enabled)
        {
            GlassEnabled = enabled;
            if (IsHandleCreated) UiTheme.SetAcrylic(Handle, enabled);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (GlassEnabled) UiTheme.PaintSplitGlass(this, e.Graphics, ClientSize.Width, ClientSize.Height);
            else base.OnPaintBackground(e);
        }
        internal void UseLocalCorners(bool enabled)
        {
            if (!enabled && !localCorners) return;
            localCorners = enabled;
            UpdateCornerRegion();
        }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (localCorners) UpdateCornerRegion();
        }
        private void UpdateCornerRegion()
        {
            if (localCorners && WindowState == FormWindowState.Normal && Width > 0 && Height > 0)
            {
                if (cornerEdges == null) cornerEdges = new UiCornerEdges(this);
                Region = UiCornerEdges.Interior(Size);
                PlaceCornerEdges();
            }
            else
            {
                DestroyCornerEdges();
                if (Region != null) Region = null;
            }
        }
        protected override void OnLocationChanged(EventArgs e)
        {
            base.OnLocationChanged(e);
            PlaceCornerEdges();
        }
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (localCorners && Visible) UpdateCornerRegion();
            else if (!Visible) DestroyCornerEdges();
        }
        protected override void OnHandleDestroyed(EventArgs e)
        {
            DestroyCornerEdges();
            base.OnHandleDestroyed(e);
        }
        private void DestroyCornerEdges()
        {
            if (cornerEdges == null) return;
            cornerEdges.Dispose();
            cornerEdges = null;
        }
        private void PlaceCornerEdges()
        {
            if (cornerEdges == null || !Visible || !IsHandleCreated || WindowState != FormWindowState.Normal) return;
            try { if (cornerEdges.Place()) return; }
            catch (System.ComponentModel.Win32Exception) { }
            DestroyCornerEdges();
            UiTheme.ClipRoundedWindow(this, UiTheme.WindowRadius);
        }
        protected override void WndProc(ref Message m)
        {
            if(m.Msg==0x83) { m.Result=IntPtr.Zero; return; }
            if(m.Msg==0x85) { m.Result=IntPtr.Zero; return; }
            if(m.Msg==0x86) { m.Result=new IntPtr(1); Invalidate(); return; }
            if(m.Msg==0x24)
            {
                base.WndProc(ref m); MinMax mm=(MinMax)Marshal.PtrToStructure(m.LParam,typeof(MinMax));
                Screen screen=Screen.FromHandle(Handle); Rectangle work=screen.WorkingArea;
                mm.MaxPosition.X=work.Left-screen.Bounds.Left; mm.MaxPosition.Y=work.Top-screen.Bounds.Top;
                mm.MaxSize.X=work.Width; mm.MaxSize.Y=work.Height; Marshal.StructureToPtr(mm,m.LParam,false); return;
            }
            base.WndProc(ref m);
            if(m.Msg==0x84 && WindowState==FormWindowState.Normal && CanResize)
            {
                int grip = S(6);
                long value=m.LParam.ToInt64(); Point point=PointToClient(new Point((short)(value & 0xffff),(short)((value>>16)&0xffff)));
                bool left=point.X<grip,right=point.X>=ClientSize.Width-grip,top=point.Y<grip,bottom=point.Y>=ClientSize.Height-grip;
                if(top) m.Result=new IntPtr(left?13:right?14:12); else if(bottom)m.Result=new IntPtr(left?16:right?17:15); else if(left)m.Result=new IntPtr(10); else if(right)m.Result=new IntPtr(11);
            }
        }
    }
    // The native form still owns its controls and the fully covered pixels. Small
    // click-through owned surfaces draw only the fractional pixels at each corner.
    internal sealed class UiCornerEdges : IDisposable
    {
        private const int Radius = UiTheme.WindowRadius;
        private static readonly byte[,] Coverage = BuildCoverage();
        private readonly UiWindow owner;
        private readonly NativeWindow[] windows = new NativeWindow[4];
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);

        internal UiCornerEdges(UiWindow owner) { this.owner = owner; }

        private static byte[,] BuildCoverage()
        {
            const int samples = 8;
            var coverage = new byte[Radius, Radius];
            for (int y = 0; y < Radius; y++)
            for (int x = 0; x < Radius; x++)
            {
                int count = 0;
                for (int sy = 0; sy < samples; sy++)
                for (int sx = 0; sx < samples; sx++)
                {
                    double dx = Radius - x - (sx + .5) / samples, dy = Radius - y - (sy + .5) / samples;
                    if (dx * dx + dy * dy <= Radius * Radius) count++;
                }
                coverage[x, y] = (byte)Math.Round(255.0 * count / (samples * samples));
            }
            return coverage;
        }

        private static byte Alpha(int index, int x, int y)
        {
            return Coverage[(index & 1) == 0 ? x : Radius - 1 - x, index < 2 ? y : Radius - 1 - y];
        }

        private static Point LocalPosition(int index, Size size)
        {
            return new Point((index & 1) == 0 ? 0 : size.Width - Radius, index < 2 ? 0 : size.Height - Radius);
        }

        internal static Region Interior(Size size)
        {
            var region = new Region(new Rectangle(Point.Empty, size));
            for (int index = 0; index < 4; index++)
            {
                Point spot = LocalPosition(index, size);
                for (int y = 0; y < Radius; y++)
                for (int x = 0; x < Radius; x++)
                    if (Alpha(index, x, y) != 255) region.Exclude(new Rectangle(spot.X + x, spot.Y + y, 1, 1));
            }
            return region;
        }

        internal bool Place()
        {
            Rectangle bounds = owner.Bounds;
            for (int i = 0; i < windows.Length; i++)
            {
                bool create = windows[i] == null;
                if (create)
                {
                    windows[i] = new NativeWindow();
                    windows[i].CreateHandle(new CreateParams { Parent = owner.Handle, Style = unchecked((int)0x80000000),
                        ExStyle = 0x00080000 | 0x08000000 | 0x80 | 0x20 }); // Layered, no activate, tool window, click-through.
                }
                Point spot = LocalPosition(i, bounds.Size);
                spot.Offset(bounds.Location);
                Color background = (i & 1) == 0 && owner.Controls["sidebar"] != null ? UiTheme.Sidebar : owner.BackColor;
                using (var bitmap = new Bitmap(Radius, Radius, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    for (int y = 0; y < Radius; y++)
                    for (int x = 0; x < Radius; x++)
                    {
                        byte alpha = Alpha(i, x, y);
                        if (alpha > 0 && alpha < 255) bitmap.SetPixel(x, y, Color.FromArgb(alpha, background));
                    }
                    if (!UiLayeredSurface.Present(windows[i].Handle, bitmap, spot, 255)) return false;
                }
                if (create) ShowWindow(windows[i].Handle, 4);
            }
            return true;
        }
        public void Dispose()
        {
            foreach (NativeWindow window in windows)
                if (window != null && window.Handle != IntPtr.Zero) window.DestroyHandle();
        }
    }
    internal sealed class UiTitleBar : Control
    {
        private readonly UiWindow window;
        private readonly UiCaption minimize,maximize,close;
        private Bitmap brandIcon;
        private int brandIconSize;
        private Font mainFont, subFont;
        private FontFamily cachedFamily;
        private bool cachedHasSecondary;
        internal UiTitleBar(UiWindow window)
        {
            this.window=window; TabStop=false; SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
            minimize=new UiCaption("minimize",delegate {window.WindowState=FormWindowState.Minimized;});
            maximize=new UiCaption("maximize",delegate {window.WindowState=window.WindowState==FormWindowState.Maximized?FormWindowState.Normal:FormWindowState.Maximized;});
            close=new UiCaption("close",delegate {window.Close();});
            Controls.Add(minimize);Controls.Add(maximize);Controls.Add(close);
            MouseDown+=delegate(object sender,MouseEventArgs e) { if(e.Button==MouseButtons.Left) {UiWindow.ReleaseCapture();UiWindow.SendMessage(window.Handle,0xA1,new IntPtr(2),IntPtr.Zero);} };
            DoubleClick+=delegate {if(window.MaximizeBox)window.WindowState=window.WindowState==FormWindowState.Maximized?FormWindowState.Normal:FormWindowState.Maximized;};
        }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e); if(close==null)return;
            int w = window.S(46);
            close.SetBounds(Width-w,0,w,Height);maximize.SetBounds(Width-w*2,0,w,Height);minimize.SetBounds(Width-w*3,0,w,Height);
            maximize.Visible=window.MaximizeBox; minimize.Visible=window.MinimizeBox;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintSplitGlass(window, e.Graphics, Width, Height);
            Control sidebar = window.Controls["sidebar"];
            if(window.Icon!=null)
            {
                int iconSize = window.S(18);
                if (brandIcon == null || brandIconSize != iconSize)
                {
                    if (brandIcon != null) brandIcon.Dispose();
                    brandIcon = TrayContext.RenderGauge(iconSize, 0, 0, true);
                    brandIconSize = iconSize;
                }
                e.Graphics.DrawImageUnscaled(brandIcon, window.S(15), (Height - iconSize) / 2);
            }
            string primary=String.IsNullOrEmpty(window.TitlePrimary)?window.Text:window.TitlePrimary;
            string secondary=window.TitleSecondary;
            bool hasSecondary = !String.IsNullOrEmpty(secondary);
            if (mainFont == null || !Equals(cachedFamily, window.Font.FontFamily) || cachedHasSecondary != hasSecondary)
            {
                if (mainFont != null) mainFont.Dispose();
                if (subFont != null) subFont.Dispose();
                cachedFamily = window.Font.FontFamily;
                cachedHasSecondary = hasSecondary;
                mainFont = new Font(cachedFamily, hasSecondary ? 9.3f : 10.5f, FontStyle.Bold);
                subFont = new Font(cachedFamily, 8.0f, FontStyle.Regular);
            }
            const TextFormatFlags measureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            const TextFormatFlags drawFlags = measureFlags | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            Size unconstrained = new Size(Int32.MaxValue, Int32.MaxValue);
            Size mainSize = TextRenderer.MeasureText(e.Graphics, primary, mainFont, unconstrained, measureFlags);
            Size subSize = hasSecondary ? TextRenderer.MeasureText(e.Graphics, secondary, subFont, unconstrained, measureFlags) : Size.Empty;
            Rectangle mainBounds, subBounds;
            int captionStart = minimize.Visible ? minimize.Left : maximize.Visible ? maximize.Left : close.Left;
            PlaceTitle(mainSize, subSize, Height, Math.Min(captionStart, sidebar == null ? Width : sidebar.Right) - window.S(12), out mainBounds, out subBounds, window.UiScale);
            UiTheme.DrawText(this, e.Graphics, primary, mainFont, mainBounds, UiTheme.TextColor, drawFlags);
            if (!subBounds.IsEmpty)
                UiTheme.DrawText(this, e.Graphics, secondary, subFont, subBounds, secondary == "beta" ? UiTheme.UpdateBlue :
                    UiTheme.IsGlass(this) ? UiTheme.GlassMuted : UiTheme.Muted, drawFlags);
        }

        internal static void PlaceTitle(Size primary, Size secondary, int height, int right, out Rectangle main, out Rectangle sub, float scale = 1f)
        {
            int left = UiTheme.S(42, scale), gap = UiTheme.S(8, scale);
            int width = Math.Max(1, right - left);
            sub = Rectangle.Empty;
            if (secondary.IsEmpty || primary.Width + gap + secondary.Width <= width)
            {
                main = new Rectangle(left, 0, Math.Min(primary.Width + 2, width), height);
                if (!secondary.IsEmpty) sub = new Rectangle(left + primary.Width + gap, 0, width - primary.Width - gap, height);
                return;
            }
            int padding = UiTheme.S(5, scale);
            int top = Math.Max(padding, (height - primary.Height - secondary.Height) / 2);
            int bottom = Math.Max(top, height - padding);
            main = new Rectangle(left, top, width, Math.Min(primary.Height, Math.Max(0, bottom - top - secondary.Height)));
            sub = new Rectangle(left, main.Bottom, width, Math.Min(secondary.Height, bottom - main.Bottom));
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (brandIcon != null) { brandIcon.Dispose(); brandIcon = null; }
                if (mainFont != null) { mainFont.Dispose(); mainFont = null; }
                if (subFont != null) { subFont.Dispose(); subFont = null; }
                cachedFamily = null;
            }
            base.Dispose(disposing);
        }
    }
    internal sealed class UiCaption : Control
    {
        private readonly string kind; private readonly Action action; private bool hover;
        internal UiCaption(string kind,Action action)
        {
            this.kind=kind;this.action=action;Name="caption-"+kind;AccessibleName=kind;AccessibleRole=AccessibleRole.PushButton;TabStop=false;
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
        }
        protected override void OnMouseEnter(EventArgs e){hover=true;Invalidate();base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hover=false;Invalidate();base.OnMouseLeave(e);}
        protected override void OnClick(EventArgs e){action();base.OnClick(e);}
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, UiTheme.Background);
            bool isClose = kind == "close";
            float s = UiTheme.DpiScaleOf(this);
            // Hover mask: an inset rounded rectangle that nests inside the window's
            // own corner instead of the old full-height square.
            int inset = UiTheme.S(3, s);
            RectangleF mask = new RectangleF(inset, inset, Math.Max(1, Width - inset * 2), Math.Max(1, Height - inset * 2));
            float radius = UiTheme.Radius;
            float topRight = isClose ? Math.Max(2f, UiTheme.WindowRadius - inset) : radius;
            if (hover)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color maskFill = isClose
                    ? Color.FromArgb(186, 46, 62)
                    : (UiTheme.IsGlass(this) && !UiTheme.Dark ? Color.FromArgb(34, 15, 23, 42) : UiTheme.Input);
                using (GraphicsPath path = UiTheme.RoundCorners(mask, radius, topRight, radius, radius))
                using (Brush fill = new SolidBrush(maskFill))
                    e.Graphics.FillPath(fill, path);
            }
            int x = Width / 2, y = Height / 2;
            int minArm = UiTheme.S(5, s), arm = UiTheme.S(4, s);
            using (Pen p = new Pen(hover && isClose ? Color.White : UiTheme.TextColor, 1))
            {
                if (kind == "minimize") e.Graphics.DrawLine(p, x - minArm, y, x + minArm, y);
                else if (kind == "maximize") e.Graphics.DrawRectangle(p, x - arm, y - arm, arm * 2, arm * 2);
                else { e.Graphics.DrawLine(p, x - arm, y - arm, x + arm, y + arm); e.Graphics.DrawLine(p, x + arm, y - arm, x - arm, y + arm); }
            }
        }
    }
    internal sealed class UiComboBox : Control
    {
        internal readonly List<object> Items=new List<object>();
        internal event EventHandler SelectedIndexChanged;
        private int selected=-1; private bool hover; private UiPopup popup;
        internal int SelectedIndex
        {
            get{return selected;}
            set {if(value<-1 || value>=Items.Count)throw new ArgumentOutOfRangeException("value");if(value==selected)return;selected=value;Text=value<0?"":Convert.ToString(Items[value]);AccessibleName=Text;Invalidate();if(SelectedIndexChanged!=null)SelectedIndexChanged(this,EventArgs.Empty);}
        }
        internal UiComboBox()
        {
            float s=UiTheme.SystemDpiScale();
            SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.Selectable|ControlStyles.ResizeRedraw,true);
            Size=new Size(UiTheme.S(184,s),UiTheme.S(33,s));Margin=new Padding(0,0,0,UiTheme.S(10,s));TabStop=true;AccessibleRole=AccessibleRole.ComboBox;Cursor=Cursors.Hand;
        }
        internal bool PopupOpen { get { return popup != null && !popup.IsDisposed; } }
        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            return key == Keys.Up || key == Keys.Down || key == Keys.Home || key == Keys.End ||
                (PopupOpen && (key == Keys.Escape || key == Keys.Enter)) || base.IsInputKey(keyData);
        }
        protected override void OnMouseEnter(EventArgs e){hover=true;Invalidate();base.OnMouseEnter(e);}
        protected override void OnMouseLeave(EventArgs e){hover=false;Invalidate();base.OnMouseLeave(e);}
        protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left){UiInput.Keyboard=false;Focus();Open();}}
        protected override void OnGotFocus(EventArgs e){Invalidate();base.OnGotFocus(e);}
        protected override void OnLostFocus(EventArgs e)
        {
            if (PopupOpen) popup.Close();
            Invalidate();
            base.OnLostFocus(e);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            UiInput.Keyboard=true;
            bool toggle = e.KeyCode == Keys.F4 || (e.Alt && e.KeyCode == Keys.Down);
            if (PopupOpen && !toggle && popup.HandleNavigation(e.KeyCode)) e.Handled = true;
            else if(e.KeyCode==Keys.Space||e.KeyCode==Keys.Enter||toggle){Open();e.Handled=true;}
            else if(Items.Count>0)
            {
                if(e.KeyCode==Keys.Down){SelectedIndex=Math.Min(Items.Count-1,selected+1);e.Handled=true;}
                else if(e.KeyCode==Keys.Up){SelectedIndex=Math.Max(0,selected-1);e.Handled=true;}
                else if(e.KeyCode==Keys.Home){SelectedIndex=0;e.Handled=true;}
                else if(e.KeyCode==Keys.End){SelectedIndex=Items.Count-1;e.Handled=true;}
            }
            base.OnKeyDown(e);
        }
        internal void Open()
        {
            if(!Enabled || Items.Count==0)return;
            if(PopupOpen){popup.Close();return;}
            string[] labels=Items.ConvertAll<string>(delegate(object x){return Convert.ToString(x);}).ToArray();
            popup=new UiPopup(labels,selected,false,Font,delegate(int i){SelectedIndex=i;});
            popup.Open(this, null, 0, false);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            UiTheme.PaintUnderlay(this, e.Graphics, ClientRectangle, Parent==null?UiTheme.Surface:Parent.BackColor);
            bool lightGlass = UiTheme.IsGlass(this) && !UiTheme.Dark;
            if (lightGlass)
                UiTheme.LightGlassMaterial(e.Graphics, ClientRectangle, false, false, hover, false, Enabled);
            else
                UiTheme.Material(e.Graphics,ClientRectangle,BackColor,false,false,hover,false,Enabled);
            float s = UiTheme.DpiScaleOf(this);
            UiTheme.DrawText(this,e.Graphics,Text,Font,new Rectangle(UiTheme.S(12,s),0,Width-UiTheme.S(42,s),Height),Enabled?UiTheme.TextColor:UiTheme.Muted,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis);
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            Color arrowColor = !Enabled ? UiTheme.Muted : (lightGlass ? UiTheme.TextColor : UiTheme.Muted);
            int ax = Width - UiTheme.S(18, s), ay = Height / 2, aw = UiTheme.S(5, s), ah = UiTheme.S(2, s), ab = UiTheme.S(3, s);
            using(Pen p=new Pen(arrowColor, lightGlass ? 1.4f : 1.2f))e.Graphics.DrawLines(p,new Point[] {new Point(ax-aw,ay-ah),new Point(ax,ay+ab),new Point(ax+aw,ay-ah)});
            if(Focused && UiInput.Keyboard)UiTheme.Focus(e.Graphics,ClientRectangle);
        }
        protected override void Dispose(bool disposing){if(disposing&&popup!=null)popup.Dispose();base.Dispose(disposing);}
    }
}


namespace QuotaTrayApp
{
    // The popup owns its DPI context and renders its layered bitmap at the monitor's actual pixel size.
    internal static class UiLayeredSurface
    {
        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, BitCount;
            public uint Compression, ImageSize;
            public int HorizontalResolution, VerticalResolution;
            public uint PaletteColors, ImportantColors;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct Blend { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr context, ref BitmapHeader header,
            uint usage, out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst,
            ref NativePoint point, ref NativeSize size, IntPtr src, ref NativePoint origin, int key, ref Blend blend, int flags);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        internal static void SetTopmostWithoutActivation(IntPtr window)
        {
            // WinForms TopMost uses SetWindowPos without SWP_NOACTIVATE during handle creation.
            const uint flags = 0x0001 | 0x0002 | 0x0010; // NOSIZE | NOMOVE | NOACTIVATE
            SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, flags); // HWND_TOPMOST
        }

        internal static bool Present(IntPtr window, Bitmap bitmap, Point position, byte opacity)
        {
            IntPtr screen = GetDC(IntPtr.Zero), dc = IntPtr.Zero, surface = IntPtr.Zero, previous = IntPtr.Zero;
            try
            {
                dc = CreateCompatibleDC(screen);
                if (dc == IntPtr.Zero) return false;
                var header = new BitmapHeader
                {
                    Size = (uint)Marshal.SizeOf(typeof(BitmapHeader)), Width = bitmap.Width, Height = -bitmap.Height,
                    Planes = 1, BitCount = 32
                };
                IntPtr pixels;
                surface = CreateDIBSection(screen, ref header, 0, out pixels, IntPtr.Zero, 0);
                if (surface == IntPtr.Zero || pixels == IntPtr.Zero) return false;
                // Preserve alpha byte for byte. GetHbitmap composites fully transparent
                // GDI+ pixels against a background color on some Windows versions.
                var bounds = new Rectangle(Point.Empty, bitmap.Size);
                var data = bitmap.LockBits(bounds, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try
                {
                    int rowBytes = bitmap.Width * 4;
                    byte[] bytes = new byte[rowBytes];
                    for (int y = 0; y < bitmap.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes, 0, rowBytes);
                        Marshal.Copy(bytes, 0, IntPtr.Add(pixels, y * rowBytes), rowBytes);
                    }
                }
                finally { bitmap.UnlockBits(data); }
                previous = SelectObject(dc, surface);
                if (previous == IntPtr.Zero || previous == new IntPtr(-1)) return false;
                var point = new NativePoint { X = position.X, Y = position.Y };
                var size = new NativeSize { Width = bitmap.Width, Height = bitmap.Height };
                var origin = new NativePoint();
                var blend = new Blend { Alpha = opacity, Format = 1 };
                return UpdateLayeredWindow(window, screen, ref point, ref size, dc, ref origin, 0, ref blend, 2);
            }
            finally
            {
                if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
                if (surface != IntPtr.Zero) DeleteObject(surface);
                if (dc != IntPtr.Zero) DeleteDC(dc);
                if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    // 亚克力底：抓取窗口背后的区域，模糊后作为半透明底，和提醒弹窗同一套观感。
    internal static class UiBackdrop
    {
        // The approved tint stays fixed. Dark mode softens only the brightest backdrop values.
        internal static int TintAlpha = 102;
        internal static int LightTintAlpha = 138;
        private const int PopupPadding = 72, PopupDownscale = 12, PopupSigma = 22;
        private static readonly Color DarkTint = Color.FromArgb(21, 23, 27);
        private static readonly double[] GaussianWeights = CreateGaussianWeights();
        private static readonly double[] HighlightScale = CreateHighlightScale();
        internal static Color PopupTextColor { get { return UiTheme.Dark ? Color.FromArgb(249, 250, 252) : UiTheme.TextColor; } }
        internal static bool Allowed()
        {
            if (SystemInformation.HighContrast || SystemInformation.TerminalServerSession) return false;
            try
            {
                const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
                return !Object.Equals(Microsoft.Win32.Registry.GetValue(key, "EnableTransparency", 1), 0);
            }
            catch (System.Security.SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        internal static Bitmap Capture(Rectangle screenArea, bool tray)
        {
            if (!Allowed() || screenArea.Width < 2 || screenArea.Height < 2) return null;
            Rectangle area = screenArea;
            int padding = tray ? PopupPadding : 14;
            area.Inflate(padding, padding);
            if (tray) area.Intersect(Screen.FromRectangle(screenArea).Bounds);
            if (!area.Contains(screenArea)) return null;
            try
            {
                using (var sample = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (Graphics capture = Graphics.FromImage(sample))
                        capture.CopyFromScreen(area.Location, Point.Empty, area.Size);
                    return FilterBackdrop(sample, new Rectangle(screenArea.X - area.X, screenArea.Y - area.Y, screenArea.Width, screenArea.Height), tray, UiTheme.Dark);
                }
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        internal static Bitmap FilterBackdrop(Bitmap sample, Rectangle crop, bool tray, bool dark)
        {
            int step = tray ? PopupDownscale : 8;
            using (var reduced = new Bitmap(Math.Max(1, sample.Width / step), Math.Max(1, sample.Height / step), PixelFormat.Format24bppRgb))
            using (var edges = new ImageAttributes())
            {
                edges.SetWrapMode(WrapMode.TileFlipXY);
                using (Graphics down = Graphics.FromImage(reduced))
                {
                    down.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    down.DrawImage(sample, new Rectangle(Point.Empty, reduced.Size), 0, 0, sample.Width, sample.Height, GraphicsUnit.Pixel, edges);
                }
                if (tray) BlurReducedBitmap(reduced, dark);
                var blurred = new Bitmap(crop.Width, crop.Height, PixelFormat.Format24bppRgb);
                try
                {
                    using (Graphics up = Graphics.FromImage(blurred))
                    {
                        up.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        up.DrawImage(reduced, new Rectangle(-crop.X, -crop.Y, sample.Width, sample.Height), 0, 0, reduced.Width, reduced.Height, GraphicsUnit.Pixel, edges);
                    }
                    return blurred;
                }
                catch { blurred.Dispose(); throw; }
            }
        }

        private static double[] CreateGaussianWeights()
        {
            double sigma = (double)PopupSigma / PopupDownscale;
            int radius = (int)Math.Ceiling(3 * sigma);
            var weights = new double[2 * radius + 1];
            double total = 0;
            for (int i = -radius; i <= radius; i++)
                total += weights[i + radius] = Math.Exp(-i * i / (2 * sigma * sigma));
            for (int i = 0; i < weights.Length; i++) weights[i] /= total;
            return weights;
        }

        private static double[] CreateHighlightScale()
        {
            const int knee = 114, shoulder = 65;
            var scale = new double[256];
            for (int luma = 0; luma < scale.Length; luma++)
                scale[luma] = luma <= knee ? 1 : (knee + shoulder * (1 - Math.Exp(-(luma - knee) / (double)shoulder))) / luma;
            return scale;
        }

        private static void BlurReducedBitmap(Bitmap bitmap, bool softenHighlights)
        {
            BitmapData data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                var pixels = new byte[stride * bitmap.Height];
                var temporary = new byte[pixels.Length];
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                BlurPass(pixels, temporary, bitmap.Width, bitmap.Height, stride, true);
                BlurPass(temporary, pixels, bitmap.Width, bitmap.Height, stride, false);
                if (softenHighlights)
                {
                    for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        int index = y * stride + x * 3;
                        int luma = (21 * pixels[index + 2] + 72 * pixels[index + 1] + 7 * pixels[index] + 50) / 100;
                        double scale = HighlightScale[luma];
                        for (int channel = 0; channel < 3; channel++)
                            pixels[index + channel] = (byte)Math.Round(pixels[index + channel] * scale);
                    }
                }
                Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            }
            finally { bitmap.UnlockBits(data); }
        }

        private static void BlurPass(byte[] source, byte[] target, int width, int height, int stride, bool horizontal)
        {
            int radius = GaussianWeights.Length / 2;
            int size = horizontal ? width : height;
            var taps = new int[size, GaussianWeights.Length];
            for (int position = 0; position < size; position++)
            for (int i = 0; i < GaussianWeights.Length; i++)
            {
                int reflected = position + i - radius;
                while (reflected < 0 || reflected >= size)
                    reflected = reflected < 0 ? -reflected - 1 : 2 * size - reflected - 1;
                taps[position, i] = reflected * (horizontal ? 3 : stride);
            }
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            for (int channel = 0; channel < 3; channel++)
            {
                int origin = horizontal ? y * stride : x * 3;
                int position = horizontal ? x : y;
                double sum = 0;
                for (int i = 0; i < GaussianWeights.Length; i++)
                    sum += source[origin + taps[position, i] + channel] * GaussianWeights[i];
                target[y * stride + x * 3 + channel] = (byte)Math.Round(sum);
            }
        }
        internal static void Paint(Graphics graphics, RectangleF body, Bitmap backdrop, float radius, Color? tint = null)
        {
            if (backdrop == null) return;
            GraphicsState saved = graphics.Save();
            using (GraphicsPath shape = UiTheme.Round(body, radius))
            {
                graphics.SetClip(shape, CombineMode.Intersect);
                PaintOverlay(graphics, body, backdrop, tint);
            }
            graphics.Restore(saved);
        }

        internal static void PaintOverlay(Graphics graphics, RectangleF body, Bitmap backdrop, Color? tint = null)
        {
            Color color = tint ?? (UiTheme.Dark ? Color.FromArgb(TintAlpha, DarkTint) : Color.FromArgb(LightTintAlpha, 246, 249, 252));
            graphics.DrawImageUnscaled(backdrop, (int)Math.Round(body.X), (int)Math.Round(body.Y));
            using (var brush = new SolidBrush(color)) graphics.FillRectangle(brush, body);
        }

        internal static void DrawGlassEdge(Graphics graphics, RectangleF body, float radius)
        {
            using (GraphicsPath outline = UiTheme.Round(body, radius))
            using (var reflection = new LinearGradientBrush(RectangleF.Inflate(body, 1, 1), Color.FromArgb(164, Color.White),
                Color.FromArgb(84, Color.Black), LinearGradientMode.Vertical))
            using (var edge = new Pen(reflection)) graphics.DrawPath(edge, outline);
        }

        internal static Color ComboPopupTint
        {
            get { return UiTheme.Dark ? Color.FromArgb(231, 30, 34, 40) : Color.FromArgb(234, 246, 249, 251); }
        }

        internal static void PaintPopup(Graphics graphics, RectangleF body, Bitmap backdrop, int radius, Func<int, int> scale, int lightShadow, bool tray)
        {
            bool sharedDark = tray && UiTheme.Dark;
            for (int i = sharedDark ? 7 : lightShadow; i >= 1; i--)
            {
                RectangleF shadow = body;
                shadow.Inflate(scale(i), scale(i));
                shadow.Offset(0, scale(2));
                using (GraphicsPath path = UiTheme.Round(shadow, radius + i * .6f))
                using (var brush = new SolidBrush(Color.FromArgb(3 + (7 - i), 0, 0, 0)))
                    graphics.FillPath(brush, path);
            }
            if (backdrop == null) { UiTheme.Fill(graphics, Rectangle.Round(body), UiTheme.Surface, UiTheme.Border); return; }
            Color? tint = tray ? (Color?)null : ComboPopupTint;
            Paint(graphics, body, backdrop, radius, tint);
            if (tray) DrawGlassEdge(graphics, RectangleF.Inflate(body, -1, -1), radius - 1);
            else
            {
                Color color = UiTheme.Dark ? UiTheme.Border : Color.FromArgb(185, 168, 178, 190);
                using (var edge = new Pen(color))
                using (GraphicsPath outline = UiTheme.Round(body, radius)) graphics.DrawPath(edge, outline);
            }
        }
    }

    // Capture the first backdrop before showing the window. Later frames exclude the window itself.
    internal sealed class UiLiveBackdrop : IDisposable
    {
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 40 };
        private readonly Func<Rectangle> area;
        private readonly Action repaint;
        private readonly bool tray;
        internal Bitmap Frame { get; private set; }

        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

        internal UiLiveBackdrop(Func<Rectangle> area, Action repaint, bool tray = true)
        {
            this.area = area;
            this.repaint = repaint;
            this.tray = tray;
            timer.Tick += delegate
            {
                Rectangle bounds = this.area();
                if (bounds.IsEmpty || !Screen.FromRectangle(bounds).Bounds.Contains(bounds)) return;
                Bitmap next = UiBackdrop.Capture(bounds, this.tray);
                if (next == null) return;
                Replace(next);
                this.repaint();
            };
        }

        internal void CaptureInitial(Rectangle bounds) { Replace(UiBackdrop.Capture(bounds, tray)); }

        internal void Start(Form window)
        {
            if (!UiBackdrop.Allowed()) return;
            try { if (!SetWindowDisplayAffinity(window.Handle, 0x11)) return; }
            catch (EntryPointNotFoundException) { return; }
            timer.Start();
        }

        internal void Stop() { timer.Stop(); }

        private void Replace(Bitmap next)
        {
            if (Frame != null) Frame.Dispose();
            Frame = next;
        }

        public void Dispose()
        {
            timer.Dispose();
            Replace(null);
        }
    }

    internal sealed class UiPopup : Form, IMessageFilter
    {
        internal const int Shadow=9, RowHeight=32;
        private readonly string[] labels; private readonly bool menu; private readonly Action<int> choose;
        private readonly UiLiveBackdrop backdrop;
        private readonly int dangerIndex;
        private readonly System.Windows.Forms.Timer animation=new System.Windows.Forms.Timer();
        private int active; private DateTime started; private Rectangle destination; private bool ready;
        private float progress;
        private int dpi = 96;
        private int shadow = Shadow, rowHeight = RowHeight;
        private IntPtr dpiContext;
        private Form comboOwner;
        private IntPtr comboAnchor;
        private const int PerMonitorAware = -3;
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect bounds);
        [StructLayout(LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }
        internal int AnimationFrames;
        [DllImport("user32.dll")] private static extern bool SystemParametersInfo(int action,int param,out bool value,int flags);
        internal UiPopup(string[] labels,int selected,bool menu,Font font,Action<int> choose,int dangerIndex=-1)
        {
            this.labels=labels;this.active=menu ? -1 : Math.Max(0,selected);this.menu=menu;this.choose=choose;
            this.dangerIndex=dangerIndex;
            backdrop = new UiLiveBackdrop(BackdropBounds, delegate { RenderSurface(false); }, menu);
            Font=font; FormBorderStyle=FormBorderStyle.None; ShowInTaskbar=false; TopMost=menu; StartPosition=FormStartPosition.Manual;AutoScaleMode=AutoScaleMode.None;
            AccessibleRole=menu?AccessibleRole.MenuPopup:AccessibleRole.List;Text=menu?L.T("设置"):"";
            animation.Interval=15;animation.Tick+=delegate {progress=Math.Min(1,(float)(DateTime.UtcNow-started).TotalMilliseconds/160);RenderSurface();if(progress>=1)animation.Stop();};
        }
        // A settings dropdown uses its owner's focus and Z-order. The tray menu takes focus itself.
        protected override bool ShowWithoutActivation { get { return !menu; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x80000 | 0x80;
                if (!menu) p.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return p;
            }
        }
        internal static Rectangle Placement(Size size,Rectangle anchor,Rectangle work,bool tray,int shadow=Shadow,int gap=6)
        {
            int x=anchor.Left-shadow,y=anchor.Bottom+gap-shadow;
            if(tray)
            {
                if(anchor.Left>=work.Right)x=work.Right-size.Width-gap;
                else if(anchor.Right<=work.Left)x=work.Left+gap;
                else x=anchor.Right-size.Width+shadow;
                if(anchor.Top>=work.Bottom)y=work.Bottom-size.Height-gap;
                else if(anchor.Bottom<=work.Top)y=work.Top+gap;
                else y=anchor.Top-size.Height-gap;
            }
            else if(y+size.Height>work.Bottom)y=anchor.Top-size.Height-gap+shadow;
            x=Math.Max(work.Left,Math.Min(x,work.Right-size.Width));y=Math.Max(work.Top,Math.Min(y,work.Bottom-size.Height));
            return new Rectangle(x,y,size.Width,size.Height);
        }
        private int ScalePixel(int pixels) { return (int)Math.Round(pixels * dpi / 96.0); }
        private int RowTop { get { return shadow + ScalePixel(6); } }

        internal Rectangle Open(Control owner, Func<Rectangle> getAnchor, int bodyWidth, bool tray)
        {
            IntPtr previous = IntPtr.Zero;
            try { previous = SetThreadDpiAwarenessContext(new IntPtr(PerMonitorAware)); }
            catch (EntryPointNotFoundException) { }
            try
            {
                Rectangle anchor;
                WindowRect bounds;
                if (owner == null) anchor = getAnchor();
                else if (GetWindowRect(owner.Handle, out bounds))
                    anchor = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                else anchor = owner.RectangleToScreen(owner.ClientRectangle);
                Location = anchor.Location;
                if (previous != IntPtr.Zero)
                {
                    dpiContext = GetWindowDpiAwarenessContext(Handle);
                    uint monitorDpi = GetDpiForWindow(Handle);
                    if (monitorDpi > 0) dpi = (int)monitorDpi;
                }
                shadow = ScalePixel(Shadow);
                rowHeight = ScalePixel(RowHeight);
                int width = Math.Max(ScalePixel(144), tray ? ScalePixel(bodyWidth) : anchor.Width);
                Size = new Size(width + 2 * shadow, labels.Length * rowHeight + ScalePixel(12) + 2 * shadow);
                Rectangle work = Screen.FromRectangle(anchor).WorkingArea;
                destination = Placement(Size, anchor, work, tray, shadow, ScalePixel(6));
                Bounds = destination;
                backdrop.CaptureInitial(BackdropBounds());
                bool animate = true;
                SystemParametersInfo(0x1002, 0, out animate, 0);
                progress = animate ? .01f : 1;
                started = DateTime.UtcNow;
                Form parent = owner == null ? null : owner.FindForm();
                if (parent == null) Show();
                else Show(parent);
                if (!menu && parent != null)
                {
                    comboOwner = parent;
                    comboAnchor = owner.Handle;
                    comboOwner.Deactivate += OnOwnerDeactivate;
                    Application.AddMessageFilter(this);
                }
                ready = true;
                RenderSurface();
                if (menu) backdrop.Start(this);
                if (menu) Activate();
                if (animate) animation.Start();
                return anchor;
            }
            finally
            {
                if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
            }
        }

        private Rectangle RowBounds(int index)
        {
            int inset = ScalePixel(5);
            return new Rectangle(shadow + inset, RowTop + index * rowHeight, Width - 2 * (shadow + inset), rowHeight);
        }

        private Rectangle BackdropBounds() { return Rectangle.Inflate(destination, -shadow, -shadow); }

        internal Bitmap RenderBitmap()
        {
            Bitmap bitmap=new Bitmap(Width,Height,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using(Graphics g=Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                Rectangle body = new Rectangle(shadow, shadow, Width - shadow * 2, Height - shadow * 2);
                int radius = ScalePixel(menu && UiTheme.Dark ? UiTheme.WindowRadius : UiTheme.Radius);
                UiBackdrop.PaintPopup(g, body, backdrop.Frame, radius, ScalePixel, 7, menu);
                int textInset = ScalePixel(menu ? 36 : 12), trailing = ScalePixel(menu ? 10 : 12);
                Color dangerInk = UiTheme.Dark ? Color.FromArgb(252, 154, 158) : Color.FromArgb(161, 35, 52);
                Color mutedInk = UiTheme.Dark ? UiTheme.Muted : Color.FromArgb(66, 76, 88);
                using (Font textFont = new Font(Font.FontFamily, Font.SizeInPoints * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var foreground = new SolidBrush(menu ? UiBackdrop.PopupTextColor : UiTheme.TextColor))
                using (var danger = new SolidBrush(menu && UiTheme.Dark ? UiTheme.QuotaInk(0) : dangerInk))
                using (var format = new StringFormat(StringFormat.GenericDefault))
                {
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    format.LineAlignment = StringAlignment.Center;
                    format.Trimming = StringTrimming.EllipsisCharacter;
                    format.FormatFlags |= StringFormatFlags.NoWrap;
                    for (int i = 0; i < labels.Length; i++)
                    {
                        Rectangle row = RowBounds(i);
                        bool isDanger = i == dangerIndex;
                        if (i == active)
                        {
                            Color hoverFill = isDanger
                                ? Color.FromArgb(UiTheme.Dark ? 190 : 170, UiTheme.Blend(UiTheme.Surface, dangerInk, UiTheme.Dark ? 40 : 24))
                                : (UiTheme.Dark ? Color.FromArgb(200, UiTheme.Input) : Color.FromArgb(26, 15, 23, 42));
                            using (GraphicsPath hp = UiTheme.Round(row, ScalePixel(4)))
                            using (Brush hb = new SolidBrush(hoverFill))
                                g.FillPath(hb, hp);
                        }
                        var iconBounds = new Rectangle(row.Left + ScalePixel(10), row.Top + ScalePixel(8), ScalePixel(16), ScalePixel(16));
                        if (isDanger) UiSymbols.Action(g, "exit", iconBounds, dangerInk);
                        else if (menu) UiSymbols.Navigation(g, i == 0 ? "refresh" : "general", iconBounds, mutedInk);

                        // Rasterize glyphs at the final position. GDI's memory-DC text can lose
                        // its alpha/metrics when copied into the layered popup on Windows 10.
                        var textArea = new Rectangle(row.Left + textInset, row.Top,
                            Math.Max(1, row.Width - textInset - trailing), row.Height);
                        g.DrawString(labels[i], textFont, isDanger ? danger : foreground, textArea, format);
                    }
                }
            }
            return bitmap;
        }
        private void RenderSurface(bool countAnimation = true)
        {
            if(!ready || IsDisposed)return;
            if (countAnimation) AnimationFrames++;
            IntPtr previous = dpiContext == IntPtr.Zero ? IntPtr.Zero : SetThreadDpiAwarenessContext(dpiContext);
            try { PaintLayeredWindow(); }
            finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        }

        private void PaintLayeredWindow()
        {
            float eased = 1 - (float)Math.Pow(1 - progress, 3);
            Point position = new Point(destination.X, destination.Y + (int)Math.Round((1 - eased) * ScalePixel(5)));
            using (Bitmap bitmap = RenderBitmap())
                UiLayeredSurface.Present(Handle, bitmap, position, (byte)Math.Round(255 * eased));
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            int index=(e.Y-RowTop)/rowHeight;
            if(e.Y>=RowTop&&index>=0&&index<labels.Length&&index!=active){active=index;RenderSurface();}
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            int rowTop = RowTop;
            if (e.Button == MouseButtons.Left && e.X >= shadow && e.X < Width - shadow &&
                e.Y >= rowTop && e.Y < rowTop + labels.Length * rowHeight)
            {
                active = (e.Y - rowTop) / rowHeight;
                Commit();
            }
            base.OnMouseUp(e);
        }
        private void Commit(){if(active<0)return;int index=active;Close();choose(index);}
        protected override bool IsInputKey(Keys keyData){return true;}
        internal bool HandleNavigation(Keys key)
        {
            switch (key)
            {
                case Keys.Escape: Close(); return true;
                case Keys.Enter:
                case Keys.Space: Commit(); return true;
                case Keys.Up: active = active < 0 ? labels.Length - 1 : (active + labels.Length - 1) % labels.Length; break;
                case Keys.Down: active = (active + 1) % labels.Length; break;
                case Keys.Home: active = 0; break;
                case Keys.End: active = labels.Length - 1; break;
                default: return false;
            }
            RenderSurface();
            return true;
        }
        protected override void OnKeyDown(KeyEventArgs e) { HandleNavigation(e.KeyCode); e.Handled = true; }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (menu && ready) Close(); }
        // 设置下拉必须保持所属窗口的激活状态。点它时 Windows 会先发 WM_MOUSEACTIVATE；
        // 若按默认值激活自己，所属窗口立刻 Deactivate，弹层就在鼠标抬起前被关掉，选项永远选不中。
        // MA_NOACTIVATE(3) 既不让弹层抢激活，也保留这次点击，抬起时照常 Commit。
        protected override void WndProc(ref Message m)
        {
            if (!menu && m.Msg == 0x0021) { m.Result = (IntPtr)3; return; }
            base.WndProc(ref m);
        }
        private void OnOwnerDeactivate(object sender, EventArgs e) { Close(); }
        bool IMessageFilter.PreFilterMessage(ref Message message)
        {
            // Keep the click for its original target, including other controls and title bars.
            switch (message.Msg)
            {
                case 0x0201: case 0x0204: case 0x0207: case 0x020B: // client button down
                case 0x00A1: case 0x00A4: case 0x00A7: case 0x00AB: // non-client button down
                    if (message.HWnd != Handle && message.HWnd != comboAnchor) Close();
                    break;
            }
            return false;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (comboOwner != null)
                {
                    Application.RemoveMessageFilter(this);
                    comboOwner.Deactivate -= OnOwnerDeactivate;
                    comboOwner = null;
                }
                animation.Dispose();
                backdrop.Dispose();
            }
            base.Dispose(disposing);
        }
        protected override AccessibleObject CreateAccessibilityInstance(){return new PopupAccessible(this);}
        private sealed class PopupAccessible : ControlAccessibleObject
        {
            private readonly UiPopup popup; private readonly AccessibleObject[] children;
            internal PopupAccessible(UiPopup popup):base(popup){this.popup=popup;children=new AccessibleObject[popup.labels.Length];for(int i=0;i<children.Length;i++)children[i]=new ItemAccessible(popup,i);}
            public override int GetChildCount(){return popup.labels.Length;}
            public override AccessibleObject GetChild(int index){return index<0||index>=popup.labels.Length?null:children[index];}
        }
        private sealed class ItemAccessible : AccessibleObject
        {
            private readonly UiPopup popup;private readonly int index;
            internal ItemAccessible(UiPopup popup,int index){this.popup=popup;this.index=index;}
            public override string Name {get{return popup.labels[index];}set{}}
            public override AccessibleRole Role {get{return popup.menu?AccessibleRole.MenuItem:AccessibleRole.ListItem;}}
            public override Rectangle Bounds { get { return popup.RectangleToScreen(popup.RowBounds(index)); } }
            public override AccessibleStates State {get{return AccessibleStates.Selectable | (popup.active==index?AccessibleStates.Selected:AccessibleStates.None);}}
            public override AccessibleObject Parent {get{return popup.AccessibilityObject;}}
            public override string DefaultAction {get{return "Select";}}
            public override void DoDefaultAction(){popup.active=index;popup.Commit();}
        }
    }
    internal sealed class QuotaTipLine
    {
        internal QuotaActivity Activity;
        internal string Label;      // "5 小时" / "7 天"
        internal int Remaining;     // 0-100
        internal string Detail;     // "1 小时 45 分后恢复"
        internal bool Superseded;   // 7 天已耗尽时，5 小时行整行调暗并划掉
        internal bool Historical;
        internal bool Warning;
        internal string AccessibleText;
        internal bool RoundedZero;
        internal bool IsExhausted { get { return Remaining == 0 && !RoundedZero && !Historical; } }
        internal string QuotaText
        {
            get { return RoundedZero ? L.T("剩余不足 1%") : IsExhausted ? L.T("已耗尽") : L.F("剩余 {0}%", Remaining); }
        }
        internal string Render()
        {
            if (Remaining < 0) return String.IsNullOrEmpty(Detail) ? Label : Label + "｜" + Detail;
            return String.IsNullOrEmpty(Detail) ? Label + " " + QuotaText : Label + " " + QuotaText + "｜" + Detail;
        }
    }

    // WinForms registers legacy tray icons, which can display an empty native tooltip.
    // Version 4 suppresses it by default. Unpack its callbacks for the WinForms window.
    // Pure Win32 tray icon backed by our own hidden top-level message window.
    // Unlike WinForms NotifyIcon, it never sends NIF_TIP or NIF_SHOWTIP in custom hover mode
    // and self-heals cleanly on WM_TASKBARCREATED without reflection or hover-time IPC pokes.
    internal sealed class NativeTrayIcon : NativeWindow, IDisposable
    {
        private const int TrayCallback = 0x800, ContextMenuMsg = 0x7b, MouseMoveMsg = 0x200;
        private const int LeftDown = 0x201, LeftDoubleClick = 0x203, RightDown = 0x204, RightUp = 0x205, PopupOpen = 0x406;
        private const uint AddIcon = 0, ModifyIcon = 1, DeleteIcon = 2, SetVersion = 4, CustomTooltipVersion = 4;
        private const uint NifMessage = 0x01, NifIcon = 0x02, NifTip = 0x04, NifInfo = 0x10;
        internal const uint CleanRegistrationFlags = NifMessage | NifIcon;
        internal const uint IconUpdateFlags = NifIcon;
        private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
        private static int nextIconId;

        private readonly UiTrayMenu menu;
        private readonly uint id;
        private readonly NotifyShell notifyShell;
        private Icon currentIcon;
        private string fallbackTip = "";
        private bool visible;
        private bool added;
        private bool iconUpdatePending;
        private DateTime retryAfterUtc;
        private bool useCustom = true;
        private bool version4;

        internal IntPtr WindowHandle { get { return Handle; } }
        internal uint IconId { get { return id; } }
        internal bool IsRegistered { get { return added; } }
        internal bool CanAnimate { get { return added && !iconUpdatePending; } }
        internal bool CustomHoverEnabled { get { return version4 && useCustom; } }
        internal Icon Icon { get { return currentIcon; } }
        internal string Text { get { return fallbackTip ?? ""; } }

        internal event MouseEventHandler MouseDown;
        internal event EventHandler MouseMove;
        internal event EventHandler DoubleClick;

        [StructLayout(LayoutKind.Sequential)] private struct RectNative { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier { public int Size; public IntPtr Window; public uint Id; public Guid Guid; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct NotifyIconData
        {
            public uint Size;
            public IntPtr Window;
            public uint Id, Flags, Callback;
            public IntPtr Icon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
            public uint State, StateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
            public uint Version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
            public uint InfoFlags;
            public Guid Guid;
            public IntPtr BalloonIcon;
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIconW(uint command, ref NotifyIconData data);
        [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id, out RectNative rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);

        internal delegate bool NotifyShell(uint command, ref NotifyIconData data);

        internal NativeTrayIcon(UiTrayMenu menu, NotifyShell shell = null)
        {
            this.menu = menu;
            notifyShell = shell ?? Shell_NotifyIconW;
            id = (uint)System.Threading.Interlocked.Increment(ref nextIconId);
            CreateHandle(new CreateParams { Caption = "QuotaTrayNativeIcon" });
        }

        private static string ClampTip(string text, int maxLen)
        {
            if (String.IsNullOrEmpty(text)) return "";
            return text.Length <= maxLen ? text : text.Substring(0, maxLen);
        }

        internal void SetVisible(bool show)
        {
            if (visible == show) return;
            visible = show;
            if (show) RegisterClean();
            else RemoveFromShell();
        }

        internal void RetryRegistration(DateTime nowUtc)
        {
            if (!visible || nowUtc < retryAfterUtc) return;
            if (!added) RegisterClean();
            else if (iconUpdatePending) UpdateShellIcon();
        }

        internal void SetIcon(Icon nextIcon)
        {
            if (nextIcon == null || ReferenceEquals(nextIcon, currentIcon)) return;
            currentIcon = nextIcon;
            if (!added || Handle == IntPtr.Zero) return;
            if (!iconUpdatePending) UpdateShellIcon();
        }

        // Temporary frames are disposable. Only a real reading may occupy the retry slot.
        internal bool TrySetFrame(Icon frame)
        {
            if (!CanAnimate || Handle == IntPtr.Zero || !PublishIcon(frame)) return false;
            currentIcon = frame;
            return true;
        }

        private void UpdateShellIcon()
        {
            iconUpdatePending = !PublishIcon(currentIcon);
            if (iconUpdatePending) retryAfterUtc = DateTime.UtcNow.AddSeconds(1);
        }

        private bool PublishIcon(Icon icon)
        {
            var modify = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)),
                Window = Handle,
                Id = id,
                Flags = IconUpdateFlags,
                Icon = icon.Handle
            };
            return notifyShell(ModifyIcon, ref modify);
        }

        internal void SetFallbackTip(string tip)
        {
            fallbackTip = tip ?? "";
            if (useCustom || !added || Handle == IntPtr.Zero) return;
            var modify = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)),
                Window = Handle,
                Id = id,
                Flags = NifTip,
                Tip = ClampTip(fallbackTip, 127)
            };
            notifyShell(ModifyIcon, ref modify);
        }

        internal void DisableCustomHover()
        {
            useCustom = false;
            if (version4 && ApplyVersion(0)) version4 = false;
            if (added && Handle != IntPtr.Zero) SetFallbackTip(fallbackTip);
        }

        internal void ShowBalloonTip(int timeoutMs, string title, string text, ToolTipIcon tipIcon)
        {
            if (!added || Handle == IntPtr.Zero) return;
            uint flags = tipIcon == ToolTipIcon.Error ? 3u : tipIcon == ToolTipIcon.Warning ? 2u : tipIcon == ToolTipIcon.Info ? 1u : 0u;
            var data = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)),
                Window = Handle,
                Id = id,
                Flags = NifInfo,
                InfoTitle = ClampTip(title, 63),
                Info = ClampTip(text, 255),
                InfoFlags = flags
            };
            notifyShell(ModifyIcon, ref data);
        }

        internal Rectangle GetBounds()
        {
            try
            {
                if (Handle != IntPtr.Zero)
                {
                    IconIdentifier ident = new IconIdentifier { Size = Marshal.SizeOf(typeof(IconIdentifier)), Window = Handle, Id = id };
                    RectNative rect;
                    if (Shell_NotifyIconGetRect(ref ident, out rect) == 0)
                    {
                        Rectangle bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                        if (!bounds.IsEmpty && Screen.FromRectangle(bounds).Bounds.Contains(bounds.Location)) return bounds;
                    }
                }
            }
            catch { }
            Point cursor = Cursor.Position;
            return new Rectangle(cursor.X - 16, cursor.Y - 16, 32, 32);
        }

        private void RegisterClean()
        {
            if (Handle == IntPtr.Zero) return;
            var del = new NotifyIconData { Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)), Window = Handle, Id = id };
            notifyShell(DeleteIcon, ref del);
            var data = new NotifyIconData
            {
                Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)),
                Window = Handle,
                Id = id,
                Flags = useCustom ? CleanRegistrationFlags : (CleanRegistrationFlags | NifTip),
                Callback = TrayCallback,
                Icon = currentIcon != null ? currentIcon.Handle : IntPtr.Zero,
                Tip = useCustom ? null : ClampTip(fallbackTip, 127)
            };
            added = notifyShell(AddIcon, ref data);
            iconUpdatePending = false;
            retryAfterUtc = DateTime.UtcNow.AddSeconds(1);
            version4 = added && useCustom && ApplyVersion(CustomTooltipVersion);
        }

        private void RemoveFromShell()
        {
            iconUpdatePending = false;
            version4 = false;
            if (!added || Handle == IntPtr.Zero) { added = false; return; }
            var del = new NotifyIconData { Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)), Window = Handle, Id = id };
            notifyShell(DeleteIcon, ref del);
            added = false;
        }

        private bool ApplyVersion(uint version)
        {
            if (Handle == IntPtr.Zero) return false;
            var data = new NotifyIconData { Size = (uint)Marshal.SizeOf(typeof(NotifyIconData)), Window = Handle, Id = id, Version = version };
            return notifyShell(SetVersion, ref data);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == TaskbarCreated && visible)
            {
                RegisterClean();
                return;
            }
            if (m.Msg == TrayCallback)
            {
                int eventId = (int)(m.LParam.ToInt64() & 0xffff);
                if (eventId == MouseMoveMsg || eventId == PopupOpen)
                {
                    if (MouseMove != null) MouseMove(this, EventArgs.Empty);
                }
                else if (eventId == LeftDown)
                {
                    if (MouseDown != null) MouseDown(this, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0));
                }
                else if (eventId == LeftDoubleClick)
                {
                    if (DoubleClick != null) DoubleClick(this, EventArgs.Empty);
                }
                else if (eventId == RightDown)
                {
                    if (MouseDown != null) MouseDown(this, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0));
                }
                else if (eventId == RightUp)
                {
                    if (menu != null && !menu.PopupVisible) menu.ShowFor(this);
                }
                else if (eventId == ContextMenuMsg)
                {
                    if (menu != null && !menu.PopupVisible)
                    {
                        if (MouseDown != null) MouseDown(this, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0));
                        menu.ShowFor(this);
                    }
                }
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            SetVisible(false);
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    // Explorer draws its own translucent host popup while the pointer sits on a tray icon.
    // On Win11 24H2 XAML taskbar, it can still spawn an empty Xaml_WindowedPopupClass box
    // even under clean NOTIFYICON_VERSION_4. Intercept it via 4 out-of-context WinEvent hooks
    // covering CREATE, SHOW, REORDER, and LOCATIONCHANGE across tip, anchor, taskbar strip,
    // and overflow flyout regions before it can ever paint.
    internal static class TrayPopupSuppressor
    {
        private const string HoverShellClass = "Xaml_WindowedPopupClass";
        private const string OverflowFlyoutClass = "TopLevelWindowForOverflowXamlIsland";
        private const uint EventObjectCreate = 0x8000;
        private const uint EventObjectShow = 0x8002;
        private const uint EventObjectReorder = 0x8004;
        private const uint EventObjectLocationChange = 0x800B;
        private const uint WinEventSkipOwnProcess = 0x0002;
        private const uint SwpHidePark = 0x0001 | 0x0010 | 0x0080 | 0x0200; // NOSIZE | NOACTIVATE | HIDEWINDOW | NOOWNERZORDER
        private static readonly IntPtr HwndBottom = new IntPtr(1);

        [StructLayout(LayoutKind.Sequential)] private struct RectNative { public int Left, Top, Right, Bottom; }
        private delegate bool EnumProc(IntPtr window, IntPtr parameter);
        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint idEventThread, uint dwmsEventTime);
        private static readonly WinEventDelegate HookCallback = OnWinEvent;

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string windowName);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder text, int length);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RectNative rect);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        private static IntPtr hookCreate, hookShow, hookReorder, hookMove;
        private static uint watchedExplorerPid;
        private static bool watching;
        private static Rectangle activeTip, activeAnchor, activeOverflow;

        internal static bool Enabled = true;
        // Last protection pass and cumulative hook/sweep interceptions, surfaced by the tray hover sample.
        internal static int LastFound, LastHidden, TotalSuppressed;

        internal static bool ShouldHide(string className, Rectangle shell, Rectangle tip)
        {
            return ShouldHide(className, shell, tip, Rectangle.Empty, Rectangle.Empty);
        }

        internal static bool ShouldHide(string className, Rectangle shell, Rectangle tip, Rectangle anchor)
        {
            return ShouldHide(className, shell, tip, anchor, Rectangle.Empty);
        }

        internal static bool ShouldHide(string className, Rectangle shell, Rectangle tip, Rectangle anchor, Rectangle overflow)
        {
            if (className != HoverShellClass || shell.Width <= 0 || shell.Height <= 0) return false;
            if (shell.Left <= -30000 || shell.Top <= -30000) return false;
            if (shell.Width > 160 || shell.Height > 120) return false;
            if (!tip.IsEmpty)
            {
                Rectangle reach = tip;
                reach.Inflate(64, 64);
                if (reach.IntersectsWith(shell)) return true;
            }
            if (!anchor.IsEmpty)
            {
                Rectangle iconReach = anchor;
                iconReach.Inflate(96, 96);
                if (iconReach.IntersectsWith(shell)) return true;
            }
            if (shell.Width <= 80 && shell.Height <= 60)
            {
                Rectangle reference = !anchor.IsEmpty ? anchor : tip;
                if (!reference.IsEmpty)
                {
                    Screen screen = Screen.FromRectangle(reference);
                    if (IsInTaskbarStrip(shell, screen.Bounds, screen.WorkingArea)) return true;
                }
                if (!overflow.IsEmpty)
                {
                    Rectangle flyoutReach = overflow;
                    flyoutReach.Inflate(48, 48);
                    if (flyoutReach.IntersectsWith(shell)) return true;
                }
            }
            return false;
        }

        internal static bool IsInTaskbarStrip(Rectangle shell, Rectangle screenBounds, Rectangle workingArea)
        {
            Rectangle strip;
            if (workingArea.Bottom < screenBounds.Bottom)
                strip = Rectangle.FromLTRB(screenBounds.Left - 32, workingArea.Bottom - 96, screenBounds.Right + 32, screenBounds.Bottom + 32);
            else if (workingArea.Top > screenBounds.Top)
                strip = Rectangle.FromLTRB(screenBounds.Left - 32, screenBounds.Top - 32, screenBounds.Right + 32, workingArea.Top + 96);
            else if (workingArea.Left > screenBounds.Left)
                strip = Rectangle.FromLTRB(screenBounds.Left - 32, screenBounds.Top - 32, workingArea.Left + 96, screenBounds.Bottom + 32);
            else if (workingArea.Right < screenBounds.Right)
                strip = Rectangle.FromLTRB(workingArea.Right - 96, screenBounds.Top - 32, screenBounds.Right + 32, screenBounds.Bottom + 32);
            else
                strip = Rectangle.FromLTRB(screenBounds.Left - 32, screenBounds.Bottom - 120, screenBounds.Right + 32, screenBounds.Bottom + 32);
            return strip.IntersectsWith(shell);
        }

        private static uint ResolveExplorerPid()
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return 0;
            uint pid;
            GetWindowThreadProcessId(tray, out pid);
            return pid;
        }

        private static Rectangle ResolveOverflowBounds()
        {
            IntPtr flyout = FindWindow(OverflowFlyoutClass, null);
            if (flyout == IntPtr.Zero || !IsWindowVisible(flyout)) return Rectangle.Empty;
            RectNative rect;
            if (!GetWindowRect(flyout, out rect)) return Rectangle.Empty;
            return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        private static void SuppressWindow(IntPtr window)
        {
            SetWindowPos(window, HwndBottom, -32000, -32000, 0, 0, SwpHidePark);
            ShowWindow(window, 0);
        }

        private static void UnhookAll()
        {
            if (hookCreate != IntPtr.Zero) { UnhookWinEvent(hookCreate); hookCreate = IntPtr.Zero; }
            if (hookShow != IntPtr.Zero) { UnhookWinEvent(hookShow); hookShow = IntPtr.Zero; }
            if (hookReorder != IntPtr.Zero) { UnhookWinEvent(hookReorder); hookReorder = IntPtr.Zero; }
            if (hookMove != IntPtr.Zero) { UnhookWinEvent(hookMove); hookMove = IntPtr.Zero; }
            watchedExplorerPid = 0;
        }

        internal static void StartWatch(Rectangle tip, Rectangle anchor)
        {
            if (!Enabled) { StopWatch(); return; }
            activeTip = tip;
            activeAnchor = anchor;
            activeOverflow = ResolveOverflowBounds();
            watching = true;
            uint pid = ResolveExplorerPid();
            if (pid != 0 && (hookShow == IntPtr.Zero || watchedExplorerPid != pid))
            {
                UnhookAll();
                watchedExplorerPid = pid;
                hookCreate = SetWinEventHook(EventObjectCreate, EventObjectCreate, IntPtr.Zero, HookCallback, pid, 0, WinEventSkipOwnProcess);
                hookShow = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, HookCallback, pid, 0, WinEventSkipOwnProcess);
                hookReorder = SetWinEventHook(EventObjectReorder, EventObjectReorder, IntPtr.Zero, HookCallback, pid, 0, WinEventSkipOwnProcess);
                hookMove = SetWinEventHook(EventObjectLocationChange, EventObjectLocationChange, IntPtr.Zero, HookCallback, pid, 0, WinEventSkipOwnProcess);
            }
            Hide(tip, anchor);
        }

        internal static void StopWatch()
        {
            watching = false;
            activeTip = Rectangle.Empty;
            activeAnchor = Rectangle.Empty;
            activeOverflow = Rectangle.Empty;
            UnhookAll();
        }

        private static void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint time)
        {
            if (!Enabled || !watching || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
            if (eventType != EventObjectCreate && !IsWindowVisible(hwnd)) return;
            var name = new System.Text.StringBuilder(64);
            if (GetClassName(hwnd, name, name.Capacity) == 0 || name.ToString() != HoverShellClass) return;
            RectNative rect;
            if (!GetWindowRect(hwnd, out rect)) return;
            Rectangle shell = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (!ShouldHide(HoverShellClass, shell, activeTip, activeAnchor, activeOverflow)) return;
            SuppressWindow(hwnd);
            LastFound++;
            LastHidden++;
            TotalSuppressed++;
        }

        internal static int Hide(Rectangle tip) { return Hide(tip, Rectangle.Empty); }

        internal static int Hide(Rectangle tip, Rectangle anchor)
        {
            if (!Enabled) return 0;
            Rectangle overflow = ResolveOverflowBounds();
            int found = Sweep(tip, anchor, overflow, true);
            LastFound = found;
            LastHidden = found;
            TotalSuppressed += found;
            return found;
        }

        // Read-only counterpart used by the tray hover sample so the result is checkable.
        internal static int Count(Rectangle tip) { return Sweep(tip, Rectangle.Empty, Rectangle.Empty, false); }
        internal static int Count(Rectangle tip, Rectangle anchor) { return Sweep(tip, anchor, ResolveOverflowBounds(), false); }

        private static int Sweep(Rectangle tip, Rectangle anchor, Rectangle overflow, bool hide)
        {
            int found = 0;
            uint explorerPid = watchedExplorerPid != 0 ? watchedExplorerPid : ResolveExplorerPid();
            EnumWindows(delegate(IntPtr window, IntPtr parameter)
            {
                if (!IsWindowVisible(window)) return true;
                if (explorerPid != 0)
                {
                    uint pid;
                    GetWindowThreadProcessId(window, out pid);
                    if (pid != explorerPid) return true;
                }
                RectNative rect;
                if (!GetWindowRect(window, out rect)) return true;
                Rectangle shell = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                System.Text.StringBuilder name = new System.Text.StringBuilder(64);
                GetClassName(window, name, name.Capacity);
                if (!ShouldHide(name.ToString(), shell, tip, anchor, overflow)) return true;
                found++;
                if (hide) SuppressWindow(window);
                return true;
            }, IntPtr.Zero);
            return found;
        }
    }

    internal sealed class UiQuotaTip : Form
    {
        private const int Shadow = 9, PadX = 14, PadY = 10, RowHeight = 22, HeaderHeight = 20, PaceBarWidth = 5, PaceBarGap = 10;
        private const int ActivityHeight = 20;
        private readonly System.Windows.Forms.Timer life = new System.Windows.Forms.Timer();
        private readonly UiLiveBackdrop backdrop;
        private NativeTrayIcon anchorIcon;
        private Rectangle lastAnchor;
        private string header = "";
        private QuotaTipLine[] lines = new QuotaTipLine[0];
        private int? dailyPaceRemaining;
        private DateTime shownAt, lastRenderAt, lastLayerRepairAt;
        private int dpi = 96;
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect bounds);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }

        internal UiQuotaTip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            AccessibleRole = AccessibleRole.ToolTip;
            backdrop = new UiLiveBackdrop(BackdropBounds, delegate { if (!PresentSurface()) Dismiss(); });
            life.Interval = 40;
            life.Tick += delegate { Tick(); };
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiLayeredSurface.SetTopmostWithoutActivation(Handle);
        }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00080000 | 0x80 | 0x20; // NoActivate, Layered, ToolWindow, click-through
                return cp;
            }
        }
        internal static Rectangle AnchorBounds(NativeTrayIcon icon)
        {
            if (icon != null) return icon.GetBounds();
            Point cursor = Cursor.Position;
            return new Rectangle(cursor.X - 16, cursor.Y - 16, 32, 32);
        }
        internal bool PrepareRefresh(NativeTrayIcon icon)
        {
            if (!Visible || anchorIcon != icon) return false;
            lastRenderAt = DateTime.MinValue;
            return true;
        }
        internal void Present(NativeTrayIcon icon, string title, QuotaTipLine[] rows, Rectangle? placementAnchor = null,
            int? paceRemaining = null)
        {
            if (rows == null || rows.Length == 0) { Dismiss(); return; }
            DateTime now = DateTime.UtcNow;
            // MouseMove fires continuously over the icon; refresh at most ~8 times a second.
            if (Visible && anchorIcon == icon && (now - lastRenderAt).TotalMilliseconds < 120) { shownAt = now; return; }
            anchorIcon = icon;
            header = title ?? "";
            AccessibleName = header;
            lines = rows;
            dailyPaceRemaining = paceRemaining.HasValue ? (int?)Math.Max(0, Math.Min(100, paceRemaining.Value)) : null;
            AccessibleDescription = string.Join(" · ", rows.Where(row => row.Remaining < 0 || row.Activity != null)
                .Select(row => row.Remaining < 0 ? row.AccessibleText ?? row.Render() : row.Label + " " + QuotaActivityVisual.Describe(row.Activity)));
            Rectangle anchor = placementAnchor ?? AnchorBounds(icon);
            lastAnchor = anchor;
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = (int)Math.Round(g.DpiX); } catch { }
            using (Font font = TipFont(9f))
            {
                Rectangle work = Screen.FromRectangle(anchor).WorkingArea;
                Size size = MeasureCard(font, work.Width);
                Rectangle target = UiPopup.Placement(size, anchor, work, true, ScalePixel(Shadow), ScalePixel(6));
                if (Visible && Bounds != target) Hide();
                Bounds = target;
                TrayPopupSuppressor.StartWatch(target, anchor);
                if (!Visible) backdrop.CaptureInitial(BackdropBounds());
                if (!PresentSurface()) throw new System.ComponentModel.Win32Exception();
                if (!Visible)
                {
                    Show();
                    // Reused HWNDs can have a different position in the topmost band.
                    UiLayeredSurface.SetTopmostWithoutActivation(Handle);
                    lastLayerRepairAt = DateTime.UtcNow;
                    backdrop.Start(this);
                }
                else KeepAboveCover(now);
                TrayPopupSuppressor.Hide(Bounds, lastAnchor);
                shownAt = DateTime.UtcNow;
                lastRenderAt = shownAt;
                life.Start();
            }
        }
        private int ScalePixel(int value) { return Math.Max(1, (int)Math.Round(value * dpi / 96.0)); }
        private Rectangle BackdropBounds() { return Rectangle.Inflate(Bounds, -ScalePixel(Shadow), -ScalePixel(Shadow)); }

        private bool PresentSurface()
        {
            using (Font font = TipFont(9f))
            using (Bitmap bitmap = Render(ScalePixel, font))
                return UiLayeredSurface.Present(Handle, bitmap, Location, 255);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible)
            {
                TrayPopupSuppressor.StopWatch();
                if (backdrop != null) backdrop.Stop();
            }
            base.OnVisibleChanged(e);
        }
        internal void Dismiss()
        {
            life.Stop();
            anchorIcon = null;
            lastAnchor = Rectangle.Empty;
            TrayPopupSuppressor.StopWatch();
            if (Visible) Hide();
        }
        // Debug preview used by --test-quota-tip; shows the real rendering without a tray icon.
        internal static void ShowPreview(string header, QuotaTipLine[] rows, int milliseconds, int? paceRemaining = null)
        {
            UiQuotaTip tip = new UiQuotaTip();
            tip.Present(null, header, rows, null, paceRemaining);
            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
            timer.Interval = milliseconds;
            timer.Tick += delegate { timer.Stop(); tip.Dismiss(); tip.Close(); Application.ExitThread(); };
            timer.Start();
            Application.Run(tip);
        }
        internal Bitmap RenderForTest(string title, QuotaTipLine[] rows, int? paceRemaining, int testDpi = 96)
        {
            header = title ?? "";
            lines = rows ?? new QuotaTipLine[0];
            dailyPaceRemaining = paceRemaining.HasValue ? (int?)Math.Max(0, Math.Min(100, paceRemaining.Value)) : null;
            dpi = testDpi;
            using (Font font = TipFont(9f))
            {
                Size = MeasureCard(font);
                return Render(ScalePixel, font);
            }
        }

        private Size MeasureCard(Font font, int maxWindowWidth = int.MaxValue)
        {
            int width;
            int height = ScalePixel(HeaderHeight);
            using (var sample = new Bitmap(1, 1))
            using (var format = new StringFormat(StringFormat.GenericDefault))
            using (Font warningFont = TipFont(8.5f))
            using (Font rateFont = QuotaActivityVisual.CreateDetailFont(font))
            {
                sample.SetResolution(dpi, dpi);
                using (Graphics measure = Graphics.FromImage(sample))
                {
                    format.FormatFlags |= StringFormatFlags.NoWrap;
                    width = Math.Min(ScalePixel(400), (int)Math.Ceiling(measure.MeasureString(header, font, PointF.Empty, format).Width));
                    foreach (QuotaTipLine line in lines)
                    {
                        width = Math.Max(width, (int)Math.Ceiling(MeasureRow(measure, line.Warning ? warningFont : font, line, format)));
                        height += ScalePixel(RowHeight);
                        if (line.Activity != null)
                        {
                            string rate = QuotaActivityVisual.Describe(line.Activity);
                            int label = (int)Math.Ceiling(measure.MeasureString(rate, rateFont, PointF.Empty, format).Width);
                            width = Math.Max(width, label + ScalePixel(QuotaActivityVisual.GlyphWidth + 10));
                            height += ScalePixel(ActivityHeight);
                        }
                    }
                }
            }
            int paceExtra = dailyPaceRemaining.HasValue ? Math.Max(4, ScalePixel(PaceBarWidth)) + ScalePixel(PaceBarGap) : 0;
            return new Size(Math.Min(maxWindowWidth, width + paceExtra + ScalePixel(PadX) * 2 + ScalePixel(Shadow) * 2),
                ScalePixel(PadY) * 2 + height + ScalePixel(Shadow) * 2);
        }
        private static Font TipFont(float size) { return UiTheme.UiFont(size, FontStyle.Regular); }
        // Width must match how the row is drawn segment by segment, or the last
        // segment gets trimmed by a few pixels.
        private static float MeasureRow(Graphics g, Font font, QuotaTipLine line, StringFormat format)
        {
            using (Font rowFont = new Font(font, line.IsExhausted && !line.Superseded ? FontStyle.Bold : FontStyle.Regular))
            {
                if (line.IsExhausted || line.Remaining < 0 || line.Superseded || line.Historical)
                    return g.MeasureString(line.Render(), rowFont, PointF.Empty, format).Width;
                float width = g.MeasureString(line.Label + " ", rowFont, PointF.Empty, format).Width;
                width += g.MeasureString(line.QuotaText, rowFont, PointF.Empty, format).Width;
                if (!String.IsNullOrEmpty(line.Detail)) width += g.MeasureString("｜" + line.Detail, rowFont, PointF.Empty, format).Width;
                return width;
            }
        }
        private static float DrawSegment(Graphics g, Font font, Brush ink, string text, float left, RectangleF row, StringFormat format)
        {
            if (String.IsNullOrEmpty(text)) return left;
            float available = Math.Max(1, row.Right - left);
            g.DrawString(text, font, ink, new RectangleF(left, row.Top, available, row.Height), format);
            SizeF size = g.MeasureString(text, font, PointF.Empty, format);
            return left + Math.Min(size.Width, available);
        }
        private void Tick()
        {
            if (!Visible) { life.Stop(); return; }
            // Keep guarding while the tip is up: Explorer may create its hover host a beat
            // after the tip appears, so one sweep at Present time is not enough.
            TrayPopupSuppressor.Hide(Bounds, lastAnchor);
            if ((DateTime.UtcNow - shownAt).TotalSeconds > 8) { Dismiss(); return; }
            if (anchorIcon != null)
            {
                POINT cursor;
                if (!GetCursorPos(out cursor)) return;
                Rectangle anchor = AnchorBounds(anchorIcon);
                anchor.Inflate(4, 4);
                if (!anchor.Contains(new Point(cursor.X, cursor.Y))) { Dismiss(); return; }
            }
            KeepAboveCover(DateTime.UtcNow);
        }

        private void KeepAboveCover(DateTime now)
        {
            if ((now - lastLayerRepairAt).TotalMilliseconds < 120) return;
            const int extendedStyle = -20, topmost = 0x00000008;
            const uint previousWindow = 3;
            bool covered = (GetWindowLong(Handle, extendedStyle) & topmost) == 0;
            Rectangle card = BackdropBounds();
            IntPtr higher = GetWindow(Handle, previousWindow);
            for (int i = 0; !covered && higher != IntPtr.Zero && i < 32; i++, higher = GetWindow(higher, previousWindow))
            {
                WindowRect bounds;
                covered = IsWindowVisible(higher) && !IsIconic(higher) && GetWindowRect(higher, out bounds) &&
                    card.IntersectsWith(Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
            }
            if (!covered) return;
            lastLayerRepairAt = now;
            UiLayeredSurface.SetTopmostWithoutActivation(Handle);
        }
        private Bitmap Render(Func<int, int> scale, Font font)
        {
            int shadow = scale(Shadow);
            Bitmap bitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            bitmap.SetResolution(dpi, dpi);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                RectangleF body = new RectangleF(shadow, shadow, Width - shadow * 2, Height - shadow * 2);
                UiBackdrop.PaintPopup(g, body, backdrop.Frame, scale(UiTheme.Dark ? UiTheme.WindowRadius : UiTheme.Radius), scale, 6, true);
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using (var format = new StringFormat(StringFormat.GenericDefault))
                using (Font titleFont = TipFont(8.5f))
                using (Font rateFont = QuotaActivityVisual.CreateDetailFont(font))
                using (var muted = new SolidBrush(UiTheme.Dark ? UiBackdrop.PopupTextColor : Color.FromArgb(66, 76, 88)))
                using (var rateInk = new SolidBrush(QuotaActivityVisual.TipDetailInk(muted.Color)))
                using (var normal = new SolidBrush(UiBackdrop.PopupTextColor))
                using (var warning = new SolidBrush(UiTheme.WarningText))
                {
                    format.LineAlignment = StringAlignment.Center;
                    format.FormatFlags |= StringFormatFlags.NoWrap;
                    format.Trimming = StringTrimming.EllipsisCharacter;
                    float x = body.Left + scale(PadX), width = body.Width - scale(PadX) * 2;
                    if (dailyPaceRemaining.HasValue)
                    {
                        int barW = Math.Max(4, scale(PaceBarWidth));
                        float barX = body.Left + scale(PadX);
                        float quotaHeight = body.Height - (lines[lines.Length - 1].Warning ? scale(RowHeight) : 0);
                        float barH = Math.Max(barW * 2, Math.Min(scale(68), quotaHeight - scale(2 * (PadY + 6))));
                        float barY = body.Top + (quotaHeight - barH) / 2f;
                        RectangleF trackRect = new RectangleF(barX, barY, barW, barH);
                        Color trackBg = UiTheme.Dark ? Color.FromArgb(48, 255, 255, 255) : Color.FromArgb(36, 28, 36, 48);
                        Color trackRim = dailyPaceRemaining.Value <= 0
                            ? Color.FromArgb(145, 211, 83, 96)
                            : (UiTheme.Dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(28, 28, 36, 48));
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
                        float shift = barW + scale(PaceBarGap);
                        x += shift;
                        width = Math.Max(1f, width - shift);
                    }
                    g.DrawString(header, titleFont, muted, new RectangleF(x, body.Top + scale(PadY - 2), width, scale(HeaderHeight)), format);
                    float y = body.Top + scale(PadY) + scale(HeaderHeight);
                    foreach (QuotaTipLine line in lines)
                    {
                        RectangleF row = new RectangleF(x, y, width, scale(RowHeight));
                        if (line.Warning)
                        {
                            g.DrawString(line.Render(), titleFont, warning, row, format);
                            y += scale(RowHeight);
                            continue;
                        }
                        bool exhausted = line.IsExhausted && !line.Superseded;
                        bool unknown = line.Remaining < 0;
                        using (Font rowFont = new Font(font, exhausted ? FontStyle.Bold : FontStyle.Regular))
                        {
                            if (line.Superseded)
                            {
                                // Long window is exhausted: dim the 5-hour row and strike through with one smooth line.
                                string rendered = line.Render();
                                Color dimText = UiTheme.Dark ? Color.FromArgb(128, 136, 148) : Color.FromArgb(106, 114, 124);
                                Color strikeColor = UiTheme.Dark ? Color.FromArgb(200, 144, 152, 164) : Color.FromArgb(200, 92, 100, 110);
                                using (var dimBrush = new SolidBrush(dimText))
                                using (var strikePen = new Pen(strikeColor, Math.Max(1.1f, 1.2f * dpi / 96f)))
                                {
                                    g.DrawString(rendered, rowFont, dimBrush, row, format);
                                    float textW = g.MeasureString(rendered, rowFont, PointF.Empty, format).Width;
                                    float midY = (float)Math.Round(row.Top + row.Height * 0.50f) + 0.5f;
                                    g.DrawLine(strikePen, row.Left - 1f, midY, Math.Min(row.Right, row.Left + textW - 2f), midY);
                                }
                            }
                            else if (line.Historical)
                                g.DrawString(line.Render(), rowFont, muted, row, format);
                            else if (exhausted || unknown)
                            {
                                // Exhausted keeps the whole line red; unknown stays neutral.
                                using (var rowInk = new SolidBrush(UiTheme.QuotaInk(line.Remaining)))
                                    g.DrawString(line.Render(), rowFont, rowInk, row, format);
                            }
                            else
                            {
                                // Only the "剩余 x%" token carries the colour; the label and
                                // reset time stay in normal text colour.
                                using (var quota = new SolidBrush(UiTheme.QuotaInk(line.RoundedZero ? 1 : line.Remaining)))
                                {
                                    float cursor = row.Left;
                                    cursor = DrawSegment(g, rowFont, normal, line.Label + " ", cursor, row, format);
                                    cursor = DrawSegment(g, rowFont, quota, line.QuotaText, cursor, row, format);
                                    if (!String.IsNullOrEmpty(line.Detail))
                                        DrawSegment(g, rowFont, normal, "｜" + line.Detail, cursor, row, format);
                                }
                            }
                        }
                        y += scale(RowHeight);
                        if (line.Activity != null)
                        {
                            int iconLeft = (int)Math.Floor(x + width) - scale(QuotaActivityVisual.GlyphWidth);
                            int rateHeight = scale(ActivityHeight);
                            QuotaActivityVisual.DrawBars(g, iconLeft, (int)y + rateHeight / 2, scale, line.Activity.Bars);
                            g.DrawString(QuotaActivityVisual.Describe(line.Activity), rateFont, rateInk,
                                new RectangleF(x, y, Math.Max(1, iconLeft - x - scale(7)), rateHeight), format);
                            y += rateHeight;
                        }
                    }
                }
            }
            return bitmap;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { TrayPopupSuppressor.StopWatch(); life.Dispose(); backdrop.Dispose(); }
            base.Dispose(disposing);
        }
    }

    internal sealed class UiTrayMenu : ContextMenuStrip
    {
        private NotifyIcon target;
        private NativeTrayIcon nativeTarget;
        private UiPopup popup;
        private bool menuOpen;
        // 菜单开着的时候托盘悬停提示要让位，不然两个窗口会互相顶掉。
        internal bool PopupVisible { get { return menuOpen && popup != null && !popup.IsDisposed; } }
        internal const int BodyWidth = 156;
        internal Rectangle LastAnchor,LastPopupBounds;
        internal int AnimationFrames {get{return popup==null?0:popup.AnimationFrames;}}
        internal void ShowFor(NotifyIcon icon){target=icon;nativeTarget=null;Show(Cursor.Position);}
        internal void ShowFor(NativeTrayIcon icon){nativeTarget=icon;target=null;Show(Cursor.Position);}
        [StructLayout(LayoutKind.Sequential)] private struct RectNative {public int Left,Top,Right,Bottom;}
        [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier {public int Size;public IntPtr Window;public uint Id;public Guid Guid;}
        [DllImport("shell32.dll")]private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id,out RectNative rect);
        internal void Track(NotifyIcon icon) {icon.MouseDown+=delegate {target=icon;nativeTarget=null;};}
        internal void Track(NativeTrayIcon icon) {icon.MouseDown+=delegate {nativeTarget=icon;target=null;};}
        private Rectangle IconAnchor()
        {
            if (nativeTarget != null) return nativeTarget.GetBounds();
            try
            {
                var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                var idField=typeof(NotifyIcon).GetField("id",flags);var windowField=typeof(NotifyIcon).GetField("window",flags);
                if(target!=null&&idField!=null&&windowField!=null)
                {
                    NativeWindow window=windowField.GetValue(target) as NativeWindow;
                    IconIdentifier id=new IconIdentifier {Size=Marshal.SizeOf(typeof(IconIdentifier)),Window=window.Handle,Id=Convert.ToUInt32(idField.GetValue(target))};RectNative rect;
                    if(Shell_NotifyIconGetRect(ref id,out rect)==0)
                    {
                        Rectangle shellRect=Rectangle.FromLTRB(rect.Left,rect.Top,rect.Right,rect.Bottom);
                        Point center=new Point((shellRect.Left+shellRect.Right)/2,(shellRect.Top+shellRect.Bottom)/2);
                        if (Screen.FromPoint(center).Bounds.Contains(center)) return shellRect;
                    }
                }
            }
            catch { }
            Point cursor=Cursor.Position; return new Rectangle(cursor.X-16,cursor.Y-16,32,32);
        }
        protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
        {
            base.OnOpening(e);
            if (e.Cancel) return;
            e.Cancel = true;
            OpenPopup(IconAnchor);
        }

        internal UiPopup OpenPopup(Func<Rectangle> anchor)
        {
            UiTheme.RefreshSystem();
            if (popup != null && !popup.IsDisposed) popup.Close();
            var items = Items.Cast<ToolStripItem>().Where(item => item.Available && item.Enabled).ToList();
            if (items.Count == 0) return null;
            string[] labels = items.Select(item => item.Text).ToArray();
            int exit = items.FindIndex(item => item.Name == "tray-exit");
            popup = new UiPopup(labels, 0, true, Font, index => items[index].PerformClick(), exit);
            LastAnchor = popup.Open(null, anchor, BodyWidth, true);
            LastPopupBounds = popup.Bounds;
            menuOpen = true;
            popup.FormClosed += delegate { menuOpen = false; };
            return popup;
        }
        protected override void Dispose(bool disposing){if(disposing&&popup!=null)popup.Dispose();base.Dispose(disposing);}
    }
}
