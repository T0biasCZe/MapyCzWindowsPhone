using System;
using System.IO;
using System.Windows.Media.Imaging;
using MapRender.Platform;
using MapRender.Raster;

namespace MapRender.TestApp
{
    /// <summary>
    /// Real (non-test-stub) IImageDecoder for the WPF desktop platform - decodes sprite PNGs
    /// via WPF's own PngBitmapDecoder instead of Br4Decoder's GDI+ test stand-in. Kept in
    /// MapRender.TestApp (not MapRender.Shared) because it's platform-specific, same reasoning
    /// as Phase 5's future SilverlightImageDecoder. Reusable as-is if a future WPF-hosted tool
    /// needs it - nothing here is TestApp-specific.
    /// </summary>
    public sealed class WpfImageDecoder : IImageDecoder
    {
        public SpriteImage Decode(byte[] pngBytes)
        {
            if (pngBytes == null) return null;

            using (var ms = new MemoryStream(pngBytes))
            {
                var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                BitmapFrame frame = decoder.Frames[0];

                // Normalize to straight-alpha BGRA32 so the in-memory byte layout matches
                // SpriteImage's 0xAARRGGBB-packed-int convention (same contract GdiImageDecoder
                // upholds for Br4Decoder's tests).
                FormatConvertedBitmap converted = new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);

                int w = converted.PixelWidth, h = converted.PixelHeight;
                int stride = w * 4;
                var bytes = new byte[stride * h];
                converted.CopyPixels(bytes, stride, 0);

                var pixels = new int[w * h];
                for (int i = 0; i < pixels.Length; i++)
                {
                    int o = i * 4;
                    byte b = bytes[o + 0], g = bytes[o + 1], r = bytes[o + 2], a = bytes[o + 3];
                    pixels[i] = (a << 24) | (r << 16) | (g << 8) | b;
                }

                return new SpriteImage(w, h, pixels);
            }
        }
    }
}
