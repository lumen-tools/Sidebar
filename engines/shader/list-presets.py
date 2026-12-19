"""Writes presets.json: every preset WinGlass ships (category and name, in WinGlass's own order), the shader
passes of each preset with their adjustable parameters, and the defaults a preset sets for them.
Run with the WinGlass source folder: python list-presets.py <winglass> <out.json>

Output: {"presets": [{"category", "name", "passes": [shader index...], "overrides": {name: value}}],
         "shaders": [[[name, description, min, max, default, step], ...], ...]}"""
import json, os, re, sys

root = os.path.join(sys.argv[1], "ShaderGlass", "Shaders")
text = open(os.path.join(root, "RetroArch.h"), encoding="utf-8", errors="replace").read()
includes = {os.path.basename(p.replace("\\", "/"))[:-2]: p.replace("\\", "/")
            for p in re.findall(r'#include "([^"]+(?:Preset|Shader)Def\.h)"', text)}
order = re.findall(r"new (\w+PresetDef)\(\)", text[text.index("PresetList"):])

param_re = re.compile(r'AddParam\("([^"]+)",\s*(-?\d+),\s*\d+,\s*\d+,\s*([-0-9.e]+)f,\s*([-0-9.e]+)f,\s*([-0-9.e]+)f,\s*([-0-9.e]+)f,\s*"((?:[^"\\]|\\.)*)"\)')
shader_index, shaders = {}, []

def shader_params(cls):
    if cls in shader_index:
        return shader_index[cls]
    params = []
    path = includes.get(cls)
    if path:
        src = open(os.path.join(root, path), encoding="utf-8", errors="replace").read()
        for name, _buf, lo, hi, default, step, desc in param_re.findall(src):
            lo, hi, default, step = float(lo), float(hi), float(default), float(step)
            if step > 0 and hi > lo:   # an adjustable parameter (not MVP, sizes, frame count)
                params.append([name, desc.replace('\\"', '"'), lo, hi, default, step])
    shader_index[cls] = len(shaders)
    shaders.append(params)
    return shader_index[cls]

presets = []
for cls in order:
    path = includes.get(cls)
    if not path:
        continue
    src = open(os.path.join(root, path), encoding="utf-8", errors="replace").read()
    name = re.search(r'Name = "([^"]+)"', src)
    cat = re.search(r'Category = "([^"]+)"', src)
    if not (name and cat):
        continue
    passes = [shader_params(c) for c in re.findall(r"ShaderDefs\.push_back\((\w+ShaderDef)\(\)", src)]
    overrides = {k: float(v) for k, v in re.findall(r'OverrideParam\("([^"]+)",\s*\(float\)([-0-9.e]+)\)', src)}
    presets.append({"category": cat.group(1), "name": name.group(1), "passes": passes, "overrides": overrides})

json.dump({"presets": presets, "shaders": shaders}, open(sys.argv[2], "w", encoding="utf-8"), separators=(",", ":"))
print(len(presets), "presets,", len(shaders), "shaders,", sum(len(s) for s in shaders), "parameters")
