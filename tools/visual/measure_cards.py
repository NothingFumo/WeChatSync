#!/usr/bin/env python3
"""从原图/渲染截图中测量卡片包围盒与主色。

用法:
    python tools/visual/measure_cards.py captures/pc/native-cards-pc-1.png
    python tools/visual/measure_cards.py shot.png --color EEEEF0 --color FA9D3B
"""
from __future__ import annotations

import argparse
from collections import Counter
from pathlib import Path


def parse_hex(text: str) -> tuple[int, int, int]:
    value = text.strip().lstrip("#")
    if len(value) != 6:
        raise argparse.ArgumentTypeError(f"颜色必须是 RRGGBB: {text}")
    return tuple(int(value[i : i + 2], 16) for i in (0, 2, 4))  # type: ignore[return-value]


def main() -> int:
    parser = argparse.ArgumentParser(description="测量截图中的卡片底色、包围盒与主色")
    parser.add_argument("image", type=Path)
    parser.add_argument("--color", action="append", type=parse_hex, default=[], help="目标颜色 RRGGBB，可重复")
    parser.add_argument("--top", type=int, default=10, help="输出的主色数量")
    args = parser.parse_args()

    try:
        from PIL import Image
    except ImportError:
        print("需要 Pillow: python -m pip install pillow")
        return 2

    im = Image.open(args.image).convert("RGB")
    width, height = im.size
    pixels = im.load()
    counts = Counter(im.get_flattened_data() if hasattr(im, "get_flattened_data") else list(im.getdata()))
    print(f"file: {args.image}  size: {width}x{height}")
    print("top colors:" if args.top > 0 else "")
    for color, count in counts.most_common(args.top):
        print(f"  #{color[0]:02X}{color[1]:02X}{color[2]:02X}  {count}")

    for target in args.color:
        xs: list[int] = []
        ys: list[int] = []
        for y in range(height):
            for x in range(width):
                if pixels[x, y] == target:
                    xs.append(x)
                    ys.append(y)
        if not xs:
            print(f"#{target[0]:02X}{target[1]:02X}{target[2]:02X}: no pixels")
            continue
        print(
            f"#{target[0]:02X}{target[1]:02X}{target[2]:02X}: bbox=({min(xs)},{min(ys)})-({max(xs)},{max(ys)}) "
            f"wh=({max(xs) - min(xs) + 1},{max(ys) - min(ys) + 1}) count={len(xs)}"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
