# RouterFirmwareInstaller（路舟）全量代码审查报告

- **审查对象**：`c:\Users\Administrator\Downloads\RouterFirmwareInstaller-main`（初审基线：`1d6a69e` → 复审：`74f2ff0` → 三审：`f177086`）
- **审查时间**：2026-12-30
- **审查维度**：正确性、安全性、边缘情况、性能、易维护性、CI/Web/脚本一致性
- **前置上下文**：已读取云端 `Agent.md`（确认 4.11 轮 P0/P1 修复背景及 C# 5 / .NET 4.0 / XAML 硬性约束）

---

## 零、三审结论（`f177086`）

- **Windows `.NET 4.0` C# 编译（`/warn:4`）**：**已通过（退出码 0，0 错误，0 警告）**。
- **`NEW-1`～`NEW-5` 复核结果**：
  - `NEW-1`（UTF-8 无 BOM `.cmd`）：**已修复**（[InstallerWindow.cs:4141](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4141) 改为 `new System.Text.UTF8Encoding(false)`）。
  - `NEW-2`（重试改目标密码快照校验）：**已修复**（[InstallerWindow.cs:2290-2314](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2290-L2314) 按 `expectedTargetKey` / `launchKey` 精确核对 `activeSshDevice`）。
  - `NEW-3`（Open-Box / OpenClash 子 shell `trap` 隔离）：**已修复**（[QkaAutomationScripts.cs:323-354](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L323-L354)、[QkaAutomationScripts.cs:418-451](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L418-L451) 均已用 `( ... )` 包裹）。
  - `NEW-4`（`pendingTempCmdFile` early return 清理）：**已修复**（仅在不支持 ConPTY 的外部回退分支会留下未用临时文件，建议顺手删掉，影响极小）。
  - `NEW-5`（POSIX `awk`、`LaunchSsh` 私钥路径引号拦截、`scp --`）：**部分修复，但 `OC_URL` 正则引入新阻断缺陷 `NEW-6`**。

### 新发现与修复验证（`NEW-6`）

| 编号 | 级别 | 位置 | 状态与验证 |
| --- | --- | --- | --- |
| **NEW-6** | **P0（语法错误 / 命令替换）** | [QkaAutomationScripts.cs:416](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L416) | **已修复并实测通过**（工作区改动，未提交）：已将 `OC_URL` 正则从双引号内含未转义反引号的排除法字符类，替换为白名单 `[A-Za-z0-9._~/%+-]+`。经 `csc.exe /warn:4` 重编（退出码 0）并反射生成真实脚本后：Git `sh.exe -n` 退出码 0；正常 OpenClash Release URL 命中；含反引号/分号的恶意 URL 返回空。 |

### 全量 Shell 脚本实测（`C:\Program Files\Git\bin\sh.exe -n`）

| 脚本 | 结果 | 备注 |
| --- | --- | --- |
| `OnlinePluginsRunner.sh`、`web/probe-router.sh` | `exit=0` | 语法通过；OAF 独立包已限制仅从 `sha256sums.txt` 清单安装 |
| `phase1.sh`、`phase2.sh`、`expand.sh`、`openbox.sh`、`openclash.sh` | `exit=0` | 反射生成后语法全部通过；`dnsmasq-full` 增加模拟预检、`phase2` 增加 sysfs 分区兜底与 0 值告警 |
| `ssh_init_openbox.sh`、`ssh_init_openclash.sh` | `exit=0` | 反射调用 `BuildSshInitScript`（全选项开启）语法通过 |
| `firstboot.sh`（全选项开启） | `exit=0` | 短凭据 **`3472 / 4096`** 字节；满额 128B+128B PPPoE **`3718 / 4096`** 字节（较此前 4677 压缩 1,205 字节，且已在 `TryReadFirstBoot` 前置校验） |

### 本轮一并收尾的剩余项（均在工作区，未提交）

- **已修复并编译/静态验证**：`NEW-6`、`P1-2`、`P1-3`（OAF 清单限制）、`P1-11`（`BuildPhase2Script` sysfs 兜底与 0 值告警、`/overlay` 备份空间检查与 `latest` 覆盖、`dnsmasq-full` 模拟预检）、`P1-12`（主线程异步哈希）、`P2-1`（明确标注「CPU（开机均值）」）、`P2-2`（损坏配置 `.corrupt.*.bak` 备份与随机 `.tmp`）、`P2-3`（`RFI_NEED_REBOOT=1` 整行正则）、`P2-4`（按源域名收窄重定向白名单）、`P2-5`（`FirmwareCatalog` 空值防护）、`P2-8`（Web 面板 FanchmWrt 计数、无哈希隐藏校验按钮、预扩容 `startsWith`、`firmware` 标签与外部 URL 协议白名单）、`P2-9`（CI 取消排队任务 + artifact 解压到临时目录、`type(sz) is int`、分区重叠前排序）。
- **明确延后（非阻断）**：`P2-10`（将 5,646 行 `InstallerWindow.cs` 拆分为多个控制器文件，留待后续独立重构）、CI 中 `build-windows` 与 `commit-updates` 执行顺序调整、以及 `P0-5` 的上游 Open-Box/OpenClash 固定 SHA-256（需你决定是否按版本锁死哈希）。
- **环境说明**：本机未安装 Python / Node，`update_catalog.py`、`generate_presets.py`、`web/*.mjs` 与 `.github/workflows/update-presets.yml` 仅做静态走查（CI 7 处 `uses:` 均确认 40 位 SHA 锁定）。

---

## 零、复审结论（`74f2ff0`，已归档）

- **Windows `.NET 4.0` C# 编译（`/warn:4`）**：**已通过（退出码 0，0 错误，0 警告）**。
- **改动规模**：6 个文件，`+436 / -92` 行（`ConPtyTerminal.cs`、`FirstBoot.cs`、`InstallerWindow.cs`、`PluginCatalog.cs`、`QkaAutomationScripts.cs`、`OnlinePluginsRunner.sh`）。

### 本次复审新发现 / 回归问题（需优先修复）

