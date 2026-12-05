"""Writes whole rooms as class-digit grids for the C# test harness (tests/Program.cs).

    python export_rooms.py <maps folder or .bin ...> --out rooms.txt
"""

import argparse
import io

from dataset import iter_map_files, read_map, rooms_from_map


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("paths", nargs="+")
    ap.add_argument("--out", default="rooms.txt")
    args = ap.parse_args()
    n = 0
    with open(args.out, "w", encoding="utf-8") as f:
        for label, data in iter_map_files(args.paths):
            for room in rooms_from_map(read_map(io.BytesIO(data)), set()):
                f.write(f"# {label}#{room.name}\n")
                for row in room.grid.tolist():
                    f.write("".join(str(c) for c in row) + "\n")
                n += 1
    print(f"wrote {n} rooms to {args.out}")


if __name__ == "__main__":
    main()
