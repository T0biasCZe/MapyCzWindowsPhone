using System;
using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>
    /// Thrown when a .br4 file doesn't match the structure documented in
    /// BR4-FORMAT-SPEC.md - either genuinely malformed input, or (more likely
    /// this early) a still-unread code path (e.g. ReadMultiPolygon, quad-tree
    /// child descent, zstd-compressed leaves) that this port doesn't implement yet.
    /// </summary>
    public class Br4FormatException : Exception
    {
        public Br4FormatException(string message) : base(message) { }
        public Br4FormatException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>Thrown by AttributeValueDecoder.ReadAttributes when one attribute
    /// in the middle of an item's list fails to decode (still-open desync bug,
    /// spec section 10) - carries whatever attributes decoded fine on THIS item
    /// before the failing one, so a caller can keep partial progress instead of
    /// discarding an item's earlier, already-correct attributes.</summary>
    public class PartialAttributesException : Br4FormatException
    {
        public Dictionary<uint, object> PartialAttributes { get; }

        public PartialAttributesException(Dictionary<uint, object> partialAttributes, string message)
            : base(message)
        {
            PartialAttributes = partialAttributes;
        }
    }
}
