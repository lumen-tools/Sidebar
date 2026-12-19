"""Writes presets.json: every preset WinGlass ships (category and name), in WinGlass's own order.
Run with the WinGlass source folder: python list-presets.py <winglass> <out.json>"""
import json, os, re, sys

root = os.path.join(sys.argv[1], "ShaderGlass", "Shaders")
text = open(os.path.join(root, "RetroArch.h"), encoding="utf-8", errors="replace").read()
includes = {os.path.basename(p.replace("\\", "/"))[:-2]: p.replace("\\", "/")
            for p in re.findall(r'#include "([^"]+PresetDef\.h)"', text)}
order = re.findall(r"new (\w+PresetDef)\(\)", text[text.index("PresetList"):])

presets = []
for cls in order:
    path = includes.get(cls)
    if not path:
        continue
    src = open(os.path.join(root, path), encoding="utf-8", errors="replace").read()
    name = re.search(r'Name = "([^"]+)"', src)
    cat = re.search(r'Category = "([^"]+)"', src)
    if name and cat:
        presets.append({"category": cat.group(1), "name": name.group(1)})

json.dump(presets, open(sys.argv[2], "w", encoding="utf-8"), indent=0)
print(len(presets), "presets")
