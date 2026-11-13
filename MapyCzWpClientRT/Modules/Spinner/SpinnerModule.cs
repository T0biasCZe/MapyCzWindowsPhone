using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Modules.Spinner
{
    /// <summary>
    /// Top-left loading indicator - shown while either of two DELIBERATELY NARROW signals is
    /// active: RendererModule's ActiveTileLabels.ZoomTilesLoading (true only from a ZOOM CHANGE
    /// until its own tiles finish - NOT ordinary overscan tiles streaming in during a plain pan,
    /// which would otherwise make the spinner run almost constantly and stop meaning anything -
    /// the user's own explicit ask: "it should only spin when tiles of a different zoom level
    /// are loading, so the user knows the zoom gesture was successful") or LabelModule's own
    /// background rebuild (LabelRebuildStateChanged - covers "re-rendering labels for a new
    /// rotation"). One combined indicator rather than two separate ones - the user just needs
    /// to know "something is still loading", not WHICH of the two.
    ///
    /// Chrome band, same self-positioning approach CompassModule uses (a bare Canvas doesn't
    /// support XAML alignment, so this positions itself via Canvas.Left/Top against the live
    /// viewport size every frame - cheap, one element).
    /// </summary>
    public sealed class SpinnerModule : IMapModule, IMapOverlay
    {
        public string Id => "Spinner";
        public MapLayerBand Band => MapLayerBand.Chrome;

        private const double Size = 32;
        private const double Margin = 16;
        private const double TickIntervalMs = 30;
        private const double DegreesPerTick = 15;

        private Canvas _root;
        private RotateTransform _spinTransform;
        private DispatcherTimer _timer;

        private bool _zoomTilesLoading;
        private bool _labelsInFlight;

        public object CreateLayerVisual()
        {
            _root = new Canvas { Width = Size, Height = Size, Visibility = Visibility.Collapsed };

            // Dashed ring, rotated continuously - reads as "loading" without needing exact arc
            // geometry (a plain Ellipse + StrokeDashArray gives evenly-spaced dashes cheaply).
            var ring = new Ellipse
            {
                Width = Size,
                Height = Size,
                Stroke = new SolidColorBrush(Color.FromArgb(0xE0, 0x30, 0x30, 0x30)),
                StrokeThickness = 4,
                StrokeDashArray = new DoubleCollection { 2, 1.4 },
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            };
            _spinTransform = new RotateTransform();
            ring.RenderTransform = _spinTransform;
            _root.Children.Add(ring);

            _timer = new DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(TickIntervalMs) };
            _timer.Tick += (s, e) => _spinTransform.Angle = (_spinTransform.Angle + DegreesPerTick) % 360;

            return _root;
        }

        public void Initialize(IModuleContext context)
        {
            context.Bus.Subscribe<ActiveTileLabels>(msg =>
            {
                _zoomTilesLoading = msg.ZoomTilesLoading;
                UpdateVisibility();
            });

            context.Bus.Subscribe<LabelRebuildStateChanged>(msg =>
            {
                _labelsInFlight = msg.InFlight;
                UpdateVisibility();
            });
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
            Canvas.SetLeft(_root, Margin);
            Canvas.SetTop(_root, Margin);
        }

        private void UpdateVisibility()
        {
            bool visible = _zoomTilesLoading || _labelsInFlight;
            if (visible == (_root.Visibility == Visibility.Visible)) return;

            _root.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) _timer.Start();
            else _timer.Stop(); // no point spending ticks animating something nobody can see
        }
    }
}
