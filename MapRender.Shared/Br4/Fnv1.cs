namespace Br4Decoder
{
    /// <summary>
    /// FNV-1 32-bit (NOT FNV-1a) - offset basis 2166136261, prime 16777619, one
    /// multiply-then-xor per byte. Confirmed exact against real observed attribute
    /// name-hashes: hashing "addr" yields 3740121000, "text2" yields 540730906 - both
    /// seen on real decoded features (see BR4-FORMAT-SPEC.md section 12.5). ASCII-only
    /// input is assumed (every real caller so far is a style-file attribute/variable name),
    /// so this hashes chars directly rather than UTF-8 bytes.
    /// </summary>
    public static class Fnv1
    {
        public static uint Hash(string s)
        {
            uint h = 2166136261u;
            for (int i = 0; i < s.Length; i++)
            {
                h = unchecked(h * 16777619u);
                h ^= (byte)s[i];
            }
            return h;
        }
    }
}
