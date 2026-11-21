using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.UI.Xaml;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Sharing;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Sharing
{
    /// <summary>
    /// Location sharing on the map (br4-research/PHONE-ACCOUNT-SHARING-PLAN.md):
    ///  - uploads this phone's position while the app is open (at most every 2 minutes, only when sharing is switched on in Settings),
    ///  - polls GET subscriptions/me (people who share with me + my own devices) and draws them as markers, all of them while the "Moje Mapy" panel
    ///    is open and otherwise only those marked "show on the map",
    ///  - publishes the list for the panel (SharingListChanged) and a tap on a marker (SharingMarkerTapped).
    /// Polling: every 10 s while something is shown, otherwise every 15 minutes (the web's cadence), nothing at all while signed out.
    /// The full list is loaded first, then the small "current" call is merged in; the full list is reloaded when the set of ids changes.
    /// </summary>
    public sealed class SharingModule : IMapModule, IMapTapTarget
    {
        public string Id => "Sharing";

        /// <summary>Under search pins (60) and POI icons (50) would be wrong for a friend's marker; just below pins.</summary>
        public int TapPriority => 55;

        private const string SetName = "sharing";
        private static readonly TimeSpan FastPoll = TimeSpan.FromSeconds(10), SlowPoll = TimeSpan.FromMinutes(15);

        private IModuleContext _context;
        private DispatcherTimer _timer;
        private List<ShareSubscription> _items = new List<ShareSubscription>();
        private string _error;
        private bool _loading, _panelOpen, _busy, _fullLoaded;
        private DateTimeOffset _lastUploadAttempt = DateTimeOffset.MinValue;
        private bool _uploading;
        /// <summary>Subscriptions the user flew to: their marker stays on the map after the panel closes (this session only).</summary>
        private readonly HashSet<string> _forced = new HashSet<string>();

        public void Initialize(IModuleContext context)
        {
            _context = context;
            ShareSprites.DefineAll(context.Scene.Overlays);

            // sign-in / sign-out / sharing switched in Settings: reload and redraw
            SharingService.StateChanged += () => context.Ui.RunOnUiThread(() => context.Bus.Publish(new SharingStateChanged()));
            var ignoredBg = SharingService.EnsureBackgroundAsync();

            context.Bus.Subscribe<GpsFixChanged>(OnGpsFix);
            context.Bus.Subscribe<SharingRefreshRequested>(_ => { _fullLoaded = false; var ignored = PollAsync(); });
            context.Bus.Subscribe<SharingStateChanged>(_ => { _fullLoaded = false; Reschedule(); var ignored = PollAsync(); });
            context.Bus.Subscribe<SharingFocusRequested>(msg =>
            {
                ShareSubscription s = _items.Find(x => x.SubscriptionId == msg.SubscriptionId);
                if (s == null || !s.HasPosition) return;
                _forced.Add(s.SubscriptionId);
                Rebuild();
                context.Bus.Publish(new CenterMapRequested { Latitude = s.Lat, Longitude = s.Lon });
            });
            context.Bus.Subscribe<SharingPanelOpenChanged>(msg =>
            {
                _panelOpen = msg.Open;
                Rebuild();
                Reschedule();
                if (msg.Open) { var ignored = PollAsync(); }
            });

            _timer = new DispatcherTimer { Interval = FastPoll };
            _timer.Tick += (s, e) => { var ignored = PollAsync(); };
            _timer.Start();
            Reschedule();
            // grey markers when a position gets too old, even between two (slow) polls
            var greyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            greyTimer.Tick += (s, e) => Rebuild();
            greyTimer.Start();
            // first load shortly after start, not while the map is still opening
            var kick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            kick.Tick += (s, e) => { kick.Stop(); var ignored = PollAsync(); };
            kick.Start();
        }

        public void OnViewChanged(MapViewState view) { }

        // ----- upload while the app is open -----

        private void OnGpsFix(GpsFixChanged fix)
        {
            if (!fix.HasFix || _uploading) return;
            if (!SharingSettings.Enabled || SharingSettings.Paused || !SharingSettings.ForegroundUpload || !AccountStore.HasAccount) return;
            if (DateTimeOffset.UtcNow - _lastUploadAttempt < TimeSpan.FromSeconds(SharingSettings.ForegroundSeconds)) return;
            _lastUploadAttempt = DateTimeOffset.UtcNow;
            var ignored = UploadAsync(fix);
        }

        private async Task UploadAsync(GpsFixChanged fix)
        {
            _uploading = true;
            try
            {
                double? az = fix.HeadingDegrees >= 0 ? (double?)fix.HeadingDegrees : null;
                string r = await PositionUploader.UploadAsync(fix.Latitude, fix.Longitude, fix.AccuracyMeters > 0 ? fix.AccuracyMeters : 50, az, fix.Timestamp, "app");
                _context.Log.Info(Id, "foreground upload: " + r);
                if (r == "ok") { _fullLoaded = false; var ignored = PollAsync(); } // our own device sharing just appeared / moved
            }
            catch (Exception ex) { _context.Log.Error(Id, "foreground upload failed", ex); }
            finally { _uploading = false; }
        }

        // ----- polling -----

        private bool AnyShown { get { foreach (ShareSubscription s in _items) if (s.ShowOnMap) return true; return false; } }

        private void Reschedule()
        {
            TimeSpan want = (_panelOpen || AnyShown) ? FastPoll : SlowPoll;
            if (_timer.Interval != want) _timer.Interval = want;
        }

        private async Task PollAsync()
        {
            if (_busy) return;
            if (!AccountStore.HasAccount)
            {
                if (_items.Count > 0 || _error != null) { _items = new List<ShareSubscription>(); _error = null; _fullLoaded = false; Rebuild(); Publish(); }
                return;
            }
            _busy = true;
            try
            {
                if (!_fullLoaded)
                {
                    _loading = _items.Count == 0; if (_loading) Publish();
                    ApiResponse r = await SharePositionApi.GetSubscriptionsAsync();
                    _loading = false;
                    if (r.Ok && r.Json != null)
                    {
                        _items = SharingParser.ParseSubscriptions(r.Json);
                        _error = null;
                        _fullLoaded = true;
                    }
                    else _error = r.Short;
                }
                else
                {
                    ApiResponse r = await SharePositionApi.GetCurrentAsync(null);
                    if (r.Ok && r.Json != null && r.Json.ContainsKey("items") && r.Json["items"].ValueType == JsonValueType.Array)
                    {
                        _error = null;
                        bool unknown = false;
                        foreach (IJsonValue v in r.Json.GetNamedArray("items"))
                        {
                            if (v.ValueType != JsonValueType.Object) continue;
                            JsonObject o = v.GetObject();
                            string id = o.ContainsKey("subscriptionId") && o["subscriptionId"].ValueType == JsonValueType.String ? o.GetNamedString("subscriptionId") : null;
                            ShareSubscription s = id == null ? null : _items.Find(x => x.SubscriptionId == id);
                            if (s == null) unknown = true; else SharingParser.Merge(s, o);
                        }
                        if (unknown) _fullLoaded = false;   // a sharing started or ended: reload the full list next time (immediately)
                    }
                    else _error = r.Short;
                }
            }
            catch (Exception ex)
            {
                _loading = false;
                _error = ex.GetType().Name;
                _context.Log.Error(Id, "poll failed", ex);
            }
            finally { _busy = false; }

            Rebuild();
            Reschedule();
            Publish();
            if (!_fullLoaded && _error == null) { var again = PollAsync(); }
        }

        private void Publish()
        {
            _context.Bus.Publish(new SharingListChanged { Items = new List<ShareSubscription>(_items), Loading = _loading, Error = _error });
        }

        // ----- markers -----

        private void Rebuild()
        {
            OverlayModel overlays = _context.Scene.Overlays;
            var markers = new List<MapMarker>();
            for (int i = 0; i < _items.Count; i++)
            {
                ShareSubscription s = _items[i];
                if (!s.HasPosition || !(_panelOpen || s.ShowOnMap || _forced.Contains(s.SubscriptionId))) continue;
                bool live = s.IsLive;
                markers.Add(new MapMarker
                {
                    Texture = ShareSprites.Id(s.IsDevice, live ? s.ColorIndex : -1),
                    Lat = s.Lat,
                    Lon = s.Lon,
                    Tappable = true,
                    Id = i,
                    Title = s.Title,
                    LiftMeters = 3f,
                });
            }
            if (markers.Count == 0) overlays.RemoveMarkers(SetName); else overlays.SetMarkers(SetName, markers);
        }

        // ----- IMapTapTarget -----

        public bool TryHandleTap(MapTapContext tap)
        {
            if (_items.Count == 0) return false;
            foreach (TerrainPickInfo info in _context.Scene.PickAll(tap.ScreenX, tap.ScreenY, tap.SlopPixels))
            {
                if (info.Source != "marker:" + SetName) continue;
                int idx = (int)info.PoiId;
                if (idx < 0 || idx >= _items.Count) continue;
                _context.Bus.Publish(new SharingMarkerTapped { SubscriptionId = _items[idx].SubscriptionId });
                return true;
            }
            return false;
        }
    }
}
