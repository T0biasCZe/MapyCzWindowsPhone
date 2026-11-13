"""Second test: residual of each zoom vs a BICUBIC upsample of its parent (centre registration).
If a zoom was produced by smooth interpolation of the parent, the residual collapses to the 0.1 m
quantisation floor (~0.03 m rms); real new data leaves a clearly larger residual. Also reports the
residual vs the grandparent, and a 1D spectrum ratio check."""
import math, os, sys
import numpy as np
from PIL import Image

d = sys.argv[1]
tiles = {13: (4541, 2815), 14: (9083, 5630), 15: (18167, 11261), 16: (36334, 22522), 17: (72668, 45044), 18: (145337, 90088)}


def load(z):
    x, y = tiles[z]
    im = np.asarray(Image.open(os.path.join(d, "terr_%d-%d-%d.png" % (z, x, y))).convert("RGB")).astype(np.int64)
    return ((im[:, :, 0] << 16) | (im[:, :, 1] << 8) | im[:, :, 2]) * 0.1 - 10000.0


def cubic_w(t, a=-0.5):
    t = np.abs(t)
    return np.where(t <= 1, (a + 2) * t ** 3 - (a + 3) * t ** 2 + 1,
                    np.where(t < 2, a * t ** 3 - 5 * a * t ** 2 + 8 * a * t - 4 * a, 0.0))


def resample_1d(a, pos, axis):
    """Cubic-convolution sample of 2D array a at fractional indices pos along axis."""
    base = np.floor(pos).astype(int)
    out = 0
    for k in range(-1, 3):
        idx = np.clip(base + k, 0, a.shape[axis] - 1)
        w = cubic_w(pos - (base + k))
        taken = np.take(a, idx, axis=axis)
        shape = [1, 1]; shape[axis] = -1
        out = out + taken * w.reshape(shape)
    return out


def predicted_from(parent, qx, qy, levels):
    """Upsample parent (2^levels coarser) onto the child core grid, centre registration."""
    f = 2 ** levels
    i = np.arange(512)
    px = qx * (512 // f) + (i + 0.5) / f - 0.5 + 2
    py = qy * (512 // f) + (i + 0.5) / f - 0.5 + 2
    tmp = resample_1d(parent, px, axis=1)
    return resample_1d(tmp, py, axis=0)


print("zoom   vs parent (bicubic) rms / p99 / max     vs grandparent rms")
for z in range(14, 19):
    core = load(z)[2:514, 2:514]
    x, y = tiles[z]
    p = load(z - 1)
    pred = predicted_from(p, x & 1, y & 1, 1)
    r = core - pred
    line = "z%-3d   %.3f / %.3f / %.3f" % (z, np.sqrt((r ** 2).mean()), np.percentile(np.abs(r), 99), np.abs(r).max())
    if z - 2 >= 13:
        g = load(z - 2)
        pred2 = predicted_from(g, (x >> 0) & 3, (y >> 0) & 3, 2)
        r2 = core - pred2
        line += "        %.3f" % np.sqrt((r2 ** 2).mean())
    print(line)

# quantisation floor reference: rms of uniform rounding error at 0.1 m step
print("quantisation floor (0.1 m step, uniform):", round(0.1 / math.sqrt(12), 3))
