using System;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Map
{
    /// <summary>
    /// Mutable pan/zoom state, normalized Web Mercator center - same convention as the desktop
    /// TestApp's _centerX/_centerY (see MainWindow.xaml.cs's CenterOnGps). MapView owns the
    /// only writable instance; modules only ever see it through the read-only
    /// IMapViewTransform view.
    /// </summary>
    public sealed class MapViewTransform : IMapViewTransform
    {
        public const int TileSize = 256;
        private const int MinZoom = 1;
        private const int MaxZoom = 20;

        private double _centerX;
        private double _centerY;
        private int _zoom = 17;
        private double _viewportWidth;
        private double _viewportHeight;
        private double _rotationDegrees;

        // Loaded from the "set once, forget" preference SettingsPage writes - see
        // Core/TileScaleSettings.cs's doc comment for why this reads from storage instead of a
        // live bus message. Falls back to TileScaleSettings.DefaultScale (1.5) on first run.
        private double _tileRenderScale = TileScaleSettings.Load();

        public MapViewState Current => new MapViewState
        {
            Zoom = _zoom,
            CenterX = _centerX,
            CenterY = _centerY,
            ViewportWidth = _viewportWidth,
            ViewportHeight = _viewportHeight,
            RotationDegrees = _rotationDegrees,
            TileRenderScale = _tileRenderScale,
            DisplayScale = _displayScale,
        };

        /// <summary>Pushed in by MapView, which owns the DisplayInformation subscription - see
        /// MapViewState.DisplayScale for what it's for. Defaults to 1.0 so a transform that is
        /// never told (Br4Decoder, tests) behaves as if DIPs and physical pixels coincide.</summary>
        private double _displayScale = 1.0;

        public void SetDisplayScale(double scale)
        {
            _displayScale = scale > 0 ? scale : 1.0;
        }

        /// <summary>Clamped to the three real levels the UI offers - see
        /// PHONE-TILE-SCALE-PLAN.md Design §2 ("reject/round anything else"). Any other value
        /// snaps to the nearest of the three rather than being silently accepted, so a future
        /// caller can't drift the render cache into an untested scale.</summary>
        public void SetTileRenderScale(double scale)
        {
            double[] allowed = { 1.0, 1.5, 2.0 };
            double best = allowed[0];
            double bestDelta = Math.Abs(scale - best);
            foreach (var a in allowed)
            {
                double delta = Math.Abs(scale - a);
                if (delta < bestDelta) { best = a; bestDelta = delta; }
            }
            _tileRenderScale = best;
        }

        public void CenterOnGps(double latitude, double longitude, int zoom)
        {
            _centerX = (longitude + 180.0) / 360.0;
            double sinLat = Math.Sin(latitude * Math.PI / 180.0);
            _centerY = 0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI);
            _zoom = Clamp(zoom, MinZoom, MaxZoom);
        }

        /// <summary>Exact inverse of CenterOnGps' own projection, for anything that needs the
        /// current center back in real-world degrees rather than normalized Mercator units -
        /// ViewStateSettings' persistence is the first caller (see its doc comment for why it
        /// stores lat/lon rather than centerX/centerY).
        ///
        /// Derivation, so the two stay verifiably in sync: CenterOnGps computes
        /// centerY = 0.5 - log((1+sin)/(1-sin))/(4pi), and log((1+s)/(1-s))/2 is atanh(s), so
        /// that is centerY = 0.5 - atanh(sin lat)/(2pi). Inverting:
        /// sin lat = tanh((0.5 - centerY) * 2pi), hence the Asin(Tanh(...)) below.</summary>
        public void GetCenterLatLon(out double latitude, out double longitude)
        {
            longitude = _centerX * 360.0 - 180.0;
            latitude = Math.Asin(Math.Tanh((0.5 - _centerY) * 2.0 * Math.PI)) * 180.0 / Math.PI;
        }

        public void SetViewportSize(double width, double height)
        {
            _viewportWidth = width;
            _viewportHeight = height;
        }

        /// <summary>Stage 5 (br4-research/PHONE-ROTATION-PLAN.md) - the one entry point the real
        /// two-finger gesture drives, called once per ManipulationDelta tick. Combines a screen-
        /// space pivot rotation with a screen-space translation into ONE consistent center/
        /// rotation update - NOT two independent steps (rotate in place, then pan separately),
        /// because rotating around a pivot that ISN'T the view center also shifts what map point
        /// ends up at the view center; doing those as two separate calls would double-count (or
        /// miss) that shift. This is "the trickiest math in the whole plan" the plan document
        /// flagged - derived by requiring the new (center', rotation') screen-mapping to
        /// represent the EXACT SAME rigid transform of every map point that "rotate the CURRENT
        /// screen content by deltaRotationDegrees around (pivotScreenX,pivotScreenY), then
        /// translate it by (dx,dy)" does; see the derivation this docstring summarizes below.
        ///
        /// Every module's screen mapping is screen(P) = VC + R(θ)·(P - C), VC = viewport center
        /// (screen space, constant), C = current view center in ABSOLUTE map-pixel space
        /// (centerX*mapSize, centerY*mapSize), θ = current rotation - the same convention
        /// RendererModule/LabelModule already use (RotateAroundViewportCenter, RepositionCanvas).
        /// Requiring VC + R(θ')·(P - C') == pivot + R(dθ)·(screen(P) - pivot) + (dx,dy) for every
        /// P and solving for (C', θ') gives:
        ///   θ' = θ + dθ
        ///   C' = C + R(-θ')·[(I - R(dθ))·(VC - pivot) - (dx, dy)]
        /// Sanity-checked against two already-implemented, already-verified special cases before
        /// relying on it: dθ=0 (no rotation delta) collapses this EXACTLY to the pan-under-
        /// rotation fix this replaces (R(-θ')·(-(dx,dy)), i.e. the same "rotate the screen delta
        /// by -θ before applying" formula); dθ≠0 with pivot=VC (rotating exactly at the viewport
        /// center, matching the desktop TestApp's fixed-center rotation) collapses the bracket's
        /// (VC-pivot) term to zero, leaving C' = C - so rotating about the view center never
        /// shifts it, exactly as expected.
        ///
        /// Sign/units notes still flagged from the plan, unverified until tested on-device:
        /// WinRT's ManipulationDelta.Rotation is documented as degrees, positive = clockwise,
        /// which is the SAME convention this whole rotation feature already uses everywhere
        /// (RotateTransform.Angle, RotateAroundViewportCenter, RotateBy) - so deltaRotationDegrees
        /// is used AS-IS below, un-negated, on that assumption.</summary>
        public void RotateAndPanBy(double pivotScreenX, double pivotScreenY, double deltaRotationDegrees, double dx, double dy)
        {
            // TileSize*_tileRenderScale, not bare TileSize - dx/dy are real on-screen pixel
            // deltas from touch input, and a tile now occupies TileSize*_tileRenderScale
            // screen pixels per world tile-unit, so the world-pixel-per-screen-pixel ratio
            // this pan math relies on has to reflect that (PHONE-TILE-SCALE-PLAN.md Design §2).
            double mapSize = TileSize * _tileRenderScale * Math.Pow(2, _zoom);
            double centerPx = _centerX * mapSize;
            double centerPy = _centerY * mapSize;

            double newRotation = NormalizeDegrees(_rotationDegrees + deltaRotationDegrees);

            double vcX = _viewportWidth / 2.0;
            double vcY = _viewportHeight / 2.0;

            // (I - R(dθ))·(VC - pivot) - (dx, dy)
            double vmpX = vcX - pivotScreenX, vmpY = vcY - pivotScreenY;
            double rVmpX, rVmpY;
            Rotate(vmpX, vmpY, deltaRotationDegrees, out rVmpX, out rVmpY);
            double bracketX = (vmpX - rVmpX) - dx;
            double bracketY = (vmpY - rVmpY) - dy;

            // R(-θ')·bracket
            double shiftX, shiftY;
            Rotate(bracketX, bracketY, -newRotation, out shiftX, out shiftY);

            double newCenterPx = centerPx + shiftX;
            double newCenterPy = centerPy + shiftY;

            _rotationDegrees = newRotation;
            _centerX = newCenterPx / mapSize;
            _centerY = newCenterPy / mapSize;
        }

        /// <summary>Same rotation matrix/sign convention as LabelModule's RotateVector - positive
        /// degrees = clockwise on screen, matching XAML's RotateTransform.</summary>
        private static void Rotate(double x, double y, double degrees, out double rotatedX, out double rotatedY)
        {
            if (degrees == 0)
            {
                rotatedX = x;
                rotatedY = y;
                return;
            }

            double rad = degrees * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            rotatedX = x * cos - y * sin;
            rotatedY = x * sin + y * cos;
        }

        public void ZoomBy(int delta)
        {
            _zoom = Clamp(_zoom + delta, MinZoom, MaxZoom);
        }

        /// <summary>Stage 2 (gesture-free) entry point - the temporary debug buttons only.
        /// Rotates in place around the view center; does not touch _centerX/_centerY (matches
        /// RotateAndPanBy's own pivot=viewport-center special case, see its doc comment).</summary>
        public void RotateBy(double deltaDegrees)
        {
            _rotationDegrees = NormalizeDegrees(_rotationDegrees + deltaDegrees);
        }

        /// <summary>Absolute counterpart to RotateBy, for auto-rotate (follow the path's heading),
        /// which knows the angle it WANTS rather than a delta. Rotates about the view center, so
        /// like RotateBy it never shifts _centerX/_centerY.</summary>
        public void SetRotation(double degrees)
        {
            _rotationDegrees = NormalizeDegrees(degrees);
        }

        /// <summary>Centre on a fix, but place it at a given SCREEN position rather than at the
        /// viewport centre - so navigation can sit the user two-thirds down the visible map and
        /// show more of the route ahead.
        ///
        /// Derivation: the projection is screen = VC + R(θ)·(P - C) for map point P and centre C.
        /// Requiring the fix to land at `anchor` gives R(θ)·(fix - C) = anchor - VC, hence
        /// C = fix - R(-θ)·(anchor - VC). Rotation matters: with the map rotated, "move the centre
        /// down-screen" is not "move the centre south". Passing anchor == VC reduces to plain
        /// CenterOnGps, which is the sanity check for the sign.</summary>
        public void CenterOnGpsAtScreenPoint(double latitude, double longitude, int zoom,
            double anchorScreenX, double anchorScreenY)
        {
            CenterOnGps(latitude, longitude, zoom);
            if (_viewportWidth <= 0 || _viewportHeight <= 0) return;

            double mapSize = TileSize * _tileRenderScale * Math.Pow(2, _zoom);
            double offsetX = anchorScreenX - _viewportWidth / 2.0;
            double offsetY = anchorScreenY - _viewportHeight / 2.0;

            double rotatedX, rotatedY;
            Rotate(offsetX, offsetY, -_rotationDegrees, out rotatedX, out rotatedY);

            _centerX -= rotatedX / mapSize;
            _centerY -= rotatedY / mapSize;
        }

        public void ResetRotation()
        {
            _rotationDegrees = 0;
        }

        private static double NormalizeDegrees(double degrees)
        {
            double d = degrees % 360.0;
            return d < 0 ? d + 360.0 : d;
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
