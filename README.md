# GPT 额度显示器

Windows 托盘工具。最多可查看五个已绑定的 Codex 或 ChatGPT 账号，支持分时段额度、恢复时间和可调节的提醒。

当前版本 **1.9.75.0**。

## 下载

- [当前安装包](https://github.com/Hatakuwatsuki/codex-quota-tray/releases/latest)
- [历史发布与修复记录](https://github.com/Hatakuwatsuki/codex-quota-tray/releases)
- [完整使用说明](使用说明.txt)

设置「通用」可以检查更新或开启自动更新。已有安装时，可保留下载文件的版本号运行，程序会定位并替换旧版。自动更新只接受编号更高的正式版本。

## 额度和提醒

- 各账号分别显示 5 小时和 7 天额度。断网、查询失败或长时间无新数据时，会标注上次额度和最后成功时间。
- 可按账号设置额度档位和推荐用量提醒。一次查询触发多条提醒时最多播一次提示音，耗尽优先。
- 提醒音效内嵌于 EXE。设置中可以调节音量或关闭声音。界面支持中文、英语和日语。

## 本地历史账本

程序在数据目录的 `quota-history` 下按账号保存每月一份 JSON。每日消耗按本地日期和额度窗口分别累计，重置券与额度重置记录在 `Events` 中。账本不上传，解绑后仍保留。

第一笔读数只建立基线。跨天的变化归入下次读到数据的日期并单独标注。无法获取准确用券时间时记录发现时间。仅凭券数减少或提前重置无法确认用券。详见[使用说明](使用说明.txt)。

固定到任务栏的图标和桌面快捷方式共用账号选择。更新下载中断时保留进度，启用自动更新后会定期重试，下载完成后再次校验安装包。

## Agent 读取额度

发布页提供编译好的 CLI，也可以从源码独立编译。把 `CodexQuotaTray-cli.exe` 放到额度显示器 EXE 同目录，或用 `--data-dir` 指定状态文件所在目录。

```powershell
.\CodexQuotaTray-cli.exe quota
.\CodexQuotaTray-cli.exe quota --slot a
```

命令在标准输出返回一个 UTF-8 JSON 对象。省略 `--slot` 返回全部已绑定槽位。需要对应特定账号时，由调用方显式配置槽位 `a` 至 `e`。每个窗口提供剩余百分比、UTC 恢复时间、最后成功时间和 `freshness`。优先使用 `fresh` 数据，实际额度仍由服务端判定。

退出码 `0` 表示成功读取快照，仍需检查每个窗口的时效。`2` 为参数错误，`3` 为找不到快照，`4` 为无法读取有效快照，`5` 为指定槽位未绑定。CLI 只读本地状态，不联网，也不输出账号身份或登录资料。

## 从源码编译

```powershell
powershell -File src/rebuild.ps1
powershell -File src/rebuild.ps1 -Cli
```

托盘和 CLI 分别输出到 `build/CodexQuotaTray.exe` 与 `build/CodexQuotaTray-cli.exe`。

项目使用 MIT 许可，是独立的非官方工具。
