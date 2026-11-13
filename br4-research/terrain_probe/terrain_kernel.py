"""Is the small z13 residual in 30 m regions real detail or just a different upsampling kernel?
Compare each child to several predictions from its parent: bilinear, bicubic (a=-0.5), bicubic (a=-0.75),
and (Catmull-ish) smoothing. If one kernel drops the residual to the floor, the tile IS interpolated."""
import importlib.util, io, os, sys, math
import numpy as np

spec = importlib.util.spec_from_file_location("tw", sys.argv[1])
sys.argv = [sys.argv[0], sys.argv[2]]
# reuse helpers without running the report: exec only the function defs
src = open(spec.origin, encoding="utf-8").read().split("jobs = []")[0]
ns = {}
exec(compile(src, "tw", "exec"), ns)
tile_of, fetch, cubic_w = ns["tile_of"], ns["fetch"], ns["cubic_w"]
SITES = ns["SITES"]

def resample_1d(a, pos, axis, kernel):
    base = np.floor(pos).astype(int)
    out = 0
    taps = range(0, 2) if kernel == "bilinear" else range(-1, 3)
    for k in taps:
        idx = np.clip(base + k, 0, a.shape[axis] - 1)
        t = pos - (base + k)
        if kernel == "bilinear":
            w = np.clip(1 - np.abs(t), 0, 1)
        else:
            w = cubic_w(t, kernel)
        shape = [1, 1]; shape[axis] = -1
        out = out + np.take(a, idx, axis=axis) * w.reshape(shape)
    return out

def predict(parent, qx, qy, kernel):
    i = np.arange(512)
    px = qx * 256 + (i + 0.5) / 2 - 0.5 + 2
    py = qy * 256 + (i + 0.5) / 2 - 0.5 + 2
    return resample_1d(resample_1d(parent, px, 1, kernel), py, 0, kernel)

print("site          zoom   bilinear   cubic-0.5  cubic-0.75  cubic-1.0   (rms m, tile vs upsampled parent)")
for name, lat, lon in SITES:
    if name not in ("USA", "Japan", "China", "Thailand", "Spain", "Italy", "Czechia", "Poland"): continue
    for z in (12, 13, 14, 15, 16):
        x, y = tile_of(lat, lon, z)
        child = fetch((name, z, x, y))[2]
        parent = fetch((name, z - 1, x >> 1, y >> 1))[2]
        core = child[2:514, 2:514]
        row = []
        for kern in ("bilinear", -0.5, -0.75, -1.0):
            r = core - predict(parent, x & 1, y & 1, kern)
            row.append(float(np.sqrt((r ** 2).mean())))
        print("%-12s  z%-2d   %8.3f   %8.3f   %8.3f   %8.3f" % ((name if z == 12 else ""), z, *row))
