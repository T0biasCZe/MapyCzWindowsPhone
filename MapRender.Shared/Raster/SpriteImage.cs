namespace MapRender.Raster
{
    /// <summary>A decoded sprite/icon: straight (non-premultiplied) ARGB, row-major - matches
    /// what PixelBuffer.BlendPixel already expects for its r,g,b,a inputs, and what a
    /// platform's own PNG decoder naturally produces (WriteableBitmap.Pixels on both WPF and
    /// Silverlight, System.Drawing.Bitmap via GetPixel/LockBits). Produced by
    /// IImageDecoder.Decode, a platform-specific concern (Phase 5) - this type itself is
    /// pure data, no platform dependency.</summary>
    public sealed class SpriteImage
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int[] Pixels; // 0xAARRGGBB, straight alpha

        public SpriteImage(int width, int height, int[] pixels)
        {
            Width = width;
            Height = height;
            Pixels = pixels;
        }
    }
}
