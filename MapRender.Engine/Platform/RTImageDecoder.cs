using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using MapRender.Platform;
using MapRender.Raster;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// PNG bytes -> SpriteImage via WinRT's Windows.Graphics.Imaging.BitmapDecoder, the wpa81
    /// counterpart to MapRender.TestApp's WpfImageDecoder (PngBitmapDecoder). WinRT's decode
    /// API is inherently async; IImageDecoder.Decode is synchronous by contract (see
    /// MapRender.Shared/Platform/IImageDecoder.cs), so this blocks on .AsTask().Result -
    /// SAFE ONLY because every caller (RendererModule, via IBackgroundRunner) already runs off
    /// the UI thread. Never call this from a UI-thread body; it will deadlock the same way any
    /// blocking-wait-on-UI-thread does in WinRT.
    /// </summary>
    public sealed class RTImageDecoder : IImageDecoder
    {
        public SpriteImage Decode(byte[] pngBytes)
        {
            if (pngBytes == null) return null;

            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(pngBytes);
                    writer.StoreAsync().AsTask().Wait();
                    writer.DetachStream();
                }

                BitmapDecoder decoder = BitmapDecoder.CreateAsync(stream).AsTask().Result;
                PixelDataProvider pixelData = decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight,
                    new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask().Result;

                byte[] bytes = pixelData.DetachPixelData();
                int w = (int)decoder.PixelWidth;
                int h = (int)decoder.PixelHeight;

                // Same 0xAARRGGBB packed-int convention SpriteImage documents and
                // WpfImageDecoder upholds on the desktop host - byte order out of the decoder
                // is B,G,R,A per pixel either way.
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
