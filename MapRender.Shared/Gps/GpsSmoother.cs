using System;

namespace MapRender.Gps
{
    /// <summary>The position a caller should actually DRAW, as opposed to the last position the
    /// GPS reported. Bearing is the direction the smoothed track is travelling right now - absent
    /// while stationary, where a direction derived from noise would be meaningless.</summary>
    public struct SmoothedPosition
    {
        public double Lat;
        public double Lon;
        public double BearingDegrees;
        public bool HasBearing;
    }

    /// <summary>
    /// Turns a stream of GPS fixes (about 1 Hz - the receiver's own production rate, which is
    /// half GpsMarkerModule's polling rate) into a continuous position that can be sampled at any
    /// rate, so the marker glides instead of stepping.
    /// PHONE-GPS-SMOOTHING-PLAN.md. Portable on purpose - no Geolocator, no XAML - so Br4Decoder's
    /// "gpssmoothtest" can gate the maths against synthetic fix sequences before it ever runs on a
    /// phone, the same discipline RouteProgress/MapyGeometryCodec already follow.
    ///
    /// PREDICTS TO NOW rather than interpolating behind. Two alternatives were considered and
    /// rejected, and the reasons are worth keeping because they will come back around:
    ///
    ///   - Snapping to the route polyline. Displays a position that is knowably wrong (the user
    ///     genuinely isn't on the centreline when walking a pavement or cutting a corner), and
    ///     would only work while navigating - smoothing should apply whenever the marker shows.
    ///   - Fixed-lag interpolation, i.e. drawing at (now - one interval) so every drawn point sits
    ///     between two real fixes. Honest and trivially smooth, but its error is speed x lag,
    ///     which is unbounded in speed - 25m at 90km/h. Extrapolation's error is about
    ///     0.5 x acceleration x horizon^2, bounded by what a person or car can physically do, and
    ///     self-correcting in the favourable direction because you slow down BEFORE turning
    ///     sharply. A Catmull-Rom spline needs a control point AFTER the segment being drawn,
    ///     costing another whole interval on top, which defeats the point entirely.
    ///
    /// THE RECONCILIATION IS THE HARD PART, NOT THE PREDICTION. When a fix contradicts what was
    /// predicted, this does NOT re-evaluate a curve from that fix and move the dot onto it - that
    /// is a visible snap twice a second, and it would look worse than the honest step it replaces.
    /// Instead every new fix starts a Hermite segment anchored on the CURRENT RENDERED STATE:
    /// start point = where the dot is being drawn right now, start tangent = the velocity it is
    /// currently moving at, end point = the new fix carried one interval forward, end tangent =
    /// the new velocity. Position and velocity therefore stay continuous across every fix
    /// boundary (only acceleration jumps, which the eye does not see) and the error is absorbed
    /// over the following interval. This is client-side prediction plus reconciliation, the shape
    /// game netcode uses.
    ///
    /// In the steady state the reconciliation costs nothing: travelling at a constant velocity,
    /// the previous segment's endpoint IS the new fix, so each segment starts exactly on the fix
    /// it reconciles to and the correction term is zero. Error only appears when the prediction
    /// was actually wrong.
    ///
    /// Not thread-safe: one instance, called from one thread (the UI thread, in the phone app).
    /// </summary>
    public sealed class GpsSmoother
    {
        /// <summary>Below this, predict nothing and simply ease to the fix. At rest the velocity
        /// estimate is nearly all noise, and extrapolating it makes the dot visibly WANDER, which
        /// reads as broken in a way an occasional honest jump does not.</summary>
        public const double MinMovingSpeedMps = 0.5;

        /// <summary>Hard stop on predicting past the last fix. Without it the dot sails off on a
        /// stale velocity when the signal dies - into a tunnel, say. Deliberately far inside
        /// GpsMarkerModule's own StaleAfterSeconds, so the marker freezes well before it greys
        /// out.</summary>
        public const double MaxExtrapolationSeconds = 1.5;

