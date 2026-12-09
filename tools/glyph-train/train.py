"""허풍선 글자 판별기 학습.

  python train.py --real .work/glyph-real --out .work/glyph-model [--use-real 0|1] [--holdout id,id|fold:k/n]

- 합성 창은 학습 중에 계속 새로 만든다(워커 여러 개).
- --use-real 1 이면 학습 판(holdout 밖)의 실제 프레임 창도 섞는다.
- 평가는 실제 판 단위: 판의 모든 프레임에서 칸마다 확률을 더해(EMPTY 제외) 1등 글자를 답으로 본다.
- 가장 좋은 평가 점수의 모델을 ONNX(glyph.onnx)와 classes.txt로 저장한다.
  입력: [N,3,96,64] BGR, (x/255-0.5)/0.5. 출력: [N,클래스] 로짓.
"""
from __future__ import annotations

import argparse
import random
import time
from collections import defaultdict
from pathlib import Path

import cv2
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F
import torchvision

import glyphs as G


def to_tensor(batch_bgr: np.ndarray) -> torch.Tensor:
    x = torch.from_numpy(batch_bgr).permute(0, 3, 1, 2).float()
    return (x / 255.0 - 0.5) / 0.5


class SynthStream(torch.utils.data.IterableDataset):
    def __init__(self, classes, background, real_windows, real_ratio, seed):
        self.classes = classes
        self.background = background
        self.real = real_windows
        self.real_ratio = real_ratio
        self.seed = seed

    def __iter__(self):
        info = torch.utils.data.get_worker_info()
        wid = info.id if info else 0
        rng = random.Random(self.seed * 1000 + wid + int(time.time()))
        nrng = np.random.default_rng(rng.randrange(1 << 30))
        cache = G.GlyphCache(self.classes)
        while True:
            if self.real and rng.random() < self.real_ratio:
                strip, label_chars = rng.choice(self.real)
                strip = augment_real(strip, rng)
                slot = rng.randrange(6)
                cls = self.classes.index(label_chars[slot]) if label_chars[slot] in self.classes else 0
                yield G.window(jitter_strip(strip, rng), slot), cls
                continue
            strip, labels = G.synth_strip(cache, self.classes, self.background, rng, nrng)
            for slot in range(6):
                yield G.window(jitter_strip(strip, rng), slot), labels[slot]


def jitter_strip(strip, rng):
    dx = rng.randint(-4, 4)
    if dx == 0:
        return strip
    m = np.float32([[1, 0, dx], [0, 1, 0]])
    return cv2.warpAffine(strip, m, (strip.shape[1], strip.shape[0]), borderMode=cv2.BORDER_REPLICATE)


def augment_real(strip, rng):
    out = strip.astype(np.float32) * rng.uniform(0.85, 1.15) + rng.uniform(-15, 15)
    out = out.clip(0, 255).astype(np.uint8)
    if rng.random() < 0.3:
        ok, enc = cv2.imencode(".jpg", out, [cv2.IMWRITE_JPEG_QUALITY, rng.randint(60, 95)])
        if ok:
            out = cv2.imdecode(enc, cv2.IMREAD_COLOR)
    return out


def make_model(n_classes: int) -> nn.Module:
    m = torchvision.models.resnet34(weights=None, num_classes=n_classes)
    m.conv1 = nn.Conv2d(3, 64, 3, 1, 1, bias=False)  # 작은 입력이라 첫 단계 축소를 줄인다
    return m


@torch.no_grad()
def evaluate(model, puzzles, classes, device):
    """puzzles: {id: (truth, [strip...])} → (맞은 글자, 전체 글자, 맞은 판, 판수, 줄별 결과)."""
    model.eval()
    chars = exact = 0
    lines = []
    for pid, (truth, strips) in sorted(puzzles.items()):
        score = np.zeros((6, len(classes)), np.float64)
        for i in range(0, len(strips), 64):
            chunk = strips[i:i + 64]
            wins = np.stack([G.window(s, slot) for s in chunk for slot in range(6)])
            with torch.autocast(device_type="cuda", dtype=torch.float16, enabled=device.type == "cuda"):
                logits = model(to_tensor(wins).to(device))
            probs = F.softmax(logits.float(), dim=1).cpu().numpy().reshape(len(chunk), 6, -1)
            score += probs.sum(axis=0)
        score[:, 0] = 0  # EMPTY 제외
        read = "".join(classes[int(k)] for k in score.argmax(axis=1))
        hits = sum(a == b for a, b in zip(read, truth))
        top = np.sort(score, axis=1)
        margin = max(float(top[s, -2] / max(top[s, -1], 1e-9)) for s in range(6))  # 가장 애매한 칸
        chars += hits
        exact += hits == 6
        lines.append(f"{pid} | 정답 {truth} | 판독 {read} {hits}/6 | 최대 2등비 {margin:.2f}")
    model.train()
    return chars, len(puzzles) * 6, exact, len(puzzles), lines


