"""Celeste .bin map parser and dataset builder for the procedural room generator.

Reads Celeste BinaryPacker map files (vanilla Content/Maps, mod folders and mod .zip
archives), turns every room into 40x23 tile crops and writes a training set:

    inputs  float32 (N, 3, 23, 40)  ch0 doorway mask, ch1 platform anchor mask, ch2 N(0,1) noise
    targets int64   (N, 23, 40)     0 air, 1 primary solid, 2 secondary solid, 3 hazard
    edge    bool    (N, 23, 40)     perimeter cells that lie on a real room edge (not a crop seam)
    style   int8    (N,)            0 indoor, 1 outdoor, 2 summit, -1 unknown (from the room's tilesets)

Usage:
    python dataset.py --celeste "C:/.../Celeste" --out dataset.pt
    python dataset.py path/to/maps_or_zips ... --out dataset.pt

Format notes (BinaryPacker, as written by Celeste's MapData / Lönn):
    string  "CELESTE MAP"           C# BinaryWriter string (7-bit varint length + UTF-8)
    string  package name
    int16   lookup count, then that many strings (the string lookup table)
    element: int16 name index, uint8 attr count, attrs, int16 child count, children
    attr:    int16 key index, uint8 type, value
             0 bool, 1 uint8, 2 int16, 3 int32, 4 float32, 5 int16 lookup index,
             6 string, 7 run-length encoded string (int16 byte length, then (count, char) byte pairs)

The lookup table itself is plain strings; the run-length encoding is used for large
attribute values, which is how room tile grids (`solids.innerText`) are stored.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import os
import struct
import sys
import zipfile
from dataclasses import dataclass, field
from typing import BinaryIO, Iterator

import torch

ROOM_W = 40  # tiles: 320 px / 8
ROOM_H = 23  # tiles: 180 px / 8, rounded up (vanilla rooms are 184 px tall)
TILE = 8

AIR, SOLID_PRIMARY, SOLID_SECONDARY, HAZARD = 0, 1, 2, 3
NUM_CLASSES = 4

# Tile characters. '0' is air, '1' and '3' are the two terrain classes the model learns.
# Every other non-air tileset character counts as primary solid terrain.
PRIMARY_CHARS = {"1"}
SECONDARY_CHARS = {"3"}
# Spikes and spinners are entities in Celeste, not tiles, so hazards come from entities
# (see HAZARD_ENTITY_*). In vanilla ForegroundTiles.xml 'k' is the Core tileset, so it is
# terrain by default; pass --hazard-chars k if your tileset really uses 'k' for hazards.
DEFAULT_HAZARD_CHARS = ""

ANCHOR_DEPTH = 3  # side-door floor anchors reach this many columns into the room

# Terrain styles the model is conditioned on, from the vanilla ForegroundTiles.xml tileset ids.
#   indoor:  Forsaken City (snow, girder, cement), Old Site (tower, stone), Celestial Resort (wood, pool,
#            rock), Mirror Temple, Core: enclosed rooms, walls and ceilings
#   outdoor: Prologue (dirt), Golden Ridge cliffside, Reflection (+ grass): ground and cliffs, open above
#   summit:  "open space": Summit and Farewell, open sky with floating platforms
STYLE_NAMES = ("indoor", "outdoor", "summit")
NUM_STYLES = len(STYLE_NAMES)
STYLE_CHARS = {
    0: set("3456789acdek"),
    1: set("1bfgGhl"),
    2: set("ijmn"),
}
CHAR_STYLE = {c: s for s, cs in STYLE_CHARS.items() for c in cs}
# Vanilla chapters have a fixed style, whatever tilesets single rooms borrow (Summit reuses the tilesets
# of every earlier chapter). Keyed by map file name without the side letter: 7-Summit, 7H-Summit, 7X-Summit.
# 0 = Prologue (0-Intro); the Epilogue has no fixed style and goes by its tilesets (dirt: outdoor).
CHAPTER_STYLE = {
    "0": 1, "1": 0, "2": 0, "3": 0, "4": 1, "5": 0, "6": 1, "7": 2, "9": 0, "LostLevels": 2,
}


def chapter_style(map_label: str) -> int:
    """Fixed style of a vanilla chapter from its map file (Content/Maps/<n>[HX]-Name.bin), else -1."""
    norm = map_label.replace("\\", "/")
    if "/Content/Maps/" not in norm:
        return -1
    stem = os.path.splitext(os.path.basename(norm))[0]
    if stem in CHAPTER_STYLE:
        return CHAPTER_STYLE[stem]
    key = stem.split("-", 1)[0].rstrip("HX")
    return CHAPTER_STYLE.get(key, -1)


def style_of(counts: dict, min_share: float = 0.5) -> int:
    """Style whose tileset characters make up most of the terrain, or -1 if unknown/mixed."""
    votes = [0] * NUM_STYLES
    total = 0
    for c, n in counts.items():
        total += n
        if c in CHAR_STYLE:
            votes[CHAR_STYLE[c]] += n
    if total == 0:
        return -1
    best = max(range(NUM_STYLES), key=lambda s: votes[s])
    return best if votes[best] >= min_share * total else -1


# --------------------------------------------------------------------------------------
# BinaryPacker reader
# --------------------------------------------------------------------------------------

@dataclass
class Element:
    name: str
    attrs: dict = field(default_factory=dict)
    children: list = field(default_factory=list)

    def child(self, name: str) -> "Element | None":
        for c in self.children:
            if c.name == name:
                return c
        return None

    def num(self, key: str, default: float = 0.0) -> float:
        v = self.attrs.get(key, default)
        if isinstance(v, bool):
            return float(v)
        if isinstance(v, (int, float)):
            return float(v)
        try:
            return float(v)
        except (TypeError, ValueError):
            return default


class BinReader:
    def __init__(self, stream: BinaryIO):
        self.s = stream

    def _read(self, n: int) -> bytes:
        b = self.s.read(n)
        if len(b) != n:
            raise EOFError("unexpected end of map file")
        return b

    def u8(self) -> int:
        return self._read(1)[0]

    def i16(self) -> int:
        return struct.unpack("<h", self._read(2))[0]

    def i32(self) -> int:
        return struct.unpack("<i", self._read(4))[0]

    def f32(self) -> float:
        return struct.unpack("<f", self._read(4))[0]

    def varint(self) -> int:
        """C# BinaryReader.Read7BitEncodedInt."""
        result, shift = 0, 0
        while True:
            b = self.u8()
            result |= (b & 0x7F) << shift
            if not b & 0x80:
                return result
            shift += 7
            if shift > 35:
                raise ValueError("bad 7-bit encoded length")

    def string(self) -> str:
        return self._read(self.varint()).decode("utf-8", errors="replace")


