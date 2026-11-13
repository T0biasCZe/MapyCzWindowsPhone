using System;

namespace MapRender.Raster
{
    /// <summary>
    /// Rotated/scaled sprite blit via inverse-transform sampling (nearest-neighbor - icons are
    /// small enough that bilinear wasn't worth the extra cost yet). Used both for markers
    /// placed along a line (LineMarkerPlacer) and, later, upright point markers.
    /// </summary>
    public static class SpriteBlitter
    {
        /// <param name="center">Destination position of the sprite's own centre, in buffer
        /// pixels.</param>
        /// <param name="scale">Uniform scale applied to the sprite's native pixel size (from
        /// e.g. a symbolizer's transform="scale(N)").</param>
        /// <param name="rotationRadians">Clockwise rotation (screen space) applied to the
        /// sprite about its centre. 0 = sprite drawn as authored (its own "up" pointing to
        /// screen-up). Forward mapping is destOffset = Rot(theta)*spriteOffset with
        /// Rot(theta)=[[cos,-sin],[sin,cos]] - a positive theta visually rotates clockwise
        /// because Y increases downward in buffer-pixel space.</param>
        public static void Blit(PixelBuffer target, SpriteImage sprite, Vec2 center, float scale, float rotationRadians)
        {
            if (sprite == null || scale <= 0f) return;

            float cos = (float)Math.Cos(rotationRadians);
            float sin = (float)Math.Sin(rotationRadians);
            float halfW = sprite.Width * scale / 2f;
            float halfH = sprite.Height * scale / 2f;
            float maxExtent = (float)Math.Sqrt(halfW * halfW + halfH * halfH) + 1f;

            int minX = Math.Max(0, (int)Math.Floor(center.X - maxExtent));
            int maxX = Math.Min(target.Width - 1, (int)Math.Ceiling(center.X + maxExtent));
            int minY = Math.Max(0, (int)Math.Floor(center.Y - maxExtent));
            int maxY = Math.Min(target.Height - 1, (int)Math.Ceiling(center.Y + maxExtent));

            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float dx = x + 0.5f - center.X;
                    float dy = y + 0.5f - center.Y;
                    // Inverse of the forward mapping described above: spriteOffset = Rot(-theta)*destOffset.
                    float rx = dx * cos + dy * sin;
                    float ry = -dx * sin + dy * cos;

                    int sx = (int)Math.Floor(rx / scale + sprite.Width / 2f);
                    int sy = (int)Math.Floor(ry / scale + sprite.Height / 2f);
                    if ((uint)sx >= (uint)sprite.Width || (uint)sy >= (uint)sprite.Height) continue;

                    int px = sprite.Pixels[sy * sprite.Width + sx];
                    byte a = (byte)(px >> 24);
                    if (a == 0) continue;
                    target.BlendPixel(x, y, (byte)(px >> 16), (byte)(px >> 8), (byte)px, a);
                }
            }
        }
    }
}
