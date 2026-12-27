<div align="center">

<img src="src/AgyClip/Resources/502Clip.png" alt="502Clip Logo" width="88" />

# 502Clip

### 符合直觉的开源剪贴板管理工具，流光溢彩。

**简体中文** · [English](README.en.md)

[![Release](https://img.shields.io/github/v/release/Soonpysii/502Clip?color=FF6B00&label=Release&style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D4?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Runtime](https://img.shields.io/badge/.NET%20Framework%204.8-免装运行库-10B981?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Portable](https://img.shields.io/badge/Portable-2.08%20MB-6366F1?style=flat-square)](https://github.com/Soonpysii/502Clip/releases/latest)
[![Website](https://img.shields.io/badge/Website-502clip.com-0EA5E9?style=flat-square)](https://502clip.com)
[![License](https://img.shields.io/badge/Open%20Source-100%25%20Free-22C55E?style=flat-square)](https://github.com/Soonpysii/502Clip)

<br />

<img src="docs/assets/hero-banner.png" alt="502Clip v2.5.0 — 符合直觉的开源剪贴板管理工具，流光溢彩。" width="100%" />

</div>

---

## 为什么选择 502Clip？

多数剪贴板工具要么堆满弹窗与复杂配置，要么只会记录纯文本；而 502Clip 从日常真实办公与工程场景出发，把 **按软件归档剪贴板**、**局域网桌宠雷达隔空快传**、**零 App 手机扫码互传**、**长截图 / 原生录屏 / 离线 OCR**、**拖窗图钉置顶** 与 **磨砂液态玻璃 + 像素桌宠** 融进一条轻巧不打扰的悬浮工具条中。

| 维度 | 502Clip 体验 |
| :--- | :--- |
| **开箱即用** | 基于系统自带 `.NET Framework 4.8`，Windows 10 / 11 无需额外安装运行库；便携版仅 `2.08 MB`，安装包 `3.54 MB` |
| **默认贴边不打扰** | 全新安装默认以 **右侧贴边深色磨砂橘猫桌宠胶囊** 启动，悬停平滑展开，支持在完整面板、横条与竖条间自由切换并独立记忆位置 |
| **隐私安全** | 100% 纯本地运行，所有记录保存在单文件 `502clip.db`（SQLite）中，局域网快传不经任何云端服务器，支持随时备份与合并恢复 |
| **克制流畅** | 纯 2D 高刷渲染、零离屏着色器开销；隔空快传仅在切至页签时按需激活，桌宠闲置 10 分钟自动进入低功耗休眠 |

---

## 核心功能

### 1. 三种形态自由切换 · 点击流光直贴

支持 **完整面板**（四个页签：`当前软件 / 全部记录 / 截图记录 / 隔空快传`）、**竖向工具条**、**横向工具条** 一键互切，横竖条条目溢出时支持滚轮顺滑滑动：
- **不抢焦点直贴**：基于 Win32 `WS_EX_NOACTIVATE` + `SendInput`，开启 `⚡` 点击直贴后，单击胶囊即可直接粘贴到当前光标位置。
- **柔和流光反馈**：点击复制或直贴时，窗口全边缘优雅闪过 **1 次多彩流光**，取消传统文字跳动提示，轻盈顺眼。
- **桌宠贴边胶囊**：全新安装默认以右侧贴边橘猫胶囊启动；一键切换贴边模式不覆盖原有面板/横竖条记忆，鼠标滑入即刻展开、移开舒缓收回。

<div align="center">
  <img src="docs/assets/demo-glow.gif" alt="三种形态点击复制流光直贴演示" width="96%" />
</div>

---

### 2. 软件图钉置顶：把 Excel 小窗钉在 PPT 上直接复制

对照数据、写汇报、看图纸时，告别反复 `Alt + Tab` 切窗：
- **拖入即置顶**：按住 Excel、浏览器、手册等任意外部窗口标题栏，拖向 502Clip 工具条或面板松手，即刻设为全局置顶。
- **跨窗复制不掉底**：置顶窗口附带高辨识度 **品牌橙色实时跟随边框**（纯 Win32 异步定位防死锁），点回 PPT 粘贴数据时，Excel 小窗始终稳稳浮在最上方。
- **一键还原**：点击工具条 `📌 N` 徽章或按 `Alt + T` 随时取消置顶，退出软件自动恢复原状。

<div align="center">
  <img src="docs/assets/demo-pin-excel-ppt.png" alt="将 Excel 小窗图钉置顶在 PPT 上方直接复制数据" width="96%" />
</div>

---

### 3. `Alt + A` 精准截屏 · 长截图 · 原生 MP4 录屏 · 离线 PP-OCRv4

截完图还要想「存桌面还是存文档、起什么文件名、发完怎么清理」？502Clip 一步省去这些繁琐：
- **仿微信清爽框选与一键收录**：多屏高 DPI、`BitBlt` 单拷贝防卡顿、保底全屏框选、像素放大镜与 `C` 键取 HEX 色值；点击橙色 **「收录」** 直入「截图记录」页签并复制，支持重命名、星标收藏与滚轮缩放置顶二次编辑。
- **滚动长截图拼接**：采用 ZNCC 偏移对齐 + `StaticMask` 静态区域屏蔽 + 安全自动滚屏，有效降低固定导航栏造成的错位与灰块，完成后直接进入统一标注界面。
- **原生 H.264 MP4 区域录屏**：3 秒可视化倒计时，默认静音、可选录制系统音频或麦克风，支持截图快捷键一键结束；退出预览未保存时自动清理上次临时缓存。
- **所见即所得 OCR 与离线高精度引擎**：支持直接在截图上框选识别文字；可在设置中一键下载国内直连的离线 [**RapidOCR PP-OCRv4 引擎包**](https://502clip.com/downloads/502Clip-OcrEngine-PPOCRv4-win-x64.zip)，大幅提升复杂汉字与符号识别率。

<div align="center">
  <img src="docs/assets/demo-screenshot-collect.png" alt="Alt+A 精准截屏与一键收录进横向工具条" width="96%" />
</div>

---

### 4. 局域网「隔空快传」· 桌宠雷达 & 剪贴板全格式直发

跨设备传文件与剪贴板，不必再打开微信文件传输助手或插 U 盘：
- **按需激活与桌宠雷达**：切换至「隔空快传」页签即激活发现（长时间闲置自动休眠）；直观展示对方 **桌宠 + 设备名 + 局域网 IP**，右键对方桌宠即可选文件发送。
- **多流平稳高速引擎**：128 KB 切片进度回报 + 512 KB Socket 缓冲 + 2 秒滑动窗平滑测速 + 有序异步落盘，传输过程自动开启防休眠保护与边缘流光。
- **物理网卡隔离（杜绝 VPN/TUN 冲突）**：强制绑定物理局域网网卡（`IP_UNICAST_IF`），彻底避开代理虚拟网卡，传完文件 VPN 与外网依然正常。
- **任意剪贴板右键直传**：在任意剪贴板条目上右键选择「隔空快传给」，支持文本、图片、文件及私有二进制格式直发对方并自动写入对方系统剪贴板与 `502clip.db`。
- **无网 Wi-Fi 直连热点兜底**：无路由器场景可按需建热点/连对方热点；若检测到活动 TUN 代理网卡，开启前会给出明确安全确认提示。
- **局域网原生远程桌面（`v2.5.0` 新增）**：在隔空快传桌宠雷达上右键对方即可发起「远程桌面控制 / 仅观看屏幕」；基于纯 Windows 原生 **DXGI 抓屏 + 硬件/软件低延迟 H.264 60fps + 静止 250ms 自动 4:4:4 无损文字锐化 + 脏矩形兜底**，ECDH P-256 + AES-256 加密双通道，**免密码首次弹窗授权后永久记住（支持随时一键移除）**，完整支持多屏热切换、负坐标键鼠、双向剪贴板同步与拖放文件直传。

<div align="center">
  <img src="docs/assets/demo-airdrop.png" alt="502Clip 局域网隔空快传桌宠雷达、传输记录与无网 Wi-Fi 直连" width="96%" />
</div>

---

### 5. 零 App「手机扫码互传」· 实时进度与双向剪贴板

只要在同一 Wi-Fi 下，iPhone 与安卓手机无需安装任何 App，打开相机或微信扫码即可与电脑高速互传：
- **电脑端卡片实时反馈**：二维码卡片内置 **实时上传/下载进度条** 与 **「已从手机接收」** 列表（最多展示最近 20 条），一键打开保存目录。
- **手机端醒目到达与完成提示**：电脑向手机推送文件或文字时，手机网页顶部弹出橙色高亮横幅并带醒目下载按钮；下载完成后显示绿色 `✓ 已下载` 状态与提示。
- **安全局域网直连**：每次开启生成随机 12 位一次性会话令牌，关闭卡片即停止监听；支持 HTTP `Range 206` 断点续传与流式大文件读写，零云端中转。

<div align="center">
  <img src="docs/assets/demo-phone-qr.png" alt="502Clip 零 App 手机扫码互传双主题与手机端实时提示界面" width="96%" />
</div>

---

### 6. 桌宠陪伴、防休眠守护与内建更新

- **中英文自动互译 & `Alt × 2` 五层划词拾取**：含中文自动中译英、纯英文自动英译中（支持自定义 OpenAI / DeepSeek API → Bing → Google → MyMemory 4 级回退与 50 条持久化历史）；通过 UIA `Document` 直读与无损剪贴板兜底实现高可靠选区拾取（网页禁用 `oncopy` 或菜单抢焦仍可读），点击「复制译文」自动关闭。
- **双端同步「禁止电脑休眠」**：桌宠右键菜单与系统托盘右键菜单均内置 **「禁止电脑休眠」** 开关，开启后所有窗口形态边缘亮起 **2px 橙色指示线**；仅在当前运行会话生效，重启自动关闭不残留状态。
- **精修菜单、特效独立开关 & iOS 中性配色**：点击直贴移入桌宠右键菜单（橙色矢量勾选列与 `1.5px` 橙边）；设置支持独立开关「桌宠星光特效」与「边缘流光特效」；重写炭黑深色（`#191B1A`）与纯净 iOS 浅/深磨砂主题，同步 Win11 深色标题栏与橙色圆角复选框。
- **11 只 32×32 动画桌宠与越界星光**：包含 **像素橘猫（默认）**、**功德木鱼**、**电电鼠**、**马里奥**、**钢铁侠**、**塞尔达** 等，互动时支持越界 4 角星光散射动画；满 `Lv.5` 解锁设为任务栏/窗口/托盘图标，并支持导入自定义 `.502pet`。
- **16 套主题（4 套经典/液态玻璃 + 12 套自然 UI 配色）& 5%–100% 透度**：除经典浅色、炭黑深色与纯净 iOS 浅/深磨砂液态玻璃外，新增 **冰川青灰、午夜松林、季风苔藓、火山玄武、撒哈拉沙丘、深海暗潮、白桦暖纸、极光夜幕、薰衣草田、蕨影幽谷、珊瑚礁湖、高山暮色** 共 12 套 AAA 对比度自然配色，同步 Win11 原生标题栏底色与横竖条和谐色板；设置支持色卡圆点实时预览，关于页内置来自 `502clip.com` 的一键检查更新。
- **智能工具条位置记忆**：首次拖动、缩放或切形态自动记住当前软件的横/竖工具条位置与形态并点亮橙色标记点；记录后锁定防误碰，点击软件图标即可手动更新、右键清除（完整形态不记录）。

<div align="center">
  <img src="docs/assets/demo-companion-extras.png" alt="502Clip 桌宠右键禁止电脑休眠与深浅双主题截图收录重命名" width="96%" />
</div>

<br />

<div align="center">
  <img src="docs/assets/demo-themes-pets.png" alt="四大主题横向工具条对比与像素桌宠养成" width="96%" />
</div>

---

## 按软件自动分库 · 全格式原生无损保存

- **按前台软件自动切换**：监听前台窗口（兼容 UWP 穿透），在 AutoShop、VS Code、微信、Excel、PPT、浏览器间切换时自动展示该软件专属剪贴板库，并支持多软件共享分组与「全部记录」总览。
- **手动优先、可控自动**：默认不擅自打扰，复制后点 `+` 或按 `Alt + S` 即刻存入；也可在设置或托盘中随时开启自动捕获。
- **全格式二进制保真**：完整保留纯文本、图片、文件列表（`CF_HDROP`）、HTML/RTF 及 PLC、CAD、设计软件的私有二进制剪贴板格式。

---

## 下载与快速上手

前往 [**官网 502clip.com**](https://502clip.com) 或 [**Releases 页面**](https://github.com/Soonpysii/502Clip/releases/latest) 下载最新版本 **v2.4.1**：

- **标准安装包**（推荐，自动创建快捷方式并支持开机自启）：`502Clip-Setup-2.4.1.exe`（`3.49 MB`）
- **绿色便携版**（解压即用，数据与配置全部存在同目录）：`502Clip-Portable-2.4.1-win-x64.zip`（`2.01 MB`）
- **离线高精度 OCR 引擎包**（可选，国内高速直链）：[`502Clip-OcrEngine-PPOCRv4-win-x64.zip`](https://502clip.com/downloads/502Clip-OcrEngine-PPOCRv4-win-x64.zip)

### 常用快捷键

| 快捷键 | 功能说明 |
| :--- | :--- |
| `Alt + V` | 展开 / 隐藏 502Clip 浮窗 |
| `Alt + S` | 将当前系统剪贴板一键存入当前软件列表 |
| `Alt + A` | 启动精准截屏（自动隐藏浮窗并在完成后恢复；录屏中可再次按下结束录制） |
| `Alt + T` | 置顶 / 取消置顶当前前台窗口 |
| `Alt × 2` | 划词自动中英文互译（5 层无损选区拾取，可自定义快捷键） |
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