        /// <summary>Derived-velocity sanity clamp. A single glitched fix a kilometre away would
        /// otherwise imply a huge velocity and fling the dot off-screen for an interval. Only
        /// applies to velocity DERIVED by differencing - a speed the chip itself reports is
        /// trusted.</summary>
        public const double MaxPlausibleSpeedMps = 60.0;

        /// <summary>Segment length is the measured gap between the last two fixes, clamped: a
        /// duplicate timestamp must not divide by ~0, and a long gap must not stretch one
        /// reconciliation over many seconds.</summary>
        public const double MinSegmentSeconds = 0.2;
        public const double MaxSegmentSeconds = 2.0;

        /// <summary>Used until two fixes have been seen and a real interval is known.
        ///
        /// 1.0, not the app's 500ms poll interval: measured on-device (2026-09-14) the receiver
        /// only produces a fix about once a second no matter how often it is asked, and this is
        /// the PRODUCTION rate that matters, not the asking rate. After the second fix the real
        /// measured interval takes over anyway, so this only sets how the very first segment
        /// behaves - but starting at half the true rate made that first second predict twice as
        /// far ahead as it should.</summary>
        public const double DefaultSegmentSeconds = 1.0;

        /// <summary>EMA weight for velocity obtained by differencing consecutive fixes. Position
        /// noise divided by dt is noisy velocity, so it gets smoothed; a chip-reported (Doppler)
        /// speed does not need this and bypasses it.</summary>
        public const double DerivedVelocitySmoothing = 0.5;

        private const double MetersPerDegree = 111319.49079327358; // 6378137 * pi/180
        private const double DegToRad = Math.PI / 180.0;
        private const double RadToDeg = 180.0 / Math.PI;

        // Local metric frame origin - re-anchored to each incoming fix, so x/y stay tiny and the
        // equirectangular approximation stays exact enough over the ~100m a segment spans.
        private double _originLat, _originLon, _originCosLat;

        // Hermite segment, all in metres / metres-per-second relative to the origin above.
        private double _p0X, _p0Y, _m0X, _m0Y;
        private double _p1X, _p1Y, _m1X, _m1Y;
        private double _segStartTime, _segDuration;
        private bool _hasSegment;

        // Last fix, for deriving velocity when the chip doesn't report it.
        private double _lastFixTime, _lastFixLat, _lastFixLon;
        private bool _hasLastFix;
        private double _derivedVX, _derivedVY;
        private bool _hasDerivedVelocity;

        private double _segmentSeconds = DefaultSegmentSeconds;

        // Travel direction, taken from the FIX velocity rather than from the rendered curve's own
        // derivative. They are not the same thing: mid-segment the rendered derivative also
        // contains the reconciliation transient, so a fix glitched sideways - or, worse, plain
        // noise while standing still, where successive fixes are metres apart and the dot eases
        // between them at an implied 10+ m/s - would swing the reported bearing wildly. Reading
        // the fix velocity instead means the standstill gate below governs this too, and a
        // correction moves the dot without ever claiming the user turned.
        private double _bearingDegrees;
        private bool _hasBearing;

        public bool HasPosition { get { return _hasSegment; } }

        /// <summary>Drops all state. Call when the fix is lost entirely, so the next fix starts a
        /// fresh track rather than reconciling across a gap of unknown length.</summary>
        public void Reset()
        {
            _hasSegment = false;
            _hasLastFix = false;
            _hasDerivedVelocity = false;
            _hasBearing = false;
            _segmentSeconds = DefaultSegmentSeconds;
        }

