using System;
using System.Collections.Generic;
using System.Text;
using SharpDX.Direct2D1;
using SharpDX.Mathematics.Interop;

namespace MapRender.D3D.Tiles
{
    /// <summary>
    /// Brush/StrokeStyle cache, scoped to one DeviceContext's lifetime - PHONE-GPU-RENDERER-
    /// PLAN.md Stage 2 ("D2DResourceCache matters more than it looks" in the plan's own
    /// wording: creating a SolidColorBrush/StrokeStyle per feature would trade CPU
    /// rasterization cost for CPU COM-object churn instead of actually removing it). The real
    /// style file has a small, fixed symbolizer set, so this saturates almost immediately -
    /// tens of entries, not thousands. Not thread-safe - callers already serialize all D2D
    /// access onto one GPU thread (see D2DTileSink's doc comment), matching every other
    /// DeviceContext-touching type in this stage.
    /// </summary>
    internal sealed class D2DResourceCache : IDisposable
    {
        private readonly DeviceContext _context;
        private readonly Dictionary<ulong, SolidColorBrush> _brushes = new Dictionary<ulong, SolidColorBrush>();
        private readonly Dictionary<string, StrokeStyle> _strokeStyles = new Dictionary<string, StrokeStyle>();
        private readonly Factory1 _factory;

        public D2DResourceCache(DeviceContext context, Factory1 factory)
        {
            _context = context;
            _factory = factory;
        }

        /// <summary>ARGB colour + a quantized opacity byte packed into one key - opacity is a
        /// float in the symbolizer model but every real value in the style file is one of a
        /// handful of literal constants, so quantizing to a byte (0-255) can't cause two
        /// distinct real symbolizer opacities to collide in practice.</summary>
        public SolidColorBrush GetBrush(uint colorArgb, float opacity)
        {
            byte q = (byte)Math.Round(Math.Max(0f, Math.Min(1f, opacity)) * 255f);
            ulong key = ((ulong)colorArgb << 8) | q;
            if (_brushes.TryGetValue(key, out var cached)) return cached;

            byte a = (byte)(colorArgb >> 24), r = (byte)(colorArgb >> 16), g = (byte)(colorArgb >> 8), b = (byte)colorArgb;
            var color = new RawColor4(r / 255f, g / 255f, b / 255f, (a / 255f) * opacity);
            var brush = new SolidColorBrush(_context, color);
            _brushes[key] = brush;
            return brush;
        }

        /// <summary>Solid-line overload - equivalent to calling the dash-aware overload with a
        /// null dashArray, kept separate so the (by far) more common solid-line call site
        /// doesn't need to pass strokeWidth/dashArray at all.</summary>
        public StrokeStyle GetStrokeStyle(bool roundCap, bool roundJoin) => GetStrokeStyle(roundCap, roundJoin, 0f, null);

        /// <summary>Dash values must be baked into the StrokeStyle itself in Direct2D (there's
        /// no per-DrawGeometry-call dash parameter), and D2D expresses them as multiples of
        /// stroke width rather than raw pixels (see ITileDrawSink's doc comment on why the
        /// pixel-unit array arrives here at all) - so the cache key has to include strokeWidth
        /// too, not just the dash pattern, even though two different widths sharing one pattern
        /// in pixels normalize to different D2D dash arrays. Real style data has a small,
        /// bounded number of distinct (cap, join, width, dasharray) combinations, same
        /// saturation argument as GetBrush.</summary>
        public StrokeStyle GetStrokeStyle(bool roundCap, bool roundJoin, float strokeWidth, float[] dashArray)
        {
            string key = BuildStrokeStyleKey(roundCap, roundJoin, strokeWidth, dashArray);
            if (_strokeStyles.TryGetValue(key, out var cached)) return cached;

            var cap = roundCap ? CapStyle.Round : CapStyle.Flat;
            var join = roundJoin ? LineJoin.Round : LineJoin.Miter;
            var props = new StrokeStyleProperties
            {
                StartCap = cap,
                EndCap = cap,
                DashCap = cap,
                LineJoin = join,
                DashStyle = dashArray != null && dashArray.Length > 0 ? DashStyle.Custom : DashStyle.Solid,
            };

            StrokeStyle style;
            if (dashArray != null && dashArray.Length > 0 && strokeWidth > 0f)
            {
                // Pixel lengths -> multiples of stroke width, the unit Direct2D expects for a
                // custom dash array.
                var dashesInStrokeWidths = new float[dashArray.Length];
                for (int i = 0; i < dashArray.Length; i++) dashesInStrokeWidths[i] = dashArray[i] / strokeWidth;
                style = new StrokeStyle(_factory, props, dashesInStrokeWidths);
            }
            else
            {
                style = new StrokeStyle(_factory, props);
            }
            _strokeStyles[key] = style;
            return style;
        }

        private static string BuildStrokeStyleKey(bool roundCap, bool roundJoin, float strokeWidth, float[] dashArray)
        {
            if (dashArray == null || dashArray.Length == 0)
                return (roundCap ? "1" : "0") + (roundJoin ? "1" : "0");

            var sb = new StringBuilder(32);
            sb.Append(roundCap ? '1' : '0').Append(roundJoin ? '1' : '0').Append('|').Append(strokeWidth).Append('|');
            for (int i = 0; i < dashArray.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(dashArray[i]);
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            foreach (var brush in _brushes.Values) brush.Dispose();
            _brushes.Clear();
            foreach (var style in _strokeStyles.Values) style.Dispose();
            _strokeStyles.Clear();
        }
    }
}
