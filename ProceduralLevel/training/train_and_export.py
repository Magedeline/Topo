"""Trains the room generator on dataset.pt and exports celeste_room_gen.onnx.

    python train_and_export.py --data dataset.pt --epochs 15 --out celeste_room_gen.onnx

Model: a lightweight fully convolutional network. A stack of dilated residual 3x3
convolutions (dilations 1, 2, 4, 8, 16, 1, 2, 4) gives every output tile a receptive field
of about 77 tiles, enough to see all doorways of a one-screen room, while keeping the
resolution at H x W the whole way. Unlike a strided U-Net it has no down/up-sampling, so
any height and width works (23x40 screens, 46x80 two-screen rooms, odd sizes) and the
ONNX graph needs no shape arithmetic for its dynamic axes.

Input (B, 6, H, W): doorway mask, platform anchor mask, Gaussian noise, then three style
planes (one-hot indoor / outdoor / summit, filled across the room; all zero = no style).
Output (B, 4, H, W): logits for air, primary solid, secondary solid, hazard.

Loss = class-weighted cross-entropy
     + border penalty: real-edge cells must be solid, except doorway cells, which must be air
     + connectivity penalty: doorway throats (2 tiles inward) stay open, anchors stay solid
"""

from __future__ import annotations

import argparse
import math
import time

import torch
import torch.nn as nn
import torch.nn.functional as F

NUM_CLASSES = 4
NUM_STYLES = 3
STYLE_NAMES = ("indoor", "outdoor", "summit")
IN_CH = 3 + NUM_STYLES
AIR, SOLID_PRIMARY, SOLID_SECONDARY, HAZARD = 0, 1, 2, 3


class ResBlock(nn.Module):
    def __init__(self, ch: int, dilation: int):
        super().__init__()
        self.conv1 = nn.Conv2d(ch, ch, 3, padding=dilation, dilation=dilation, bias=False)
        self.bn1 = nn.BatchNorm2d(ch)
        self.conv2 = nn.Conv2d(ch, ch, 3, padding=1, bias=False)
        self.bn2 = nn.BatchNorm2d(ch)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        y = F.relu(self.bn1(self.conv1(x)))
        y = self.bn2(self.conv2(y))
        return F.relu(x + y)


class RoomGenFCN(nn.Module):
    DILATIONS = (1, 2, 4, 8, 16, 1, 2, 4)

    def __init__(self, in_ch: int = IN_CH, ch: int = 32, num_classes: int = NUM_CLASSES):
        super().__init__()
        self.stem = nn.Sequential(nn.Conv2d(in_ch, ch, 3, padding=1, bias=False), nn.BatchNorm2d(ch), nn.ReLU())
        self.blocks = nn.Sequential(*[ResBlock(ch, d) for d in self.DILATIONS])
        self.head = nn.Conv2d(ch, num_classes, 1)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.head(self.blocks(self.stem(x)))


# --------------------------------------------------------------------------------------
# Losses
# --------------------------------------------------------------------------------------

def border_penalty(probs: torch.Tensor, edge: torch.Tensor, doors: torch.Tensor) -> torch.Tensor:
    """Real room edges stay sealed: solid everywhere except the doorway openings, which are air."""
    solid = probs[:, SOLID_PRIMARY] + probs[:, SOLID_SECONDARY]
    wall = edge & ~doors
    wall_cost = (1.0 - solid)[wall]
    door_cost = (1.0 - probs[:, AIR])[doors]
    n = wall.sum() + doors.sum()
    if n == 0:
        return probs.new_zeros(())
    return (wall_cost.sum() + door_cost.sum()) / n


def connectivity_penalty(probs: torch.Tensor, doors: torch.Tensor, anchors: torch.Tensor,
                         edge: torch.Tensor) -> torch.Tensor:
    """Keeps paths into the room: the 2 tiles inside every doorway stay passable (not solid,
    not hazard) and the anchor platforms under side doors and spawns stay solid."""
    d = doors.float().unsqueeze(1)
    throat = (F.max_pool2d(d, kernel_size=5, stride=1, padding=2).squeeze(1) > 0) & ~edge
    blocked = 1.0 - probs[:, AIR]
    solid = probs[:, SOLID_PRIMARY] + probs[:, SOLID_SECONDARY]
    terms, n = [], 0
    if throat.any():
        terms.append(blocked[throat].sum())
        n += int(throat.sum())
    if anchors.any():
        terms.append((1.0 - solid)[anchors].sum())
        n += int(anchors.sum())
    if n == 0:
        return probs.new_zeros(())
    return torch.stack(terms).sum() / n


def class_weights(targets: torch.Tensor) -> torch.Tensor:
    counts = torch.bincount(targets.flatten(), minlength=NUM_CLASSES).float().clamp(min=1)
    w = (counts.sum() / counts).sqrt()
    return w / w.mean()


