"""Renders before/after pictures of regenerated maps for the regeneration viewer.
usage: python regen_render.py <run dir> <original maps dir> <regenerated maps dir> <map stem>...
Writes <run dir>/view/<stem>/{before,after}/<room>.png and overview.png, and view/data.js."""
import json, os, subprocess, sys, shutil
run, orig, regen, stems = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4:]
topo = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "bin", "Debug", "net8.0-windows", "Topo.exe")
events = [json.loads(l) for l in open(os.path.join(run, "events.jsonl"), encoding="utf-8") if l.strip()]
data = {}
for stem in stems:
    rooms = [e for e in events if e["type"] == "room" and e["map"] == stem]
    scores = next((e["rooms"] for e in events if e["type"] == "scores" and e["map"] == stem), [])
    data[stem] = {"rooms": rooms, "scores": {s["room"]: s for s in scores}}
    steps = [{"tool": "view_map", "args": {"target": "map", "max_size": 2400, "labels": True}}]
    steps += [{"tool": "view_map", "args": {"target": "room", "room": r["room"], "max_size": 1400, "triggers": False}} for r in rooms]
    tmp = os.path.join(run, "view", "_steps.json")
    os.makedirs(os.path.dirname(tmp), exist_ok=True)
    json.dump(steps, open(tmp, "w"))
    for side, folder in (("before", orig), ("after", regen)):
        out = os.path.join(run, "view", stem, side)
        shutil.rmtree(out, ignore_errors=True)
        raw = out + "_raw"
        shutil.rmtree(raw, ignore_errors=True)
        p = subprocess.run([topo, "--script", os.path.join(folder, stem + ".bin"), tmp, "--no-save", "--out", raw], capture_output=True, text=True)
        os.makedirs(out, exist_ok=True)
        for f in sorted(os.listdir(raw)):
            n = int(f.split("_")[0])
            name = "overview" if n == 1 else rooms[n - 2]["room"]
            os.replace(os.path.join(raw, f), os.path.join(out, name + os.path.splitext(f)[1]))
        shutil.rmtree(raw, ignore_errors=True)
        got = len(os.listdir(out))
        print(f"{stem} {side}: {got} images" + ("" if p.returncode == 0 else f" (exit {p.returncode}: {p.stdout[-300:]})"))
open(os.path.join(run, "view", "data.js"), "w", encoding="utf-8").write("const DATA = " + json.dumps(data) + ";")
