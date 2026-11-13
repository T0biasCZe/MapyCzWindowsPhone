using System.Collections.Generic;

namespace MapRender.Style
{
    /// <summary>
    /// A fully-loaded map_tourist.xml (or any style file following the same schema).
    /// Produced by StyleReader.Load.
    /// </summary>
    public sealed class MapStyle
    {
        public int MinZoom;
        public int MaxZoom;
        public uint BackgroundColor;

        /// <summary>Every &lt;...symbolizer&gt; from the &lt;symbolizers&gt; catalog, keyed by
        /// its symbolizerName. ZoomMapping entries reference these by identity (the same
        /// Symbolizer instance may appear at many typeIds/zooms), not by re-parsing.</summary>
        public Dictionary<string, Symbolizer> Symbolizers = new Dictionary<string, Symbolizer>();

        public Dictionary<int, ZoomMapping> MappingsByZoom = new Dictionary<int, ZoomMapping>();

        /// <summary>Root-level &lt;rasterLayer name="..."&gt; catalog, keyed by name - resolves
        /// an &lt;rl&gt; draw-order reference (RasterLayerDrawEntry.Name) to its per-zoom
        /// sources. See RasterLayer's doc comment.</summary>
        public Dictionary<string, RasterLayer> RasterLayers = new Dictionary<string, RasterLayer>();

        /// <summary>Root-level &lt;rasterDataProcessors&gt;&lt;hillshadeAndSlope name="has_N"
        /// .../&gt; catalog, keyed by name - a RasterLayerSource's RasterProcessor attribute
        /// (e.g. "has_16") looks up here for the real per-zoom shading constants (see
        /// HillshadeProcessorConfig).</summary>
        public Dictionary<string, HillshadeProcessorConfig> HillshadeProcessors = new Dictionary<string, HillshadeProcessorConfig>();

        /// <summary>&lt;fontsets&gt;&lt;fontset name="..."&gt;&lt;font face-name="..."/&gt;...
        /// - keyed by fontset name, value is the FIRST &lt;font&gt;'s face-name only (the rest
        /// are CJK/Arabic/Armenian/etc. fallbacks, out of scope per Phase 6's script-coverage
        /// decision - see RENDERER-PLAN.md). Confirmed real file order: &lt;fontsets&gt;
        /// appears before &lt;symbolizers&gt;, so a single forward pass resolves
        /// `fontset-name` references correctly without a second pass.</summary>
        public Dictionary<string, string> FontSets = new Dictionary<string, string>();

        /// <summary>Looks up the mapping for a display zoom, clamping to [MinZoom, MaxZoom] -
        /// the style file only declares mappings for that range (2-19 in the real file), and
        /// a request outside it should reuse the nearest edge rather than fail.</summary>
        public ZoomMapping GetMapping(int zoom)
        {
            int clamped = zoom < MinZoom ? MinZoom : zoom > MaxZoom ? MaxZoom : zoom;
            return MappingsByZoom.TryGetValue(clamped, out var m) ? m : null;
        }
    }
}
