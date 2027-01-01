# 清桌 · QingDesk

清桌是一款 Windows 桌面助手。常用应用放在底部 Dock，其余图标收进抽屉。需要看 AI 任务进度时，点一下屏幕上方的灵动岛。

**[下载 Rust v0.2.2 · Windows x64](https://github.com/laiyuanauto/QingDesk/releases/download/rust-v0.2.2/QingDesk-Rust-v0.2.2-win-x64-portable.zip)** · [WPF v1.2.2](https://github.com/laiyuanauto/QingDesk/releases/tag/v1.2.2) · [查看所有版本](https://github.com/laiyuanauto/QingDesk/releases) · [MIT 许可证](LICENSE)

## 使用 Rust 原生版

解压后运行 `QingDesk-Rust.exe`，无需安装 .NET。若 WPF 版仍在运行，Rust 版会进入预览模式。要完整切换，请先从托盘退出 WPF 版，再启动 Rust 版。首次独立启动会导入旧版设置，之后两个版本分别保存配置。

Rust 版提供可配置的 Dock、运行中应用区、桌面抽屉、系统顶栏、AI 灵动岛、小组件、手势圆环和 `Alt + A` 区域截图。可在菜单中开启任务栏替代模式。

v0.2.2 把运行窗口扫描移到后台，减少重复读取对话记录。若清桌持续无响应，守护进程会尝试恢复清桌隐藏的 Windows 任务栏和桌面图标。

[使用、恢复与构建说明](rust/README.md) · [Rust 源码](rust/) · [版本说明与 SHA-256 校验值](https://github.com/laiyuanauto/QingDesk/releases/tag/rust-v0.2.2)

## 使用 WPF 版

<p align="center">
  <img src="docs/images/island-compact.png" width="370" alt="灵动岛收起时显示周额度与运行中的任务数量">
</p>

<details>
<summary>展开查看额度明细与任务列表（模拟数据）</summary>

<img src="docs/images/island-expanded.png" width="458" alt="展开灵动岛可查看各周期剩余额度、重置时间和最近任务">

</details>

1. 在 Windows 10 1809 或更新版本、Windows 11 的 x64 电脑上，从 [WPF v1.2.2 发布页](https://github.com/laiyuanauto/QingDesk/releases/tag/v1.2.2) 下载便携压缩包。
2. 将压缩包解压到固定目录，运行 `QingDesk.exe`。便携版包含 .NET 运行时。
3. 清桌默认隐藏系统桌面图标，文件仍在原位置。点 Dock 上的四格图标打开抽屉，右键 Dock 选择「配置 Dock 图标…」即可更换图标、增删或排序。
4. 右键系统托盘里的清桌图标，可以切换天气城市、管理小组件、开启登录自启或退出。

**如何恢复桌面图标？** 在托盘菜单选择「恢复显示系统桌面图标」。如果应用意外退出，也可以右键 Windows 桌面，勾选「查看 → 显示桌面图标」。

## 功能

| 入口 | 操作 |
| --- | --- |
| 灵动岛 | 收起时只显示可用的 Codex 和 Gemini 周剩余额度。点击展开查看 5 小时额度、最近任务和任务状态。可在托盘开关 AI 任务结束提醒。 |
| 对话小组件 | 查看 Orca、Codex 和 Antigravity 的最近对话。缺少对应客户端时，仍能使用 Dock 和手势。 |
| 桌面手势 | 默认在桌面按住鼠标右键画圆，松开呼出 8 槽快捷面板。在「鼠标手势 → 手势与圆环设置…」中可以自定义动作。 |
| 桌面小组件 | 查看最近文件夹、天气、CPU 和内存占用。温度读数取决于系统提供的传感器或正在运行的硬件监控软件。 |
| 音乐 | 当 Windows 媒体会话提供 QQ 音乐的播放信息时，灵动岛可以显示曲目。无需安装 QQ 音乐。 |

## 数据与隐私

- 配置保存在 `%LOCALAPPDATA%\QingDesk`。首次启用内置手势时，清桌会尝试从旧版 GestureFlow 的本地目录导入设置。
- 对话、任务和额度来自本机客户端的数据库、会话记录及用量缓存。显示结果取决于客户端版本和数据时效。共享屏幕时，请留意桌面上可能显示的对话标题和文件夹名。
- 天气组件通过 [Open-Meteo](https://open-meteo.com/) 查询所选城市的天气。搜索城市时会发送搜索词，获取预报时会发送城市坐标。初始城市为北京，可在托盘中更改。

## 从源码构建 WPF 版

在 Windows 上安装 .NET 10 SDK，在仓库根目录运行 PowerShell。

```powershell
dotnet build QingDesk.sln -c Release
$env:QINGDESK_TEST_OFFLINE = "1"
dotnet test QingDesk.sln -c Release --no-build --no-restore
```

解决方案包含清桌和 GestureFlow 两组自检。`QINGDESK_TEST_OFFLINE=1` 会跳过对当前用户桌面和本机 AI 客户端数据的检查。

生成 Windows x64 自包含单文件版的命令如下。

```powershell
dotnet publish src\QingDesk\QingDesk.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
  -o .\publish\QingDesk-win-x64
```

## 许可证

清桌采用 [MIT 许可证](LICENSE)，允许使用、修改、分发和商用。复制或分发本软件或其重要部分时，请保留版权声明和许可声明。第三方依赖遵循各自的许可证。
