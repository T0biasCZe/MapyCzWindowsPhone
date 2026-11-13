using System;
using System.Collections.Generic;

namespace MapRender.Route
{
    /// <summary>The coordinate/polyline codec behind every "geometry" string in mapy.cz's route
    /// planner - waypoints, the drawn route, the overview. Reverse-engineered and validated across
    /// 5 transport modes / 13+ routes / 364 m-377 km, all within 100.0-100.1% of the response's own
    /// stated length, 17+ absolute codes round-tripping byte-identically. Full derivation and the
    /// Python reference this was ported from: br4-research/PHONE-ROUTE-PLANNING-FORMAT.md section 4.
    ///
    /// Traps that cost real time to find, preserved here so nobody re-discovers them the hard way:
    /// - the alphabet is SHUFFLED, not any standard base64 variant (that's why brute-forcing plain
    ///   base64 against it burns hours - don't; see [[mapy-coordinate-codec]])
    /// - deltas are bias/excess-N (payload - 1024 / payload - 32768), NOT two's complement
    /// - tokens alternate lon, lat, lon, lat, ...; an ABSOLUTE token RESETS its axis's accumulator
    ///   rather than adding to it
    /// - unknown characters are REJECTED, not silently mapped to 0 - a truncated/corrupt string
    ///   must fail loudly rather than produce a plausible-looking wrong line
    /// </summary>
    public static class MapyGeometryCodec
    {
        public const string Alphabet = "0ABCD2EFGH4IJKLMN6OPQRST8UVWXYZ-1abcd3efgh5ijklmn7opqrst9uvwxyz.";

        // Built once, not looked up via Alphabet.IndexOf per character - that would be O(64) per
        // char over up to ~20k characters per route. Index by raw char code (all alphabet chars
        // are ASCII); -1 marks "not a valid codec character".
        private static readonly sbyte[] ReverseLookup = BuildReverseLookup();

        private static sbyte[] BuildReverseLookup()
        {
            var table = new sbyte[128];
            for (int i = 0; i < table.Length; i++) table[i] = -1;
            for (int i = 0; i < Alphabet.Length; i++) table[Alphabet[i]] = (sbyte)i;
            return table;
        }

        private static int IndexOf(string s, int pos)
        {
            char c = s[pos];
            int idx = (c < 128) ? ReverseLookup[c] : -1;
            if (idx < 0)
                throw new FormatException("MapyGeometryCodec: invalid character '" + c + "' at position " + pos);
            return idx;
        }

        /// <summary>Decodes a full polyline string into a sequence of (isAbsolute, value) tokens,
        /// alternating axes starting with longitude. Exposed mainly for routecodectest; callers
        /// normally want Decode.</summary>
        private static IEnumerable<KeyValuePair<bool, int>> Tokens(string s)
        {
            int i = 0;
            int n = s.Length;
            while (i < n)
            {
                int d0 = IndexOf(s, i);
                if ((d0 & 32) == 0)
                {
                    // 2 chars, small delta, 11-bit payload
                    if (i + 1 >= n) throw new FormatException("MapyGeometryCodec: truncated 2-char token at " + i);
                    int payload = (d0 << 6) | IndexOf(s, i + 1);
                    yield return new KeyValuePair<bool, int>(false, payload - 1024);
                    i += 2;
                }
                else if ((d0 & 16) == 0)
                {
                    // 3 chars, big delta, 16-bit payload
                    if (i + 2 >= n) throw new FormatException("MapyGeometryCodec: truncated 3-char token at " + i);
                    int payload = ((d0 & 15) << 12) | (IndexOf(s, i + 1) << 6) | IndexOf(s, i + 2);
                    yield return new KeyValuePair<bool, int>(false, payload - 32768);
                    i += 3;
                }
                else
                {
                    // 5 chars, absolute, 28-bit payload
                    if (i + 4 >= n) throw new FormatException("MapyGeometryCodec: truncated 5-char token at " + i);
                    int payload = ((d0 & 15) << 24) | (IndexOf(s, i + 1) << 18) |
                                  (IndexOf(s, i + 2) << 12) | (IndexOf(s, i + 3) << 6) | IndexOf(s, i + 4);
                    yield return new KeyValuePair<bool, int>(true, payload);
                    i += 5;
                }
            }
        }

