using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    // Window-local translations: new binding text must not fall back to Chinese.
    internal static class AccountText
    {
        private static string Pick(string zh, string en, string ja)
        {
            return L.Lang == "en" ? en : (L.Lang == "ja" ? ja : zh);
        }
        internal static string F(string text, params object[] args) { return string.Format(T(text), args); }
        internal static string T(string text)
        {
            switch (text)
            {
                case "账号绑定": return Pick(text, "Account binding", "アカウントの連携");
                case "正在读取本地绑定…": return Pick(text, "Reading local account bindings…", "ローカルの連携情報を読み込み中…");
                case "账号 {0}": return Pick(text, "Account {0}", "アカウント {0}");
                case "未绑定": case "未连接": return Pick(text, "Not bound", "未連携");
                case "使用 Codex 当前账号": return Pick(text, "Use signed-in Codex account", "Codex のログイン中アカウントを使う");
                case "账号读取异常": return Pick(text, "Account check failed", "アカウントの確認に失敗");
                case "更换账号": return Pick(text, "Change account", "アカウントを変更");
                case "通过浏览器连接": return Pick(text, "Connect in browser", "ブラウザーで連携");
                case "通过浏览器绑定": return Pick(text, "Bind in browser", "ブラウザーで連携");
                case "取消绑定": return Pick(text, "Unbind", "連携を解除");
                case "取消绑定这个账号？该位置会空出来，之后可以绑定别的账号。": return Pick(text, "Unbind this account? The slot will be freed for another account.", "このアカウントの連携を解除しますか？この位置は空き、別のアカウントを連携できます。");
                case "已取消绑定。": return Pick(text, "Account unbound.", "連携を解除しました。");
                case "推荐使用「通过浏览器绑定」。授权后回到这里核对账号。": return Pick(text, "“Bind in browser” is recommended. Return here to verify the account after signing in.", "「ブラウザーで連携」を推奨します。認証後にここでアカウントを確認してください。");
                case "切换或退出 Codex 当前登录，可能导致额度读取失败。": return Pick(text, "Switching or signing out of Codex may interrupt quota checks.", "Codex でアカウントを切り替えたりログアウトしたりすると、利用枠を取得できない場合があります。");
                case "浏览器授权": return Pick(text, "Browser sign-in", "ブラウザー認証");
                case "检查额度": return Pick(text, "Check quota", "利用枠を確認");
                case "确认绑定": return Pick(text, "Confirm binding", "連携を確定");
                case "取消": return Pick(text, "Cancel", "キャンセル");
                case "Codex 查询程序…": return Pick(text, "Codex program…", "Codex プログラム…");
                case "刷新当前账号": return Pick(text, "Refresh current account", "現在のアカウントを更新");
                case "重试读取": return Pick(text, "Retry", "再読み込み");
                case "问题反馈": return Pick(text, "Feedback", "フィードバック");
                case "识别当前登录": return Pick(text, "Detect current sign-in", "現在のログインを確認");
                case "取消操作": return Pick(text, "Cancel action", "操作を中止");
                case "Codex 当前登录": return Pick(text, "Current Codex login", "Codex の現在のログイン");
                case "当前读取：已绑定账号": return Pick(text, "Reading: bound accounts", "読み取り元：連携済みアカウント");
                case "当前读取：Codex 当前登录": return Pick(text, "Reading: current Codex login", "読み取り元：Codex の現在のログイン");
                case "正在取消…": return Pick(text, "Cancelling…", "中止中…");
                case "请在官方网页完成登录，然后回到这里核对账号。": return Pick(text, "Sign in on the official website, then check your account here.", "公式サイトでログインしてから、ここでアカウントを確認してください。");
                case "正在检查…": return Pick(text, "Checking…", "確認中…");
                case "暂不能再次检查额度，请稍后再试。": return Pick(text, "Quota cannot be checked again yet. Try shortly.", "まだ利用枠を再確認できません。少し待ってからお試しください。");
                case "本次未读到额度": return Pick(text, "Quota unavailable", "利用枠を取得できませんでした");
                case "未识别到可绑定账号。请选择 Codex 查询程序，或点击浏览器授权。": return Pick(text, "No account found. Select the Codex program, or use browser sign-in.", "アカウントが見つかりません。Codex プログラムを選択するか、ブラウザーで認証してください。");
                case "请先选择 Codex 查询程序，再识别当前登录或使用浏览器授权。": return Pick(text, "Select the Codex program first, then detect your login or use browser sign-in.", "先に Codex プログラムを選択してから、ログインの確認またはブラウザー認証を行ってください。");
                case "账号列表读取失败，请重新打开窗口。": return Pick(text, "Cannot read accounts. Reopen this window.", "アカウント一覧を読み込めません。ウィンドウを開き直してください。");
                case "选择账号位置的“当前登录”来绑定，或用浏览器授权其他账号。": return Pick(text, "Choose Current login in a slot, or sign in to another account in your browser.", "連携先の「現在のログイン」を選ぶか、ブラウザーで別のアカウントを認証してください。");
                case "绑定这个账号？请核对身份后确认，或取消。": return Pick(text, "Bind this account? Check the identity, then confirm or cancel.", "このアカウントを連携しますか？本人情報を確認し、確定またはキャンセルしてください。");
                case "账号已连接，正在检查额度…": return Pick(text, "Account bound. Checking quota…", "連携しました。利用枠を確認中…");
                case "已核对账号并读到额度。": return Pick(text, "Account verified and quota received.", "アカウントを確認し、利用枠を取得しました。");
                case "已使用 {0} 的额度读数。": return Pick(text, "Used the quota reading from {0}.", "{0} の利用枠データを使用しました。");
                case "等待读数…": return Pick(text, "Waiting for quota…", "利用枠の取得待ち…");
                case "选择当前登录，或通过浏览器授权。已有绑定可在这里更换。": return Pick(text, "Use the current login or browser sign-in. You can change existing bindings here.", "現在のログインまたはブラウザー認証を選択してください。既存の連携もここで変更できます。");
                case "待确认": return Pick(text, "Awaiting confirmation", "確認待ち");
                case "已绑定": return Pick(text, "Bound", "連携済み");
                case "操作已取消。": return Pick(text, "Action cancelled.", "操作を中止しました。");
                case "连接超时，请重试。": return Pick(text, "Connection timed out. Try again.", "接続がタイムアウトしました。再試行してください。");
                case "账号身份变化，已停止读取。": return Pick(text, "Account identity changed. Reading stopped.", "アカウントの本人情報が変わったため、読み取りを停止しました。");
                case "这个账号已在另一处连接，请选择另一个。": return Pick(text, "This account is already bound to another slot.", "このアカウントは別の位置に連携済みです。");
                case "另一个连接操作正在进行，请稍后重试。": return Pick(text, "Another account action is running. Try again shortly.", "別の連携操作を実行中です。しばらくしてから再試行してください。");
                case "请先连接此账号。": return Pick(text, "Bind this account first.", "先にこのアカウントを連携してください。");
                case "Windows 凭据库不可用，已停止连接。": return Pick(text, "Windows credential storage is unavailable. Binding stopped.", "Windows 資格情報ストアを利用できないため、連携を停止しました。");
                case "连接失败，请重试。": return Pick(text, "Connection failed. Try again.", "接続に失敗しました。再試行してください。");
                case "{0} 天": return Pick(text, "{0} days", "{0} 日");
                case "{0} 小时": return Pick(text, "{0} hours", "{0} 時間");
                case "{0}剩余 {1}%": return Pick(text, "{0}: {1}% remaining", "{0}：残り {1}%");
                case "暂无额度窗口数据": return Pick(text, "No quota data yet", "利用枠データがありません");
                case "登录地址不可信，已取消。": return Pick(text, "Untrusted sign-in address. Cancelled.", "信頼できないログイン先のため中止しました。");
                case "无法打开官方登录页，请重试。": return Pick(text, "Cannot open the official sign-in page. Try again.", "公式ログインページを開けません。再試行してください。");
                default: return L.T(text);
            }
        }
    }

    internal sealed class ConnectedIdentity
    {
        public string userId;
        public string accountId;
        public string emailMask;
        public string plan;
    }

    internal enum AccountSlotState { Empty, Bound, Pending, Error }

    internal sealed class AccountSlotCard : UiCard
    {
        private AccountSlotState state;

        internal AccountSlotState State
        {
            get { return state; }
            set
            {
                if (value == state) return;
                state = value;
                string description = state == AccountSlotState.Bound ? "已绑定" : state == AccountSlotState.Pending ? "待确认" :
                    state == AccountSlotState.Error ? "账号读取异常" : "未绑定";
                AccessibleDescription = AccountText.T(description);
                Invalidate();
            }
        }

        private Color Indicator
        {
            get
            {
                if (state == AccountSlotState.Error) return UiTheme.Dark ? Color.FromArgb(244, 138, 148) : Color.FromArgb(160, 52, 66);
                if (state == AccountSlotState.Pending) return UiTheme.Dark ? Color.FromArgb(238, 193, 113) : Color.FromArgb(147, 92, 25);
                return UiTheme.AccountColor(AccountSlot);
            }
        }

        internal override Color SurfaceColor
        {
            get { return state == AccountSlotState.Empty || AccountSlot != null ? base.SurfaceColor : UiTheme.Blend(UiTheme.Surface, Indicator, UiTheme.Dark ? 24 : 16); }
        }
        protected override Color BorderColor
        {
            get { return state == AccountSlotState.Empty || AccountSlot != null ? base.BorderColor : UiTheme.Blend(UiTheme.Border, Indicator, 165); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (state == AccountSlotState.Empty) return;
            float s = UiTheme.DpiScaleOf(this);
            int iconSize = UiTheme.S(16, s);
            int x = ClientSize.Width - UiTheme.S(34, s), y = UiTheme.S(20, s);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(Indicator, Math.Max(1.3f, 1.5f * s)))
            {
                e.Graphics.DrawEllipse(pen, x, y, iconSize, iconSize);
                if (state == AccountSlotState.Bound)
                    e.Graphics.DrawLines(pen, new[] { new Point(x + UiTheme.S(4, s), y + UiTheme.S(8, s)), new Point(x + UiTheme.S(7, s), y + UiTheme.S(11, s)), new Point(x + UiTheme.S(12, s), y + UiTheme.S(5, s)) });
                else if (state == AccountSlotState.Error)
                {
                    e.Graphics.DrawLine(pen, x + UiTheme.S(8, s), y + UiTheme.S(4, s), x + UiTheme.S(8, s), y + UiTheme.S(9, s));
                    e.Graphics.DrawLine(pen, x + UiTheme.S(8, s), y + UiTheme.S(11, s), x + UiTheme.S(8, s), y + UiTheme.S(13, s));
                }
                else
                {
                    e.Graphics.DrawLine(pen, x + UiTheme.S(8, s), y + UiTheme.S(4, s), x + UiTheme.S(8, s), y + UiTheme.S(8, s));
                    e.Graphics.DrawLine(pen, x + UiTheme.S(8, s), y + UiTheme.S(8, s), x + UiTheme.S(11, s), y + UiTheme.S(9, s));
                }
            }
        }
    }

    internal sealed class ConnectedSlot
    {
        public string slot;
        public bool connected;
        public bool pending;
        public string emailMask;
        public string plan;
        public ConnectedIdentity identity;
        public ConnectedIdentity candidateIdentity;
        public string candidateSource;
        public string source;
        public long confirmedAt;

        // The binding dialog edits candidate fields locally, never the controller's slots.
        internal ConnectedSlot Copy() { return (ConnectedSlot)MemberwiseClone(); }
    }

    internal sealed class ConnectionReply
    {
        public string @event;
        public bool planFromBinding, genericPro;
        public bool ok;
        public string slot;
        public string code;
        public string failedPhase, failedMethod;
        public int? rpcCode;
        public string error;
        public string authUrl;
        public string source;
        public ConnectedIdentity identity;
        public ConnectedSlot[] accounts;
        public WindowInfo primary;
        public WindowInfo secondary;
        public WindowInfo additional;
        public ResetCreditsInfo resetCredits;
        public double at;
        public long confirmedAt;
    }

    // Only non-secret, masked observations from this window; never serialize raw RPC output.
    internal sealed class ConnectionObservation
    {
        public string slot;
        public bool connected;
        public string emailMask;
        public string plan;
        public string code;
        public string checkedAt;
        public WindowInfo primary;
        public WindowInfo secondary;
    }

    internal sealed class AccountConnectionForm : UiWindow
    {
        private static readonly string[] SlotNames = new string[] { "a", "b", "c", "d", "e" };
        private int LayoutGap { get { return S(14); } }
        private int CardInset { get { return S(14); } }
        private int ControlHeight { get { return S(38); } }
        private int LabelHeight { get { return S(24); } }
        private int CardTitleHeight { get { return S(28); } }
        private int GuideLeft { get { return S(28); } }
        private int fittedHeight, lastCardsHeight = -1;
        private bool adjustingLayout;
        private string nodeExe;
        private readonly AccountQueryRuntime queryRuntime;
        private readonly Func<string, bool> requestQuota;
        private readonly SettingsAccount[] latestQuota = new SettingsAccount[5];
        private readonly string script, reportPath;
        private string codexExe;
        internal event EventHandler LocateRequested, RetryBindingsRequested, FeedbackRequested;
        internal FeedbackJournal Feedback;
        private string bindingReadError;
        internal event EventHandler BindingChanged, CandidatesChanged;
        internal event Action<string> BindingInvalidated;
        private readonly Label modeLabel;
        private readonly Button locateButton;
        private readonly Button discoverButton;
        private readonly Button[] currentButtons = new Button[5];
        private readonly Panel accountList;
        private readonly Label[] identityLabels = new Label[5];
        private readonly Label[] quotaLabels = new Label[5];
        private readonly Button[] connectButtons = new Button[5];
        private readonly Button[] checkButtons = new Button[5];
        private readonly Button[] unbindButtons = new Button[5];
        internal bool InitialSetup { get; set; }
        private ConnectedIdentity discoveredIdentity;
        private readonly Button[] confirmButtons = new Button[5];
        private readonly Button[] cancelButtons = new Button[5];
        private readonly ConnectedSlot[] slots = new ConnectedSlot[5];
        private readonly ConnectionObservation[] observations = new ConnectionObservation[5];
        private readonly bool[] failedBinding = new bool[5];
        private readonly string[] quotaErrors = new string[5];
        private readonly Label status;
        private readonly Label hint;
        private readonly Button cancelWork;
        private readonly object processGate = new object();
        private Process activeProcess;
        private bool busy, closeWhenIdle;
        private int sharedQuotaIndex = -1;
        private DateTime sharedQuotaBaseline;
        private bool listingAccounts, readOnlyOperation, sharedBindings, waitingForBindings;
        private ConnectedSlot[] displayedBindings;
        internal bool BindingListDirty { get; private set; }
        private bool arrangingAccounts, layoutQueued;
        private volatile bool cancellationRequested, operationStarted;
        private string expectedBindingKey, queryVerifiedPlan, afterListMessage;
        private bool exiting;

        internal static bool HasBindingStore()
        {
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            // Inaccessible storage is not an empty account list.
            if (String.IsNullOrEmpty(local)) return true;
            try { File.GetAttributes(Path.Combine(local, "CodexQuotaTray", "accounts", "accounts.json")); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return true; }
        }

        internal AccountConnectionForm(string node, string codex, string dataDir, IEnumerable<SettingsAccount> knownAccounts = null,
            AccountQueryRuntime runtime = null, Func<string, bool> requestQuota = null)
        {
            nodeExe = node;
            codexExe = codex;
            queryRuntime = runtime;
            this.requestQuota = requestQuota;
            script = EnsureScript(dataDir);
            reportPath = Path.Combine(dataDir, "account-status.json");
            if (knownAccounts != null)
                foreach (SettingsAccount account in knownAccounts)
                {
                    int index = Array.IndexOf(SlotNames, account.Slot);
                    if (index < 0) continue;
                    latestQuota[index] = account;
                }
            Text = AccountText.T("账号绑定");
            Font = UiTheme.UiFont(10.5f);
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(760), S(600));
            int availableHeight = Screen.FromPoint(Cursor.Position).WorkingArea.Height;
            if (Height > availableHeight) Height = availableHeight;
            MinimumSize = new Size(S(760), Math.Min(S(500), availableHeight));
            modeLabel = new UiLabel();
            UpdateReadingMode();
            modeLabel.SetBounds(GuideLeft, ScaledCaptionHeight + S(12), Math.Max(1, ClientSize.Width - GuideLeft * 2), S(30));
            modeLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(modeLabel);
            accountList = new UiPanel();
            accountList.AutoScroll = true;
            accountList.SetBounds(S(16), ScaledCaptionHeight + S(52), Math.Max(1, ClientSize.Width - S(32)), ClientSize.Height - ScaledCaptionHeight - S(216));
            accountList.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(accountList);
            for (int i = 0; i < SlotNames.Length; i++)
            {
                int index = i;
                string slot = SlotNames[i];
                slots[i] = new ConnectedSlot { slot = slot };
                observations[i] = new ConnectionObservation { slot = slot, code = "not_connected" };
                GroupBox box = new AccountSlotCard();
                box.Text = AccountText.F("账号 {0}", (i + 1).ToString());
                box.SetBounds(S(12), i * (ControlHeight + LayoutGap), Math.Max(1, accountList.ClientSize.Width - S(24)), ControlHeight);
                box.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                accountList.Controls.Add(box);
                Label who = new UiLabel();
                who.AutoEllipsis = true;
                who.TextChanged += delegate { who.AccessibleName = who.Text; };
                who.SetBounds(CardInset, CardInset + CardTitleHeight, Math.Max(1, box.ClientSize.Width - CardInset * 2), LabelHeight);
                box.Controls.Add(who);
                identityLabels[i] = who;
                Label quota = new UiLabel();
                quota.SetBounds(CardInset, CardInset + CardTitleHeight + LabelHeight + LayoutGap, Math.Max(1, box.ClientSize.Width - CardInset * 2), LabelHeight);
                quota.Visible = false;
                box.Controls.Add(quota);
                quotaLabels[i] = quota;
                currentButtons[i] = AddButton(box, AccountText.T("使用 Codex 当前账号"), CardInset, delegate { Run("bind-current", index); });
                ((UiButton)currentButtons[i]).Accent = true;
                connectButtons[i] = AddButton(box, AccountText.T("通过浏览器绑定"), CardInset, delegate { Run("login", index); });
                checkButtons[i] = AddButton(box, AccountText.T("检查额度"), CardInset, delegate { Run("query", index); });
                unbindButtons[i] = AddButton(box, AccountText.T("取消绑定"), CardInset, delegate { ConfirmUnbind(index); });
                ((UiButton)unbindButtons[i]).Danger = true;
                unbindButtons[i].SetBounds(CardInset, 0, 1, ControlHeight);
                confirmButtons[i] = AddButton(box, AccountText.T("确认绑定"), CardInset, delegate { Run("confirm", index); });
                cancelButtons[i] = AddButton(box, AccountText.T("取消"), CardInset, delegate { Run("cancel", index); });
                connectButtons[i].SetBounds(CardInset, 0, 1, ControlHeight); ((UiButton)connectButtons[i]).Accent = false;
                checkButtons[i].SetBounds(CardInset, 0, 1, ControlHeight);
                confirmButtons[i].SetBounds(CardInset, 0, 1, ControlHeight); ((UiButton)confirmButtons[i]).Accent = true;
                cancelButtons[i].SetBounds(CardInset, 0, 1, ControlHeight);
                who.Anchor = quota.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                checkButtons[i].Anchor = AnchorStyles.Top | AnchorStyles.Left;
            }
            locateButton = new UiButton();
            locateButton.Text = AccountText.T("Codex 查询程序…");
            locateButton.SetBounds(GuideLeft, 0, 1, ControlHeight);
            locateButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            locateButton.Click += delegate { if (!busy && LocateRequested != null) LocateRequested(this, EventArgs.Empty); };
            Controls.Add(locateButton);
            discoverButton = new UiButton();
            discoverButton.Text = AccountText.T("识别当前登录");
            discoverButton.SetBounds(GuideLeft, 0, 1, ControlHeight);
            discoverButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            discoverButton.Click += delegate {
                if (!waitingForBindings) { if (NoBindingOrCandidate()) Run("bind-current", 0); else Run("discover", -1); return; }
                if (busy || bindingReadError == null) return;
                bindingReadError = null;
                status.Text = "";
                if (sharedBindings && RetryBindingsRequested != null)
                {
                    SyncBindings(null, null);
                    RetryBindingsRequested(this, EventArgs.Empty);
                }
                else { waitingForBindings = false; Run("list", -1); }
            };
            Controls.Add(discoverButton);
            status = new UiLabel();
            status.SetBounds(GuideLeft, 0, 1, 1);
            status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(status);
            hint = new UiLabel();
            hint.UseMnemonic = false;
            hint.ForeColor = UiTheme.Muted;
            hint.UseCompatibleTextRendering = true;
            hint.Text = AccountText.T("推荐使用「通过浏览器绑定」。授权后回到这里核对账号。") + "\n" +
                AccountText.T("切换或退出 Codex 当前登录，可能导致额度读取失败。");
            hint.SetBounds(GuideLeft, 0, 1, 1);
            hint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(hint);
            cancelWork = new UiButton();
            cancelWork.Text = AccountText.T("取消操作");
            cancelWork.SetBounds(GuideLeft, 0, 1, ControlHeight);
            cancelWork.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            ((UiButton)cancelWork).Danger = true;
            cancelWork.Click += delegate {
                if (busy) RequestCancellation();
                else if (waitingForBindings && FeedbackRequested != null) FeedbackRequested(this, EventArgs.Empty);
            };
            Controls.Add(cancelWork);
            SizeChanged += delegate { if (!adjustingLayout) QueueLayout(); };
            Load += delegate {
                ActiveControl = NoBindingOrCandidate() ? discoverButton : locateButton;
                accountList.AutoScrollPosition = Point.Empty;
                fittedHeight = 0;
                UpdateButtons();
            };
            Shown += delegate {
                if (!sharedBindings && HasBindingStore()) Run("list", -1);
            };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!busy) return;
                if (readOnlyOperation)
                {
                    // No commit to reconcile. Detach immediately even if another query owns the gate.
                    cancellationRequested = true;
                    ThreadPool.QueueUserWorkItem(delegate { SignalCancellation(); });
                    return;
                }
                e.Cancel = true;
                closeWhenIdle = true;
                RequestCancellation();
            };
            UpdateButtons();
            UiTheme.Hook(this);
        }

        private Button AddButton(Control parent, string text, int x, EventHandler click)
        {
            Button b = new UiButton();
            b.Text = text;
            b.SetBounds(x, 0, 110, ControlHeight);
            b.AutoSize = false;
            b.Click += click;
            parent.Controls.Add(b);
            return b;
        }

        private void ConfirmUnbind(int index)
        {
            if (busy || index < 0 || index >= slots.Length || slots[index] == null || !slots[index].connected) return;
            string message = AccountText.T("取消绑定这个账号？该位置会空出来，之后可以绑定别的账号。");
            if (MessageBox.Show(this, message, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            Run("unbind", index);
        }

        private void QueueLayout()
        {
            if (arrangingAccounts || layoutQueued || !IsHandleCreated) return;
            layoutQueued = true;
            // WinForms may still be scaling children when SizeChanged fires.
            BeginInvoke((MethodInvoker)delegate
            {
                layoutQueued = false;
                if (!IsDisposed) UpdateButtons();
            });
        }

        private void UpdateButtons()
        {
            if (arrangingAccounts) return;
            arrangingAccounts = true;
            try { ArrangeAccounts(); }
            finally { arrangingAccounts = false; }
        }

        private static void SetBoundsIfChanged(Control control, int x, int y, int width, int height)
        {
            if (control.Left != x || control.Top != y || control.Width != width || control.Height != height)
                control.SetBounds(x, y, width, height);
        }
        private static void SetTextIfChanged(Control control, string text)
        {
            if (control.Text != text) control.Text = text;
        }
        private static void SetVisibleIfChanged(Control control, bool visible)
        {
            // Visible also reflects the parent. While opening, false does not tell us
            // whether the child itself is hidden.
            if (!visible || control.Visible != visible) control.Visible = visible;
        }
        private void ArrangeAccounts()
        {
            adjustingLayout = true;
            SuspendLayout();
            accountList.SuspendLayout();
            try
            {
            int scrollY = accountList.AutoScrollPosition.Y;
            int y = 0;
            int currentSlot = CurrentAccountTarget();
            int cardGap = S(4), cardTail = S(8);
            for (int i = 0; i < SlotNames.Length; i++)
            {
                ConnectedSlot slot = slots[i];
                bool pending = slot.pending;
                bool showCurrent = !pending && i == currentSlot;
                bool hasIdentity = !String.IsNullOrEmpty(identityLabels[i].Text);
                bool hasQuota = !pending && !String.IsNullOrEmpty(quotaLabels[i].Text);
                AccountSlotCard card = (AccountSlotCard)connectButtons[i].Parent;
                card.AccountSlot = slot.connected ? slot.slot : null;
                card.State = pending ? AccountSlotState.Pending :
                    failedBinding[i] ? AccountSlotState.Error :
                    slot.connected ? AccountSlotState.Bound : AccountSlotState.Empty;

                SetVisibleIfChanged(identityLabels[i], hasIdentity);
                int quotaTop = CardInset + CardTitleHeight + (hasIdentity ? LabelHeight : 0) + cardGap;
                if (quotaLabels[i].Top != quotaTop) quotaLabels[i].Top = quotaTop;
                SetVisibleIfChanged(quotaLabels[i], hasQuota);
                int buttonY = CardInset + CardTitleHeight + (hasIdentity ? LabelHeight : 0) + (hasQuota ? LabelHeight + cardGap : 0) + cardTail;
                int cardH = (card.State == AccountSlotState.Empty && !showCurrent)
                    ? (CardInset * 2 + ControlHeight)
                    : (buttonY + ControlHeight + CardInset);
                if (card.State == AccountSlotState.Empty && !showCurrent) buttonY = CardInset;
                SetBoundsIfChanged(card, CardInset, scrollY + y, card.Width, cardH);
                y += cardH + LayoutGap;

                SetTextIfChanged(connectButtons[i], AccountText.T(slot.connected ? "更换账号" : "通过浏览器绑定"));
                SetVisibleIfChanged(currentButtons[i], showCurrent);
                currentButtons[i].Enabled = showCurrent && !busy;
                SetVisibleIfChanged(connectButtons[i], !pending);
                connectButtons[i].Enabled = !busy && !pending;
                SetVisibleIfChanged(checkButtons[i], slot.connected && !pending);
                checkButtons[i].Enabled = !busy && sharedQuotaIndex < 0 && slot.connected && !pending;
                SetVisibleIfChanged(unbindButtons[i], slot.connected && !pending);
                unbindButtons[i].Enabled = !busy && slot.connected && !pending;
                SetVisibleIfChanged(confirmButtons[i], pending);
                SetVisibleIfChanged(cancelButtons[i], pending);
                confirmButtons[i].Enabled = cancelButtons[i].Enabled = !busy && pending;

                int left = CardInset;
                if (showCurrent) left = PlaceAction(currentButtons[i], left, buttonY);
                if (pending)
                {
                    left = PlaceAction(confirmButtons[i], left, buttonY);
                    PlaceAction(cancelButtons[i], left, buttonY);
                }
                else
                {
                    if (slot.connected) left = PlaceAction(checkButtons[i], left, buttonY);
                    left = PlaceAction(connectButtons[i], left, buttonY);
                    // 取消绑定单独靠右，和左侧“检查额度／更换账号”分开。
                    if (slot.connected) RightAlignAction(unbindButtons[i], card, buttonY);
                }
            }
            bool retry = waitingForBindings && bindingReadError != null && !busy;
            bool feedback = retry && FeedbackRequested != null;
            if (((UiButton)cancelWork).Danger == feedback) ((UiButton)cancelWork).Danger = !feedback;
            SetTextIfChanged(cancelWork, AccountText.T(feedback ? "问题反馈" : "取消操作"));
            SetVisibleIfChanged(cancelWork, feedback || (busy && !listingAccounts));
            cancelWork.Enabled = feedback || (busy && !listingAccounts && !cancellationRequested);
            SetTextIfChanged(discoverButton, AccountText.T(retry ? "重试读取" : NoBindingOrCandidate() ? "识别当前登录" : "刷新当前账号"));
            accountList.Enabled = !waitingForBindings && !listingAccounts;
            discoverButton.Enabled = !busy && (!waitingForBindings || retry);
            locateButton.Enabled = !busy;
            LayoutFooter(y - LayoutGap);
            // 卡片左右各留 CardInset；出现竖向滚动条时把滚动条宽度扣掉，
            // 否则右侧会被滚动条吞掉一截，看起来左右不等宽。
            int scrollbar = accountList.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
            int listWidth = Math.Max(1, accountList.ClientSize.Width - 2 * CardInset - scrollbar);
            for (int i = 0; i < SlotNames.Length; i++)
            {
                AccountSlotCard card = (AccountSlotCard)connectButtons[i].Parent;
                SetBoundsIfChanged(card, CardInset, card.Top, listWidth, card.Height);
                int labelWidth = Math.Max(1, card.ClientSize.Width - 2 * CardInset);
                SetBoundsIfChanged(identityLabels[i], CardInset, CardInset + CardTitleHeight, labelWidth, LabelHeight);
                SetBoundsIfChanged(quotaLabels[i], CardInset, quotaLabels[i].Top, labelWidth, LabelHeight);
                if (card.State == AccountSlotState.Empty && i != currentSlot)
                {
                    int emptyLeft = card.ClientSize.Width - CardInset - ActionWidth(connectButtons[i].Text, connectButtons[i].Font, UiScale);
                    if (connectButtons[i].Left != emptyLeft) connectButtons[i].Left = emptyLeft;
                }
                // 用状态判断而不是 Visible：窗口尚未显示时 Visible 恒为 false，
                // 会漏掉这次真正对齐的机会。
                if (slots[i].connected && !slots[i].pending) RightAlignAction(unbindButtons[i], card, unbindButtons[i].Top);
            }
            }
            finally
            {
                accountList.ResumeLayout(false);
                ResumeLayout(false);
                adjustingLayout = false;
            }
        }

        private int PlaceAction(Button button, int left, int top)
        {
            // Content width, matching the 1.8.19 layout rule. A shared maximum width
            // overflowed the card once a fourth action (取消绑定) joined the row.
            int width = ActionWidth(button.Text, button.Font, UiScale);
            SetBoundsIfChanged(button, left, top, width, ControlHeight);
            return left + width + LayoutGap;
        }

        private void RightAlignAction(Button button, Control card, int top)
        {
            int width = ActionWidth(button.Text, button.Font, UiScale);
            SetBoundsIfChanged(button, Math.Max(CardInset, card.ClientSize.Width - CardInset - width), top, width, ControlHeight);
        }

        private bool NoBindingOrCandidate()
        {
            foreach (ConnectedSlot slot in slots)
                if (slot.connected || slot.pending) return false;
            return true;
        }

        private int CurrentAccountTarget()
        {
            if (discoveredIdentity == null || String.IsNullOrEmpty(discoveredIdentity.userId)) return -1;
            int empty = -1, previous = -1, sameUser = -1;
            for (int i = 0; i < slots.Length; i++)
            {
                ConnectedSlot slot = slots[i];
                if (slot.pending) return -1;
                bool replaceable = slot.connected && slot.source == "current" && failedBinding[i];
                if (slot.connected && slot.identity != null &&
                    String.Equals(slot.identity.userId, discoveredIdentity.userId, StringComparison.Ordinal))
                {
                    // A workspace change must be confirmed in this exact slot.
                    // Still inspect the other slots for pending or duplicate identities.
                    if (!replaceable || sameUser >= 0 || !HasIdentity(slot.identity) ||
                        !HasIdentity(discoveredIdentity) || SameIdentity(slot.identity, discoveredIdentity)) return -1;
                    sameUser = i;
                }
                if (empty < 0 && !slot.connected) empty = i;
                if (previous < 0 && replaceable) previous = i;
            }
            if (sameUser >= 0) return sameUser;
            return previous >= 0 ? previous : empty;
        }

        private void LayoutFooter(int cardsHeight)
        {
            int listTop = ScaledCaptionHeight + S(52);
            int rowWidth = Math.Max(1, ClientSize.Width - 2 * GuideLeft);
            SetVisibleIfChanged(status, !String.IsNullOrWhiteSpace(status.Text));
            int statusHeight = String.IsNullOrWhiteSpace(status.Text) ? 0 :
                TextRenderer.MeasureText(status.Text, status.Font, new Size(rowWidth, Int32.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            int hintHeight = hint.GetPreferredSize(new Size(rowWidth, 0)).Height;
            // 底部留出与左右一致的边距：提示文字不再贴着窗口下沿。
            int footerHeight = ControlHeight + LayoutGap + (statusHeight == 0 ? 0 : LayoutGap + statusHeight) + LayoutGap + hintHeight + GuideLeft;
            if ((!Visible || !busy || cardsHeight != lastCardsHeight) && (fittedHeight == 0 || fittedHeight == ClientSize.Height))
            {
                Rectangle work = (IsHandleCreated ? Screen.FromHandle(Handle) : Screen.FromPoint(Cursor.Position)).WorkingArea;
                int desired = listTop + cardsHeight + LayoutGap + footerHeight;
                int targetHeight = Math.Min(work.Height, Math.Max(MinimumSize.Height, desired));
                if (ClientSize.Height != targetHeight)
                {
                    // UiWindow handles WM_NCCALCSIZE itself, so the live window is all client area.
                    // Form.ClientSize's setter still adds the standard resize frame to both dimensions.
                    if (IsHandleCreated) Height = targetHeight;
                    else ClientSize = new Size(ClientSize.Width, targetHeight);
                    if (Visible && Bottom > work.Bottom) Top = Math.Max(work.Top, work.Bottom - Height);
                }
                fittedHeight = ClientSize.Height;
                lastCardsHeight = cardsHeight;
            }

            int firstY = ClientSize.Height - footerHeight;
            int width = Math.Max(ActionWidth(locateButton.Text, locateButton.Font, UiScale),
                Math.Max(ActionWidth(discoverButton.Text, discoverButton.Font, UiScale), ActionWidth(cancelWork.Text, cancelWork.Font, UiScale)));
            SetBoundsIfChanged(locateButton, GuideLeft, firstY, width, ControlHeight);
            SetBoundsIfChanged(discoverButton, GuideLeft + width + LayoutGap, firstY, width, ControlHeight);
            SetBoundsIfChanged(cancelWork, GuideLeft + 2 * (width + LayoutGap), firstY, width, ControlHeight);
            SetBoundsIfChanged(status, GuideLeft, firstY + ControlHeight + LayoutGap, rowWidth, statusHeight);
            SetBoundsIfChanged(hint, GuideLeft, status.Bottom + LayoutGap, rowWidth, hintHeight);
            SetBoundsIfChanged(modeLabel, GuideLeft, ScaledCaptionHeight + S(12), rowWidth, S(30));
            SetBoundsIfChanged(accountList, S(16), listTop, Math.Max(1, ClientSize.Width - S(32)), Math.Max(S(80), firstY - LayoutGap - listTop));
        }

        private static int ActionWidth(string label, Font font, float scale = 1f)
        {
            int text = TextRenderer.MeasureText(label, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            return Math.Max(UiTheme.S(120, scale), text + UiTheme.S(24, scale));
        }

        internal void SetCodexPath(string path, string node)
        {
            if (busy) throw new InvalidOperationException("Account operation in progress");
            codexExe = path;
            nodeExe = node;
            if (queryRuntime != null) queryRuntime.Configure(path, node);
            discoveredIdentity = null;
            status.Text = "";
            UpdateReadingMode();
            if (!sharedBindings && HasBindingStore()) Run("list", -1); else UpdateButtons();
        }

        internal void SyncBindings(ConnectedSlot[] snapshot, string discoveryError)
        {
            sharedBindings = true;
            if (busy || BindingListDirty) return;
            bindingReadError = discoveryError;
            if (snapshot == null)
            {
                waitingForBindings = true;
                modeLabel.Name = "account-binding-mode";
                modeLabel.ForeColor = discoveryError == null ? UiTheme.TextColor : UiTheme.WarningText;
                modeLabel.Text = L.T(discoveryError ?? "正在读取本地绑定…");
                UpdateButtons();
                return;
            }
            if (!waitingForBindings && ReferenceEquals(snapshot, displayedBindings)) return;
            displayedBindings = snapshot;
            waitingForBindings = false;
            ApplyList(snapshot);
            UpdateButtons();
        }

        private void UpdateReadingMode()
        {
            if (waitingForBindings || listingAccounts)
            {
                modeLabel.Text = L.T(bindingReadError ?? "正在读取本地绑定…");
                return;
            }
            bool connected = false, usesCurrentLogin = false;
            foreach (ConnectedSlot slot in slots)
            {
                if (slot == null || !slot.connected) continue;
                connected = true;
                usesCurrentLogin |= slot.source == "current";
            }
            bool helperMissing = queryRuntime == null ? String.IsNullOrEmpty(codexExe) || !File.Exists(codexExe)
                : !queryRuntime.HasKnownHelper;
            bool warn = helperMissing && (!connected || usesCurrentLogin);
            modeLabel.Name = warn ? "account-status-warning" : "account-binding-mode";
            modeLabel.ForeColor = warn ? UiTheme.WarningText : UiTheme.TextColor;
            if (warn)
            {
                modeLabel.Text = L.T("未识别到 Codex") + "  ·  " +
                    (connected ? AccountText.T("当前读取：已绑定账号") : L.T("未绑定任何账号"));
                return;
            }
            modeLabel.Text = discoveredIdentity != null
                ? AccountText.T("Codex 当前登录") + "  ·  " + SafeEmailMask(discoveredIdentity.emailMask) + "  ·  " + PlanNames.Title(discoveredIdentity.plan)
                : connected ? AccountText.T("当前读取：已绑定账号") : L.T("未绑定任何账号");
        }

        private void Post(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        private void RequestCancellation()
        {
            cancellationRequested = true;
            status.Text = AccountText.T("正在取消…");
            UpdateButtons();
            SignalCancellation();
        }

        private void SignalCancellation()
        {
            lock (processGate)
            {
                if (activeProcess != null)
                {
                    try { activeProcess.StandardInput.WriteLine("{\"action\":\"cancel\"}"); activeProcess.StandardInput.Flush(); } catch { }
                }
            }
        }

        internal void StopForExit()
        {
            Process owned;
            lock (processGate)
            {
                if (exiting) return;
                exiting = true;
                cancellationRequested = true;
                owned = activeProcess;
            }
            if (owned == null) return;
            // Let the tray close immediately while this one owned operation finishes cancellation.
            var drain = new Thread((ThreadStart)delegate
            {
                try
                {
                    try { owned.StandardInput.WriteLine("{\"action\":\"cancel\"}"); owned.StandardInput.Flush(); } catch { }
                    if (owned.WaitForExit(3000) || owned.HasExited) return;
                    var stop = new ProcessStartInfo("taskkill.exe", "/PID " + owned.Id + " /T /F");
                    stop.UseShellExecute = false;
                    stop.CreateNoWindow = true;
                    using (Process killer = Process.Start(stop)) killer.WaitForExit(3000);
                }
                catch (InvalidOperationException) { } // The query worker already released the handle.
                catch (Exception) { }
            });
            drain.Name = "Account shutdown";
            drain.Start();
        }

        private void Run(string command, int index)
        {
            if (busy || IsDisposed || waitingForBindings) return;
            if (command == "query" && requestQuota != null)
            {
                if (index < 0 || index >= slots.Length || !slots[index].connected || slots[index].pending || sharedQuotaIndex >= 0) return;
                sharedQuotaIndex = index;
                sharedQuotaBaseline = latestQuota[index] == null ? DateTime.MinValue : latestQuota[index].LastSuccess;
                status.Text = AccountText.T("正在检查…");
                UpdateButtons();
                if (!requestQuota(SlotNames[index]) && sharedQuotaIndex == index)
                {
                    sharedQuotaIndex = -1;
                    status.Text = AccountText.T("暂不能再次检查额度，请稍后再试。");
                    UpdateButtons();
                }
                return;
            }
            if (queryRuntime == null && NeedsQueryHelper(command) && (String.IsNullOrEmpty(codexExe) || !File.Exists(codexExe)))
            {
                if (Feedback != null) Feedback.Record(command, index < 0 ? "" : SlotNames[index], false, "missing_environment", 0, "prepare");
                status.Text = ConnectionError("missing_environment");
                UpdateButtons();
                return;
            }
            sharedQuotaIndex = -1;
            busy = true;
            listingAccounts = command == "list";
            readOnlyOperation = listingAccounts || command == "discover" || command == "query";
            if (listingAccounts) UpdateReadingMode();
            operationStarted = false;
            cancellationRequested = false;
            if (command != "list")
                SetTextIfChanged(status, AccountText.T(command == "login" ? "请在官方网页完成登录，然后回到这里核对账号。" : "正在检查…"));
            UpdateButtons();
            string slot = index < 0 ? "" : SlotNames[index];
            ConnectedIdentity expected = index < 0 ? null :
                command == "confirm" || command == "cancel" ? slots[index].candidateIdentity : slots[index].identity;
            bool verifyWrite = command == "confirm" || command == "cancel" || command == "unbind";
            expectedBindingKey = verifyWrite && HasIdentity(expected) ? QuotaReminderHistory.IdentityKey(expected) : null;
            // Standalone checks have no shared controller. Snapshot only this
            // binding's last successful plan before handing off to the worker.
            queryVerifiedPlan = command == "query" && index >= 0 && MatchesBinding(slots[index], latestQuota[index])
                && latestQuota[index].LastSuccess != DateTime.MinValue ? PlanNames.Store(latestQuota[index].Plan) : null;
            if (queryVerifiedPlan == "unknown") queryVerifiedPlan = null;
            long previousConfirmation = command == "confirm" ? slots[index].confirmedAt : 0;
            ThreadPool.QueueUserWorkItem(delegate
            {
                var timer = Stopwatch.StartNew();
                ConnectionReply result = verifyWrite && expectedBindingKey == null ? Failure("identity_mismatch") : Execute(command, slot);
                if (command == "confirm" && operationStarted && !result.ok &&
                    (result.code == "cancelled" || result.code == "timeout" || result.code == "client_error"))
                {
                    if (Feedback != null) Feedback.Record("confirm-attempt", slot, false, result.code, timer.ElapsedMilliseconds);
                    result = RecoverConfirmation(result, slot, expected, previousConfirmation);
                }
                if (result.ok && (command == "confirm" || command == "query") && !SameIdentity(expected, result.identity))
                    result = Failure("identity_mismatch");
                if (result.ok && command == "query" && !ValidWindow(result.primary) && !ValidWindow(result.secondary))
                    result = Failure("no_quota_data");
                if (Feedback != null)
                {
                    if (command == "list") Feedback.RecordList(result, timer.ElapsedMilliseconds);
                    else Feedback.Record(command, slot, result.ok, result.code, timer.ElapsedMilliseconds,
                        result.failedPhase, command == "query" ? "manual" : null);
                }
                Post(delegate
                {
                    busy = false;
                    listingAccounts = false;
                    if (!readOnlyOperation && operationStarted && (result.ok || result.code == "timeout" ||
                        result.code == "cancelled" || result.code == "client_error" || result.code == "identity_mismatch"))
                        BindingListDirty = true;
                    // A successful confirmation has already committed, even if the user closed the window.
                    if (result.ok && (command == "confirm" || command == "unbind"))
                    {
                        ApplyBindingChange(index, command, result);
                        if (closeWhenIdle) { Close(); return; }
                        if (command == "unbind" && !sharedBindings) { Run("list", -1); return; }
                        UpdateButtons();
                        return;
                    }
                    if (closeWhenIdle) { Close(); return; }
                    if (cancellationRequested && command != "list")
                    {
                        if (!sharedBindings || BindingListDirty) ReconcileCandidates();
                        else { status.Text = ""; UpdateButtons(); }
                        return;
                    }
                    if (cancellationRequested) result = Failure("cancelled");
                    if (!result.ok)
                    {
                        if (command == "query")
                        {
                            SetQuotaFailure(index, result.code);
                            SaveObservations();
                        }
                        string failure = result.code;
                        if (verifyWrite && (failure == "identity_mismatch" || failure == "no_candidate" || failure == "not_connected"))
                        {
                            afterListMessage = status.Text = ConnectionError(failure);
                            ReconcileCandidates();
                            return;
                        }
                        status.Text = (command == "discover" || command == "bind-current") &&
                            (failure == "identity_unavailable" || failure == "auth_failed")
                            ? AccountText.T("未识别到可绑定账号。请选择 Codex 查询程序，或点击浏览器授权。")
                            : command == "query" && failure == "auth_failed" ? L.T("当前绑定的登录不可用，请重新绑定账号。")
                            : ConnectionError(failure);
                        if (command == "discover") { discoveredIdentity = null; UpdateReadingMode(); }
                        if (command == "list")
                        {
                            waitingForBindings = true;
                            bindingReadError = "无法读取本地绑定，请手动刷新。";
                            UpdateReadingMode();
                        }
                        else if (BindingListDirty)
                        {
                            afterListMessage = status.Text;
                            ReconcileCandidates();
                            return;
                        }
                        UpdateButtons();
                        return;
                    }
                    if (command == "list")
                    {
                        BindingListDirty = waitingForBindings = false;
                        bindingReadError = null;
                        ApplyList(result.accounts);
                    }
                    else if (command == "discover")
                    {
                        discoveredIdentity = result.identity;
                        UpdateReadingMode();
                        status.Text = "";
                        if (InitialSetup && NoBindingOrCandidate())
                        {
                            Run("bind-current", 0);
                            return;
                        }
                    }
                    else if (result.@event == "candidate")
                    {
                        slots[index].pending = true;
                        slots[index].candidateSource = result.source;
                        slots[index].candidateIdentity = result.identity;
                        RenderSlot(index);
                        SaveObservations();
                        status.Text = AccountText.T("绑定这个账号？请核对身份后确认，或取消。");
                    }
                    else if (command == "cancel")
                    {
                        ReconcileCandidates();
                        return;
                    }
                    else if (command == "query")
                    {
                        string previousPlan = queryVerifiedPlan ?? expected.plan;
                        latestQuota[index] = new SettingsAccount {
                            IdentityKey = QuotaReminderHistory.IdentityKey(result.identity),
                            LastSuccess = DateTime.UtcNow,
                            Plan = (result.planFromBinding || result.genericPro) && !String.IsNullOrEmpty(previousPlan)
                                ? previousPlan : result.identity.plan,
                            Primary = result.primary, Secondary = result.secondary
                        };
                        failedBinding[index] = false;
                        quotaErrors[index] = null;
                        RenderSlot(index);
                        SaveObservations();
                        status.Text = AccountText.T("已核对账号并读到额度。");
                    }
                    UpdateButtons();
                });
            });
        }

        private void ReconcileCandidates()
        {
            if (!sharedBindings || CandidatesChanged == null) { Run("list", -1); return; }
            BindingListDirty = false;
            SyncBindings(null, null);
            CandidatesChanged(this, EventArgs.Empty);
        }

        private static bool HasIdentity(ConnectedIdentity identity)
        {
            return identity != null && !String.IsNullOrEmpty(identity.userId) && !String.IsNullOrEmpty(identity.accountId);
        }

        private static bool SameIdentity(ConnectedIdentity first, ConnectedIdentity second)
        {
            return HasIdentity(first) && second != null
                && first.userId == second.userId && first.accountId == second.accountId;
        }

        private ConnectionReply RecoverConfirmation(ConnectionReply failure, string slot, ConnectedIdentity expected, long previousConfirmation)
        {
            ConnectionReply listed;
            lock (AccountOperationGate.Sync) listed = ExecuteCore("list", "", true);
            if (listed.ok && listed.accounts != null)
                foreach (ConnectedSlot item in listed.accounts)
                    if (item != null && item.slot == slot && item.connected && !item.pending && item.confirmedAt > 0
                        && item.confirmedAt != previousConfirmation && SameIdentity(expected, item.identity))
                        return new ConnectionReply { ok = true, identity = item.identity, source = item.source, confirmedAt = item.confirmedAt };
            return failure;
        }

        private void ApplyBindingChange(int index, string command, ConnectionReply result)
        {
            bool confirmed = command == "confirm";
            bool changed = !confirmed || !SameIdentity(slots[index].identity, result.identity);
            slots[index] = new ConnectedSlot {
                slot = SlotNames[index], connected = confirmed, identity = result.identity,
                source = confirmed ? result.source ?? slots[index].candidateSource : null,
                confirmedAt = result.confirmedAt
            };
            latestQuota[index] = null;
            quotaErrors[index] = null;
            BindingListDirty = false;
            failedBinding[index] = false;
            RenderSlot(index);
            SaveObservations();
            UpdateReadingMode();
            status.Text = AccountText.T(confirmed ? "已绑定" : "已取消绑定。");
            if (changed && BindingInvalidated != null) BindingInvalidated(SlotNames[index]);
            if (BindingChanged != null) BindingChanged(this, EventArgs.Empty);
        }

        private static bool MatchesBinding(ConnectedSlot slot, SettingsAccount row)
        {
            return row != null && slot.connected && HasIdentity(slot.identity)
                && row.IdentityKey == QuotaReminderHistory.IdentityKey(slot.identity)
                && (slot.confirmedAt <= 0 || row.LastSuccess == DateTime.MinValue
                    || (row.LastSuccess.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds > slot.confirmedAt);
        }

        private static WindowInfo FreshWindow(SettingsAccount row, bool longWindow)
        {
            if (row == null || (row.Freshness != null && row.Freshness.ErrorFor(longWindow) != null)) return null;
            WindowInfo window = longWindow ? row.Secondary : row.Primary;
            return ValidWindow(window) ? window : null;
        }

        private static WindowInfo DisplayWindow(SettingsAccount row, bool longWindow)
        {
            if (row == null || row.ReadError == "identity_mismatch" || row.ReadError == "not_connected") return null;
            if (row.Freshness != null && row.Freshness.ErrorFor(longWindow) == "window_expired") return null;
            WindowInfo window = longWindow ? row.Secondary : row.Primary;
            return ValidWindow(window) && !MultiAccountController.WindowExpired(window, DateTime.UtcNow) ? window : null;
        }

        private static bool ShowQuotaError(SettingsAccount row)
        {
            return row != null && (row.ReadError == "identity_mismatch" || row.ReadError == "not_connected" ||
                (row.Failed && row.RefreshFailureCount >= MultiAccountController.RefreshFailureNoticeThreshold));
        }

        private void SetQuotaFailure(int index, string code)
        {
            failedBinding[index] = true;
            quotaErrors[index] = SafeCode(code);
            if (code == "identity_mismatch" || code == "not_connected") latestQuota[index] = null;
            RenderSlot(index);
        }

        internal void SyncQuotaRefresh(AccountRefreshStatus result, IEnumerable<SettingsAccount> rows)
        {
            if (IsDisposed) return;
            SettingsAccount selected = null;
            bool changed = false;
            if (rows != null)
            {
                foreach (SettingsAccount row in rows)
                {
                    if (row == null) continue;
                    int index = Array.IndexOf(SlotNames, row.Slot);
                    if (index < 0 || !MatchesBinding(slots[index], row)) continue;
                    SettingsAccount prior = latestQuota[index];
                    if (prior != null && row.LastSuccess < prior.LastSuccess &&
                        row.ReadError != "identity_mismatch" && row.ReadError != "not_connected") continue;
                    if (index == sharedQuotaIndex) selected = row;
                    if (row.ReadError == "identity_mismatch" || row.ReadError == "not_connected") latestQuota[index] = null;
                    else if (row.LastSuccess != DateTime.MinValue) latestQuota[index] = row;
                    bool wasFailed = failedBinding[index];
                    failedBinding[index] = ShowQuotaError(row);
                    changed |= wasFailed != failedBinding[index];
                    quotaErrors[index] = row.Failed ? SafeCode(row.ReadError) : null;
                    changed |= RenderSlot(index);
                }
            }
            if (sharedQuotaIndex >= 0 && result != null && result.Phase != AccountRefreshPhase.Idle && result.Phase != AccountRefreshPhase.Refreshing)
            {
                int index = sharedQuotaIndex;
                sharedQuotaIndex = -1;
                bool failed = result.FailedSlots != null && Array.IndexOf(result.FailedSlots, SlotNames[index]) >= 0;
                bool accepted = !failed && (result.Phase == AccountRefreshPhase.Succeeded || result.Phase == AccountRefreshPhase.PartiallyFailed)
                    && selected != null && !selected.Failed && String.IsNullOrEmpty(selected.ReadError)
                    && selected.LastSuccess != DateTime.MinValue && selected.LastSuccess >= sharedQuotaBaseline
                    && (FreshWindow(selected, false) != null || FreshWindow(selected, true) != null);
                if (accepted)
                {
                    status.Text = selected.LastSuccess == sharedQuotaBaseline
                        ? AccountText.F("已使用 {0} 的额度读数。", selected.LastSuccess.ToLocalTime().ToString("T"))
                        : AccountText.T("已核对账号并读到额度。");
                }
                else
                {
                    string code = (selected == null ? null : selected.ReadError) ?? result.Error ?? "no_quota_data";
                    if (ShowQuotaError(selected)) SetQuotaFailure(index, code);
                    status.Text = code == "no_quota_data" ? AccountText.T("本次未读到额度") : ConnectionError(code);
                }
                changed = true;
            }
            if (changed)
            {
                SaveObservations();
                UpdateButtons();
            }
        }

        private void ApplyList(ConnectedSlot[] accounts)
        {
            adjustingLayout = true;
            SuspendLayout();
            accountList.SuspendLayout();
            try
            {
            var incoming = new ConnectedSlot[SlotNames.Length];
            if (accounts != null)
                foreach (ConnectedSlot item in accounts)
                {
                    if (item == null) continue;
                    int i = Array.IndexOf(SlotNames, item.slot);
                    if (i < 0) continue;
                    ConnectedSlot copy = item.Copy();
                    if (copy.pending && !copy.connected && copy.candidateIdentity == null)
                    {
                        copy.candidateIdentity = copy.identity;
                        copy.candidateSource = copy.source;
                    }
                    incoming[i] = copy;
                }
            for (int i = 0; i < SlotNames.Length; i++)
            {
                ConnectedSlot prior = slots[i];
                ConnectedSlot item = incoming[i] ?? new ConnectedSlot { slot = SlotNames[i] };
                bool sameBinding = prior.connected && item.connected && prior.confirmedAt == item.confirmedAt
                    && prior.source == item.source && SameIdentity(prior.identity, item.identity);
                if (!sameBinding)
                {
                    if (prior.connected || !MatchesBinding(item, latestQuota[i])) latestQuota[i] = null;
                    failedBinding[i] = ShowQuotaError(latestQuota[i]);
                    quotaErrors[i] = failedBinding[i] ? SafeCode(latestQuota[i].ReadError) : null;
                }
                slots[i] = item;
                RenderSlot(i);
            }
            UpdateReadingMode();
            ActiveControl = NoBindingOrCandidate() ? discoverButton : locateButton;
            accountList.AutoScrollPosition = Point.Empty;
            SetTextIfChanged(status, afterListMessage ?? "");
            afterListMessage = null;
            SaveObservations();
            }
            finally
            {
                accountList.ResumeLayout(false);
                ResumeLayout(false);
                adjustingLayout = false;
            }
        }

        private bool RenderSlot(int index)
        {
            ConnectedSlot slot = slots[index];
            SettingsAccount row = latestQuota[index];
            if (!MatchesBinding(slot, row) || slot.pending || row.LastSuccess == DateTime.MinValue) row = null;
            ConnectedIdentity identity = slot.pending ? slot.candidateIdentity : slot.identity;
            if (identity == null && (slot.pending || slot.connected))
                identity = new ConnectedIdentity { emailMask = slot.emailMask, plan = slot.plan };
            string mask = identity == null ? null : SafeEmailMask(identity.emailMask);
            string plan = identity == null ? null : SafePlan(row != null && !String.IsNullOrEmpty(row.Plan) ? row.Plan : identity.plan);
            string source = slot.pending ? slot.candidateSource : slot.source;
            string caption = identity == null ? "" : mask + "  ·  " + PlanNames.Title(plan)
                + (source == "current" ? "  ·  " + AccountText.T("Codex 当前登录") : "");
            WindowInfo primary = DisplayWindow(row, false), secondary = DisplayWindow(row, true);
            bool hasQuota = primary != null || secondary != null;
            string quota = !slot.connected || slot.pending ? "" :
                hasQuota ? QuotaText(primary, secondary) : AccountText.T("等待读数…");
            SetTextIfChanged(identityLabels[index], caption);
            SetTextIfChanged(quotaLabels[index], quota);

            ConnectionObservation observation = observations[index];
            string code = slot.pending ? "not_checked" : quotaErrors[index] ?? (hasQuota ? "ok" : slot.connected ? "not_checked" : "not_connected");
            string checkedAt = code == "ok" ? row.LastSuccess.ToUniversalTime().ToString("o") : null;
            if (code != "ok") primary = secondary = null;
            if (observation.connected == slot.connected && observation.emailMask == mask && observation.plan == plan &&
                observation.code == code && observation.checkedAt == checkedAt && observation.primary == primary && observation.secondary == secondary)
                return false;
            observation.connected = slot.connected;
            observation.emailMask = mask;
            observation.plan = plan;
            observation.code = code;
            observation.checkedAt = checkedAt;
            observation.primary = primary;
            observation.secondary = secondary;
            return true;
        }

        private static string SafeEmailMask(string value)
        {
            return AccountEmailMask.Safe(value);
        }

        private static string SafePlan(string value)
        {
            return PlanNames.Store(value);
        }

        private static string SafeCode(string value)
        {
            switch (value)
            {
                case "cancelled": case "timeout": case "identity_mismatch": case "duplicate_account":
                case "busy": case "account_busy": case "store_busy": case "not_connected": case "keyring_unavailable":
                case "invalid_argument": case "missing_environment": case "unsafe_path": case "already_connected":
                case "no_candidate": case "identity_unavailable": case "auth_failed": case "invalid_url": case "query_runtime_unavailable":
                case "server_error": case "invalid_response": case "storage_error": case "no_quota_data":
                case "node_start_failed": case "codex_launch_failed": case "codex_transport_closed": case "rate_limited":
                    return value;
                default: return "client_error";
            }
        }

        internal static string ConnectionError(string code)
        {
            switch (code)
            {
                case "missing_environment": return AccountText.T("请先选择 Codex 查询程序，再识别当前登录或使用浏览器授权。");
                case "query_runtime_unavailable": return L.T("额度查询组件暂不可用，正在自动重试。");
                case "node_start_failed": return L.T("连接运行时无法启动。请重新选择 Codex 查询程序，或安装 Node.js 后重试。");
                case "codex_launch_failed": return L.T("无法启动所选的 Codex 查询程序，请重新选择。");
                case "rate_limited": return L.T("额度服务已限流，稍后重试。");
                case "codex_transport_closed":
                case "server_error": return L.T("Codex 查询服务启动或握手失败。请检查 Codex 是否能正常运行。");
                case "cancelled": return AccountText.T("操作已取消。");
                case "timeout": return AccountText.T("连接超时，请重试。");
                case "identity_mismatch": return AccountText.T("账号身份变化，已停止读取。");
                case "duplicate_account": return AccountText.T("这个账号已在另一处连接，请选择另一个。");
                case "busy": case "account_busy": case "store_busy": return AccountText.T("另一个连接操作正在进行，请稍后重试。");
                case "not_connected": return AccountText.T("请先连接此账号。");
                case "auth_failed": return AccountText.T("授权回调已收到，但 token 交换连接失败；请检查网络或代理后重试。");
                case "keyring_unavailable": return AccountText.T("Windows 凭据库不可用，已停止连接。");
                default: return AccountText.T("连接失败，请重试。");
            }
        }

        private static bool ValidWindow(WindowInfo w)
        {
            return w != null && !double.IsNaN(w.used) && !double.IsInfinity(w.used) && w.used >= 0 && w.used <= 100 &&
                !double.IsNaN(w.windowMins) && !double.IsInfinity(w.windowMins) && w.windowMins > 0;
        }

        private static string QuotaText(WindowInfo primary, WindowInfo secondary)
        {
            string text = "";
            foreach (WindowInfo w in new WindowInfo[] { primary, secondary })
            {
                if (w == null || w.used < 0 || w.used > 100 || w.windowMins <= 0) continue;
                string window = QuotaWindowText.Title(w);
                if (text.Length > 0) text += "   ";
                text += window + TrayContext.QuotaRemainingText(w.used);
            }
            return text.Length == 0 ? AccountText.T("暂无额度窗口数据") : text;
        }

        private void SaveObservations()
        {
            try
            {
                string json = new JavaScriptSerializer().Serialize(new { at = DateTime.UtcNow.ToString("o"), accounts = observations });
                File.WriteAllText(reportPath, json, new UTF8Encoding(false));
            }
            catch { /* Diagnostic failure must never disclose RPC output or interrupt authentication. */ }
        }

        private ConnectionReply Execute(string command, string slot)
        {
            while (!Monitor.TryEnter(AccountOperationGate.Sync, 100))
                if (cancellationRequested) return Failure("cancelled");
            try { return cancellationRequested ? Failure("cancelled") : ExecuteCore(command, slot, false); }
            finally { Monitor.Exit(AccountOperationGate.Sync); }
        }

        private static bool NeedsQueryHelper(string command)
        {
            return command != "list" && command != "unbind" && command != "cancel";
        }

        private ConnectionReply ExecuteCore(string command, string slot, bool recoverConfirmation)
        {
            ConnectionReply result = null;
            object resultGate = new object();
            bool badOutput = false;
            var outputComplete = new System.Threading.Tasks.TaskCompletionSource<bool>();
            try
            {
                // Listing is local metadata only; missing Codex must not hide the five slots.
                AccountQueryRuntime.Paths runtime = queryRuntime == null ? null : queryRuntime.Resolve();
                string helper = runtime == null ? codexExe : runtime.Codex;
                if (NeedsQueryHelper(command) && (string.IsNullOrEmpty(helper) || !File.Exists(helper)))
                    return Failure(runtime == null ? "missing_environment" : "query_runtime_unavailable");
                var psi = new ProcessStartInfo(runtime == null ? nodeExe : runtime.Node,
                    "\"" + script + "\" " + command + (slot.Length == 0 ? "" : " " + slot));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                if (expectedBindingKey != null && !recoverConfirmation)
                    psi.EnvironmentVariables["QUOTA_EXPECTED_BINDING"] = expectedBindingKey;
                else psi.EnvironmentVariables.Remove("QUOTA_EXPECTED_BINDING");
                if (command == "query" && !String.IsNullOrEmpty(queryVerifiedPlan))
                    psi.EnvironmentVariables["CODEX_QUOTA_VERIFIED_PLAN"] = queryVerifiedPlan;
                else psi.EnvironmentVariables.Remove("CODEX_QUOTA_VERIFIED_PLAN");
                if (!string.IsNullOrEmpty(helper)) psi.EnvironmentVariables["CODEX_CLI_PATH"] = helper;
                else psi.EnvironmentVariables.Remove("CODEX_CLI_PATH");
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.ErrorDataReceived += delegate { };
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) { outputComplete.TrySetResult(true); return; }
                        if (e.Data.Length > 32768) { lock (resultGate) badOutput = true; return; }
                        try
                        {
                            ConnectionReply msg = TrayContext.ReadAccountReply(e.Data);
                            if (msg == null) return;
                            if (command != "list" && command != "discover" && msg.slot != slot)
                            {
                                lock (resultGate) badOutput = true;
                                return;
                            }
                            if (msg.@event == "candidate" && command != "login" && command != "bind-current")
                            {
                                lock (resultGate) badOutput = true;
                                return;
                            }
                            if (msg.ok && (command == "confirm" || command == "query" || command == "discover" || msg.@event == "candidate") &&
                                (msg.identity == null || string.IsNullOrEmpty(msg.identity.userId) || string.IsNullOrEmpty(msg.identity.accountId)))
                            {
                                lock (resultGate) badOutput = true;
                                return;
                            }
                            if (msg.@event == "login")
                            {
                                string url = msg.authUrl;
                                Post(delegate
                                {
                                    if (cancellationRequested || closeWhenIdle) return;
                                    Uri uri;
                                    if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || (uri.DnsSafeHost != "auth.openai.com" && uri.DnsSafeHost != "chatgpt.com"))
                                    {
                                        status.Text = AccountText.T("登录地址不可信，已取消。");
                                        RequestCancellation();
                                        return;
                                    }
                                    try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                                    catch { status.Text = AccountText.T("无法打开官方登录页，请重试。"); RequestCancellation(); }
                                });
                            }
                            else if (msg.@event == "result" || msg.@event == "candidate")
                            {
                                lock (resultGate) result = msg;
                            }
                        }
                        catch { lock (resultGate) badOutput = true; }
                    };
                    lock (processGate)
                    {
                        if (exiting || (cancellationRequested && !recoverConfirmation)) return Failure("cancelled");
                        try { p.Start(); }
                        catch (System.ComponentModel.Win32Exception) { return Failure("node_start_failed"); }
                        catch (InvalidOperationException) { return Failure("node_start_failed"); }
                        activeProcess = p;
                        operationStarted = true;
                    }
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    Stopwatch clock = Stopwatch.StartNew();
                    long cancelAt = -1;
                    int timeout = command == "login" ? 240000 : command == "list" ? 15000 : 40000;
                    while (!p.WaitForExit(200))
                    {
                        if (cancellationRequested && !recoverConfirmation && cancelAt < 0) cancelAt = clock.ElapsedMilliseconds;
                        if (clock.ElapsedMilliseconds < timeout && (cancelAt < 0 || clock.ElapsedMilliseconds - cancelAt < 12000)) continue;
                        // Kill only the process tree created by this operation; never a global Codex process.
                        try
                        {
                            var stop = new ProcessStartInfo("taskkill.exe", "/PID " + p.Id + " /T /F");
                            stop.UseShellExecute = false;
                            stop.CreateNoWindow = true;
                            using (Process killer = Process.Start(stop)) killer.WaitForExit(5000);
                        }
                        catch { try { p.Kill(); } catch { } }
                        return Failure(cancellationRequested ? "cancelled" : "timeout");
                    }
                    // The bridge may exit while a descendant still holds the output pipe.
                    if (!outputComplete.Task.Wait(1500)) return Failure(cancellationRequested ? "cancelled" : "timeout");
                    lock (resultGate)
                    {
                        if (badOutput || result == null || p.ExitCode != 0) return Failure("client_error");
                        return result;
                    }
                }
            }
            catch { return Failure("client_error"); }
            finally { lock (processGate) activeProcess = null; }
        }

        private static ConnectionReply Failure(string code)
        {
            return new ConnectionReply { @event = "result", code = code, ok = false, error = code == "cancelled" ? "操作已取消。" : (code == "timeout" ? "连接超时，请重试。" : "连接失败，请重试。") };
        }

        internal static string EnsureScript(string dataDir)
        {
            string target = Path.Combine(dataDir, "accounts.js");
            byte[] bytes;
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("accounts.js"))
            {
                if (source == null) throw new InvalidOperationException("Missing account connector resource.");
                using (var memory = new MemoryStream()) { source.CopyTo(memory); bytes = memory.ToArray(); }
            }
            bool same = false;
            if (File.Exists(target))
            {
                byte[] current = File.ReadAllBytes(target);
                same = current.Length == bytes.Length;
                for (int i = 0; same && i < bytes.Length; i++) same = current[i] == bytes[i];
            }
            if (!same)
            {
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, bytes);
                if (File.Exists(target)) File.Replace(temp, target, null); else File.Move(temp, target);
            }
            return target;
        }
    }
}
