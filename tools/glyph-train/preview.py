"""합성 글자와 실제 글자를 나란히 붙인 그림을 만든다: python preview.py .work/glyph-real out.png"""
import random
import sys
from pathlib import Path

import cv2
import numpy as np

import glyphs as G

real = G.read_real(Path(sys.argv[1]))
classes = G.build_classes("".join(t for _, t, _ in real))
bg = G.median_background([s for _, _, s in real])
cache = G.GlyphCache(classes)
rng = random.Random(3)
nrng = np.random.default_rng(3)
rows = []
picks = random.Random(5).sample(real, 6)
for (_, _, strip) in picks:
    rows.append(strip)
rows.append(np.full((6, G.STRIP_W, 3), 255, np.uint8))
for _ in range(6):
    s, _ = G.synth_strip(cache, classes, bg, rng, nrng)
    rows.append(s)
rows.append(np.full((6, G.STRIP_W, 3), 255, np.uint8))
rows.append(bg)
img = np.vstack(rows)
ok, enc = cv2.imencode(".png", img)
enc.tofile(sys.argv[2])
print("saved", sys.argv[2])
