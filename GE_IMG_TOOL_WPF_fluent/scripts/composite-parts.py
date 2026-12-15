#!/usr/bin/env python3
"""
把逐部件拟合的结果按图层顺序叠加成一张图，并与"源图同样顺序叠加"的结果并排对照。

为什么要有源图那一侧：单看图元叠加图，很难判断"少的那点细节是不是本来就该少"。
两张并排（左源图 / 右图元）才能一眼看出**哪些部件拟合得不够**。

图层顺序：**数字越小越靠顶**（这批零件的编号就是这么设计的——back-hair / back-cloth
编号大、在底层；眉毛眼睛编号小、在顶层）。所以绘制顺序是编号从大到小。

用每个部件数据集里的 preview.png（引擎按图元重绘、无源图底）。

**必须裁掉边缘补齐（edge padding）**：开启 edge-aware 时，引擎会在源图四周补一圈
（`ceil(最长边 × 0.03)`，411×600 的部件是 18px），preview.png 因此是 447×636，
内容整体偏移了 +18。早先这里直接把 447×636 缩放到 411×600，等于给图元层额外加了
一个 8% 的缩放和 ~17px 的平移——**源图与图元层错位**，剪影一圈露出图元层的浅色填充，
看起来像"白色描边"，而它并不是拟合结果的一部分（实测 IoU：裁掉 padding 0.94~0.98，
直接缩放只有 0.75~0.85）。padding 的权威来源是 manifest.json 的 `source.edge_padding`。

用法：
    py -3 scripts/composite-parts.py --parts "<拆分目录>" [--out 输出前缀]
"""
import argparse
import json
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont


def edge_padding(dataset: Path) -> int:
    """
    该部件的 preview.png 需要裁掉多少边。

    优先读 manifest 的 `preview.edge_padding`（fit-parts-batch.py 重绘 preview 时会写，
    重绘过的就是 0）；没有这个块就退回 `source.edge_padding`（引擎原始 preview 的补齐量）。
    """
    mf = dataset / "manifest.json"
    if not mf.exists():
        return 0
    try:
        m = json.loads(mf.read_text(encoding="utf-8"))
    except Exception:
        return 0
    if "preview" in m and "edge_padding" in m["preview"]:
        return int(m["preview"]["edge_padding"] or 0)
    try:
        return int(m["source"].get("edge_padding") or 0)
    except Exception:
        return 0


def font(size):
    for p in (r"C:\Windows\Fonts\msyh.ttc", r"C:\Windows\Fonts\msyhbd.ttc"):
        if Path(p).exists():
            try:
                return ImageFont.truetype(p, size)
            except Exception:
                pass
    return ImageFont.load_default()


