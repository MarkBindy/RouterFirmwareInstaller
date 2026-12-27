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

pkg_installed() {
  _p="$1"; _m="$2"
  if [ "$_m" = "apk" ]; then
    apk info -e "$_p" >/dev/null 2>&1 && return 0
  else
    opkg list-installed 2>/dev/null | grep -q "^${_p} " && return 0
    [ -f "/usr/lib/opkg/info/${_p}.control" ] && return 0
  fi
  return 1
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

backup_feeds() {
  [ "$FEED_BACKED_UP" -eq 1 ] && return 0
  for _f in $(feed_files); do
    [ -f "${_f}.rfi.bak" ] || cp "$_f" "${_f}.rfi.bak" 2>/dev/null || true
  done
  FEED_BACKED_UP=1
}

restore_feeds() {
  [ "$FEED_BACKED_UP" -eq 0 ] && return 0
  for _f in $(feed_files); do
    [ -f "${_f}.rfi.bak" ] && mv -f "${_f}.rfi.bak" "$_f" 2>/dev/null || true
  done
  FEED_BACKED_UP=0
}

switch_cn_mirror() {
  _mir="$1"; backup_feeds
  for _f in $(feed_files); do
    sed -i "s|https\?://downloads\.openwrt\.org|${_mir}/openwrt|g; s|https\?://downloads\.immortalwrt\.org|${_mir}/immortalwrt|g" "$_f" 2>/dev/null || true
  done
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
      switch_cn_mirror "$_mir"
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
  echo "  CPU 架构     : ${_arch}"
  echo "  系统版本     : ${_os} ${_ver}"
  echo "  插件可用空间 : $(fmt_space "$_ov")  ${_ov_tag}"
  echo "  临时目录空间 : $(fmt_space "$_tmp")"
  echo "  可用内存     : $(fmt_space "$_ram")"
  echo "  系统年份     : ${_yr}  ${_yr_tag}"
  echo "  中文界面     : ${_zh}"
  echo "==================================================="
}

install_one() {
  _p="$1"; _m="$2"; _idx="$3"; _tot="$4"
  echo "[${_idx}/${_tot}] 正在处理：${_p}"
  if ! is_safe_pkg "$_p"; then
    echo "  [失败] 非法包名：${_p}"; return 1
  fi
  if pkg_installed "$_p" "$_m"; then
    echo "  [跳过] 已安装"; return 0
  fi
  _ov=$(df_free_mb /overlay)
  if [ "$_ov" -ge 0 ] && [ "$_ov" -lt 2 ]; then
    echo "  [中止] /overlay 空间不足（仅剩 ${_ov} MB）"; return 2
  fi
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
