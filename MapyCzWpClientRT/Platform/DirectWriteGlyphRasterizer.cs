using System;
using System.Collections.Generic;
using MapRender.Text;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// DirectWrite-backed <see cref="IGlyphRasterizer"/> - see PHONE-TEXT-RASTER-PLAN.md's
    /// Stage 1. Lives under Platform/ per PHONE-APP-PLAN.md's rule that platform types (here,
    /// every `SharpDX.DirectWrite`/`SharpDX.Direct2D1` type) appear nowhere else - LabelModule
    /// only ever sees this through the portable <c>IGlyphRasterizer</c> seam.
    ///
    /// Everything here is the productionized shape of the S9 spike in
    /// <c>DirectWriteSpike.cs</c> (same Factory/FontFile/FontFace/GlyphRun/GlyphRunAnalysis
    /// pipeline, confirmed working on the emulator - 9.1-9.5/9.7 all PASS, ~0.045ms per whole-
    /// string rasterization) - not new, unproven API surface. Differences from the spike: real
    /// per-(face) FontFace caching instead of one-shot use, real bearing/advance extraction so
    /// callers get a usable <see cref="GlyphMask"/> rather than just preview bytes, and a real
    /// face-name -> bundled-TTF resolution table instead of one hard-coded path.
    /// </summary>
    public sealed class DirectWriteGlyphRasterizer : IGlyphRasterizer, IDisposable
    {
        // Real style face-name -> bundled TTF filename (Assets/Fonts/, all six added as Content
        // in the csproj). Matches PHONE-TEXT-RASTER-PLAN.md's "What the real style actually
        // needs" table exactly - these are the 6 real faces the bundled style.xml references
        // (Noto CJK/Thai/Tifinagh faces omitted, irrelevant for Czech maps).
        //
        // The plan's "Open gap: Inter Bold TTF not in the repo" turned out to be wrong once
        // more of the corpus was searched during the S9 samples work - a real "Inter Bold.ttf"
        // exists under hajveslezsku/z6/.../fonts/ (a different capture than the z16 one the
        // other 5 faces came from) and is bundled here directly. No synthetic-bold substitution
        // needed after all.
        private static readonly Dictionary<string, string> FaceFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Liberation Sans Narrow Bold", "LiberationSansNarrowBold.ttf" },
            { "Inter Regular", "InterRegular.ttf" },
            { "Inter Bold", "InterBold.ttf" },
            { "Inter Italic", "InterItalic.ttf" },
            { "Inter Bold Italic", "InterBoldItalic.ttf" },
            { "Tinos Bold Italic", "TinosBoldItalic.ttf" },
        };

        // Dominant real face by far (1475/~1800 label uses per the plan's measurement) - the
        // least-bad default for a face-name this table doesn't recognize, rather than throwing
        // and losing the label entirely.
        private const string FallbackFaceName = "Liberation Sans Narrow Bold";

        private readonly string _fontsRootPath; // e.g. Package.Current.InstalledLocation.Path + "\Assets\Fonts\"
        private readonly Action<string> _log;
        private readonly HashSet<string> _loggedSubstitutions = new HashSet<string>();
        private readonly Dictionary<string, SharpDX.DirectWrite.FontFace> _faces = new Dictionary<string, SharpDX.DirectWrite.FontFace>(StringComparer.OrdinalIgnoreCase);
        private SharpDX.DirectWrite.Factory _factory;

        /// <summary>Guards _loggedSubstitutions - see PHONE-LABEL-THREADING-PLAN.md's Stage 1.
        /// Rasterize (called from LabelSurface.Rebuild's background pass) and MeasureAdvance
        /// (called from LabelModule.Rebuild's UI-thread arbitration prep) both funnel through
        /// ResolveFace and can genuinely run concurrently on two different threads today -
        /// this was a real, unguarded HashSet.Add race, hit only when a label's FaceName isn't
        /// one of the 6 bundled faces (rare, but real data can contain it) and therefore easy
        /// to miss in testing. _faces itself does NOT need this lock: PreloadFaces (called
        /// once, single-threaded, from LabelModule.Initialize) populates every bundled face AND
        /// the fallback face up front, so ResolveFace's write path below is dead in normal
        /// operation afterwards - every resolvedName it can produce (a known face, or
        /// FallbackFaceName) is already in _faces by the time any concurrent access is
        /// possible, making concurrent reads of _faces safe without a lock.</summary>
        private readonly object _faceRasterLock = new object();

        public DirectWriteGlyphRasterizer(string fontsRootPath, Action<string> log)
        {
            _fontsRootPath = fontsRootPath;
            _log = log ?? (_ => { });
        }

        private SharpDX.DirectWrite.Factory Factory
        {
            get { return _factory ?? (_factory = new SharpDX.DirectWrite.Factory()); }
        }

        /// <summary>Forces every bundled face (FaceFiles' values, plus FallbackFaceName which
        /// is already one of them) to be resolved and cached RIGHT NOW, single-threaded - see
        /// _faceRasterLock's doc comment for why this is what makes _faces safe to read
        /// concurrently afterwards without its own lock. Must be called once, synchronously,
        /// from LabelModule.Initialize (UI thread, before either the background rasterization
        /// pass or a real Rebuild() can run) - calling it lazily on first use would defeat the
        /// whole point, since "first use" is exactly where the race could happen.</summary>
        public void PreloadFaces()
        {
            foreach (var faceName in FaceFiles.Keys)
                ResolveFace(faceName);
        }

        public GlyphMask Rasterize(string faceName, float size, char ch)
        {
            if (char.IsWhiteSpace(ch) || size <= 0) return GlyphMask.Empty;

            var face = ResolveFace(faceName);
            short glyphIndex = face.GetGlyphIndices(new[] { (int)ch })[0];
            if (glyphIndex == 0) return GlyphMask.Empty; // font has no glyph for this codepoint

            var designMetrics = face.GetDesignGlyphMetrics(new[] { glyphIndex }, false)[0];
            float scale = size / face.Metrics.DesignUnitsPerEm;
            float advance = designMetrics.AdvanceWidth * scale;

            var run = new SharpDX.DirectWrite.GlyphRun
            {
                FontFace = face,
                FontSize = size,
                Indices = new[] { glyphIndex },
                Advances = new[] { advance },
                Offsets = new[] { new SharpDX.DirectWrite.GlyphOffset() },
                IsSideways = false,
                BidiLevel = 0,
            };

            // Cleartype3x1 + Natural, averaged to grayscale - the combination S9.5 confirmed
            // actually produces intermediate (non-0/255) coverage values, i.e. real antialiasing,
            // not Aliased1x1's hard edges.
            using (var analysis = new SharpDX.DirectWrite.GlyphRunAnalysis(Factory, run, 1f,
                SharpDX.DirectWrite.RenderingMode.Natural, SharpDX.Direct2D1.MeasuringMode.Natural, 0f, 0f))
            {
                var bounds = analysis.GetAlphaTextureBounds(SharpDX.DirectWrite.TextureType.Cleartype3x1);
                int w = bounds.Right - bounds.Left;
                int h = bounds.Bottom - bounds.Top;
                if (w <= 0 || h <= 0) return GlyphMask.Empty;

                byte[] raw = new byte[w * h * 3];
                analysis.CreateAlphaTexture(SharpDX.DirectWrite.TextureType.Cleartype3x1, bounds, raw, raw.Length);

                byte[] coverage = new byte[w * h];
                for (int i = 0; i < coverage.Length; i++)
                {
                    int o = i * 3;
                    coverage[i] = (byte)((raw[o] + raw[o + 1] + raw[o + 2]) / 3);
                }

                // bounds are in pen-origin space (baseline at Y=0, Y increases downward) - see
                // GlyphMask's doc comment for the "positive BearingY is up" convention this
                // negation produces. Not currently consumed by MaskBlitter/LabelModule (both
                // still centre each mask geometrically on the arc-walked placement point, the
                // same convention the old per-glyph TextBlock+RotateTransform approach used) -
                // kept here for a future pass that wants true baseline-accurate placement.
                float bearingX = bounds.Left;
                float bearingY = -bounds.Top;
                return new GlyphMask(coverage, w, h, bearingX, bearingY, advance);
            }
        }

        public float MeasureAdvance(string faceName, float size, char prev, char ch)
        {
            var face = ResolveFace(faceName);
            float scale = size / face.Metrics.DesignUnitsPerEm;

            if (prev == '\0')
            {
                short[] one = face.GetGlyphIndices(new[] { (int)ch });
                if (one[0] == 0) return 0;
                return face.GetDesignGlyphMetrics(one, false)[0].AdvanceWidth * scale;
            }

            // DirectWrite's design-glyph-metrics path (used here, matching Rasterize's own
            // metrics source) doesn't apply pair kerning by itself - real shaping/kerning needs
            // DWRITE's text-analysis pipeline, which this project doesn't otherwise use. This
            // falls back to the target glyph's own design advance, same degrade path
            // LabelModule's existing (XAML-measurement-based) MeasureAdvance already takes when
            // ITS pair probe comes out non-positive - not a regression, the established fallback
            // for this exact "no kerning data available" case.
            short[] pair = face.GetGlyphIndices(new[] { (int)prev, (int)ch });
            if (pair[1] == 0) return 0;
            return face.GetDesignGlyphMetrics(pair, false)[1].AdvanceWidth * scale;
        }

        private SharpDX.DirectWrite.FontFace ResolveFace(string faceName)
        {
            string resolvedName = faceName;
            string fileName;
            if (string.IsNullOrEmpty(faceName) || !FaceFiles.TryGetValue(faceName, out fileName))
            {
                resolvedName = FallbackFaceName;
                fileName = FaceFiles[FallbackFaceName];
                // Log once per distinct missing name, not once per glyph - a road with 200
                // repeat instances of the same unresolved face would otherwise flood the log.
                // Locked - see _faceRasterLock's doc comment, this is the one real
                // concurrent-mutation path left once PreloadFaces has run.
                bool shouldLog;
                lock (_faceRasterLock) shouldLog = _loggedSubstitutions.Add(faceName ?? "(null)");
                if (shouldLog)
                    _log("[DirectWriteGlyphRasterizer] face \"" + (faceName ?? "(null)") + "\" not bundled - substituting \"" + FallbackFaceName + "\"");
            }

            SharpDX.DirectWrite.FontFace face;
            if (_faces.TryGetValue(resolvedName, out face)) return face;

            // Reachable only if PreloadFaces hasn't run yet (a caller bypassing
            // LabelModule.Initialize's contract) or FaceFiles/FallbackFaceName ever go out of
            // sync - not expected in normal operation, see PreloadFaces' doc comment. Locked
            // anyway: cheap insurance against the exact _faces race this method exists to avoid,
            // for a path that's supposed to be provably dead rather than merely unlikely.
            lock (_faceRasterLock)
            {
                if (_faces.TryGetValue(resolvedName, out face)) return face; // re-check under lock

                string path = _fontsRootPath + fileName;
                using (var fontFile = new SharpDX.DirectWrite.FontFile(Factory, path))
                {
                    SharpDX.Mathematics.Interop.RawBool isSupported;
                    SharpDX.DirectWrite.FontFileType fileType;
                    SharpDX.DirectWrite.FontFaceType faceType;
                    int numberOfFaces;
                    fontFile.Analyze(out isSupported, out fileType, out faceType, out numberOfFaces);
                    if (!isSupported) throw new InvalidOperationException("DirectWriteGlyphRasterizer: unsupported font file " + path);

                    face = new SharpDX.DirectWrite.FontFace(Factory, faceType, new[] { fontFile }, 0, SharpDX.DirectWrite.FontSimulations.None);
                }

                _faces[resolvedName] = face;
                return face;
            }
        }

        public void Dispose()
        {
            foreach (var face in _faces.Values) face.Dispose();
            _faces.Clear();
            if (_factory != null) { _factory.Dispose(); _factory = null; }
        }
    }
}