| 编号 | 级别 | 位置 | 问题与改进建议 |
| --- | --- | --- | --- |
| **NEW-1** | **P0（功能失效）** | [InstallerWindow.cs:4098](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4098)、[PluginCatalog.cs:632](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L632) | **OAF 临时 `.cmd` 编码与 `chcp 65001` 冲突**：`File.WriteAllText(tempCmdPath, tempCmdContent, Encoding.Default)` 在中文 Windows 下以 **GBK（CP936）** 写入，但脚本第 2 行执行 `chcp 65001 >nul` 切到 UTF-8，会导致中文提示乱码，且本地路径含中文时 `scp` 直接找不到文件。**修复**：改用 `new UTF8Encoding(false)`（无 BOM UTF-8）。 |
| **NEW-2** | **P1（安全）** | [InstallerWindow.cs:2277-2279](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2277-L2279) | **重试切换目标后仍可能跨设备自动填密码**：`LaunchCustomExecutableInTerminal()` 无条件快照 `activeSshDevice.EncryptedPassword`，未核对本次启动的实际 `(user, host, port)` 是否与 `activeSshDevice` 一致。当用户在不可达重试弹框修改了目标（`userOverrodeTarget == true`）时，仍会把设备 A 的保存密码发给设备 B。**修复**：将 `expectedTargetKey` 传入 `LaunchCustomExecutableInTerminal()`，仅在匹配 `activeSshDevice` 时快照密码；否则置 `terminalSessionEncryptedPassword = null`、`terminalAwaitingInitialAuth = false`。 |
| **NEW-3** | **P1（可靠性）** | [InstallerWindow.cs:4196](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4196)、[QkaAutomationScripts.cs:324](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L324)、[QkaAutomationScripts.cs:417](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L417) | **POSIX `trap` 相互覆盖**：`BuildSshInitScript()` 注册了 `trap 'restore_feeds' EXIT INT TERM`，但 Open-Box / OpenClash 的 `trap 'rm -f "$OB_SCRIPT"' EXIT INT TERM` 与 `trap 'rm -f "$OC_PKG"' EXIT INT TERM` 会**直接覆盖**前者；一旦在安装 Open-Box/OpenClash 时发生中断，已切换的国内软件源将不再恢复。**修复**：将 Open-Box / OpenClash 下载与清理放进子 shell `( ... )`，或在 `BuildSshInitScript()` 顶部使用统一 `cleanup_all()` 函数维护待删文件列表与 `restore_feeds`。 |
| **NEW-4** | **P1（资源泄漏）** | [InstallerWindow.cs:2288-2289](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2288-L2289)、[InstallerWindow.cs:4099](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4099) | **取消/超长时泄漏 `pendingTempCmdFile`**：`pendingTempCmdFile` 仅在通过会话存在确认弹窗与长度检查后才被取出清理；若用户点击「取消」或触发 `commandLine.Length > 28000`，临时 `.cmd` 会留在 `%TEMP%` 且变量未清空（污染下一次无关启动）。**修复**：在 `LaunchCustomExecutableInTerminal()` 入口先取出局部变量并清空 `pendingTempCmdFile`，确保所有 early return 分支都会删除该临时文件。 |
| **NEW-5** | **P2（边缘）** | [InstallerWindow.cs:4280](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4280)、[FirstBoot.cs:198](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirstBoot.cs#L198)、[QkaAutomationScripts.cs:414](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L414)、[InstallerWindow.cs:2505](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2505) | ① 两处 `eth0->WAN` 的 `sed` 仍残留非 POSIX 的 `'\?` 基本正则（可改用 `sed -n "s/...\.name='\?...\?/\1/p"` → 拆两行或 `sed -E`）；② OpenClash `OC_URL` 正则 `[^"]+` 未排除空白与 `$`/反引号，后续 `for _cand in $OC_CANDS` 非引号展开时建议改为 `[^"[:space:]'$`\\;&|]+`；③ `LaunchSsh()` 拼接 `activeSshDevice.PrivateKeyPath` 未像 `ProbeBatchMode()` 一样拦截引号/换行；④ `BuildOafTempCmdScript()` 中 `scp` 未加 `--` 选项结束符。 |

### 初审 28 项修复状态矩阵

- **已完全修复（14 项）**：`P0-1`（`CS0266`）、`P0-6`（`BuildScpAndInstallCommand` 转义与 `printf '%s'`）、`P1-1`（`PrepareAsync` 无 SHA-256 提示）、`P1-4`（`pkg_in_repo` 前缀碰撞 & `pkg_installed` 死代码）、`P1-5`（`ProbeBatchMode` 参数校验）、`P1-6`（`OpenGuide` URL Scheme）、`P1-7`（`IsStrictUnicastIpv4`）、`P1-8`（`ConPtySession` `attributeListInitialized` & 退出竞态）、`P1-9`（`CheckTcpReachableAsync` & `WaitForTcpPort`）、`P1-10`（`PromptExpandRebootAndWait` 目标快照）、`P2-6`（`CheckSelection` 去重/后置哈希/`SHA256.Create()`）、`P2-7`（`ShowOafOfflineDialog` 取消按钮）——以及 `P0-2`、`P0-3`、`P0-4`、`P0-5` 的核心修复路径均已落地。
- **部分修复（5 项）**：
  - `P0-2`：ConPTY OAF 上传已接通，但受 `NEW-1`（GBK/UTF-8 编码冲突）与 `NEW-4`（临时 `.cmd` 泄漏）影响。
  - `P0-3`：已加 `terminalAwaitingInitialAuth`，但受 `NEW-2`（重试改目标仍快照原设备密码）影响，且仍用宽泛 `Contains("password:")`。
  - `P0-4`：已同步 `backup_feeds`/`restore_feeds`/`trap`/POSIX `sed`，但受 `NEW-3`（Open-Box/OpenClash `trap` 覆盖）与 `eth0->WAN` 残留 `'\?` 影响。
  - `P0-5`：默认不再回退未固定 SHA-256 第三方镜像且已加 `ValidateHttpsGithubUrl`，但 `OC_URL` 正则可再收紧且 Open-Box/OpenClash 仍未传入固定 `expectedSha256`。
  - `P1-2` / `P1-3` / `P1-11`：`FirstBoot.cs` 0 口保护已补（仍缺 4 KiB 前置校验）；`OnlinePluginsRunner.sh` `safe_extract_tgz` 已改动态日期解析（`install_oaf_offline` 仍用 `find "$_dir"` 未限定只装清单内文件）；`BuildPhase2Script` 已加路径校验和 sysfs 兜底（但 `ACTUAL_LOOP_BYTES == 0` 仍跳过检查，`rollback_dm_on_fail` 预下载与 `/overlay` 备份空间检查未改）。
- **尚未改动（多为非阻断优化）**：`P1-12`（`InstallerWindow.cs:800, 2561` 主线程同步 `HashFile`）、`P2-1`（CPU 开机均值）、`P2-2`（配置损坏备份/随机 `.tmp`）、`P2-3`（`rfi_need_reboot=1` 整行匹配，仍在 `InstallerWindow.cs:2159`）、`P2-4`（按源映射重定向白名单）、`P2-5`（`FirmwareCatalog` 空值防护）、`P2-8`（Web 面板 FanchmWrt）、`P2-9`（CI job 顺序与临时目录解压）、`P2-10`（拆分 `InstallerWindow.cs`）。

---

## 一、实测验证摘要（初审记录）

| 检查项 | 方法 | 结果 |
| --- | --- | --- |
| Windows `.NET 4.0` C# 编译（`/warn:4`） | 使用 `csc.exe` 输出至 scratch 目录（未改动工作区） | **失败（退出码 1）**：`desktop\InstallerWindow.cs(3808,41): error CS0266`（`long` 无法隐式转换为 `int`） |
| `desktop/InstallerWindow.xaml` 结构与资源检查 | XML 解析 + `{StaticResource}` / `{DynamicResource}` / `x:Key` / `x:Name` 扫描 | XML 良构；0 重复 `x:Key`；`UiTypeface` 为运行时注入资源（正常）；`StaticResource {x:Type ...}` 合法 |
| `desktop/assets/plugin-catalog.json` | Schema 与引用完整性校验 | 6 分类 / 100 插件；0 重复 ID、0 非法包名、0 孤立分类、0 悬空冲突引用 |
| Python / Node 本地运行时 | `python --version` / `node --version` | 本机未安装 Python / Node（已通过人工静态全量走查 `*.py`、`*.mjs`、`*.sh` 与 YAML） |
| 工作区洁净度 | `git status -s` | 无改动 |

> [!CAUTION]
> **当前 HEAD（`1d6a69e`）无法通过 Windows 编译**，且存在 OAF 离线上传被静默跳过、SSH 自动密码泄漏风险、`BuildSshInitScript` 未同步 4.11 安全加固等多项 P0/P1 实锤问题。建议在推送或触发 GitHub Actions 发布 Release 前优先修复 P0 项。

---

## 二、问题总览

| 级别 | 数量 | 核心主题 |
| --- | ---: | --- |
| **P0（阻断 / 高危）** | 6 | 编译报错 `CS0266`、OAF 离线 SCP 上传在 ConPTY 下静默跳过、SSH 自动密码可被远端输出触发/跨设备泄漏、`BuildSshInitScript` 软件源回滚未加固、Open-Box/OpenClash 未固定 SHA-256 直跑第三方镜像脚本/未签名包、`BuildScpAndInstallCommand` 转义与注入风险 |
| **P1（重要缺陷 / 边缘风险）** | 12 | `PrepareAsync` 无校验值仍提示「SHA-256 校验通过」、`OpenGuide` 未校验 URL scheme、`FirstBoot.cs` `eth0->WAN` 缺 0 口保护与 4 KiB 溢出风险、`OnlinePluginsRunner.sh` `safe_extract_tgz` 字段解析与未校验额外文件问题、`pkg_in_repo` 前缀误判、`ProbeBatchMode` 参数注入、`ConPtySession.Dispose` 竞态、`CheckTcpReachableAsync` 未观察异常、重启轮询读取变动后 UI、主线程同步算哈希等 |
| **P2（易维护性 / 性能 / 中低风险）** | 10 | 5,646 行上帝类、三处重复 Shell 逻辑、CPU 使用率实为开机均值、`rfi_need_reboot=1` 易被回显误触发、`ShowOafOfflineDialog` 缺取消按钮、Web 面板 FanchmWrt 筛选/校验/计数缺陷、CI 上传前未先验证编译等 |

---

## 三、P0 阻断与高危问题

### P0-1：`InstallerWindow.cs` 编译失败（`CS0266`）

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L3784) / [InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L3808)
- **问题**：4.11 轮将 `PluginBatchCheckResult.EstimatedMinOverlayMb` 改为 `long`，但 `RunPluginSshAsync()` 仍用 `int estimatedMinOverlayMb = 0;` 接收，实测 `csc.exe` 报错：
  ```text
  desktop\InstallerWindow.cs(3808,41): error CS0266: 无法将类型“long”隐式转换为“int”。存在一个显式转换(是否缺少强制转换?)
  ```
