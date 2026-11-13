using System;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using D2DDeviceContext = SharpDX.Direct2D1.DeviceContext;
using Device = SharpDX.Direct3D11.Device;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Renders a short text label ("Chopok" over "2024 m") into its own GPU texture with
    /// Direct2D + DirectWrite, drawn on the SAME D3D device the scene uses, so the result can be
    /// sampled directly as a billboard texture with no CPU readback.
    ///
    /// Why this and not the app's existing DirectWriteGlyphRasterizer: that one produces
    /// per-glyph coverage masks from bundled font FILES for the 2D label surface and leaves layout
    /// to its caller. Here a label is two short lines and wants real DirectWrite layout, so a
    /// D2D device context on the existing device (the recipe D2DDeviceHost already proved on the
    /// 1020, minus its offscreen/readback parts) is the shortest route. System fonts only -
    /// DirectWrite falls back to a default face if the family name is missing on a device.
    ///
    /// The output is PREMULTIPLIED alpha (what Direct2D produces), so labels must be blended with
    /// One / InverseSourceAlpha, not the SourceAlpha blend the straight-alpha POI icons use.
    ///
    /// One instance renders all of a scene's labels and is then disposed; textures it returns
    /// are owned by the caller.
    /// </summary>
    internal sealed class LabelTextureFactory : IDisposable
    {
        private const float TitleSizePx = 21f;
        private const float AltitudeSizePx = 17f;
        private const float PaddingPx = 4f;
        private const float HaloPx = 2f;
        private const float BottomGapPx = 10f;      // transparent strip under the text so the label floats above the summit

        private readonly Device _device;
        private readonly SharpDX.Direct2D1.Factory1 _d2dFactory;
        private readonly SharpDX.Direct2D1.Device _d2dDevice;
        private readonly D2DDeviceContext _context;
        private readonly SharpDX.DirectWrite.Factory _dwFactory;
        private readonly SharpDX.DirectWrite.TextFormat _titleFormat;
        private readonly SharpDX.DirectWrite.TextFormat _altitudeFormat;

        public LabelTextureFactory(Device device)
        {
            _device = device;

            using (var dxgiDevice = device.QueryInterface<SharpDX.DXGI.Device>())
            {
                _d2dFactory = new SharpDX.Direct2D1.Factory1(SharpDX.Direct2D1.FactoryType.SingleThreaded);
                _d2dDevice = new SharpDX.Direct2D1.Device(_d2dFactory, dxgiDevice);
            }
            _context = new D2DDeviceContext(_d2dDevice, SharpDX.Direct2D1.DeviceContextOptions.None);
            _context.TextAntialiasMode = SharpDX.Direct2D1.TextAntialiasMode.Grayscale;

            _dwFactory = new SharpDX.DirectWrite.Factory();
            _titleFormat = new SharpDX.DirectWrite.TextFormat(_dwFactory, "Segoe WP",
                SharpDX.DirectWrite.FontWeight.Bold, SharpDX.DirectWrite.FontStyle.Normal, TitleSizePx);
            _altitudeFormat = new SharpDX.DirectWrite.TextFormat(_dwFactory, "Segoe WP",
                SharpDX.DirectWrite.FontWeight.Normal, SharpDX.DirectWrite.FontStyle.Normal, AltitudeSizePx);
        }

        /// <summary>title may be null (unnamed summit): the label is then the altitude alone.</summary>
        public Texture2D Create(string title, string altitude, out int width, out int height)
        {
            SharpDX.DirectWrite.TextLayout titleLayout = string.IsNullOrEmpty(title)
                ? null
                : new SharpDX.DirectWrite.TextLayout(_dwFactory, title, _titleFormat, 600f, 100f);
            var altitudeLayout = new SharpDX.DirectWrite.TextLayout(_dwFactory, altitude, _altitudeFormat, 600f, 100f);

            try
            {
                float titleW = titleLayout != null ? titleLayout.Metrics.Width : 0f;
                float titleH = titleLayout != null ? titleLayout.Metrics.Height : 0f;
                float altW = altitudeLayout.Metrics.Width;
                float altH = altitudeLayout.Metrics.Height;

                float contentW = Math.Max(titleW, altW);
                float contentH = titleH + altH;
                width = (int)Math.Ceiling(contentW + 2 * (PaddingPx + HaloPx));
                height = (int)Math.Ceiling(contentH + 2 * (PaddingPx + HaloPx) + BottomGapPx);

                var texture = new Texture2D(_device, new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });

                using (var surface = texture.QueryInterface<Surface>())
                using (var target = new SharpDX.Direct2D1.Bitmap1(_context, surface, new SharpDX.Direct2D1.BitmapProperties1(
                    new SharpDX.Direct2D1.PixelFormat(Format.B8G8R8A8_UNorm, SharpDX.Direct2D1.AlphaMode.Premultiplied),
                    96, 96, SharpDX.Direct2D1.BitmapOptions.Target | SharpDX.Direct2D1.BitmapOptions.CannotDraw)))
                using (var white = new SharpDX.Direct2D1.SolidColorBrush(_context, new RawColor4(1f, 1f, 1f, 1f)))
                using (var ink = new SharpDX.Direct2D1.SolidColorBrush(_context, new RawColor4(0.10f, 0.10f, 0.12f, 1f)))
                {
                    _context.Target = target;
                    _context.BeginDraw();
                    _context.Clear(new RawColor4(0f, 0f, 0f, 0f));

                    float top = PaddingPx + HaloPx;
                    float titleX = (width - titleW) * 0.5f;
                    float altX = (width - altW) * 0.5f;
                    float altY = top + titleH;

                    // White halo = the same text drawn in 8 directions behind the ink, so the
                    // label reads over any terrain colour (the same trick the 2D map labels use).
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            if (titleLayout != null) _context.DrawTextLayout(new RawVector2(titleX + dx * HaloPx, top + dy * HaloPx), titleLayout, white);
                            _context.DrawTextLayout(new RawVector2(altX + dx * HaloPx, altY + dy * HaloPx), altitudeLayout, white);
                        }
                    }
                    if (titleLayout != null) _context.DrawTextLayout(new RawVector2(titleX, top), titleLayout, ink);
                    _context.DrawTextLayout(new RawVector2(altX, altY), altitudeLayout, ink);

                    _context.EndDraw();
                    _context.Target = null;
                }
                return texture;
            }
            finally
            {
                if (titleLayout != null) titleLayout.Dispose();
                altitudeLayout.Dispose();
            }
        }

        /// <summary>One line of text with a white halo, for map place names. Same premultiplied
        /// output and blending rules as <see cref="Create"/>.</summary>
        public Texture2D CreateSingleLine(string text, float sizePx, out int width, out int height)
        {
            using (var format = new SharpDX.DirectWrite.TextFormat(_dwFactory, "Segoe WP",
                SharpDX.DirectWrite.FontWeight.SemiBold, SharpDX.DirectWrite.FontStyle.Normal, sizePx))
            using (var layout = new SharpDX.DirectWrite.TextLayout(_dwFactory, text, format, 600f, 100f))
            {
                float textW = layout.Metrics.Width;
                float textH = layout.Metrics.Height;
                const float gap = 4f;
                width = (int)Math.Ceiling(textW + 2 * (PaddingPx + HaloPx));
                height = (int)Math.Ceiling(textH + 2 * (PaddingPx + HaloPx) + gap);

                var texture = new Texture2D(_device, new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });

                using (var surface = texture.QueryInterface<Surface>())
                using (var target = new SharpDX.Direct2D1.Bitmap1(_context, surface, new SharpDX.Direct2D1.BitmapProperties1(
                    new SharpDX.Direct2D1.PixelFormat(Format.B8G8R8A8_UNorm, SharpDX.Direct2D1.AlphaMode.Premultiplied),
                    96, 96, SharpDX.Direct2D1.BitmapOptions.Target | SharpDX.Direct2D1.BitmapOptions.CannotDraw)))
                using (var white = new SharpDX.Direct2D1.SolidColorBrush(_context, new RawColor4(1f, 1f, 1f, 1f)))
                using (var ink = new SharpDX.Direct2D1.SolidColorBrush(_context, new RawColor4(0.10f, 0.10f, 0.12f, 1f)))
                {
                    _context.Target = target;
                    _context.BeginDraw();
                    _context.Clear(new RawColor4(0f, 0f, 0f, 0f));

                    float x = (width - textW) * 0.5f;
                    float y = PaddingPx + HaloPx;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            if (dx != 0 || dy != 0)
                                _context.DrawTextLayout(new RawVector2(x + dx * HaloPx, y + dy * HaloPx), layout, white);
                    _context.DrawTextLayout(new RawVector2(x, y), layout, ink);

                    _context.EndDraw();
                    _context.Target = null;
                }
                return texture;
            }
        }

        public void Dispose()
        {
            _altitudeFormat.Dispose();
            _titleFormat.Dispose();
            _dwFactory.Dispose();
            _context.Dispose();
            _d2dDevice.Dispose();
            _d2dFactory.Dispose();
        }
    }
}