# --------------------------------------------------------------------------------------
# Training
# --------------------------------------------------------------------------------------

def with_style(x: torch.Tensor, style: torch.Tensor, drop: float = 0.0) -> torch.Tensor:
    """(B, 3, H, W) inputs + (B,) style ids -> (B, 6, H, W). Unknown (-1) or dropped styles are all zero."""
    b, _, h, w = x.shape
    s = style.long().clone()
    if drop > 0:
        s[torch.rand(b) < drop] = -1
    planes = torch.zeros(b, NUM_STYLES, h, w, dtype=x.dtype)
    known = s >= 0
    planes[known, s[known]] = 1.0
    return torch.cat([x, planes], dim=1)


def evaluate(model, inputs, targets, edge, style, weights, args):
    model.eval()
    tot = {"loss": 0.0, "acc": 0.0, "seal": 0.0, "n": 0}
    with torch.no_grad():
        for i in range(0, inputs.shape[0], args.batch):
            x, y, e = inputs[i:i + args.batch].clone(), targets[i:i + args.batch], edge[i:i + args.batch]
            logits = model(with_style(x, style[i:i + args.batch]))
            loss = F.cross_entropy(logits, y, weight=weights)
            pred = logits.argmax(1)
            doors = x[:, 0] > 0.5
            wall = e & ~doors
            is_solid = (pred == SOLID_PRIMARY) | (pred == SOLID_SECONDARY)
            seal = torch.cat([is_solid[wall], (pred == AIR)[doors]]).float().mean() if (wall.any() or doors.any()) else torch.tensor(1.0)
            b = x.shape[0]
            tot["loss"] += loss.item() * b
            tot["acc"] += (pred == y).float().mean().item() * b
            tot["seal"] += seal.item() * b
            tot["n"] += b
    model.train()
    n = max(tot["n"], 1)
    return {k: tot[k] / n for k in ("loss", "acc", "seal")}


def noise_sensitivity(model, inputs, style) -> float:
    """Share of tiles whose argmax changes when only the noise channel is re-drawn."""
    model.eval()
    with torch.no_grad():
        x = inputs[:256].clone()
        a = model(with_style(x, style[:256])).argmax(1)
        x[:, 2] = torch.randn_like(x[:, 2])
        b = model(with_style(x, style[:256])).argmax(1)
    model.train()
    return (a != b).float().mean().item()


def style_report(model, inputs, targets, style) -> None:
    """How the style input steers the output: solid share per style (real vs generated, on the same
    doorways), and how many tiles change when the same crops are asked for each style."""
    model.eval()
    with torch.no_grad():
        x = inputs[:1024].clone()
        preds = []
        for s in range(NUM_STYLES):
            preds.append(model(with_style(x, torch.full((x.shape[0],), s))).argmax(1))
        for s, name in enumerate(STYLE_NAMES):
            mine = style[:1024] == s
            real = ((targets[:1024][mine] == SOLID_PRIMARY) | (targets[:1024][mine] == SOLID_SECONDARY)).float().mean().item() if mine.any() else float("nan")
            gen_all = ((preds[s] == SOLID_PRIMARY) | (preds[s] == SOLID_SECONDARY)).float().mean().item()
            print(f"  {name:8s} real solid {real:.3f} ({int(mine.sum())} crops) | generated solid, any doorways {gen_all:.3f}")
        for a in range(NUM_STYLES):
            for b in range(a + 1, NUM_STYLES):
                print(f"  {STYLE_NAMES[a]} vs {STYLE_NAMES[b]}: {(preds[a] != preds[b]).float().mean().item():.3f} of tiles differ")
    model.train()


