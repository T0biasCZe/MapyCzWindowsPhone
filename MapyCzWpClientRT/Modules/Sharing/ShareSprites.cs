using System;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Sharing
{
    /// <summary>
    /// The map markers of shared positions, drawn by code (no image files): a coloured disc with a white rim and a person (somebody sharing with me)
    /// or phone (a device) glyph, grey when the position is too old. 64 px, anchored on the disc centre.
    /// </summary>
    public static class ShareSprites
    {
        public const int Size = 64;
        public const int ColorCount = 6;

        private static readonly uint[] Palette =
        {
            0xFFE4572E, 0xFF17A8A5, 0xFFF0A30A, 0xFF5FA02F, 0xFF7E57C2, 0xFF3D84E6,
        };
        private const uint Grey = 0xFF8E8E8E;

        public static string Id(bool device, int colorIndex) { return "share-" + (device ? "d" : "p") + "-" + (colorIndex < 0 ? "grey" : colorIndex.ToString()); }

        public static void DefineAll(OverlayModel overlays)
        {
            for (int device = 0; device < 2; device++)
                for (int c = -1; c < ColorCount; c++)
                {
                    bool dev = device == 1;
                    overlays.DefineTexture(new OverlayTexture
                    {
                        Id = Id(dev, c), Width = Size, Height = Size, AnchorX = Size / 2f, AnchorY = Size / 2f,
                        Argb = Render(dev, c < 0 ? Grey : Palette[c]),
                    });
                }
        }

        private static int[] Render(bool phone, uint fill)
        {
            var px = new int[Size * Size];
            float c = Size / 2f - 0.5f;
            float outer = Size / 2f - 1f, rim = outer - 4.5f;
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float dx = x - c, dy = y - c;
                    float d = (float)Math.Sqrt(dx * dx + dy * dy);

                    // disc: dark soft outline, white rim, coloured fill
                    float a = Clamp(outer + 0.5f - d);                // inside the outer edge
                    if (a <= 0) continue;
                    uint col = d > rim ? 0xFFFFFFFF : fill;
                    float glyph = phone ? Phone(dx, dy) : Person(dx, dy);
                    if (d <= rim - 0.5f && glyph > 0) col = Mix(col, 0xFFFFFFFF, glyph);
                    // thin dark ring at the very edge so the white rim reads on a light map
                    if (d > outer - 1.5f) col = Mix(col, 0xFF404040, Clamp(d - (outer - 1.5f)) * 0.8f);
                    px[y * Size + x] = (int)((((uint)(a * 255f) & 0xFF) << 24) | (col & 0x00FFFFFF));
                }
            return px;
        }

        /// <summary>Coverage 0..1 of the person glyph (head + shoulders) at an offset from the disc centre.</summary>
        private static float Person(float dx, float dy)
        {
            float head = Clamp(7.5f - Dist(dx, dy + 8f));
            // shoulders: a big circle low in the disc; the caller clips everything to the inner disc
            float body = Clamp(13f - Dist(dx, dy - 19f)) * (dy > 3f ? 1f : 0f);
            return Math.Max(head, body);
        }

        /// <summary>Coverage of a phone: white rounded body with the fill colour showing as the screen.</summary>
        private static float Phone(float dx, float dy)
        {
            float body = RoundRect(dx, dy, 9.5f, 15f, 3f);
            float screen = RoundRect(dx, dy + 1.5f, 6.5f, 10.5f, 1.2f);
            float v = body - screen;
            return v < 0 ? 0 : v;
        }

        private static float RoundRect(float dx, float dy, float hw, float hh, float r)
        {
            float qx = Math.Abs(dx) - (hw - r), qy = Math.Abs(dy) - (hh - r);
            float outside = (float)Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - r;
            return Clamp(0.5f - outside);
        }

        private static float Dist(float x, float y) { return (float)Math.Sqrt(x * x + y * y); }
        private static float Clamp(float v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }

        private static uint Mix(uint a, uint b, float t)
        {
            uint r = (uint)(((a >> 16) & 0xFF) * (1 - t) + ((b >> 16) & 0xFF) * t);
            uint g = (uint)(((a >> 8) & 0xFF) * (1 - t) + ((b >> 8) & 0xFF) * t);
            uint bl = (uint)((a & 0xFF) * (1 - t) + (b & 0xFF) * t);
            return 0xFF000000 | (r << 16) | (g << 8) | bl;
        }
    }
}