- **影响**：本地无法生成 `dist\RouterFirmwareInstaller.exe`；若触发 GitHub Actions，`commit-updates` 会先提交更新后的 `catalog.json` / `firstboot-profiles.json.gz`，随后 `build-windows` 失败。
- **建议**：将 `InstallerWindow.cs:3784` 的 `int estimatedMinOverlayMb = 0;` 改为 `long estimatedMinOverlayMb = 0;`，并重新执行 `.\build-windows.ps1`。

---

### P0-2：ConPTY 模式下 OAF 离线包 SCP 上传与远端校验被完全跳过

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L3978-L3993)
- **问题**：
  ```csharp
  string sshArgs = "-t -p " + port + " " + user + "@" + host + " \"" + remoteCmd + "\"";
  string cmdArgs = "/k ssh " + sshArgs;
  if (oafPlan != null && oafPlan.IsValid)
  {
      string fullLocalCmd = OpenAppFilterHelper.BuildScpAndInstallCommand(oafPlan, host, port, user, remoteCmd);
      cmdArgs = "/k " + fullLocalCmd;
      ...
  }
  bool launched = LaunchSshCommandUnified(..., sshArgs, cmdArgs, ...);
  ```
  在 Windows 10/11 默认路径（ConPTY + 系统 `ssh.exe` 可用）下，`LaunchSshCommandUnified()` 只运行 `sshExe + " " + sshArgs`，**完全忽略 `cmdArgs`**（即 `fullLocalCmd`）。因此 UI 明确提示「已启动 OAF 离线包校验推送安装（共 N 个文件）」，实际却**从未执行 SCP 上传和 `sha256sum -c`**。而在外部 `cmd.exe` 回退路径中，`fullLocalCmd` 拼入了数千字符的 Base64 脚本与多条 `scp` 命令，极易超过 `cmdArgs.Length > 7900` 保护阈值被拦截。
- **建议**：
  1. 当 `oafPlan != null && oafPlan.IsValid` 时，将「上传 `meta.txt` + `sha256sums.txt` -> `scp` 推送离线包 -> 远端 `sha256sum -c` -> 执行 `OnlinePluginsRunner.sh`」拆解为独立受控步骤（通过 `Process` 直接传参数组/逐条调用 `scp.exe` 与 `ssh.exe`，或写入临时 `.cmd`/在 ConPTY 会话内调用），彻底消除 `sshArgs` 与 `cmdArgs` 分叉。
  2. 远程安装脚本优先通过 `SendBase64ScriptToRunningSession()` 或 `ssh ... sh -s` 的 stdin 传递，避免突破 `cmd.exe` 8,191 字符限制。