def train(args) -> RoomGenFCN:
    torch.manual_seed(args.seed)
    data = torch.load(args.data)
    inputs, targets, edge = data["inputs"].float(), data["targets"].long(), data["edge"].bool()
    style = data["style"].long() if "style" in data else torch.full((inputs.shape[0],), -1)
    n = inputs.shape[0]
    perm = torch.randperm(n)
    n_val = max(1, int(n * args.val_frac))
    val_idx, train_idx = perm[:n_val], perm[n_val:]
    tr = (inputs[train_idx], targets[train_idx], edge[train_idx], style[train_idx])
    va = (inputs[val_idx], targets[val_idx], edge[val_idx], style[val_idx])
    weights = class_weights(tr[1])
    print(f"train {len(train_idx)}, val {n_val}, class weights {[round(w, 2) for w in weights.tolist()]}")

    model = RoomGenFCN(ch=args.channels)
    print(f"parameters: {sum(p.numel() for p in model.parameters()):,}")
    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    steps = args.epochs * math.ceil(len(train_idx) / args.batch)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, max_lr=args.lr, total_steps=max(steps, 1))

    for epoch in range(args.epochs):
        t0 = time.time()
        order = torch.randperm(len(train_idx))
        run = {"ce": 0.0, "border": 0.0, "conn": 0.0, "n": 0}
        for i in range(0, len(order), args.batch):
            idx = order[i:i + args.batch]
            x, y, e = tr[0][idx].clone(), tr[1][idx], tr[2][idx]
            x[:, 2] = torch.randn_like(x[:, 2])  # a fresh noise draw every time a sample is seen
            doors, anchors = x[:, 0] > 0.5, x[:, 1] > 0.5

            logits = model(with_style(x, tr[3][idx], args.style_drop))
            probs = logits.softmax(1)
            ce = F.cross_entropy(logits, y, weight=weights)
            bp = border_penalty(probs, e, doors)
            cp = connectivity_penalty(probs, doors, anchors, e)
            loss = ce + args.border_weight * bp + args.conn_weight * cp

            opt.zero_grad(set_to_none=True)
            loss.backward()
            opt.step()
            sched.step()
            b = x.shape[0]
            run["ce"] += ce.item() * b
            run["border"] += bp.item() * b
            run["conn"] += cp.item() * b
            run["n"] += b

        m = evaluate(model, *va, weights, args)
        k = run["n"]
        print(f"epoch {epoch + 1:3d}/{args.epochs}  ce {run['ce'] / k:.4f}  border {run['border'] / k:.4f}  "
              f"conn {run['conn'] / k:.4f} | val ce {m['loss']:.4f} acc {m['acc']:.3f} seal {m['seal']:.3f} "
              f"| {time.time() - t0:.0f}s")

    print(f"noise sensitivity (tiles changed by a new noise draw): {noise_sensitivity(model, va[0], va[3]):.4f}")
    print("style effect on validation crops:")
    style_report(model, va[0], va[1], va[3])
    if args.checkpoint:
        torch.save({"state_dict": model.state_dict(), "channels": args.channels, "styles": list(STYLE_NAMES)}, args.checkpoint)
    return model


# --------------------------------------------------------------------------------------
# ONNX export
# --------------------------------------------------------------------------------------

def export_onnx(model: nn.Module, path: str, opset: int = 17) -> None:
    model.eval()
    dummy = torch.randn(1, IN_CH, 23, 40)
    axes = {"input": {0: "batch", 2: "height", 3: "width"},
            "logits": {0: "batch", 2: "height", 3: "width"}}
    torch.onnx.export(model, (dummy,), path, opset_version=opset, input_names=["input"],
                      output_names=["logits"], dynamic_axes=axes, dynamo=False,
                      do_constant_folding=True)
    print(f"exported {path} (opset {opset}, dynamic batch/height/width)")
    verify_onnx(model, path)


def verify_onnx(model: nn.Module, path: str) -> None:
    """Checks the graph and compares ONNX Runtime against PyTorch at several room sizes."""
    try:
        import onnx
        import onnxruntime as ort
    except ImportError:
        print("onnx / onnxruntime not installed: skipped export verification")
        return
    onnx.checker.check_model(onnx.load(path))
    sess = ort.InferenceSession(path, providers=["CPUExecutionProvider"])
    model.eval()
    for h, w in ((23, 40), (46, 80), (23, 120), (30, 52)):
        x = torch.randn(1, IN_CH, h, w)
        with torch.no_grad():
            ref = model(x).numpy()
        out = sess.run(["logits"], {"input": x.numpy()})[0]
        diff = float(abs(out - ref).max())
        assert out.shape == (1, NUM_CLASSES, h, w), out.shape
        assert diff < 1e-3, f"ONNX/PyTorch mismatch {diff} at {h}x{w}"
        print(f"  onnxruntime {h}x{w}: shape ok, max |diff| {diff:.2e}")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--data", default="dataset.pt")
    ap.add_argument("--out", default="celeste_room_gen.onnx")
    ap.add_argument("--checkpoint", default="celeste_room_gen.pt")
    ap.add_argument("--epochs", type=int, default=15)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--lr", type=float, default=3e-3)
    ap.add_argument("--channels", type=int, default=32)
    ap.add_argument("--border-weight", type=float, default=0.5)
    ap.add_argument("--conn-weight", type=float, default=0.2)
    ap.add_argument("--val-frac", type=float, default=0.05)
    ap.add_argument("--style-drop", type=float, default=0.15, help="share of samples trained without their style")
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--threads", type=int, default=0, help="torch CPU threads (0 = default)")
    args = ap.parse_args()
    if args.threads:
        torch.set_num_threads(args.threads)

    model = train(args)
    export_onnx(model, args.out)


if __name__ == "__main__":
    main()