        /// <summary>Decodes a full geometry string into its WGS84 point sequence. Points are
        /// returned exactly as encoded - callers that need to dedupe consecutive identical points
        /// (the PT capture has 195 of them out of 3974) do so themselves; this stays a pure,
        /// faithful decode.</summary>
        public static List<GeoPoint> Decode(string s)
        {
            var pts = new List<GeoPoint>();
            if (string.IsNullOrEmpty(s)) return pts;

            long x = 0, y = 0;
            bool haveX = false;
            long pendingX = 0;
            bool pendingXIsAbs = false;

            foreach (var tok in Tokens(s))
            {
                bool isAbs = tok.Key;
                int v = tok.Value;

                if (!haveX)
                {
                    pendingXIsAbs = isAbs;
                    pendingX = v;
                    haveX = true;
                }
                else
                {
                    x = pendingXIsAbs ? pendingX : x + pendingX;
                    y = isAbs ? v : y + v;

                    double lon = x * 360.0 / (1L << 28) - 180.0;
                    double lat = y * 180.0 / (1L << 28) - 90.0;
                    pts.Add(new GeoPoint(lon, lat));

                    haveX = false;
                }
            }

            return pts;
        }

        /// <summary>Decodes a single 10-char absolute waypoint code (5 chars lon + 5 chars lat),
        /// as used in a request's "geometry" field for a waypoint. Returns false (not throw) on a
        /// malformed/wrong-length string - this is meant to be usable directly on request bodies
        /// that might not be geometry at all, matching this codebase's other TryXxx parse helpers.</summary>
        public static bool TryDecodePoint(string s, out GeoPoint p)
        {
            p = default(GeoPoint);
            if (string.IsNullOrEmpty(s) || s.Length != 10) return false;

            try
            {
                int d0 = IndexOf(s, 0);
                if ((d0 & 48) != 48) return false; // must be the 5-char absolute prefix
                long lonV = ((long)(d0 & 15) << 24) | ((long)IndexOf(s, 1) << 18) |
                            ((long)IndexOf(s, 2) << 12) | ((long)IndexOf(s, 3) << 6) | (long)IndexOf(s, 4);

                int d1 = IndexOf(s, 5);
                if ((d1 & 48) != 48) return false;
                long latV = ((long)(d1 & 15) << 24) | ((long)IndexOf(s, 6) << 18) |
                            ((long)IndexOf(s, 7) << 12) | ((long)IndexOf(s, 8) << 6) | (long)IndexOf(s, 9);

                p = new GeoPoint(lonV * 360.0 / (1L << 28) - 180.0, latV * 180.0 / (1L << 28) - 90.0);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>Encodes a single lon/lat as a 10-char absolute waypoint code, for the
        /// "geometry" field of an outgoing request waypoint.</summary>
        public static string EncodePoint(double lon, double lat)
        {
            long lonV = (long)Math.Round((lon + 180.0) * (1L << 28) / 360.0);
            long latV = (long)Math.Round((lat + 90.0) * (1L << 28) / 180.0);
            return EncodeAbsolute(lonV) + EncodeAbsolute(latV);
        }

        private static string EncodeAbsolute(long v)
        {
            var chars = new char[5];
            chars[0] = Alphabet[(int)(((v >> 24) & 15) | 48)];
            chars[1] = Alphabet[(int)((v >> 18) & 63)];
            chars[2] = Alphabet[(int)((v >> 12) & 63)];
            chars[3] = Alphabet[(int)((v >> 6) & 63)];
            chars[4] = Alphabet[(int)(v & 63)];
            return new string(chars);
        }
    }
}
