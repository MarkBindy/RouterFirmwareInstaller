# AGENTS.md — RouterFirmwareInstaller（路舟）项目上下文记忆

> 用途：供后续新开会话直接读取，快速理解 `RouterFirmwareInstaller-main-fixed` 的架构、硬性约束、已完成修复与验收清单，避免重复踩坑或回退已有改动。  
> 仓库地址：`https://github.com/MarkBindy/RouterFirmwareInstaller`  
> 最近核验时间：2026-12-27

---

## 1. 项目概览

- **项目名称**：`RouterFirmwareInstaller`（桌面端应用标题：`路舟`）
- **形态**：
  - Windows 桌面端（`desktop/`）：C# / WPF（`.NET Framework 4.0`，`x64`）单文件构建，负责固件目录浏览、下载/本地导入、校验、U 盘/TF 卡写入及 SSH 路由器初始化预检。
  - 静态 Web 前端（`web/`）：配合 `update_catalog.py` 与 `run_panel.py` 使用。
  - GitHub Actions（`.github/workflows/`）：自动更新目录/预设、校验 `web/catalog.json`、发布 Release。
- **构建命令（Windows）**：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\build-windows.ps1
  ```
  使用 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 编译输出 `dist\RouterFirmwareInstaller.exe`（构建脚本同时嵌入 `web/catalog.json`、`desktop/InstallerWindow.xaml`、`istore-overlay.img.gz`、`firstboot-profiles.json.gz`、Logo/Icon 与字体资源）。

---

## 2. 目录结构与核心模块

| 路径 | 规模 | 职责与核心类型 |
| :--- | :--- | :--- |
| `build-windows.ps1` | 2.6 KB | Windows 下调用 .NET 4.0 `csc.exe` 打包单文件 EXE |
| `update_catalog.py` | 22.3 KB | 拉取并生成 `web/catalog.json`，含 `MAX_RESPONSE_BYTES = 16 * 1024 * 1024` 响应大小限制 |
| `run_panel.py` | 1.1 KB | 本地 Web 面板启动入口 |
| `desktop/InstallerWindow.cs` | 1,705 行 | 主窗口逻辑（`Program`, `InstallerWindow`, `DeviceRow`, `ImageRow`），含下载校验、主题联动、SSH 连接与初始化脚本生成 |
| `desktop/InstallerWindow.xaml` | 947 行 | 主窗口 UI 与全套主题资源/控件模板（含 `ListBox` / `ComboBox` / `ModeTabBar` / `SshPane`） |
| `desktop/FirstBoot.cs` | 548 行 | 首启配置补丁（`FirstBootSettings`, `Sha512Crypt`, `FirstBootImage`, `FirstBootProfile`, `BootPatch`） |
| `desktop/WindowsMedia.cs` | 359 行 | Windows 磁盘枚举、安全弹出（`MediaDisk`, `WindowsMedia`, `MediaEject`, `PropertyKey`） |
| `desktop/RawMedia.cs` | 256 行 | 镜像原始写入与校验（`RawMedia`, `MediaJob`, `MediaReport`, `MediaWorker`） |
| `desktop/FirmwareFiles.cs` | 227 行 | 下载缓存、随机 GUID `.part` 文件、导出原子替换与闲置超时（`FirmwareFiles`, `StagedImage`） |
| `desktop/FirmwareCatalog.cs` | 217 行 | 目录解析与 URL 安全校验（`FirmwareCatalog`, `FirmwareSource`, `FirmwareDevice`, `FirmwareImage`, `CatalogText`） |
| `desktop/installer.manifest` | 1.3 KB | Windows UAC/DPI 清单 |
| `desktop/assets/` | — | 字体（`regular.ttf`, `semibold.ttf`）、Logo/Icon、`istore-overlay.img.gz`、`firstboot-profiles.json.gz` 及生成脚本 |
| `web/catalog.json` | 3.15 MB | 四源固件目录（生成时间 `2026-12-26T10:59:35+00:00`） |
| `web/match.mjs` / `web/app.mjs` / `web/index.html` / `web/styles.css` / `web/probe-router.sh` | — | Web 端匹配逻辑、界面与路由器探测脚本 |
| `.github/workflows/update-presets.yml` | 6.6 KB | 定时/手动更新预设、校验 `catalog.json`、发布 Release |
| `.github/workflows/publish-luzhou-v0.9.7.yml` | 5.0 KB | 手动触发发布工作流（含 `verify_only`、`publish_after`、`publish_until` 输入） |

---

## 3. 硬性兼容性与环境约束（修改前必读）

1. **严格 C# 5 / .NET Framework 4.0 语法**：
   - `build-windows.ps1` 使用 `Framework64/v4.0.30319/csc.exe`。
   - **禁止使用**：字符串插值 `$"..."`、空条件 `?.`、`nameof`、表达式体成员 `=>`、模式匹配等 C# 6+ 语法。
   - **注意转义**：普通 C# 字符串中正则点号必须写为 `\\.`，禁止写成 `\.`（曾导致 `CS1009: 无法识别的转义序列`）。
2. **WPF XAML `StaticResource` 顺序**：
   - 所有被 `StaticResource` 引用的样式/画刷必须**先定义后引用**，不得出现前向引用（曾导致运行时报错 `无法找到名为“KeyFocus”的资源`）。
3. **SSH 一键初始化脚本长度限制（`cmd.exe` 8,191 字符）**：
   - 远端执行时，`BuildSshInitScript` 输出必须经 `GZipStream` + Base64 压缩传输，远端按 `(base64 -d 2>/dev/null || openssl base64 -d -A) | (gzip -dc 2>/dev/null || zcat) | sh` 解压执行。
   - 保留 `cmdArgs.Length > 7900` 保护阈值（当前约 6,732 字符）。
   - 「复制脚本」按钮仍输出明文脚本。
4. **Linux 沙盒环境限制**：
   - 沙盒内无 `csc.exe`（Windows 编译需由用户本地或 GitHub Actions 完成）且无 `zip` CLI（打包请用 Python `zipfile`）。
   - 提交/交付说明中必须如实标注未做 Windows 实机编译。

---

## 4. 已完成的核心改动与设计决策

### 4.1 UI 与深色主题修复
- **标题栏与标签栏对齐**（`InstallerWindow.xaml` / `InstallerWindow.cs`）：
  - Row 0 `Border` 设置 `Panel.ZIndex="2"`；左侧占位列命名 `TitleCatalogSpacer` 并在 `LayoutRoot.SizeChanged` 中与 `CatalogColumn` 动态同步宽度（`catalogWidth + 22`）；标签栏命名 `ModeTabBar`（`VerticalAlignment="Bottom" Margin="0,0,0,-10"`）。
  - `SshPane` 内 `StackPanel` 移除 `MaxWidth="620" HorizontalAlignment="Left"`，改为 `HorizontalAlignment="Stretch"`。
- **白框与禁用态闪白修复**：
  - 为 `ListBox` 增加自定义 `ControlTemplate`，移除系统默认白色禁用背景，禁用态 `ListBoxItem` 使用 `Opacity="0.62"`。
  - 为 `ComboBox`（特别是 `MediaList`）和 `ComboBoxItem` 补齐完整深色主题 `ControlTemplate`。
  - 将 `KeyFocus` 样式定义移至 `PopupText` 之前，消除全部 `StaticResource` 前向引用。
- **无上游 SHA-256 的显示文案**：
  - `SetDropHighlight()` 在 `Image.sha256` 为空时显示 `"已就绪（未提供上游 SHA-256）"`，不再误报 `"SHA-256 校验通过"`。

### 4.2 SSH 初始化脚本与软件源机制（`InstallerWindow.cs`）
- **包检测 `pkg_installed()`**：兼容 `apk info -e`、`opkg list-installed`、`opkg status`、`/usr/lib/opkg/info/*.control` 及运行时文件（`.lmo`、`luci_statistics`、`thermal.so`）。
- **超时与国内镜像切换**：
  - `run_to()` 超时控制（update 25s / cache 30s / online 60s）。
  - `has_local_cache()`、`feed_files()`、`restore_feeds()`、`switch_cn_mirror()`：仅重写 `downloads.openwrt.org` / `downloads.immortalwrt.org` 至清华/中科大/阿里云镜像，修改前备份为 `.rfi.bak`，全部失败自动还原。
  - 共享 `PKG_UPDATED`（0/1/2）状态，避免 HTTPS、`openssl-util` 回退、`zhCn`、`temp` 重复执行 `apk update`；HTTPS 启用前先检查本地 `openssl` / `px5g-mbedtls` / `px5g`。
- **首启迁移与 OpenBox / OpenClash**：
  - 移除 `FirstBoot.cs` 中不可靠的伪首启扩展选项（`expandDisk`、`installZhCn`、`installTempMonitor`、`installOpenBox`、`installOpenClash` 等及 `/etc/rfi-post.sh` 占位）。
  - 首启页保留 `GotoSshFromFirstBoot` 引导跳至 SSH 页签。
  - SSH 页签新增 `SshInitOpenBox`（含 `SshOpenBoxPortRow`，默认端口 `3036`，避开 `22/80/443/9095/7853/7854/7891`）和 `SshInitOpenClash`，两者互斥，执行前仅做初步预检（含 `PORT_CHK` 缺失 `ss`/`netstat` 提示，以及 `firewall4` / `dnsmasq-full` 初步检测）。
- **动态网口解析**：
  - `FirstBoot.cs` 和 `BuildSshInitScript` 均移除硬编码 `@device[0]` 与 `0..5` 上限，改为解析 `uci show network`；若 `eth0` 从 `ports` 移除失败则中止并从 `.rfi.bak` 还原。

### 4.3 安全与健壮性加固（P1 / P2 / 复审 N1–N5）
- **SSH 输入校验**：`IsSafeSshHost()`（严格 DNS label 正则 + `IPAddress.TryParse`）、`IsSafeSshUser()`（`[A-Za-z0-9._-]+`，最长 64，禁止 `-` 开头），在 `TryBuildSshCommand`、`ProbeSshAsync`、`RunSshInitAsync` 统一强制校验。
- **镜像校验与原子导出**：
  - `WriteAsync` 在 `Image.sha256` 为空时弹确认框；导出 `.sha256` 时写注释头，并用 `shaSaved` 单独捕获/提示 `IOException` 与 `UnauthorizedAccessException`。
  - `FirmwareFiles.PrepareRawAsync` 对 `.img` 调用 `RawMedia.CheckImage()`；`ExportImageAsync` 先写临时文件校验后再原子替换目标。
  - `FirmwareFiles.cs` 下载使用随机 GUID `.part` 文件并在缓存目录清理过期 `*.part`；`CopyVerifiedAsync` 为每次 `ReadAsync` 加 30 秒闲置超时。
  - `FirmwareCatalog.ImageUri()` 校验 `IsDefaultPort`、空 `UserInfo`/`Fragment` 以及 URL basename 与 `image.name` 一致。
- **目录抓取与匹配**：
  - `update_catalog.py` 先分类 `sdcard` / `factory` 再分类 `firmware`，并限制响应体不超过 16 MiB。
  - `web/match.mjs` 允许非 x86 手动选择 `firmware` `.img`/`.img.gz`。

### 4.4 GitHub Actions 工作流（`.github/workflows/`）
- **`update-presets.yml`**：
  - 顶层 `concurrency` 防并发；顶层 `permissions: contents: read`（仅在需要的 job 授权 write）；设置 `timeout-minutes: 30 / 20`。
  - 所有 5 处 `uses:` 均已锁定 40 位 SHA（解压覆盖时**严禁回退回 tag**）：
    - `actions/checkout@11bd71901bbe5b1630ceea73d27597364c9af683 # v4.2.2`（L23, L131）
    - `actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02 # v4`（L116, L165）
    - `softprops/action-gh-release@3bb12739c298aeb8a4eeaf626c5b8d85266b0e65 # v2`（L151，注：v2.6.2 为 v2 终版，后续若升级 Node 24 需迁移 v3）
  - **目录校验关键规则**：设备唯一性必须按 **`(d.get('target') or '', d.get('id') or '')`** 组合校验！因为 OpenWrt / ImmortalWrt 下每个 `target` 各自都会有一个 `id == "generic"` 的设备，只按 `id` 判重会报错 `AssertionError: Duplicate/empty id generic in openwrt`。
  - 含分源域名白名单与缺失 SHA-256 数量 `::warning::` 统计。
- **`publish-luzhou-v0.9.7.yml`**：
  - 已移除过期 `schedule:` 定时任务；仅保留 `workflow_dispatch`，默认 `verify_only: true`，并可自定义 `publish_after` / `publish_until`。

---

## 5. `web/catalog.json` 结构与当前快照

顶层键：`['openwrt', 'istore', 'immortalwrt', 'fanchmwrt', 'generated']`（镜像嵌套在各 `devices[i].images` 中，基础地址字段名为 `base`）。

| 源 | `base` | 设备数 | 镜像数 | 缺失 SHA-256 数 |
| :--- | :--- | ---: | ---: | ---: |
| `istore` | `https://fw.koolcenter.com/iStoreOS/` | 43 | 27 | 0 |
| `openwrt` | `https://downloads.openwrt.org/releases/25.12.7/targets/` | 1,955 | 5,169 | 0 |
| `immortalwrt` | `https://downloads.immortalwrt.org/releases/25.12.2/targets/` | 1,928 | 4,952 | 0 |
| `fanchmwrt` | `https://download.ttcoder.cn/` | 64 | 782 | 782 |

> 说明：`fanchmwrt` 上游本身不提供 SHA-256，因此缺失 782 条属于正常现象，UI 端已区分提示。

---

## 6. 每次修改后的自检清单

新会话增改代码并重新打包前，请按改动范围执行以下校验：

1. **C#（`desktop/*.cs`）**：
   - 大括号 `{` / `}` 平衡校验为 0。
   - 非注释字符串转义扫描（确认无 `CS1009` 非法转义如 `\.`）。
   - 未引入 C# 6+ 语法（`$"..."`、`?.`、`nameof` 等）。
2. **XAML（`desktop/InstallerWindow.xaml`）**：
   - XML 良构解析通过。
   - 扫描全部 `{StaticResource Key}` 确认定义位置早于首次引用（0 前向引用）。
3. **SSH 初始化脚本（`BuildSshInitScript`）**：
   - 导出后通过 `sh -n` 语法检查。
   - 确认 GZip + Base64 后的 `cmdArgs.Length < 7900`（低于 `cmd.exe` 8,191 限制）。
4. **GitHub Actions 与 `web/catalog.json`**：
   - YAML 可解析，且所有 `uses:` 保持 40 位 SHA 锁定。
   - 校验 `catalog.json` 时按 `(target, id)` 判重并跑通全部 4 个源。
5. **打包与交付**：
   - 使用 Python `zipfile` 打包 `RouterFirmwareInstaller-main-fixed.zip`，确认包含隐藏目录 `.github/workflows/`（避免 `find ... -not -path '*/.*'` 漏掉）。
   - 若涉及 Windows 编译，明确提示用户本地执行 `powershell -ExecutionPolicy Bypass -File .\build-windows.ps1` 验证。
