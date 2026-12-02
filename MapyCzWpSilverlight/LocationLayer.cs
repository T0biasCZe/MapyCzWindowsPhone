using System;
using System.Collections.Generic;
using System.Diagnostics;
using MapRender.Gps;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpSilverlight
{
    /// <summary>
    /// The "you are here" marker for the embeddable map: a location dot, a ring showing the GPS accuracy and, when the host supplies a compass heading, an arrow
    /// pointing the way the device faces - the same picture the WinRT app's GpsMarkerModule draws (same sprites, same colours, same thresholds), but fed by the
    /// HOST instead of reading sensors itself: a host that already reads the GPS (the ski tracker does, in its own background mode) just calls
    /// <see cref="Update"/> with every fix and <see cref="SetHeading"/> with compass readings.
    ///
    /// The position is smoothed like in the WinRT app (MapRender.Gps.GpsSmoother: the receiver gives a fix about once a second, the dot glides between them
    /// and coasts a moment after the last one); the smoother is evaluated once per frame on the render thread, so no timers are needed. The raw fix stays the
    /// truth for the accuracy ring. No update for <see cref="StaleAfterSeconds"/> turns the dot grey.
    ///
    /// Threading: <see cref="Update"/>, <see cref="SetHeading"/>, <see cref="Clear"/> from any thread; <see cref="Advance"/>, <see cref="Draw"/> and the overlay writes on the
    /// render thread only (the OverlayModel is not thread-safe).
    /// </summary>
    internal sealed class LocationLayer
    {
        private const string MarkerSet = "gps", AccuracySet = "gps-accuracy";
        private const string LiveC = "gps-live-c", StaleC = "gps-stale-c", RedC = "gps-red-c", PurpleC = "gps-purple-c", LiveP = "gps-live-p", StaleP = "gps-stale-p";

        // Glyph geometry measured from the PNGs: the compass art is 38x57 (arrow above the dot, dot centre at (19, 34)); the plain art is 38x38.
        private const float CompassAnchorX = 19, CompassAnchorY = 34, PlainAnchorX = 19, PlainAnchorY = 19;

        private const double AccuracyWarnMeters = 200, AccuracyBadMeters = 400;
        private const int RingSegments = 64;
        private const double MetersPerDegreeLat = 111320.0;
        public const double StaleAfterSeconds = 10;
        private const double IdleAfterSeconds = 2.5;           // the smoother coasts for at most this long after the last fix
        private const double ClockReanchorSeconds = 2.0;
        private static readonly DateTime FixEpoch = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly object _lock = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly GpsSmoother _smoother = new GpsSmoother();

        // ---- fed by the host (under _lock) ----
        private bool _hasFix;
        private double _lat, _lon, _accuracy;
        private DateTimeOffset _lastTimestamp;
        private double _speed = -1, _course = -1;
        private double _lastFixSec, _fixClockOffset;
        private bool _hasOffset, _hasSmootherFix;
        private long _lastFixMs;
        private bool _hasHeading;
        private double _heading;
        private CompassQuality _quality = CompassQuality.Unknown;
        private bool _smoothing = true;
        private int _version;                                    // bumped by every host call: tells Draw something changed

        // ---- per frame (render thread; read by the follow step) ----
        private double _drawLat, _drawLon, _drawBearing;
        private bool _drawValid, _drawHasBearing, _animating;

        // ---- what is currently on the overlay model (render thread) ----
        private int _drawnVersion = -1;
        private double _shownLat = double.NaN, _shownLon = double.NaN, _shownRotationView = double.NaN;
        private bool _shownStale;
        private int _ringZoom = -1;
        private double _ringViewW, _ringViewH;
        private bool _spritesRequested;

        public bool Smoothing
        {
            get { lock (_lock) return _smoothing; }
            set { lock (_lock) { _smoothing = value; _smoother.Reset(); _hasSmootherFix = false; _version++; } }
        }

        public bool HasFix { get { lock (_lock) return _hasFix; } }

        /// <summary>A fix. <paramref name="timestamp"/> is when the receiver measured it (Geocoordinate.Timestamp); null = now. A repeat of the same timestamp is ignored.
        /// Speed (m/s) and course (degrees clockwise from north) are negative when the receiver gave none.</summary>
        public void Update(double lat, double lon, double accuracyMeters, double speedMps, double courseDegrees, DateTimeOffset? timestamp)
        {
            lock (_lock)
            {
                DateTimeOffset ts = timestamp ?? DateTimeOffset.UtcNow;
                if (_hasFix && ts == _lastTimestamp) return;
                _lastTimestamp = ts;
                _lat = lat;
                _lon = lon;
                _accuracy = accuracyMeters;
                _speed = speedMps;
                _course = courseDegrees;
                _hasFix = true;
                _lastFixMs = _clock.ElapsedMilliseconds;
                _version++;

                // Two clocks (see the WinRT GpsSmoothingModule): fix SPACING comes from the receiver's timestamps, sampling from the monotonic stopwatch; one offset
                // reconciles them and is re-anchored when they drift apart (a clock step).
                double arrival = _clock.Elapsed.TotalSeconds;
                double fixSec = (ts.UtcDateTime - FixEpoch).TotalSeconds;
                if (!_hasOffset || Math.Abs(arrival - (fixSec + _fixClockOffset)) > ClockReanchorSeconds)
                {
                    _fixClockOffset = arrival - fixSec;
                    _hasOffset = true;
                    _smoother.Reset();
                    _hasSmootherFix = false;
                }
                double now = fixSec + _fixClockOffset;
                if (_hasSmootherFix && now - _lastFixSec > IdleAfterSeconds) _smoother.Reset();
                if (_hasSmootherFix && now <= _lastFixSec) return;       // out of order: nothing new for the smoother
                _lastFixSec = now;
                _hasSmootherFix = true;
                _smoother.AddFix(now, lat, lon, speedMps, courseDegrees);
            }
        }

        /// <summary>Compass heading of the device (degrees clockwise from north, true north when the host has it) and how far the magnetometer can be trusted. The first call
        /// switches the marker to the glyph with the heading arrow.</summary>
        public void SetHeading(double degrees, CompassQuality quality)
        {
            lock (_lock)
            {
                _heading = degrees;
                _hasHeading = true;
                _quality = quality;
                _version++;
            }
        }

        /// <summary>The position is unknown (location switched off): marker and ring disappear; the next fix starts a fresh track.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                _hasFix = false;
                _hasSmootherFix = false;
                _hasOffset = false;
                _smoother.Reset();
                _version++;
            }
        }

        // ---- render thread ----

        /// <summary>Loads the six glyphs once; each is defined on the overlay model from the render thread (<paramref name="post"/>).</summary>
        public void EnsureSprites(OverlayModel model, Action<Action> post)
        {
            if (_spritesRequested) return;
            _spritesRequested = true;
            Load(model, post, LiveC, "GpsPoint.png", CompassAnchorX, CompassAnchorY);
            Load(model, post, StaleC, "GpsPointGray.png", CompassAnchorX, CompassAnchorY);
            Load(model, post, RedC, "GpsPointRed.png", CompassAnchorX, CompassAnchorY);
            Load(model, post, PurpleC, "GpsPointPurple.png", CompassAnchorX, CompassAnchorY);
            Load(model, post, LiveP, "GpsPointNoCompass.png", PlainAnchorX, PlainAnchorY);
            Load(model, post, StaleP, "GpsPointGrayNoCompass.png", PlainAnchorX, PlainAnchorY);
        }

        private static async void Load(OverlayModel model, Action<Action> post, string id, string file, float ax, float ay)
        {
            MapRender.Raster.SpriteImage image = await AssetImages.LoadAsync("ms-appx:///Assets/GpsGlyph/" + file);
            if (image == null) return;
            post(() =>
            {
                model.DefineTexture(new OverlayTexture { Id = id, Width = image.Width, Height = image.Height, Argb = image.Pixels, AnchorX = ax, AnchorY = ay });
            });
        }

        /// <summary>Evaluates the smoother for this frame. Returns the position the dot is drawn at (and the direction of travel when the smoother has one).</summary>
        public bool Advance(out double lat, out double lon, out double bearing, out bool hasBearing)
        {
            lock (_lock)
            {
                _drawValid = false;
                _animating = false;
                if (_hasFix)
                {
                    double now = _clock.Elapsed.TotalSeconds;
                    SmoothedPosition p;
                    if (_smoothing && _hasSmootherFix && _smoother.TryGetPosition(now, out p))
                    {
                        _drawLat = p.Lat;
                        _drawLon = p.Lon;
                        _drawBearing = p.BearingDegrees;
                        _drawHasBearing = p.HasBearing;
                        _animating = now - _lastFixSec <= IdleAfterSeconds;
                    }
                    else
                    {
                        _drawLat = _lat;
                        _drawLon = _lon;
                        _drawBearing = _course;
                        _drawHasBearing = _course >= 0;
                    }
                    _drawValid = true;
                }
                lat = _drawLat;
                lon = _drawLon;
                bearing = _drawBearing;
                hasBearing = _drawHasBearing;
                return _drawValid;
            }
        }

        /// <summary>True while the dot is still moving between fixes (the map keeps a lively frame rate then).</summary>
        public bool Animating { get { lock (_lock) return _animating; } }

        /// <summary>Writes the marker and the ring to the overlay model when something changed. Render thread.</summary>
        public void Draw(OverlayModel overlays, MapViewState view)
        {
            bool hasFix, hasHeading, stale, valid;
            double lat, lon, accuracy, rawLat, rawLon, heading;
            CompassQuality quality;
            int version;
            lock (_lock)
            {
                hasFix = _hasFix;
                hasHeading = _hasHeading;
                heading = _heading;
                quality = _quality;
                accuracy = _accuracy;
                rawLat = _lat;
                rawLon = _lon;
                version = _version;
                valid = _drawValid;
                lat = _drawLat;
                lon = _drawLon;
                stale = hasFix && (_clock.ElapsedMilliseconds - _lastFixMs) >= StaleAfterSeconds * 1000.0;
            }

            if (!hasFix || !valid)
            {
                if (_drawnVersion != -2)
                {
                    overlays.RemoveMarkers(MarkerSet);
                    overlays.RemoveLines(AccuracySet);
                    _drawnVersion = -2;
                    _shownLat = _shownLon = double.NaN;
                    _ringZoom = -1;
                }
                return;
            }

            bool moved = lat != _shownLat || lon != _shownLon;
            bool rotated = view.RotationDegrees != _shownRotationView;
            if (moved || rotated || stale != _shownStale || version != _drawnVersion)
            {
                bool compass = hasHeading;
                string texture = stale ? (compass ? StaleC : StaleP)
                    : !compass ? LiveP
                    : quality == CompassQuality.Unreliable ? RedC
                    : quality == CompassQuality.Approximate ? PurpleC : LiveC;
                // The arrow is SCREEN-relative: the map's own rotation already turns the world under the marker, so the raw compass heading would double-count it.
                float rotation = compass ? (float)(heading - view.RotationDegrees) : 0f;
                overlays.SetMarkers(MarkerSet, new List<MapMarker>
                {
                    new MapMarker { Texture = texture, Lat = lat, Lon = lon, Rotation = rotation, LiftMeters = 1f, HideUnderModel = true },
                });
                _shownLat = lat;
                _shownLon = lon;
                _shownRotationView = view.RotationDegrees;
                _shownStale = stale;
            }

            bool ringChanged = version != _drawnVersion || view.Zoom != _ringZoom || view.ViewportWidth != _ringViewW || view.ViewportHeight != _ringViewH;
            if (ringChanged) DrawRing(overlays, view, rawLat, rawLon, accuracy);
            _drawnVersion = version;
        }

        /// <summary>The accuracy ring: a circle of the reported accuracy (metres) around the raw fix, coloured by quality. The radius is clamped in PIXELS, not metres: a
        /// cell/wifi fix can report 50 km, and a circle that cannot express "no idea where you are" is worse than none - so a hopeless fix may flood the screen, but
        /// is bounded to one viewport diagonal.</summary>
        private void DrawRing(OverlayModel overlays, MapViewState view, double lat, double lon, double accuracy)
        {
            _ringZoom = view.Zoom;
            _ringViewW = view.ViewportWidth;
            _ringViewH = view.ViewportHeight;
            if (accuracy <= 0 || view.ViewportWidth <= 0)
            {
                overlays.RemoveLines(AccuracySet);
                return;
            }

            double metersPerPixel = MapProjection.MetersPerPixel(view, lat);
            double maxMeters = metersPerPixel * Math.Sqrt(view.ViewportWidth * view.ViewportWidth + view.ViewportHeight * view.ViewportHeight);
            double radius = Math.Min(accuracy, maxMeters);

            double cosLat = Math.Max(0.01, Math.Cos(lat * Math.PI / 180.0));
            var ringLat = new double[RingSegments + 1];
            var ringLon = new double[RingSegments + 1];
            for (int i = 0; i <= RingSegments; i++)
            {
                double a = 2.0 * Math.PI * i / RingSegments;
                ringLat[i] = lat + radius * Math.Cos(a) / MetersPerDegreeLat;
                ringLon[i] = lon + radius * Math.Sin(a) / (MetersPerDegreeLat * cosLat);
            }

            bool bad = accuracy > AccuracyBadMeters;
            bool warn = !bad && accuracy > AccuracyWarnMeters;
            overlays.SetLines(AccuracySet, new List<MapLine>
            {
                new MapLine
                {
                    Lat = ringLat, Lon = ringLon, Width = 3f, A = 0.55f,
                    R = bad ? 0xE5 / 255f : (warn ? 1f : 0x1E / 255f),
                    G = bad ? 0x39 / 255f : (warn ? 0xC1 / 255f : 0x90 / 255f),
                    B = bad ? 0x35 / 255f : (warn ? 0x07 / 255f : 1f),
                },
            });
        }
    }
}
