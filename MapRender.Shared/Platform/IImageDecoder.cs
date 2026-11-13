using MapRender.Raster;

namespace MapRender.Platform
{
    /// <summary>PNG bytes -> SpriteImage. Platform-specific (WPF PngBitmapDecoder,
    /// Silverlight BitmapImage+WriteableBitmap - Phase 5), kept as an interface so
    /// MapRender.Shared never touches a platform bitmap type directly.</summary>
    public interface IImageDecoder
    {
        SpriteImage Decode(byte[] pngBytes);
    }
}
