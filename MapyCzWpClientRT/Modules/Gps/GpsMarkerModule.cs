using System;
using System.Collections.Generic;
using Windows.Devices.Geolocation;
using Windows.UI.Xaml;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

// This app already has a MapyCzWpClientRT.Modules.Compass NAMESPACE (CompassModule, the on-screen north indicator), which shadows the
// Windows.Devices.Sensors.Compass TYPE from inside MapyCzWpClientRT.Modules.* - aliasing the sensor is clearer than qualifying it everywhere.
using SensorCompass = Windows.Devices.Sensors.Compass;

namespace MapyCzWpClientRT.Modules.Gps
{
    /// <summary>
    /// The "you are here" marker: a location dot, a ring showing GPS accuracy and (on phones that have a compass) an arrow pointing the way the
    /// device is facing. Draws as the "gps" marker set and the "gps-accuracy" line set of the map.
    ///
    /// Two independent sensors, either of which may be unavailable:
    ///   - Geolocator supplies position + accuracy, POLLED every PollIntervalMs rather than subscribed to - see StartLocation for why. Location
    ///     switched off or permission denied throws; that degrades to "no marker at all", never a hard failure or a prompt of its own.
    ///   - Compass.GetDefault() returns NULL on a phone with no magnetometer. That null IS the "does this device support compass" test, and it
    ///     picks which of the four supplied glyphs is used for the marker's whole lifetime.
    ///
    /// Glyph matrix (Assets/gpsglyph/):          live fix                stale fix
    ///                   compass:        GpsPoint.png          GpsPointGray.png
    ///                   no compass:     GpsPointNoCompass.png GpsPointGrayNoCompass.png
    /// "Stale" means no successful poll for StaleAfterSeconds - the last known position stays on screen dimmed rather than disappearing.
    ///
    /// The compass raises its readings on a background thread, so that handler hops to the UI thread first - this app's standing threading rule.
    /// The position poll already runs on the UI thread. Nothing here unsubscribes or stops its timers: MapPage is NavigationCacheMode="Required"
    /// behind a CacheSize=1 Frame, so exactly one instance exists for the app session.
    /// </summary>
    public sealed class GpsMarkerModule : IMapModule
    {
        public string Id => "GpsMarker";

        private const string MarkerSet = "gps", AccuracySet = "gps-accuracy";
        private const string LiveSprite = "gps-live", StaleSprite = "gps-stale", RedSprite = "gps-red", PurpleSprite = "gps-purple";

        // Glyph geometry, measured from the PNGs: the compass art is 38x57 (a ~19px arrow above the 38-wide dot) with the dot centre low, at (19, 34);
        // the plain art is 38x38. The anchor is both where the image sits on the real position and the centre the arrow swings around.
        private const float CompassAnchorX = 19, CompassAnchorY = 34;
        private const float PlainAnchorX = 19, PlainAnchorY = 19;

        /// <summary>Accuracy thresholds for the ring's colour: blue below AccuracyWarnMeters, yellow from there, red above AccuracyBadMeters - the quality
        /// of the fix is readable at a glance without reading any number.</summary>
        private const double AccuracyWarnMeters = 200;
        private const double AccuracyBadMeters = 400;

        private const int RingSegments = 64;
        private const double MetersPerDegreeLat = 111320.0;

        /// <summary>No position update for this long and the marker switches to its gray variant. Long enough to ride out a run of failed polls
        /// without flickering, short enough that walking into a tunnel is visible quickly.</summary>
        private const double StaleAfterSeconds = 10;

        /// <summary>How often GetGeopositionAsync is called. See StartLocation for why this app POLLS rather than listening to PositionChanged.</summary>
        private const int PollIntervalMs = 500;

        /// <summary>maximumAge handed to GetGeopositionAsync - a cached reading younger than one poll interval is acceptable. Deliberately equal to
        /// PollIntervalMs so in practice nearly every poll goes to the hardware, which is the whole point of polling.</summary>
        private static readonly TimeSpan PollMaximumAge = TimeSpan.FromMilliseconds(PollIntervalMs);

        /// <summary>Longer than the poll interval on purpose - a slow acquisition should be waited out rather than abandoned, and _pollInFlight stops
        /// the overlap that implies.</summary>
        private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(5);

        private IModuleContext _context;
        private Geolocator _geolocator;
        private SensorCompass _compass;
        private bool _hasCompass;

        private bool _hasFix;
        private double _latitude, _longitude, _accuracyMeters;

        /// <summary>When the GPS measured the last fix we accepted - the duplicate test, and the timing everything downstream uses.</summary>
        private DateTimeOffset _lastFixTimestamp;

        /// <summary>Chip-reported ground speed / course over ground, negative when the chip did not supply them - see GpsFixChanged.SpeedMps.
        /// "Course", not "heading", deliberately: _headingDegrees is the COMPASS heading (which way the device is physically pointed), a different
        /// thing that happens to share a unit.</summary>
        private double _speedMps = -1, _courseDegrees = -1;