def registration_error(a_src: "np.ndarray", a_fit: "np.ndarray") -> float:
    """
    配准误差（像素）：质心偏移与分位数包围盒偏移里较大的那个。

    只反映"两个图层是否落在同一位置"，不受覆盖完整度影响——这是它与 IoU 的分工。

    用 0.5%/99.5% 分位数包围盒而不是极值包围盒：边缘上一两个离群图元（图元会略微越出
    剪影）会把极值包围盒撑开好几像素，把配准正常误报成错位（实测 face 的 IoU 0.984、
    极值包围盒却差 6px）。分位数对少数离群点不敏感，但对**整体缩放/平移**照样敏感，
    正是要抓的那类错误。
    """
    def stats(a):
        ys, xs = np.where(a)
        if len(xs) == 0:
            return None
        qx = np.quantile(xs, [0.005, 0.995])
        qy = np.quantile(ys, [0.005, 0.995])
        return (xs.mean(), ys.mean(), qx[0], qy[0], qx[1], qy[1])

    s1, s2 = stats(a_src), stats(a_fit)
    if s1 is None or s2 is None:
        return 0.0
    return float(max(abs(s1[i] - s2[i]) for i in range(6)))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--parts", required=True)
    ap.add_argument("--datasets", default=None,
                    help="数据集所在目录（每个部件一个子目录）；默认与 --parts 相同。"
                         "用于把某轮拟合的输出放在独立目录时不覆盖原结果")
    ap.add_argument("--out", default=None, help="输出前缀（默认放在零件目录下）")
    args = ap.parse_args()

    parts_dir = Path(args.parts)
    ds_dir = Path(args.datasets) if args.datasets else parts_dir
    files = sorted(parts_dir.glob("part_*.png"))
    if not files:
        print("没找到零件")
        return 2

    # 按编号从大到小画（大编号先画 → 在底层）
    order = list(reversed(files))
    size = None
    src_canvas = None
    fit_canvas = None
    missing = []
    misaligned = []
    checks = []

    for f in order:
        src = Image.open(f).convert("RGBA")
        if size is None:
            size = src.size
            src_canvas = Image.new("RGBA", size, (0, 0, 0, 0))
            fit_canvas = Image.new("RGBA", size, (0, 0, 0, 0))
        dataset = ds_dir / f.stem
        src_canvas.alpha_composite(src)
        preview = dataset / "preview.png"
        if preview.exists():
            fit = Image.open(preview).convert("RGBA")
            # 裁掉引擎补的那圈边，让图元层回到与源图同一个 411×600 画布
            pad = edge_padding(dataset)
            if pad > 0:
                fit = fit.crop((pad, pad, fit.width - pad, fit.height - pad))
            if fit.size != size:
                fit = fit.resize(size, Image.LANCZOS)
            fit_canvas.alpha_composite(fit)

            # 配准校验：质心与包围盒的偏移才是"错位"的直接指标。
            # 不用 IoU：细线部件（眼线、睫毛、眉毛）图元覆盖本就不满，IoU 天然低，
            # 那是拟合质量问题，会和配准错误混在一起（这里实测区分得很清楚）。
            a_src = np.asarray(src.getchannel("A")) > 127
            a_fit = np.asarray(fit.getchannel("A")) > 127
            reg = registration_error(a_src, a_fit)
            iou = float((a_src & a_fit).sum()) / max(1, int((a_src | a_fit).sum()))
            checks.append((f.stem, reg, iou))
            if reg > 3.0:
                misaligned.append((f.stem, round(reg, 1), pad))

    if missing:
        print(f"缺数据集的部件（这些位置会是空的）：{missing}")
    if checks:
        worst = sorted(checks, key=lambda t: -t[1])[:3]
        print("配准校验（质心/包围盒最大偏移，源图 vs 图元；>3px 视为错位）：")
        for name, reg, iou in worst:
            print(f"  {name}  偏移 {reg:.1f}px  剪影 IoU {iou:.3f}")
    if misaligned:
        print(f"!! 有 {len(misaligned)} 个部件配准可疑：{misaligned}")
    else:
        print("配准：全部部件在 3px 以内")

    out_prefix = Path(args.out) if args.out else parts_dir / "_拼合"
    fit_path = out_prefix.with_name(out_prefix.name + "_图元.png")
    cmp_path = out_prefix.with_name(out_prefix.name + "_对照.png")

    # 图元侧：铺一层深灰底，方便看透明边缘
    fit_on_bg = Image.new("RGB", size, (32, 32, 36))
    fit_on_bg.paste(fit_canvas, (0, 0), fit_canvas)
    fit_on_bg.save(fit_path)
    print(f"图元叠加图: {fit_path}  尺寸 {size[0]}x{size[1]}")

    # 对照：左源图（同样顺序叠加）/ 右图元
    src_on_bg = Image.new("RGB", size, (32, 32, 36))
    src_on_bg.paste(src_canvas, (0, 0), src_canvas)

    gap, label_h = 16, 30
    canvas = Image.new("RGB", (size[0] * 2 + gap, size[1] + label_h), (24, 24, 28))
    canvas.paste(src_on_bg, (0, label_h))
    canvas.paste(fit_on_bg, (size[0] + gap, label_h))
    d = ImageDraw.Draw(canvas)
    f = font(18)
    d.text((4, 4), f"源图叠加（{len(files)} 个部件，编号小的在上）", fill=(235, 235, 240), font=f)
    d.text((size[0] + gap + 4, 4), "图元叠加（已裁掉边缘补齐，与左图同基准）", fill=(235, 235, 240), font=f)
    canvas.save(cmp_path)
    print(f"并排对照图: {cmp_path}")

    total = sum(1 for _ in parts_dir.glob("part_*/shapes.json"))
    print(f"参与叠加的数据集: {total} 个")
    return 0


if __name__ == "__main__":
    sys.exit(main())
