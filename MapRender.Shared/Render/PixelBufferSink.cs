using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Render
{
    /// <summary>
    /// The only CPU sink - wraps a PixelBuffer and does exactly what TileRenderer used to do
    /// directly before the ITileDrawSink seam (Stage 1 of PHONE-GPU-RENDERER-PLAN.md): stroking
    /// still runs through the CPU Stroker, filling still runs through the CPU
    /// ScanlineRasterizer, and (since ITileDrawSink's dashing fix) dashing still runs through
    /// the CPU Dasher, called from here now instead of from TileRenderer. Net effect on CPU
    /// output: unchanged from pre-Stage-1 - if anything closer to it than Stage 1 itself was,
    /// since this restores accumulating every dash segment of one line into ONE PathBuilder and
    /// filling once (Stage 1's per-segment-Fill deviation is gone).
    /// </summary>
    public sealed class PixelBufferSink : ITileDrawSink
    {
        private readonly PixelBuffer _buffer;

        public PixelBufferSink(PixelBuffer buffer)
        {
            _buffer = buffer;
        }

        public PixelBuffer Buffer => _buffer;

        public void FillPath(PathBuilder path, FillRule rule, uint color, float opacity)
        {
            ScanlineRasterizer.Fill(path, rule, color, opacity, _buffer);
        }

        public void StrokePolyline(List<Vec2> points, float strokeWidth, bool roundCap, bool roundJoin, float offset, uint color, float opacity, float[] dashArray)
        {
            var path = new PathBuilder();
            if (dashArray != null && dashArray.Length > 0)
            {
                foreach (var dash in Dasher.Dash(points, dashArray))
                    Stroker.Stroke(dash, strokeWidth, roundCap, roundJoin, offset, path);
            }
            else
            {
                Stroker.Stroke(points, strokeWidth, roundCap, roundJoin, offset, path);
            }
            ScanlineRasterizer.Fill(path, FillRule.NonZero, color, opacity, _buffer);
        }

        public void StrokePolylines(List<List<Vec2>> lines, List<float> offsets, float strokeWidth, bool roundCap, bool roundJoin, uint color, float opacity, float[] dashArray)
        {
            for (int i = 0; i < lines.Count; i++)
                StrokePolyline(lines[i], strokeWidth, roundCap, roundJoin, offsets[i], color, opacity, dashArray);
        }

        public int[] Finish(int outputSize) => _buffer.CropCenter(outputSize, outputSize);
    }
}
