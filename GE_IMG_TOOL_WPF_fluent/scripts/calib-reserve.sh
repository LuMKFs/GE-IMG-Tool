#!/usr/bin/env bash
# 立绘参数标定：预留比例（reserve-ratio）对结果的影响。
#
# 为什么要标这一档：预留比例决定"大图元铺结构"与"小图元补细节"的预算怎么分。
# 立绘这类"大片平色头发 + 一小块高细节脸"的图，直觉上应该多留一些给精度阶段，
# 但这是要量的，不是拍的（方案 原则 E：数值只用来导航，判据是看图）。
#
# 每个配置都从零重跑，保证可比。
set -u

cd "$(dirname "$0")/.." || exit 1

# Windows 上常常只有 py 启动器而没有 python
# 先试 py -3：Windows 上 `python` 有时只是应用商店的占位程序，会假装存在但不是解释器
if command -v py >/dev/null 2>&1 && py -3 -c "" >/dev/null 2>&1; then PY="py -3"
elif command -v python >/dev/null 2>&1 && python -c "" >/dev/null 2>&1; then PY=python
else echo "找不到 python，无法汇总结果"; exit 2
fi
EXE="$PWD/bin/Debug/net10.0-windows/win-x64/GE_IMG_Tool.exe"
SD="$PWD/sessions/_demo"
OUT="E:/项目/Gia逆向/Gia逆向/分析/拟合标定/立绘/预留比例"
SHAPES="${SHAPES:-800}"
mkdir -p "$OUT"

run_one() {
    local ratio="$1"
    local tag="r${ratio}"
    echo "──────── 预留比例 ${ratio}%（${SHAPES} 图元）────────"

    "$EXE" fit clear --yes --session-dir "$SD" --json >/dev/null 2>&1
    "$EXE" advanced set reserve-ratio "$ratio" --session-dir "$SD" --json >/dev/null 2>&1
    "$EXE" fit shapes "$SHAPES" --session-dir "$SD" --json >/dev/null 2>&1
    "$EXE" ai.begin --session-dir "$SD" --note "立绘标定：预留比例 ${ratio}%（${SHAPES} 图元）" --json >/dev/null 2>&1

    local t0 t1
    t0=$(date +%s)
    "$EXE" fit start --until full --ack-high-res --session-dir "$SD" --json >/dev/null 2>&1
    t1=$(date +%s)

    "$EXE" fit status --session-dir "$SD" --json > "$OUT/$tag.status.json" 2>&1
    "$EXE" region report --session-dir "$SD" --json > "$OUT/$tag.regions.json" 2>&1
    "$EXE" inspect --out "$OUT/$tag" --session-dir "$SD" --json >/dev/null 2>&1
    "$EXE" inspect --region face --zoom 300% --out "$OUT/$tag-人脸" --session-dir "$SD" --json >/dev/null 2>&1

    $PY - "$OUT" "$tag" "$ratio" "$((t1 - t0))" <<'PY'
import json, sys
out, tag, ratio, secs = sys.argv[1:5]
st = json.load(open(f"{out}/{tag}.status.json", encoding="utf-8"))["data"]
try:
    face = [r for r in json.load(open(f"{out}/{tag}.regions.json", encoding="utf-8"))["data"]["regions"]
            if r.get("name") == "face"]
    face_diff = face[0].get("pixel_diff") if face else None
    face_shapes = face[0].get("shapes") if face else None
except Exception:
    face_diff = face_shapes = None
print(f"  预留 {ratio}%: rmse {st['rmse']}  改善 {st['improve_percent']}%  "
      f"图元 {st['shape_count']}  用时 {secs}s（命令台自报 {st['elapsed_ms']}ms）")
print(f"  人脸区: pixel_diff {face_diff}  图元 {face_shapes}")
PY
}

# 注意别加引号：加了引号整个 "20 35 50" 会当成一个配置名（第一版就踩了这个）
for r in ${RATIOS:-20 35 50}; do
    run_one "$r"
done

"$EXE" ai.end --session-dir "$SD" --json >/dev/null 2>&1
echo "──────── 完成，产物在 $OUT ────────"
