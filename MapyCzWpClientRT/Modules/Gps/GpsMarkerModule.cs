using System;
using Windows.Devices.Geolocation;
using Windows.Devices.Sensors;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;

// This app already has a MapyCzWpClientRT.Modules.Compass NAMESPACE (CompassModule, the on-screen
// north indicator), which shadows the Windows.Devices.Sensors.Compass TYPE from inside
// MapyCzWpClientRT.Modules.* - "Compass is a namespace but is used like a type". Aliasing the
// sensor is clearer at every use site here than fully qualifying it half a dozen times.
using SensorCompass = Windows.Devices.Sensors.Compass;

namespace MapyCzWpClientRT.Modules.Gps
{
    /// <summary>
    /// The "you are here" marker: a location dot, a circle showing GPS accuracy, and (on phones
    /// that have a compass) an arrow pointing the way the device is facing. Band = Markers, so it
    /// draws above POI icons but below Interaction/Chrome - the GPS button and compass stay on
    /// top of it.
    ///
    /// Two independent sensors, either of which may be unavailable:
    ///   - Geolocator supplies position + accuracy, POLLED every PollIntervalMs rather than
    ///     subscribed to - see StartLocation for why. Location switched off or permission denied
    ///     throws; that degrades to "no marker at all", the same graceful-miss contract every
    ///     other lookup in this app has, never a hard failure or a prompt of its own.
    ///   - Compass.GetDefault() returns NULL on a phone with no magnetometer. That null IS the
    ///     "does this device support compass" test, and it picks which of the four supplied
    ///     glyphs is used for the marker's whole lifetime.
    ///
    /// Glyph matrix (Assets/gpsglyph/, all four supplied by the user):
    ///                   live fix              stale fix
    ///   compass:        GpsPoint.png          GpsPointGray.png
    ///   no compass:     GpsPointNoCompass.png GpsPointGrayNoCompass.png
    /// "Stale" means no successful poll for StaleAfterSeconds - the last known position stays on
    /// screen dimmed rather than disappearing, which is both more useful and less jarring than a
    /// marker that blinks out of existence.
    ///
    /// The compass raises its readings on a background thread, so that handler hops to the UI
    /// thread via _context.Ui.RunOnUiThread before touching XAML - this app's standing threading
    /// rule. The position poll does NOT need that hop; it already runs on the UI thread (see
    /// PollPosition). Nothing here unsubscribes or stops its timers: MapPage is
    /// NavigationCacheMode="Required" behind a CacheSize=1 Frame, so exactly one instance exists
    /// for the app session.
    /// </summary>
    public sealed class GpsMarkerModule : IMapModule, IMapOverlay
    {
        public string Id => "GpsMarker";
        public MapLayerBand Band => MapLayerBand.Markers;

        // --- glyph geometry, measured from the actual PNGs ---
        // The compass art is 38x57 (a ~19px arrow sitting above the 38-wide dot) and the plain
        // art is 38x38. Critically the DOT CENTRE is not the image centre in the compass art -
        // it sits low, at roughly (19, 34). That anchor is used twice: to place the image (so the
        // dot, not the bitmap's corner, lands on the real position) and as the rotation centre
        // (so the arrow swings AROUND the dot instead of orbiting it).
        private const double CompassGlyphWidth = 38, CompassGlyphHeight = 57;
        private const double CompassAnchorX = 19, CompassAnchorY = 34;
        private const double PlainGlyphWidth = 38, PlainGlyphHeight = 38;
        private const double PlainAnchorX = 19, PlainAnchorY = 19;

        /// <summary>The accuracy circle is clamped in PIXELS, not in metres.
        ///
        /// It used to be a 250m metre-cap, to stop the occasional absurd reading painting the
        /// whole screen. That turned out to defeat the circle's entire purpose: on-device the fix
        /// came back with a 50707m accuracy - a cell/wifi fix, not GPS - and the cap drew a
        /// tidy 243px circle that said "about 250m" while the marker sat over a kilometre from
        /// where the user actually was. A circle that cannot express "I have no idea where you
        /// are" is worse than no circle.
        ///
        /// Clamping the radius to the viewport diagonal keeps the original intent (a bounded
        /// element, never a 49000px ellipse) while letting a hopeless fix do what it should: flood
        /// the screen. One diagonal is enough to cover the whole viewport from any point inside
        /// it, so anything larger would only add off-screen area.</summary>
        private static double MaxRadiusPx(MapViewState view)
        {
            return Math.Sqrt(view.ViewportWidth * view.ViewportWidth +
                             view.ViewportHeight * view.ViewportHeight);
        }