def rle_decode(data: bytes) -> str:
    """Decodes a BinaryPacker run-length string: (count, char) byte pairs."""
    out = []
    for i in range(0, len(data) - 1, 2):
        out.append(chr(data[i + 1]) * data[i])
    return "".join(out)


def read_map(stream: BinaryIO) -> Element:
    r = BinReader(stream)
    if r.string() != "CELESTE MAP":
        raise ValueError("not a Celeste map")
    r.string()  # package name
    lookup = [r.string() for _ in range(r.i16())]

    def value(t: int):
        if t == 0:
            return r.u8() != 0
        if t == 1:
            return r.u8()
        if t == 2:
            return r.i16()
        if t == 3:
            return r.i32()
        if t == 4:
            return r.f32()
        if t == 5:
            return lookup[r.i16()]
        if t == 6:
            return r.string()
        if t == 7:
            return rle_decode(r._read(r.i16() & 0xFFFF))
        raise ValueError(f"unknown attribute type {t}")

    def element() -> Element:
        e = Element(lookup[r.i16()])
        for _ in range(r.u8()):
            key = lookup[r.i16()]
            e.attrs[key] = value(r.u8())
        e.children = [element() for _ in range(r.i16())]
        return e

    return element()


# --------------------------------------------------------------------------------------
# Rooms -> class grids
# --------------------------------------------------------------------------------------

@dataclass
class Room:
    name: str
    grid: torch.Tensor          # (h, w) int64 classes
    spawns: list                # [(col, row)] of player feet, room-relative tiles
    entities: list = field(default_factory=list)  # [(x, y, w, h)] pixel boxes of other entities and their nodes
    chars: dict = field(default_factory=dict)     # tileset character -> tile count
    style: int = -1                               # STYLE_NAMES index, -1 unknown


def _entity_kind(name: str) -> str:
    base = name.rsplit("/", 1)[-1].lower()
    for prefix in ("triggerspikes", "spikes"):
        if base.startswith(prefix):
            rest = base[len(prefix):]
            for d in ("up", "down", "left", "right"):
                if rest.startswith(d):
                    return "spikes" + d
    if "spinner" in base or base in ("dustsprite", "dustbunny"):
        return "spinner"
    return ""


