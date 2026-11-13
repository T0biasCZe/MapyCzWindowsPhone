using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Modules.Gps
{
    /// <summary>
    /// "Center on my current GPS position" button - bottom-right, immediately to the left of
    /// CompassModule, matching the layout the user asked for. Same self-positioning Chrome-band
    /// pattern as CompassModule/SpinnerModule (see CompassModule's doc comment for why: a bare
    /// Canvas ignores XAML alignment on its children, so every Chrome overlay positions itself
    /// against the live viewport size instead).
    ///
    /// Wired now that GpsMarkerModule owns a real Geolocator: this module never talks to that
    /// one directly (modules only ever meet on the Bus), it just caches the latest GpsFixChanged
    /// and, on tap, publishes CenterOnGpsRequested for MapView - which owns the only mutable
    /// MapViewTransform - to act on. Same ask-don't-do indirection as ResetRotationRequested.
    /// Before the first fix arrives the button dims and its tap is a no-op, so it visibly
    /// signals "no position yet" rather than silently doing nothing.
    /// </summary>
    public sealed class GpsButtonModule : IMapModule, IMapOverlay
    {
        public string Id => "GpsButton";
        public MapLayerBand Band => MapLayerBand.Chrome;

        // Same Size/Margin as CompassModule so the two sit flush against each other visually;
        // Gap is the breathing room between this button and the compass to its right.
        private const double Size = 96; // 1.5x the original 64, per explicit user request
        private const double Margin = 16;
        private const double Gap = 8;

        private Canvas _root;

        public object CreateLayerVisual()
        {
            _root = new Canvas { Width = Size, Height = Size };

            var background = new Ellipse
            {
                Width = Size,
                Height = Size,
                Fill = new SolidColorBrush(Color.FromArgb(0xC0, 0x20, 0x20, 0x20)),
            };
            _root.Children.Add(background);

            // Classic "my location" glyph - crosshair ring + filled center dot, drawn from
            // primitives rather than depending on an icon font (same reasoning as the search-
            // bar glyph in MapView.xaml). All measurements below were sized for the original
            // Size=64 and are kept proportional (scale = Size/64) now that Size is a variable
            // multiple of that.
            double c = Size / 2;
            double scale = Size / 64.0;
            double ringDiameter = 22 * scale;
            double dotDiameter = 8 * scale;
            double spokeInner = 15 * scale;
            double spokeOuter = 20 * scale;

            var ring = new Ellipse
            {
                Width = ringDiameter,
                Height = ringDiameter,
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 2.5,
            };
            Canvas.SetLeft(ring, c - ringDiameter / 2);
            Canvas.SetTop(ring, c - ringDiameter / 2);
            _root.Children.Add(ring);

            var dot = new Ellipse
            {
                Width = dotDiameter,
                Height = dotDiameter,
                Fill = new SolidColorBrush(Colors.White),
            };
            Canvas.SetLeft(dot, c - dotDiameter / 2);
            Canvas.SetTop(dot, c - dotDiameter / 2);
            _root.Children.Add(dot);

            AddSpoke(c, c - spokeOuter, c, c - spokeInner);
            AddSpoke(c, c + spokeInner, c, c + spokeOuter);
            AddSpoke(c - spokeOuter, c, c - spokeInner, c);
            AddSpoke(c + spokeInner, c, c + spokeOuter, c);

            _root.Tapped += Root_Tapped;
            ApplyFixOpacity(); // dimmed until the first fix - see the class doc comment

            return _root;
        }

        private void AddSpoke(double x1, double y1, double x2, double y2)
        {
            _root.Children.Add(new Line
            {
                X1 = x1,
                Y1 = y1,
                X2 = x2,
                Y2 = y2,
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 2.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }

        private IModuleContext _context;
        private bool _hasFix;
        private double _fixLatitude, _fixLongitude;
        private MapViewState _latestView;
        private double _bottomObscuredHeight;

        /// <summary>Dimmed until the first fix lands - see the class doc comment. 1.0 once
        /// there's somewhere to actually center on.</summary>
        private const double NoFixOpacity = 0.45;

        public void Initialize(IModuleContext context)
        {
            _context = context;

            // No element access here - Initialize runs BEFORE CreateLayerVisual (ModuleHost.
            // Register calls it), so _root doesn't exist yet. The initial dimmed state is set in
            // CreateLayerVisual instead, and the handler below null-guards for the same reason.
            context.Bus.Subscribe<GpsFixChanged>(msg =>
            {
                _hasFix = msg.HasFix;
                _fixLatitude = msg.Latitude;
                _fixLongitude = msg.Longitude;
                ApplyFixOpacity();
            });

            // PHONE-SEARCH-UI-PLAN.md follow-on - the results drawer/card docks at the bottom of
            // the screen and would otherwise sit on top of this button. Reposition uses
            // _latestView (cached from OnViewChanged, which doesn't itself fire just because the
            // drawer opened/closed) rather than waiting for the next real view change.
            context.Bus.Subscribe<BottomPanelHeightChanged>(msg =>
            {
                _bottomObscuredHeight = msg.Height;
                Reposition();
            });
        }

        private void ApplyFixOpacity()
        {
            if (_root == null) return;
            _root.Opacity = _hasFix ? 1.0 : NoFixOpacity;
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
            _latestView = view;
            Reposition();
        }

        private void Reposition()
        {
            if (_root == null || _latestView.ViewportWidth <= 0 || _latestView.ViewportHeight <= 0) return;

            // One compass-width-plus-gap further left than CompassModule's own position.
            Canvas.SetLeft(_root, _latestView.ViewportWidth - Size - Margin - Gap - Size);
            // _bottomObscuredHeight arrives in DIPs (BottomPanelHeightChanged carries a XAML
            // layout height) while everything else here is physical pixels - convert, or the
            // button under-shifts by the display scale and stays hidden behind the panel. Real
            // on-device bug, 2026-09-12; see MapViewState.DisplayScale.
            double scale = _latestView.DisplayScale > 0 ? _latestView.DisplayScale : 1.0;
            Canvas.SetTop(_root, _latestView.ViewportHeight - Size - Margin - _bottomObscuredHeight * scale);
        }

        private void Root_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            if (!_hasFix) return; // nothing to center on yet - the dimmed button already says so
            _context.Bus.Publish(new CenterOnGpsRequested { Latitude = _fixLatitude, Longitude = _fixLongitude });
        }
    }
}
