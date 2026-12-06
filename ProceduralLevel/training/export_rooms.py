"""Writes whole rooms for the C# test harness (tests/Program.cs).

    python export_rooms.py <maps folder or .bin ...> --out rooms.txt     class-digit grids
    python export_rooms.py <maps ...> --json --out rooms.json            grids + spawns + map names
"""

import argparse
import io
import json
import os

from dataset import iter_map_files, read_map, rooms_from_map


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--out", default="rooms.txt")
    ap.add_argument("--json", action="store_true", help="one JSON array with spawns (for --bench)")
    args = ap.parse_args()
    rooms = []
    for label, data in iter_map_files(args.paths):
        map_name = os.path.splitext(os.path.basename(label.split("!")[-1]))[0]
        for room in rooms_from_map(read_map(io.BytesIO(data)), set(), label):
            rooms.append({
                "map": map_name,
                "name": room.name,
                "grid": ["".join(str(c) for c in row) for row in room.grid.tolist()],
                "spawns": [[c, r] for c, r in room.spawns],
                "entities": [[float(v) for v in box] for box in room.entities],
                "style": room.style,
                "chars": room.chars,
            })
    with open(args.out, "w", encoding="utf-8") as f:
        if args.json:
            json.dump(rooms, f)
        else:
            for r in rooms:
                f.write(f"# {r['map']}#{r['name']}\n")
                f.write("\n".join(r["grid"]) + "\n")
    print(f"wrote {len(rooms)} rooms to {args.out}")


if __name__ == "__main__":
    main()