---

### P0-3：SSH 自动填入密码可被远端任意输出触发，且存在跨设备泄漏风险

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2166-L2180)
- **问题**：`UpdateTerminalSmartHints()` 在检测到任意输出包含 `password:` 或 `password：` 时，只要 `!terminalAutoPasswordSent && !terminalPasswordMode`，就会直接把当前 `activeSshDevice` 解密后的明文密码写入 PTY stdin（`terminalSession.WriteText(savedPwd + "\r")`）。这里缺少两道关键约束：
  1. **未限制为「认证阶段」**：如果已登录成功，后续任意命令输出（日志、`cat`、`sudo`、插件输出或恶意远端响应）包含 `password:`，就会把路由器 root 登录密码明文送入当前命令 stdin。
  2. **未核对 `activeSshSessionKey` 与 `activeSshDevice` 是否一致**：若用户在「不可达重试弹框」修改了目标 IP/端口/用户，或切换了左侧设备列表选中项，可能将设备 A 的保存密码发送给设备 B。
- **建议**：
  1. 增加状态变量 `terminalAwaitingInitialAuth`（仅在 `session.Start()` 时置 `true`，一旦检测到进入 shell 或会话退出/停止即置 `false`），同时保存本次会话发起时的 `sessionDeviceId` / `sessionEncryptedPassword` 快照，绝不在已登录或跨设备场景自动回填密码。
  2. 只对**当前新到达且匹配行首/提示符形态**的 SSH 密码提示（如 `(^|\n)[^\n]*@[^\n]*'s password:\s*$`）触发自动填充。

---

### P0-4：`BuildSshInitScript()` 未同步 4.11 的软件源安全备份/恢复与 `trap`

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4037-L4069)
- **问题**：4.11 轮仅加固了 `OnlinePluginsRunner.sh`，但 `BuildSshInitScript()` 仍保留旧实现：
  1. 无 `trap 'restore_feeds' EXIT INT TERM`：在 `apk update` / `opkg update` 期间若 SSH 断开或被 Ctrl+C 中断，软件源会被**永久停留在第三方镜像**。
  2. `cp -f "$_f" "${_f}.rfi.bak"` 失败时**不中止镜像切换**，且 `MIRROR_BAK=1` 仅在复制成功时置位，部分备份失败会导致无法还原。
  3. 使用非 POSIX 的基本正则 `\?`（`sed "s|https\?://..."`），在精简版 BusyBox `sed` 上可能失效（[InstallerWindow.cs:4049](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4049) 与 [InstallerWindow.cs:4118](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4118)）。
  4. 会在 `/etc/opkg/` 或 `/etc/apk/repositories.d/` 原地遗留 `.rfi.bak` / `.rfi.tmp` 文件。
- **建议**：把 `OnlinePluginsRunner.sh` 中已加固的 `FEED_BAK_DIR="/tmp/rfi_feeds_bak_$$"` + `manifest` + `backup_feeds || return 1` + `trap 'restore_feeds' EXIT INT TERM` + 两条 `s|http://...|; s|https://...|` 逻辑抽取为共用片段，由 C# 或嵌入资源统一注入两个脚本，杜绝漂移。

---

### P0-5：Open-Box 与 OpenClash 自动安装未启用 SHA-256 固定校验，默认从公共代理镜像拉取并以 `root` 执行

- **位置**：
  - [InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4294) / [InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4313)
  - [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L274-L295) / [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L366-L386)
- **问题**：`QkaAutomationScripts.cs` 虽已支持可选的 `expectedSha256` 重载，但 `InstallerWindow.cs` 调用时均未传入校验值。结果是路由器在无签名/无哈希校验情况下，依次尝试直连 GitHub 与 **3 个第三方公共镜像（`ghfast.top`、`gh-proxy.com`、`gh.llkk.cc`）** 下载 Shell 脚本（`install.sh`）或包文件，并直接以 `root` 执行 `sh "$OB_SCRIPT"` 或 `apk add --allow-untrusted`。任意镜像被劫持或投毒均可直接接管路由器。
- **此外**：
  - `QkaAutomationScripts.cs:366` 用正则从 Releases API JSON 提取首个匹配 `luci-app-openclash` 的 URL，未解析 JSON 结构，若上游存在多个变体或文件名不含版本约束可能选错包。
  - `QkaAutomationScripts.cs:229, 292` 对 URL 使用 `.Replace("'", "")` 静默删除单引号而非拒绝非法 URL。
- **建议**：
  1. 在受控配置或用户确认框中要求/支持固定版本与 `SHA-256`；**对未固定 SHA-256 的场景，至少仅允许直连官方域名（不自动把可执行脚本回退到第三方代理镜像），或在弹窗明确二次确认镜像风险**。
  2. `BuildInstallOpenBoxScript` 与 `BuildInstallOpenClashScript` 补充 `trap 'rm -f "$OB_SCRIPT" "$OC_PKG"' EXIT INT TERM` 防止中断残留临时文件。
  3. 严格校验 URL（如 `Uri.TryCreate` + HTTPS + 主机白名单），禁止静默 `.Replace("'", "")`。

---

### P0-6：`OpenAppFilterHelper.BuildScpAndInstallCommand()` 存在参数/转义与 `printf '%b'` 注入缺陷

- **位置**：[PluginCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L546-L576)
- **问题**：
  1. 方法内部未校验 `host`、`user`、`port`（若后续有其他调用方传入未校验参数，可直接注入 SSH 选项或 `cmd.exe` 命令）。
  2. `files[i]`（本地文件路径）直接拼接在双引号 `"` 内交给 `cmd.exe` 与 `scp`，若路径包含 `"`、`%VAR%`、`!` 或 `&`，会破坏引号或触发环境变量展开。
  3. `metaCmd` 使用 `printf '%b'` 写入 `sha256sums.txt`（[PluginCatalog.cs:560](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L560)）：文件名若含 `%` 或 `\`（例如 `\x`、`\n`、`%s`），会被解释为转义序列，导致校验清单损坏甚至伪造额外行。
  4. `metaCmd.Replace("\"", "\\\"")` 与 `ShellSingleQuote` 嵌套时，若文件名含单引号 `'`，经过 Windows `cmd.exe` -> `ssh.exe` -> 远端 `sh` 多层引号剥离后会解析错误。
