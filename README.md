# 502Clip — Apple 极简风格、按软件自动切换的全格式剪贴板管理器

基于 **.NET Framework 4.8 WPF + Win32 原生 API + 单文件 SQLite** 构建的轻量级、绿色便携 Windows 剪贴板工具（Windows 10 / Windows 11 系统自带运行库，开箱即用、无需额外安装 .NET 运行时）。

## 核心特性

- **手动存入优先（不擅自打扰）**：默认关闭自动记录 `Ctrl+C`，复制任意内容后点击 **「＋ 存入当前剪贴板」** 或按 `Alt + S` 才存入当前软件列表（也可在设置或托盘里按需开启自动记录）。
- **三种窗口形态一键秒切**：
  - **完整面板模式**：Apple macOS 浅灰/纯白/石墨黑中性层次，支持搜索、分类筛选、图片缩略图、贴边自动收缩（露出 `14px` 高对比石墨黑拉手条）。
  - **极简横向长条（最多 6 字）**：自由悬浮工具栏，不贴边不隐藏，不同柔和 Apple 暖色胶囊区分条目，单击直接复制或直贴。
  - **极简纵向长条（最多 6 字）**：紧凑自由悬浮竖条，可放在任意软件工具栏旁，单击色块直接写入剪贴板或直贴。
- **不抢焦点、支持「点击直贴」快速勾选**：通过 Win32 `WS_EX_NOACTIVATE` + `SendInput`，勾选「直贴」后单击条目直接自动 `Ctrl+V` 粘贴到当前光标，取消勾选则仅写入剪贴板。
- **按不同软件自动切换历史剪贴板**：监听 Windows 前台窗口切换（支持 UWP 穿透），在 VS Code、微信、浏览器、Office 等软件间切换时自动展示该软件专属内容，并支持多软件共享分组与「全局通用」片段。
- **全格式无损保存与单文件存储**：文本、代码、图片、文件列表（`CF_HDROP`）、富文本（HTML/RTF）及任意第三方软件自定义二进制剪贴板格式，全部保存在程序同目录单一文件 `502clip.db` 中，支持一键导出/合并/覆盖恢复。
- **一键快速截图（自动隐藏并恢复）**：点击工具栏 `✂` 按钮或按 `Alt + A`，502Clip 自动隐藏并冻结全屏（支持多屏高 DPI），框选区域后弹出 Apple 风格浮动操作条（**复制 / 存入 502Clip / 保存 PNG / 取消**），操作完成或取消后 502Clip 自动恢复显示。
- **拖入即置顶小窗（PowerToys Always On Top 风格）**：按住任意外部软件窗口标题栏拖到 502Clip 上松手，即自动设为顶层置顶（再次拖入可取消置顶），不改变目标窗口尺寸，502Clip 依然保持独立悬浮在最上层；已置顶窗口默认带 `2px` 品牌橙色穿透边框（可在设置中关闭），并通过工具栏 `📌 N` 徽标或 `Alt + T` 随时查看/一键取消置顶。

## 快速运行

双击运行已发布的绿色便携版：
- `publish\502Clip.exe`

常用快捷键：
- `Alt + V`：展开 / 收起浮窗
- `Alt + S`：将当前系统剪贴板一键存入当前软件列表
- `Alt + A`：快速屏幕截图（自动隐藏并在完成后恢复）
- `Alt + T`：置顶 / 取消置顶当前前台窗口

## 架构与工程规范

架构地图、ADR 与治理记录位于 `docs/architecture/`：
- [ARCHITECTURE.md](docs/architecture/ARCHITECTURE.md)
- [ADR.md](docs/architecture/ADR.md)
- [BACKLOG.md](docs/architecture/BACKLOG.md)

## 构建与验证

```powershell
# 运行全部单元测试与架构守卫测试
dotnet test AgyClip.sln --verbosity normal

# 发布绿色便携版到 publish 目录
dotnet publish src\AgyClip\AgyClip.csproj -c Release -o publish

# 生成极简 Windows 安装包（Win10/11 开箱即用，免装运行库）
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
# 输出位置：installer\output\502Clip-Setup-1.0.0.exe
```
