using System.Collections.Generic;

namespace MapRender.Style
{
    /// <summary>
    /// A root-level &lt;rasterLayer name="..."&gt; definition and its per-zoom &lt;source&gt;
    /// list - resolves an &lt;rl name="..."/&gt; draw-order reference (see ZoomMapping's
    /// RasterLayerDrawEntry) to an actual fetchable tile. Only "resf" sources are drawable
    /// offline (a bundled resource, e.g. background-common/background-base - fetched the same
    /// way sprites are, via ITileStore); "online" sources (panoLayer, katastr, overlay,
    /// hillshadeAndSlopeLayer/terrain-v1) point at a live mapserver URL and are simply skipped
    /// for now - which is also exactly how "raster background, not hillshade yet" scope was
    /// split for the first half of Phase 4: hillshadeAndSlopeLayer's every &lt;source&gt; is
    /// type="online", so a resf-only implementation naturally excludes it without a special
    /// case, no zoom-based gating needed.
    /// </summary>
    public sealed class RasterLayer
    {
        public string Name;
        public Dictionary<int, RasterLayerSource> SourcesByZoom = new Dictionary<int, RasterLayerSource>();
    }

    public struct RasterLayerSource
    {
        /// <summary>The zoom this tile's pixel data was actually captured/generated at - may
        /// be coarser than the display zoom it's used for (e.g. background-base's dataZoom is
        /// pinned at 5 for every display zoom 7-20: one very coarse texture, cropped and
        /// heavily upscaled at every zoom above it, deliberately - it's a blurry generic
        /// backdrop, not real detail).</summary>
        public int DataZoom;

        /// <summary>"resf" (bundled resource, drawable offline) or "online" (live mapserver
        /// URL, not fetchable here - skip).</summary>
        public string Type;

        /// <summary>The resf resource path segment (e.g. "background-common-2x") - this is
        /// what ITileStore.GetRasterLayerBytes matches against, the same way a sprite's key
        /// resolves to a "{key}.png" file. For an "online" source (e.g.
        /// hillshadeAndSlopeLayer's terrain-v1) this is instead the full mapserver URL - not
        /// directly usable as a local filename match, see FileTileStore.GetElevationTileBytes.</summary>
        public string Path;

        /// <summary>The actual zoom level the physical tile file on disk is named with -
        /// usually equal to DataZoom, but kept distinct since hillshadeAndSlopeLayer's real
        /// &lt;source&gt; elements declare both separately (DataZoom sometimes differs
        /// slightly from the real tileZoom attribute in edge cases) - see
        /// StyleReader.ParseRasterLayerSource. Falls back to DataZoom when the "tileZoom"
        /// attribute is absent (every resf source).</summary>
        public int TileZoom;

        /// <summary>hillshadeAndSlopeLayer-only: names a &lt;hillshadeAndSlope&gt; entry in
        /// MapStyle.HillshadeProcessors for this zoom's real shading constants. Null for every
        /// other raster layer.</summary>
        public string RasterProcessor;

        /// <summary>hillshadeAndSlopeLayer-only: border pixels included on each edge of the
        /// physical elevation tile beyond its nominal size, for seamless gradient computation
        /// across tile borders (matches the real 516 = 512 + 2*2 elevation tile size). Not
        /// currently used by this project's one-shot-per-tile shader (no cross-tile Sobel
        /// sampling), kept for reference/future use.</summary>
        public int Overlap;
    }
}