        /// <summary>Feeds one GPS fix.</summary>
        /// <param name="timeSeconds">Monotonic clock, any epoch. Must not go backwards.</param>
        /// <param name="speedMps">Chip-reported ground speed, or negative when unavailable.</param>
        /// <param name="headingDegrees">Chip-reported course over ground (0 = north, clockwise),
        /// or negative when unavailable. Ignored unless speedMps is usable.</param>
        public void AddFix(double timeSeconds, double lat, double lon, double speedMps, double headingDegrees)
        {
            // Derive velocity from the previous fix first, while the OLD origin is still current -
            // and only from a positive time delta (a repeated or out-of-order timestamp carries no
            // displacement information and would divide by ~0).
            double dt = _hasLastFix ? timeSeconds - _lastFixTime : 0;
            if (_hasLastFix && dt > 1e-6)
            {
                _segmentSeconds = Clamp(dt, MinSegmentSeconds, MaxSegmentSeconds);

                double cosLat = Math.Cos(_lastFixLat * DegToRad);
                double dx = (lon - _lastFixLon) * MetersPerDegree * cosLat;
                double dy = (lat - _lastFixLat) * MetersPerDegree;
                double vx = dx / dt, vy = dy / dt;

                double speed = Math.Sqrt(vx * vx + vy * vy);
                if (speed > MaxPlausibleSpeedMps && speed > 0)
                {
                    double scale = MaxPlausibleSpeedMps / speed;
                    vx *= scale;
                    vy *= scale;
                }

                if (_hasDerivedVelocity)
                {
                    _derivedVX += (vx - _derivedVX) * DerivedVelocitySmoothing;
                    _derivedVY += (vy - _derivedVY) * DerivedVelocitySmoothing;
                }
                else
                {
                    _derivedVX = vx;
                    _derivedVY = vy;
                    _hasDerivedVelocity = true;
                }
            }

            // Chip-reported speed/heading is Doppler-derived and far cleaner than differencing two
            // noisy positions, so it wins whenever it is present and usable.
            double velX, velY;
            if (speedMps >= 0 && headingDegrees >= 0 && speedMps >= MinMovingSpeedMps)
            {
                double headingRad = headingDegrees * DegToRad;
                velX = speedMps * Math.Sin(headingRad);
                velY = speedMps * Math.Cos(headingRad);
            }
            else if (speedMps >= 0 && speedMps < MinMovingSpeedMps)
            {
                // The chip says stationary - believe it over any differenced velocity, which at
                // rest is pure noise.
                velX = 0;
                velY = 0;
            }
            else if (_hasDerivedVelocity)
            {
                velX = _derivedVX;
                velY = _derivedVY;
            }
            else
            {
                velX = 0;
                velY = 0;
            }

            // Standstill gate - see MinMovingSpeedMps.
            if (Math.Sqrt(velX * velX + velY * velY) < MinMovingSpeedMps)
            {
                velX = 0;
                velY = 0;
                _hasBearing = false;
            }
            else
            {
                double bearing = Math.Atan2(velX, velY) * RadToDeg;
                if (bearing < 0) bearing += 360.0;
                _bearingDegrees = bearing;
                _hasBearing = true;
            }

            // Where is the dot being drawn RIGHT NOW? That, not the previous fix, is what the new
            // segment starts from - the whole point of the reconciliation.
            double startX = 0, startY = 0, startVX = 0, startVY = 0;
            bool continuing = _hasSegment;
            if (continuing)
            {
                Evaluate(timeSeconds, out startX, out startY, out startVX, out startVY);
                // Carry it across the frame change before the origin moves under it.
                ReanchorPoint(ref startX, ref startY, lat, lon);
            }

            _originLat = lat;
            _originLon = lon;
            _originCosLat = Math.Cos(lat * DegToRad);

            if (continuing)
            {
                _p0X = startX;
                _p0Y = startY;
                _m0X = startVX;
                _m0Y = startVY;
            }
            else
            {
                // First fix (or first after a Reset) - nothing to reconcile with, so start exactly
                // on the truth rather than gliding in from an arbitrary place.
                _p0X = 0;
                _p0Y = 0;
                _m0X = velX;
                _m0Y = velY;
            }

            // The fix carried one interval forward: where the user is predicted to BE by the time
            // the next fix lands. Sampling between here and _p0 is what removes the step.
            _p1X = velX * _segmentSeconds;
            _p1Y = velY * _segmentSeconds;
            _m1X = velX;
            _m1Y = velY;

            _segStartTime = timeSeconds;
            _segDuration = _segmentSeconds;
            _hasSegment = true;

            _lastFixTime = timeSeconds;
            _lastFixLat = lat;
            _lastFixLon = lon;
            _hasLastFix = true;
        }

