using System.Collections.Generic;

namespace MapRender.Raster
{
    /// <summary>
    /// Splits a polyline into the "on" sub-polylines implied by a dasharray (alternating
    /// on/off run lengths, index 0 = on - the standard SVG/mapnik convention this style file
    /// follows). Each returned sub-polyline is meant to be fed to Stroker independently.
    /// </summary>
    public static class Dasher
    {
        private const int MaxDashTransitions = 100000; // safety cap against malformed/degenerate patterns

        public static List<List<Vec2>> Dash(IReadOnlyList<Vec2> points, float[] dashArray)
        {
            var result = new List<List<Vec2>>();
            if (points.Count < 2 || dashArray == null || dashArray.Length == 0) return result;

            // Odd-length arrays repeat themselves once so on/off parity works over a full
            // cycle (standard SVG dasharray rule).
            var pattern = dashArray;
            if (pattern.Length % 2 != 0)
            {
                pattern = new float[dashArray.Length * 2];
                dashArray.CopyTo(pattern, 0);
                dashArray.CopyTo(pattern, dashArray.Length);
            }

            int dashIndex = 0;
            float remaining = pattern[0];
            bool on = true;
            List<Vec2> current = new List<Vec2> { points[0] };
            int transitions = 0;

            for (int i = 0; i < points.Count - 1; i++)
            {
                Vec2 a = points[i], b = points[i + 1];
                Vec2 delta = b - a;
                float segLen = delta.Length();
                if (segLen < 1e-6f) continue;
                Vec2 dir = new Vec2(delta.X / segLen, delta.Y / segLen);

                float pos = 0f;
                while (pos < segLen)
                {
                    float step = remaining < segLen - pos ? remaining : segLen - pos;
                    Vec2 next = a + dir * (pos + step);
                    if (on) current.Add(next);
                    pos += step;
                    remaining -= step;

                    if (remaining > 1e-4f) continue;
                    if (++transitions > MaxDashTransitions) return result; // malformed pattern guard

                    dashIndex = (dashIndex + 1) % pattern.Length;
                    remaining = pattern[dashIndex];
                    on = !on;
                    if (on)
                    {
                        current = new List<Vec2> { next };
                    }
                    else
                    {
                        if (current.Count >= 2) result.Add(current);
                        current = null;
                    }
                }
            }

            if (on && current != null && current.Count >= 2) result.Add(current);
            return result;
        }
    }
}
