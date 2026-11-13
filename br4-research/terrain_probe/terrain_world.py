"""Per-country terrain-v1 test: for each site, fetch the tile chain z8..z18 and measure how much each
zoom adds over a bicubic upsample of its parent (the 'is this real data or interpolation' test)."""
import io, math, os, sys, urllib.request
from concurrent.futures import ThreadPoolExecutor
import numpy as np
from PIL import Image

SITES = [
    ("USA",         39.4808, -106.0667),
    ("Japan",       36.7019, 137.8364),
    ("China",       29.3249, 110.4343),
    ("Thailand",    18.5875, 98.4867),
    ("Poland",      49.2992, 19.9496),
    ("Germany",     47.4917, 11.0955),
    ("France",      45.9238, 6.8693),
    ("Italy",       46.5369, 12.1390),
    ("Spain",       37.0949, -3.4004),
    ("Austria",     47.3231, 12.7984),
    ("Switzerland", 46.0213, 7.7491),
    ("Czechia",     50.7361, 15.7403),
]
ZMIN, ZMAX = 8, 18
CACHE = sys.argv[1]
os.makedirs(CACHE, exist_ok=True)


def tile_of(lat, lon, z):
    n = 2 ** z
    x = (lon + 180) / 360 * n
    y = (1 - math.log(math.tan(math.radians(lat)) + 1 / math.cos(math.radians(lat))) / math.pi) / 2 * n
    return int(x), int(y)


def fetch(args):
    name, z, x, y = args
    path = os.path.join(CACHE, "%s_%d-%d-%d.png" % (name, z, x, y))
    if not os.path.exists(path):
        for attempt in range(3):
            try:
                req = urllib.request.Request("https://vectmap.mapy.cz/wasm/tiles/terrain-v1/%d-%d-%d" % (z, x, y))
                data = urllib.request.urlopen(req, timeout=30).read()
                open(path, "wb").write(data)
                break
            except Exception as e:
                err = e
        else:
            return (name, z, None, 0)
    data = open(path, "rb").read()
    im = np.asarray(Image.open(io.BytesIO(data)).convert("RGB")).astype(np.int64)
    elev = ((im[:, :, 0] << 16) | (im[:, :, 1] << 8) | im[:, :, 2]) * 0.1 - 10000.0
    return (name, z, elev, len(data))


def cubic_w(t, a=-0.5):
    t = np.abs(t)
    return np.where(t <= 1, (a + 2) * t ** 3 - (a + 3) * t ** 2 + 1,
                    np.where(t < 2, a * t ** 3 - 5 * a * t ** 2 + 8 * a * t - 4 * a, 0.0))


def resample_1d(a, pos, axis):
    base = np.floor(pos).astype(int)
    out = 0
    for k in range(-1, 3):
        idx = np.clip(base + k, 0, a.shape[axis] - 1)
        w = cubic_w(pos - (base + k))
        shape = [1, 1]; shape[axis] = -1
        out = out + np.take(a, idx, axis=axis) * w.reshape(shape)
    return out


def predict_from_parent(parent, qx, qy):
    i = np.arange(512)
    px = qx * 256 + (i + 0.5) / 2 - 0.5 + 2
    py = qy * 256 + (i + 0.5) / 2 - 0.5 + 2
    return resample_1d(resample_1d(parent, px, 1), py, 0)


def m_per_sample(lat, z):
    return 40075016.686 * math.cos(math.radians(lat)) / (2 ** z) / 512


jobs = []
for name, lat, lon in SITES:
    for z in range(ZMIN, ZMAX + 1):
        x, y = tile_of(lat, lon, z)
        jobs.append((name, z, x, y))
with ThreadPoolExecutor(8) as ex:
    results = list(ex.map(fetch, jobs))
tiles = {(n, z): (e, sz) for n, z, e, sz in results}

print("rms = rms difference (m) between the tile and a bicubic upsample of its parent. Quantisation floor 0.029 m.")
print("KB = PNG size. m/px = ground metres per sample at that latitude.\n")
for name, lat, lon in SITES:
    print("== %s (%.4f, %.4f)" % (name, lat, lon))
    print("  zoom  m/px    KB   elev range m     rms     p99     max    rough")
    last_real = None
    for z in range(ZMIN, ZMAX + 1):
        e, sz = tiles[(name, z)]
        if e is None:
            print("  z%-2d   fetch failed" % z)
            continue
        core = e[2:514, 2:514]
        lap = core[1:-1, 1:-1] * 4 - core[:-2, 1:-1] - core[2:, 1:-1] - core[1:-1, :-2] - core[1:-1, 2:]
        line = "  z%-2d %6.2f %5d  %6.0f..%-6.0f" % (z, m_per_sample(lat, z), sz // 1024, core.min(), core.max())
        if z > ZMIN and tiles.get((name, z - 1), (None,))[0] is not None:
            x, y = tile_of(lat, lon, z)
            pred = predict_from_parent(tiles[(name, z - 1)][0], x & 1, y & 1)
            r = core - pred
            rms = float(np.sqrt((r ** 2).mean()))
            line += "  %6.3f  %6.3f  %6.3f" % (rms, float(np.percentile(np.abs(r), 99)), float(np.abs(r).max()))
            if rms > 0.06:
                last_real = z
        else:
            line += "     -       -       -"
        line += "  %6.3f" % lap.std()
        print(line)
    print("  -> deepest zoom with rms > 0.06 m: %s\n" % (("z%d (%.2f m/px)" % (last_real, m_per_sample(lat, last_real))) if last_real else "none"))
