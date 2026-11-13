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

        /// <summary>Parses a MarkersSymbolizer's raw transform string, e.g. "scale(0.52)" ->
        /// 0.52. Returns 1 (no scaling) for null/empty/anything not matching that one observed
        /// shape - every real transform value in map_tourist.xml is exactly "scale(N)", no
        /// other transform function was seen.</summary>
        public static float ParseScale(string transform)
        {
            if (string.IsNullOrEmpty(transform)) return 1f;
            const string prefix = "scale(";
            if (!transform.StartsWith(prefix) || !transform.EndsWith(")")) return 1f;
            string inner = transform.Substring(prefix.Length, transform.Length - prefix.Length - 1);
            return float.TryParse(inner, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 1f;
        }
    }
}