- **建议**：
  1. `BuildScpAndInstallCommand()` 开头显式校验 `host`/`user`/`port` 与文件名白名单（`^[A-Za-z0-9._+-]+$`）。
  2. 将 `sha256sums.txt` 改用 `printf '%s\n'` 或 Base64 写入，彻底避免 `%b` 转义解释。
  3. 更根本的做法与 P0-2 一致：改用直接执行 `scp.exe` / `ssh.exe`（本地生成 `sha256sums.txt` 文件一并上传，而不是拼进多层引号命令）。

---

## 四、P1 重要缺陷与边缘情况

### P1-1：`PrepareAsync()` 对无上游 SHA-256 的镜像仍提示「SHA-256 校验通过」

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L654-L657)
- **问题**：`SetStatus("SHA-256 校验通过。核对硬件后即可制作启动介质。", "Success");` 未判断 `String.IsNullOrEmpty(Image.sha256)`。对于 **FanchmWrt（782/782 镜像均无上游 SHA-256）**，虽然拖拽区 `DropTitle` 正确显示了「已就绪（未提供上游 SHA-256）」，但底部状态栏却误报「SHA-256 校验通过」。
- **建议**：按 `!String.IsNullOrEmpty(Image.sha256)` 区分文案与语义色（`Success` vs `Muted`/`Accent`）。

### P1-2：`FirstBoot.cs` 的 `eth0->WAN` 缺少 LAN 桥 0 口保护，且全部选项同开可能超过 4 KiB 限制

- **位置**：[FirstBoot.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirstBoot.cs#L194-L210) / [FirstBoot.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirstBoot.cs#L322) / [FirstBoot.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirstBoot.cs#L427-L435)
- **问题**：
  1. `FirstBootSettings.Script()` 的 `eth0->WAN` 逻辑没有同步 `InstallerWindow.cs` 中「移出 `eth0` 后 LAN 桥剩余网口 < 1 时中止」的保护；在双网口但 `br-lan` 仅绑定 `eth0` 的镜像上会导致首启即失联。
  2. `ScriptBlock = 4096` 字节硬限制：同时勾选「后台密码 + LAN IP + PPPoE（含较长账号密码） + eth0->WAN + HTTPS」时，脚本总长度很容易接近或超过 4,096 字节，直到下载完镜像、准备写盘阶段才抛 `InvalidDataException` 失败。
- **建议**：
  1. 同步 0 口保护，并提前在 UI 的 `TryReadFirstBoot()` 阶段校验脚本字节数（`< 4096`），早于下载前提醒用户。
  2. 精简 `FirstBootSettings.Script()` 缩进与冗余注释以留出更多余量。

### P1-3：`OnlinePluginsRunner.sh` `safe_extract_tgz()` 存在字段偏移与未校验额外文件隐患

- **位置**：[OnlinePluginsRunner.sh](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/OnlinePluginsRunner.sh#L261-L288) / [OnlinePluginsRunner.sh](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/OnlinePluginsRunner.sh#L310-L330)
- **问题**：
  1. `safe_extract_tgz()` 的 `awk` 硬编码 `sz=$3; for (i=6; i<=NF; i++)`：当不同版本 BusyBox `tar -ztvf` 输出将 user/group 分隔为两列时，`$3` 会变成 GID（`0`），导致单文件/总量大小限制失效；同时循环前未重置 `p=""`，异常短行可能沿用上一行的 `p`。
  2. `install_oaf_offline()` 通过 `sha256sum -c sha256sums.txt` 后，用 `find "$_dir" -maxdepth 3 -type f -name "$_pat" | head -n 1` 查找安装包；**如果 `/tmp/rfi_oaf/` 中残留或被放入了未列入 `sha256sums.txt` 的恶意/旧版 `.apk` / `.ipk`**，`find` 可能优先选中该未校验文件。
  3. 仅校验安装后 `pkg_installed "luci-app-oaf"`（[OnlinePluginsRunner.sh:336](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/OnlinePluginsRunner.sh#L336)），若包名是 `luci-app-appfilter` 会误报失败。
  4. `safe_extract_tgz()` 对含换行符的文件名逐行解析存在边界风险。
- **建议**：
  1. 在 `awk` 每次循环开始重置 `p=""`，并动态定位日期字段（如匹配 `^[0-9]{4}-[0-9]{2}-[0-9]{2}$`）后再取大小与路径；如大小字段非纯数字则直接 fail-closed。
  2. 独立 `.apk/.ipk` 安装优先只读取 `sha256sums.txt` 中明确列出的文件名；压缩包仅在 `$_extdir` 内按顺序安装。

### P1-4：`OnlinePluginsRunner.sh` `pkg_in_repo()` 前缀碰撞与 `pkg_installed()` 死代码

- **位置**：[OnlinePluginsRunner.sh](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/OnlinePluginsRunner.sh#L60-L61) / [OnlinePluginsRunner.sh](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/OnlinePluginsRunner.sh#L424)
- **问题**：
  1. `apk list -a "$_p" | awk -v p="${_p}-" 'index($1,p)==1{f=1} END{exit !f}'`：若源里只有 `curl-doc-8.x` 而没有 `curl`，`index("curl-doc-8.x", "curl-") == 1` 会**误判为存在**。
  2. `opkg list-installed | grep -Fqx "${_p} "`：因 `opkg list-installed` 输出格式为 `pkg - ver`，全行精确匹配 `"pkg "` **永远返回失败**，属于死代码且多跑一次进程。
- **建议**：
  1. APK 匹配改为正则 `^<pkg>-[0-9]`（对 `_p` 转义正则元字符或用 `index` + `substr($1, length(p)+1, 1) ~ /^[0-9]$/`），或优先用 `apk info "$_p"` / `apk search -e -x "$_p"`。
  2. 删除 `OnlinePluginsRunner.sh:60` 的无效 `grep -Fqx`。

### P1-5：`SshSysProbeHelper.ProbeBatchMode()` 未校验参数，存在 SSH 选项注入风险

- **位置**：[ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L886-L915)
- **问题**：`ProbeBatchMode()` 直接拼接 `keyArg`、`port`、`user`、`host` 到 `ProcessStartInfo.Arguments`，没有校验 `user` / `host` 是否含空格、引号或前导 `-`（如 `-o ProxyCommand=...`），也没有校验 `privateKeyPath` 是否含 `"`。`InstallerWindow.cs:2443` 拼 `-i "..."` 时同样未防御路径中的引号或控制字符。
- **建议**：将 `IsSafeSshHost()`、`IsSafeSshUser()` 下沉到 `ConPtyTerminal.cs` 公共工具类并在 `ProbeBatchMode()` 入口强制校验；私钥路径校验禁止 `"` 与控制字符（必要时用 `--` 分隔选项与目标）。

### P1-6：`OpenGuide()` 未校验 URL Scheme

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L836)
- **问题**：`Process.Start(new ProcessStartInfo(Device.Guide(Boot, Source)) { UseShellExecute = true })` 直接将目录 JSON 中的 `guide` / `guides` / `source` 字段交给 Windows `ShellExecute`。若目录被篡改（如 `file://`、`ms-msdt:`、`search-ms:`），可能触发非预期协议处理器。
- **建议**：启动前校验 `Uri.TryCreate(..., UriKind.Absolute, out uri)` 且 `uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp`。

### P1-7：`RunSshInitWithOptions()` LAN IP 校验过松

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2585)
- **问题**：`IPAddress.TryParse(lanIp, out parsed)` 会放行简写 IPv4（如 `192.168.1` 解析为 `192.168.0.1`、`12345` 解析为 `0.0.48.57`）以及 `0.0.0.0`、`127.0.0.1`、`255.255.255.255`、组播 `224.x.x.x` 等不可用地址。
- **建议**：复用 `FirstBootSettings.Parse()` 的严格四段 0–255 + 非保留地址校验，并写入规范化后的地址字符串。

### P1-8：`ConPtySession.Start()` / `Dispose()` 原生资源释放与线程竞态

- **位置**：[ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L422-L424) / [ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L503) / [ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L575-L595)
- **问题**：
  1. `attributeList = Marshal.AllocHGlobal(lpSize);` 分配后若 `InitializeProcThreadAttributeList()` 返回 `false`，`Dispose()` 仍会调用 `DeleteProcThreadAttributeList(attributeList)`——在**未初始化**的缓冲上调用 Win32 清理函数可能导致原生崩溃/堆损坏。
  2. `Dispose()` 在 `TerminateProcess(hProcess, 1)` 后立即 `CloseHandle(hProcess)`，未等待 `WaitLoop()` 退出；并发时 `WaitLoop()` 可能拿着已关闭或已复用的句柄调用 `WaitForSingleObject` / `GetExitCodeProcess`。
- **建议**：
  1. 增加 `bool attributeListInitialized` 标志，仅在初始化成功后调用 `DeleteProcThreadAttributeList`。
  2. 在 `Dispose()` 中关闭句柄前先置 `exitRaised = true`，等待 `waitThread` 短超时（如 `Join(500)`）或改用 `SafeProcessHandle` 管理 `hProcess`/`hThread` 生命周期。

### P1-9：`CheckTcpReachableAsync()` 与 `WaitForTcpPort()` 的异步 Socket 边缘问题

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2544-L2554) / [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L34-L49)
- **问题**：
  1. `CheckTcpReachableAsync()` 在 `Task.Delay(3000)` 先返回时直接退出 `using`，导致 `client.ConnectAsync()` 抛出 `ObjectDisposedException` / `SocketException` 且**未被观察**；连接成功时也未取消 `Task.Delay(3000)` 定时器。
  2. `WaitForTcpPort()` 在超时时退出 `using (var waitHandle = ar.AsyncWaitHandle)` 先于 `client.Dispose()`，部分 .NET Framework 4.x 版本上异步回调可能触发 `ObjectDisposedException`。
- **建议**：
  1. `CheckTcpReachableAsync()` 中使用 `CancellationTokenSource` 取消 `Task.Delay`，并对 `connect` 挂接 `ContinueWith(..., TaskContinuationOptions.OnlyOnFaulted)` 吞掉超时后的取消异常。
  2. `WaitForTcpPort()` 在调用 `waitHandle.Dispose()` 前先执行 `client.Close()`。

### P1-10：`PromptExpandRebootAndWait()` 重启恢复后盲目重连当前 UI 选中设备

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4743-L4780)
- **问题**：
  1. 发送 `sync; reboot &\r` 时未核对当前 `terminalSession` 的 `activeSshSessionKey` 是否就是 `host:port`。
  2. 最多 191 秒轮询完成后直接调用 `LaunchSsh()`，重新读取 UI 输入框，若用户期间切换了选中设备或编辑了地址，会自动连到**错误的路由器**；窗口若已关闭还会访问已销毁控件。