        /// <summary>Where the marker is actually DRAWN, which is not where the last fix was. GpsSmoothingModule feeds this several times per fix so the
        /// dot glides rather than stepping; _latitude/_longitude stay the raw measured truth, which is what PublishFix hands to everything else.</summary>
        private double _renderLatitude, _renderLongitude;
        private double _headingDegrees;
        private bool _hasHeading;
        private CompassQuality _quality = CompassQuality.Unknown;

        private bool _stale = true; // nothing has arrived yet, so start in the "not live" look
        private DateTime _lastFixUtc = DateTime.MinValue;
        private DispatcherTimer _staleTimer, _pollTimer;
        private bool _pollInFlight, _pollFailureLogged;

        private MapViewState _view;
        private int _ringZoom = -1;

        public void Initialize(IModuleContext context)
        {
            _context = context;

            // A phone does not grow a magnetometer at runtime, so this is decided once.
            try { _compass = SensorCompass.GetDefault(); }
            catch (Exception ex)
            {
                _compass = null;
                _context.Log.Error(Id, "SensorCompass.GetDefault failed - treating as no compass", ex);
            }
            _hasCompass = _compass != null;

            OverlayModel overlays = context.Scene.Overlays;
            float ax = _hasCompass ? CompassAnchorX : PlainAnchorX, ay = _hasCompass ? CompassAnchorY : PlainAnchorY;
            var ignored1 = AssetImages.DefineSpriteAsync(overlays, LiveSprite, "ms-appx:///Assets/gpsglyph/" + (_hasCompass ? "GpsPoint.png" : "GpsPointNoCompass.png"), ax, ay);
            // The arrow turns red / purple while the compass says it cannot be trusted (see CompassQuality).
            if (_hasCompass)
            {
                var ignored3 = AssetImages.DefineSpriteAsync(overlays, RedSprite, "ms-appx:///Assets/gpsglyph/GpsPointRed.png", ax, ay);
                var ignored4 = AssetImages.DefineSpriteAsync(overlays, PurpleSprite, "ms-appx:///Assets/gpsglyph/GpsPointPurple.png", ax, ay);
            }
            var ignored2 = AssetImages.DefineSpriteAsync(overlays, StaleSprite, "ms-appx:///Assets/gpsglyph/" + (_hasCompass ? "GpsPointGray.png" : "GpsPointGrayNoCompass.png"), ax, ay);

            _staleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _staleTimer.Tick += (s, e) => UpdateStaleState();
            _staleTimer.Start();

            // GpsSmoothingModule turns this module's own GpsFixChanged back into a stream of drawable positions - via the Bus rather than by owning a
            // GpsSmoother directly, because MapView needs exactly the same stream for the follow-the-GPS viewport and modules never reference each other.
            context.Bus.Subscribe<GpsSmoothedPositionChanged>(msg =>
            {
                if (!_hasFix) return;
                _renderLatitude = msg.Latitude;
                _renderLongitude = msg.Longitude;
                UpdateMarker();
            });

            StartLocation();
            StartCompass();
        }

        /// <summary>
        /// POLLING, not PositionChanged - the user's own call (2026-09-14), from experience with Silverlight 8.1 apps on this same hardware: an explicit
        /// GetGeopositionAsync every PollIntervalMs gets position updates flowing faster and keeps them flowing, where subscribing to PositionChanged and
        /// waiting tends to be slower to first fix and more erratic afterwards.
        ///
        /// NO EVENT SUBSCRIPTIONS AT ALL - not PositionChanged, not StatusChanged. That is what lets MovementThreshold and ReportInterval both be dropped:
        /// the platform requires one of them to be set before any handler is attached ("Operation aborted"), and with nothing to attach there is nothing
        /// to satisfy. MovementThreshold in particular is one to stay away from: it puts the Geolocator into DISTANCE-based reporting, which fired only
        /// after ~2m of movement, so standing still produced no updates at all. Nothing is lost by dropping StatusChanged: a poll discovers location being
        /// switched off by throwing, which PollPosition already handles by going stale.
        /// </summary>
        private void StartLocation()
        {
            try
            {
                // DesiredAccuracyInMeters rather than the coarser enum: this is a navigation app, and asking for 1m asks for the GPS rather than letting
                // the platform settle for a cell/wifi fix.
                _geolocator = new Geolocator { DesiredAccuracyInMeters = 1 };
            }
            catch (Exception ex)
            {
                // Location off, capability denied, or no hardware - no marker this session.
                _geolocator = null;
                _context.Log.Error(Id, "Geolocator unavailable - location marker disabled", ex);
                return;
            }

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
            _pollTimer.Tick += (s, e) => PollPosition();
            _pollTimer.Start();

            // Don't wait a whole interval for the first one - the first fix is the slowest one to acquire (cold receiver).
            PollPosition();
        }

