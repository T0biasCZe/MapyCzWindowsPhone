namespace MapRender.Style
{
    /// <summary>Extracts the "key" query parameter from a symbolizer's imgSrc, e.g.
    /// "resf:///symbols?key=access_no_krizek2_z16ce-de7125e7" -> "access_no_krizek2_z16ce-de7125e7".
    /// Also does small parsing jobs of the same "tiny attribute-value mini-language" shape as
    /// this file's real style attributes, so they live next to StyleReader/Symbolizer rather
    /// than scattered across the renderer.</summary>
    public static class SpriteKeyParser
    {
        public static string ParseKey(string imgSrc)
        {
            if (string.IsNullOrEmpty(imgSrc)) return null;
            int q = imgSrc.IndexOf('?');
            if (q < 0) return null;
            string query = imgSrc.Substring(q + 1);
            foreach (var part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq < 0) continue;
                if (part.Substring(0, eq) == "key") return part.Substring(eq + 1);
            }
            return null;
        }

        /// <summary>The scale of a MarkersSymbolizer's transform string: "scale(0.52)" -> 0.52, "scale(0.65 0.55)" -> 0.65 (the horizontal factor; markers are
        /// scaled uniformly), "scale(0.7) rotate(180)" -> 0.7. 1 (no scaling) when there is none.</summary>
        public static float ParseScale(string transform)
        {
            float[] v = Numbers(transform, "scale(");
            return v != null && v.Length > 0 ? v[0] : 1f;
        }

        /// <summary>The rotation in degrees of a transform string ("rotate(180)" -> 180), clockwise as in SVG; 0 when there is none.</summary>
        public static float ParseRotateDegrees(string transform)
        {
            float[] v = Numbers(transform, "rotate(");
            return v != null && v.Length > 0 ? v[0] : 0f;
        }

        private static float[] Numbers(string transform, string function)
        {
            if (string.IsNullOrEmpty(transform)) return null;
            int at = transform.IndexOf(function, System.StringComparison.Ordinal);
            if (at < 0) return null;
            int start = at + function.Length;
            int end = transform.IndexOf(')', start);
            if (end < 0) return null;
            string[] parts = transform.Substring(start, end - start).Split(new[] { ' ', ',' }, System.StringSplitOptions.RemoveEmptyEntries);
            var result = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result[i])) return null;
            return result;
        }
    }
}
