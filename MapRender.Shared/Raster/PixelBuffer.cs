using System;

namespace MapRender.Raster
{
    /// <summary>
    /// A premultiplied-ARGB pixel buffer (int[], 0xAARRGGBB packed with R/G/B already
    /// multiplied by A/255) drawn into by ScanlineRasterizer and friends, and blitted to a
    /// platform WriteableBitmap only at the very end (Phase 5). Nothing in MapRender.Shared
    /// touches a platform bitmap type directly.
    ///
    /// OriginX/OriginY are just bookkeeping for whoever allocated this buffer with a margin
    /// (Phase 3 renders at tileSize+2*margin so geometry crossing a data-tile edge draws
    /// correctly before the final crop) - Fill/Blend below always work in the buffer's own
    /// raw [0,Width)x[0,Height) pixel space, nothing here is margin-aware.
    /// </summary>
    public sealed class PixelBuffer
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int[] Pixels;
        public int OriginX;
        public int OriginY;

        public PixelBuffer(int width, int height)
        {
            Width = width;
            Height = height;
            Pixels = new int[width * height];
        }

        /// <summary>Fills the whole buffer with a solid (non-premultiplied-input) colour -
        /// for the map's flat background, before any vector drawing starts.</summary>
        public void Clear(uint colorArgb)
        {
            byte a = (byte)(colorArgb >> 24), r = (byte)(colorArgb >> 16), g = (byte)(colorArgb >> 8), b = (byte)colorArgb;
            int packed = PackPremultiplied(r, g, b, a);
            for (int i = 0; i < Pixels.Length; i++) Pixels[i] = packed;
        }

        /// <summary>Alpha-blends one non-premultiplied (r,g,b,a) sample over the existing
        /// premultiplied pixel at (x,y) using the standard "src over premultiplied-dst"
        /// formula. No-op if (x,y) is outside the buffer - every caller in this codebase
        /// works from a float coverage computation that can legitimately land a fraction of a
        /// pixel outside the buffer at the very edge, and clipping here is simpler and cheaper
        /// than every caller re-deriving the same bounds check.</summary>
        public void BlendPixel(int x, int y, byte r, byte g, byte b, byte a)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || a == 0) return;
            int idx = y * Width + x;
            if (a == 255) { Pixels[idx] = PackPremultiplied(r, g, b, 255); return; }

            int dst = Pixels[idx];
            byte dstA = (byte)(dst >> 24), dstR = (byte)(dst >> 16), dstG = (byte)(dst >> 8), dstB = (byte)dst;
            int invA = 255 - a;

            byte outA = (byte)(a + (dstA * invA + 127) / 255);
            byte outR = (byte)(((r * a + 127) / 255) + (dstR * invA + 127) / 255);
            byte outG = (byte)(((g * a + 127) / 255) + (dstG * invA + 127) / 255);
            byte outB = (byte)(((b * a + 127) / 255) + (dstB * invA + 127) / 255);
            Pixels[idx] = (outA << 24) | (outR << 16) | (outG << 8) | outB;
        }

        private static int PackPremultiplied(byte r, byte g, byte b, byte a)
        {
            if (a == 255) return (255 << 24) | (r << 16) | (g << 8) | b;
            byte pr = (byte)((r * a + 127) / 255);
            byte pg = (byte)((g * a + 127) / 255);
            byte pb = (byte)((b * a + 127) / 255);
            return (a << 24) | (pr << 16) | (pg << 8) | pb;
        }

        /// <summary>Extracts the centered outWidth x outHeight region (i.e. strips the
        /// OriginX/OriginY margin on each side) as a fresh premultiplied-ARGB int[], ready
        /// for a platform bitmap blit. Used at the end of Phase 3's per-tile render.</summary>
        public int[] CropCenter(int outWidth, int outHeight)
        {
            var result = new int[outWidth * outHeight];
            for (int y = 0; y < outHeight; y++)
            {
                int srcY = y + OriginY;
                if ((uint)srcY >= (uint)Height) continue;
                int srcRow = srcY * Width + OriginX;
                int dstRow = y * outWidth;
                int count = Math.Min(outWidth, Width - OriginX);
                if (count > 0) Array.Copy(Pixels, srcRow, result, dstRow, count);
            }
            return result;
        }
    }
}
