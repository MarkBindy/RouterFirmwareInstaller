using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RouterFirmwareInstaller
{
    /// <summary>
    /// 移植自 OpenWrt_20261229_172604.qka 的自动化脚本与重启恢复轮询工具（严格 C# 5 / .NET Framework 4.0）。
    /// 包含：两阶段磁盘扩容（含重启续跑标记）、TCP 端口恢复轮询、Open-Box 自动安装（SHA-1 校验）、OpenClash 自动安装（dnsmasq-full 失败事务回滚）。
    /// </summary>
    internal static class QkaAutomationScripts
    {
        public static bool WaitForTcpPort(string host, int port, int timeoutSeconds, Action<string> log, Func<bool> isCancelled)
        {
            if (string.IsNullOrEmpty(host) || port < 1 || port > 65535) return false;
            int total = timeoutSeconds < 10 ? 10 : timeoutSeconds;
            DateTime deadline = DateTime.UtcNow.AddSeconds(total);
            int attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                if (isCancelled != null && isCancelled())
                {
                    if (log != null) log("[已取消] 已停止等待路由器重启恢复。");
                    return false;
                }
                attempt++;
                try
                {
                    TcpClient client = new TcpClient();
                    try
                    {
                        IAsyncResult ar = client.BeginConnect(host, port, null, null);
                        var waitHandle = ar.AsyncWaitHandle;
                        try
                        {
                            bool signaled = waitHandle.WaitOne(1500, false);
                            if (signaled && client.Connected)
                            {
                                client.EndConnect(ar);
                                if (log != null) log("[OK] 检测到 SSH 端口 " + host + ":" + port + " 已恢复（第 " + attempt + " 次探测）。");
                                return true;
                            }
                            if (signaled)
                            {
                                try { client.EndConnect(ar); } catch { }
                            }
                        }
                        finally
                        {
                            try { client.Close(); } catch { }
                            try { waitHandle.Close(); } catch { }
                        }
                    }
                    finally
                    {
                        try { client.Close(); } catch { }
                    }
                }
                catch
                {
                }
                if (log != null && (attempt == 1 || attempt % 5 == 0))
                {
                    int left = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds);
                    log("[等待重启] 正在等待 " + host + ":" + port + " 恢复…（剩余约 " + left + " 秒）");
                }
                int remainingMs = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remainingMs <= 0) break;
                Thread.Sleep(Math.Min(2000, remainingMs));
            }
            if (log != null) log("[WARN] 等待 " + host + ":" + port + " 恢复超时（" + total + " 秒）。");
            return false;
        }

        public static string BuildPhase1Script(string disk, string partNum)
        {
            if (string.IsNullOrEmpty(disk) || !Regex.IsMatch(disk, @"\A/dev/[A-Za-z0-9._-]+\z"))
                throw new ArgumentException("无效的磁盘设备路径：" + (disk ?? ""));
            if (string.IsNullOrEmpty(partNum) || !Regex.IsMatch(partNum, @"\A[1-9][0-9]{0,2}\z"))
                throw new ArgumentException("无效的分区编号：" + (partNum ?? ""));

            var sb = new StringBuilder();
            sb.Append("set -u\n");
            sb.Append("DISK='").Append(disk).Append("'\n");
            sb.Append("PART_NUM='").Append(partNum).Append("'\n");
            sb.Append("BAK_DIR='/etc/openwrt_resize_backup'\n");
            sb.Append("mkdir -p \"$BAK_DIR\" || { echo '[ERROR] 无法创建备份目录'; exit 1; }\n");
            sb.Append("STAMP=$(date +%Y%m%d_%H%M%S 2>/dev/null || echo 'bak')\n");
            sb.Append("echo \"[阶段一] 开始扩展分区 ${DISK} 分区 #${PART_NUM}\"\n");
            sb.Append("if [ ! -b \"$DISK\" ]; then echo \"[ERROR] 找不到块设备 $DISK\"; exit 1; fi\n");
            sb.Append("command -v parted >/dev/null 2>&1 || { echo '[ERROR] 缺少 parted 命令，请先安装 parted'; exit 1; }\n");
            sb.Append("if ! parted -s \"$DISK\" unit s print > \"${BAK_DIR}/parted_${STAMP}.txt\" 2>/dev/null || [ ! -s \"${BAK_DIR}/parted_${STAMP}.txt\" ]; then echo '[ERROR] parted 分区表备份失败，已中止'; exit 1; fi\n");
            sb.Append("if command -v sfdisk >/dev/null 2>&1; then sfdisk --dump \"$DISK\" > \"${BAK_DIR}/sfdisk_${STAMP}.dump\" 2>/dev/null || { echo '[ERROR] sfdisk 备份失败，已中止'; exit 1; }; fi\n");
            sb.Append("if ! dd if=\"$DISK\" of=\"${BAK_DIR}/head_${STAMP}.img\" bs=512 count=2048 2>/dev/null || [ ! -s \"${BAK_DIR}/head_${STAMP}.img\" ]; then echo '[ERROR] 磁盘头备份失败，已中止'; exit 1; fi\n");
            sb.Append("PT_TYPE=$(parted -s \"$DISK\" print 2>/dev/null | awk -F': ' '/Partition Table:/{print $2; exit}' | tr -d ' \\r')\n");
            sb.Append("echo \"[INFO] 分区表类型: ${PT_TYPE:-unknown}\"\n");
            sb.Append("if [ \"$PT_TYPE\" = 'gpt' ]; then\n");
            sb.Append("  if command -v sgdisk >/dev/null 2>&1; then\n");
            sb.Append("    if ! sgdisk -b \"${BAK_DIR}/gpt_${STAMP}.bak\" \"$DISK\" >/dev/null 2>&1 || [ ! -s \"${BAK_DIR}/gpt_${STAMP}.bak\" ]; then echo '[ERROR] GPT 备份失败，已中止'; exit 1; fi\n");
            sb.Append("    if ! sgdisk -e \"$DISK\" >/dev/null 2>&1; then echo '[ERROR] GPT 备份表修正失败，已中止'; exit 1; fi\n");
            sb.Append("  else\n");
            sb.Append("    echo '[WARN] 未安装 sgdisk，依赖 parted 与磁盘头备份'\n");
            sb.Append("  fi\n");
            sb.Append("fi\n");
            sb.Append("BEFORE_START=$(parted -s \"$DISK\" unit s print 2>/dev/null | awk -v p=\"$PART_NUM\" '$1==p{print $2; exit}' | tr -d 's')\n");
            sb.Append("BEFORE_END=$(parted -s \"$DISK\" unit s print 2>/dev/null | awk -v p=\"$PART_NUM\" '$1==p{print $3; exit}' | tr -d 's')\n");
            sb.Append("if [ -z \"${BEFORE_START:-}\" ] || [ -z \"${BEFORE_END:-}\" ]; then echo '[ERROR] 无法读取原分区起止扇区'; exit 1; fi\n");
            sb.Append("echo \"[INFO] 扩容前分区扇区: ${BEFORE_START} -> ${BEFORE_END}\"\n");
            sb.Append("printf 'Yes\\n' | parted ---pretend-input-tty \"$DISK\" resizepart \"$PART_NUM\" 100% || parted -s \"$DISK\" resizepart \"$PART_NUM\" 100% || { echo '[ERROR] resizepart 执行失败'; exit 1; }\n");
            sb.Append("AFTER_START=$(parted -s \"$DISK\" unit s print 2>/dev/null | awk -v p=\"$PART_NUM\" '$1==p{print $2; exit}' | tr -d 's')\n");
            sb.Append("AFTER_END=$(parted -s \"$DISK\" unit s print 2>/dev/null | awk -v p=\"$PART_NUM\" '$1==p{print $3; exit}' | tr -d 's')\n");
            sb.Append("if [ \"${AFTER_START:-0}\" != \"$BEFORE_START\" ]; then echo '[ERROR] 起始扇区发生变化，已中止'; exit 1; fi\n");
            sb.Append("if [ \"${AFTER_END:-0}\" -le \"$BEFORE_END\" ]; then echo '[SKIP] 分区末尾无额外空间可扩展'; exit 0; fi\n");
            sb.Append("echo \"[OK] 阶段一完成: 分区扇区已扩展至 ${AFTER_START} -> ${AFTER_END}\"\n");
            sb.Append("echo 'PHASE1_OK=1'\n");
            return sb.ToString();
        }

        public static string BuildPhase2Script(string loopDev, string expectedBackingFile, long expectedPartBytes, long expectedLoopBytes)
        {
            string safeLoop = (loopDev ?? "").Trim();
            string safeBack = (expectedBackingFile ?? "").Trim();
            if (safeLoop.Length > 0 && !Regex.IsMatch(safeLoop, @"\A/dev/[A-Za-z0-9._-]+\z"))
                throw new ArgumentException("无效的回环设备路径：" + safeLoop);
            if (safeBack.Length > 0 && !Regex.IsMatch(safeBack, @"\A/dev/[A-Za-z0-9._/-]+\z"))
                throw new ArgumentException("无效的 backing_file 路径：" + safeBack);
            var sb = new StringBuilder();
            sb.Append("set -u\n");
            sb.Append("echo '[阶段二] 开始在线扩展回环设备与 /overlay 文件系统'\n");
            sb.Append("LOOP_DEV='").Append(safeLoop).Append("'\n");
            sb.Append("if [ -z \"$LOOP_DEV\" ]; then\n");
            sb.Append("  LOOP_DEV=$(awk '$2==\"/overlay\"{print $1; exit}' /proc/mounts 2>/dev/null || true)\n");
            sb.Append("fi\n");
            sb.Append("if [ -z \"$LOOP_DEV\" ] || [ ! -b \"$LOOP_DEV\" ]; then echo '[ERROR] 未检测到有效的 /overlay 块设备'; exit 1; fi\n");
            sb.Append("OV_FS=$(awk '$2==\"/overlay\"{print $3; exit}' /proc/mounts 2>/dev/null || true)\n");
            sb.Append("echo \"[INFO] /overlay 设备: $LOOP_DEV, 文件系统: ${OV_FS:-unknown}\"\n");
            sb.Append("case \"$OV_FS\" in ext2|ext3|ext4) ;; *) echo \"[SKIP] 当前文件系统 ${OV_FS:-unknown} 暂不支持 resize2fs 在线扩容\"; exit 0 ;; esac\n");
            if (safeBack.Length > 0)
            {
                sb.Append("LOOP_NAME=$(basename \"$LOOP_DEV\")\n");
                sb.Append("ACTUAL_BACK=$(cat \"/sys/block/${LOOP_NAME}/loop/backing_file\" 2>/dev/null || true)\n");
                sb.Append("if [ -z \"$ACTUAL_BACK\" ]; then echo '[ERROR] 无法读取回环设备 backing_file，已中止'; exit 1; fi\n");
                sb.Append("if [ \"$ACTUAL_BACK\" != '").Append(safeBack).Append("' ]; then echo \"[ERROR] backing_file 不匹配: $ACTUAL_BACK\"; exit 1; fi\n");
            }
            sb.Append("command -v losetup >/dev/null 2>&1 && losetup -c \"$LOOP_DEV\" 2>/dev/null || true\n");
            if (expectedLoopBytes > 0)
            {
                sb.Append("ACTUAL_LOOP_BYTES=0\n");
                sb.Append("if command -v blockdev >/dev/null 2>&1; then ACTUAL_LOOP_BYTES=$(blockdev --getsize64 \"$LOOP_DEV\" 2>/dev/null || echo 0);\n");
                sb.Append("elif [ -r \"/sys/block/$(basename \"$LOOP_DEV\")/size\" ]; then _sec=$(cat \"/sys/block/$(basename \"$LOOP_DEV\")/size\" 2>/dev/null || echo 0); ACTUAL_LOOP_BYTES=$((_sec * 512)); fi\n");
                sb.Append("if [ \"${ACTUAL_LOOP_BYTES:-0}\" -le 0 ]; then echo '[WARN] 无法读取回环设备字节数，跳过容量下限校验';\n");
                sb.Append("elif [ \"$ACTUAL_LOOP_BYTES\" -lt ").Append(expectedLoopBytes).Append(" ]; then echo \"[ERROR] 回环设备容量 ($ACTUAL_LOOP_BYTES) 小于预期 (").Append(expectedLoopBytes).Append(")\"; exit 1; fi\n");
            }
            if (expectedPartBytes > 0 && safeBack.Length > 0)
            {
                sb.Append("if [ -b '").Append(safeBack).Append("' ]; then\n");
                sb.Append("  ACTUAL_PART_BYTES=0\n");
                sb.Append("  if command -v blockdev >/dev/null 2>&1; then ACTUAL_PART_BYTES=$(blockdev --getsize64 '").Append(safeBack).Append("' 2>/dev/null || echo 0);\n");
                sb.Append("  elif [ -r \"/sys/class/block/$(basename '").Append(safeBack).Append("')/size\" ]; then _psec=$(cat \"/sys/class/block/$(basename '").Append(safeBack).Append("')/size\" 2>/dev/null || echo 0); ACTUAL_PART_BYTES=$((_psec * 512)); fi\n");
                sb.Append("  if [ \"${ACTUAL_PART_BYTES:-0}\" -le 0 ]; then echo '[WARN] 无法读取目标分区字节数，跳过容量下限校验';\n");
                sb.Append("  elif [ \"$ACTUAL_PART_BYTES\" -lt ").Append(expectedPartBytes).Append(" ]; then echo \"[ERROR] 目标分区容量 ($ACTUAL_PART_BYTES) 小于预期 (").Append(expectedPartBytes).Append(")\"; exit 1; fi\n");
                sb.Append("fi\n");
            }
            sb.Append("command -v resize2fs >/dev/null 2>&1 || { echo '[ERROR] 缺少 resize2fs 命令，请先安装 resize2fs'; exit 1; }\n");
            sb.Append("BEFORE_DF=$(df -h /overlay 2>/dev/null | awk 'NR==2{print $2 \" (可用 \" $4 \")\"}')\n");
            sb.Append("echo \"[INFO] 扩容前 /overlay: ${BEFORE_DF:-未知}\"\n");
            sb.Append("resize2fs \"$LOOP_DEV\" || { echo '[ERROR] resize2fs 执行失败'; exit 1; }\n");
            sb.Append("AFTER_DF=$(df -h /overlay 2>/dev/null | awk 'NR==2{print $2 \" (可用 \" $4 \")\"}')\n");
            sb.Append("echo \"OVERLAY_DF_AFTER=${AFTER_DF:-未知}\"\n");
            sb.Append("echo \"[OK] 阶段二完成，扩容后 /overlay: ${AFTER_DF:-未知}\"\n");
            sb.Append("echo 'PHASE2_OK=1'\n");
            return sb.ToString();
        }

        public static string BuildAutoExpandScript()
        {
            var sb = new StringBuilder();
            sb.Append("echo ''\n");
            sb.Append("echo '=== 自动磁盘扩容（两阶段 + 重启续跑） ==='\n");
            sb.Append("OV_DEV=$(awk '$2==\"/overlay\"{print $1; exit}' /proc/mounts 2>/dev/null || true)\n");
            sb.Append("OV_FS=$(awk '$2==\"/overlay\"{print $3; exit}' /proc/mounts 2>/dev/null || true)\n");
            sb.Append("ROOT_DEV=$(awk '$2==\"/\"{print $1; exit}' /proc/mounts 2>/dev/null || true)\n");
            sb.Append("OV_KB=$(df -k /overlay 2>/dev/null | awk 'NR==2{print $2}')\n");
            sb.Append("[ -n \"${OV_KB:-}\" ] || OV_KB=$(df -k / 2>/dev/null | awk 'NR==2{print $2}')\n");
            sb.Append("OV_HUMAN=$(fmt_kb \"${OV_KB:-0}\" 2>/dev/null || echo \"${OV_KB:-0} KiB\")\n");
            sb.Append("echo \"设备: ${OV_DEV:-未知}（${OV_FS:-未知}）  总容量: ${OV_HUMAN}  挂载: /overlay\"\n");
            sb.Append("if [ \"${OV_KB:-0}\" -gt 1048576 ]; then\n");
            sb.Append("  echo \"结论: [无需扩容] /overlay 容量已达 ${OV_HUMAN}（> 1 GB）\"\n");
            sb.Append("else\n");
            sb.Append("  if [ \"$DRY\" = 1 ]; then\n");
            sb.Append("    echo '[CHECK] 预检模式：正式执行将先备份分区表，再尝试阶段一扩展物理分区（必要时写入 /etc/uci-defaults/99-rfi-resize 重启续跑），或阶段二在线 resize2fs'\n");
            sb.Append("  else\n");
            sb.Append("    if echo \"${OV_DEV:-}\" | grep -q '^/dev/loop' && [ -f /etc/rfi-resize.pending ]; then\n");
            sb.Append("      echo '[INFO] 检测到阶段一已完成标记，开始执行阶段二在线扩容...'\n");
            sb.Append("      if command -v losetup >/dev/null 2>&1; then losetup -c \"$OV_DEV\" 2>/dev/null || true; fi\n");
            sb.Append("      if command -v resize2fs >/dev/null 2>&1 && { [ \"$OV_FS\" = ext4 ] || [ \"$OV_FS\" = ext3 ] || [ \"$OV_FS\" = ext2 ]; }; then\n");
            sb.Append("        resize2fs \"$OV_DEV\" && rm -f /etc/rfi-resize.pending && echo 'PHASE2_OK=1' && echo \"OVERLAY_DF_AFTER=$(df -h /overlay 2>/dev/null | awk 'NR==2{print $2 \" (可用 \" $4 \")\"}')\"\n");
            sb.Append("      else\n");
            sb.Append("        echo '[WARN] 缺少 resize2fs 或文件系统非 ext2/3/4，无法自动执行阶段二'\n");
            sb.Append("      fi\n");
            sb.Append("    elif [ -n \"${OV_DEV:-}\" ] && echo \"$OV_DEV\" | grep -qE '^/dev/(sd|vd|nvme|mmcblk)'; then\n");
            sb.Append("      R_PART=\"$OV_DEV\"\n");
            sb.Append("      case \"$R_PART\" in\n");
            sb.Append("        /dev/nvme*p[0-9]*|/dev/mmcblk*p[0-9]*) R_DISK=$(echo \"$R_PART\" | sed 's/p[0-9]*$//'); R_NUM=$(echo \"$R_PART\" | sed 's/.*p//') ;;\n");
            sb.Append("        *) R_DISK=$(echo \"$R_PART\" | sed 's/[0-9]*$//'); R_NUM=$(echo \"$R_PART\" | sed 's/.*[^0-9]//') ;;\n");
            sb.Append("      esac\n");
            sb.Append("      if command -v parted >/dev/null 2>&1; then\n");
            sb.Append("        BAK_DIR='/etc/openwrt_resize_backup'; STAMP='latest'\n");
            sb.Append("        OV_FREE_KB=$(df -k /overlay 2>/dev/null | awk 'NR==2{print $4}')\n");
            sb.Append("        if [ -n \"${OV_FREE_KB:-}\" ] && [ \"$OV_FREE_KB\" -lt 4096 ] 2>/dev/null; then\n");
            sb.Append("          echo \"[ERROR] /overlay 可用空间不足 4 MB（当前 ${OV_FREE_KB} KiB），无法安全写入分区表备份，已中止自动扩容\"\n");
            sb.Append("        elif ! mkdir -p \"$BAK_DIR\" || ! parted -s \"$R_DISK\" unit s print > \"${BAK_DIR}/parted_${STAMP}.txt\" 2>/dev/null || [ ! -s \"${BAK_DIR}/parted_${STAMP}.txt\" ] || ! dd if=\"$R_DISK\" of=\"${BAK_DIR}/head_${STAMP}.img\" bs=512 count=2048 2>/dev/null || [ ! -s \"${BAK_DIR}/head_${STAMP}.img\" ]; then\n");
            sb.Append("          echo '[ERROR] 分区表或磁盘头备份失败，已中止自动扩容'\n");
            sb.Append("        else\n");
            sb.Append("          B_START=$(parted -s \"$R_DISK\" unit s print 2>/dev/null | awk -v p=\"$R_NUM\" '$1==p{print $2; exit}' | tr -d 's')\n");
            sb.Append("          B_END=$(parted -s \"$R_DISK\" unit s print 2>/dev/null | awk -v p=\"$R_NUM\" '$1==p{print $3; exit}' | tr -d 's')\n");
            sb.Append("          PT=$(parted -s \"$R_DISK\" print 2>/dev/null | awk -F': ' '/Partition Table:/{print $2; exit}' | tr -d ' \\r')\n");
            sb.Append("          GPT_OK=1\n");
            sb.Append("          if [ \"$PT\" = 'gpt' ] && command -v sgdisk >/dev/null 2>&1; then\n");
            sb.Append("            if ! sgdisk -b \"${BAK_DIR}/gpt_${STAMP}.bak\" \"$R_DISK\" >/dev/null 2>&1 || [ ! -s \"${BAK_DIR}/gpt_${STAMP}.bak\" ] || ! sgdisk -e \"$R_DISK\" >/dev/null 2>&1; then GPT_OK=0; echo '[ERROR] GPT 备份或修复失败，已中止自动扩容'; fi\n");
            sb.Append("          fi\n");
            sb.Append("          if [ \"$GPT_OK\" = 1 ]; then\n");
            sb.Append("            printf 'Yes\\n' | parted ---pretend-input-tty \"$R_DISK\" resizepart \"$R_NUM\" 100% >/dev/null 2>&1 || parted -s \"$R_DISK\" resizepart \"$R_NUM\" 100% >/dev/null 2>&1 || true\n");
            sb.Append("            A_START=$(parted -s \"$R_DISK\" unit s print 2>/dev/null | awk -v p=\"$R_NUM\" '$1==p{print $2; exit}' | tr -d 's')\n");
            sb.Append("            A_END=$(parted -s \"$R_DISK\" unit s print 2>/dev/null | awk -v p=\"$R_NUM\" '$1==p{print $3; exit}' | tr -d 's')\n");
            sb.Append("            if [ \"${A_START:-0}\" = \"${B_START:-1}\" ] && [ \"${A_END:-0}\" -gt \"${B_END:-0}\" ]; then\n");
            sb.Append("              echo '[OK] 阶段一完成，分区已扩展'\n");
            sb.Append("              echo 'PHASE1_OK=1'\n");
            sb.Append("              if command -v resize2fs >/dev/null 2>&1 && { [ \"$OV_FS\" = ext4 ] || [ \"$OV_FS\" = ext3 ] || [ \"$OV_FS\" = ext2 ]; }; then\n");
            sb.Append("                resize2fs \"$R_PART\" >/dev/null 2>&1 && echo '[OK] 已在线完成文件系统扩容' || { touch /etc/rfi-resize.pending; echo 'RFI_NEED_REBOOT=1'; }\n");
            sb.Append("              else\n");
            sb.Append("                RS_TMP='/etc/uci-defaults/99-rfi-resize.tmp'\n");
            sb.Append("                cat > \"$RS_TMP\" <<'RFI_RS_EOF'\n");
            sb.Append("#!/bin/sh\n");
            sb.Append("LOG=/tmp/rfi-expand.log\n");
            sb.Append("OV_DEV=$(awk '$2==\"/overlay\"{print $1; exit}' /proc/mounts 2>/dev/null)\n");
            sb.Append("if [ -n \"$OV_DEV\" ]; then\n");
            sb.Append("  command -v losetup >/dev/null 2>&1 && losetup -c \"$OV_DEV\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  if command -v resize2fs >/dev/null 2>&1 && resize2fs \"$OV_DEV\" >>\"$LOG\" 2>&1; then\n");
            sb.Append("    rm -f /etc/rfi-resize.pending\n");
            sb.Append("  fi\n");
            sb.Append("fi\n");
            sb.Append("exit 0\n");
            sb.Append("RFI_RS_EOF\n");
            sb.Append("                if [ -s \"$RS_TMP\" ] && chmod 755 \"$RS_TMP\" && [ -x \"$RS_TMP\" ] && mv -f \"$RS_TMP\" /etc/uci-defaults/99-rfi-resize && touch /etc/rfi-resize.pending; then\n");
            sb.Append("                  echo 'RFI_NEED_REBOOT=1'\n");
            sb.Append("                  echo '[TIP] 已写入开机续跑脚本 /etc/uci-defaults/99-rfi-resize，重启后将自动完成阶段二扩容'\n");
            sb.Append("                else\n");
            sb.Append("                  rm -f \"$RS_TMP\"\n");
            sb.Append("                  echo '[ERROR] 写入重启续跑脚本失败，请勿依赖自动续跑，需重启后手动执行阶段二'\n");
            sb.Append("                fi\n");
            sb.Append("              fi\n");
            sb.Append("            else\n");
            sb.Append("              echo '[INFO] 分区末尾无额外空间或设备不支持在线调整'\n");
            sb.Append("            fi\n");
            sb.Append("          fi\n");
            sb.Append("        fi\n");
            sb.Append("      else\n");
            sb.Append("        echo '[WARN] 未安装 parted，无法自动扩展分区；可先安装 parted 与 resize2fs 后重试'\n");
            sb.Append("      fi\n");
            sb.Append("    else\n");
            sb.Append("      echo \"[INFO] 当前 /overlay 布局（${OV_DEV:-未知}）暂不自动改写分区表，请确认已安装 parted + resize2fs\"\n");
            sb.Append("    fi\n");
            sb.Append("  fi\n");
            sb.Append("fi\n");
            return sb.ToString();
        }

        private static string ValidateHttpsGithubUrl(string url, string allowedPrefix, string label)
        {
            string trimmed = (url ?? "").Trim();
            if (trimmed.Length == 0) return "";
            if (trimmed.IndexOfAny(new char[] { '\'', '"', ' ', '\t', '\r', '\n', '`', '$', ';', '|', '&' }) >= 0)
                throw new ArgumentException(label + " URL 包含非法字符。");
            Uri parsed;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out parsed) || parsed.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException(label + " URL 必须是有效的 HTTPS 地址。");
            if (!string.IsNullOrEmpty(allowedPrefix) && !trimmed.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(label + " URL 不在受信任的官方前缀下。");
            return trimmed;
        }

        public static string BuildInstallOpenBoxScript(int port, string installScriptUrl)
        {
            return BuildInstallOpenBoxScript(port, installScriptUrl, null);
        }

        public static string BuildInstallOpenBoxScript(int port, string installScriptUrl, string expectedSha256)
        {
            string safeUrl = ValidateHttpsGithubUrl(installScriptUrl, null, "Open-Box 脚本");
            if (safeUrl.Length > 0 &&
                !safeUrl.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase) &&
                !safeUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Open-Box 脚本地址不在受信任的 GitHub 域名下。");
            }
            string safeSha = (expectedSha256 ?? "").Trim().ToLowerInvariant();
            if (safeSha.Length > 0 && !Regex.IsMatch(safeSha, @"\A[0-9a-f]{64}\z"))
                throw new ArgumentException("Open-Box 安装脚本 SHA-256 格式无效。");
            var sb = new StringBuilder();
            sb.Append("echo '=== Open-Box 自动安装 ==='\n");
            sb.Append("OB_PORT=").Append(port).Append("\n");
            sb.Append("OB_ARCH=$(uname -m 2>/dev/null || echo unknown)\n");
            sb.Append("MEM_MB=$(awk '/MemTotal:/{print int($2/1024)}' /proc/meminfo 2>/dev/null || echo 0)\n");
            sb.Append("echo \"[INFO] 架构: $OB_ARCH, 内存: ${MEM_MB}MiB, 可用空间: ${FREE_KB:-0}KiB, 目标端口: $OB_PORT\"\n");
            sb.Append("if [ -d /opt/open-box ] || command -v open-box >/dev/null 2>&1; then\n");
            sb.Append("  echo '[OK] 检测到 Open-Box 已安装，跳过重复安装'\n");
            sb.Append("elif [ \"$ONLINE\" = 0 ]; then\n");
            sb.Append("  echo '[SKIP] 当前离线，跳过 Open-Box 自动下载安装'\n");
            sb.Append("elif [ \"${FREE_KB:-0}\" -lt 65536 ]; then\n");
            sb.Append("  echo '[WARN] 可用空间低于 64MiB，已中止 Open-Box 安装，请先扩容'\n");
            sb.Append("else\n");
            sb.Append("  for _dep in tar gzip curl ca-bundle; do\n");
            sb.Append("    pkg_installed \"$_dep\" || pkg_install \"$_dep\" >/dev/null 2>&1 || true\n");
            sb.Append("  done\n");
            sb.Append("  OB_RAW_URL='").Append(safeUrl).Append("'\n");
            sb.Append("  OB_PIN_SHA='").Append(safeSha).Append("'\n");
            sb.Append("  if [ -z \"$OB_RAW_URL\" ]; then\n");
            sb.Append("    echo '[INFO] 已补齐 Open-Box 基础依赖 (tar/gzip/curl/ca-bundle)；请在本机配置官方 install.sh 地址或参考 liandu2024/Open-Box 仓库'\n");
            sb.Append("  else\n");
            sb.Append("    case \"$OB_RAW_URL\" in https://raw.githubusercontent.com/*|https://github.com/*) ;; *) echo '[ERROR] Open-Box 脚本地址不在受信任的 GitHub 域名下，已中止'; OB_RAW_URL='' ;; esac\n");
            sb.Append("  fi\n");
            sb.Append("  if [ -n \"$OB_RAW_URL\" ]; then\n");
            sb.Append("    (\n");
            sb.Append("    OB_SCRIPT='/tmp/rfi-openbox-install.sh'; rm -f \"$OB_SCRIPT\"\n");
            sb.Append("    trap 'rm -f \"$OB_SCRIPT\"' EXIT INT TERM\n");
            sb.Append("    _ob_fetch() { _u=\"$1\"; if command -v curl >/dev/null 2>&1; then run_to 35 curl -fsSL \"$_u\" -o \"$OB_SCRIPT\" 2>/dev/null; elif command -v wget >/dev/null 2>&1; then run_to 35 wget -qO \"$OB_SCRIPT\" \"$_u\" 2>/dev/null; else return 1; fi; }\n");
            sb.Append("    if [ -n \"$OB_PIN_SHA\" ] || [ \"${RFI_ALLOW_UNPINNED_MIRRORS:-0}\" = 1 ]; then\n");
            sb.Append("      OB_CANDS=\"$OB_RAW_URL https://ghfast.top/${OB_RAW_URL} https://gh-proxy.com/${OB_RAW_URL} https://gh.llkk.cc/${OB_RAW_URL}\"\n");
            sb.Append("    else\n");
            sb.Append("      OB_CANDS=\"$OB_RAW_URL\"\n");
            sb.Append("      echo '[INFO] 未固定 SHA-256，仅允许直连官方 GitHub 地址（不回退第三方代理镜像）'\n");
            sb.Append("    fi\n");
            sb.Append("    for _cand in $OB_CANDS; do\n");
            sb.Append("      rm -f \"$OB_SCRIPT\"\n");
            sb.Append("      echo \"[INFO] 尝试拉取: $_cand\"\n");
            sb.Append("      if _ob_fetch \"$_cand\" && [ -s \"$OB_SCRIPT\" ]; then break; fi\n");
            sb.Append("    done\n");
            sb.Append("    if [ -s \"$OB_SCRIPT\" ]; then\n");
            sb.Append("      OB_SHA256=$(sha256sum \"$OB_SCRIPT\" 2>/dev/null | awk '{print tolower($1)}')\n");
            sb.Append("      echo \"[INFO] 已获取 install.sh (SHA-256: ${OB_SHA256:-未知})\"\n");
            sb.Append("      if [ -n \"$OB_PIN_SHA\" ] && [ \"${OB_SHA256:-}\" != \"$OB_PIN_SHA\" ]; then\n");
            sb.Append("        echo '[ERROR] Open-Box 脚本 SHA-256 校验失败，已拒绝执行！'\n");
            sb.Append("        rm -f \"$OB_SCRIPT\"\n");
            sb.Append("      else\n");
            sb.Append("        [ -z \"$OB_PIN_SHA\" ] && echo '[WARN] 当前未固定官方 SHA-256，仅记录审计摘要（建议核对上游仓库）'\n");
            sb.Append("        date '+%Y-%m-%d %H:%M:%S' > /etc/openbox_install.audit\n");
            sb.Append("        echo \"sha256=${OB_SHA256:-unknown} pinned=${OB_PIN_SHA:-none} port=${OB_PORT} arch=${OB_ARCH}\" >> /etc/openbox_install.audit\n");
            sb.Append("        PORT=\"$OB_PORT\" OPENBOX_PORT=\"$OB_PORT\" sh \"$OB_SCRIPT\" && echo '[OK] Open-Box 安装流程执行完成' || echo '[WARN] Open-Box 安装脚本返回非零状态'\n");
            sb.Append("        rm -f \"$OB_SCRIPT\"\n");
            sb.Append("      fi\n");
            sb.Append("    else\n");
            sb.Append("      echo '[WARN] 无法下载 Open-Box install.sh，请检查网络或手动执行'\n");
            sb.Append("    fi\n");
            sb.Append("    )\n");
            sb.Append("  fi\n");
            sb.Append("fi\n");
            return sb.ToString();
        }

        public static string BuildInstallOpenClashScript(string releaseApiUrl)
        {
            return BuildInstallOpenClashScript(releaseApiUrl, null);
        }

        public static string BuildInstallOpenClashScript(string releaseApiUrl, string expectedSha256)
        {
            string safeApi = ValidateHttpsGithubUrl(releaseApiUrl, "https://api.github.com/", "OpenClash Releases API");
            string safeSha = (expectedSha256 ?? "").Trim().ToLowerInvariant();
            if (safeSha.Length > 0 && !Regex.IsMatch(safeSha, @"\A[0-9a-f]{64}\z"))
                throw new ArgumentException("OpenClash 安装包 SHA-256 格式无效。");
            var sb = new StringBuilder();
            sb.Append("echo '=== OpenClash 自动安装（含 dnsmasq-full 失败回滚） ==='\n");
            sb.Append("OC_ARCH=$(uname -m 2>/dev/null || echo unknown)\n");
            sb.Append("FW='fw3'; (pkg_installed firewall4 || command -v fw4 >/dev/null 2>&1) && FW='fw4'\n");
            sb.Append("echo \"[INFO] 架构: $OC_ARCH, 包管理器: ${PKG:-未知}, 防火墙: $FW, 可用空间: ${FREE_KB:-0}KiB\"\n");
            sb.Append("if pkg_installed luci-app-openclash; then\n");
            sb.Append("  echo '[OK] luci-app-openclash 已安装，跳过重复安装'\n");
            sb.Append("elif [ \"$ONLINE\" = 0 ]; then\n");
            sb.Append("  echo '[SKIP] 当前离线，跳过 OpenClash 自动下载安装'\n");
            sb.Append("elif [ \"${FREE_KB:-0}\" -lt 65536 ]; then\n");
            sb.Append("  echo '[WARN] 可用空间低于 64MiB，已中止 OpenClash 安装，请先扩容'\n");
            sb.Append("elif [ -z \"$PKG\" ]; then\n");
            sb.Append("  echo '[WARN] 未找到 apk/opkg，无法安装 OpenClash'\n");
            sb.Append("else\n");
            sb.Append("  pkg_update_once || true\n");
            sb.Append("  echo '[INFO] 安装 OpenClash 前置依赖...'\n");
            sb.Append("  if [ \"$FW\" = fw4 ]; then\n");
            sb.Append("    OC_DEPS='bash curl ca-bundle coreutils-nohup ruby ruby-yaml kmod-tun kmod-nft-tproxy unzip'\n");
            sb.Append("  else\n");
            sb.Append("    OC_DEPS='bash curl ca-bundle coreutils-nohup ruby ruby-yaml kmod-tun iptables-mod-tproxy iptables-mod-extra ipset unzip'\n");
            sb.Append("  fi\n");
            sb.Append("  for _d in $OC_DEPS; do pkg_installed \"$_d\" || pkg_install \"$_d\" >/dev/null 2>&1 || true; done\n");
            sb.Append("  if ! pkg_installed dnsmasq-full; then\n");
            sb.Append("    echo '[INFO] 准备将 dnsmasq 替换为 dnsmasq-full（带失败自动回滚）...'\n");
            sb.Append("    [ -f /etc/config/dhcp ] && cp -f /etc/config/dhcp /etc/config/dhcp.rfi.bak 2>/dev/null || true\n");
            sb.Append("    rollback_dm_on_fail() {\n");
            sb.Append("      echo '[WARN] dnsmasq-full 替换失败，正在自动回滚原版 dnsmasq 与 dhcp 配置...'\n");
            sb.Append("      if [ \"$PKG\" = apk ]; then apk add dnsmasq >/dev/null 2>&1 || true; else opkg install dnsmasq >/dev/null 2>&1 || true; fi\n");
            sb.Append("      [ -f /etc/config/dhcp.rfi.bak ] && cp -f /etc/config/dhcp.rfi.bak /etc/config/dhcp 2>/dev/null || true\n");
            sb.Append("      /etc/init.d/dnsmasq restart >/dev/null 2>&1 || true\n");
            sb.Append("    }\n");
            sb.Append("    if [ \"$PKG\" = apk ]; then\n");
            sb.Append("      if run_to 25 apk add --simulate dnsmasq-full >/dev/null 2>&1; then\n");
            sb.Append("        (run_to 60 apk del dnsmasq >/dev/null 2>&1 || true; run_to 90 apk add dnsmasq-full) || rollback_dm_on_fail\n");
            sb.Append("      else echo '[WARN] apk 模拟安装 dnsmasq-full 失败，已保留原版 dnsmasq 以防断网'; fi\n");
            sb.Append("    else\n");
            sb.Append("      if run_to 25 opkg install --noaction dnsmasq-full >/dev/null 2>&1; then\n");
            sb.Append("        (run_to 60 opkg remove dnsmasq >/dev/null 2>&1 || true; run_to 90 opkg install dnsmasq-full) || rollback_dm_on_fail\n");
            sb.Append("      else echo '[WARN] opkg 模拟安装 dnsmasq-full 失败，已保留原版 dnsmasq 以防断网'; fi\n");
            sb.Append("    fi\n");
            sb.Append("  fi\n");
            sb.Append("  OC_EXT='ipk'; [ \"$PKG\" = apk ] && OC_EXT='apk'\n");
            sb.Append("  OC_API='").Append(safeApi).Append("'\n");
            sb.Append("  OC_PIN_SHA='").Append(safeSha).Append("'\n");
            sb.Append("  if [ -z \"$OC_API\" ]; then\n");
            sb.Append("    echo '[INFO] 已完成 OpenClash 依赖与 dnsmasq-full 事务准备；请上传对应 .'\"$OC_EXT\"' 安装包或参考 vernesong/OpenClash 仓库安装'\n");
            sb.Append("  else\n");
            sb.Append("    _oc_get() { _u=\"$1\"; if command -v curl >/dev/null 2>&1; then run_to 35 curl -fsSL \"$_u\" 2>/dev/null; elif command -v wget >/dev/null 2>&1; then run_to 35 wget -qO- \"$_u\" 2>/dev/null; else return 1; fi; }\n");
            sb.Append("    _oc_dl() { _u=\"$1\"; _o=\"$2\"; if command -v curl >/dev/null 2>&1; then run_to 90 curl -fsSL \"$_u\" -o \"$_o\" 2>/dev/null; elif command -v wget >/dev/null 2>&1; then run_to 90 wget -qO \"$_o\" \"$_u\" 2>/dev/null; else return 1; fi; }\n");
            sb.Append("    OC_URL=$(_oc_get \"$OC_API\" | grep -oE \"https://github\\.com/vernesong/OpenClash/releases/download/[A-Za-z0-9._~/%+-]+luci-app-openclash[A-Za-z0-9._~/%+-]*\\.${OC_EXT}\" | head -n1 || true)\n");
            sb.Append("    if [ -n \"$OC_URL\" ]; then\n");
            sb.Append("      (\n");
            sb.Append("      OC_PKG=\"/tmp/luci-app-openclash.${OC_EXT}\"; rm -f \"$OC_PKG\"\n");
            sb.Append("      trap 'rm -f \"$OC_PKG\"' EXIT INT TERM\n");
            sb.Append("      if [ -n \"$OC_PIN_SHA\" ] || [ \"${RFI_ALLOW_UNPINNED_MIRRORS:-0}\" = 1 ]; then\n");
            sb.Append("        OC_CANDS=\"$OC_URL https://ghfast.top/${OC_URL} https://gh-proxy.com/${OC_URL} https://gh.llkk.cc/${OC_URL}\"\n");
            sb.Append("      else\n");
            sb.Append("        OC_CANDS=\"$OC_URL\"\n");
            sb.Append("        echo '[INFO] 未固定 SHA-256，仅允许直连 GitHub 官方 Release 地址（不回退第三方代理镜像）'\n");
            sb.Append("      fi\n");
            sb.Append("      for _cand in $OC_CANDS; do\n");
            sb.Append("        rm -f \"$OC_PKG\"\n");
            sb.Append("        echo \"[INFO] 尝试下载 OpenClash: $_cand\"\n");
            sb.Append("        if _oc_dl \"$_cand\" \"$OC_PKG\" && [ -s \"$OC_PKG\" ]; then break; fi\n");
            sb.Append("      done\n");
            sb.Append("      if [ -s \"$OC_PKG\" ]; then\n");
            sb.Append("        OC_SHA256=$(sha256sum \"$OC_PKG\" 2>/dev/null | awk '{print tolower($1)}')\n");
            sb.Append("        echo \"[INFO] OpenClash 包 SHA-256: ${OC_SHA256:-未知}\"\n");
            sb.Append("        if [ -n \"$OC_PIN_SHA\" ] && [ \"${OC_SHA256:-}\" != \"$OC_PIN_SHA\" ]; then\n");
            sb.Append("          echo '[ERROR] OpenClash 安装包 SHA-256 校验失败，已中止安装！'\n");
            sb.Append("          rm -f \"$OC_PKG\"\n");
            sb.Append("        else\n");
            sb.Append("          if [ \"$PKG\" = apk ]; then\n");
            sb.Append("            echo '[WARN] 第三方 APK 未经官方源签名，正在安装（请确保来源可信）...'\n");
            sb.Append("            run_to 120 apk add --allow-untrusted \"$OC_PKG\"\n");
            sb.Append("          else\n");
            sb.Append("            run_to 120 opkg install \"$OC_PKG\"\n");
            sb.Append("          fi\n");
            sb.Append("          rm -f \"$OC_PKG\"\n");
            sb.Append("          pkg_installed luci-app-openclash && echo '[OK] OpenClash 已安装完成' || echo '[WARN] OpenClash 安装后校验未通过'\n");
            sb.Append("        fi\n");
            sb.Append("      else\n");
            sb.Append("        echo '[WARN] OpenClash 安装包下载失败，请检查网络或手动上传安装'\n");
            sb.Append("      fi\n");
            sb.Append("      )\n");
            sb.Append("    else\n");
            sb.Append("      echo '[WARN] 未获取到匹配且受信任的 OpenClash 官方下载链接，请检查网络或手动安装'\n");
            sb.Append("    fi\n");
            sb.Append("  fi\n");
            sb.Append("fi\n");
            return sb.ToString();
        }
    }
}