- **建议**：快照保存重启目标的 `SshDeviceItem` / `(user, host, port, keyPath)`；回调前检查窗口是否仍打开，若目标已切换则仅弹提示而不自动重连。

### P1-11：`QkaAutomationScripts.cs` 回滚与扩容保护存在隐蔽失效路径

- **位置**：
  - [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L134-L144)（`BuildPhase2Script`）
  - [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L190-L220)（`BuildAutoExpandScript`）
  - [QkaAutomationScripts.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/QkaAutomationScripts.cs#L346-L356)（`rollback_dm_on_fail`）
- **问题**：
  1. `BuildPhase2Script()` 中 `if command -v blockdev >/dev/null 2>&1; then`：精简 OpenWrt 常未安装 `blockdev`，此时 `expectedLoopBytes` 与 `expectedPartBytes` 检查会被**静默跳过**；且 `expectedBackingFile`/`loopDev` 未像 `BuildPhase1Script` 的 `disk` 那样做路径正则白名单校验（仅 `.Replace("'", "")`）。
  2. `BuildAutoExpandScript()` 将 1 MiB 磁盘头备份写入 `/etc/openwrt_resize_backup`（即 `/overlay` 本身！），在尚未扩容、空间极紧的设备上重试多次可能反而把 `/overlay` 写满；开机续跑脚本 `99-rfi-resize` 在 `resize2fs ... || true` 后**无条件删除** `/etc/rfi-resize.pending`，失败后失去状态标记。
  3. `rollback_dm_on_fail()` 先执行 `apk del dnsmasq` / `opkg remove dnsmasq`，若 `dnsmasq-full` 安装失败（常见原因正是断网或磁盘满），回滚时的 `apk add dnsmasq` / `opkg install dnsmasq` 需重新联网下载，此时 DNS 已挂，回滚极大概率失败。
- **建议**：
  1. `BuildPhase2Script()` 对 `loopDev` / `expectedBackingFile` 严格白名单校验；缺失 `blockdev` 时至少输出 `[WARN]` 并退回 `/sys/block/.../size` 校验（512 字节扇区数）。
  2. `BuildAutoExpandScript()` 优先检测 `/overlay` 剩余空间是否够写备份，或仅保留最近一份备份；`99-rfi-resize` 仅在 `resize2fs` 成功时删除 `pending` 标记。
  3. `dnsmasq-full` 替换前先验证源可达并预下载包（或 `apk add --no-network` / 缓存检查）再卸载旧 `dnsmasq`。

### P1-12：`WriteAsync()` / `ExportAsync()` 在 UI 线程同步计算大文件 SHA-256

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L794) / [InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2499)
- **问题**：当 `Image.sha256` 为空（全部 FanchmWrt 镜像）时，`String.IsNullOrEmpty(Image.sha256) ? FirmwareFiles.HashFile(readyImage) : Image.sha256` 在 `PrepareRawAsync` 参数求值阶段**同步运行于 WPF UI 线程**，大镜像会直接卡死窗口数秒。同时 `FirmwareFiles.PrepareRawAsync()` 对 `.img.gz` 分支未判空 `digest`，作为内部 API 存在契约陷阱。
- **建议**：在 `PrepareRawAsync()` 内部（`Task.Run` 线程中）处理空 `digest` 时自动计算本地哈希（并注明非上游校验），UI 线程不再调用 `HashFile()`。

