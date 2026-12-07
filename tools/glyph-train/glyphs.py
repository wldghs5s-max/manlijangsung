"""허풍선 글자 합성기와 실제 데이터 읽기.

글자 영역(382x92, BGR)에서 칸 가운데(SlotX)를 중심으로 폭 WIN_W 창을 잘라 한 글자를 맞힌다.
합성: 실제 기록의 중앙값 배경 위에 굵은 고딕 음절 여섯 개를 그린다. 글자마다 크기·가로세로비·기울기·
90도 눕힘·위아래 위치·색(남색/검정/올리브)이 다르고, 점으로 흩어진 획(나타나는 중)과 검은 점 잡음,
붉은 기가 도는 가짜 글자를 섞는다. 빈 칸(글자가 아직 안 보이는 프레임)은 EMPTY 클래스로 배운다.
"""
from __future__ import annotations

import csv
import math
import os
import random
import unicodedata
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

STRIP_W, STRIP_H = 382, 92
SLOT_X = [0.078, 0.205, 0.328, 0.455, 0.582, 0.735]
WIN_W = 64          # 원본 픽셀 기준 창 폭
IN_H, IN_W = 96, 64  # 모델 입력

FONT_DIR = Path(os.environ.get("WINDIR", r"C:\Windows")) / "Fonts"
# (파일, ttc 번호, 가변 글꼴 굵기 이름, 뽑힐 비중). fontmatch.py로 재 보니 실제 글자는 본고딕(Noto Sans KR)
# Black/Bold와 가장 닮았다(평균 IoU 0.44/0.42, 맑은고딕 Bold 0.40, 굴림 0.26). 그래서 본고딕을 주로 쓴다.
FONTS = [
    (FONT_DIR / "NotoSansKR-VF.ttf", 0, b"Black", 3.0),
    (FONT_DIR / "NotoSansKR-VF.ttf", 0, b"ExtraBold", 2.0),
    (FONT_DIR / "NotoSansKR-VF.ttf", 0, b"Bold", 2.0),
    (FONT_DIR / "malgunbd.ttf", 0, None, 1.0),
    (FONT_DIR / "HanSantteutDotum-Bold.ttf", 0, None, 0.7),
    (FONT_DIR / "HANDotumB.ttf", 0, None, 0.5),
    (FONT_DIR / "malgun.ttf", 0, None, 0.3),
    (FONT_DIR / "gulim.ttc", 0, None, 0.2),   # 굴림
    (FONT_DIR / "gulim.ttc", 2, None, 0.2),   # 돋움
]


def ks_syllables() -> list[str]:
    """KS X 1001 완성형 한글 2350자."""
    out = []
    for lead in range(0xB0, 0xC9):
        for trail in range(0xA1, 0xFF):
            try:
                ch = bytes([lead, trail]).decode("cp949")
            except UnicodeDecodeError:
                continue
            if "가" <= ch <= "힣":
                out.append(ch)
    return out


def build_classes(extra: str = "") -> list[str]:
    chars = ks_syllables()
    seen = set(chars)
    for ch in extra:
        if "가" <= ch <= "힣" and ch not in seen:
            chars.append(ch)
            seen.add(ch)
    return ["<EMPTY>"] + chars


def slot_center_px(slot: int) -> float:
    return SLOT_X[slot] * STRIP_W


def window(strip: np.ndarray, slot: int) -> np.ndarray:
    """글자 영역에서 칸 창을 잘라 모델 입력 크기(IN_H x IN_W, BGR)로 만든다. 밖으로 나가면 가장자리를 늘인다."""
    cx = int(round(slot_center_px(slot)))
    x0 = cx - WIN_W // 2
    pad = WIN_W
    padded = cv2.copyMakeBorder(strip, 0, 0, pad, pad, cv2.BORDER_REPLICATE)
    crop = padded[:, x0 + pad: x0 + pad + WIN_W]
    return cv2.resize(crop, (IN_W, IN_H), interpolation=cv2.INTER_AREA)


# ---------------------------------------------------------------- 실제 데이터