        /// <summary>The position to draw at this instant. False before the first fix.</summary>
        public bool TryGetPosition(double timeSeconds, out SmoothedPosition position)
        {
            position = new SmoothedPosition();
            if (!_hasSegment) return false;

            double x, y, vx, vy;
            Evaluate(timeSeconds, out x, out y, out vx, out vy);

            position.Lat = _originLat + y / MetersPerDegree;
            position.Lon = _originLon + x / (MetersPerDegree * _originCosLat);
            position.BearingDegrees = _bearingDegrees;
            position.HasBearing = _hasBearing;
            return true;
        }

        /// <summary>Cubic Hermite on [0,1], continued LINEARLY past the end and frozen past the
        /// extrapolation cap. The linear continuation matters: a cubic evaluated past u=1 diverges
        /// fast, so a late fix would fling the dot rather than just letting it coast.</summary>
        private void Evaluate(double timeSeconds, out double x, out double y, out double vx, out double vy)
        {
            double s = timeSeconds - _segStartTime;
            if (s < 0) s = 0;

            double d = _segDuration > 1e-6 ? _segDuration : DefaultSegmentSeconds;
            double u = s / d;

            if (u > 1.0)
            {
                // Coast on the end velocity, then stop dead at the cap.
                double over = s - d;
                double capped = MaxExtrapolationSeconds - d;
                if (capped < 0) capped = 0;
                if (over > capped) over = capped;
                x = _p1X + _m1X * over;
                y = _p1Y + _m1Y * over;
                vx = over < capped ? _m1X : 0;
                vy = over < capped ? _m1Y : 0;
                return;
            }

            double u2 = u * u, u3 = u2 * u;
            double h00 = 2 * u3 - 3 * u2 + 1;
            double h10 = u3 - 2 * u2 + u;
            double h01 = -2 * u3 + 3 * u2;
            double h11 = u3 - u2;

            x = h00 * _p0X + h10 * d * _m0X + h01 * _p1X + h11 * d * _m1X;
            y = h00 * _p0Y + h10 * d * _m0Y + h01 * _p1Y + h11 * d * _m1Y;

            double g00 = 6 * u2 - 6 * u;
            double g10 = 3 * u2 - 4 * u + 1;
            double g01 = -6 * u2 + 6 * u;
            double g11 = 3 * u2 - 2 * u;

            // d/du then /d, giving metres per SECOND rather than per unit of u.
            vx = (g00 * _p0X + g10 * d * _m0X + g01 * _p1X + g11 * d * _m1X) / d;
            vy = (g00 * _p0Y + g10 * d * _m0Y + g01 * _p1Y + g11 * d * _m1Y) / d;
        }

        /// <summary>Rewrites a point from the current origin's metric frame into the one about to
        /// be anchored at (newLat,newLon). Velocities need no equivalent: east/north metres per
        /// second mean the same thing in both frames at these distances.</summary>
        private void ReanchorPoint(ref double x, ref double y, double newLat, double newLon)
        {
            double lat = _originLat + y / MetersPerDegree;
            double lon = _originLon + x / (MetersPerDegree * _originCosLat);
            double cosLat = Math.Cos(newLat * DegToRad);
            x = (lon - newLon) * MetersPerDegree * cosLat;
            y = (lat - newLat) * MetersPerDegree;
        }

        private static double Clamp(double value, double min, double max)
        {
            return value < min ? min : (value > max ? max : value);
        }
    }
}