---

## 五、P2 边缘情况、性能、Web/CI 与易维护性

### P2-1：系统信息「CPU 使用率」实际是开机以来平均值

- **位置**：[ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L974-L990)
- **问题**：`/proc/stat` 的 `cpu` 行是从开机累计的 jiffies，单次读取计算的是开机平均利用率，无法反映当前实时负载。
- **建议**：采集间隔 200ms–500ms 读取两次 `/proc/stat` 计算差值，或将文案明确标为「开机平均 CPU」。

### P2-2：本地配置加载静默吞异常，损坏后会被下次保存覆盖

- **位置**：[ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L783-L793) / [ConPtyTerminal.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/ConPtyTerminal.cs#L1120-L1150)
- **问题**：`SshSnippetService.Load()` 与 `SshDeviceService.Load()` 捕获所有 `Exception` 返回空/默认列表，且 `Save()` 使用固定临时文件名 `path + ".tmp"`。若 JSON 损坏，用户无任何提示，下次保存会直接覆盖掉原文件；多开实例时固定 `.tmp` 名存在竞争。
- **建议**：反序列化失败时保留 `*.corrupt.<timestamp>.bak` 备份并在界面提示；临时文件改用 `path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp"`。

### P2-3：`rfi_need_reboot=1` 检测与会话内系统采集可能误触发/干扰交互

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L2139-L2143) / [InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L4695-L4726)
- **问题**：
  1. `combined.Contains("rfi_need_reboot=1")` 对整段终端文本子串匹配——在回显脚本或 `grep`/`cat` 文件时也可能误弹「是否立即重启路由器」弹窗。
  2. `StartActiveSessionSysInfoCapture()` 直接向 PTY stdin 注入命令，若用户正在运行 `vi`/`nano` 或等待交互输入，会被插入字符破坏当前操作。
- **建议**：仅匹配独立整行 `^\s*RFI_NEED_REBOOT=1\s*$` 且限定在发起初始化扩容的任务后；会话采样仅在确认刚登录完成或用户主动点击「刷新」且未处于全屏交互时触发。

### P2-4：`FirmwareFiles.cs` 重定向白名单较宽与并发 `.part` 清理