def read_real(root: Path) -> list[tuple[str, str, np.ndarray]]:
    """(판id, 정답, 글자영역 BGR) 목록."""
    rows = []
    with open(root / "labels.tsv", encoding="utf-8") as f:
        for row in csv.DictReader(f, delimiter="\t"):
            img = cv2.imdecode(np.fromfile(str(root / row["file"]), dtype=np.uint8), cv2.IMREAD_COLOR)
            if img is None or img.shape[:2] != (STRIP_H, STRIP_W):
                continue
            rows.append((row["puzzle"], unicodedata.normalize("NFC", row["truth"]), img))
    return rows


def median_background(strips: list[np.ndarray]) -> np.ndarray:
    """글자·점은 어두우므로 픽셀마다 밝은 쪽(85번째 백분위)을 배경으로 본다."""
    stack = np.stack(strips[:: max(1, len(strips) // 400)], axis=0)
    bg = np.percentile(stack, 85, axis=0).astype(np.uint8)
    return cv2.medianBlur(bg, 3)


# ---------------------------------------------------------------- 합성

class GlyphCache:
    def __init__(self, classes: list[str], size: int = 72):
        self.size = size
        self.fonts = []
        self.weights = []
        for path, index, variation, weight in FONTS:
            if path.exists():
                try:
                    font = ImageFont.truetype(str(path), size, index=index)
                    if variation:
                        font.set_variation_by_name(variation)
                    self.fonts.append(font)
                    self.weights.append(weight)
                except (OSError, ValueError):
                    pass
        if not self.fonts:
            raise RuntimeError("한글 글꼴을 찾지 못했습니다")
        self.cache: dict[tuple[int, str], np.ndarray] = {}

    def pick(self, rng: random.Random) -> int:
        return rng.choices(range(len(self.fonts)), weights=self.weights)[0]

    def mask(self, font_index: int, ch: str) -> np.ndarray:
        key = (font_index, ch)
        m = self.cache.get(key)
        if m is None:
            font = self.fonts[font_index]
            canvas = Image.new("L", (self.size * 2, self.size * 2), 0)
            ImageDraw.Draw(canvas).text((self.size // 2, self.size // 3), ch, fill=255, font=font)
            arr = np.array(canvas)
            ys, xs = np.nonzero(arr > 40)
            if len(xs) == 0:
                arr = np.zeros((self.size, self.size), np.uint8)
            else:
                arr = arr[ys.min(): ys.max() + 1, xs.min(): xs.max() + 1]
            m = arr
            self.cache[key] = m
        return m


INK_COLORS = [
    (80, 35, 35),    # 남색 (BGR)
    (95, 45, 45),
    (60, 30, 30),
    (35, 30, 30),    # 검정
    (20, 20, 20),
    (35, 65, 60),    # 올리브
    (45, 75, 70),
    (50, 62, 55),    # 어두운 회녹색(실제 화면에 흔함)
    (62, 75, 68),
    (40, 50, 45),
]
FAKE_COLORS = [
    (120, 130, 140),  # 흐린 회갈색 가짜 글자(BGR)
    (100, 115, 130),
    (90, 120, 150),
]


def transform_glyph(mask: np.ndarray, rng: random.Random) -> np.ndarray:
    h, w = mask.shape
    target_h = rng.uniform(34, 54)
    sx = target_h / max(h, 1) * rng.choice([rng.uniform(0.7, 1.4), rng.uniform(0.9, 1.25)])
    sy = target_h / max(h, 1)
    if rng.random() < 0.06:
        angle = rng.choice([90, -90]) + rng.uniform(-10, 10)
    else:
        angle = rng.gauss(0, 10)
    shear = rng.uniform(-0.25, 0.25) if rng.random() < 0.5 else 0.0
    a = math.radians(angle)
    m = np.array([[sx, shear * sy], [0, sy]], np.float64)
    r = np.array([[math.cos(a), -math.sin(a)], [math.sin(a), math.cos(a)]])
    m = r @ m
    corners = np.array([[0, 0], [w, 0], [0, h], [w, h]], np.float64) @ m.T
    mn = corners.min(axis=0)
    mx = corners.max(axis=0)
    out_w = int(math.ceil(mx[0] - mn[0])) + 2
    out_h = int(math.ceil(mx[1] - mn[1])) + 2
    affine = np.hstack([m, (-mn + 1).reshape(2, 1)])
    warped = cv2.warpAffine(mask, affine, (out_w, out_h), flags=cv2.INTER_LINEAR, borderValue=0)
    if rng.random() < 0.3:  # 본고딕 Black이 이미 굵어서 덜 부풀린다
        k = 2 if rng.random() < 0.75 else 3
        warped = cv2.dilate(warped, np.ones((k, k), np.uint8))
    return warped


def paste(canvas: np.ndarray, glyph: np.ndarray, cx: float, cy: float, color, alpha: float, keep: float, rng: np.random.Generator):
    gh, gw = glyph.shape
    x0 = int(round(cx - gw / 2))
    y0 = int(round(cy - gh / 2))
    x1, y1 = x0 + gw, y0 + gh
    cx0, cy0 = max(0, x0), max(0, y0)
    cx1, cy1 = min(canvas.shape[1], x1), min(canvas.shape[0], y1)
    if cx1 <= cx0 or cy1 <= cy0:
        return
    g = glyph[cy0 - y0: cy1 - y0, cx0 - x0: cx1 - x0].astype(np.float32) / 255.0
    if keep < 1.0:
        if rng.random() < 0.5:
            # 바둑판 점무늬로 흩어지며 나타나는(사라지는) 획
            yy, xx = np.indices(g.shape)
            period = int(rng.integers(2, 4))
            g = g * (((yy + xx) % period) == 0) * (rng.random(g.shape) < min(1.0, keep + 0.3))
        else:
            g = g * (rng.random(g.shape) < keep)
    g = g[..., None] * alpha
    region = canvas[cy0:cy1, cx0:cx1].astype(np.float32)
    col = np.array(color, np.float32)
    canvas[cy0:cy1, cx0:cx1] = (region * (1 - g) + col * g).clip(0, 255).astype(np.uint8)


def add_dots(img: np.ndarray, rng: np.random.Generator, density: float):
    """또렷한 검은 점(대부분 1픽셀, 가끔 2픽셀)."""
    h, w = img.shape[:2]
    n = int(h * w * density)
    ys = rng.integers(0, h, n)
    xs = rng.integers(0, w, n)
    shade = rng.integers(0, 45, n)
    for dy, dx in ((0, 0), (0, 1), (1, 0)):
        sel = rng.random(n) < (1.0 if (dy, dx) == (0, 0) else 0.15)
        yy = np.clip(ys[sel] + dy, 0, h - 1)
        xx = np.clip(xs[sel] + dx, 0, w - 1)
        s = shade[sel]
        img[yy, xx] = np.stack([s, s, s], axis=1).astype(np.uint8)


def add_dither_patches(img: np.ndarray, rng: random.Random, nrng: np.random.Generator):
    """글자 위·옆에 생기는 작은 바둑판 점무늬 덩어리."""
    for _ in range(rng.randint(1, 3)):
        w, h = rng.randint(8, 30), rng.randint(8, 30)
        x0, y0 = rng.randint(0, STRIP_W - w), rng.randint(5, STRIP_H - h - 5)
        yy, xx = np.indices((h, w))
        period = rng.choice([2, 2, 3])
        on = ((yy + xx) % period == 0) & (nrng.random((h, w)) < rng.uniform(0.5, 1.0))
        col = np.array(rng.choice(INK_COLORS + FAKE_COLORS), np.uint8)
        region = img[y0:y0 + h, x0:x0 + w]
        region[on] = col


def add_chat_band(img: np.ndarray, rng: random.Random, labels: list[int]) -> list[int]:
    """채팅창(파란 띠와 흰 글씨)이 글자 영역을 덮는 프레임. 많이 덮인 칸은 EMPTY."""
    y0 = rng.randint(-10, STRIP_H // 2)
    y1 = min(STRIP_H, y0 + rng.randint(STRIP_H // 2, STRIP_H + 10))
    y0 = max(0, y0)
    base = np.array([rng.randint(150, 190), rng.randint(95, 125), rng.randint(85, 115)], np.float32)  # BGR 파랑
    img[y0:y1] = (base + np.random.default_rng(rng.randrange(1 << 30)).normal(0, 8, (y1 - y0, STRIP_W, 3))).clip(0, 255).astype(np.uint8)
    for y in range(y0 + 3, y1 - 8, 18):
        x = rng.randint(-20, 10)
        while x < STRIP_W:
            w = rng.randint(6, 14)
            cv2.rectangle(img, (x, y), (x + w, y + rng.randint(8, 12)), (235, 235, 235), 1)
            x += w + rng.randint(3, 12)
    covered = (y1 - y0) / STRIP_H
    return [0] * 6 if covered > 0.55 else labels


def synth_strip(cache: GlyphCache, classes: list[str], background: np.ndarray, rng: random.Random,
                nrng: np.random.Generator) -> tuple[np.ndarray, list[int]]:
    bg = background.astype(np.float32)
    bg = bg * rng.uniform(0.9, 1.08) + rng.uniform(-10, 10)
    shift = rng.randint(-20, 20)
    bg = np.roll(bg, shift, axis=1)
    img = bg.clip(0, 255).astype(np.uint8)

    # 가짜 글자는 진짜보다 먼저(아래에) 흐리게 깐다.
    for _ in range(rng.choice([0, 0, 1, 1, 2])):
        slot = rng.randrange(6)
        cls = rng.randrange(1, len(classes))
        glyph = transform_glyph(cache.mask(cache.pick(rng), classes[cls]), rng)
        paste(img, glyph, slot_center_px(slot) + rng.gauss(0, 8), STRIP_H / 2 + rng.gauss(0, 10),
              rng.choice(FAKE_COLORS), rng.uniform(0.25, 0.6), rng.uniform(0.4, 1.0), nrng)

    labels = []
    font_index = cache.pick(rng)
    for slot in range(6):
        if rng.random() < 0.10:
            labels.append(0)
            continue
        cls = rng.randrange(1, len(classes))
        labels.append(cls)
        f = font_index if rng.random() < 0.85 else cache.pick(rng)
        glyph = transform_glyph(cache.mask(f, classes[cls]), rng)
        cx = slot_center_px(slot) + rng.gauss(0, 3)
        cy = STRIP_H / 2 + rng.gauss(0, 7)
        # 실제 화면처럼 같은 글자의 흐린 잔상(몇 픽셀 어긋난 복사본)을 먼저 깐다.
        if rng.random() < 0.45:
            for _ in range(rng.choice([1, 1, 2])):
                paste(img, glyph, cx + rng.choice([-1, 1]) * rng.uniform(2, 9), cy + rng.uniform(-7, 7),
                      rng.choice(FAKE_COLORS + INK_COLORS[5:]), rng.uniform(0.25, 0.55), rng.uniform(0.6, 1.0), nrng)
        keep = 1.0 if rng.random() < 0.8 else rng.uniform(0.3, 0.95)
        alpha = rng.uniform(0.9, 1.0) if rng.random() < 0.85 else rng.uniform(0.6, 0.9)
        paste(img, glyph, cx, cy, rng.choice(INK_COLORS), alpha, keep, nrng)

    if rng.random() < 0.3:
        add_dither_patches(img, rng, nrng)
    add_dots(img, nrng, rng.uniform(0.03, 0.10))
    if rng.random() < 0.4:
        # 게임이 낮은 해상도로 그린 뒤 키운 듯한 계단 모양
        f = rng.uniform(0.5, 0.8)
        small = cv2.resize(img, (int(STRIP_W * f), int(STRIP_H * f)), interpolation=cv2.INTER_AREA)
        img = cv2.resize(small, (STRIP_W, STRIP_H), interpolation=cv2.INTER_NEAREST)
    if rng.random() < 0.04:
        labels = add_chat_band(img, rng, labels)
    if rng.random() < 0.4:
        img = cv2.GaussianBlur(img, (3, 3), rng.uniform(0.3, 0.9))
    if rng.random() < 0.5:
        q = rng.randint(55, 95)
        ok, enc = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, q])
        if ok:
            img = cv2.imdecode(enc, cv2.IMREAD_COLOR)
    return img, labels
