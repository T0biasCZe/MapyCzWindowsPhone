using System;
using System.Collections.Generic;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using MapRender.Search;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;

namespace MapyCzWpClientRT.Modules.Search
{
    /// <summary>
    /// PHONE-SEARCH-UI-PLAN.md's map-space half of search - numbered pins for the drawer's
    /// results, collapsing to just the selected one for the card. Deliberately built AFTER
    /// Controls/SearchPanel (already driving real search data), per explicit request, so this
    /// never needed fabricated test data - it only ever reacts to SearchResultsChanged/
    /// SearchSelectionChanged/SearchCleared, published by that control.
    ///
    /// Structurally a stripped-down PoiModule: positions stored in MAP space
    /// (RecomputeMapPositions), re-projected to screen space every OnViewChanged
    /// (Reposition) - never cached across frames (HANDOFF invariant #4), same reasoning
    /// PoiModule.RepositionActiveIcons documents. Taps answered geometrically at tap time
    /// (TryHandleTap), same as PoiModule/PoiHitTester - not reused directly since PoiHitTarget
    /// is typed to PoiPlacement, not SearchResultItem.
    /// </summary>
    public sealed class SearchPinsModule : IMapModule, IMapOverlay, IMapTapTarget
    {
        public string Id => "SearchPins";
        public MapLayerBand Band => MapLayerBand.Markers;

        /// <summary>Same band as GpsMarkerModule's dot, above PoiIcons (50) - a search pin
        /// should win a tap over a POI icon sitting under it. See IMapTapTarget's own doc
        /// comment table (PHONE-APP-PLAN.md's suggested ordering).</summary>
        public int TapPriority => 60;

        // Balloon PNGs (Assets/Baloons/) - the SAME asset family the desktop/original mapy.cz
        // client uses for its own map pins, per explicit request replacing an earlier numbered-
        // circle placeholder. Anchor point is NOT the image centre (the balloon's tip, near the
        // bottom, is the real map position) - measured directly off BalloonRedNormal.png:
        // 67x106, anchor (33,92). BalloonRedNormalSelected.png (91x152) has no separately
        // measured anchor; its anchor here is computed by scaling the normal one's anchor
        // FRACTION (0.4925, 0.8679) by the selected image's own size - close by construction, but
        // unverified on-device, nudge if the selected balloon's tip looks off.
        private const string NormalGlyphPath = "ms-appx:///Assets/Baloons/BalloonRedNormal.png";
        private const string SelectedGlyphPath = "ms-appx:///Assets/Baloons/BalloonRedNormalSelected.png";
        private const double NormalWidth = 67, NormalHeight = 106, NormalAnchorX = 33, NormalAnchorY = 92;
        private const double SelectedWidth = 91, SelectedHeight = 152;
        private const double SelectedAnchorX = SelectedWidth * (NormalAnchorX / NormalWidth);
        private const double SelectedAnchorY = SelectedHeight * (NormalAnchorY / NormalHeight);

        // Touch target independent of the balloon's own (tall, asymmetric-about-its-anchor)
        // shape - PoiHitTester-style "inflate the anchor point by this much" rather than the
        // image's literal bounding box, which would make the touch area extend mostly upward
        // from the real position.
        private const double TouchHalfSize = 22;

        private IModuleContext _context;
        private Canvas _canvas;
        private MapViewState _latestView;
        private BitmapImage _normalGlyph, _selectedGlyph;

        private List<SearchResultItem> _results = new List<SearchResultItem>();
        private int _selectedIndex = -1;

        // Map-space positions, one per _results entry - fixed once computed (a result's lat/lon
        // never moves), recomputed only when the result set itself changes.
        private double[] _mapX = new double[0];
        private double[] _mapY = new double[0];

        /// <summary>One currently-drawn pin. Rebuilt (element churn) only when WHICH pins are
        /// shown changes - state 3 shows every result, state 4 collapses to just the selected
        /// one, per the plan. AnchorX/Y carried per-pin (not read off Visual.Width/Height) since
        /// the normal and selected glyphs have different anchor points, not just different
        /// sizes.</summary>
        private struct ActivePin
        {
            public int Index;
            public Image Visual;
            public double AnchorX, AnchorY;
        }
        private readonly List<ActivePin> _activePins = new List<ActivePin>();

        public object CreateLayerVisual()
        {
            // IsHitTestVisible=false - same choice PoiModule's own canvas makes. A tap is
            // answered by TryHandleTap's geometric test, not XAML's per-element hit-testing.
            _canvas = new Canvas { IsHitTestVisible = false };

            // Loaded once here, not per-pin - CreateLayerVisual (unlike Initialize) is safe for
            // element/resource work, see module-init-before-visual's own lesson. Both variants
            // are shared BitmapImage instances across every pin that needs them.
            _normalGlyph = new BitmapImage(new Uri(NormalGlyphPath));
            _selectedGlyph = new BitmapImage(new Uri(SelectedGlyphPath));

