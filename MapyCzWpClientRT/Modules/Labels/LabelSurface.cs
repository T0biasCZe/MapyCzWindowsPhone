using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime; // IBuffer.AsStream() extension - same gap hit twice before in this project (RTImageDecoder, RendererModule)
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using MapRender.Perf;
using MapRender.Raster;
using MapRender.Text;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Modules.Labels
{
    /// <summary>One glyph blit, already resolved to a screen-space (canvas-local) position and
    /// rotation - see PHONE-TEXT-RASTER-PLAN.md's Stage 2/3. Deliberately dumb/flat: halo is
    /// expanded into its own N separate commands by the caller (LabelModule.AppendGlyphCommands,
    /// same N-offset-copies technique the old TextBlock path used - see the plan's Stage 2
    /// "Halo" note on why that's fine to keep for now), so this struct and LabelSurface itself
    /// don't need to know halo is a concept at all.</summary>
    internal struct GlyphBlitCommand
    {
        public string FaceName;
        public float Size;
        public char Ch;
        public double CenterX, CenterY; // canvas-local pen-ADVANCE-BOX center, same space as GlyphPlacement/Pending.Left-Top
        public float AdvanceWidth;       // the arc-walk's own advance for this glyph - see ComputeGlyphMaskCenter
        public float RotationRadians;
        public uint ColorArgb;
    }

    /// <summary>
    /// Stage 3 - one bitmap surface for all curved (Line-kind) labels, rasterized off the UI
    /// thread. See PHONE-TEXT-RASTER-PLAN.md's Stage 3.
    ///
    /// <see cref="DisplayedWorldOriginX"/>/<see cref="DisplayedWorldOriginY"/> record the
    /// ABSOLUTE (Web-Mercator-pixel) map position the CURRENTLY DISPLAYED bitmap's pixel (0,0)
    /// represents - not the canvas-local position at the moment it was rasterized. LabelModule
    /// uses this to reposition <see cref="Visual"/> via its own RenderTransform, recomputed
    /// fresh against the CURRENT view on every pan tick (see LabelModule.RepositionOverlaysNow)
    /// - the same "recompute live, don't trust a value captured earlier" pattern
    /// RendererModule.DisplayTile already uses for tiles. This is what makes a rebuild's
    /// (possibly long, since it's a background rasterization) in-flight window safe to pan
    /// through: whatever bitmap is CURRENTLY on screen keeps tracking the live view correctly
    /// the whole time, right up until a newer bitmap actually replaces it.
    ///
    /// Keeps the same off-tree-swap discipline the XAML point-label path already established
    /// (BeginIncrementalDraw's doc comment): the OLD bitmap stays on <see cref="Visual"/> for
    /// the whole rasterization pass, swapped for the new one in a single UI-thread step at the
    /// end - never a visible blank gap while curved labels are being redrawn.
    /// </summary>
    internal sealed class LabelSurface
    {
        /// <summary>The one Image this whole class manages - added to LabelModule's canvas ONCE
        /// (in CreateLayerVisual) and never removed; only its Source (and RenderTransform, set
        /// externally by LabelModule) change. Canvas.Left/Top are never used - see the class
        /// doc comment; RenderTransform alone carries the whole screen position.</summary>
        public readonly Image Visual;

        /// <summary>The absolute map-pixel position <see cref="Visual"/>'s CURRENTLY DISPLAYED
        /// bitmap's pixel (0,0) represents. Only valid once <see cref="HasContent"/> is true.</summary>
        public double DisplayedWorldOriginX { get; private set; }
        public double DisplayedWorldOriginY { get; private set; }

        /// <summary>bufferOriginX/Y this rebuild was rasterized with - i.e. -DrawMargin, the
        /// CONSTANT (rotation-independent) shift between buffer-pixel space and screen space AT
        /// BUILD TIME (see Rebuild's own doc comment: buffer column `px` <=> screen X = `px -
        /// bufferOriginX`... sign follows Rebuild's `penX = cmd.CenterX - bufferOriginX`).
        /// Tracked SEPARATELY from DisplayedWorldOriginX/Y (rather than left folded into it, as
        /// it effectively was before this was split out) because the two behave completely
        /// differently under rotation: DisplayedWorldOriginX/Y is a GLOBAL map-pixel address
        /// that the live pan-delta calculation in LabelModule.RepositionOverlaysNow needs to
        /// ROTATE (it moves the buffer as a rigid block, tracking where the map itself is); this
        /// margin is a pure buffer-LAYOUT artifact (glyphs were rasterized starting DrawMargin
        /// pixels into the buffer so overscan content has room) that must stay a CONSTANT,
        /// unrotated offset regardless of heading - rotating it too was a real, shipped bug (see
        /// PHONE-ROTATION-PLAN.md's "third bug" write-up): every curved label ended up offset by
        /// a rotation-dependent amount OF THE OVERSCAN MARGIN ITSELF (hundreds of pixels wide),
        /// while point labels - which have no such buffer indirection, drawn straight to
        /// Canvas.Left/Top - were unaffected. That's exactly why only road names drifted.</summary>
        public double DisplayedBufferOriginX { get; private set; }
        public double DisplayedBufferOriginY { get; private set; }

        /// <summary>Rotation the CURRENTLY DISPLAYED bitmap's glyph positions were computed
        /// for - see LabelModule.RepositionOverlaysNow's rigid-body-rotate term.</summary>
        public double DisplayedRotationDegrees { get; private set; }

        public bool HasContent { get; private set; }

        /// <summary>Guards a slow/late-finishing rebuild from clobbering a newer one that
        /// started after it - same "only the latest in-flight result wins" shape as
        /// RendererModule's per-tile async loads, applied here to the one surface as a whole
        /// rather than per-tile.</summary>
        private int _generation;

        public LabelSurface()
        {
            Visual = new Image { Stretch = Stretch.None, IsHitTestVisible = false };
        }

        /// <summary>Starts a rebuild: rasterizes every command in <paramref name="commands"/>
        /// into a fresh <see cref="PixelBuffer"/> on a background thread, then marshals only the
        /// final pixel upload back to the UI thread. <paramref name="bufferOriginX"/>/Y is
        /// canvas-local (relative to the rebuild's own startX/startY, used ONLY to convert each
        /// command's canvas-local CenterX/Y into buffer-pixel indices - the commands themselves
        /// stay in the same canvas-local space GlyphPlacement/Pending already use).
        /// <paramref name="worldOriginX"/>/Y is the ABSOLUTE map-pixel position that same
        /// buffer-pixel(0,0) represents (i.e. startX + bufferOriginX) - this is what gets
        /// recorded as <see cref="DisplayedWorldOriginX"/> once the upload lands, for later live
        /// repositioning. <paramref name="rotationDegrees"/> is the map heading every glyph
        /// command's position/angle was already computed against - recorded as
        /// <see cref="DisplayedRotationDegrees"/>, purely for LabelModule's own rigid-body-
        /// rotate-while-stale bookkeeping; this class does nothing else with it.
        /// <paramref name="atlas"/> is shared across rebuilds (owned by
        /// LabelModule) - a cold glyph gets rasterized here, off the UI thread, and stays cached
        /// for every subsequent rebuild that reuses it.</summary>
        public void Rebuild(int width, int height, double bufferOriginX, double bufferOriginY,
            double worldOriginX, double worldOriginY, double rotationDegrees,
            List<GlyphBlitCommand> commands, GlyphAtlas atlas,
            IBackgroundRunner background, IDispatcher ui, ILog log, string moduleId,
            Action<long, int> onComplete)
        {
            int generation = ++_generation;
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);

            background.Run("LabelSurface.Rebuild", () =>
            {
                var sw = Stopwatch.StartNew();
                var buffer = new PixelBuffer(w, h);
                int blitCount = 0;

                foreach (var cmd in commands)
                {
                    GlyphMask mask = atlas.Get(cmd.FaceName, cmd.Size, cmd.Ch); // hit/miss timing: GlyphAtlas itself, via PerfCounters
                    if (mask.Width <= 0 || mask.Height <= 0) continue;

                    double penX = cmd.CenterX - bufferOriginX;
                    double penY = cmd.CenterY - bufferOriginY;
                    Vec2 center = ComputeGlyphMaskCenter(mask, penX, penY, cmd.AdvanceWidth, cmd.RotationRadians);
                    using (PerfCounters.Time("Labels/CurvedRaster/Blit", onUiThread: false))
                        MaskBlitter.BlitMask(buffer, mask, center, cmd.RotationRadians, cmd.ColorArgb);
                    blitCount++;
                }
                sw.Stop();
                PerfCounters.Record("Labels/CurvedRaster (total)", sw.ElapsedTicks, onUiThread: false);

                ui.RunOnUiThread(() =>
                {
                    if (generation != _generation) return; // superseded - a newer rebuild already started or finished
                    UploadToUi(buffer, w, h, worldOriginX, worldOriginY, bufferOriginX, bufferOriginY, rotationDegrees);
                    onComplete?.Invoke(sw.ElapsedMilliseconds, blitCount);
                });
            },
            ex => log.Error(moduleId, "LabelSurface rasterization failed", ex));
        }

        /// <summary>Converts a glyph placement (pen-ADVANCE-BOX center + rotation) into where
        /// the RASTERIZED MASK's own geometric center should actually be blitted - i.e.
        /// compensates for the mask's bearing (its ink doesn't start exactly at the pen origin,
        /// and different glyphs have different ink widths/heights within the same advance box).
        ///
        /// Skipping this and just centering the raw mask pixels at the placement point (what an
        /// earlier version of this did) visibly breaks spacing: a narrow glyph like "í" or "t"
        /// ends up positioned as if it were as wide as its own advance box, drifting relative to
        /// its true pen position character by character, and a tall accented glyph like "š"
        /// (extra ink above the x-height for the caron) ends up vertically offset relative to
        /// plain glyphs on the same baseline, since its ink bounding box's own center sits
        /// higher. Both were real reported symptoms ("o too close to t... í too far... š one or
        /// two pixels too low").</summary>
        private static Vec2 ComputeGlyphMaskCenter(GlyphMask mask, double penCenterX, double penCenterY, float advanceWidth, float rotationRadians)
        {
            // Local (unrotated) offset from the pen-advance-box CENTER (penCenterX/Y - what
            // BuildCurvedInstance actually placed) to the mask's own geometric center:
            //   - the advance box spans [-advanceWidth/2, +advanceWidth/2] locally, so its LEFT
            //     edge (the true pen origin) is at -advanceWidth/2;
            //   - the mask's ink starts BearingX further right of that pen origin and is
            //     mask.Width wide, so its own center is BearingX + mask.Width/2 further right;
            //   - vertically, BearingY (positive = up from baseline, see GlyphMask's doc
            //     comment) places the mask's TOP mask.Height above the baseline; local Y
            //     increases downward (screen convention), so the mask's own vertical center is
            //     (mask.Height/2 - BearingY) below the baseline - negative (above it) for most
            //     glyphs, since BearingY is normally larger than half the mask's own height.
            double localX = -advanceWidth / 2.0 + mask.BearingX + mask.Width / 2.0;
            double localY = mask.Height / 2.0 - mask.BearingY;

            double cos = Math.Cos(rotationRadians), sin = Math.Sin(rotationRadians);
            // Same forward-rotation convention as SpriteBlitter/MaskBlitter: destOffset = Rot(theta)*localOffset.
            double dx = localX * cos - localY * sin;
            double dy = localX * sin + localY * cos;

            return new Vec2((float)(penCenterX + dx), (float)(penCenterY + dy));
        }

        /// <summary>UI-thread-only: WriteableBitmap must be constructed on the UI thread on this
        /// host (same constraint S5's spike confirmed) - this is the ENTIRE UI-thread cost of a
        /// curved-label rebuild, one pixel upload instead of thousands of TextBlock
        /// constructions. Canvas.Left/Top are deliberately left untouched (always default 0,0) -
        /// see the class doc comment: RenderTransform, set externally by LabelModule against
        /// DisplayedWorldOriginX/Y, carries the entire screen position instead.</summary>
        private void UploadToUi(PixelBuffer buffer, int width, int height, double worldOriginX, double worldOriginY,
            double bufferOriginX, double bufferOriginY, double rotationDegrees)
        {
            WriteableBitmap wb;
            using (PerfCounters.Time("Labels/CurvedRaster/Upload", onUiThread: true))
            {
                wb = new WriteableBitmap(width, height);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    // PixelBuffer.Pixels is already premultiplied 0xAARRGGBB int[] - a raw
                    // BlockCopy reproduces the BGRA byte order WriteableBitmap wants because of
                    // little-endian layout, exactly the same trick RendererModule.DisplayTile
                    // already relies on for tile bitmaps.
                    var bytes = new byte[buffer.Pixels.Length * 4];
                    Buffer.BlockCopy(buffer.Pixels, 0, bytes, 0, bytes.Length);
                    stream.Write(bytes, 0, bytes.Length);
                }
                wb.Invalidate();
            }

            Visual.Source = wb;
            Visual.Width = width;
            Visual.Height = height;
            DisplayedWorldOriginX = worldOriginX;
            DisplayedWorldOriginY = worldOriginY;
            DisplayedBufferOriginX = bufferOriginX;
            DisplayedBufferOriginY = bufferOriginY;
            DisplayedRotationDegrees = rotationDegrees;
            HasContent = true;
        }
    }
}
