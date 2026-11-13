using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Br4Decoder;

namespace MapRender.Style
{
    /// <summary>
    /// Parses a &lt;textsymbolizer&gt;'s inner-text label expression - e.g. plain `[text2]`,
    /// or a mix of literal text and bracket-delimited attribute references like
    /// `[name] ` (a rich-text `&lt;format&gt;` run, if any, follows in the raw XML and is
    /// intentionally NOT captured here yet - see StyleReader's textsymbolizer parsing; rich
    /// runs are 132/2695 real symbolizers, deferred to a later pass, not silently dropped
    /// forever). `[attrName]` resolves by FNV-1-hashing attrName and looking it up in the
    /// feature's own decoded attributes (same confirmed hashing OffsetExpression uses) - the
    /// real attribute NAME is never on the wire, only its hash.
    /// </summary>
    public sealed class LabelTemplate
    {
        private struct Segment
        {
            public string Literal;   // non-null = literal text passthrough
            public uint AttrHash;    // used when Literal is null
        }

        // RegexOptions.Compiled omitted - see OffsetExpression.cs's TermPattern comment
        // (throws on the WinRT/Store app profile, no Reflection.Emit there).
        private static readonly Regex TokenPattern =
            new Regex(@"\[([A-Za-z_][A-Za-z0-9_]*)\]|([^\[\]]+)");

        private readonly List<Segment> _segments = new List<Segment>();

        public static readonly LabelTemplate Empty = new LabelTemplate();

        public static LabelTemplate Parse(string raw)
        {
            var template = new LabelTemplate();
            if (string.IsNullOrEmpty(raw)) return template;

            foreach (Match m in TokenPattern.Matches(raw))
            {
                if (m.Groups[1].Success)
                    template._segments.Add(new Segment { AttrHash = Fnv1.Hash(m.Groups[1].Value) });
                else
                    template._segments.Add(new Segment { Literal = m.Groups[2].Value });
            }
            return template;
        }

        /// <summary>Resolves against one feature's decoded attributes. Returns null (not an
        /// empty string) when the resolved text is blank after trimming - a feature with no
        /// value for the referenced attribute (e.g. `[name]` on a feature that has no `name`)
        /// should simply not get a label, not draw an empty box that still occupies space in
        /// collision detection.</summary>
        public string Resolve(Dictionary<uint, object> attributes)
        {
            var sb = new StringBuilder();
            foreach (var seg in _segments)
            {
                if (seg.Literal != null)
                {
                    sb.Append(seg.Literal);
                    continue;
                }

                object value;
                if (attributes != null && attributes.TryGetValue(seg.AttrHash, out value) && value != null)
                    sb.Append(FormatValue(value));
            }

            string result = sb.ToString().Trim();
            return result.Length == 0 ? null : result;
        }

        private static string FormatValue(object value)
        {
            var s = value as string;
            if (s != null) return s;
            if (value is double) return ((double)value).ToString("0.###");
            return value.ToString();
        }
    }
}