        /// <summary>One poll. async void because it is a timer callback; every failure path ends in "stay stale and try again in PollIntervalMs".
        /// DispatcherTimer.Tick runs on the UI thread, so the await resumes there too.</summary>
        private async void PollPosition()
        {
            // A slow acquisition can outlast the interval: skipping the tick keeps at most one outstanding call.
            if (_geolocator == null || _pollInFlight) return;
            _pollInFlight = true;
            try
            {
                Geoposition position = await _geolocator.GetGeopositionAsync(PollMaximumAge, PollTimeout);

                Geocoordinate coord = position != null ? position.Coordinate : null;
                if (coord == null || coord.Point == null) return;

                // DUPLICATE SUPPRESSION. The receiver only produces a fix about once a second (measured on-device 2026-09-14) while this polls twice as
                // often, so roughly every other poll hands back the SAME measurement again. Republishing it is actively harmful: downstream, velocity is
                // derived by differencing consecutive fixes, so a repeat reads as "zero displacement in half a second" and the next real fix as a full
                // second's travel in half a second - the "glides, then lurches sideways" the user reported. Compared by the GPS's own Timestamp rather than
                // by coordinates: two genuinely separate measurements can land on identical lat/lon when stationary, and those are real fixes.
                if (_hasFix && coord.Timestamp == _lastFixTimestamp) return;
                _lastFixTimestamp = coord.Timestamp;

                // Both nullable, and Heading is normally absent while stationary. Negative means "unavailable", which the smoother treats differently
                // from a reported zero.
                double? speed = coord.Speed;
                double? course = coord.Heading;
                _speedMps = speed.HasValue ? speed.Value : -1;
                _courseDegrees = course.HasValue ? course.Value : -1;

                _latitude = coord.Point.Position.Latitude;
                _longitude = coord.Point.Position.Longitude;
                _accuracyMeters = coord.Accuracy;
                // First fix only - after that the smoothed stream owns where the dot is drawn, and overwriting it here would put back the step that
                // smoothing removes.
                if (!_hasFix)
                {
                    _renderLatitude = _latitude;
                    _renderLongitude = _longitude;
                }
                _hasFix = true;
                _lastFixUtc = DateTime.UtcNow;
                _pollFailureLogged = false;
                _stale = false;
                PublishFix();
                UpdateMarker();
                UpdateAccuracyRing();
            }
            catch (Exception ex)
            {
                // Timed out, location switched off mid-session, or consent withdrawn. Logged once per failure RUN, not once per poll.
                if (!_pollFailureLogged)
                {
                    _pollFailureLogged = true;
                    _context.Log.Error(Id, "GetGeopositionAsync failed - marker goes stale until a poll succeeds", ex);
                }
                SetStale(true);
            }
            finally
            {
                _pollInFlight = false;
            }
        }

        private void StartCompass()
        {
            if (_compass == null) return;
            try
            {
                _compass.ReportInterval = Math.Max(_compass.MinimumReportInterval, 200);
                _compass.ReadingChanged += Compass_ReadingChanged;
            }
            catch (Exception ex)
            {
                _context.Log.Error(Id, "Compass subscription failed - heading arrow will not update", ex);
            }
        }

        private void Compass_ReadingChanged(SensorCompass sender, Windows.Devices.Sensors.CompassReadingChangedEventArgs args)
        {
            Windows.Devices.Sensors.CompassReading reading = args.Reading;
            if (reading == null) return;

            // HeadingTrueNorth is nullable and absent without a location fix to derive declination from; magnetic north is the always-available fallback.
            double? trueNorth = reading.HeadingTrueNorth;
            double heading = trueNorth.HasValue ? trueNorth.Value : reading.HeadingMagneticNorth;
            CompassQuality quality = ToQuality(reading.HeadingAccuracy);

            _context.Ui.RunOnUiThread(() =>
            {
                _headingDegrees = heading;
                _hasHeading = true;
                if (quality != _quality)
                {
                    _context.Log.Info(Id, "compass accuracy " + _quality + " -> " + quality);
                    _quality = quality;
                    _context.Bus.Publish(new CompassAccuracyChanged { Quality = quality });
                }
                UpdateMarker();
            });
        }

        private static CompassQuality ToQuality(Windows.Devices.Sensors.MagnetometerAccuracy accuracy)
        {
            switch (accuracy)
            {
                case Windows.Devices.Sensors.MagnetometerAccuracy.Unreliable: return CompassQuality.Unreliable;
                case Windows.Devices.Sensors.MagnetometerAccuracy.Approximate: return CompassQuality.Approximate;
                case Windows.Devices.Sensors.MagnetometerAccuracy.High: return CompassQuality.High;
                default: return CompassQuality.Unknown;
            }
        }

