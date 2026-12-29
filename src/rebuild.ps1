# 编译正式分体托盘版本；保留现有icon.ico，不重新生成额度图标。
param(
    [string]$OutName = 'CodexQuotaTray.exe',
    [switch]$UpdateShortcut,
    [switch]$PublicRelease,
    [string]$FeedbackPublicKey,
    [switch]$ToastPreview,
    [switch]$Cli,
    [ValidatePattern('\A[1-9][0-9]*\z')][string]$Beta
)
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Split-Path -Parent $dir
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$build = Join-Path $project 'build'
if ($PSBoundParameters.ContainsKey('Beta')) {
    $betaNumber = [int]$Beta
    if ($PublicRelease -or $Cli -or $UpdateShortcut) {
        throw 'Beta 仅用于本地托盘构建，不能用于公开发行、CLI 或自动部署。'
    }
    if ([IO.Path]::GetFileName($OutName).TrimEnd(' ', '.') -match '^CodexQuotaTray-\d+\.\d+\.\d+\.\d+(?: ?\([1-9]\d*\))?\.exe$') {
        throw 'Beta 不能使用正式发行文件名。'
    }
}
[IO.Directory]::CreateDirectory($build) | Out-Null
if ($PublicRelease -and ($Cli -or $ToastPreview -or $UpdateShortcut)) {
    throw '正式发行标记仅用于单独生成的托盘发行附件。'
}
if ($Cli) {
    if ($UpdateShortcut -or $ToastPreview) { throw 'CLI 编译不能同时更新桌面快捷方式或生成弹窗样本。' }
    if (!$PSBoundParameters.ContainsKey('OutName')) { $OutName = 'CodexQuotaTray-cli.exe' }
    if ($OutName -ne [IO.Path]::GetFileName($OutName) -or $OutName -in 'CodexQuotaTray.exe', '额度显示器.exe') {
        throw 'CLI 输出必须是 build 目录内单独的文件名。'
    }
    if (-not (Test-Path -LiteralPath $csc)) { throw '找不到.NET Framework 4编译器。' }
    $cliOutput = Join-Path $build $OutName
    & $csc /nologo /target:exe /main:QuotaTrayApp.QuotaCli "/out:$cliOutput" /r:System.Web.Extensions.dll (Join-Path $dir 'QuotaCli.cs')
    if ($LASTEXITCODE -ne 0) { throw 'CLI 编译失败。' }
    Write-Host "编译完成：$cliOutput"
    return
}
if ($UpdateShortcut) {
    if ($ToastPreview -or $PSBoundParameters.ContainsKey('OutName')) { throw '部署不能使用预览或自定义输出。' }
    # The deployment script builds an isolated candidate, checks resources and only
    # then requests the exact installed process to exit. It retains the live link.
    $deployment = Join-Path $project 'scripts/update-live-ui.ps1'
    if (!(Test-Path -LiteralPath $deployment -PathType Leaf)) { throw '此源码包仅支持编译，不包含本机部署脚本。' }
    & $deployment
    return
}
if ($OutName -ne [IO.Path]::GetFileName($OutName) -and !$ToastPreview) { throw '输出文件必须位于 build 目录。' }
$out = Join-Path $build $OutName
$previewFlags = @()
if (!$FeedbackPublicKey) {
    $defaultKey = Join-Path $build 'feedback-public.txt'
    if (Test-Path -LiteralPath $defaultKey -PathType Leaf) { $FeedbackPublicKey = $defaultKey }
}
if ($FeedbackPublicKey) {
    $config = @(Get-Content -LiteralPath $FeedbackPublicKey)
    if ($config.Count -ne 2 -or $config[0] -cnotmatch '^[a-z0-9-]+\.[a-z0-9-]+\.ts\.net$' -or $config[1] -cnotmatch '^[a-zA-Z0-9+/]{512}$') {
        throw '反馈收件配置无效，仅可嵌入域名和公钥。'
    }
    $previewFlags += "/resource:$FeedbackPublicKey,feedback-public.txt"
}
if ($ToastPreview) {
    if ($UpdateShortcut) { throw '通知样本不能替换桌面额度显示器。' }
    $previewRoot = (Join-Path $build 'preview') + [IO.Path]::DirectorySeparatorChar
    if (!$PSBoundParameters.ContainsKey('OutName')) { $out = Join-Path $previewRoot 'QuotaRecoveryPreview.exe' }
    $out = [IO.Path]::GetFullPath($out)
    if (!$out.StartsWith($previewRoot, [StringComparison]::OrdinalIgnoreCase)) { throw '通知样本必须输出到 build\preview。' }
    [IO.Directory]::CreateDirectory((Split-Path -Parent $out)) | Out-Null
    $previewFlags += '/define:QUOTA_TOAST_PREVIEW'
}
if (-not (Test-Path -LiteralPath $csc)) { throw '找不到.NET Framework 4编译器。' }
$sourceNames = @('Program.cs','Accounts.cs','MultiAccounts.cs','SettingsForm.cs','QuotaPreferences.cs','ToastSound.cs','ReleaseUpdates.cs','QuotaInsights.cs','AccountNames.cs','Feedback.cs','FeedbackDelivery.cs')
$sources = @($sourceNames | ForEach-Object { Join-Path $dir $_ })
foreach ($file in $sources) { if (-not (Test-Path -LiteralPath $file)) { throw "缺少源码：$file" } }
$icon = Join-Path $dir 'icon.ico'
$accounts = Join-Path $dir 'accounts.js'
$soundDir = Join-Path $project '资源'
if (-not (Test-Path -LiteralPath $soundDir -PathType Container)) { $soundDir = $project }
$soundResources = foreach ($name in @('notify.wav','notify-5h-empty.wav','notify-7d-empty.wav','notify-restored.wav','credit-recommendation.wav','reset-voucher.wav')) {
    $wav = Join-Path $soundDir $name
    if (-not (Test-Path -LiteralPath $wav -PathType Leaf)) { throw "缺少提示音：$wav" }
    "/resource:$wav,$name"
}
# Only builds intended for publication participate in same-version replacement.
# Keep Windows file/product/assembly versions identical. The UTC stamp orders
# two official EXEs independently of download time or copied file timestamps.
$stampFile = $null
try {
    if ($PSBoundParameters.ContainsKey('Beta')) {
        $program = [IO.File]::ReadAllText((Join-Path $dir 'Program.cs'))
        if ($program -notmatch 'const string ProductVersion\s*=\s*"(\d+\.\d+\.\d+)\.0"') {
            throw 'Beta 需要对应的四段正式版本号，末段须为 0。'
        }
        $series = $Matches[1]
        $stampFile = Join-Path $build ("beta-" + [Guid]::NewGuid().ToString('N') + '.cs')
        [IO.File]::WriteAllText($stampFile, ('namespace QuotaTrayApp { internal static class BetaBuild { internal const int Number = ' +
            $betaNumber + '; internal const string DisplayVersion = "' + $series + ' beta ' + $betaNumber + '"; } }'))
        $sources += $stampFile
        $previewFlags += '/define:QUOTA_BETA'
    } elseif ($PublicRelease -or (!$ToastPreview -and $OutName -cmatch '^CodexQuotaTray-\d+\.\d+\.\d+\.\d+\.exe$')) {
        $stampFile = Join-Path $build ("release-" + [Guid]::NewGuid().ToString('N') + '.cs')
        $utc = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        [IO.File]::WriteAllText($stampFile, ('[assembly: System.Reflection.AssemblyDescription("Codex Quota Tray | Release UTC ' + $utc + '")]'))
        $sources += $stampFile
        $previewFlags += '/define:QUOTA_PUBLIC_RELEASE'
    }
    & $csc /nologo /target:winexe "/out:$out" "/win32icon:$icon" "/resource:$accounts,accounts.js" @soundResources @previewFlags /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll @sources
    if ($LASTEXITCODE -ne 0) { throw '编译失败，旧程序未更新。' }
} finally {
    if ($stampFile) { Remove-Item -LiteralPath $stampFile -ErrorAction SilentlyContinue }
}
Write-Host "编译完成：$out"
