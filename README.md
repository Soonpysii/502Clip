<div align="center">

<img src="src/AgyClip/Resources/502Clip.png" alt="502Clip Logo" width="88" />

# 502Clip

### 符合直觉的开源剪贴板管理工具，流光溢彩。

**简体中文** · [English](README.en.md)

[![Release](https://img.shields.io/github/v/release/Soonpysii/502Clip?color=FF6B00&label=Release&style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Runtime](https://img.shields.io/badge/.NET%20Framework%204.8-免装运行库-10B981?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Portable](https://img.shields.io/badge/Portable-1.82%20MB-6366F1?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Website](https://img.shields.io/badge/Website-502clip.com-0EA5E9?style=flat-square)](https://502clip.com)
[![License](https://img.shields.io/badge/Open%20Source-100%25%20Free-22C55E?style=flat-square)](https://github.com/Soonpysii/502Clip)

<br />

<img src="docs/assets/hero-banner.png" alt="502Clip — 符合直觉的开源剪贴板管理工具，流光溢彩。" width="100%" />

</div>

---

## 为什么选择 502Clip？

多数剪贴板工具要么堆满弹窗与复杂配置，要么只会记录纯文本；而 502Clip 从日常真实办公与工程场景出发，把 **按软件归档剪贴板**、**一键截屏收录**、**拖窗图钉置顶** 与 **磨砂液态玻璃 + 像素桌宠** 融进一条轻巧不打扰的悬浮工具条中。

| 维度 | 502Clip 体验 |
| :--- | :--- |
| **开箱即用** | 基于系统自带 `.NET Framework 4.8`，Windows 10 / 11 无需额外安装运行库；便携版仅 `1.82 MB`，安装包 `3.34 MB` |
| **默契默认** | 首次安装默认呈现 **磨砂液态玻璃（深色）+ 完整面板自由悬浮 + 像素橘猫**，熟悉后一键切换为更轻巧的 **横向工具条** |
| **隐私安全** | 100% 纯本地运行，所有记录保存在单文件 `502clip.db`（SQLite）中，零联网上传，支持随时备份与合并恢复 |
| **克制流畅** | 纯 2D 高刷渲染、零离屏着色器开销；桌宠正常时展示清醒静态图、10 分钟进入休眠，不抢焦点、不占 CPU |

---

## 核心功能

### 1. 三种形态自由切换 · 点击流光直贴

支持 **完整面板**、**竖向工具条**、**横向工具条** 一键互切，兼顾精细整理与日常悬浮高频使用：
- **不抢焦点直贴**：基于 Win32 `WS_EX_NOACTIVATE` + `SendInput`，开启 `⚡` 点击直贴后，单击胶囊即可直接粘贴到当前光标位置。
- **柔和流光反馈**：点击复制或直贴时，窗口全边缘优雅闪过 **1 次多彩流光**，取消传统文字跳动提示，轻盈顺眼。
- **一键贴边收缩**：点击顶栏快捷收边按钮，未预设方向时自动贴合屏幕右侧收起，鼠标滑入即刻展开。

<div align="center">
  <img src="docs/assets/demo-glow.gif" alt="三种形态点击复制流光直贴演示" width="96%" />
</div>

---

### 2. 软件图钉置顶：把 Excel 小窗钉在 PPT 上直接复制

对照数据、写汇报、看图纸时，告别反复 `Alt + Tab` 切窗：
- **拖入即置顶**：按住 Excel、浏览器、手册等任意外部窗口标题栏，拖向 502Clip 横向条或面板松手，即刻设为全局置顶。
- **跨窗复制不掉底**：置顶窗口默认附带高辨识度 **品牌橙色实时跟随边框**（纯 Win32 异步定位防死锁），点回 PPT 粘贴数据时，Excel 小窗始终稳稳浮在最上方。
- **一键还原**：点击工具条 `📌 N` 徽章或按 `Alt + T` 随时取消置顶，退出软件自动恢复原状。

<div align="center">
  <img src="docs/assets/demo-pin-excel-ppt.png" alt="将 Excel 小窗图钉置顶在 PPT 上方直接复制数据" width="96%" />
</div>

---

### 3. `Alt + A` 精准截屏 · 一键「收录」免找地方存图

截完图还要想「存桌面还是存文档、起什么文件名、发完怎么清理」？502Clip 一步省去这些繁琐：
- **高刷精准框选**：支持多屏高 DPI、`BitBlt` 单拷贝防卡顿、像素放大镜与 `C` 键一键取 HEX 色值，内置箭头、画笔、马赛克、文字、序号、微信式原位 OCR、**滚动长截图拼接**与**原生 MP4 区域录屏**（3 秒可视化倒计时、可选系统音频/麦克风、快捷键一键结束）。
- **一键「收录」直入工具条**：点击橙色 **「收录」** 直接存入截图历史并复制，**不再需要找文件夹存图、不弄脏桌面**；支持缩放/平移二次标注、条目重命名，以及在设置页随时检查官网更新。
- **截图历史回溯**：所有截图自动归档至「截图记录」页签，随时回看与二次标注。

<div align="center">
  <img src="docs/assets/demo-screenshot-collect.png" alt="Alt+A 精准截屏与一键收录进横向工具条" width="96%" />
</div>

---

### 4. 四大主题自由切换 · 11 只像素桌宠轻陪伴

- **四大精选主题**：内置 **磨砂液态玻璃（深色，默认）**、**磨砂液态玻璃（浅色）**、**经典浅色**、**经典深色**，高密度磨砂质感兼顾通透与清晰可读性。
- **11 只内置 32×32 动画桌宠**：包含 **像素橘猫（默认）**、**功德木鱼（单击敲击浮现 `功德+1`）**、**电电鼠**、**马里奥**、**钢铁侠**、**塞尔达** 等，支持独立改名与长周期轻养成。
- **满 `Lv.5` 解锁软件图标**：任一桌宠升至 `Lv.5` 后，可永久解锁将其设为 502Clip 的任务栏、窗口与系统托盘图标；同时内置 AI 提示词，支持导入自定义 `.502pet` 动画桌宠。

<div align="center">
  <img src="docs/assets/demo-themes-pets.png" alt="四大主题横向工具条对比与像素桌宠养成" width="96%" />
</div>

---

### 5. 按软件自动分库 · 全格式原生无损保存

- **按前台软件自动切换**：监听前台窗口（兼容 UWP 穿透），在 AutoShop、VS Code、微信、Excel、PPT、浏览器间切换时自动展示该软件专属剪贴板库，并支持多软件共享分组与「全局通用」置顶片段。
- **手动优先、可控自动**：默认不擅自打扰，复制后点 `+` 或按 `Alt + S` 即刻存入；也可在设置或托盘中随时开启自动捕获。
- **全格式二进制保真**：不仅支持纯文本、图片、文件列表（`CF_HDROP`）、HTML/RTF，还完整保留 PLC、CAD、设计软件的私有二进制剪贴板格式。

---

## 下载与快速上手

前往 [**官网 502clip.com**](https://502clip.com) 或 [**Releases 页面**](https://github.com/Soonpysii/502Clip/releases/latest) 下载最新版本：

- **标准安装包**（推荐，自动创建快捷方式并支持开机自启）：`502Clip-Setup-2.1.1.exe`
- **绿色便携版**（解压即用，数据与配置全部存在同目录）：`502Clip-Portable-2.1.1-win-x64.zip`

### 常用快捷键

| 快捷键 | 功能说明 |
| :--- | :--- |
| `Alt + V` | 展开 / 隐藏 502Clip 浮窗 |
| `Alt + S` | 将当前系统剪贴板一键存入当前软件列表 |
| `Alt + A` | 启动精准截屏（自动隐藏浮窗并在完成后恢复） |
| `Alt + T` | 置顶 / 取消置顶当前前台窗口 |
| `C`（截屏时） | 复制放大镜准星下像素的 HEX 色值 |

---

## 从源码构建

环境要求：Windows 10 / 11 + `.NET SDK`（支持编译 `net48`），打包安装包需安装 Inno Setup 6。

```powershell
# 1. 运行全量单元测试（含架构守卫与双语一致性测试）
dotnet test AgyClip.sln --verbosity minimal

# 2. 发布绿色便携版至 publish 目录
dotnet publish src\AgyClip\AgyClip.csproj -c Release -o publish

# 3. 生成安装包与便携压缩包（自动同步版本号）
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

架构设计与工程治理文档位于 `docs/architecture/`：
- [ARCHITECTURE.md](docs/architecture/ARCHITECTURE.md)
- [ADR.md](docs/architecture/ADR.md)
- [BACKLOG.md](docs/architecture/BACKLOG.md)

---

<div align="center">

Made with care by **SoonpySii** · 如果 502Clip 帮到了你，欢迎点一颗 **Star ⭐** 支持开源！

</div>
