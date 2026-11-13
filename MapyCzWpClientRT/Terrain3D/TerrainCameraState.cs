using System;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Orbit camera, kept as plain doubles with no SharpDX types so the page can own and mutate it
    /// without its own JIT needing SharpDX (see Terrain3DLauncher for why that matters here).
    ///
    /// The camera orbits a GROUND point (TargetX/TargetZ, local metres; its height is read from
    /// the field). YawDegrees is the compass bearing the camera LOOKS toward - 0 looks north,
    /// 90 looks east - so a twist gesture and the compass agree. PitchDegrees is the angle below
    /// the horizon: 90 looks straight down, small values look nearly level.
    /// </summary>
    internal sealed class TerrainCameraState
    {
        public const double FovDegrees = 50.0;
        public const double MinPitch = 8.0, MaxPitch = 89.0;
        public const double MinDistance = 150.0, MaxDistance = 60000.0;

        /// <summary>Never let the eye sink closer than this to the terrain under it - orbiting
        /// low next to a ridge would otherwise put the camera inside the mountain.</summary>
        private const double MinClearanceMeters = 40.0;

        public double TargetX, TargetZ;
        public double YawDegrees = 0.0;
        public double PitchDegrees = 40.0;
        public double Distance = 6000.0;

        /// <summary>2D mode: straight down, orthographic projection. Distance then only sets the
        /// visible extent (same ground size at the target as the perspective view would show).</summary>
        public bool Orthographic;
        public const double OrthoEyeHeight = 12000.0;

        public void Clamp()
        {
            if (Orthographic) PitchDegrees = 90.0;
            else if (PitchDegrees < MinPitch) PitchDegrees = MinPitch;
            if (!Orthographic && PitchDegrees > MaxPitch) PitchDegrees = MaxPitch;
            if (Distance < MinDistance) Distance = MinDistance;
            if (Distance > MaxDistance) Distance = MaxDistance;
            YawDegrees = YawDegrees % 360.0;
            if (YawDegrees < 0) YawDegrees += 360.0;

            // Streaming terrain: panning is free, only bounded so float32 positions and the fixed
            // Mercator scale (set at the start latitude) stay accurate.
            TargetX = Math.Max(-WorldLimitMeters, Math.Min(WorldLimitMeters, TargetX));
            TargetZ = Math.Max(-WorldLimitMeters, Math.Min(WorldLimitMeters, TargetZ));
        }

        public const double WorldLimitMeters = 250000.0;

        private double _smoothGround;
        private double _groundOffset, _prevTargetX, _prevTargetZ, _prevRaw;
        private long _prevClockMs;
        private const double GroundSettleSeconds = 0.25;
        private bool _groundInit;

        /// <summary>Ground metres per screen pixel at the orbit target - the scale for turning a
        /// drag into a pan so the ground under the finger follows it.</summary>
        public double MetersPerPixel(double viewportHeightPx)
        {
            return 2.0 * Distance * Math.Tan(FovDegrees * Math.PI / 360.0) / Math.Max(1.0, viewportHeightPx);
        }

        /// <summary>Pans the orbit target so the ground follows a finger drag of (dx, dy)
        /// screen pixels. Forward motion is divided by sin(pitch): looking down at a slant,
        /// a pixel of vertical screen travel covers more ground than a pixel of horizontal.</summary>
        public void PanByPixels(double dx, double dy, double viewportHeightPx)
        {
            double mpp = MetersPerPixel(viewportHeightPx);
            double yaw = YawDegrees * Math.PI / 180.0;
            double rightX = Math.Cos(yaw), rightZ = -Math.Sin(yaw);
            double fwdX = Math.Sin(yaw), fwdZ = Math.Cos(yaw);
            double sinPitch = Math.Max(0.15, Math.Sin(PitchDegrees * Math.PI / 180.0));

            double groundRight = dx * mpp;
            double groundForward = -dy * mpp / sinPitch;
            TargetX -= rightX * groundRight + fwdX * groundForward;
            TargetZ -= rightZ * groundRight + fwdZ * groundForward;
        }

        /// <summary>Eye and look-at points in LOCAL space with altitude already scaled by the
        /// vertical exaggeration, so they match what the vertex shader draws.</summary>
        public void ComputeEye(IHeightSource field, double exaggeration,
                               out double eyeX, out double eyeY, out double eyeZ,
                               out double lookX, out double lookY, out double lookZ)
        {
            double yaw = YawDegrees * Math.PI / 180.0;
            double pitch = PitchDegrees * Math.PI / 180.0;

            lookX = TargetX;
            lookZ = TargetZ;

            // Height of the look-at point, two corrections so the camera does not bob:
            //  - low-pass filtered: the height under the target changes in jumps whenever a finer terrain
            //    tile loads or panning crosses a ridge, and the whole view would jump with it;
            //  - faded out with distance: zoomed far out (tens of km) the ground under the target has no
            //    business moving the camera, a 9 km summit would lift it 9 km. Above ~12 km it orbits
            //    sea level; below ~3 km it follows the ground fully.
            // Panning along a slope must follow the ground exactly (a per-frame low-pass lagged ~40 m behind
            // and kept sinking after the finger lifted). So: the height under the target is read fresh, and
            // only the jumps caused by the DATA changing (a finer tile loading, a different source zoom) are
            // eased out. Each frame the previous target is re-read from the same current data; any difference
            // from what that point read last frame is a data change, and is cancelled in _groundOffset, which
            // then decays with a time constant (not a per-frame fraction, so it is frame-rate independent).
            int srcZoom = 0;
            var qt = field as TerrainQuadtree;
            double groundNow = qt != null ? qt.HeightAtZoom(TargetX, TargetZ, out srcZoom) : field.HeightAt(TargetX, TargetZ);
            long clockMs = _dbgClock.ElapsedMilliseconds;
            if (!_groundInit)
            {
                _groundOffset = 0.0;
                _groundInit = true;
            }
            else
            {
                double prevNow = field.HeightAt(_prevTargetX, _prevTargetZ);
                _groundOffset -= prevNow - _prevRaw;                         // cancel the data-swap jump
                double dtSec = Math.Max(0.0, Math.Min(0.5, (clockMs - _prevClockMs) / 1000.0));
                _groundOffset *= Math.Exp(-dtSec / GroundSettleSeconds);
                if (Math.Abs(_groundOffset) < 0.01) _groundOffset = 0.0;
            }
            _prevTargetX = TargetX; _prevTargetZ = TargetZ; _prevRaw = groundNow; _prevClockMs = clockMs;
            _smoothGround = groundNow + _groundOffset;
            double t = Math.Max(0.0, Math.Min(1.0, (Distance - 3000.0) / 9000.0));
            double follow = 1.0 - t * t * (3.0 - 2.0 * t);
            lookY = _smoothGround * follow * exaggeration;

            if (Orthographic)
            {
                // Far above everything so no peak can poke through the near plane; Distance is
                // not an eye height here, it sets the ortho extent.
                eyeX = lookX; eyeZ = lookZ;
                eyeY = lookY + OrthoEyeHeight * Math.Max(1.0, exaggeration);
                return;
            }

            double horizontal = Distance * Math.Cos(pitch);
            eyeX = lookX - Math.Sin(yaw) * horizontal;
            eyeZ = lookZ - Math.Cos(yaw) * horizontal;
            eyeY = lookY + Distance * Math.Sin(pitch);

            double ground = field.HeightAt(eyeX, eyeZ) * exaggeration + MinClearanceMeters;
            bool clamped = eyeY < ground;
            if (clamped) eyeY = ground;

            // Diagnostics for the 'camera steps while following a slope' problem: one line per frame in
            // which the target moved (so nothing is written while idle), capped at 600 lines per move burst.
            long nowMs = _dbgClock.ElapsedMilliseconds;
            double moved = Math.Sqrt((TargetX - _dbgX) * (TargetX - _dbgX) + (TargetZ - _dbgZ) * (TargetZ - _dbgZ));
            if (moved > 0.05)
            {
                if (nowMs - _dbgLastMs > 1500) _dbgLines = 0;
                if (_dbgLines++ < 600)
                    Terrain3DLog.Write("camh dt=" + (nowMs - _dbgLastMs) + " move=" + moved.ToString("0.00") +
                        " dist=" + Distance.ToString("0") + " raw=" + groundNow.ToString("0.0") + " z" + srcZoom +
                        " smooth=" + _smoothGround.ToString("0.0") + " look=" + lookY.ToString("0.0") +
                        " eye=" + eyeY.ToString("0.0") + (clamped ? " CLAMP" : ""));
                _dbgLastMs = nowMs;
            }
            _dbgX = TargetX; _dbgZ = TargetZ;
        }

        private readonly System.Diagnostics.Stopwatch _dbgClock = System.Diagnostics.Stopwatch.StartNew();
        private long _dbgLastMs;
        private int _dbgLines;
        private double _dbgX, _dbgZ;
    }
}
