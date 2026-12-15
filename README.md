# Codex用量统计

Windows Codex 桌面客户端的独立用量统计工具：标题栏额度条、托盘额度提示、本机 Token 使用趋势。

**[下载最新 EXE 安装包](https://github.com/wandered8/codex-usage-ui/releases/latest)**

## 安装与使用

1. 在 Releases 下载 `CodexUsageUI-版本-Setup-x64.exe`，双击安装。安装包内置 Node.js，无需自行安装 Node.js、npm 或 Codex CLI，也无需管理员权限。
2. 通过原有图标正常打开 Codex，并登录账号。安装器会创建独立的「Codex用量统计」入口，不修改客户端原图标。
3. 统计程序启动后驻留系统托盘。未启动 Codex 时在后台等待；两者启动顺序不限。
4. 左键托盘图标打开统计，右键管理开机自启或退出。关闭统计窗口会继续驻留托盘。

适用环境：Windows 10/11 x64、.NET Framework 4.8，以及已安装的 Windows Codex 桌面客户端。当前适配 Microsoft Store `OpenAI.Codex_*` 包、进程名 `ChatGPT.exe` 的客户端；其他发行形式暂未验证。非官方工具，未进行代码签名，Windows 可能显示未知发布者。

默认安装在当前用户的 `%LOCALAPPDATA%\Programs\CodexUsageUI`。

从 v1.2.3 起，统计窗口右上角和托盘右键菜单都可检查更新。程序启动后会检查 GitHub 正式发行版，发现新版本时在托盘提示。点击「更新到 v…」并确认后，程序会下载并校验安装包，在当前目录更新并重新驻留托盘。本地设置、统计缓存与快捷方式会保留，Codex 可以继续使用。更早的版本可以先退出统计托盘，再运行带有更新功能的新版安装包。

卸载可在 Windows「已安装的应用」找到「Codex用量统计」，或运行安装目录的 `Uninstall.exe --uninstall`。卸载会删除本工具及其聚合缓存。

## 功能

- Codex 标题栏右侧的额度条透出 Codex 原有背景。圆环内的「5h」和「周」分别表示 5 小时和每周额度，颜色随剩余额度变化。悬停约 120 毫秒后预览详情，移开自动收起。点击后详情保持展开 10 秒，随后自动收起，也可再点一次提前收起。鼠标停在额度条上时，收起后需移开再悬停才能重新预览。5 小时额度、每周额度和重置卡标题分别用蓝色、紫色和青绿色加粗显示。
- 详情显示两种额度的重置时间，以及可用重置卡和已返回的到期时间。
- 按窗口边界定位，跟随窗口移动和缩放。标题栏变窄时先缩短额度条，空间不足时隐藏，托盘仍可查看额度。
- 额度条和详情默认跟随 Codex 标题栏的亮暗。右键托盘图标，可在「额度条主题」中选择「跟随 Codex」「浅色」或「深色」。手动选择会保存在本地。自动模式下详情面板尝试匹配附近的 Codex 底色。首次无法识别标题栏主题时使用 Windows 应用主题。
- 托盘悬停显示两种剩余额度，右键菜单提供开机自启。
- 额度查询短暂失败时保留最近有效读数并提示更新延迟，5 秒后自动重试；超过 150 秒或跨过额度重置时间后不再沿用旧读数。
- 今天 / 7 天 / 30 天本机 Token 统计，包含输入、输出、缓存命中率、每日趋势及模型汇总；柱状图支持悬浮详情。
- 按官方模型标准单价估算 USD 金额，区分普通输入、缓存输入和输出；明细与每日悬浮显示金额，计价说明提供单价和按模型汇总。

## 数据与边界

统计读取本机 `CODEX_HOME`（默认为 `%USERPROFILE%\.codex`）中的近 30 天 `sessions` / `archived_sessions` 日志，缓存聚合数字，不存会话正文和登录凭据，不代表跨设备账户官方总量。

金额按 2026-12-15 核验的[官方 API 价格](https://developers.openai.com/api/docs/pricing)，采用 Standard、短上下文文本价格估算，GPT-6.3 Astra 每百万 Token 普通输入 $8、缓存输入 $0.40、输出 $40，同时支持 GPT-6.2 Astra 和 Sol。金额用于估算 API 成本。普通输入 = 输入减缓存命中；缓存输入按单独费率计算。未知价格明确显示待定价，合计带星号时表示部分模型未计价。不含长上下文、Fast/Ultrafast、地区溢价、缓存写入及工具费用；价格不会自动联网更新。总量为输入加输出；缓存命中包含在输入中，不重复累计。

额度通过客户端内置的 app-server 只读查询。程序识别 Codex 主窗口，并通过原生窗口边界定位额度条。额度条点击时保留 Codex 的键盘焦点，详情面板允许鼠标穿透。最小化或关闭 Codex 后会隐藏浮层。客户端正常启动即可使用，无需打开调试端口。

`quota-state.json`、`token-stats.json`、`usage-cache.json` 等数据保存在本工具安装目录，不上传至 GitHub。发布包不包含个人账户、会话或缓存。

## 从源码构建

在 Windows x64 上使用自带 Windows PowerShell 5.1 与 .NET Framework 4.8：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建脚本从 Node.js 官方站下载固定版本并核对 SHA-256，使用系统 C# 编译器，输出 `dist/CodexUsageUI-版本-Setup-x64.exe` 和 `SHA256SUMS.txt`。传入 `-Version 1.2.3` 可指定主程序和安装包的共同版本，`-AppOnly` 可只构建主程序。

在主分支提升 `build.ps1` 中的默认版本，或推送 `v主版本.次版本.修订版本` 标签后，GitHub Actions 会构建、测试并发布对应的 GitHub Release。已有发行版会保留原有附件。客户端从正式发行版读取安装包的名称、大小及 GitHub 提供的 SHA-256。

Node 单元测试（构建后可使用随包运行时）：

```powershell
.\.build\app\runtime\node.exe --test tests\*.test.cjs
```

C# 原生浮层、DPI、统计和更新检测测试入口见源码中的 `--overlay-test`、`--dpi-test`、`--statistics-test`、`--update-test` 参数。安装包构建完毕后，可运行 `./tests/update-install.ps1 -InstallerPath ./dist/CodexUsageUI-1.2.3-Setup-x64.exe` 验证更新写入、回滚和本地数据保留。自检使用合成数据。

## 致谢与许可证

基于 [Lorie7813/codex-usage-card](https://github.com/Lorie7813/codex-usage-card) 的 MIT 许可代码扩展。第三方声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)，许可见 [LICENSE](LICENSE)。