        /// <summary>Accuracy thresholds for the circle's colour (the user's numbers). Blue below
        /// AccuracyWarnMeters, yellow from there, red above AccuracyBadMeters - so the quality of
        /// the fix is readable at a glance without reading any number.</summary>
        private const double AccuracyWarnMeters = 200;
        private const double AccuracyBadMeters = 400;

        // Same alphas across all three so only the HUE changes with accuracy - a circle that also
        // got more opaque as it grew would darken a large part of the map exactly when it is
        // largest. Cached rather than built per update: at the poll rate plus the smoothed
        // position rate this runs several times a second.
        private static readonly SolidColorBrush GoodFill = new SolidColorBrush(Color.FromArgb(0x30, 0x1E, 0x90, 0xFF));
        private static readonly SolidColorBrush GoodStroke = new SolidColorBrush(Color.FromArgb(0x80, 0x1E, 0x90, 0xFF));
        private static readonly SolidColorBrush WarnFill = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xC1, 0x07));
        private static readonly SolidColorBrush WarnStroke = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xC1, 0x07));
        private static readonly SolidColorBrush BadFill = new SolidColorBrush(Color.FromArgb(0x30, 0xE5, 0x39, 0x35));
        private static readonly SolidColorBrush BadStroke = new SolidColorBrush(Color.FromArgb(0x80, 0xE5, 0x39, 0x35));

        /// <summary>No position update for this long and the marker switches to its gray
        /// variant. Long enough to ride out a run of failed/slow polls without flickering, short
        /// enough that walking into a tunnel is visible quickly.</summary>
        private const double StaleAfterSeconds = 10;

        /// <summary>How often GetGeopositionAsync is called. See StartLocation for why this app
        /// POLLS rather than listening to PositionChanged.</summary>
        private const int PollIntervalMs = 500;

        /// <summary>maximumAge handed to GetGeopositionAsync - a cached reading younger than one
        /// poll interval is acceptable, anything older forces a fresh acquisition. Deliberately
        /// equal to PollIntervalMs so in practice nearly every poll goes to the hardware, which is
        /// the whole point of polling (see StartLocation).</summary>
        private static readonly TimeSpan PollMaximumAge = TimeSpan.FromMilliseconds(PollIntervalMs);

        /// <summary>Longer than the poll interval on purpose - a slow acquisition should be waited
        /// out rather than abandoned, and _pollInFlight stops the overlap that implies.</summary>
        private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(5);

        /// <summary>TEMPORARY DIAGNOSTIC (2026-09-14), on at the user's request: a small readout in
        /// the bottom-left corner. Chasing a report that the marker sits ~1.5km from the true
        /// position while the accuracy circle draws only ~50m across - which is two quite
        /// different faults depending on which number is wrong, and the readout is what separates
        /// them:
        ///   - if ACC is small (tens of metres) while the dot is visibly 1.5km out, the fix itself
        ///     is bad and its reported accuracy is lying - a coarse cell/wifi fix, which the
        ///     500ms poll's aggressive maximumAge makes more likely by never letting the receiver
        ///     settle;
        ///   - if ACC is large (hundreds/thousands of metres) but the circle is still small, the
        ///     metres-to-pixels conversion is wrong, and R/MPP say where.
        /// Flip this to false (or delete the field and its three use sites) once that is settled.</summary>
        private const bool ShowAccuracyDebugLabel = true;

        /// <summary>In DIPs - scaled up by DisplayScale at use, see UpdateDebugLabel.</summary>
        private const double DebugLabelFontSize = 10;

        private IModuleContext _context;
        private Canvas _root;
        private Ellipse _accuracyCircle;
        private Image _glyph;
        private RotateTransform _glyphRotation;
        private TextBlock _debugLabel;          // see ShowAccuracyDebugLabel
        private Border _debugLabelHost;
        private double _lastRadiusPx, _lastMetersPerPixel;

        private Geolocator _geolocator;
        private SensorCompass _compass;
        private bool _hasCompass;
        private bool _compassResolved;

        private bool _hasFix;
        private double _latitude, _longitude, _accuracyMeters;

        /// <summary>When the GPS measured the last fix we accepted - the duplicate test, and the
        /// timing everything downstream uses. See PollPosition.</summary>
        private DateTimeOffset _lastFixTimestamp;

        /// <summary>Chip-reported ground speed / course over ground, negative when the chip did
        /// not supply them - see GpsFixChanged.SpeedMps for why these are worth carrying.
        ///
        /// "Course", not "heading", deliberately: _headingDegrees on this same class is the
        /// COMPASS heading - which way the device is physically pointed - and these two are
        /// different things that happen to share a unit. A phone held sideways in a bus has a
        /// compass heading unrelated to the bus's course.</summary>
        private double _speedMps = -1, _courseDegrees = -1;

        /// <summary>Where the marker is actually DRAWN, which is not where the last fix was.
        /// GpsSmoothingModule feeds this several times per fix so the dot glides rather than
        /// stepping (PHONE-GPS-SMOOTHING-PLAN.md); _latitude/_longitude stay the raw measured
        /// truth, which is what PublishFix hands to everything else. Seeded from the first fix so
        /// the marker still appears correctly if no smoothed position ever arrives.</summary>
        private double _renderLatitude, _renderLongitude;
        private double _headingDegrees;
        private bool _hasHeading;

        private bool _stale = true; // nothing has arrived yet, so start in the "not live" look
        private DateTime _lastFixUtc = DateTime.MinValue;
        private DispatcherTimer _staleTimer;

        private DispatcherTimer _pollTimer;
        private bool _pollInFlight;
        private bool _pollFailureLogged;

        private MapViewState _latestView;

        // Cached so switching between live/stale doesn't re-decode a PNG on every flip.
        private BitmapImage _liveBitmap, _staleBitmap;

        public object CreateLayerVisual()
        {
            _root = new Canvas { IsHitTestVisible = false };

            // Added first so it draws UNDER the glyph. No transform is applied to it ever - a
            // circle is rotation-invariant, so map rotation needs no compensation here, only
            // repositioning.
            _accuracyCircle = new Ellipse
            {
                Fill = GoodFill,
                Stroke = GoodStroke,
                StrokeThickness = 1,
                Visibility = Visibility.Collapsed,
            };
            _root.Children.Add(_accuracyCircle);

            _glyphRotation = new RotateTransform { Angle = 0 };
            _glyph = new Image
            {
                Stretch = Stretch.None,
                RenderTransform = _glyphRotation,
                Visibility = Visibility.Collapsed,
            };
            _root.Children.Add(_glyph);

            if (ShowAccuracyDebugLabel)
            {
                // Deliberately NOT sized in physical pixels like everything else on this canvas.
                // BandRoot carries a 1/DisplayScale transform, so a FontSize of 10 here would
                // render at ~6 DIP on a 1.6-scale device - see MapViewState.DisplayScale. The
                // multiply happens in UpdateDebugLabel, where the scale is actually known.
                _debugLabel = new TextBlock
                {
                    FontSize = DebugLabelFontSize,
                    Foreground = new SolidColorBrush(Colors.Black),
                    Text = "",
                };
                // The map underneath is arbitrary, so the text needs a backing or it is
                // unreadable over anything but a pale field.
                _debugLabelHost = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                    Child = _debugLabel,
                };
                _root.Children.Add(_debugLabelHost);
            }

            // Sizing/anchoring depends on which glyph pair this device gets, so resolve that
            // here rather than assuming Initialize already ran - see EnsureCompassResolved.
            EnsureCompassResolved();
            _glyph.Width = _hasCompass ? CompassGlyphWidth : PlainGlyphWidth;
            _glyph.Height = _hasCompass ? CompassGlyphHeight : PlainGlyphHeight;
            _glyphRotation.CenterX = _hasCompass ? CompassAnchorX : PlainAnchorX;
            _glyphRotation.CenterY = _hasCompass ? CompassAnchorY : PlainAnchorY;
            ApplyGlyphBitmap();

            return _root;
        }

        /// <summary>Resolves compass support and loads the matching glyph pair, exactly once.
        ///
        /// Idempotent and callable from either entry point on purpose: ModuleHost.Register calls
        /// Initialize BEFORE MapView calls CreateLayerVisual, which is the opposite of what
        /// "create the visual, then initialize it" intuition suggests - the first version of this
        /// module set _glyph.Width from Initialize and threw a NullReferenceException on every
        /// launch because the Image did not exist yet. Rather than just moving the element work
        /// and leaving a hidden dependency in the other direction, this makes the shared
        /// prerequisite order-independent, and element work now happens only in
        /// CreateLayerVisual (the convention SpinnerModule/CompassModule already follow:
        /// Initialize subscribes and stores state, it never touches XAML).</summary>
        private void EnsureCompassResolved()
        {
            if (_compassResolved) return;
            _compassResolved = true;

            // A phone does not grow a magnetometer at runtime, so this is decided once and the
            // glyph geometry is baked from it for the module's whole lifetime.
            try
            {
                _compass = SensorCompass.GetDefault();
            }
            catch (Exception ex)
            {
                _compass = null;
                if (_context != null) _context.Log.Error(Id, "SensorCompass.GetDefault failed - treating as no compass", ex);
            }
            _hasCompass = _compass != null;

            _liveBitmap = LoadGlyph(_hasCompass ? "GpsPoint.png" : "GpsPointNoCompass.png");
            _staleBitmap = LoadGlyph(_hasCompass ? "GpsPointGray.png" : "GpsPointGrayNoCompass.png");
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;

            // NOTHING here may touch _root/_glyph/_accuracyCircle - Initialize runs BEFORE
            // CreateLayerVisual (see EnsureCompassResolved's doc comment), so they don't exist
            // yet. Same convention SpinnerModule/CompassModule follow.
            EnsureCompassResolved();

            _staleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _staleTimer.Tick += (s, e) => UpdateStaleState();
            _staleTimer.Start();

            // GpsSmoothingModule turns this module's own GpsFixChanged back into a stream of
            // drawable positions - see _renderLatitude. Via the Bus rather than by owning a
            // GpsSmoother directly, because MapView needs exactly the same stream for the
            // follow-the-GPS viewport and modules never reference each other.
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

        private static BitmapImage LoadGlyph(string fileName)
        {
            // ms-appx:/// form, same as PageHeaderBand's backdrop - these are package Content
            // (the four <Content Include="Assets\gpsglyph\..."> entries in the csproj; without
            // those the files never ship and this silently yields a blank image).
            return new BitmapImage(new Uri("ms-appx:///Assets/gpsglyph/" + fileName));
        }

        /// <summary>
        /// POLLING, not PositionChanged - the user's own call (2026-09-14), from experience with
        /// Silverlight 8.1 apps on this same hardware: an explicit GetGeopositionAsync every
        /// PollIntervalMs gets position updates flowing faster and keeps them flowing, where
        /// subscribing to PositionChanged and waiting tends to be slower to first fix and more
        /// erratic afterwards.
        ///
        /// NO EVENT SUBSCRIPTIONS AT ALL - not PositionChanged, not StatusChanged. That is what
        /// lets MovementThreshold and ReportInterval both be dropped: the platform requires one of
        /// them to be set before any handler is attached ("Operation aborted / You must set the
        /// MovementThreshold property or the ReportInterval property before adding event
        /// handlers"), and with nothing to attach there is nothing to satisfy. An interim version
        /// of this method kept StatusChanged, hit exactly that exception on-device (2026-09-14),
        /// and disabled the location marker for the whole session as a result.
        ///
        /// MovementThreshold in particular is one to stay away from: it puts the Geolocator into
        /// DISTANCE-based reporting, which fired only after ~2m of movement, so standing still
        /// produced no updates at all.
        ///
        /// Nothing is lost by dropping StatusChanged. It reported location being switched off or
        /// consent withdrawn; a poll discovers the same thing by throwing, which PollPosition
        /// already handles by going stale. Subscribing would only be a second, more fragile route
        /// to a conclusion the poll reaches anyway.
        /// </summary>
        private void StartLocation()
        {
            try
            {
                // DesiredAccuracyInMeters rather than the coarser DesiredAccurachmy enum: this is a
                // navigation app, and 10m asks for the GPS rather than letting the platform settle
                // for a cell/wifi fix.
                _geolocator = new Geolocator { DesiredAccuracyInMeters = 1 };
            }
            catch (Exception ex)
            {
                // Location off, capability denied, or no hardware - no marker this session. Same
                // not-a-hard-failure contract as every other lookup in this app.
                _geolocator = null;
                _context.Log.Error(Id, "Geolocator unavailable - location marker disabled", ex);
                return;
            }

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
            _pollTimer.Tick += (s, e) => PollPosition();
            _pollTimer.Start();

            // Don't wait a whole interval for the first one - the first fix is the slowest one to
            // acquire (cold receiver), so it should be asked for the instant the module starts.
            PollPosition();
        }

        /// <summary>One poll. async void because it is a timer callback - there is no caller to
        /// hand a Task back to - so it must not let anything escape; every failure path below ends
        /// in "stay stale and try again in PollIntervalMs".
        ///
        /// DispatcherTimer.Tick runs on the UI thread, so the await resumes there too and the
        /// state/XAML writes after it need no RunOnUiThread hop (unlike the sensor callbacks in
        /// this file, which genuinely do arrive on background threads).</summary>
        private async void PollPosition()
        {
            // A slow acquisition can outlast the interval. Skipping the tick rather than queuing
            // another request keeps at most one outstanding call, so a struggling receiver can't
            // accumulate a backlog that then all completes at once.
            if (_geolocator == null || _pollInFlight) return;
            _pollInFlight = true;
            try
            {
                Geoposition position = await _geolocator.GetGeopositionAsync(PollMaximumAge, PollTimeout);

                Geocoordinate coord = position != null ? position.Coordinate : null;
                if (coord == null || coord.Point == null) return;

                // DUPLICATE SUPPRESSION. The receiver only produces a fix about once a second
                // (measured on-device 2026-09-14) while this polls twice as often, so roughly
                // every other poll hands back the SAME measurement again - PollMaximumAge
                // explicitly permits that. Republishing it is not merely redundant, it is
                // actively harmful: downstream, velocity is derived by differencing consecutive
                // fixes, so a repeat reads as "zero displacement in half a second" (velocity
                // collapses to 0) and then the next real fix reads as a full second's travel in
                // half a second (velocity doubles). That alternation once per second is exactly
                // the "glides, then lurches sideways" the user reported.
                //
                // Compared by the GPS's own Timestamp rather than by coordinates: two genuinely
                // separate measurements can land on identical lat/lon when stationary, and those
                // are real fixes that should keep the marker alive.
                if (_hasFix && coord.Timestamp == _lastFixTimestamp) return;
                _lastFixTimestamp = coord.Timestamp;

                // Both nullable, and Heading is normally absent while stationary - a stopped
                // device has no course over ground to report. Negative means "unavailable", which
                // the smoother treats differently from a reported zero.
                double? speed = coord.Speed;
                double? course = coord.Heading;
                _speedMps = speed.HasValue ? speed.Value : -1;
                _courseDegrees = course.HasValue ? course.Value : -1;

                _latitude = coord.Point.Position.Latitude;
                _longitude = coord.Point.Position.Longitude;
                _accuracyMeters = coord.Accuracy;
                // First fix only - after that the smoothed stream owns where the dot is drawn,
                // and overwriting it here would put the step back that smoothing removes.
                if (!_hasFix)
                {
                    _renderLatitude = _latitude;
                    _renderLongitude = _longitude;
                }
                _hasFix = true;
                _lastFixUtc = DateTime.UtcNow;
                _pollFailureLogged = false;
                SetStale(false);
                PublishFix();
                UpdateMarker();
                UpdateDebugLabel();
            }
            catch (Exception ex)
            {
                // Timed out, location switched off mid-session, or consent withdrawn. Logged once
                // per failure RUN, not once per poll - at 500ms a persistent failure would
                // otherwise write two lines a second for as long as the app is open.
                if (!_pollFailureLogged)
                {
                    _pollFailureLogged = true;
                    _context.Log.Error(Id, "GetGeopositionAsync failed - marker goes stale until a poll succeeds", ex);
                }
                SetStale(true);
                UpdateDebugLabel();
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

        private void Compass_ReadingChanged(SensorCompass sender, CompassReadingChangedEventArgs args)
        {
            CompassReading reading = args.Reading;
            if (reading == null) return;

            // HeadingTrueNorth is nullable and absent without a location fix to derive
            // declination from; magnetic north is the always-available fallback.
            double? trueNorth = reading.HeadingTrueNorth;
            double heading = trueNorth.HasValue ? trueNorth.Value : reading.HeadingMagneticNorth;

            _context.Ui.RunOnUiThread(() =>
            {
                _headingDegrees = heading;
                _hasHeading = true;
                UpdateGlyphRotation();
            });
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
            ApplyGlyphBitmap();
        }

        private void ApplyGlyphBitmap()
        {
            if (_glyph == null) return;
            _glyph.Source = _stale ? _staleBitmap : _liveBitmap;
        }

        private void PublishFix()
        {
            // Mirrored into the static LastKnownGps holder too - see its own doc comment for why
            // a plain Page (RoutePlanPage's "Moje poloha" default) needs this outside the Bus.
            Platform.LastKnownGps.Update(_hasFix, _latitude, _longitude, _accuracyMeters);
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
            _latestView = view;
            UpdateMarker();
            // Separate from UpdateMarker: that returns early with no fix, and "no fix" is itself
            // one of the things the readout has to be able to say.
            UpdateDebugLabel();
        }

        /// <summary>Repositions the dot and resizes the accuracy circle for the current view.
        /// Called on every view change (pan/zoom/rotate move the dot, and zoom also changes how
        /// many pixels a metre is worth) as well as on every new fix.</summary>
        private void UpdateMarker()
        {
            if (_root == null) return;

            if (!_hasFix || _latestView.ViewportWidth <= 0 || _latestView.ViewportHeight <= 0)
            {
                _glyph.Visibility = Visibility.Collapsed;
                _accuracyCircle.Visibility = Visibility.Collapsed;
                return;
            }

            // The SMOOTHED position, not the raw fix - see _renderLatitude.
            double mapX, mapY, screenX, screenY;
            MapProjection.LatLonToMapPixels(_latestView, _renderLatitude, _renderLongitude, out mapX, out mapY);
            MapProjection.MapToScreen(_latestView, mapX, mapY, out screenX, out screenY);

            // Place by the DOT CENTRE, not the bitmap corner - see the anchor constants.
            double anchorX = _hasCompass ? CompassAnchorX : PlainAnchorX;
            double anchorY = _hasCompass ? CompassAnchorY : PlainAnchorY;
            Canvas.SetLeft(_glyph, screenX - anchorX);
            Canvas.SetTop(_glyph, screenY - anchorY);
            _glyph.Visibility = Visibility.Visible;
            UpdateGlyphRotation();

            if (_accuracyMeters > 0)
            {
                double metersPerPixel = MapProjection.MetersPerPixel(_latestView, _renderLatitude);
                // Full accuracy in metres first, clamped only once it is in pixels - see
                // MaxRadiusPx for why the clamp moved out of the metre domain.
                double radiusPx = metersPerPixel > 0 ? _accuracyMeters / metersPerPixel : 0;
                radiusPx = Math.Min(radiusPx, MaxRadiusPx(_latestView));

                // Colour before size: at 50km the circle is off-screen in every direction and its
                // hue is the only part of it the user can actually see.
                bool bad = _accuracyMeters > AccuracyBadMeters;
                bool warn = !bad && _accuracyMeters > AccuracyWarnMeters;
                _accuracyCircle.Fill = bad ? BadFill : (warn ? WarnFill : GoodFill);
                _accuracyCircle.Stroke = bad ? BadStroke : (warn ? WarnStroke : GoodStroke);

                _lastMetersPerPixel = metersPerPixel;
                _lastRadiusPx = radiusPx;

                _accuracyCircle.Width = radiusPx * 2;
                _accuracyCircle.Height = radiusPx * 2;
                Canvas.SetLeft(_accuracyCircle, screenX - radiusPx);
                Canvas.SetTop(_accuracyCircle, screenY - radiusPx);
                _accuracyCircle.Visibility = radiusPx > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                // Accuracy unknown - draw no circle rather than an arbitrary one.
                _lastMetersPerPixel = 0;
                _lastRadiusPx = 0;
                _accuracyCircle.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Temporary diagnostic readout, bottom-left - see ShowAccuracyDebugLabel for
        /// what it is for and how to read it.
        ///
        /// ACC is the raw Geocoordinate.Accuracy; CAP flags that MaxAccuracyMeters clamped it, so
        /// a small circle beside a huge ACC is explained rather than mysterious. R and MPP are the
        /// drawn radius and the metres-per-pixel it came from, which is the whole conversion in
        /// two numbers. The lat/lon line is the RAW fix, deliberately not the smoothed position -
        /// the question being answered is whether the fix itself is 1.5km out.</summary>
        private void UpdateDebugLabel()
        {
            if (!ShowAccuracyDebugLabel || _debugLabelHost == null) return;
            if (_latestView.ViewportWidth <= 0 || _latestView.ViewportHeight <= 0) return;

            double scale = _latestView.DisplayScale > 0 ? _latestView.DisplayScale : 1.0;
            _debugLabel.FontSize = DebugLabelFontSize * scale;
            _debugLabel.Margin = new Thickness(4 * scale, 2 * scale, 4 * scale, 2 * scale);

            if (!_hasFix)
            {
                _debugLabel.Text = "GPS: no fix";
            }
            else
            {
                bool capped = _lastMetersPerPixel > 0 &&
                              _accuracyMeters / _lastMetersPerPixel > MaxRadiusPx(_latestView) + 0.5;
                _debugLabel.Text =
                    "ACC " + _accuracyMeters.ToString("F0") + "m" + (capped ? " (CAP)" : "") +
                    "  R " + _lastRadiusPx.ToString("F0") + "px" +
                    "  MPP " + _lastMetersPerPixel.ToString("F2") +
                    // Whether the chip supplies Speed/Heading at all decides which velocity path
                    // the smoother takes, and it is not knowable off-device - "SPD -" means it
                    // does not, and the smoother is differencing noisy positions instead.
                    "  SPD " + (_speedMps >= 0 ? _speedMps.ToString("F1") : "-") +
                    "  CRS " + (_courseDegrees >= 0 ? _courseDegrees.ToString("F0") : "-") +
                    "\nZ" + _latestView.Zoom + "  " +
                    _latitude.ToString("F6") + ", " + _longitude.ToString("F6") +
                    (_stale ? "  STALE" : "");
            }

            // Centre of the screen (rotation turns the map about the viewport centre, so the view centre is it).
            double size = MapProjection.MapSize(_latestView);
            if (size > 0)
            {
                double cLon = _latestView.CenterX * 360.0 - 180.0;
                double cLat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * _latestView.CenterY))) * 180.0 / Math.PI;
                _debugLabel.Text += "\nZ" + _latestView.Zoom + "  centre " + cLat.ToString("F6") + ", " + cLon.ToString("F6");
            }

            // Measured rather than estimated: the text is two lines of a size that depends on
            // DisplayScale, so guessing the height would mis-seat it on one device or another.
            _debugLabelHost.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            double margin = 6 * scale;
            Canvas.SetLeft(_debugLabelHost, margin);
            Canvas.SetTop(_debugLabelHost, _latestView.ViewportHeight - _debugLabelHost.DesiredSize.Height - margin);
        }

        /// <summary>Heading is SCREEN-relative: the map's own rotation already turns the world
        /// under the marker, so pointing the arrow at a raw compass heading would double-count
        /// it (rotate the map 90 degrees and the arrow would swing 90 degrees off the direction
        /// the user is really facing). Subtracting the view rotation is what keeps the arrow
        /// aimed at the real-world bearing no matter how the map is turned.</summary>
        private void UpdateGlyphRotation()
        {
            if (_glyphRotation == null) return;
            if (!_hasCompass || !_hasHeading)
            {
                _glyphRotation.Angle = 0;
                return;
            }
            _glyphRotation.Angle = _headingDegrees - _latestView.RotationDegrees;
        }
    }
}
