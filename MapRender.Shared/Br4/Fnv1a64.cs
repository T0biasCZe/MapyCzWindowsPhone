namespace Br4Decoder
{
    /// <summary>
    /// FNV-1a 64-bit (xor-THEN-multiply, unlike Fnv1's multiply-then-xor) - offset basis
    /// 0xCBF29CE484222325, prime 0x100000001B3. Confirmed exact against the real wasm
    /// renderer's own hashing: MapControl::LinkedLines::ComputeCollectionPartHash
    /// ("wasm decomp files/release-sym-v1.13.11-lib-maps-mt.wat", ~line 945775) uses this
    /// exact algorithm to hash a line fragment's endpoint + feature attributes for cross-tile
    /// line stitching (RENDERER-PLAN.md's Phase 6d/7 implementation plan, Stage B5), and
    /// CollisionIndex reuses it for RepeatTextHash (Stage A/B4) since that's the same 64-bit
    /// hash family the real CCollisionInfo::GetRepeatTextHash uses. Deliberately a SEPARATE
    /// type from Fnv1 (32-bit, offset basis 2166136261, prime 16777619) - the two are used for
    /// unrelated things in this project (Fnv1: style attribute-NAME hashing; this: repeat/
    /// line-identity hashing) and are not interchangeable. ASCII-only input assumed, same
    /// convention as Fnv1 - hashes chars directly rather than UTF-8 bytes.
    /// </summary>
    public static class Fnv1a64
    {
        public static ulong Hash(string s)
        {
            ulong h = 0xCBF29CE484222325UL;
            if (s == null) return h;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= (byte)s[i];
                h = unchecked(h * 0x100000001B3UL);
            }
            return h;
        }

        /// <summary>Folds 8 more bytes into an existing hash, same xor-then-multiply step as
        /// Hash - so a composite identity (e.g. "this label's text PLUS its quantized world
        /// position") can be built up without allocating a concatenated string. Used by the
        /// label engine to give every collision candidate a STABLE identity that doesn't
        /// depend on tile enumeration order - see MainWindow's StableLabelHash and
        /// RENDERER-PLAN.md's collision-order-stability fix.</summary>
        public static ulong Mix(ulong h, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                h ^= (byte)(value >> (i * 8));
                h = unchecked(h * 0x100000001B3UL);
            }
            return h;
        }
    }
}