def export_onnx(model, classes, out: Path, device):
    model.eval()
    dummy = torch.zeros(1, 3, G.IN_H, G.IN_W, device=device)
    torch.onnx.export(model.float(), dummy, str(out / "glyph.onnx"), input_names=["input"], output_names=["logits"],
                      dynamic_axes={"input": {0: "n"}, "logits": {0: "n"}}, opset_version=17, dynamo=False)
    (out / "classes.txt").write_text("\n".join(classes), encoding="utf-8")
    model.train()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--real", default=".work/glyph-real")
    ap.add_argument("--out", default=".work/glyph-model")
    ap.add_argument("--epochs", type=int, default=24)
    ap.add_argument("--steps", type=int, default=1500)
    ap.add_argument("--batch", type=int, default=384)
    ap.add_argument("--workers", type=int, default=10)
    ap.add_argument("--lr", type=float, default=2e-3)
    ap.add_argument("--use-real", type=int, default=0)
    ap.add_argument("--real-ratio", type=float, default=0.25)
    ap.add_argument("--holdout", default="")
    ap.add_argument("--seed", type=int, default=1)
    ap.add_argument("--init", default="")
    ap.add_argument("--duty", type=float, default=1.0, help="GPU를 쓰는 시간 비율(0~1). 낮추면 단계마다 쉬어 열·소음이 준다")
    args = ap.parse_args()

    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    real_rows = G.read_real(Path(args.real))
    truths = "".join(t for _, t, _ in real_rows)
    classes = G.build_classes(truths)
    background = G.median_background([s for _, _, s in real_rows])
    cv2.imwrite(str(out / "background.png"), background)

    by_puzzle: dict[str, tuple[str, list]] = {}
    for pid, truth, strip in real_rows:
        by_puzzle.setdefault(pid, (truth, []))[1].append(strip)
    ids = sorted(by_puzzle)
    if args.holdout.startswith("fold:"):
        k, n = map(int, args.holdout[5:].split("/"))
        held = {pid for i, pid in enumerate(ids) if i % n == k}
    elif args.holdout:
        held = set(args.holdout.split(","))
    else:
        held = set(ids)  # 실제 데이터를 안 쓰면 전부 평가용
    if not args.use_real:
        held = set(ids)
    eval_set = {pid: by_puzzle[pid] for pid in ids if pid in held}
    train_real = [(s, truth) for pid in ids if pid not in held for s in by_puzzle[pid][1] for truth in [by_puzzle[pid][0]]]
    print(f"클래스 {len(classes)} | 실제 판 {len(ids)} (평가 {len(eval_set)}, 학습 {len(ids) - len(eval_set)}) | 학습 실제 프레임 {len(train_real)}", flush=True)

    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = make_model(len(classes)).to(device).to(memory_format=torch.channels_last)
    if args.init:
        state = torch.load(args.init, map_location=device)
        model.load_state_dict(state)
    stream = SynthStream(classes, background, train_real if args.use_real else [], args.real_ratio, args.seed)
    loader = torch.utils.data.DataLoader(stream, batch_size=args.batch, num_workers=args.workers,
                                         persistent_workers=True, prefetch_factor=4)
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=0.05)
    total = args.epochs * args.steps
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=total, pct_start=0.1)
    scaler = torch.amp.GradScaler(enabled=device.type == "cuda")

    best = (-1, -1)
    step = 0
    started = time.time()
    it = iter(loader)
    for epoch in range(args.epochs):
        loss_sum = correct = seen = 0
        for _ in range(args.steps):
            step_started = time.time()
            xb, yb = next(it)
            x = to_tensor(xb.numpy()).to(device, non_blocking=True).to(memory_format=torch.channels_last)
            y = yb.to(device)
            with torch.autocast(device_type="cuda", dtype=torch.float16, enabled=device.type == "cuda"):
                logits = model(x)
                loss = F.cross_entropy(logits, y, label_smoothing=0.1)
            opt.zero_grad(set_to_none=True)
            scaler.scale(loss).backward()
            scaler.step(opt)
            scaler.update()
            sched.step()
            step += 1
            loss_sum += loss.item() * len(y)
            correct += (logits.argmax(1) == y).sum().item()  # .item()이 GPU 작업 끝을 기다린다
            seen += len(y)
            if args.duty < 1.0:
                busy = time.time() - step_started
                time.sleep(busy * (1.0 / max(args.duty, 0.05) - 1.0))
        c, ct, e, et, lines = evaluate(model, eval_set, classes, device)
        print(f"에포크 {epoch + 1}/{args.epochs} | 손실 {loss_sum / seen:.3f} | 합성정확도 {correct / seen:.3f} | "
              f"실제 글자 {c}/{ct} 판 {e}/{et} | {time.time() - started:.0f}초", flush=True)
        torch.save(model.state_dict(), out / "last.pt")  # 중간에 멈춰도 이어서 학습할 수 있게
        torch.save(model.state_dict(), out / f"ep{epoch + 1}.pt")  # 에포크별 가중치(나중에 평균 내기용)
        if (e, c) >= best:
            best = (e, c)
            torch.save(model.state_dict(), out / "best.pt")
            export_onnx(model, classes, out, device)
            (out / "eval.txt").write_text("\n".join(lines) + f"\n글자 {c}/{ct} 판 {e}/{et}\n", encoding="utf-8")
    torch.save(model.state_dict(), out / "last.pt")
    print(f"최고: 판 {best[0]} 글자 {best[1]}", flush=True)
    print((out / "eval.txt").read_text(encoding="utf-8"), flush=True)


if __name__ == "__main__":
    main()
