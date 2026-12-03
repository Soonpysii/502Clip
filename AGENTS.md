# 502Clip 项目工程与发布规则

本文件为 502Clip 仓库的持久化项目规则，适用于所有后续开发、修订与发布任务。

## 1. 版本号与发布规则（强制）

- **唯一版本源**：`src/AgyClip/AgyClip.csproj` 中的 `<Version>` 是全项目的唯一版本号源。软件「关于」页、可执行文件属性、`installer/build-installer.ps1` 及产物文件名均由此自动同步。
- **每次修订必须升级版本号**：任何功能新增、问题修复或体验修订在打包/发布前**必须先递增 `<Version>`**，严禁复用或覆盖已发布的旧版本号与旧 GitHub Release：
  - **修订号（Patch，`1.0.x`）**：Bug 修复、性能优化、样式或文案微调。
  - **次版本号（Minor，`1.x.0`）**：新增可见功能或较大体验升级。
  - **主版本号（Major，`x.0.0`）**：重大架构变更或不兼容升级。
- **标准发布流程**：
  1. 在 `src/AgyClip/AgyClip.csproj` 中递增 `<Version>`（并同步更新 `src/AgyClip/app.manifest` 中的 `assemblyIdentity version`）。
  2. 运行全量测试：`dotnet test AgyClip.sln --no-restore --verbosity minimal`，确保全部通过（含架构守卫与双语一致性测试）。
  3. 发布便携版：`dotnet publish src\AgyClip\AgyClip.csproj -c Release -o publish`（严禁删除用户本地 `publish\502clip.db*` 与 `settings.json`）。
  4. 生成安装包与便携包：`powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1`（自动读取 `<Version>` 生成 `502Clip-Setup-{Version}.exe` 与 `502Clip-Portable-{Version}-win-x64.zip`）。
  5. 提交并推送代码至 `origin main`，创建对应新标签 `v{Version}` 并发布新的 GitHub Release（附带对应版本的安装包与便携包及变更说明）。

## 2. 运行时与性能基线

- **开箱即用运行时**：保持目标框架为 **`.NET Framework 4.8`（`net48`，`x64`）**，确保 Windows 10（1903+）与 Windows 11 无需安装额外 `.NET` 运行库即可直接运行，并保持轻量体积。
- **零着色器开销**：界面阴影统一使用纯 2D 半透明圆角边框实现，禁止重新引入 WPF `DropShadowEffect` 离屏着色器。
- **高刷与防死锁**：
  - 截屏覆盖层保持单拷贝 `BitBlt` + 四矩形遮罩 + `TranslateTransform` 辅助线 + 异步剪贴板编码。
  - 外部窗口置顶操作必须携带 `SWP_ASYNCWINDOWPOS`，边框跟随仅对已置顶窗口按 `(pid, tid)` 挂载 `EVENT_OBJECT_LOCATIONCHANGE` 并走纯 Win32 复用池快路径。

## 3. 品牌、文案与双语规范

- **作者与仓库**：作者与发布者统一为 `SoonpySii`，仓库地址为 `https://github.com/Soonpysii/502Clip`。
- **克制专业文案**：界面选项与按钮文字保持简明克制，避免堆砌冗长括号注释。
- **双语严格同步**：仅支持 `zh-CN` 与 `en-US`；新增或修改任何 `Str_*` 资源键时，必须在 `src/AgyClip/Services/AppLocalization.cs` 中成对补齐并通过 `LocalizationTests`。
