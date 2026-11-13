using System;
using Windows.UI.Xaml;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Modules.Gps
{
    /// <summary>
    /// Drives MapRender.Gps.GpsSmoother from the Bus: takes GpsFixChanged in at the poll rate,
    /// publishes GpsSmoothedPositionChanged out at TickIntervalMs so the marker glides instead of
    /// stepping. PHONE-GPS-SMOOTHING-PLAN.md step 3.
    ///
    /// All the actual maths lives in MapRender.Shared - portable, gated by Br4Decoder's
    /// "gpssmoothtest" against synthetic fix sequences (an exact 90-degree corner, a fix glitched
    /// 20m sideways, a signal dropout) before it ever ran on a phone. This class is only the
    /// plumbing: a timer, a Bus subscription, and the unit conversions between them.
    ///
    /// No visual of its own, so no IMapOverlay and no Band - GpsMarkerModule still owns every
    /// element that gets drawn. It also ignores OnViewChanged entirely: smoothing is about WHERE
    /// the user is, which does not change because the map was panned.
    ///
    /// The timer only runs while there is something to animate (see StartTicking/StopTicking).
    /// Standing still, or with no fix at all, it is stopped - this runs on every map screen, not
    /// just during navigation, so an idle cost here would be paid all the time.
    /// </summary>
    public sealed class GpsSmoothingModule : IMapModule
    {
        public string Id => "GpsSmoothing";

        /// <summary>5 Hz to start with, deliberately NOT the 15-20 Hz the eye would prefer.
        ///
        /// Every smoothed position MapView consumes ends in NotifyViewChanged, which fans out
        /// OnViewChanged to EVERY module - the exact load pattern PHONE-LABEL-THREADING-PLAN.md
        /// already had to fight, where RendererModule.OnViewChangedCore once ate up to 100% of
        /// UI-busy time during quiescent panning. That was fixed with a canvas group-transform
        /// plus a tile-grid recompute debounced on 300ms of quiet, and a continuous view change
        /// never satisfies a quiet window. So: start slow, read the UI-busy log on a real device,
        /// and only then raise this. 5 Hz is already 2.5x smoother than the raw 2 Hz poll.</summary>
        private const int TickIntervalMs = 200;

        /// <summary>Stop ticking once the smoother has been sitting still this long. Comfortably
        /// past GpsSmoother.MaxExtrapolationSeconds, so the timer always outlives the coast-and-
        /// freeze that follows the last fix.</summary>
        private const double IdleAfterSeconds = 2.5;

        private IModuleContext _context;
        private readonly MapRender.Gps.GpsSmoother _smoother = new MapRender.Gps.GpsSmoother();
        private DispatcherTimer _timer;

        /// <summary>How far the fix clock and the render clock may disagree before the mapping
        /// between them is re-anchored and the track dropped. Absorbs ordinary GPS latency and
        /// drift; catches a system-clock step (NITZ), which would otherwise shift every future
        /// fix by hours.</summary>
        private const double ClockReanchorSeconds = 2.0;

        // Monotonic seconds since Initialize. Not DateTime.UtcNow: that can step backwards when
        // the phone's clock is corrected (or a time zone / NITZ update lands), and a backwards
        // step would put the smoother's segment clock behind its own start time.
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _lastFixSeconds;
        private bool _hasFix;

        /// <summary>Added to a fix's own timestamp to place it on the render clock.
        ///
        /// Two clocks are genuinely needed. Fix SPACING must come from Geocoordinate.Timestamp:
        /// the receiver emits about one fix a second while this app polls twice a second, so
        /// arrival times are quantised to the poll and can be off by half an interval - and
        /// velocity is position difference DIVIDED BY that interval, so the error goes straight
        /// into the prediction. Sampling, on the other hand, must come from the monotonic
        /// stopwatch, because TryGetPosition is called from a timer tick with no fix in hand.
        /// A single offset reconciles them, preserving true fix spacing while keeping every
        /// evaluation on the smooth monotonic clock.
        ///
        /// Mapping a fix slightly into the PAST (by its acquisition latency) is correct, not a
        /// bug: the fix really does describe a moment just gone, and the segment is evaluated
        /// forward from there, so the latency is accounted for rather than ignored.</summary>
        private double _fixClockOffset;
        private bool _hasFixClockOffset;

        public void Initialize(IModuleContext context)
        {
            _context = context;

            // Nothing here touches XAML - this module has no elements at all. (Initialize runs
            // before CreateLayerVisual for modules that do have them; see GpsMarkerModule.)
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TickIntervalMs) };
            _timer.Tick += (s, e) => Tick();

            context.Bus.Subscribe<GpsFixChanged>(OnGpsFixChanged);
        }

        /// <summary>Smoothing is independent of the map view - see the class comment.</summary>
        public void OnViewChanged(MapViewState view) { }

        private void OnGpsFixChanged(GpsFixChanged msg)
        {
            if (!msg.HasFix)
            {
                // The fix went away entirely (location switched off, consent withdrawn). Drop the
                // track rather than letting the next fix - which may be minutes and kilometres
                // later - reconcile across the gap and glide the marker across the map.
                _smoother.Reset();
                _hasFix = false;
                _hasFixClockOffset = false;
                StopTicking();
                return;
            }

            double arrival = _clock.Elapsed.TotalSeconds;
            double fixSeconds = ToFixSeconds(msg.Timestamp);

            // Anchor the two clocks on the first fix, and re-anchor if they ever drift or step
            // apart - see _fixClockOffset.
            if (!_hasFixClockOffset || Math.Abs(arrival - (fixSeconds + _fixClockOffset)) > ClockReanchorSeconds)
            {
                _fixClockOffset = arrival - fixSeconds;
                _hasFixClockOffset = true;
                _smoother.Reset();
            }

            double now = fixSeconds + _fixClockOffset;

            // A long silence means the same thing as losing the fix: whatever comes next is a new
            // track, not a continuation of the old one.
            if (_hasFix && now - _lastFixSeconds > IdleAfterSeconds) _smoother.Reset();

            // Out-of-order or repeated timestamps carry no new information and would divide by
            // ~0 when velocity is derived. GpsMarkerModule already drops exact repeats at the
            // source; this is the belt-and-braces version, which also catches a fix that arrives
            // genuinely out of order.
            if (_hasFix && now <= _lastFixSeconds) return;

            _lastFixSeconds = now;
            _hasFix = true;

            // Re-read per fix rather than cached at Initialize - see GpsSmoothingSettings for why
            // this one setting has to be live. With smoothing off, the raw fix is republished
            // unchanged so the marker and the follow viewport keep working; they simply step at
            // the poll rate, which is exactly the A/B baseline the switch exists to provide.
            if (!GpsSmoothingSettings.Load())
            {
                // Reset, not just bypass: re-enabling mid-journey must start a fresh track rather
                // than reconcile from wherever the smoother was left however long ago.
                _smoother.Reset();
                StopTicking();
                _context.Bus.Publish(new GpsSmoothedPositionChanged
                {
                    Latitude = msg.Latitude,
                    Longitude = msg.Longitude,
                    HasBearing = false,
                });
                return;
            }

            // Chip-reported Doppler speed/heading when the device supplies them, negative when it
            // does not - in which case the smoother falls back to differencing positions, which
            // its desktop gate covers as a first-class path. Passed through unaltered; deciding
            // what counts as "moving" is the smoother's job, not this module's.
            _smoother.AddFix(now, msg.Latitude, msg.Longitude, msg.SpeedMps, msg.HeadingDegrees);

            // Publish at ARRIVAL, not at the fix's own (slightly earlier) timestamp - the marker
            // should show where the user is now, not where they were when the receiver sampled.
            Publish(arrival);
            StartTicking();
        }

        private void Tick()
        {
            double now = _clock.Elapsed.TotalSeconds;

            // Past the coast-and-freeze cap the smoother returns the same point forever, so
            // republishing it just wakes every OnViewChanged subscriber for nothing.
            if (!_hasFix || now - _lastFixSeconds > IdleAfterSeconds)
            {
                StopTicking();
                return;
            }

            Publish(now);
        }

        private void Publish(double now)
        {
            MapRender.Gps.SmoothedPosition position;
            if (!_smoother.TryGetPosition(now, out position)) return;

            _context.Bus.Publish(new GpsSmoothedPositionChanged
            {
                Latitude = position.Lat,
                Longitude = position.Lon,
                BearingDegrees = position.BearingDegrees,
                HasBearing = position.HasBearing,
            });
        }

        /// <summary>DateTimeOffset -> plain seconds. Relative to a fixed epoch rather than
        /// absolute ticks-as-double: 2026 in seconds is ~1.8e9, and double keeps sub-millisecond
        /// resolution comfortably at that magnitude, but there is no reason to spend the digits.
        /// Only DIFFERENCES of this value are ever used, so the epoch itself is arbitrary.</summary>
        private static double ToFixSeconds(DateTimeOffset timestamp)
        {
            return (timestamp.UtcDateTime - FixEpoch).TotalSeconds;
        }

        private static readonly DateTime FixEpoch = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private void StartTicking()
        {
            if (_timer != null && !_timer.IsEnabled) _timer.Start();
        }

        private void StopTicking()
        {
            if (_timer != null && _timer.IsEnabled) _timer.Stop();
        }
    }
}
