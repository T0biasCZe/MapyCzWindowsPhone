using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MapyCzWpClientRT
{
    /// <summary>
    /// Plain POCO — nothing here mentions a SharpDX type, so it's safe for SpikePageRT to
    /// reference directly (field access, WriteableBitmap construction) even though the whole
    /// point of this spike is "we don't yet know if SharpDX.Direct2D1 loads at runtime". Same
    /// reasoning as <see cref="DirectXSpikeLauncher"/>'s doc comment, applied to a richer result
    /// than a single string.
    /// </summary>
    internal sealed class DirectWriteSpikeResult
    {
        public bool Pass91, Pass92, Pass93, Pass94, Pass95, Pass96, Pass97;
        public string Detail91, Detail92, Detail93, Detail94, Detail95, Detail96, Detail97;

        // 9.4/9.5 previews — pre-converted to plain grayscale alpha (1 byte/px) either way, so
        // SpikePageRT's preview code doesn't need to know the difference between Aliased1x1's
        // native 1-byte layout and Cleartype3x1's native 3-byte (RGB subpixel) layout; the
        // averaging that answers 9.5 happens once, here, not duplicated in the UI layer.
        public byte[] AliasedAlpha; public int AliasedWidth, AliasedHeight;
        public byte[] ClearTypeAlpha; public int ClearTypeWidth, ClearTypeHeight;
    }

    /// <summary>
    /// One ready-to-display sample — fully composited, premultiplied BGRA, so SpikePageRT can
    /// hand the bytes straight to a <c>WriteableBitmap.PixelBuffer</c> without knowing anything
    /// about halos, colour, or which font produced it. Also a plain POCO for the same JIT-timing
    /// reason as <see cref="DirectWriteSpikeResult"/>.
    /// </summary>
    internal sealed class DirectWriteSampleImage
    {
        public string Label;
        public byte[] Bgra;
        public int Width, Height;
    }

    /// <summary>
    /// Indirection layer so a SharpDX.Direct2D1 load failure is CATCHABLE — identical reasoning
    /// to <see cref="DirectXSpikeLauncher"/> (see its doc comment): every member here is
    /// NoInlining and keeps SharpDX.DirectWrite types out of its own SIGNATURE (only primitives
    /// and the plain <see cref="DirectWriteSpikeResult"/> POCO cross this boundary), so JITting
    /// SpikePageRT's click handlers never touches SharpDX.Direct2D1 — only calling into these
    /// methods does, where an ordinary try/catch can report the failure instead of the whole
    /// page failing to construct with zero log output.
    /// </summary>
    internal static class DirectWriteSpikeLauncher
    {
        /// <summary>Runs 9.1–9.5 and 9.7 synchronously on the calling thread.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static DirectWriteSpikeResult RunAll(string fontFilePath, string testString, Action<string> log)
        {
            return DirectWriteSpikeHost.RunAll(fontFilePath, testString, log);
        }

        /// <summary>9.6 — same rasterization pipeline, meant to be invoked via Task.Run from the
        /// caller so the *caller* controls which thread this actually executes on.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static DirectWriteSpikeResult RunOffThreadCheck(string fontFilePath, string testString, Action<string> log)
        {
            return DirectWriteSpikeHost.RunOffThreadCheck(fontFilePath, testString, log);
        }

        /// <summary>Multi-font + colour-fill + halo samples — see
        /// <see cref="DirectWriteSpikeHost.RunFontColorHaloSamples"/> for what each sample proves.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static List<DirectWriteSampleImage> RunFontColorHaloSamples(string[] fontPaths, string[] fontLabels, string testString, Action<string> log)
        {
            return DirectWriteSpikeHost.RunFontColorHaloSamples(fontPaths, fontLabels, testString, log);
        }
    }

    /// <summary>
    /// The actual DirectWrite work. Free to mention SharpDX.DirectWrite/SharpDX.Direct2D1 types
    /// everywhere in here — nothing outside <see cref="DirectWriteSpikeLauncher"/> ever calls
    /// into this class directly, so its JIT only happens once we're already safely inside a
    /// try/catch.
    /// </summary>
    internal static class DirectWriteSpikeHost
    {
        public static DirectWriteSpikeResult RunAll(string fontFilePath, string testString, Action<string> log)
        {
            log = log ?? (_ => { });
            var result = new DirectWriteSpikeResult();

            log("  ..9.1 creating SharpDX.DirectWrite.Factory");
            using (var factory = new SharpDX.DirectWrite.Factory())
            {
                result.Pass91 = true;
                result.Detail91 = "Factory created OK";
                log("  ..9.1 PASS");

                log("  ..9.2 loading FontFile: " + fontFilePath);
                using (var fontFile = new SharpDX.DirectWrite.FontFile(factory, fontFilePath))
                {
                    SharpDX.Mathematics.Interop.RawBool isSupported;
                    SharpDX.DirectWrite.FontFileType fileType;
                    SharpDX.DirectWrite.FontFaceType faceType;
                    int numberOfFaces;
                    fontFile.Analyze(out isSupported, out fileType, out faceType, out numberOfFaces);
                    if (!isSupported) throw new InvalidOperationException("FontFile.Analyze: not a supported font file (fileType=" + fileType + ")");

                    using (var fontFace = new SharpDX.DirectWrite.FontFace(factory, faceType, new[] { fontFile }, 0, SharpDX.DirectWrite.FontSimulations.None))
                    {
                        result.Pass92 = true;
                        result.Detail92 = "fileType=" + fileType + " faceType=" + faceType + " faces=" + numberOfFaces + " glyphCount=" + fontFace.GlyphCount;
                        log("  ..9.2 PASS  " + result.Detail92);

                        // ------------------------------------------------------------------
                        // 9.3 — glyph indices + design metrics, scaled to a real pixel size.
                        // ------------------------------------------------------------------
                        const float fontSize = 32f;
                        int[] codepoints = new int[testString.Length];
                        for (int i = 0; i < testString.Length; i++) codepoints[i] = testString[i]; // BMP-only test string, no surrogate pairs
                        short[] glyphIndices = fontFace.GetGlyphIndices(codepoints);
                        var glyphMetrics = fontFace.GetDesignGlyphMetrics(glyphIndices, false);
                        int designUnitsPerEm = fontFace.Metrics.DesignUnitsPerEm;
                        if (designUnitsPerEm <= 0) throw new InvalidOperationException("DesignUnitsPerEm=" + designUnitsPerEm);

                        float scale = fontSize / designUnitsPerEm;
                        float[] advances = new float[glyphIndices.Length];
                        float totalWidth = 0f;
                        for (int i = 0; i < glyphIndices.Length; i++)
                        {
                            advances[i] = glyphMetrics[i].AdvanceWidth * scale;
                            totalWidth += advances[i];
                        }
                        if (totalWidth <= 0) throw new InvalidOperationException("summed advance width is <= 0 — metrics look bogus");

                        result.Pass93 = true;
                        result.Detail93 = "\"" + testString + "\" @ " + fontSize + "px -> " + glyphIndices.Length +
                            " glyphs, totalWidth=" + totalWidth.ToString("F1") + "px, designUnitsPerEm=" + designUnitsPerEm;
                        log("  ..9.3 PASS  " + result.Detail93);

                        var offsets = new SharpDX.DirectWrite.GlyphOffset[glyphIndices.Length];
                        var run = new SharpDX.DirectWrite.GlyphRun
                        {
                            FontFace = fontFace,
                            FontSize = fontSize,
                            Indices = glyphIndices,
                            Advances = advances,
                            Offsets = offsets,
                            IsSideways = false,
                            BidiLevel = 0,
                        };

                        // ------------------------------------------------------------------
                        // 9.4 — alpha texture, aliased (1 byte/px, hard edges).
                        // ------------------------------------------------------------------
                        log("  ..9.4 GlyphRunAnalysis (Aliased1x1 / RenderingMode.Aliased)");
                        RasterizeToGrayscale(factory, run, SharpDX.DirectWrite.TextureType.Aliased1x1,
                            SharpDX.DirectWrite.RenderingMode.Aliased, out result.AliasedAlpha, out result.AliasedWidth, out result.AliasedHeight);
                        if (result.AliasedAlpha == null || result.AliasedAlpha.Length == 0)
                            throw new InvalidOperationException("Aliased1x1 alpha texture came back empty");
                        result.Pass94 = true;
                        result.Detail94 = result.AliasedWidth + "x" + result.AliasedHeight + " px, " + result.AliasedAlpha.Length + " bytes";
                        log("  ..9.4 PASS  " + result.Detail94);

                        // ------------------------------------------------------------------
                        // 9.5 — same glyph run, Cleartype3x1 (3 bytes/px), averaged to
                        // grayscale. Actually compare byte VALUES, not just "did it not throw" —
                        // a truly aliased-only host would still return a non-empty 3x buffer full
                        // of only 0x00/0xFF, which would NOT be real antialiasing despite passing
                        // every other check here.
                        // ------------------------------------------------------------------
                        log("  ..9.5 GlyphRunAnalysis (Cleartype3x1 / RenderingMode.Natural)");
                        RasterizeToGrayscale(factory, run, SharpDX.DirectWrite.TextureType.Cleartype3x1,
                            SharpDX.DirectWrite.RenderingMode.Natural, out result.ClearTypeAlpha, out result.ClearTypeWidth, out result.ClearTypeHeight);
                        if (result.ClearTypeAlpha == null || result.ClearTypeAlpha.Length == 0)
                            throw new InvalidOperationException("Cleartype3x1 alpha texture came back empty");

                        bool sawIntermediateValue = false;
                        for (int i = 0; i < result.ClearTypeAlpha.Length; i++)
                        {
                            byte v = result.ClearTypeAlpha[i];
                            if (v != 0 && v != 255) { sawIntermediateValue = true; break; }
                        }
                        result.Pass95 = sawIntermediateValue;
                        result.Detail95 = result.ClearTypeWidth + "x" + result.ClearTypeHeight + " px, " + result.ClearTypeAlpha.Length +
                            " bytes, intermediate (non-0/255) coverage values " + (sawIntermediateValue ? "PRESENT — real grayscale AA" : "ABSENT — looks aliased despite the texture type");
                        if (sawIntermediateValue) log("  ..9.5 PASS  " + result.Detail95);
                        else log("  ..9.5 FAIL  " + result.Detail95);

                        // ------------------------------------------------------------------
                        // 9.7 — cost of 200 glyph rasterizations (reusing the same GlyphRun,
                        // fresh GlyphRunAnalysis + CreateAlphaTexture each time — that pair is
                        // the actual per-glyph unit of work the atlas will pay for).
                        // ------------------------------------------------------------------
                        log("  ..9.7 timing 200x GlyphRunAnalysis+CreateAlphaTexture (Cleartype3x1)");
                        var sw = Stopwatch.StartNew();
                        for (int i = 0; i < 200; i++)
                        {
                            byte[] discard; int dw, dh;
                            RasterizeToGrayscale(factory, run, SharpDX.DirectWrite.TextureType.Cleartype3x1,
                                SharpDX.DirectWrite.RenderingMode.Natural, out discard, out dw, out dh);
                        }
                        sw.Stop();
                        result.Pass97 = true;
                        result.Detail97 = sw.ElapsedMilliseconds + " ms total, " + (sw.Elapsed.TotalMilliseconds / 200.0).ToString("F3") + " ms/rasterization (whole \"" + testString + "\" run, not per-glyph)";
                        log("  ..9.7 PASS  " + result.Detail97);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Renders <paramref name="testString"/> once per font in <paramref name="fontPaths"/>,
        /// each as two samples: a plain colour fill (proving the "tint an alpha-only mask at
        /// draw time" design the subplan commits to — this rasterizer never bakes colour into
        /// the cached mask) and the same glyph with a dilated halo behind it (a cheap stand-in
        /// for the real <c>MaskBlitter</c>'s eventual halo pass, here just to see whether
        /// mask-based haloing looks reasonable at all before Stage 2 gets built for real).
        /// </summary>
        public static List<DirectWriteSampleImage> RunFontColorHaloSamples(string[] fontPaths, string[] fontLabels, string testString, Action<string> log)
        {
            log = log ?? (_ => { });
            var results = new List<DirectWriteSampleImage>();

            // Distinct fill colours per font purely so "colour render" is visibly proven for
            // more than one hard-coded value — not meant to match any real style rule.
            var fillColors = new[]
            {
                new byte[] { 255, 199, 44 },   // R,G,B — gold
                new byte[] { 60, 200, 255 },   // cyan
                new byte[] { 140, 230, 90 },   // lime
                new byte[] { 255, 255, 255 },  // fallback: white
            };
            // White halo behind coloured fill — matches the real style's usual dark-text/white-
            // halo road-label convention, just inverted (light text needs a dark ring to read on
            // a light background instead, but the mechanism being proven is the same either way).
            const byte haloR = 255, haloG = 255, haloB = 255;
            const int haloRadiusPx = 2; // small, matching the real HaloCopies-based halo's visual weight

            using (var factory = new SharpDX.DirectWrite.Factory())
            {
                for (int f = 0; f < fontPaths.Length; f++)
                {
                    string label = fontLabels[f];
                    log("  ..font sample: " + label + " (" + fontPaths[f] + ")");
                    using (var fontFile = new SharpDX.DirectWrite.FontFile(factory, fontPaths[f]))
                    {
                        SharpDX.Mathematics.Interop.RawBool isSupported;
                        SharpDX.DirectWrite.FontFileType fileType;
                        SharpDX.DirectWrite.FontFaceType faceType;
                        int numberOfFaces;
                        fontFile.Analyze(out isSupported, out fileType, out faceType, out numberOfFaces);
                        if (!isSupported) { log("       [SKIP] " + label + " - FontFile.Analyze says unsupported"); continue; }

                        using (var fontFace = new SharpDX.DirectWrite.FontFace(factory, faceType, new[] { fontFile }, 0, SharpDX.DirectWrite.FontSimulations.None))
                        {
                            const float fontSize = 28f;
                            int[] codepoints = new int[testString.Length];
                            for (int i = 0; i < testString.Length; i++) codepoints[i] = testString[i];
                            short[] glyphIndices = fontFace.GetGlyphIndices(codepoints);
                            var glyphMetrics = fontFace.GetDesignGlyphMetrics(glyphIndices, false);
                            float scale = fontSize / fontFace.Metrics.DesignUnitsPerEm;
                            float[] advances = new float[glyphIndices.Length];
                            for (int i = 0; i < glyphIndices.Length; i++) advances[i] = glyphMetrics[i].AdvanceWidth * scale;

                            var run = new SharpDX.DirectWrite.GlyphRun
                            {
                                FontFace = fontFace,
                                FontSize = fontSize,
                                Indices = glyphIndices,
                                Advances = advances,
                                Offsets = new SharpDX.DirectWrite.GlyphOffset[glyphIndices.Length],
                                IsSideways = false,
                                BidiLevel = 0,
                            };

                            byte[] alpha; int w, h;
                            RasterizeToGrayscale(factory, run, SharpDX.DirectWrite.TextureType.Cleartype3x1,
                                SharpDX.DirectWrite.RenderingMode.Natural, out alpha, out w, out h);
                            if (alpha == null || alpha.Length == 0) { log("       [SKIP] " + label + " - empty texture"); continue; }

                            var color = fillColors[f % fillColors.Length];

                            byte[] plainBgra; int pw, ph;
                            CompositeSample(alpha, w, h, color[0], color[1], color[2], false, 0, 0, 0, 0, out plainBgra, out pw, out ph);
                            results.Add(new DirectWriteSampleImage { Label = label + " — colour fill", Bgra = plainBgra, Width = pw, Height = ph });

                            byte[] haloBgra; int hw, hh;
                            CompositeSample(alpha, w, h, color[0], color[1], color[2], true, haloR, haloG, haloB, haloRadiusPx, out haloBgra, out hw, out hh);
                            results.Add(new DirectWriteSampleImage { Label = label + " — colour fill + halo", Bgra = haloBgra, Width = hw, Height = hh });
                        }
                    }
                }
            }

            log("  .." + results.Count + " sample bitmaps produced from " + fontPaths.Length + " font(s)");
            return results;
        }

        /// <summary>Separable max-filter dilation (two 1-D passes over a square kernel of the
        /// given radius) — cheap approximation of a circular dilation, plenty good enough to see
        /// whether a mask-based halo looks reasonable at spike-quality.</summary>
        private static byte[] Dilate(byte[] src, int w, int h, int radius)
        {
            byte[] tmp = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    byte m = 0;
                    int x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius);
                    for (int xx = x0; xx <= x1; xx++) { byte v = src[rowOff + xx]; if (v > m) m = v; }
                    tmp[rowOff + x] = m;
                }
            }
            byte[] outp = new byte[w * h];
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++)
                {
                    byte m = 0;
                    int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius);
                    for (int yy = y0; yy <= y1; yy++) { byte v = tmp[yy * w + x]; if (v > m) m = v; }
                    outp[y * w + x] = m;
                }
            }
            return outp;
        }

        /// <summary>Tints an alpha-only mask with a fill colour at draw time (the whole point of
        /// keeping the cache alpha-only, per the subplan), optionally compositing a dilated halo
        /// of its own colour behind it first. Output is premultiplied BGRA, ready to write
        /// straight into a <c>WriteableBitmap.PixelBuffer</c>.</summary>
        private static void CompositeSample(byte[] alpha, int w, int h, byte fr, byte fg, byte fb,
            bool withHalo, byte hr, byte hg, byte hb, int haloRadius,
            out byte[] bgra, out int outW, out int outH)
        {
            int pad = withHalo ? haloRadius : 0;
            outW = w + 2 * pad;
            outH = h + 2 * pad;

            byte[] padded = new byte[outW * outH];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    padded[(y + pad) * outW + (x + pad)] = alpha[y * w + x];

            byte[] haloAlpha = withHalo ? Dilate(padded, outW, outH, haloRadius) : null;

            bgra = new byte[outW * outH * 4];
            for (int i = 0; i < outW * outH; i++)
            {
                byte coreA = padded[i];
                int o = i * 4;
                byte srcR = (byte)(fr * coreA / 255), srcG = (byte)(fg * coreA / 255), srcB = (byte)(fb * coreA / 255);

                if (withHalo)
                {
                    byte haloA = haloAlpha[i];
                    byte destR = (byte)(hr * haloA / 255), destG = (byte)(hg * haloA / 255), destB = (byte)(hb * haloA / 255);
                    int invA = 255 - coreA;
                    // Standard premultiplied "src over dst": out = src + dst * (1 - srcAlpha).
                    bgra[o] = (byte)Math.Min(255, srcB + destB * invA / 255);
                    bgra[o + 1] = (byte)Math.Min(255, srcG + destG * invA / 255);
                    bgra[o + 2] = (byte)Math.Min(255, srcR + destR * invA / 255);
                    bgra[o + 3] = (byte)Math.Min(255, coreA + haloA * invA / 255);
                }
                else
                {
                    bgra[o] = srcB; bgra[o + 1] = srcG; bgra[o + 2] = srcR; bgra[o + 3] = coreA;
                }
            }
        }

        /// <summary>9.6 — trimmed pipeline (factory + font + one glyph run + one rasterize),
        /// meant to be called from whatever thread the caller runs it on via Task.Run. Confirms
        /// DirectWrite objects are actually usable off the UI thread on THIS host, not just
        /// generally documented as agile.</summary>
        public static DirectWriteSpikeResult RunOffThreadCheck(string fontFilePath, string testString, Action<string> log)
        {
            log = log ?? (_ => { });
            var result = new DirectWriteSpikeResult();
            log("  ..9.6 (background thread) creating Factory + FontFace + rasterizing one glyph run");

            using (var factory = new SharpDX.DirectWrite.Factory())
            using (var fontFile = new SharpDX.DirectWrite.FontFile(factory, fontFilePath))
            {
                SharpDX.Mathematics.Interop.RawBool isSupported;
                SharpDX.DirectWrite.FontFileType fileType;
                SharpDX.DirectWrite.FontFaceType faceType;
                int numberOfFaces;
                fontFile.Analyze(out isSupported, out fileType, out faceType, out numberOfFaces);
                if (!isSupported) throw new InvalidOperationException("FontFile.Analyze: not supported (off-thread)");

                using (var fontFace = new SharpDX.DirectWrite.FontFace(factory, faceType, new[] { fontFile }, 0, SharpDX.DirectWrite.FontSimulations.None))
                {
                    const float fontSize = 32f;
                    int[] codepoints = new int[testString.Length];
                    for (int i = 0; i < testString.Length; i++) codepoints[i] = testString[i];
                    short[] glyphIndices = fontFace.GetGlyphIndices(codepoints);
                    var glyphMetrics = fontFace.GetDesignGlyphMetrics(glyphIndices, false);
                    float scale = fontSize / fontFace.Metrics.DesignUnitsPerEm;
                    float[] advances = new float[glyphIndices.Length];
                    for (int i = 0; i < glyphIndices.Length; i++) advances[i] = glyphMetrics[i].AdvanceWidth * scale;

                    var run = new SharpDX.DirectWrite.GlyphRun
                    {
                        FontFace = fontFace,
                        FontSize = fontSize,
                        Indices = glyphIndices,
                        Advances = advances,
                        Offsets = new SharpDX.DirectWrite.GlyphOffset[glyphIndices.Length],
                        IsSideways = false,
                        BidiLevel = 0,
                    };

                    RasterizeToGrayscale(factory, run, SharpDX.DirectWrite.TextureType.Cleartype3x1,
                        SharpDX.DirectWrite.RenderingMode.Natural, out result.AliasedAlpha, out result.AliasedWidth, out result.AliasedHeight);
                    if (result.AliasedAlpha == null || result.AliasedAlpha.Length == 0)
                        throw new InvalidOperationException("off-thread rasterization produced an empty texture");

                    result.Pass96 = true;
                    result.Detail96 = "rasterized " + result.AliasedWidth + "x" + result.AliasedHeight + " px off the UI thread with no exception";
                    log("  ..9.6 PASS  " + result.Detail96);
                }
            }

            return result;
        }

        /// <summary>Shared by 9.4/9.5/9.7/9.6: rasterize <paramref name="run"/> with the given
        /// texture/rendering mode and convert straight to 1-byte/px grayscale — for Aliased1x1
        /// that's a no-op copy, for Cleartype3x1 it averages each pixel's 3 subpixel-coverage
        /// bytes into one.</summary>
        private static void RasterizeToGrayscale(SharpDX.DirectWrite.Factory factory, SharpDX.DirectWrite.GlyphRun run,
            SharpDX.DirectWrite.TextureType textureType, SharpDX.DirectWrite.RenderingMode renderingMode,
            out byte[] grayscale, out int width, out int height)
        {
            using (var analysis = new SharpDX.DirectWrite.GlyphRunAnalysis(factory, run, 1f, renderingMode,
                SharpDX.Direct2D1.MeasuringMode.Natural, 0f, 0f))
            {
                var bounds = analysis.GetAlphaTextureBounds(textureType);
                width = bounds.Right - bounds.Left;
                height = bounds.Bottom - bounds.Top;
                if (width <= 0 || height <= 0) { grayscale = new byte[0]; return; }

                int bytesPerPixel = textureType == SharpDX.DirectWrite.TextureType.Cleartype3x1 ? 3 : 1;
                int bufferSize = width * height * bytesPerPixel;
                byte[] raw = new byte[bufferSize];
                analysis.CreateAlphaTexture(textureType, bounds, raw, bufferSize);

                if (bytesPerPixel == 1) { grayscale = raw; return; }

                grayscale = new byte[width * height];
                for (int i = 0; i < grayscale.Length; i++)
                {
                    int o = i * 3;
                    grayscale[i] = (byte)((raw[o] + raw[o + 1] + raw[o + 2]) / 3);
                }
            }
        }
    }
}
