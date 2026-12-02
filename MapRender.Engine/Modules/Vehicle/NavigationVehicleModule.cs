using System;
using System.Collections.Generic;
using System.Diagnostics;
using MapRender.Route;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Vehicle
{
    /// <summary>
    /// While a route is being navigated, shows a 3D model of what the user is travelling in at their own position, turned the way the route
    /// goes (3D view only - the renderer skips models in the flat map). In a public-transport route the vehicle follows the current leg, so it
    /// changes tram -> walking figure -> bus along the way; a walking route is the walking figure throughout. Which vehicles have a model is the
    /// catalog below: adding one (a car, a train) is a model file and a line there; a vehicle without a model shows nothing. A model with an
    /// animation (the walking figure) plays it while the user is actually moving and stands still otherwise.
    /// </summary>
    public sealed class NavigationVehicleModule : IMapModule
    {
        public string Id => "NavigationVehicle";

        private const string ModelSet = "vehicle";
        private const int WalkFastCriterion = 131, WalkTouristCriterion = 132;     // RoutePlanPage's walking route criteria
        private const double MovingMetersPerSecond = 0.4;

        private enum Kind { None, Tram, Bus, Train, Walk, Car }

        private sealed class VehicleModel
        {
            public string MeshId, MdlUri;
            public string[] TextureUris;
            /// <summary>The least length the model may have on screen when zoomed out, physical pixels (the walking figure is a person, so it needs more).</summary>
            public float MinLengthPx;
            /// <summary>Size relative to the real one (also when zoomed in close).</summary>
            public float Scale = 1f;
            /// <summary>Further cars of the same model coupled behind it, back to back (the train's model is one driving car).</summary>
            public int Trailers;
        }

        /// <summary>What has a model so far: the tram, the bus, the train and the walking figure.</summary>
        private static readonly Dictionary<Kind, VehicleModel> Catalog = new Dictionary<Kind, VehicleModel>
        {
            { Kind.Tram, new VehicleModel { MeshId = "tram-t3", MdlUri = "ms-appx:///Assets/3DModels/t3.mdl", TextureUris = new[] { "ms-appx:///Assets/3DModels/t3_k2.png" }, MinLengthPx = 145, Scale = 1.56f } },
            { Kind.Bus, new VehicleModel { MeshId = "bus-urbino", MdlUri = "ms-appx:///Assets/3DModels/bus.mdl", TextureUris = new[] { "ms-appx:///Assets/3DModels/bus.png" }, MinLengthPx = 132, Scale = 1.56f } },
            { Kind.Train, new VehicleModel { MeshId = "train-460", MdlUri = "ms-appx:///Assets/3DModels/train.mdl", TextureUris = TrainTextures(), MinLengthPx = 165, Scale = 1.95f, Trailers = 1 } },
            { Kind.Car, new VehicleModel { MeshId = "car-mx5", MdlUri = "ms-appx:///Assets/3DModels/car.mdl", TextureUris = CarTextures(), MinLengthPx = 110, Scale = 1.7f } },
            { Kind.Walk, new VehicleModel { MeshId = "walker", MdlUri = "ms-appx:///Assets/3DModels/walker.mdl", TextureUris = new[] { "ms-appx:///Assets/3DModels/walker.png" }, MinLengthPx = 130 } },
        };

        /// <summary>The car's 9 textures (car_0 ... car_8, in the slot order of its .mdl).</summary>
        private static string[] CarTextures()
        {
            var uris = new string[9];
            for (int i = 0; i < uris.Length; i++) uris[i] = "ms-appx:///Assets/3DModels/car_" + i + ".png";
            return uris;
        }

        /// <summary>The train's 12 textures (train_0 ... train_11, in the slot order of its .mdl).</summary>
        private static string[] TrainTextures()
        {
            var uris = new string[12];
            for (int i = 0; i < uris.Length; i++) uris[i] = "ms-appx:///Assets/3DModels/train_" + i + ".png";
            return uris;
        }

        private IModuleContext _context;
        private bool _routeActive;
        private bool _walkingRoute;
        private bool _carRoute;             // a drive (criterions 11x), not a public transport trip
        private bool _hasPosition;
        private double _latitude, _longitude;
        private double _heading;
        private bool _hasHeading;
        private Kind _leg = Kind.None;

        // The path travelled, newest first (degrees): what the cars coupled behind the vehicle follow.
        private readonly List<double> _trailLat = new List<double>(), _trailLon = new List<double>();
        private const double TrailPointSpacingMeters = 1.5, TrailKeepMeters = 150.0;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _speedMetersPerSecond;
        private double _receiverSpeed;       // the GPS receiver's own speed of the last fix (m/s)
        private double _receiverSpeedSeconds = -100;
        private double _lastLatitude, _lastLongitude, _lastSeconds;
        private bool _hasLast;

        public void Initialize(IModuleContext context)
        {
            _context = context;
            foreach (VehicleModel model in Catalog.Values)
            {
                var ignored = AssetModels.DefineAsync(context.Scene.Overlays, model.MeshId, model.MdlUri, model.TextureUris);
            }

            context.Bus.Subscribe<RoutePlanAdopted>(msg =>
            {
                _routeActive = true;
                _walkingRoute = msg.Criterion == WalkFastCriterion || msg.Criterion == WalkTouristCriterion;
                _carRoute = msg.Criterion / 10 == 11;
                Refresh();
            });
            context.Bus.Subscribe<RoutePlanCleared>(_ =>
            {
                _routeActive = false;
                _walkingRoute = false;
                _carRoute = false;
                _leg = Kind.None;
                _hasHeading = false;
                Refresh();
            });

            // The receiver reports its own speed with every fix (from the Doppler shift: it knows it at once, where the speed worked out from
            // positions takes a while to build up).
            context.Bus.Subscribe<GpsFixChanged>(msg =>
            {
                if (!msg.HasFix) return;
                _receiverSpeed = double.IsNaN(msg.SpeedMps) || msg.SpeedMps < 0 ? 0 : msg.SpeedMps;
                _receiverSpeedSeconds = _clock.Elapsed.TotalSeconds;
                Refresh();
            });

            context.Bus.Subscribe<GpsSmoothedPositionChanged>(msg =>
            {
                TrackSpeed(msg.Latitude, msg.Longitude);
                RecordTrail(msg.Latitude, msg.Longitude);
                _latitude = msg.Latitude;
                _longitude = msg.Longitude;
                _hasPosition = true;
                // The GPS course only stands in until the route says which way it goes.
                if (!_hasHeading && msg.HasBearing) _heading = msg.BearingDegrees;
                Refresh();
            });

            context.Bus.Subscribe<RouteProgressChanged>(msg =>
            {
                _leg = KindOf(msg.CurrentTransitItem);
                if (!double.IsNaN(msg.BearingAheadDegrees)) { _heading = msg.BearingAheadDegrees; _hasHeading = true; }
                Refresh();
            });
        }

        public void OnViewChanged(MapViewState view) { }

        private static Kind KindOf(RouteTransitLeg leg)
        {
            if (leg == null) return Kind.None;
            if (leg.Kind == RouteLegKind.Walk) return Kind.Walk;
            if (leg.Kind == RouteLegKind.Ride && leg.VehicleKind == RouteVehicleKind.Tram) return Kind.Tram;
            if (leg.Kind == RouteLegKind.Ride && leg.VehicleKind == RouteVehicleKind.Bus) return Kind.Bus;
            if (leg.Kind == RouteLegKind.Ride && leg.VehicleKind == RouteVehicleKind.Train) return Kind.Train;
            return Kind.None;
        }

        private static double MetersBetween(double lat1, double lon1, double lat2, double lon2)
        {
            double dy = (lat2 - lat1) * 111320.0;
            double dx = (lon2 - lon1) * 111320.0 * Math.Cos(lat1 * Math.PI / 180.0);
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Adds the position to the path when it is far enough from the last recorded point, and drops what is further back than needed.</summary>
        private void RecordTrail(double latitude, double longitude)
        {
            if (_trailLat.Count == 0 || MetersBetween(_trailLat[0], _trailLon[0], latitude, longitude) >= TrailPointSpacingMeters)
            {
                _trailLat.Insert(0, latitude);
                _trailLon.Insert(0, longitude);
            }
            double length = 0;
            for (int i = 1; i < _trailLat.Count; i++)
            {
                length += MetersBetween(_trailLat[i - 1], _trailLon[i - 1], _trailLat[i], _trailLon[i]);
                if (length > TrailKeepMeters)
                {
                    _trailLat.RemoveRange(i + 1, _trailLat.Count - i - 1);
                    _trailLon.RemoveRange(i + 1, _trailLon.Count - i - 1);
                    break;
                }
            }
        }

        /// <summary>The ground speed, smoothed over a couple of seconds, from the smoothed position stream.</summary>
        private void TrackSpeed(double latitude, double longitude)
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (_hasLast && now > _lastSeconds)
            {
                double dy = (latitude - _lastLatitude) * 111320.0;
                double dx = (longitude - _lastLongitude) * 111320.0 * Math.Cos(latitude * Math.PI / 180.0);
                double speed = Math.Sqrt(dx * dx + dy * dy) / (now - _lastSeconds);
                double blend = Math.Min(1.0, (now - _lastSeconds) / 2.0);
                _speedMetersPerSecond += (speed - _speedMetersPerSecond) * blend;
            }
            _lastLatitude = latitude; _lastLongitude = longitude; _lastSeconds = now; _hasLast = true;
        }

        private void Refresh()
        {
            OverlayModel overlays = _context.Scene.Overlays;
            Kind kind = _leg != Kind.None ? _leg : (_walkingRoute ? Kind.Walk : (_carRoute ? Kind.Car : Kind.None));
            VehicleModel model;
            if (!_routeActive || !_hasPosition || !Catalog.TryGetValue(kind, out model))
            {
                overlays.RemoveModels(ModelSet);
                return;
            }
            double speed = Math.Max(_speedMetersPerSecond, _clock.Elapsed.TotalSeconds - _receiverSpeedSeconds < 3.0 ? _receiverSpeed : 0.0);
            overlays.SetModels(ModelSet, new List<MapModel>
            {
                new MapModel
                {
                    Mesh = model.MeshId, MinLengthPx = model.MinLengthPx, Scale = model.Scale, Lat = _latitude, Lon = _longitude, HeadingDegrees = (float)_heading,
                    Trailers = model.Trailers, TrailersReversed = true,
                    TrailLat = model.Trailers > 0 ? _trailLat.ToArray() : null,
                    TrailLon = model.Trailers > 0 ? _trailLon.ToArray() : null,
                    Animate = speed > MovingMetersPerSecond,
                    ReflectionSpeedMps = kind == Kind.Car ? (float)speed : 0f,
                },
            });
        }
    }
}