            return _canvas;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;

            context.Bus.Subscribe<SearchResultsChanged>(msg =>
            {
                _results = msg.Results ?? new List<SearchResultItem>();
                _selectedIndex = -1; // a fresh result set always starts showing every pin
                RecomputeMapPositions();
                Rebuild();
            });

            // Bidirectional - see this message's own doc comment (Core/Messages.cs). Applies an
            // incoming selection (from a drawer-row tap OR the card's back button, both in
            // Controls/SearchPanel) without publishing it back out - TryHandleTap below is the
            // only place THIS module ever publishes one.
            context.Bus.Subscribe<SearchSelectionChanged>(msg =>
            {
                _selectedIndex = msg.Index;
                Rebuild();
            });

            context.Bus.Subscribe<SearchCleared>(_ =>
            {
                _results = new List<SearchResultItem>();
                _selectedIndex = -1;
                Rebuild();
            });
        }

        public void OnViewChanged(MapViewState view)
        {
            _latestView = view;
            Reposition();
        }

        private void RecomputeMapPositions()
        {
            _mapX = new double[_results.Count];
            _mapY = new double[_results.Count];
            for (int i = 0; i < _results.Count; i++)
                MapProjection.LatLonToMapPixels(_latestView, _results[i].Lat, _results[i].Lon, out _mapX[i], out _mapY[i]);
        }

        /// <summary>Rebuilds WHICH pins exist (element churn) - called only when the result set
        /// or the selection changes, never from OnViewChanged (that's Reposition's job, a cheap
        /// per-frame Canvas.Left/Top update with no element creation).</summary>
        private void Rebuild()
        {
            _canvas.Children.Clear();
            _activePins.Clear();

            if (_results.Count == 0) return;

            if (_selectedIndex >= 0 && _selectedIndex < _results.Count)
            {
                AddPin(_selectedIndex, selected: true);
            }
            else
            {
                for (int i = 0; i < _results.Count; i++) AddPin(i, selected: false);
            }

            Reposition();
        }

        private void AddPin(int index, bool selected)
        {
            var img = new Image
            {
                Source = selected ? _selectedGlyph : _normalGlyph,
                Width = selected ? SelectedWidth : NormalWidth,
                Height = selected ? SelectedHeight : NormalHeight,
                Stretch = Stretch.Fill,
            };

            _canvas.Children.Add(img);
            _activePins.Add(new ActivePin
            {
                Index = index,
                Visual = img,
                AnchorX = selected ? SelectedAnchorX : NormalAnchorX,
                AnchorY = selected ? SelectedAnchorY : NormalAnchorY,
            });
        }

        /// <summary>Cheap, O(active pin count) per-frame reposition - same "upright" pattern
        /// PoiModule.RepositionActiveIcons documents: only Canvas.Left/Top property sets, no
        /// element churn, so the pin sprite itself never rotates while its on-screen position
        /// correctly tracks the (possibly rotated) map.</summary>
        private void Reposition()
        {
            foreach (var pin in _activePins)
            {
                double screenX, screenY;
                MapProjection.MapToScreen(_latestView, _mapX[pin.Index], _mapY[pin.Index], out screenX, out screenY);
                Canvas.SetLeft(pin.Visual, screenX - pin.AnchorX);
                Canvas.SetTop(pin.Visual, screenY - pin.AnchorY);
            }
        }

        // ----- IMapTapTarget -----

        /// <summary>Nearest-first geometric hit test over the currently drawn pins - same shape
        /// as PoiHitTester.HitTest, inlined rather than reused since PoiHitTarget.Poi is typed
        /// to PoiPlacement, not SearchResultItem. Publishes SearchSelectionChanged on a hit;
        /// Controls/SearchPanel's own subscription (see its doc comment) turns that into showing
        /// the matching card, same as tapping that result's drawer row would.</summary>
        public bool TryHandleTap(MapTapContext context)
        {
            if (_activePins.Count == 0) return false;

            int bestIndex = -1;
            double bestDistSq = double.MaxValue;
            double half = TouchHalfSize + context.SlopPixels;
            foreach (var pin in _activePins)
            {
                double screenX, screenY;
                MapProjection.MapToScreen(context.View, _mapX[pin.Index], _mapY[pin.Index], out screenX, out screenY);
                double dx = context.ScreenX - screenX;
                double dy = context.ScreenY - screenY;
                if (dx < -half || dx > half || dy < -half || dy > half) continue;

                double distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq) { bestDistSq = distSq; bestIndex = pin.Index; }
            }

            if (bestIndex < 0) return false;

            _context.Bus.Publish(new SearchSelectionChanged { Index = bestIndex });
            return true;
        }
    }
}
