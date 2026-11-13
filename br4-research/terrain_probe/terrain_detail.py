"""Does terrain-v1 at zoom z carry real detail beyond its parent (z-1), or is it upsampled?

For each child tile, the parent's matching quadrant is bilinearly upsampled to the child's
grid and subtracted. A residual near zero = no new information at that zoom.
"""
import math, os, sys
import numpy as np
from PIL import Image

d = sys.argv[1]
tiles = {13: (4541, 2815), 14: (9083, 5630), 15: (18167, 11261), 16: (36334, 22522), 17: (72668, 45044), 18: (145337, 90088)}
LAT = 48.9434633


def load(z):
    x, y = tiles[z]
    im = np.asarray(Image.open(os.path.join(d, "terr_%d-%d-%d.png" % (z, x, y))).convert("RGB")).astype(np.int64)
    packed = (im[:, :, 0] << 16) | (im[:, :, 1] << 8) | im[:, :, 2]
    return packed * 0.1 - 10000.0          # 516 x 516, metres


def bilinear(a, py, px):
    y0 = np.floor(py).astype(int); x0 = np.floor(px).astype(int)
    y0 = np.clip(y0, 0, a.shape[0] - 2); x0 = np.clip(x0, 0, a.shape[1] - 2)
    fy = py - y0; fx = px - x0
    return (a[y0, x0] * (1 - fx) * (1 - fy) + a[y0, x0 + 1] * fx * (1 - fy) +
            a[y0 + 1, x0] * (1 - fx) * fy + a[y0 + 1, x0 + 1] * fx * fy)


def mpp(z):
    return 40075016.686 * math.cos(math.radians(LAT)) / (2 ** z) / 512


print("zoom  m/sample  range_m          rough_m  | vs parent: rms_resid  p99_resid  max_resid  (corner / centre registration)")
for z in range(13, 19):
    child = load(z)
    core = child[2:514, 2:514]
    # roughness: std of the 2D Laplacian (metres), a crude "how much fine detail" measure
    lap = core[1:-1, 1:-1] * 4 - core[:-2, 1:-1] - core[2:, 1:-1] - core[1:-1, :-2] - core[1:-1, 2:]
    line = "z%-3d  %7.2f   %6.0f-%-6.0f  %7.3f" % (z, mpp(z), core.min(), core.max(), lap.std())
    if z > 13:
        parent = load(z - 1)
        qx = tiles[z][0] & 1; qy = tiles[z][1] & 1
        i = np.arange(512)
        res = []
        for mode in ("corner", "centre"):
            if mode == "corner":
                p = qx * 256 + i / 2.0
                q = qy * 256 + i / 2.0
            else:
                p = qx * 256 + (i + 0.5) / 2.0 - 0.5
                q = qy * 256 + (i + 0.5) / 2.0 - 0.5
            PX, PY = np.meshgrid(p + 2, q + 2)        # +2: overlap border in the parent array
            up = bilinear(parent, PY, PX)
            r = core - up
            res.append((np.sqrt((r ** 2).mean()), np.percentile(np.abs(r), 99), np.abs(r).max()))
        line += "  | corner %.2f/%.2f/%.2f   centre %.2f/%.2f/%.2f" % (res[0] + res[1])
    print(line)