- **位置**：[FirmwareFiles.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirmwareFiles.cs#L15-L25) / [FirmwareFiles.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirmwareFiles.cs#L54-L59)
- **问题**：
  1. `TrustedRedirectHosts` 对所有源共享，允许例如 `download.ttcoder.cn`（无 SHA-256 的 FanchmWrt）重定向到 `github.com` 任意路径。
  2. `PrepareAsync` 清理 `*.part` 时未考虑并发（虽然当前 UI 有 `Busy` 互斥，但类本身不是并发安全的）。
- **建议**：将 `TrustedRedirectHosts` 改为按 `originHost` 映射的细粒度白名单（例如 OpenWrt 仅允许跳往 OpenWrt 镜像站）。

### P2-5：`FirmwareCatalog.cs` 若干空引用风险

- **位置**：[FirmwareCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirmwareCatalog.cs#L185) / [FirmwareCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/FirmwareCatalog.cs#L195-L210)
- **问题**：`Guide()` 中 `selectedSource.version` / `id` / `target` 未判空就传给 `Uri.EscapeDataString()`；`StartupImages()` 中 `Regex.IsMatch(id, ...)` 与 `target.StartsWith(...)` 未判空，且 `safeImages.Any(i => ...)` 未判 `i != null`。
- **建议**：补齐空值防护，避免目录异常字段导致桌面端崩溃。

### P2-6：`PluginCatalog.cs` 重复项双计、`luci-app-oaf` 多匹配未拦截与 FIPS 哈希 API

- **位置**：[PluginCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L329) / [PluginCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L517-L526) / [PluginCatalog.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/PluginCatalog.cs#L578)
- **问题**：
  1. `CheckSelection()` 未判断 `if (!selectedIds.Add(item.id)) continue;`，若传入重复 `PluginEntry` 会重复累加空间与数量。
  2. `BuildLocalPlan()` 对 `.tar.gz` 拦截了多匹配，但对 `luci-app-oaf*.apk/ipk` 和中文包静默取排序第一个；且在确认 `archiveMatches > 1` 之前就先算了 SHA-256（冗余 I/O）。
  3. `OpenAppFilterHelper.ComputeSha256()` 使用 `SHA256Managed`，而其余模块均用 `SHA256.Create()`（且 `SHA256Managed` 在开启 Windows FIPS 策略的机器上会抛异常）。
- **建议**：补齐去重判断、多匹配提示、将 `ComputeSha256` 移到匹配校验完成后并改用 `SHA256.Create()`。

### P2-7：`ShowOafOfflineDialog()` 缺少「取消」按钮且误将关闭视作跳过离线包

- **位置**：[InstallerWindow.cs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/InstallerWindow.cs#L3485-L3565)
- **问题**：弹窗只有「跳过离线包直接执行」与「校验并推送安装」，用户按 `Alt+F4` 关闭窗口返回 `null`，调用方将其等价为「跳过离线包」，仍然继续发起 SSH 安装。
- **建议**：返回明确的枚举结果（`Cancel` / `SkipOffline` / `UsePlan`），增加「取消」按钮并支持 `Esc` 关闭和窗口拖拽。

### P2-8：Web 面板（`web/app.mjs`、`web/match.mjs`）的 FanchmWrt 兼容性缺陷

- **位置**：
  - [app.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/app.mjs#L75-L95) / [app.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/app.mjs#L245) / [app.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/app.mjs#L253-L260)
  - [match.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/match.mjs#L88-L91) / [match.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/match.mjs#L131) / [match.mjs](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/web/match.mjs#L139)
- **问题**：
  1. `start()` 更新了 OpenWrt / iStoreOS / ImmortalWrt 计数，漏掉了 `fanchmwrt-version`（一直显示静态域名 `download.ttcoder.cn`）。
  2. `imageCard()` 在 `image.sha256` 为空时（全部 FanchmWrt 镜像）仍显示空的「官方 SHA-256」和可用的「校验文件」按钮，点击必然报错。
  3. `assess()` 中 `image.filesystem === filesystem` 是严格相等，筛选 `squashfs` / `ext4` 会把 FanchmWrt 的 `squashfs (预扩容)` / `ext4 (预扩容)` **全部过滤掉**；`imageLabels` 缺少 `firmware` 映射会直接渲染英文。
  4. `guide()` / `imageCard()` 将 URL 直接赋给 `anchor.href`，建议补充 `https://` / `http://` 协议白名单防护。
- **建议**：补齐 `fanchmwrt-version` 更新、无 `sha256` 时隐藏/禁用校验按钮并提示说明、`filesystem` 改用前缀匹配（`startsWith`）、补充 `firmware: '固件镜像'` 标签。

### P2-9：CI 工作流与 `update_catalog.py` / `generate_presets.py` 细节加固

- **位置**：
  - [update-presets.yml](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/.github/workflows/update-presets.yml#L196-L214) / [update-presets.yml](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/.github/workflows/update-presets.yml#L237) / [update-presets.yml](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/.github/workflows/update-presets.yml#L273)
  - [update_catalog.py](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/update_catalog.py#L142) / [update_catalog.py](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/update_catalog.py#L378)
  - [generate_presets.py](file:///c:/Users/Administrator/Downloads/RouterFirmwareInstaller-main/desktop/assets/generate_presets.py#L74)
- **问题**：
  1. `update-presets.yml` 中 `build-windows` 依赖 `commit-updates`：如果代码本身编译不过（就像当前 HEAD！），机器人仍会先把更新后的 JSON 提交到主分支，然后构建 Release 失败。建议改为先 `build-windows`（使用 artifact）验证编译通过，再由 `commit-updates` 提交并发布 Release。
  2. `update` job 在 `total_bytes > MAX_TOTAL_BYTES` 时 `break` 出 `as_completed`，但 `with ThreadPoolExecutor` 退出时仍会等待所有已排队下载结束；建议先对未完成 `future` 调用 `cancel()`。
  3. `commit-updates` 将 artifact 直接解压到 `path: .`（仓库根目录）；建议解压到临时目录，校验后再显式覆盖两个目标文件。
  4. `update_catalog.py:378` 中 `isinstance(item.get('size'), int)` 会放行 Python `bool`（`isinstance(True, int) == True`），建议改为 `type(sz) is int and sz >= 0`。
  5. `generate_presets.py:74` 检测分区重叠前未按 `start` 排序 `entries`。

### P2-10：架构与易维护性——5,646 行上帝类与重复 Shell 逻辑

- **问题**：`desktop/InstallerWindow.cs` 承担了窗口 UI、主题切换、固件下载/写盘/导出、ConPTY 终端与 ANSI 渲染、SSH 设备与命令收藏管理、在线插件筛选与预检、OAF 离线规划以及 300+ 行内嵌 Shell 脚本，改动回归面极大，且已出现真实漂移（4.11 修了 `OnlinePluginsRunner.sh` 却漏了 `BuildSshInitScript()`，修了一处 `eth0->WAN` 却漏了 `FirstBoot.cs`）。
- **建议（渐进拆分，保持 C# 5 / .NET 4.0 兼容）**：
  1. `SshInitScriptBuilder.cs`：统一收纳 `BuildSshInitScript()`，并与 `OnlinePluginsRunner.sh` 共享软件源备份/恢复与包管理检测片段。
  2. `TerminalController.cs`：拆分 ConPTY 缓冲队列、ANSI 渲染、`UpdateTerminalSmartHints()`、系统采样捕获与重启轮询。
  3. `PluginsTabController.cs`：拆分分类/来源筛选、预检缓存、安装确认弹窗与 OAF 离线上传流程。
  4. `SshValidation.cs`：统一 `IsSafeSshHost()`、`IsSafeSshUser()`、`IsSafeLanIpv4()`、`IsSafeHttpUrl()`，供 `InstallerWindow`、`ConPtyTerminal`、`PluginCatalog`、`FirstBoot` 共同调用。

---

## 六、建议修复优先级清单

1. **立即修复（解锁编译与 Release）**：
   - 修复 `InstallerWindow.cs:3808`（`int` → `long`），执行 `.\build-windows.ps1` 验证通过。
2. **安全与核心功能必改（P0）**：
   - 打通 ConPTY 模式下的 OAF 离线包 SCP 上传 + 远端校验流程，并加固 `BuildScpAndInstallCommand()`（去掉 `printf '%b'` 与多层脆弱引号拼接）。
   - 收紧 `UpdateTerminalSmartHints()` 自动填密码条件（仅限初始认证阶段 + 核对会话目标设备匹配）。
   - 将 4.11 的 `OnlinePluginsRunner.sh` 安全备份/恢复/`trap` 与 POSIX `sed` 同步到 `BuildSshInitScript()`。
   - 对 Open-Box / OpenClash 未固定 SHA-256 的场景移除第三方镜像静默执行，或要求显式风险确认与 `trap` 清理临时文件。
3. **稳定性与边缘保护（P1）**：
   - 修正 `PrepareAsync()` 无上游 SHA-256 时的状态栏误导文案。
   - 补齐 `FirstBoot.cs` `eth0->WAN` 0 口保护及脚本 4 KiB 长度前置校验。
   - 修复 `OnlinePluginsRunner.sh` `safe_extract_tgz()` 动态解析与仅安装已校验文件、`pkg_in_repo()` 前缀碰撞、`pkg_installed()` 死代码。
   - 修复 `ProbeBatchMode()` 参数校验、`ConPtySession` `attributeListInitialized` 与退出竞态、`CheckTcpReachableAsync()` / `WaitForTcpPort()` 异步释放、`PromptExpandRebootAndWait()` 目标快照、UI 线程同步算哈希与 `OpenGuide()` URL scheme 校验。
4. **体验与长期维护（P2）**：
   - 修复 Web 面板 FanchmWrt 计数/空哈希校验按钮/预扩容文件系统筛选、CI job 顺序与临时目录解压，以及逐步拆分 `InstallerWindow.cs`。
