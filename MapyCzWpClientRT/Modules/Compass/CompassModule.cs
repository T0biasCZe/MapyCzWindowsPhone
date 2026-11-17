using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Modules.Compass
{
    /// <summary>
    /// Stage 4 of br4-research/PHONE-ROTATION-PLAN.md. Fixed-screen-position heading readout,
    /// bottom-right - Chrome is the one MapLayerBand value nothing else uses, exactly what it's
    /// for (Chrome content never moves with the map, by definition).
    ///
    /// Unlike RendererModule/LabelModule, this module's visual is NOT canvas-relative content
    /// that gets its own per-frame RenderTransform for panning - it's a small always-fixed
    /// element within the same BandRoot Canvas everything else lives in, so it has to position
    /// ITSELF (Canvas.Left/Top) relative to the current viewport size instead of relying on any
    /// XAML alignment (a bare Canvas ignores HorizontalAlignment/VerticalAlignment on its
    /// children - unlike the Grid the existing zoom buttons sit in). Viewport size and DPI
    /// convention here match RendererModule's own (raw pixels, BandRoot's own ScaleTransform
    /// handles DPI once for every band) - see MapView.xaml.cs's ApplyDisplayScale.
    /// </summary>
    public sealed class CompassModule : IMapModule, IMapOverlay
    {
        public string Id => "Compass";
        public MapLayerBand Band => MapLayerBand.Chrome;

        internal const double Size = 96; // 1.5x the original 64, per explicit user request
        internal const double Margin = 16;

        private IModuleContext _context;
        private Canvas _root;
        private RotateTransform _needleRotate;

        /// <summary>Height in DIPs of whatever bottom panel is covering the map (nav panel, search
        /// drawer) - 0 when nothing is. This module used NOT to track it at all, so during
        /// navigation the compass sat underneath the panel, invisible (reported on device
        /// 2026-09-12); GpsButtonModule next to it already did. Converted to physical pixels at
        /// use - see MapViewState.DisplayScale.</summary>
        private double _bottomObscuredHeight;

        private MapViewState _latestView;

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

            // Needle: a single kite-shaped Polygon (points up = true north at rotation=0), with
            // a small red tip triangle marking the north end - cheap to draw (no glyph/text
            // rasterization needed), rotated as ONE element via its own RotateTransform, same
            // "one transform for the whole thing" cheapness RendererModule/LabelModule already
            // use for their own per-frame repositioning. RenderTransformOrigin (0.5,0.5) is safe
            // here (unlike RendererModule's own canvas - see its doc comment) since _root has an
            // explicit Width/Height, giving it a real, non-zero render size to be relative to.
            var needleGroup = new Canvas { Width = Size, Height = Size, RenderTransformOrigin = new Point(0.5, 0.5) };
            _needleRotate = new RotateTransform();
            needleGroup.RenderTransform = _needleRotate;

            // Needle half-width - was a hardcoded 8 sized for the original 64px Size; kept
            // proportional (Size/8) now that Size is a variable multiple of the original.
            double halfWidth = Size / 8;

            var needle = new Polygon
            {
                Points = new PointCollection
                {
                    new Point(Size / 2, Margin * 0.5),
                    new Point(Size / 2 - halfWidth, Size / 2),
                    new Point(Size / 2, Size - Margin * 0.5),
                    new Point(Size / 2 + halfWidth, Size / 2),
                },
                Fill = new SolidColorBrush(Colors.White),
            };
            needleGroup.Children.Add(needle);

            var northTip = new Polygon
            {
                Points = new PointCollection
                {
                    new Point(Size / 2, Margin * 0.5),
                    new Point(Size / 2 - halfWidth, Size / 2),
                    new Point(Size / 2 + halfWidth, Size / 2),
                },
                Fill = new SolidColorBrush(Colors.OrangeRed),
            };
            needleGroup.Children.Add(northTip);

            _root.Children.Add(needleGroup);

            _root.Tapped += Root_Tapped;

            return _root;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;

            // Repositions immediately off the cached view rather than waiting for the next real
            // view change - the panel opening/closing doesn't itself move the map. Same shape as
            // GpsButtonModule's own subscription.
            context.Bus.Subscribe<BottomPanelHeightChanged>(msg =>
            {
                _bottomObscuredHeight = msg.Height;
                Reposition();
            });
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
            _latestView = view;
            Reposition();

            // Needle points to true north, which is a feature OF the map, not independent of it -
            // it turns WITH the map's own rotation, same direction, same amount. Real bug (2026-
            // 09-11, on-device report): this used to negate RotationDegrees on the assumption that
            // north turns opposite the map's gesture rotation, which is backwards - MapProjection.
            // MapToScreen's own rotation matrix (dx*cos-dy*sin, dx*sin+dy*cos, in SCREEN space
            // where y points down) turns the rendered map content CLOCKWISE on screen as
            // RotationDegrees increases (verify: a point due right of centre, (dx,dy)=(1,0), maps
            // to (cos,sin) - for a small positive angle that's a small downward nudge, i.e.
            // clockwise). North rotates along with everything else drawn on the map, so the
            // needle - which exists to point at north's CURRENT on-screen direction - has to match
            // that rotation directly, not its negation. XAML's RotateTransform.Angle is already
            // positive = clockwise in the same screen space, so no sign flip is needed at all.
            _needleRotate.Angle = view.RotationDegrees;
        }

        private void Reposition()
        {
            if (_root == null || _latestView.ViewportWidth <= 0 || _latestView.ViewportHeight <= 0) return;

            // O(1), negligible even called every frame - one element's Canvas.Left/Top, same
            // cheap-per-frame discipline as RepositionCanvas/RepositionOverlaysNow elsewhere.
            // _bottomObscuredHeight is DIPs, everything else here is physical px - convert.
            double scale = _latestView.DisplayScale > 0 ? _latestView.DisplayScale : 1.0;
            Canvas.SetLeft(_root, _latestView.ViewportWidth - Size - Margin);
            Canvas.SetTop(_root, _latestView.ViewportHeight - Size - Margin - _bottomObscuredHeight * scale);
        }

        /// <summary>Tap no longer just snaps to north. It asks MapView to advance the rotation
        /// mode (auto-follow-path / north-up, and back out of a manual rotation) - see
        /// CycleRotationModeRequested. MapView owns the transform AND knows whether a route is
        /// active, so it is the only thing that can decide what the next mode is.</summary>
        private void Root_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            _context.Bus.Publish(new CycleRotationModeRequested());
        }
    }
}
