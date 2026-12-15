#!/usr/bin/env bash
# 在一个可见窗口里"看着" GEIMG 命令跑。
#
# 为什么这么做：GE_IMG_Tool.exe 是 WinExe，从脚本调用时输出被管道收走，旁边的人看不到。
# 早先试过"用 cmd 批处理把命令塞进新窗口"，但那要经过 bash→cmd→start→cmd 四层引号，
# 再加上中文路径与 chcp，批处理解析会坏掉（表现为莫名其妙的退出码、日志为空）。
#
# 现在的做法把两件事拆开：
#   ① 另开一个窗口**实时跟踪日志文件**（--log 每行都 flush，所以接近实时）；
#   ② 命令本身在当前进程正常跑，退出码与输出照样被调用方拿到。
# 这样既没有嵌套引号问题，也不用让中文路径穿过 PowerShell 的参数解析。
#
# 用法：
#   scripts/geimg-visible.sh <工作目录> <标题> <窗口停留秒数> <命令...>
#
# 退出码：与命令一致。

set -u

if [ $# -lt 4 ]; then
  echo "用法: geimg-visible.sh <工作目录> <标题> <停留秒数> <命令...>" >&2
  exit 2
fi

WORK="$1"; TITLE="$2"; LINGER="$3"; shift 3

# 跟踪窗口只接收 ASCII 路径，避免中文穿过 bash→PowerShell 的参数解析
ASCII_TMP="${TEMP:-/c/Users/$USERNAME/AppData/Local/Temp}"
ASCII_TMP="$(cygpath -w "$ASCII_TMP" 2>/dev/null || echo "$ASCII_TMP")"
mkdir -p "$WORK"
LOG_ASCII="$ASCII_TMP\\geimg-visible.log"
LOG_LOCAL="$WORK/visible.log"

: > "$LOG_LOCAL"
rm -f "$LOG_ASCII" 2>/dev/null

# ① 打开跟踪窗口。必须经 cmd /c start 才会真的另开一个控制台窗口——
#    直接从 bash 里后台跑 powershell 并把输出重定向掉，窗口不会出现（用户反馈"没看到窗口"就是这个原因）。
#    监视脚本写成文件、只接收 ASCII 路径，避开多层引号与中文参数的解析问题。
WATCH_PS="$(cygpath -w "$ASCII_TMP\geimg-watch.ps1")"
cmd //c start "" powershell -NoProfile -ExecutionPolicy Bypass -File "$WATCH_PS" -Log "$LOG_ASCII" -Linger "$LINGER" >/dev/null 2>&1

# ② 正常执行命令。stdout 丢掉（--log 已捕获同一份内容），否则日志会被打印两遍
"$1" "${@:2}" --log "$LOG_ASCII" >/dev/null
CODE=$?

# 触发跟踪窗口收尾
printf 'EXIT=%s\n' "$CODE" >> "$LOG_ASCII" 2>/dev/null

# 归档一份到工作目录，便于事后查阅
if [ -f "$LOG_ASCII" ]; then cp "$LOG_ASCII" "$LOG_LOCAL" 2>/dev/null; fi
[ -f "$LOG_LOCAL" ] && cat "$LOG_LOCAL"

exit "$CODE"
