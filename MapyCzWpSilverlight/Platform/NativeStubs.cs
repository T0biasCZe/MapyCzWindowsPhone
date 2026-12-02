using System;
using System.Collections.Generic;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Text;
using SharpDX.Direct3D11;

// Silverlight versions of the platform classes the WinRT app implements with SharpDX 4.2 Direct2D / DirectWrite / D3DCompiler (none of which exist in
// SharpDX 2.6.3). Same names and signatures as the WinRT ones, so the shared engine compiles unchanged; the work is done by the native component
// (MapyCzWpSilverlight.Native: D3DCompile, DirectWrite glyphs and labels; the Direct2D tile sink is in TileGpu.cs). See br4-research/PHONE-SILVERLIGHT-PORT-PLAN.md.
namespace MapyCzWpClientRT.Terrain3D.Gpu
{
    internal static class PlatformShaderCompiler
    {
        public static byte[] Compile(string source, string entryPoint, string profile)
        {
            try { return MapRender.Native.ShaderCompiler.Compile(source, entryPoint, profile); }
            catch (Exception ex) { throw new InvalidOperationException(ex.Message, ex); }
        }
    }
}

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>Silverlight version: labels are drawn by the native DirectWrite/Direct2D renderer into pixels (with the white halo, premultiplied alpha) and uploaded
    /// as an immutable texture on the scene's device. A label that cannot be rendered is an empty 1x1 texture (nothing shows).</summary>
    internal sealed class LabelTextureFactory : IDisposable
    {
        private readonly Device _device;
        public LabelTextureFactory(Device device) { _device = device; }

        private Texture2D FromPixels(int[] pixels, int width, int height)
        {
            var desc = new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1, Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
            };
            using (var data = SharpDX.DataStream.Create(pixels, true, false))
                return new Texture2D(_device, desc, new SharpDX.DataRectangle(data.DataPointer, width * 4));
        }

        private Texture2D Blank(out int width, out int height)
        {
            width = 1;
            height = 1;
            return FromPixels(new int[] { 0 }, 1, 1);
        }

        private Texture2D Wrap(MapRender.Native.TextBitmap bitmap, out int width, out int height)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Pixels == null) return Blank(out width, out height);
            width = bitmap.Width;
            height = bitmap.Height;
            return FromPixels(bitmap.Pixels, width, height);
        }

        public Texture2D Create(string title, string altitude, out int width, out int height)
        {
            try { return Wrap(MapyCzWpClientRT.Platform.PlatformText.Instance.RenderLabel(title ?? "", altitude ?? "", 21f, 17f), out width, out height); }
            catch (Exception ex) { Terrain3DLog.Write("SL label: " + ex.GetType().Name + ": " + ex.Message); return Blank(out width, out height); }
        }

        public Texture2D CreateSingleLine(string text, float sizePx, out int width, out int height)
        {
            try { return Wrap(MapyCzWpClientRT.Platform.PlatformText.Instance.RenderSingleLine(text ?? "", sizePx), out width, out height); }
            catch (Exception ex) { Terrain3DLog.Write("SL label: " + ex.GetType().Name + ": " + ex.Message); return Blank(out width, out height); }
        }

        public void Dispose() { }
    }
}

namespace MapyCzWpClientRT.Platform
{
    /// <summary>The one native DirectWrite/Direct2D text renderer of the process (shared factory, thread-safe).</summary>
    internal static class PlatformText
    {
        private static MapRender.Native.TextRenderer _instance;
        private static readonly object _lock = new object();

        public static MapRender.Native.TextRenderer Instance
        {
            get
            {
                lock (_lock) return _instance ?? (_instance = new MapRender.Native.TextRenderer());
            }
        }
    }

    /// <summary>Silverlight version: the glyph masks come from the native DirectWrite component (MapRender.Native.TextRenderer). The bundled TTFs are loaded from
    /// the package; a face that cannot be opened falls back to the system Segoe WP.</summary>
    public sealed class DirectWriteGlyphRasterizer : IGlyphRasterizer, IDisposable
    {
        private static readonly Dictionary<string, string> FaceFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Liberation Sans Narrow Bold", "LiberationSansNarrowBold.ttf" },
            { "Inter Regular", "InterRegular.ttf" },
            { "Inter Bold", "InterBold.ttf" },
            { "Inter Italic", "InterItalic.ttf" },
            { "Inter Bold Italic", "InterBoldItalic.ttf" },
            { "Tinos Bold Italic", "TinosBoldItalic.ttf" },
        };
        private const string FallbackFaceName = "Liberation Sans Narrow Bold";

        private readonly string _fontsRootPath;
        private readonly Action<string> _log;

        public DirectWriteGlyphRasterizer(string fontsRootPath, Action<string> log)
        {
            _fontsRootPath = fontsRootPath;
            _log = log ?? (_ => { });
        }

        /// <summary>Registers every bundled face with the native renderer (single-threaded, once, before the first Rasterize).</summary>
        public void PreloadFaces()
        {
            foreach (KeyValuePair<string, string> face in FaceFiles)
            {
                bool ok = false;
                try { ok = PlatformText.Instance.LoadFace(face.Key, _fontsRootPath + face.Value); }
                catch (Exception ex) { _log("[DirectWriteGlyphRasterizer] " + face.Key + ": " + ex.GetType().Name + ": " + ex.Message); }
                if (!ok) _log("[DirectWriteGlyphRasterizer] font file " + face.Value + " not opened from " + _fontsRootPath + " - the system font is used for \"" + face.Key + "\"");
            }
        }

        private static string Name(string faceName)
        {
            return !string.IsNullOrEmpty(faceName) && FaceFiles.ContainsKey(faceName) ? faceName : FallbackFaceName;
        }

        public GlyphMask Rasterize(string faceName, float size, char ch)
        {
            if (char.IsWhiteSpace(ch) || size <= 0) return GlyphMask.Empty;
            MapRender.Native.GlyphResult r = PlatformText.Instance.Rasterize(Name(faceName), size, ch);
            if (r == null || r.Width <= 0 || r.Height <= 0) return GlyphMask.Empty;
            return new GlyphMask(r.Coverage, r.Width, r.Height, r.BearingX, r.BearingY, r.Advance);
        }

        public float MeasureAdvance(string faceName, float size, char prev, char ch)
        {
            return PlatformText.Instance.MeasureAdvance(Name(faceName), size, ch);
        }

        public void Dispose() { }
    }
}

namespace MapyCzWpClientRT.Platform
{
    /// <summary>Silverlight version of the app's string lookup: no resource files here, the Czech default is the text. A host that wants other languages can
    /// set <see cref="Lookup"/> (key, czech default -> text).</summary>
    public static class Loc
    {
        public static Func<string, string, string> Lookup;
        public static string S(string key, string czechDefault) { var f = Lookup; return f != null ? (f(key, czechDefault) ?? czechDefault) : czechDefault; }
    }
}
