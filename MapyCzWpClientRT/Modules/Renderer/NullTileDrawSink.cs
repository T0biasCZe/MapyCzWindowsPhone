using System.Collections.Generic;
using MapRender.Raster;
using MapRender.Render;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// A draw sink that paints nothing - used when DiskTileCache already has this tile's
    /// rasterized pixels, so the only thing TileRenderer still needs to produce is the
    /// LabelCandidate list.
    ///
    /// Labels are deliberately NOT stored in the disk cache (they'd need real serialization -
    /// LabelCandidate carries polylines, per-part vertex offsets and a dozen style fields), and
    /// they don't need to be: collecting them is cheap next to rasterizing. The real-device perf
    /// log has Tile/Labels at ~0.0ms average per feature against Tile/Raster/Fill at ~1.3ms and
    /// Tile/Raster/Stroke dominating overall - so re-walking the features with every FillPath/
    /// StrokePolyline turned into a no-op keeps labels exact while skipping the part the disk
    /// cache exists to avoid.
    ///
    /// Buffer still returns the real PixelBuffer TileRenderer allocated: the sprite/pattern/
    /// raster-background paths write to it directly rather than through this interface (see
    /// ITileDrawSink's doc comment on that escape hatch), so they still run. They're a much
    /// smaller share of tile time than Fill/Stroke, and silencing them too would mean threading
    /// a flag through TileRenderer itself - worth doing only if the device log still shows
    /// Tile/Raster/Sprite and Tile/Raster/Background mattering once Fill/Stroke are gone.
    ///
    /// Finish returns null: the caller uses the disk pixels instead and never reads this.
    /// </summary>
    internal sealed class NullTileDrawSink : ITileDrawSink
    {
        private readonly PixelBuffer _buffer;

        public NullTileDrawSink(PixelBuffer buffer)
        {
            _buffer = buffer;
        }

        public void FillPath(PathBuilder path, FillRule rule, uint color, float opacity) { }

        public void StrokePolyline(List<Vec2> points, float strokeWidth, bool roundCap, bool roundJoin,
                                   float offset, uint color, float opacity, float[] dashArray) { }

        public PixelBuffer Buffer { get { return _buffer; } }

        public int[] Finish(int outputSize) { return null; }
    }
}
