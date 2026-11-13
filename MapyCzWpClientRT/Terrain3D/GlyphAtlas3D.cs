using System;
using System.Collections.Generic;
using MapRender.Text;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>Where one glyph sits in the atlas and how to place its quad. OffX/OffY are the quad's
    /// top-left relative to the pen origin ON THE BASELINE (y down), halo padding included.</summary>
    internal sealed class GlyphInfo
    {
        public float U0, V0, U1, V1;
        public int W, H;                // quad size in pixels; 0 = nothing to draw (space)
        public float OffX, OffY;
    }

    /// <summary>
    /// CPU side of the 3D view's text atlas: one 1024x1024 B8G8R8A8 image, shelf-packed. Each glyph cell
    /// holds its coverage in R (fill) and a dilated copy in G (halo), so a glyph with its outline is ONE
    /// quad (the 2D map blits five offset copies per glyph). Rasterisation goes through the shared
    /// IGlyphRasterizer (DirectWrite, the same bundled map fonts). The renderer uploads the dirty rows
    /// with <see cref="CopyDirtyTo"/>. Thread-safe: everything runs under one lock.
    /// </summary>
    internal sealed class GlyphAtlas3D
    {
        public const int Size = 1024;
        private readonly byte[] _pixels = new byte[Size * Size * 4];
        private readonly Dictionary<string, GlyphInfo> _glyphs = new Dictionary<string, GlyphInfo>();
        private readonly object _lock = new object();
        private IGlyphRasterizer _rasterizer;
        private int _shelfX, _shelfY, _shelfH;
        private int _dirtyY0 = int.MaxValue, _dirtyY1;
        private static readonly GlyphInfo Blank = new GlyphInfo();

        /// <summary>Bumped when the atlas fills up and is cleared: every GlyphInfo handed out before is stale.</summary>
        public volatile int Generation;
        public int Count { get { lock (_lock) return _glyphs.Count; } }
        public int Resets;
        public int Misses;
        public double MissMs;
        private readonly System.Diagnostics.Stopwatch _missSw = new System.Diagnostics.Stopwatch();
        public void ResetMissStats() { lock (_lock) { Misses = 0; MissMs = 0; } }

        public void SetRasterizer(IGlyphRasterizer rasterizer) { lock (_lock) _rasterizer = rasterizer; }

        public float MeasureAdvance(string face, float size, char prev, char ch)
        {
            lock (_lock) return _rasterizer != null ? _rasterizer.MeasureAdvance(face, size, prev, ch) : size * 0.5f;
        }

        public GlyphInfo Get(string face, float size, int haloPx, char ch)
        {
            string key = (face ?? "") + "|" + size + "|" + haloPx + "|" + ch;
            lock (_lock)
            {
                GlyphInfo info;
                if (_glyphs.TryGetValue(key, out info)) return info;
                if (_rasterizer == null) return Blank;
                _missSw.Restart();
                Misses++;
                try { return Add(key, face, size, haloPx, ch); }
                finally { MissMs += _missSw.Elapsed.TotalMilliseconds; }
            }
        }

        private GlyphInfo Add(string key, string face, float size, int haloPx, char ch)
        {
            {
                GlyphInfo info;
                GlyphMask mask = _rasterizer.Rasterize(face, size, ch) ?? GlyphMask.Empty;
                if (mask.Width <= 0 || mask.Height <= 0) { _glyphs[key] = Blank; return Blank; }

                int p = Math.Max(0, haloPx);
                int w = mask.Width + 2 * p, h = mask.Height + 2 * p;
                if (_shelfX + w + 1 > Size) { _shelfY += _shelfH + 1; _shelfX = 0; _shelfH = 0; }
                if (_shelfY + h + 1 > Size)
                {
                    // Full: start again. Anything already handed out is re-fetched through Generation.
                    Array.Clear(_pixels, 0, _pixels.Length);
                    _glyphs.Clear();
                    _shelfX = _shelfY = _shelfH = 0;
                    _dirtyY0 = 0; _dirtyY1 = Size;
                    Generation++;
                    Resets++;
                }

                int x0 = _shelfX, y0 = _shelfY;
                WriteCell(mask, p, x0, y0, w, h);
                _shelfX += w + 1;
                if (h > _shelfH) _shelfH = h;
                if (y0 < _dirtyY0) _dirtyY0 = y0;
                if (y0 + h > _dirtyY1) _dirtyY1 = y0 + h;

                info = new GlyphInfo
                {
                    U0 = x0 / (float)Size, V0 = y0 / (float)Size,
                    U1 = (x0 + w) / (float)Size, V1 = (y0 + h) / (float)Size,
                    W = w, H = h,
                    OffX = mask.BearingX - p,
                    OffY = -mask.BearingY - p,      // BearingY is positive UP from the baseline
                };
                _glyphs[key] = info;
                return info;
            }
        }

        private void WriteCell(GlyphMask mask, int p, int x0, int y0, int w, int h)
        {
            // Fill into R (byte 2 of B8G8R8A8).
            for (int y = 0; y < mask.Height; y++)
                for (int x = 0; x < mask.Width; x++)
                {
                    int o = ((y0 + p + y) * Size + x0 + p + x) * 4;
                    _pixels[o + 2] = mask.Coverage[y * mask.Width + x];
                }

            // Halo into G: the coverage dilated by a disc of radius p (then pushed up so the edge is solid).
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int best = 0;
                    if (p == 0) { best = 0; }
                    else
                    {
                        for (int dy = -p; dy <= p; dy++)
                        {
                            int sy = y - p + dy;
                            if (sy < 0 || sy >= mask.Height) continue;
                            for (int dx = -p; dx <= p; dx++)
                            {
                                if (dx * dx + dy * dy > p * p + 1) continue;
                                int sx = x - p + dx;
                                if (sx < 0 || sx >= mask.Width) continue;
                                int c = mask.Coverage[sy * mask.Width + sx];
                                if (c > best) best = c;
                            }
                        }
                        best = Math.Min(255, best * 3 / 2);
                    }
                    int o = ((y0 + y) * Size + x0 + x) * 4;
                    _pixels[o + 1] = (byte)best;
                    _pixels[o + 3] = 255;
                }
            }
        }

        /// <summary>Calls <paramref name="upload"/> with the pixel array and the dirty row range, then clears
        /// it. Held under the lock so the rows cannot change while they are being copied to the GPU.</summary>
        public bool CopyDirtyTo(Action<byte[], int, int> upload)
        {
            lock (_lock)
            {
                if (_dirtyY1 <= _dirtyY0) return false;
                upload(_pixels, _dirtyY0, _dirtyY1);
                _dirtyY0 = int.MaxValue; _dirtyY1 = 0;
                return true;
            }
        }
    }
}