def room_from_level(level: Element, hazard_chars: set) -> Room | None:
    w = int(-(-int(level.num("width")) // TILE))
    h = int(-(-int(level.num("height")) // TILE))
    if w <= 0 or h <= 0:
        return None
    solids = level.child("solids")
    text = str(solids.attrs.get("innerText", "")) if solids is not None else ""
    grid = torch.zeros((h, w), dtype=torch.int64)
    chars = {}
    for y, line in enumerate(text.replace("\r", "").split("\n")[:h]):
        for x, ch in enumerate(line[:w]):
            if ch == "0" or ch == " ":
                continue
            chars[ch] = chars.get(ch, 0) + 1
            if ch in hazard_chars:
                grid[y, x] = HAZARD
            elif ch in SECONDARY_CHARS:
                grid[y, x] = SOLID_SECONDARY
            else:  # '1' and every other tileset character
                grid[y, x] = SOLID_PRIMARY

    spawns = []
    boxes = []
    entities = level.child("entities")
    for ent in entities.children if entities is not None else []:
        ex, ey = ent.num("x"), ent.num("y")
        ew, eh = max(ent.num("width"), TILE), max(ent.num("height"), TILE)
        if ent.name == "player":
            spawns.append((int(ex // TILE), int(ey // TILE)))
            continue
        boxes.append((ex, ey, ew, eh))
        for node in ent.children:
            if node.name == "node":
                boxes.append((node.num("x"), node.num("y"), ew, eh))
        kind = _entity_kind(ent.name)
        cells = []
        if kind == "spikesup":  # sits on a floor whose top is y; spikes fill the tile above
            row = int((ey - 1) // TILE)
            cells = [(c, row) for c in range(int(ex // TILE), int((ex + ew - 1) // TILE) + 1)]
        elif kind == "spikesdown":
            row = int(ey // TILE)
            cells = [(c, row) for c in range(int(ex // TILE), int((ex + ew - 1) // TILE) + 1)]
        elif kind == "spikesleft":  # attached to a wall whose left face is x
            col = int((ex - 1) // TILE)
            cells = [(col, r) for r in range(int(ey // TILE), int((ey + eh - 1) // TILE) + 1)]
        elif kind == "spikesright":
            col = int(ex // TILE)
            cells = [(col, r) for r in range(int(ey // TILE), int((ey + eh - 1) // TILE) + 1)]
        elif kind == "spinner":
            cells = [(int(ex // TILE), int(ey // TILE))]
        for c, r in cells:
            if 0 <= r < h and 0 <= c < w and grid[r, c] == AIR:
                grid[r, c] = HAZARD
    return Room(str(level.attrs.get("name", "")), grid, spawns, boxes, chars, style_of(chars))


def rooms_from_map(root: Element, hazard_chars: set, label: str = "") -> list:
    levels = root.child("levels")
    out = []
    for level in levels.children if levels is not None else []:
        if level.name != "level":
            continue
        room = room_from_level(level, hazard_chars)
        if room is not None:
            out.append(room)
    # Rooms without a clear style of their own take the map's.
    whole = {}
    for r in out:
        for c, n in r.chars.items():
            whole[c] = whole.get(c, 0) + n
    map_style = style_of(whole)
    fixed = chapter_style(label)
    for r in out:
        if fixed >= 0:
            r.style = fixed
        elif r.style < 0:
            r.style = map_style
    return out


# --------------------------------------------------------------------------------------
# Conditioning masks
# --------------------------------------------------------------------------------------

def _runs(values: torch.Tensor) -> list:
    """Contiguous [start, end) runs of True in a 1-D bool tensor."""
    runs, start = [], None
    for i, v in enumerate(values.tolist()):
        if v and start is None:
            start = i
        elif not v and start is not None:
            runs.append((start, i))
            start = None
    if start is not None:
        runs.append((start, len(values)))
    return runs


def edge_mask(h: int, w: int, top: bool, bottom: bool, left: bool, right: bool) -> torch.Tensor:
    m = torch.zeros((h, w), dtype=torch.bool)
    if top:
        m[0, :] = True
    if bottom:
        m[-1, :] = True
    if left:
        m[:, 0] = True
    if right:
        m[:, -1] = True
    return m


def doorway_mask(grid: torch.Tensor, edges: torch.Tensor) -> torch.Tensor:
    """Air cells on real room edges: the openings a player can pass through."""
    return edges & (grid == AIR)


def anchor_mask(grid: torch.Tensor, doors: torch.Tensor, spawns: list) -> torch.Tensor:
    """Solid platforms that support the player at side doors and spawn points.

    For each left/right doorway run, the tiles just below its lowest opening row and up to
    ANCHOR_DEPTH columns into the room; for each spawn, the tile under the player's feet.
    Only cells that are solid in `grid` are marked, so the mask describes real floors.
    """
    h, w = grid.shape
    solid = (grid == SOLID_PRIMARY) | (grid == SOLID_SECONDARY)
    m = torch.zeros((h, w), dtype=torch.bool)
    for col, cols in ((0, range(0, ANCHOR_DEPTH)), (w - 1, range(w - ANCHOR_DEPTH, w))):
        for _, end in _runs(doors[:, col]):
            row = end  # first row below the opening
            if row < h:
                for c in cols:
                    if solid[row, c]:
                        m[row, c] = True
    for col, row in spawns:
        if 0 <= row < h and 0 <= col < w and solid[row, col]:
            m[row, col] = True
    return m


def build_input_tensor(doors: torch.Tensor, anchors: torch.Tensor, generator=None) -> torch.Tensor:
    """(..., H, W) masks -> (..., 3, H, W) float input: doors, anchors, Gaussian noise."""
    noise = torch.randn(doors.shape, generator=generator)
    return torch.stack([doors.float(), anchors.float(), noise], dim=-3)


# --------------------------------------------------------------------------------------
# Crops
# --------------------------------------------------------------------------------------

def _origins(size: int, window: int) -> list:
    starts = list(range(0, size - window + 1, window))
    if starts[-1] != size - window:
        starts.append(size - window)
    return starts


def crops_from_room(room: Room) -> Iterator[tuple]:
    """Yields (grid, edges, spawns) for every 23x40 window that tiles the room."""
    h, w = room.grid.shape
    if h < ROOM_H or w < ROOM_W:
        return
    for y0 in _origins(h, ROOM_H):
        for x0 in _origins(w, ROOM_W):
            g = room.grid[y0:y0 + ROOM_H, x0:x0 + ROOM_W]
            e = edge_mask(ROOM_H, ROOM_W, y0 == 0, y0 + ROOM_H == h, x0 == 0, x0 + ROOM_W == w)
            sp = [(c - x0, r - y0) for c, r in room.spawns
                  if x0 <= c < x0 + ROOM_W and y0 <= r < y0 + ROOM_H]
            yield g.clone(), e, sp


# --------------------------------------------------------------------------------------
# Map discovery
# --------------------------------------------------------------------------------------

def iter_map_files(paths: list) -> Iterator[tuple]:
    """Yields (label, bytes) for every .bin found in folders, .bin files and mod .zips."""
    for p in paths:
        if os.path.isfile(p):
            if p.lower().endswith(".zip"):
                yield from _iter_zip(p)
            elif p.lower().endswith(".bin"):
                with open(p, "rb") as f:
                    yield p, f.read()
            continue
        for dirpath, _, files in os.walk(p):
            for name in files:
                full = os.path.join(dirpath, name)
                low = name.lower()
                if low.endswith(".zip"):
                    yield from _iter_zip(full)
                elif low.endswith(".bin") and _looks_like_map_path(full):
                    with open(full, "rb") as f:
                        yield full, f.read()


def _looks_like_map_path(path: str) -> bool:
    parts = [s.lower() for s in path.replace("\\", "/").split("/")]
    return "maps" in parts


def _iter_zip(path: str) -> Iterator[tuple]:
    try:
        with zipfile.ZipFile(path) as z:
            for info in z.infolist():
                n = info.filename.replace("\\", "/")
                if n.lower().endswith(".bin") and n.lower().startswith("maps/"):
                    yield f"{path}!{n}", z.read(info)
    except zipfile.BadZipFile:
        print(f"skip (bad zip): {path}", file=sys.stderr)


def default_sources(celeste_dir: str) -> list:
    out = []
    maps = os.path.join(celeste_dir, "Content", "Maps")
    if os.path.isdir(maps):
        out.append(maps)
    mods = os.path.join(celeste_dir, "Mods")
    if os.path.isdir(mods):
        out.append(mods)
    return out


# --------------------------------------------------------------------------------------
# Dataset assembly
# --------------------------------------------------------------------------------------

def build_dataset(sources: list, hazard_chars: set, min_solid: float, max_solid: float,
                  seed: int, max_crops: int | None, flip: bool = True) -> dict:
    gen = torch.Generator().manual_seed(seed)
    grids, edges, doors, anchors, meta, styles = [], [], [], [], [], []
    seen = set()
    n_maps = n_failed = 0
    for label, data in iter_map_files(sources):
        try:
            root = read_map(io.BytesIO(data))
        except Exception as ex:  # corrupt or non-map .bin
            n_failed += 1
            print(f"skip ({ex}): {label}", file=sys.stderr)
            continue
        n_maps += 1
        for room in rooms_from_map(root, hazard_chars, label):
            for g, e, sp in crops_from_room(room):
                solid_frac = ((g == SOLID_PRIMARY) | (g == SOLID_SECONDARY)).float().mean().item()
                if not (min_solid <= solid_frac <= max_solid):
                    continue  # empty filler or fully solid crops teach nothing
                key = hashlib.blake2b(g.numpy().tobytes() + e.numpy().tobytes(), digest_size=16).digest()
                if key in seen:
                    continue
                seen.add(key)
                d = doorway_mask(g, e)
                grids.append(g)
                edges.append(e)
                doors.append(d)
                anchors.append(anchor_mask(g, d, sp))
                meta.append(f"{label}#{room.name}")
                styles.append(room.style)
                if max_crops and len(grids) >= max_crops:
                    break
            if max_crops and len(grids) >= max_crops:
                break
        if max_crops and len(grids) >= max_crops:
            break

    if not grids:
        raise SystemExit("no usable rooms found")
    targets = torch.stack(grids)
    edge = torch.stack(edges)
    inputs = build_input_tensor(torch.stack(doors), torch.stack(anchors), gen)
    style = torch.tensor(styles, dtype=torch.int8)

    if flip:  # horizontal flip augmentation: mirror inputs, targets and edge masks
        inputs = torch.cat([inputs, torch.flip(inputs, dims=[-1])])
        targets = torch.cat([targets, torch.flip(targets, dims=[-1])])
        edge = torch.cat([edge, torch.flip(edge, dims=[-1])])
        style = torch.cat([style, style])
        meta = meta + [m + " (flipped)" for m in meta]
        inputs[:, 2] = torch.randn(inputs[:, 2].shape, generator=gen)  # fresh noise for the copies

    counts = torch.bincount(targets.flatten(), minlength=NUM_CLASSES)
    print(f"maps read: {n_maps}, failed: {n_failed}, crops: {targets.shape[0]} (with flips)")
    print("class share: " + ", ".join(
        f"{n}={c / counts.sum():.3f}" for n, c in zip(("air", "solid1", "solid2", "hazard"), counts.tolist())))
    sc = torch.bincount((style.long() + 1), minlength=NUM_STYLES + 1).tolist()
    print("styles: " + ", ".join(f"{n}={c}" for n, c in zip(("unknown",) + STYLE_NAMES, sc)))
    return {"inputs": inputs, "targets": targets, "edge": edge, "style": style, "meta": meta,
            "style_names": list(STYLE_NAMES), "room_h": ROOM_H, "room_w": ROOM_W}


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("paths", nargs="*", help=".bin files, .zip mods or folders to scan")
    ap.add_argument("--celeste", help="Celeste install folder: scans Content/Maps and Mods")
    ap.add_argument("--out", default="dataset.pt")
    ap.add_argument("--hazard-chars", default=DEFAULT_HAZARD_CHARS,
                    help="tile characters to treat as hazards (default: none; hazards come from spike/spinner entities)")
    ap.add_argument("--min-solid", type=float, default=0.05)
    ap.add_argument("--max-solid", type=float, default=0.90)
    ap.add_argument("--max-crops", type=int, default=0, help="stop after this many crops (0 = all)")
    ap.add_argument("--no-flip", action="store_true")
    ap.add_argument("--seed", type=int, default=0)
    args = ap.parse_args()

    sources = list(args.paths)
    if args.celeste:
        sources += default_sources(args.celeste)
    if not sources:
        ap.error("give map paths or --celeste")

    data = build_dataset(sources, set(args.hazard_chars), args.min_solid, args.max_solid,
                         args.seed, args.max_crops or None, flip=not args.no_flip)
    torch.save(data, args.out)
    print(f"saved {args.out}: inputs {tuple(data['inputs'].shape)}, targets {tuple(data['targets'].shape)}")


if __name__ == "__main__":
    main()
