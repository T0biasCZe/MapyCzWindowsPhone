using System.Collections.Generic;
using System.IO;
using MapRender.Platform;

namespace MapRender.TestApp
{
    /// <summary>
    /// File-backed ITileStore for the desktop viewer - looks up "{zoom}-{x}-{y}.br4" /
    /// "{key}.png" by name under the repo's real sample-data roots. Deliberately the same
    /// lookup pattern as Br4Decoder.Program's private FileTileStore (testbr4files\ and
    /// hajveslezsku\*\har_extracted\ recursively) - known minor duplication between the two
    /// test harnesses, not worth extracting to a shared test-utility project yet per the
    /// Phase 3c plan.
    /// </summary>
    public sealed class FileTileStore : ITileStore
    {
        private readonly List<string> _roots;
        private readonly Dictionary<string, byte[]> _cache = new Dictionary<string, byte[]>();

        public FileTileStore(List<string> roots)
        {
            _roots = roots;
        }

        public byte[] GetBr4Bytes(int zoom, long x, long y)
        {
            string key = zoom + "-" + x + "-" + y;
            byte[] cached;
            if (_cache.TryGetValue(key, out cached)) return cached;

            // GetBr4Bytes is for map_tourist.xml's vector-tile data specifically - the corpus
            // also has same-named "{zoom}-{x}-{y}.br4" files under poi/online/v7/... (a
            // totally different type namespace/mapset, Phase 7 territory) that can collide by
            // filename with the real map-tourist tile at the same coordinates (confirmed
            // real: e.g. 15-18030-11127.br4 exists under both poi/online/v7/3/ and
            // wasm/tiles/17/). Picking the wrong one silently "succeeds" - valid bytes, valid
            // decode - but draws nothing, since none of its typeIds match map_tourist.xml's
            // mapping. Prefer a "/wasm/tiles/" match.
            byte[] result = FindAndRead(key + ".br4", preferPathSegment: "/wasm/tiles/");
            _cache[key] = result;
            return result;
        }

        /// <summary>Phase 7: the POI mapset's own tiles, under poi/online/v7/{set}/. These share
        /// the "{zoom}-{x}-{y}.br4" filename shape with map_tourist's tiles and really do collide
        /// (15-18030-11127.br4 exists under both), which is why GetBr4Bytes prefers
        /// "/wasm/tiles/". This is the mirror-image lookup rather than a relaxation of that
        /// preference - relaxing it would put the POI tile back in the road renderer's hands and
        /// silently draw nothing.</summary>
        public byte[] GetPoiTileBytes(int zoom, long x, long y)
        {
            string key = "poi:" + zoom + "-" + x + "-" + y;
            byte[] cached;
            if (_cache.TryGetValue(key, out cached)) return cached;

            // require, not merely prefer: falling back to a same-named map_tourist tile here
            // would hand the POI renderer valid bytes that decode fine and mean nothing.
            byte[] result = FindAndRead(zoom + "-" + x + "-" + y + ".br4", "/poi/online/", requirePathSegment: true);
            _cache[key] = result;
            return result;
        }

        public byte[] GetSpriteBytes(string key)
        {
            string cacheKey = "sprite:" + key;
            byte[] cached;
            if (_cache.TryGetValue(cacheKey, out cached)) return cached;

            byte[] result = FindAndRead(key + ".png", preferPathSegment: null);
            _cache[cacheKey] = result;
            return result;
        }

        public byte[] GetRasterLayerBytes(string path, int zoom, long x, long y)
        {
            string fileName = zoom + "-" + x + "-" + y + ".png";
            string cacheKey = "rl:" + path + ":" + fileName;
            byte[] cached;
            if (_cache.TryGetValue(cacheKey, out cached)) return cached;

            // Same collision risk as GetBr4Bytes' "{zoom}-{x}-{y}" filenames - different
            // raster layers (or even sprite tiles at the same numeric coordinates) could in
            // principle share a bare "{zoom}-{x}-{y}.png" name, so prefer a match under the
            // layer's own path segment (e.g. "/background-common-2x/").
            byte[] result = FindAndRead(fileName, preferPathSegment: "/" + path + "/");
            _cache[cacheKey] = result;
            return result;
        }

        /// <summary>Phase 4b: elevation ("terrain-v1") tile lookup for the real-time GPU
        /// hillshade path. hillshadeAndSlopeLayer's real &lt;source&gt; Path is a live mapserver
        /// URL (type="online" - never fetchable via GetRasterLayerBytes' resf-only path), but
        /// the local corpus has real terrain-v1 PNGs on disk under the same
        /// "{tileZoom}-{x}-{y}.png" naming FileTileStore already searches for elsewhere - so
        /// this is its own lookup, not a variant of GetRasterLayerBytes.</summary>
        public byte[] GetElevationTileBytes(int tileZoom, long x, long y)
        {
            string fileName = tileZoom + "-" + x + "-" + y + ".png";
            string cacheKey = "elev:" + fileName;
            byte[] cached;
            if (_cache.TryGetValue(cacheKey, out cached)) return cached;

            byte[] result = FindAndRead(fileName, preferPathSegment: "/terrain-v1/");
            _cache[cacheKey] = result;
            return result;
        }

        private byte[] FindAndRead(string fileName, string preferPathSegment, bool requirePathSegment = false)
        {
            foreach (var root in _roots)
            {
                if (!Directory.Exists(root)) continue;
                var matches = Directory.GetFiles(root, fileName, SearchOption.AllDirectories);
                if (matches.Length == 0) continue;

                if (preferPathSegment != null)
                    foreach (var m in matches)
                        if (m.Replace('\\', '/').Contains(preferPathSegment)) return File.ReadAllBytes(m);

                if (requirePathSegment) continue;
                return File.ReadAllBytes(matches[0]);
            }
            return null;
        }

        /// <summary>Repo root is one level up from bin\Debug\ for this project.</summary>
        public static List<string> DefaultRoots()
        {
            string binDir = System.AppDomain.CurrentDomain.BaseDirectory;
            string repoRoot = Path.GetFullPath(Path.Combine(binDir, "..", "..", ".."));
            return new List<string>
            {
                Path.Combine(repoRoot, "testbr4files"),
                Path.Combine(repoRoot, "hajveslezsku"),
            };
        }
    }
}
