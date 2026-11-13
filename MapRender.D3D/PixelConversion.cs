using MapRender.Raster;

namespace MapRender.D3D
{
    /// <summary>Converts this codebase's two existing packed-ARGB-int pixel representations
    /// (SpriteImage's straight ARGB, PixelBuffer/TileRenderer.Render's premultiplied ARGB)
    /// into tightly-packed R,G,B,A byte order - what a Format.R8G8B8A8_UNorm Texture2D
    /// expects. Centralized here so every HillshadeRenderer.LoadTile caller goes through the
    /// same conversion rather than reordering channels ad hoc per call site.</summary>
    public static class PixelConversion
    {
        public static byte[] ToRgbaBytes(SpriteImage image)
        {
            var bytes = new byte[image.Width * image.Height * 4];
            PackArgbIntoRgba(image.Pixels, bytes);
            return bytes;
        }

        /// <summary>For TileRenderer.Render's premultiplied-ARGB output. Not alpha-corrected
        /// against the shader's plain (non-premultiplied) sampling - a real tile render is
        /// overwhelmingly alpha=255 by the time it's finished (Clear() starts opaque, and
        /// almost every draw call is itself opaque), so premultiplied and straight agree in
        /// practice; flagged here rather than silently assumed correct.</summary>
        public static byte[] ToRgbaBytes(int[] premultipliedArgbPixels, int width, int height)
        {
            var bytes = new byte[width * height * 4];
            PackArgbIntoRgba(premultipliedArgbPixels, bytes);
            return bytes;
        }

        private static void PackArgbIntoRgba(int[] argb, byte[] outRgba)
        {
            for (int i = 0; i < argb.Length; i++)
            {
                int p = argb[i];
                int o = i * 4;
                outRgba[o + 0] = (byte)(p >> 16); // R
                outRgba[o + 1] = (byte)(p >> 8);  // G
                outRgba[o + 2] = (byte)p;         // B
                outRgba[o + 3] = (byte)(p >> 24); // A
            }
        }
    }
}
