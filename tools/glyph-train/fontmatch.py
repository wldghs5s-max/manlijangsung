"""실제 허풍선 글자와 가장 닮은 글꼴 찾기: python fontmatch.py .work/glyph-real

판마다 글자가 가장 진한 프레임들에서 칸별 잉크(어두운 획, 작은 점 제거)를 뽑고,
정답 글자를 글꼴별로 그려 크기·가로세로비를 맞춘 뒤 겹침 정도(IoU)를 잰다. 글꼴별 평균이 높을수록 닮았다.
"""
import sys
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

import glyphs as G

FONT_DIR = G.FONT_DIR
CANDIDATES = [
    ("맑은고딕 Bold", FONT_DIR / "malgunbd.ttf", 0, None),
    ("맑은고딕", FONT_DIR / "malgun.ttf", 0, None),
    ("굴림", FONT_DIR / "gulim.ttc", 0, None),
    ("돋움", FONT_DIR / "gulim.ttc", 2, None),
    ("함초롬돋움 B", FONT_DIR / "HANDotumB.ttf", 0, None),
    ("한산뜻돋움 Bold", FONT_DIR / "HanSantteutDotum-Bold.ttf", 0, None),
    ("본고딕(Noto) Bold", FONT_DIR / "NotoSansKR-VF.ttf", 0, b"Bold"),
    ("본고딕(Noto) Black", FONT_DIR / "NotoSansKR-VF.ttf", 0, b"Black"),
    ("본고딕(Noto) Medium", FONT_DIR / "NotoSansKR-VF.ttf", 0, b"Medium"),
]
for extra in sys.argv[2:]:
    CANDIDATES.append((Path(extra).stem, Path(extra), 0, None))


def ink_mask(strip: np.ndarray) -> np.ndarray:
    gray = cv2.cvtColor(strip, cv2.COLOR_BGR2GRAY)
    m = (gray < 110).astype(np.uint8)
    m = cv2.morphologyEx(m, cv2.MORPH_OPEN, np.ones((2, 2), np.uint8))  # 1픽셀 점 제거
    return m


def glyph_mask(font, ch: str) -> np.ndarray:
    canvas = Image.new("L", (200, 200), 0)
    ImageDraw.Draw(canvas).text((40, 30), ch, fill=255, font=font)
    a = np.array(canvas) > 100
    ys, xs = np.nonzero(a)
    return a[ys.min(): ys.max() + 1, xs.min(): xs.max() + 1].astype(np.uint8)


def crop_box(m: np.ndarray):
    ys, xs = np.nonzero(m)
    if len(xs) < 40:
        return None
    return m[ys.min(): ys.max() + 1, xs.min(): xs.max() + 1]


def iou(a, b):
    b = cv2.resize(b, (a.shape[1], a.shape[0]), interpolation=cv2.INTER_NEAREST)
    inter = np.logical_and(a, b).sum()
    union = np.logical_or(a, b).sum()
    return inter / max(union, 1)


def main():
    real = G.read_real(Path(sys.argv[1]))
    by = {}
    for pid, truth, s in real:
        by.setdefault(pid, (truth, []))[1].append(s)
    fonts = []
    for name, path, index, var in CANDIDATES:
        if not path.exists():
            continue
        f = ImageFont.truetype(str(path), 120, index=index)
        if var:
            try:
                f.set_variation_by_name(var)
            except Exception:
                continue
        fonts.append((name, f))
    scores = {name: [] for name, _ in fonts}
    for pid, (truth, strips) in sorted(by.items()):
        # 잉크가 가장 많은(글자가 다 보이는) 프레임 몇 장의 다수결 마스크
        inks = sorted((ink_mask(s) for s in strips), key=lambda m: -int(m.sum()))[:8]
        vote = (np.mean(inks, axis=0) > 0.5).astype(np.uint8)
        for slot, ch in enumerate(truth):
            cx = int(G.slot_center_px(slot))
            win = vote[:, max(0, cx - 30): cx + 30]
            # 칸 가운데와 이어진 덩어리만 남긴다
            n, lab, stats, _ = cv2.connectedComponentsWithStats(win)
            keep = np.zeros_like(win)
            for k in range(1, n):
                x, y, w, h, area = stats[k]
                if area >= 15 and x < 50 and x + w > 10:
                    keep[lab == k] = 1
            box = crop_box(keep)
            if box is None or box.shape[0] < 20 or box.shape[1] < 15:
                continue
            for name, f in fonts:
                scores[name].append(iou(box, glyph_mask(f, ch)))
    for name, v in sorted(scores.items(), key=lambda kv: -np.mean(kv[1]) if kv[1] else 0):
        if v:
            print(f"{name:20s} 평균 IoU {np.mean(v):.3f} (칸 {len(v)})")


if __name__ == "__main__":
    main()
