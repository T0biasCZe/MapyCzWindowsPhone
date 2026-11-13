using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Map;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>One physical stop pole to render on StopMapPage - id/lat/lon/designation only.
    /// Designation is resolved BEFORE this module is ever constructed (StopSignsClient's own
    /// batch "description" fetch, made by PlacePage/ConnectionPage while the user is still
    /// reading the schedule) - StopSignsModule itself never touches the network, see its own
    /// doc comment for why that matters.</summary>
    public sealed class StopSignEntry
    {
        public long Id;
        public double Lat;
        public double Lon;
        /// <summary>Already the short, per-pole label ("H1", "4") - StopSignsClient has already
        /// stripped the station-name prefix and the ♿ marker by the time this reaches here.</summary>
        public string Designation;
    }

    /// <summary>
    /// TRANSIT-UI-PLAN.md Screen 2 (StopMapPage) - renders a FIXED, already-known list of signs
    /// as upright designation badges. Mirrors PoiModule's own upright-canvas / MapToScreen
    /// positioning closely (same RotateAroundViewportCenter math via the same formula, Band
    /// directly above PoiIcons per the plan) but is deliberately much simpler: **no network at
    /// all**. Badges are drawn from primitives (a rounded Border + TextBlock, same "draw chrome
    /// from primitives" convention MapView's own hamburger/search icons already use), not
    /// fetched icon PNGs - reusing PoiModule's icon-catalog machinery here would mean a network
    /// round trip this page's whole point is to avoid (StopMapPage's entry doc comment: "no
    /// network at all on this page").
    ///
    /// The highlighted sign (set once at construction - reached via a ConnectionPage's own
    /// "Zobrazit stanoviště", never changes for this page's lifetime) renders larger and at full
    /// colour; every other sign is dimmed grey. With no highlight (reached from PlacePage's own
    /// button instead, highlightSignId == 0) every sign renders the same, full colour - so the
    /// per-badge styling is baked in once at CreateLayerVisual time, not recomputed per frame;
    /// only screen POSITION needs recomputing every OnViewChanged.
    /// </summary>
    public sealed class StopSignsModule : IMapModule, IMapOverlay
    {
        private const double HighlightScale = 1.4;

        private static readonly SolidColorBrush AccentRed = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));
        private static readonly SolidColorBrush DimGrey = new SolidColorBrush(Color.FromArgb(255, 0x99, 0x99, 0x99));
        private static readonly SolidColorBrush White = new SolidColorBrush(Colors.White);

        private readonly List<StopSignEntry> _signs;
        private readonly long _highlightSignId;

        private Canvas _canvas;
        private readonly Dictionary<long, Border> _badges = new Dictionary<long, Border>();

        public string Id => "StopSigns";
        public MapLayerBand Band => MapLayerBand.Markers;

        public StopSignsModule(List<StopSignEntry> signs, long highlightSignId)
        {
            _signs = signs ?? new List<StopSignEntry>();
            _highlightSignId = highlightSignId;
        }

        public object CreateLayerVisual()
        {
            // IsHitTestVisible=false - same choice PoiModule/LabelModule's own canvases make;
            // this page has nothing for a sign tap to do yet (v1 is display-only, see
            // TRANSIT-UI-PLAN.md's own Screen 2 section - no interaction beyond viewing is
            // specified there).
            _canvas = new Canvas { IsHitTestVisible = false };

            bool anyHighlight = _highlightSignId != 0;
            foreach (StopSignEntry sign in _signs)
            {
                bool highlighted = anyHighlight && sign.Id == _highlightSignId;

                var text = new TextBlock
                {
                    Text = string.IsNullOrEmpty(sign.Designation) ? "?" : sign.Designation,
                    FontSize = highlighted ? 18 : 15,
                    FontWeight = FontWeights.Bold,
                    Foreground = White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                var border = new Border
                {
                    MinWidth = 36,
                    Padding = new Thickness(8, 4, 8, 4),
                    CornerRadius = new CornerRadius(6),
                    Background = (anyHighlight && !highlighted) ? DimGrey : AccentRed,
                    BorderBrush = White,
                    BorderThickness = new Thickness(2),
                    Child = text,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                };
                if (highlighted) border.RenderTransform = new ScaleTransform { ScaleX = HighlightScale, ScaleY = HighlightScale };

                _canvas.Children.Add(border);
                _badges[sign.Id] = border;
            }

            return _canvas;
        }

        public void Initialize(IModuleContext context)
        {
            // No network, no background work, nothing to grab from context - see class doc comment.
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;

            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            double mapSize = tileSize * Math.Pow(2, view.Zoom);

            foreach (StopSignEntry sign in _signs)
            {
                Border badge;
                if (!_badges.TryGetValue(sign.Id, out badge)) continue;

                double mapX, mapY;
                LonLatToMapPixel(sign.Lon, sign.Lat, mapSize, out mapX, out mapY);

                double screenX, screenY;
                MapToScreen(view, mapX, mapY, out screenX, out screenY);

                // Measure so the badge is centred on its own actual rendered size (the
                // highlighted one is bigger) rather than a guessed constant - same reasoning as
                // PoiModule's own chooser popup centering.
                badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Size desired = badge.DesiredSize;
                double scale = highlightScaleOf(badge);
                Canvas.SetLeft(badge, screenX - desired.Width * scale / 2.0);
                Canvas.SetTop(badge, screenY - desired.Height * scale / 2.0);
            }
        }

        private static double highlightScaleOf(Border badge)
        {
            var scaleTransform = badge.RenderTransform as ScaleTransform;
            return scaleTransform != null ? scaleTransform.ScaleX : 1.0;
        }

        // Same formulas as PoiModule's own private helpers (unshared - a small amount of
        // duplication between two call sites, not worth a shared static-math type for this) -
        // see that class's own doc comments (LonLatToMapPixel/MapToScreen) for the reasoning.
        private static void LonLatToMapPixel(double lon, double lat, double mapSize, out double x, out double y)
        {
            x = (lon + 180.0) / 360.0 * mapSize;
            double sinLat = Math.Sin(lat * Math.PI / 180.0);
            y = (0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI)) * mapSize;
        }

        private static void MapToScreen(MapViewState view, double mapX, double mapY, out double screenX, out double screenY)
        {
            double tileSize = MapViewTransform.TileSize * (view.TileRenderScale > 0 ? view.TileRenderScale : 1.0);
            double mapSize = tileSize * Math.Pow(2, view.Zoom);
            double centerPx = view.CenterX * mapSize;
            double centerPy = view.CenterY * mapSize;
            double startX = Math.Round(centerPx - view.ViewportWidth / 2);
            double startY = Math.Round(centerPy - view.ViewportHeight / 2);
            double viewCenterX = view.ViewportWidth / 2.0;
            double viewCenterY = view.ViewportHeight / 2.0;
            double rad = view.RotationDegrees * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);

            double unrotatedX = mapX - startX;
            double unrotatedY = mapY - startY;
            double dx = unrotatedX - viewCenterX, dy = unrotatedY - viewCenterY;
            screenX = viewCenterX + dx * cos - dy * sin;
            screenY = viewCenterY + dx * sin + dy * cos;
        }
    }
}
