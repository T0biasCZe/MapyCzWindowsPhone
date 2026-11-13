using System.Collections.Generic;

namespace MapRender.Style
{
    /// <summary>
    /// One entry in a &lt;mapping zoom="N"&gt; block's flat, pre-computed paint-order list -
    /// either an &lt;m symbolizerName type&gt; (draw features of that typeId with that
    /// symbolizer) or an &lt;rl name&gt; (draw a raster layer - background, hillshade, ...).
    /// The plan's original sketch had DrawEntry as symbolizer-only; extended to a small
    /// hierarchy so &lt;rl&gt; entries interleaved at their real position aren't silently
    /// dropped - Phase 4 (hillshade) and the background/pano layers need that position to
    /// draw in the right place relative to the vector features, not just before/after all of
    /// them.
    /// </summary>
    public abstract class DrawEntry
    {
    }

    public sealed class SymbolizerDrawEntry : DrawEntry
    {
        public int TypeId;
        public Symbolizer Symbolizer;
    }

    /// <summary>An &lt;rl name="..."/&gt; reference. Resolving this to an actual raster
    /// layer definition (&lt;rasterLayer name&gt;'s per-zoom &lt;source&gt; list) is deferred
    /// to Phase 4/5 - this just preserves the reference and its draw-order position.</summary>
    public sealed class RasterLayerDrawEntry : DrawEntry
    {
        public string Name;
    }

    /// <summary>One &lt;mapping zoom="N" dataGrid="M"&gt; block.</summary>
    public sealed class ZoomMapping
    {
        public int Zoom;
        public int DataGrid;
        public List<DrawEntry> Entries = new List<DrawEntry>();

        /// <summary>typeId -> indices into Entries, for cheaply finding which draw calls
        /// apply to a decoded feature. Built once after the mapping is fully parsed. Iterate
        /// Entries itself (in order) when actually drawing a tile - this index only answers
        /// "does this typeId appear, and where" for a fast presence/lookup check.</summary>
        public Dictionary<int, List<int>> EntryIndicesByTypeId = new Dictionary<int, List<int>>();

        public void BuildIndex()
        {
            EntryIndicesByTypeId.Clear();
            for (int i = 0; i < Entries.Count; i++)
            {
                if (!(Entries[i] is SymbolizerDrawEntry sym)) continue;
                if (!EntryIndicesByTypeId.TryGetValue(sym.TypeId, out var list))
                {
                    list = new List<int>();
                    EntryIndicesByTypeId[sym.TypeId] = list;
                }
                list.Add(i);
            }
        }
    }
}
