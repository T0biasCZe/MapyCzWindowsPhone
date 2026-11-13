using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Br4Decoder;

namespace MapRender.Style
{
    /// <summary>
    /// Parses/evaluates map_tourist.xml's per-feature "offset" formulas (LineSymbolizer/
    /// MarkersSymbolizer's offset, and TextSymbolizer's dx/dy - see below) - NOT always a
    /// plain constant. Many hiking/cycling-route entries carry a linear formula instead, e.g.
    /// offset="-0.25*cerna_naucna - 0.25*cervena_naucna - 2.5*hn_nau_level - ... - 4.75".
    /// The variable names (cerna_naucna, zl_posun, tz_level, pocet_nau, ...) are per-FEATURE
    /// attributes, not symbolizer constants - almost certainly counters/flags for how many
    /// other route colours/types share this exact line segment, so that multiple overlapping
    /// routes on one physical way fan out into parallel offset ribbons instead of all
    /// stacking on the centerline (confirmed visually: mapy.cz renders them side-by-side,
    /// this renderer originally didn't because ParseFloat silently returned 0 for any
    /// non-numeric offset string). Must be evaluated once PER FEATURE (not once per
    /// symbolizer instance, which is shared across every feature that symbolizer draws) -
    /// see TileRenderer.DrawLine/DrawFeatures.
    ///
    /// Also used for TextSymbolizer.Dx/Dy - real observed dy values there include not just
    /// coefficient*var terms but a BARE variable name with an implied coefficient of 1, e.g.
    /// dy="0.5*pocet_naucnych + 3.0*posun_textu + zluta + zluta_mistni + 10.8" (a hiking-route
    /// name symbolizer - "zluta"/"zluta_mistni" have no "*number" of their own). A plain
    /// dy="dy" (single bare attribute reference, the case AttributeOrConstant originally
    /// existed for) is just the one-term special case of this same shape, so this class now
    /// covers everything that used to need a separate AttributeOrConstant type.
    /// </summary>
    public sealed class OffsetExpression
    {
        private struct Term
        {
            public uint NameHash;
            public float Coefficient;
        }

        private readonly List<Term> _terms = new List<Term>();
        private float _constant;

        // Each term is: an optional sign, then either "number*varname", a bare number, or a
        // bare varname (implied coefficient +-1) - e.g. "-0.25*cerna_naucna", "-4.75", or
        // "zluta". Applied repeatedly left-to-right over the whole string; the separating
        // "+"/whitespace between terms is simply skipped since it never matches any group.
        // RegexOptions.Compiled deliberately omitted - the WinRT/Store app profile (needed
        // for MapyCzWpClientRT, the wpa81 spike host) has no Reflection.Emit and throws
        // PlatformNotSupportedException on it; Silverlight and desktop tolerate the option
        // but gain little from it for a pattern this small, so it isn't worth #if-splitting.
        private static readonly Regex TermPattern = new Regex(
            @"([+-]?)\s*(?:([0-9]+(?:\.[0-9]+)?)\s*\*\s*([A-Za-z_][A-Za-z0-9_]*)|([0-9]+(?:\.[0-9]+)?)|([A-Za-z_][A-Za-z0-9_]*))");

        public static readonly OffsetExpression Zero = new OffsetExpression();

        public static OffsetExpression Parse(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return Zero;

            var expr = new OffsetExpression();
            foreach (Match m in TermPattern.Matches(raw))
            {
                float sign = m.Groups[1].Value == "-" ? -1f : 1f;

                if (m.Groups[3].Success) // number*varname
                {
                    float coeff = sign * float.Parse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    expr._terms.Add(new Term { NameHash = Fnv1.Hash(m.Groups[3].Value), Coefficient = coeff });
                }
                else if (m.Groups[4].Success) // bare number
                {
                    expr._constant += sign * float.Parse(m.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                else if (m.Groups[5].Success) // bare varname, implied coefficient +-1
                {
                    expr._terms.Add(new Term { NameHash = Fnv1.Hash(m.Groups[5].Value), Coefficient = sign });
                }
            }
            return expr;
        }

        /// <summary>Evaluates against one feature's decoded attributes (DecodedFeature.
        /// Attributes, keyed by FNV-1 name-hash). A referenced variable simply absent from
        /// this feature contributes 0 - the natural reading for a "how many other routes
        /// overlap here" counter that's zero when the attribute was never written.</summary>
        public float Evaluate(Dictionary<uint, object> attributes)
        {
            float sum = _constant;
            if (attributes != null)
            {
                foreach (var term in _terms)
                {
                    object value;
                    if (attributes.TryGetValue(term.NameHash, out value) && value != null)
                        sum += term.Coefficient * ToFloat(value);
                }
            }
            return sum;
        }

        private static float ToFloat(object value)
        {
            if (value is float) return (float)value;
            if (value is double) return (float)(double)value;
            if (value is int) return (int)value;
            if (value is long) return (long)value;
            if (value is uint) return (uint)value;
            // The br4 attribute types also include Bool (route flags such as the bare "zluta"), VariableUInt and UInt64
            // (both ulong): without these the term silently counted as 0 and route lanes / route-name offsets were wrong.
            if (value is bool) return (bool)value ? 1f : 0f;
            if (value is ulong) return (float)(ulong)value;
            if (value is short) return (short)value;
            if (value is ushort) return (ushort)value;
            if (value is byte) return (byte)value;
            if (value is sbyte) return (sbyte)value;
            return 0f;
        }
    }
}
