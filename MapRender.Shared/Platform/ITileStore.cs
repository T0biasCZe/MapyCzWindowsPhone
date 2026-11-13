namespace MapRender.Platform
{
    /// <summary>
    /// Synchronous byte-fetch abstraction for .br4 tiles - deliberately minimal for now.
    /// Real platform-specific caching/async I/O (IsolatedStorage+HTTP on WP8.1, plain file
    /// I/O for tests/desktop) is Phase 5 scope; this exists only so Phase 3's TileRenderer
    /// can be built and tested without a real platform host to plug into yet. Returns null if
    /// the tile isn't available - TileRenderer treats a missing data tile as "no features
    /// from that tile" (e.g. an ungenerated/out-of-bounds area), not a hard failure.
    /// </summary>
    public interface ITileStore
    {
        byte[] GetBr4Bytes(int zoom, long x, long y);

        /// <summary>Fetches a sprite PNG's raw bytes by its symbolizer key (the "key" query
        /// parameter of an imgSrc="resf:///symbols?key=NAME" attribute - see
        /// SpriteKeyParser.Parse). Each implementation resolves the real path/URL itself
        /// (e.g. wasm/styles/{v}/{setId}/map/symbols/{key}.png) - this interface doesn't need
        /// to know the {v}/{setId} version scheme. Returns null if unavailable, same
        /// not-a-hard-failure contract as GetBr4Bytes.</summary>
        byte[] GetSpriteBytes(string key);

        /// <summary>Fetches a raster-layer background tile's raw bytes (e.g. background-common/
        /// background-base - see RasterLayer/RasterLayerSource) by its resf resource path
        /// ("path" attribute of the matching &lt;source&gt;) and its own (zoom,x,y) - which may
        /// be coarser than the display zoom it's being used for, same not-a-hard-failure
        /// contract as GetBr4Bytes/GetSpriteBytes (null if unavailable).</summary>
        byte[] GetRasterLayerBytes(string path, int zoom, long x, long y);
    }
}
