#!/bin/sh
# OnlinePluginsRunner.sh — 路舟「在线插件」远端执行器
# 用法：sh -s probe | sh -s install <pkg1> [pkg2 ...]
set -u

MODE="${1:-probe}"
[ $# -gt 0 ] && shift
AUTO_ZH="${RFI_AUTO_ZH:-1}"
TRY_CN_MIRROR="${RFI_TRY_CN_MIRROR:-1}"
PKG_UPDATED=0
FEED_BACKED_UP=0

run_to() {
  _t="$1"; shift
  if command -v timeout >/dev/null 2>&1; then
    timeout "$_t" "$@"
  else
    "$@"
  fi
}

detect_pkg_mgr() {
  if command -v apk >/dev/null 2>&1; then echo "apk"
  elif command -v opkg >/dev/null 2>&1; then echo "opkg"
  else echo ""; fi
}

detect_distro() {
  _id=""
  [ -r /etc/openwrt_release ] && _id=$(grep '^DISTRIB_ID=' /etc/openwrt_release | cut -d= -f2- | tr -d "'\"")
  [ -z "$_id" ] && [ -r /etc/os-release ] && _id=$(grep '^ID=' /etc/os-release | cut -d= -f2- | tr -d "'\"")
  echo "$_id" | tr 'A-Z' 'a-z'
}

detect_target() {
  [ -r /etc/openwrt_release ] && grep '^DISTRIB_TARGET=' /etc/openwrt_release | cut -d= -f2- | tr -d "'\"" || echo "未知"
}

detect_release() {
  [ -r /etc/openwrt_release ] && grep '^DISTRIB_RELEASE=' /etc/openwrt_release | cut -d= -f2- | tr -d "'\"" || echo "未知"
}

detect_kernel() {
  uname -r 2>/dev/null || echo "未知"
}

detect_offload() {
  _sw=$(uci -q get firewall.@defaults[0].flow_offloading 2>/dev/null || echo 0)
  _hw=$(uci -q get firewall.@defaults[0].flow_offloading_hw 2>/dev/null || echo 0)
  if [ "$_hw" = "1" ]; then echo "硬件加速已开启"
  elif [ "$_sw" = "1" ]; then echo "软件加速已开启"
  else echo "已关闭"; fi
}

pkg_installed() {
  _p="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    apk info -e "$_p" >/dev/null 2>&1 && return 0
  else
    opkg list-installed 2>/dev/null | awk -v p="$_p" '$1==p{f=1} END{exit !f}' && return 0
    [ -f "/usr/lib/opkg/info/${_p}.control" ] && return 0
  fi
  return 1
}

oaf_installed_state() {
  _m="$1"
  if pkg_installed "luci-app-oaf" "$_m" || pkg_installed "luci-app-appfilter" "$_m"; then
    echo "installed"; return 0
  fi
  if ls /lib/modules/*/oaf.ko /lib/modules/oaf.ko >/dev/null 2>&1; then
    echo "kmod_only"; return 0
  fi
  echo "none"
}

is_safe_pkg() {
  printf '%s\n' "$1" | grep -Eq '^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$'
}

df_free_mb() {
  _t="$1"; [ -e "$_t" ] || _t="/"
  _kb=$(df -k "$_t" 2>/dev/null | awk 'NR==2{print $4}')
  case "$_kb" in ''|*[!0-9]*) echo "-1" ;; *) echo $((_kb / 1024)) ;; esac
}

ram_free_mb() {
  _kb=$(awk '/MemAvailable:/{print $2; exit}' /proc/meminfo 2>/dev/null)
  [ -z "$_kb" ] && _kb=$(awk '/MemFree:/{print $2; exit}' /proc/meminfo 2>/dev/null)
  case "$_kb" in ''|*[!0-9]*) echo "-1" ;; *) echo $((_kb / 1024)) ;; esac
}

fmt_space() {
  _mb="$1"
  if [ "$_mb" -lt 0 ] 2>/dev/null; then
    echo "未知"
  elif [ "$_mb" -ge 1024 ]; then
    _gb=$((_mb / 1024))
    _d=$(( (_mb % 1024) * 10 / 1024 ))
    echo "${_mb} MB (约 ${_gb}.${_d} GB)"
  else
    echo "${_mb} MB"
  fi
}

feed_files() {
  for _f in /etc/opkg/distfeeds.conf /etc/opkg/customfeeds.conf /etc/apk/repositories.d/*.list /etc/apk/repositories; do
    [ -f "$_f" ] && echo "$_f"
  done
}

FEED_BAK_DIR="/tmp/rfi_feeds_bak_$$"

backup_feeds() {
  [ "$FEED_BACKED_UP" -eq 1 ] && return 0
  rm -rf "$FEED_BAK_DIR" && mkdir -p "$FEED_BAK_DIR" || return 1
  : > "${FEED_BAK_DIR}/manifest" || return 1
  _bi=0
  for _f in $(feed_files); do
    _bi=$((_bi + 1))
    cp -p "$_f" "${FEED_BAK_DIR}/${_bi}.bak" 2>/dev/null || { rm -rf "$FEED_BAK_DIR"; return 1; }
    printf '%s|%s\n' "$_bi" "$_f" >> "${FEED_BAK_DIR}/manifest" || { rm -rf "$FEED_BAK_DIR"; return 1; }
  done
  FEED_BACKED_UP=1
  return 0
}

restore_feeds() {
  [ "$FEED_BACKED_UP" -eq 0 ] && return 0
  if [ -f "${FEED_BAK_DIR}/manifest" ]; then
    while IFS='|' read -r _bi _f; do
      [ -n "$_bi" ] && [ -n "$_f" ] && [ -f "${FEED_BAK_DIR}/${_bi}.bak" ] && cp -p "${FEED_BAK_DIR}/${_bi}.bak" "$_f" 2>/dev/null || true
    done < "${FEED_BAK_DIR}/manifest"
  fi
  rm -rf "$FEED_BAK_DIR" 2>/dev/null || true
  FEED_BACKED_UP=0
}

switch_cn_mirror() {
  _mir="$1"
  backup_feeds || { echo "  [警告] 软件源配置备份失败，已跳过镜像切换"; return 1; }
  for _f in $(feed_files); do
    _tf="${_f}.rfi_tmp_$$"
    if sed "s|https://downloads\.openwrt\.org|${_mir}/openwrt|g; s|http://downloads\.openwrt\.org|${_mir}/openwrt|g; s|https://downloads\.immortalwrt\.org|${_mir}/immortalwrt|g; s|http://downloads\.immortalwrt\.org|${_mir}/immortalwrt|g" "$_f" > "$_tf" 2>/dev/null; then
      mv -f "$_tf" "$_f" 2>/dev/null || { rm -f "$_tf"; restore_feeds; return 1; }
    else
      rm -f "$_tf"; restore_feeds; return 1
    fi
  done
  return 0
}

ensure_index_updated() {
  _m="$1"
  [ "$PKG_UPDATED" -eq 1 ] && return 0
  echo "正在更新软件源索引…"
  if [ "$_m" = "apk" ]; then
    run_to 25 apk update >/dev/null 2>&1 && { PKG_UPDATED=1; echo "软件源索引更新成功。"; return 0; }
  else
    run_to 25 opkg update >/dev/null 2>&1 && { PKG_UPDATED=1; echo "软件源索引更新成功。"; return 0; }
  fi
  if [ "$TRY_CN_MIRROR" = "1" ]; then
    for _mir in "https://mirrors.tuna.tsinghua.edu.cn" "https://mirrors.ustc.edu.cn" "https://mirrors.aliyun.com"; do
      echo "默认源更新失败，尝试国内镜像：${_mir}"
      restore_feeds
      switch_cn_mirror "$_mir" || continue
      if [ "$_m" = "apk" ]; then
        run_to 25 apk update >/dev/null 2>&1 && { PKG_UPDATED=1; echo "镜像索引更新成功。"; return 0; }
      else
        run_to 25 opkg update >/dev/null 2>&1 && { PKG_UPDATED=1; echo "镜像索引更新成功。"; return 0; }
      fi
    done
    restore_feeds
  fi
  return 1
}

do_probe() {
  _m=$(detect_pkg_mgr)
  _m_desc="未检测到（无法在线安装）"
  [ "$_m" = "apk" ] && _m_desc="apk（OpenWrt 25.12+ 新包格式）"
  [ "$_m" = "opkg" ] && _m_desc="opkg（传统 .ipk 包格式）"

  _arch=$(uname -m 2>/dev/null || echo "未知")
  if [ "$_m" = "apk" ]; then
    _a=$(apk --print-arch 2>/dev/null || true); [ -n "$_a" ] && _arch="$_a"
  elif [ "$_m" = "opkg" ]; then
    _a=$(opkg print-architecture 2>/dev/null | awk 'END{print $2}'); [ -n "$_a" ] && _arch="$_a"
  fi

  _os="未知"; _ver=""
  if [ -f /etc/os-release ]; then
    _os=$(grep '^NAME=' /etc/os-release | cut -d= -f2- | tr -d '"')
    _ver=$(grep '^VERSION=' /etc/os-release | cut -d= -f2- | tr -d '"')
  fi
  _distro=$(detect_distro)
  _tgt=$(detect_target)
  _rel=$(detect_release)
  _kern=$(detect_kernel)
  _off=$(detect_offload)
  _oaf=$(oaf_installed_state "$_m")
  _oaf_desc="未安装"
  [ "$_oaf" = "installed" ] && _oaf_desc="已安装/内置"
  [ "$_oaf" = "kmod_only" ] && _oaf_desc="仅检测到内核模块 oaf.ko"

  _ov=$(df_free_mb /overlay)
  _ov_tag=""
  if [ "$_ov" -ge 0 ] 2>/dev/null; then
    if [ "$_ov" -lt 10 ]; then _ov_tag="[偏小，仅适合轻量插件]"
    elif [ "$_ov" -lt 50 ]; then _ov_tag="[一般，大插件慎装]"
    else _ov_tag="[充足]"; fi
  fi

  _tmp=$(df_free_mb /tmp)
  _ram=$(ram_free_mb)
  _yr=$(date +%Y 2>/dev/null || echo 0)
  _yr_tag="[正常]"
  case "$_yr" in ''|*[!0-9]*) _yr_tag="[无法读取]" ;; *) [ "$_yr" -lt 2024 ] && _yr_tag="[时间异常，HTTPS 源可能校验失败]" ;; esac

  _zh="未检测到（仅安装主包）"
  ls /usr/lib/lua/luci/i18n/*zh-cn*.lmo >/dev/null 2>&1 && _zh="已安装（安装插件时会自动尝试补装中文包）"

  echo ""
  echo "=== 路由器环境探测结果（仅查看，未改动任何配置）==="
  echo "  包管理器     : ${_m_desc}"
  echo "  发行版/目标  : ${_distro:-未知} / ${_rel} / ${_tgt}"
  echo "  CPU 架构     : ${_arch}"
  echo "  内核版本     : ${_kern}"
  echo "  系统版本     : ${_os} ${_ver}"
  echo "  流量加速     : ${_off}（防火墙 NAT/软硬件卸载加速，与应用过滤互斥）"
  echo "  应用过滤     : ${_oaf_desc}（OpenAppFilter/OAF，用于识别与管控上网应用）"
  echo "  插件可用空间 : $(fmt_space "$_ov")  ${_ov_tag}"
  echo "  临时目录空间 : $(fmt_space "$_tmp")"
  echo "  可用内存     : $(fmt_space "$_ram")"
  echo "  系统年份     : ${_yr}  ${_yr_tag}"
  echo "  中文界面     : ${_zh}"
  echo "==================================================="
}

warn_oaf_runtime() {
  _m="$1"
  _off=$(detect_offload)
  [ "$_off" != "已关闭" ] && echo "  [提醒] 当前防火墙「${_off}」，OAF 需关闭 NAT/软硬件加速才能正常过滤！"
  for _c in luci-app-mwan3 luci-app-adguardhome luci-app-adblock; do
    pkg_installed "$_c" "$_m" && echo "  [提醒] 检测到已安装 ${_c}，若 OAF 过滤失效请检查 nf_conn mark 冲突"
  done
  echo "  [提示] 安装后请在 LuCI「服务 -> 应用过滤 -> 应用特征」更新对应地区特征库，并刷新浏览器缓存。"
}

install_local_pkg() {
  _file="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    echo "  [提醒] 本地离线包未经过官方源签名验证，仅在通过 SHA-256 校验后安装"
    run_to 120 apk add --allow-untrusted "$_file"
  else
    run_to 120 opkg install "$_file"
  fi
}

safe_extract_tgz() {
  _tz="$1"; _dst="$2"
  _list=$(tar -ztvf "$_tz" 2>/dev/null) || return 1
  [ -n "$_list" ] || return 1
  _cnt=0; _tot=0
  _bad=$(printf '%s\n' "$_list" | awk '
    BEGIN { bad=0; cnt=0; tot=0 }
    {
      cnt++
      perm=$1; p=""; sz=""; di=0
      for (i=2; i<=NF; i++) {
        if ($i ~ /^[0-9]{4}-[0-9]{2}-[0-9]{2}$/) { di=i; break }
      }
      if (di >= 4) {
        sz=$(di-1)
        for (i=di+2; i<=NF; i++) {
          if (i==di+2) p=$i; else p=p" "$i
        }
      } else {
        sz=$3
        for (i=6; i<=NF; i++) {
          if (i==6) p=$i; else p=p" "$i
        }
      }
      if (substr(perm,1,1) ~ /^[lhbcps]/) { print "LINK:" perm " " p; bad=1; exit }
      if (p ~ /^\// || p ~ /(^|\/)\.\.(\/|$)/) { print "PATH:" p; bad=1; exit }
      if (substr(perm,1,1) == "-") {
        if (sz !~ /^[0-9]+$/) { print "BADSIZE:" sz " " p; bad=1; exit }
        if (sz > 33554432) { print "SIZE:" sz " " p; bad=1; exit }
        tot += sz
      }
      if (cnt > 128) { print "COUNT:" cnt; bad=1; exit }
      if (tot > 67108864) { print "TOTAL:" tot; bad=1; exit }
    }
    END { if (!bad) print "OK" }
  ')
  if [ "$_bad" != "OK" ]; then
    echo "  [中止] 离线压缩包未通过安全检查（${_bad}）"
    return 1
  fi
  tar -zxf "$_tz" -C "$_dst" || return 1
  return 0
}

install_oaf_offline() {
  _m="$1"; _dir="/tmp/rfi_oaf"
  [ -d "$_dir" ] || return 1
  _ov=$(df_free_mb /overlay)
  if [ "$_ov" -ge 0 ] && [ "$_ov" -lt 5 ]; then
    echo "  [中止] /overlay 空间不足（仅剩 ${_ov} MB，OAF 建议 >= 5 MB）"; return 2
  fi
  _kern=$(detect_kernel)
  if [ -f "$_dir/meta.txt" ]; then
    _mk=$(grep '^KERNEL=' "$_dir/meta.txt" | cut -d= -f2-)
    if [ -n "$_mk" ] && [ "$_mk" != "$_kern" ]; then
      echo "  [中止] 内核不匹配：路由器 ${_kern} != 离线包 ${_mk}（禁止强装 kmod-oaf）"; return 1
    fi
  fi
  if [ ! -s "$_dir/sha256sums.txt" ]; then
    echo "  [中止] 缺少 sha256sums.txt 校验清单，拒绝安装离线包"; return 1
  fi
  if ! (cd "$_dir" && sha256sum -c sha256sums.txt >/dev/null 2>&1); then
    echo "  [中止] OAF 离线包远端 SHA-256 校验失败，已拒绝解压和安装"; return 1
  fi
  _extdir="${_dir}/extract_$$"
  rm -rf "$_extdir" && mkdir -p "$_extdir" || return 1
  for _tz in "$_dir"/*.tar.gz; do
    [ -f "$_tz" ] || continue
    if ! safe_extract_tgz "$_tz" "$_extdir"; then
      echo "  [中止] 离线包解压失败：$(basename "$_tz")"
      rm -rf "$_extdir" 2>/dev/null || true
      return 1
    fi
  done
  _ext="ipk"; [ "$_m" = "apk" ] && _ext="apk"
  _fail=0
  for _pat in "kmod-oaf*.${_ext}" "appfilter*.${_ext}" "luci-app-oaf*.${_ext}" "luci-i18n-oaf-zh-cn*.${_ext}"; do
    _f=$(find "$_extdir" -maxdepth 3 -type f -name "$_pat" 2>/dev/null | head -n 1)
    if [ -z "$_f" ]; then
      # Only allow standalone files in $_dir that are explicitly listed in sha256sums.txt.
      _cand=$(awk '{print $2}' "$_dir/sha256sums.txt" 2>/dev/null | while IFS= read -r _fn; do
        case "$_fn" in
          $_pat) [ -f "${_dir}/${_fn}" ] && { printf '%s\n' "${_dir}/${_fn}"; break; } ;;
        esac
      done)
      _f="$_cand"
    fi
    [ -z "$_f" ] && continue
    case "$_f" in
      "${_dir}"/*) ;;
      *) echo "  [中止] 检测到越界文件路径：$_f"; _fail=1; break ;;
    esac
    echo "  [离线] 安装 $(basename "$_f")…"
    if ! install_local_pkg "$_f" "$_m"; then
      echo "  [失败] $(basename "$_f") 安装失败（未卸载旧版，未执行强制覆盖）"
      _fail=1; break
    fi
  done
  rm -rf "$_dir" 2>/dev/null || true
  [ "$_fail" -eq 0 ] || return 1
  if ! pkg_installed "luci-app-oaf" "$_m" && ! pkg_installed "luci-app-appfilter" "$_m"; then
    echo "  [失败] 安装后复验未找到 luci-app-oaf / luci-app-appfilter"; return 1
  fi
  echo "  [成功] OAF 离线包已通过校验、按顺序安装并复验"
  warn_oaf_runtime "$_m"
  return 0
}

install_oaf_smart() {
  _p="$1"; _m="$2"
  if [ -d /tmp/rfi_oaf ]; then
    install_oaf_offline "$_m"; return $?
  fi
  _st=$(oaf_installed_state "$_m")
  if [ "$_st" = "installed" ]; then
    echo "  [跳过] 已内置/安装应用过滤（OAF），可直接去「服务 -> 应用过滤」使用"
    warn_oaf_runtime "$_m"
    return 0
  fi
  _distro=$(detect_distro)
  if [ "$_distro" = "immortalwrt" ]; then
    echo "  [提示] 检测到 ImmortalWrt，优先尝试官方源包 luci-app-appfilter"
    install_one_raw "luci-app-appfilter" "$_m" && { warn_oaf_runtime "$_m"; return 0; }
    echo "  [提示] 未找到 luci-app-appfilter，回退尝试 ${_p}"
    install_one_raw "$_p" "$_m" && { warn_oaf_runtime "$_m"; return 0; }
    return 1
  fi
  echo "  [提示] OpenWrt 官方源通常不含 kmod-oaf（当前：${_distro:-未知} / $(detect_release) / 内核 $(detect_kernel)）。"
  echo "  [建议] 请在路舟中启用「OAF 官方离线包下载校验并推送」，或改刷预集成 OAF 的 FanchmWrt 固件。"
  return 1
}

install_one_raw() {
  _p="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    _out=$(run_to 120 apk add "$_p" 2>&1); _rc=$?
  else
    _out=$(run_to 120 opkg install "$_p" 2>&1); _rc=$?
  fi
  if [ "$_rc" -ne 0 ]; then
    _reason=$(printf '%s' "$_out" | tr '\r\n' '  ' | cut -c1-180)
    [ "$_rc" -eq 124 ] && _reason="下载或安装超时（120 秒）"
    echo "  [失败] ${_reason}"; return 1
  fi
  if ! pkg_installed "$_p" "$_m"; then
    echo "  [失败] 安装后复验未找到该包（可能存在未满足依赖）"; return 1
  fi
  return 0
}

install_one() {
  _p="$1"; _m="$2"; _idx="$3"; _tot="$4"
  echo "[${_idx}/${_tot}] 正在处理：${_p}"
  if ! is_safe_pkg "$_p"; then
    echo "  [失败] 非法包名：${_p}"; return 1
  fi
  if [ "$_p" = "luci-app-oaf" ] || [ "$_p" = "luci-app-appfilter" ]; then
    install_oaf_smart "$_p" "$_m"; return $?
  fi
  if pkg_installed "$_p" "$_m"; then
    echo "  [跳过] 已安装"; return 0
  fi
  _ov=$(df_free_mb /overlay)
  if [ "$_ov" -ge 0 ] && [ "$_ov" -lt 2 ]; then
    echo "  [中止] /overlay 空间不足（仅剩 ${_ov} MB）"; return 2
  fi
  install_one_raw "$_p" "$_m" || return 1
  if [ "$AUTO_ZH" = "1" ] && ls /usr/lib/lua/luci/i18n/*zh-cn*.lmo >/dev/null 2>&1; then
    case "$_p" in
      luci-app-*)
        _zh_pkg="luci-i18n-${_p#luci-app-}-zh-cn"
        if ! pkg_installed "$_zh_pkg" "$_m"; then
          if [ "$_m" = "apk" ]; then run_to 30 apk add "$_zh_pkg" >/dev/null 2>&1 || true
          else run_to 30 opkg install "$_zh_pkg" >/dev/null 2>&1 || true; fi
        fi ;;
    esac
  fi
  echo "  [成功] 已安装并通过复验"
  return 0
}

pkg_in_repo() {
  _p="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    apk list -a "$_p" 2>/dev/null | awk -v p="${_p}-" 'index($1,p)==1 && substr($1,length(p)+1,1) ~ /^[0-9]$/{f=1} END{exit !f}' && return 0
    apk search -e "$_p" 2>/dev/null | awk -v p="${_p}-" 'index($1,p)==1 && substr($1,length(p)+1,1) ~ /^[0-9]$/{f=1} END{exit !f}' && return 0
  else
    opkg info "$_p" 2>/dev/null | grep -Fqx "Package: ${_p}" && return 0
  fi
  return 1
}

pkg_sim_ok() {
  _p="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    _so=$(run_to 25 apk add --simulate "$_p" 2>&1); _src=$?
  else
    _so=$(run_to 25 opkg install --noaction "$_p" 2>&1); _src=$?
  fi
  if [ "$_src" -ne 0 ]; then
    printf '%s' "$_so" | tr '\r\n' '  ' | cut -c1-140
    return 1
  fi
  return 0
}

preflight_batch() {
  _m="$1"; shift
  _distro=$(detect_distro)
  _rel=$(detect_release)
  _tgt=$(detect_target)
  _kern=$(detect_kernel)
  _ov=$(df_free_mb /overlay)
  _tmp=$(df_free_mb /tmp)
  _ram=$(ram_free_mb)
  echo ""
  echo "=== 安装前自动兼容性与依赖预检 ==="
  echo "  固件/版本/目标 : ${_distro:-未知} / ${_rel} / ${_tgt}"
  echo "  内核/包管理器  : ${_kern} / ${_m}"
  echo "  空间(/overlay) : $(fmt_space "$_ov") | /tmp: $(fmt_space "$_tmp") | 内存: $(fmt_space "$_ram")"
  [ "$_ov" -ge 0 ] && [ "$_ov" -lt 10 ] && echo "  [警告] /overlay < 10 MB，仅适合轻量插件"
  [ "$_tmp" -ge 0 ] && [ "$_tmp" -lt 10 ] && echo "  [警告] /tmp < 10 MB，下载大包可能失败"
  [ "$_ram" -ge 0 ] && [ "$_ram" -lt 32 ] && echo "  [警告] 可用内存 < 32 MB，注意 OOM 风险"
  for _p in "$@"; do
    if ! is_safe_pkg "$_p"; then
      echo "  [拦截] ${_p}：非法包名"; continue
    fi
    if [ "$_p" = "luci-app-oaf" ] || [ "$_p" = "luci-app-appfilter" ]; then
      if [ -d /tmp/rfi_oaf ]; then
        echo "  [离线] ${_p}：使用 /tmp/rfi_oaf 离线包（安装时校核内核）"
      elif [ "$(oaf_installed_state "$_m")" = "installed" ]; then
        echo "  [跳过] ${_p}：已内置/安装"
      elif [ "$_distro" = "immortalwrt" ]; then
        echo "  [适配] ${_p}：ImmortalWrt 优先查装 luci-app-appfilter"
      else
        echo "  [受阻] ${_p}：官方源通常不含 kmod-oaf，需离线匹配包或 FanchmWrt"
      fi
      continue
    fi
    [ "$_p" = "luci-app-store" ] && [ "$_distro" != "istoreos" ] && echo "  [慎装] ${_p}：非 iStoreOS 不建议强装内置商店"
    if pkg_installed "$_p" "$_m"; then
      echo "  [跳过] ${_p}：已安装"; continue
    fi
    if ! pkg_in_repo "$_p" "$_m"; then
      echo "  [源缺失] ${_p}：当前源未收录（可能需第三方源或离线包）"; continue
    fi
    _err=$(pkg_sim_ok "$_p" "$_m")
    if [ $? -eq 0 ]; then
      echo "  [可装] ${_p}：源内存在且依赖模拟通过"
    else
      echo "  [依赖异常] ${_p}：${_err}"
    fi
  done
  echo "=================================="
}

do_install() {
  _m=$(detect_pkg_mgr)
  [ -z "$_m" ] && { echo "[错误] 未检测到 apk 或 opkg 包管理器"; exit 2; }
  if [ "$_m" = "opkg" ] && [ -f /var/lock/opkg.lock ]; then
    echo "[错误] 检测到 /var/lock/opkg.lock，可能正有其他安装任务在运行"; exit 3
  fi
  if [ "$_m" = "apk" ] && [ -f /lib/apk/db/lock ]; then
    echo "[提示] 检测到 apk 锁文件，如遇冲突请稍后重试"
  fi
  _yr=$(date +%Y 2>/dev/null || echo 0)
  case "$_yr" in ''|*[!0-9]*) ;; *) [ "$_yr" -lt 2024 ] && echo "[警告] 系统年份为 ${_yr}，HTTPS 软件源可能证书校验失败" ;; esac
  trap 'restore_feeds' EXIT INT TERM
  ensure_index_updated "$_m" || echo "[警告] 软件源索引更新失败，将尝试使用本地缓存继续安装"
  preflight_batch "$_m" "$@"
  _tot="$#"; _idx=0; _ok=0; _fail=0
  echo ""
  echo "=== 开始串行安装（共 ${_tot} 个包）==="
  for _pkg in "$@"; do
    _idx=$((_idx + 1))
    install_one "$_pkg" "$_m" "$_idx" "$_tot"
    _rc=$?
    if [ "$_rc" -eq 0 ]; then _ok=$((_ok + 1))
    elif [ "$_rc" -eq 2 ]; then _fail=$((_fail + 1)); echo "[中止] 空间不足，已停止后续安装"; break
    else _fail=$((_fail + 1)); fi
  done
  rm -f /tmp/luci-indexcache* 2>/dev/null || true
  rm -rf /tmp/luci-modulecache/* 2>/dev/null || true
  restore_feeds
  echo ""
  echo "=== 安装结束：成功或已跳过 ${_ok} 个 · 失败 ${_fail} 个 ==="
  echo "（已刷新 LuCI 菜单缓存，重新打开路由器后台即可看到新插件）"
  [ "$_fail" -eq 0 ]
}

case "$MODE" in
  probe) do_probe ;;
  install) do_install "$@" ;;
  *) echo "[错误] 未知模式：${MODE}"; exit 1 ;;
esac
