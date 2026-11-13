using System;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapRender.D3D;
using MapRender.Perf;
using MapRender.Raster;
using MapRender.Style;
using MapyCzWpClientRT.Platform;
using Format = SharpDX.DXGI.Format;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// PHONE-HILLSHADE-PLAN.md (separate-overlay rewrite) Stage 2 - shades one ELEVATION tile's
    /// whole core region in a single GPU pass, instead of the original per-DISPLAY-tile port's
    /// n^2-redundant approach (see this class's git history for that version: at the phone's
    /// real z16 data, one terrain-v1 elevation PNG covers a 2x2 grid of display tiles, so the
    /// same elevation source used to get decoded and shaded 4 separate times to produce 4
    /// quarters of one continuous image).
    ///
    /// Output resolution is deliberately SMALLER than the ground area it covers (user's own
    /// numbers - see PickOutputSizePx) - hillshade is low-frequency/soft shading, not text or
    /// line work, so the caller stretching this image across its full n-display-tile footprint
    /// is not visually significant, and shading far fewer pixels is real GPU/readback cost
    /// saved on every bake.
    ///
    /// Two deliberate differences from the original per-display-tile port (both already true of
    /// it, carried over unchanged):
    ///   - Takes sunDirection as a parameter instead of computing it - the caller (HillshadeModule)
    ///     owns the current view rotation, this class doesn't need to know about MapViewState.
    ///   - No slope-color overlay - out of scope for this port, SlopeEnabled is always 0.
    ///
    /// Returns premultiplied-by-alpha ARGB int[] pixels (see RenderToPixels's doc comment) -
    /// ready to drop straight into a WriteableBitmap's PixelBuffer for alpha-blended on-screen
    /// compositing, which is the whole point of this rewrite: the caller never needs to blend
    /// this against vector tile pixels itself.
    /// </summary>
    internal static class HillshadeBaker
    {
        /// <summary>User's own numbers (see the separate-overlay plan): ~128px for a
        /// 1x1-display-tile-covering elevation tile (shift=0, n=1), ~256px for a 2x2-covering
        /// one (shift=1, n=2), capped at 512 (HillshadeGpuHost.MaxTileSizePx's own ceiling)
        /// rather than growing unbounded for any deeper zoom that ever gets real bundled data.
        /// Confirmed visually on-device before trusting these numbers further - see the
        /// separate-overlay plan's Stage 2 verification note; these are the two to raise if
        /// 128/256px turns out visibly soft on the real 4.5" screen.</summary>
        public static int PickOutputSizePx(int shift)
        {
            int n = 1 << Math.Max(0, shift);
            int size = 128 * n;
            return Math.Min(size, HillshadeGpuHost.MaxTileSizePx);
        }

        /// <summary>Shades elevation tile (tileZoom, ex, ey)'s whole core region (excluding its
        /// Overlap seam-blending border) as ONE image, sized outputSizePx x outputSizePx -
        /// returns null if hillshade isn't available for this tile (no source at this zoom, no
        /// local elevation data bundled for this area, or the GPU device failed to initialize),
        /// every failure path a graceful "no shading this tile" like every other ITileStore
        /// miss in this codebase.
        ///
        /// mercatorTileSizePx is NOT the output resolution - it is the display-tile pixel size
        /// (BaseTileSize * current render scale) used purely for the shading calibration
        /// (CellSizeMeters below), exactly the same role it played in the original per-display-
        /// tile port. That calibration turns out to be independent of which display tile within
        /// the elevation tile was being shaded (the original code computed it once, before ever
        /// touching subX/subY) - so carrying it over unchanged, decoupled from the actual output
        /// image size, preserves the already-confirmed-correct shading calibration exactly.</summary>
        /// <summary>Fixed post-downscale resolution every ElevationTileCache entry ends up at
        /// (unless the source PNG was already smaller than this, in which case it's kept
        /// native - see BuildCacheEntry). Deliberately decoupled from PickOutputSizePx's own
        /// per-shift output size: the UV mapping (ElevUvOffset/ElevUvScale, both fractions of
        /// the elevation texture's own width/height) is resolution-independent, so ONE cached
        /// entry per elevation tile is reused unchanged no matter which display zoom (and
        /// therefore which output resolution) is currently asking for it. 256 covers
        /// PickOutputSizePx's largest common case (shift=1, n=2) 1:1 with no further blur, and
        /// is still a real reduction from the native ~516px source (see this class's own doc
        /// comment on why elevation tiles are captured with border overlap/padding).</summary>
        private const int CachedElevationSizePx = 256;

        public static int[] ShadeElevationTile(int tileZoom, long ex, long ey, int outputSizePx, int mercatorTileSizePx,
            MapStyle style, RTTileStore tileStore, RTImageDecoder imageDecoder, Vector3 sunDirection)
        {
            // Total wraps the whole method, including every early-exit ("no source at this
            // zoom", "no local data", "GPU unavailable") - those are cheap so they don't skew
            // the average much, but seeing the total's own count/avg next to Hillshade.
            // TileSkipped's own PerfCounters.Increment (see HillshadeModule/RendererModule
            // callers) already answers "how often did this early-exit" separately.
            using (PerfCounters.Time("Hillshade/Bake (total)", onUiThread: false))
            {
                RasterLayer hsLayer;
                if (!style.RasterLayers.TryGetValue("hillshadeAndSlopeLayer", out hsLayer)) return null;

                // hsLayer.SourcesByZoom is keyed by DISPLAY zoom in the original per-display-tile
                // API; the caller here already resolved which elevation tile (tileZoom, ex, ey) to
                // shade, so this just needs to find the one source config whose OWN TileZoom
                // matches - the source's RasterProcessor/Overlap are the same regardless of which
                // display zoom referenced it.
                RasterLayerSource source = default(RasterLayerSource);
                bool foundSource = false;
                foreach (var kv in hsLayer.SourcesByZoom)
                {
                    if (kv.Value.TileZoom == tileZoom) { source = kv.Value; foundSource = true; break; }
                }
                if (!foundSource) return null;

                HillshadeProcessorConfig proc = null;
                if (source.RasterProcessor != null) style.HillshadeProcessors.TryGetValue(source.RasterProcessor, out proc);
                float precision = proc != null ? proc.Precision : HillshadeConstants.Default(1, 1).Precision;

                string cacheKey = tileZoom + "_" + ex + "_" + ey;
                ElevationTileCache.Entry cached;
                if (!ElevationTileCache.TryGet(cacheKey, out cached))
                {
                    byte[] elevBytes;
                    using (PerfCounters.Time("Hillshade/Store", onUiThread: false))
                        elevBytes = tileStore.GetElevationTileBytes(tileZoom, ex, ey);
                    if (elevBytes == null) return null; // no local elevation tile for this area

                    SpriteImage elevation;
                    using (PerfCounters.Time("Hillshade/Decode", onUiThread: false))
                        elevation = imageDecoder.Decode(elevBytes);
                    if (elevation == null) return null;

                    using (PerfCounters.Time("Hillshade/Downscale", onUiThread: false))
                        cached = BuildCacheEntry(elevation, precision, source.Overlap, CachedElevationSizePx);
                    ElevationTileCache.Put(cacheKey, cached);
                }

                var renderer = HillshadeGpuHost.GetOrCreateRenderer();
                if (renderer == null) return null; // GPU device unavailable this session

                var constants = HillshadeConstants.Default(cached.Width, cached.Height);
                constants.SunDirection = sunDirection;
                if (proc != null)
                {
                    constants.Precision = proc.Precision;
                    constants.ShadeZFactor = proc.ShadeZFactor;
                    constants.CenterOpacity = proc.CenterOpacity;
                    constants.MaxOpacity = proc.MaxOpacity;
                }

                // Explicit user request: real mapy.cz's own opacity (CenterOpacity/MaxOpacity,
                // either the Default() above or a per-zoom style override from proc just above)
                // reads too strong on this app - scaled down to 60% AFTER either source has had
                // its say, so this applies uniformly regardless of zoom/preset.
                const float UserOpacityScale = 0.6f;
                constants.CenterOpacity *= UserOpacityScale;
                constants.MaxOpacity *= UserOpacityScale;

                constants.SlopeEnabled = 0f; // slope-color overlay out of scope - see class doc comment

                double lat = TileYToLatitude(ey, tileZoom);
                double stdMetersPerPixel = MetersPerPixel(tileZoom, lat);
                double coreWidth = Math.Max(1, cached.Width - 2 * cached.OverlapPx);
                constants.CellSizeMeters = (float)(stdMetersPerPixel * mercatorTileSizePx / coreWidth);

                // Whole-core UV rect (no per-display-tile slicing any more - see class doc
                // comment): this shades the ENTIRE core region of the elevation texture in one
                // pass, which the caller then displays stretched across the full n x n grid of
                // display tiles it covers. cached.OverlapPx is already proportionally scaled to
                // cached.Width/Height (see BuildCacheEntry), so these fractions come out
                // identical to what they'd be against the original, undownscaled source.
                double coreU0 = cached.OverlapPx / (double)cached.Width;
                double coreV0 = cached.OverlapPx / (double)cached.Height;
                double coreSpanU = Math.Max(0.0, cached.Width - 2.0 * cached.OverlapPx) / cached.Width;
                double coreSpanV = Math.Max(0.0, cached.Height - 2.0 * cached.OverlapPx) / cached.Height;
                constants.ElevUvOffset = new Vector2((float)coreU0, (float)coreV0);
                constants.ElevUvScale = new Vector2((float)coreSpanU, (float)coreSpanV);

                lock (HillshadeGpuHost.Gate)
                {
                    try
                    {
                        using (PerfCounters.Time("Hillshade/GpuUpload", onUiThread: false))
                            renderer.LoadElevationOnly(cached.Width, cached.Height, cached.Rgba);
                        renderer.Constants = constants;
                        return RenderToPixels(renderer, outputSizePx, outputSizePx);
                    }
                    catch
                    {
                        // GPU hiccup (device lost, out of memory, etc.) - degrade to "no shading
                        // this tile" rather than crash the render.
                        return null;
                    }
                }
            }
        }

        /// <summary>Decodes every source pixel to its real elevation value ONCE (the packed
        /// 24-bit-in-RGB encoding - see BR4-FORMAT-SPEC.md 11.4a - can't be safely resampled as
        /// raw bytes: a normal bilinear/box resize blending R, G, B independently corrupts the
        /// value at any texel pair that crosses a byte-carry boundary, the exact bug the GPU
        /// shader's own DecodeElevationBilinear doc comment already calls out for hardware
        /// sampling), bilinearly resamples in that real float-meters space down to targetSizePx
        /// (skipped entirely if the source is already that size or smaller - never upscales),
        /// then re-encodes back to the same packed-RGB byte layout PixelConversion.ToRgbaBytes
        /// already produces, so HillshadeRenderer/the shader need no changes at all to consume
        /// it. Bilinear (not a proper box/area filter) is a deliberate simplification: the
        /// typical reduction here is modest (~2x, native ~516px down to 256px) and hillshade is
        /// already an accepted-soft, low-frequency overlay (see PickOutputSizePx's own doc
        /// comment) - a full area-average filter would be more correct for a larger reduction
        /// ratio but isn't worth the extra complexity at this one.</summary>
        private static ElevationTileCache.Entry BuildCacheEntry(SpriteImage elevation, float precision, int sourceOverlapPx, int targetSizePx)
        {
            int srcW = elevation.Width, srcH = elevation.Height;
            if (Math.Max(srcW, srcH) <= targetSizePx)
            {
                return new ElevationTileCache.Entry
                {
                    Width = srcW,
                    Height = srcH,
                    Rgba = PixelConversion.ToRgbaBytes(elevation),
                    OverlapPx = sourceOverlapPx,
                };
            }

            var pixels = elevation.Pixels;
            var elevMeters = new float[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                int p = pixels[i];
                int r = (p >> 16) & 0xFF, g = (p >> 8) & 0xFF, b = p & 0xFF;
                elevMeters[i] = (r * 65536 + g * 256 + b) * precision - 10000f;
            }

            double scaleX = srcW / (double)targetSizePx;
            double scaleY = srcH / (double)targetSizePx;
            var outRgba = new byte[targetSizePx * targetSizePx * 4];

            for (int oy = 0; oy < targetSizePx; oy++)
            {
                double sy = (oy + 0.5) * scaleY - 0.5;
                int sy0 = ClampInt((int)Math.Floor(sy), 0, srcH - 1);
                int sy1 = ClampInt(sy0 + 1, 0, srcH - 1);
                double fy = sy - Math.Floor(sy);

                for (int ox = 0; ox < targetSizePx; ox++)
                {
                    double sx = (ox + 0.5) * scaleX - 0.5;
                    int sx0 = ClampInt((int)Math.Floor(sx), 0, srcW - 1);
                    int sx1 = ClampInt(sx0 + 1, 0, srcW - 1);
                    double fx = sx - Math.Floor(sx);

                    float e00 = elevMeters[sy0 * srcW + sx0];
                    float e10 = elevMeters[sy0 * srcW + sx1];
                    float e01 = elevMeters[sy1 * srcW + sx0];
                    float e11 = elevMeters[sy1 * srcW + sx1];
                    double top = e00 + (e10 - e00) * fx;
                    double bottom = e01 + (e11 - e01) * fx;
                    double elev = top + (bottom - top) * fy;

                    int packed = (int)Math.Round((elev + 10000.0) / precision);
                    if (packed < 0) packed = 0;
                    if (packed > 0xFFFFFF) packed = 0xFFFFFF;

                    int o = (oy * targetSizePx + ox) * 4;
                    outRgba[o + 0] = (byte)(packed >> 16); // R
                    outRgba[o + 1] = (byte)(packed >> 8);  // G
                    outRgba[o + 2] = (byte)packed;         // B
                    outRgba[o + 3] = 255;                  // A - unused by the elevation shader path
                }
            }

            return new ElevationTileCache.Entry
            {
                Width = targetSizePx,
                Height = targetSizePx,
                Rgba = outRgba,
                OverlapPx = sourceOverlapPx * (targetSizePx / (double)Math.Max(srcW, srcH)),
            };
        }

        private static int ClampInt(int v, int min, int max)
        {
            return v < min ? min : (v > max ? max : v);
        }

        private static double TileYToLatitude(long tileY, int zoom)
        {
            double n = Math.PI - 2.0 * Math.PI * tileY / Math.Pow(2, zoom);
            return 180.0 / Math.PI * Math.Atan(0.5 * (Math.Exp(n) - Math.Exp(-n)));
        }

        /// <summary>Standard Web Mercator ground resolution formula - same approximation
        /// desktop's MetersPerPixel uses.</summary>
        private static double MetersPerPixel(int zoom, double latitudeDeg)
        {
            return 156543.03392 * Math.Cos(latitudeDeg * Math.PI / 180.0) / Math.Pow(2, zoom);
        }

        /// <summary>Same offscreen render-target -> CopyResource -> staging-texture readback as
        /// the original per-display-tile port's own proven-on-device technique, using
        /// HillshadeGpuHost's fixed, reused MaxTileSizePx buffer rather than allocating a fresh
        /// RenderTarget/staging Texture2D on every call. Draws via RenderTranslucent (not
        /// Render) - PSMainTranslucent's real, non-1.0 alpha - and PREMULTIPLIES rgb by alpha
        /// before packing into the returned int[], because WinRT's WriteableBitmap compositing
        /// expects premultiplied BGRA (the original per-display-tile port never had to care -
        /// its shader output was always the vector-blended, fully-opaque a=255 case).</summary>
        private static int[] RenderToPixels(HillshadeRenderer renderer, int width, int height)
        {
            var context = HillshadeGpuHost.Device.ImmediateContext;
            var rtv = HillshadeGpuHost.RenderTargetView;
            var staging = HillshadeGpuHost.StagingTexture;

            using (PerfCounters.Time("Hillshade/GpuDraw", onUiThread: false))
            {
                renderer.RenderTranslucent(rtv, width, height);
                context.CopyResource(HillshadeGpuHost.RenderTarget, staging);
            }

            using (PerfCounters.Time("Hillshade/Readback", onUiThread: false))
            {
                var box = context.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
                try
                {
                    var result = new int[width * height];
                    for (int y = 0; y < height; y++)
                    {
                        for (int px = 0; px < width; px++)
                        {
                            int p = Marshal.ReadInt32(box.DataPointer, y * box.RowPitch + px * 4);
                            byte r = (byte)p, g = (byte)(p >> 8), b = (byte)(p >> 16), a = (byte)(p >> 24);
                            byte pr = (byte)(r * a / 255), pg = (byte)(g * a / 255), pb = (byte)(b * a / 255);
                            result[y * width + px] = (a << 24) | (pr << 16) | (pg << 8) | pb;
                        }
                    }
                    return result;
                }
                finally
                {
                    context.UnmapSubresource(staging, 0);
                }
            }
        }
    }
}