        private void UpdateStaleState()
        {
            if (!_hasFix) return;
            if ((DateTime.UtcNow - _lastFixUtc).TotalSeconds >= StaleAfterSeconds) SetStale(true);
        }

        private void SetStale(bool stale)
        {
            if (_stale == stale) return;
            _stale = stale;
            UpdateMarker();
        }

        private void PublishFix()
        {
            // Mirrored into the static LastKnownGps holder too - see its doc comment for why a plain Page (RoutePlanPage's "Moje poloha" default) needs
            // this outside the Bus.
            LastKnownGps.Update(_hasFix, _latitude, _longitude, _accuracyMeters);
            _context.Bus.Publish(new GpsFixChanged
            {
                HasFix = _hasFix,
                Latitude = _latitude,
                Longitude = _longitude,
                AccuracyMeters = _accuracyMeters,
                Timestamp = _lastFixTimestamp,
                SpeedMps = _speedMps,
                HeadingDegrees = _courseDegrees,
            });
        }

        public void OnViewChanged(MapViewState view)
        {
            bool rotated = view.RotationDegrees != _view.RotationDegrees;
            _view = view;
            // The arrow is SCREEN-relative, so a map rotation moves it; the ring's size in metres is fixed but its pixel clamp depends on the zoom.
            if (rotated) UpdateMarker();
            if (view.Zoom != _ringZoom) UpdateAccuracyRing();
        }

        /// <summary>The dot, at the SMOOTHED position (see _renderLatitude). The heading is SCREEN-relative: the map's own rotation already turns the
        /// world under the marker, so pointing the arrow at a raw compass heading would double-count it. Subtracting the view rotation keeps the
        /// arrow aimed at the real-world bearing however the map is turned.</summary>
        private void UpdateMarker()
        {
            OverlayModel overlays = _context.Scene.Overlays;
            if (!_hasFix)
            {
                overlays.RemoveMarkers(MarkerSet);
                return;
            }
            float rotation = _hasCompass && _hasHeading ? (float)(_headingDegrees - _view.RotationDegrees) : 0f;
            overlays.SetMarkers(MarkerSet, new List<MapMarker>
            {
                new MapMarker { Texture = _stale ? StaleSprite : (_quality == CompassQuality.Unreliable ? RedSprite : _quality == CompassQuality.Approximate ? PurpleSprite : LiveSprite), Lat = _renderLatitude, Lon = _renderLongitude, Rotation = rotation, LiftMeters = 1f, HideUnderModel = true },
            });
        }

        /// <summary>The accuracy ring: a circle of the reported accuracy (metres) around the raw fix, coloured by quality. The radius is clamped in
        /// PIXELS, not metres: a cell/wifi fix can report an accuracy of 50 km, and a circle that cannot express "I have no idea where you are" is worse
        /// than none - so a hopeless fix may flood the screen, but is bounded to one viewport diagonal.</summary>
        private void UpdateAccuracyRing()
        {
            OverlayModel overlays = _context.Scene.Overlays;
            _ringZoom = _view.Zoom;
            if (!_hasFix || _accuracyMeters <= 0 || _view.ViewportWidth <= 0)
            {
                overlays.RemoveLines(AccuracySet);
                return;
            }

            double metersPerPixel = MapProjection.MetersPerPixel(_view, _latitude);
            double maxMeters = metersPerPixel * Math.Sqrt(_view.ViewportWidth * _view.ViewportWidth + _view.ViewportHeight * _view.ViewportHeight);
            double radius = Math.Min(_accuracyMeters, maxMeters);

            double cosLat = Math.Max(0.01, Math.Cos(_latitude * Math.PI / 180.0));
            var lat = new double[RingSegments + 1];
            var lon = new double[RingSegments + 1];
            for (int i = 0; i <= RingSegments; i++)
            {
                double a = 2.0 * Math.PI * i / RingSegments;
                lat[i] = _latitude + radius * Math.Cos(a) / MetersPerDegreeLat;
                lon[i] = _longitude + radius * Math.Sin(a) / (MetersPerDegreeLat * cosLat);
            }

            bool bad = _accuracyMeters > AccuracyBadMeters;
            bool warn = !bad && _accuracyMeters > AccuracyWarnMeters;
            overlays.SetLines(AccuracySet, new List<MapLine>
            {
                new MapLine
                {
                    Lat = lat, Lon = lon, Width = 3f, A = 0.55f,
                    R = bad ? 0xE5 / 255f : (warn ? 1f : 0x1E / 255f),
                    G = bad ? 0x39 / 255f : (warn ? 0xC1 / 255f : 0x90 / 255f),
                    B = bad ? 0x35 / 255f : (warn ? 0x07 / 255f : 1f),
                },
            });
        }
    }
}
