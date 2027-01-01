# 清桌 · QingDesk

清桌是一款 Windows 桌面助手。你可以用底部 Dock 启动和切换应用，在桌面画个圈打开常用工具，抬头看一眼灵动岛就知道 AI 任务是否完成。

**[下载 v0.2.5 · Windows x64 便携版](https://github.com/laiyuanauto/QingDesk/releases/download/rust-v0.2.5/QingDesk-Rust-v0.2.5-win-x64-portable.zip)** · [更新说明与截图](https://github.com/laiyuanauto/QingDesk/releases/tag/rust-v0.2.5) · [使用手册](rust/README.md) · [MIT 许可证](LICENSE)

![清桌全景，顶部是系统栏和灵动岛，两侧是桌面小组件，底部是 Dock](docs/images/desktop.jpg)

*图为 Windows 实机截图。为保护隐私，灵动岛和小组件使用示例数据。*

## 开始使用

1. 解压到固定目录，双击 `QingDesk-Rust.exe`。如果已安装旧版，请先从清桌菜单正常退出，再替换程序。
2. 把应用、文件或文件夹拖进 Dock 固定。右键图标可移动、改名或更换图标。蓝色的「运行中」区域用于切换已打开的窗口。
3. 右键 Dock 空白处打开主菜单，按需启用系统顶栏、任务栏替代、桌面图标收纳和开机启动。按 `Alt + A` 可框选截图并复制到剪贴板。

![清桌 Dock 的固定应用、运行中窗口、桌面抽屉和设置](docs/images/dock.png)

## 右键画圆，打开快捷工具

在桌面按住右键画圆，松开后显示 8 个快捷图标。单击打开，右键配置，拖动交换位置。半透明乳白色圆环的中心完全透明，可以直接点击下方窗口。

<p align="center"><img src="docs/images/ring.png" width="360" alt="乳白色快捷圆环，中心可以透出桌面壁纸"></p>

## AI 任务和额度

灵动岛收起时显示 Codex 和 Gemini 的剩余周额度及运行中的任务数。单击展开可查看 5 小时额度、重置时间、近期任务和可用的音乐播放控件。任务完成时可弹出提醒。

<p align="center"><img src="docs/images/weekly.png" width="402" alt="收起的灵动岛只显示周额度与任务数"></p>
<p align="center"><img src="docs/images/island.png" width="480" alt="展开查看短期额度、重置时间、任务记录与音乐控制"></p>

Antigravity、Codex 和 Orca 的最近对话可分别放在桌面上。未安装相应客户端时，对话组件自动隐藏，其他桌面功能仍可使用。启用灵动岛后，清桌会通过本机已登录的 Antigravity 客户端联网查询 Gemini 额度。详见[配置与隐私](rust/README.md#配置与隐私)。

## 退出与恢复

从主菜单正常退出，清桌会恢复由它隐藏的系统任务栏和桌面图标。若已启用任务栏替代且快捷键注册成功，可按 `Ctrl + Alt + Shift + T` 恢复系统任务栏。[查看守护进程和恢复说明](rust/README.md#性能与恢复)

## 从源码构建

使用 Rust、Win32 和 GDI+ 开发。安装 Rust MSVC 工具链、MSVC 链接器和 Windows SDK 后，在仓库根目录运行以下命令。

```powershell
cargo build --release --locked --manifest-path rust/Cargo.toml
cargo test --release --locked --manifest-path rust/Cargo.toml
```

生成的程序位于 `rust\target\release\qingdesk-rust.exe`。[查看源码](rust/) · [所有版本](https://github.com/laiyuanauto/QingDesk/releases)
