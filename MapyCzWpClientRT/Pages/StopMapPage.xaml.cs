using System;
using System.Collections.Generic;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Labels;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>See this page's own XAML comment. Builds its OWN small module array (same
    /// pattern MapPage's constructor already uses, just a different array) rather than sharing
    /// any state with MapPage - StopMapPage's log/background-runner/bus/dispatcher are all
    /// freshly constructed here, same as MapPage does for its own.</summary>
    public sealed partial class StopMapPage : Page
    {
        public StopMapPage()
        {
            InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            var args = e.Parameter as StopMapNavigationArgs;
            List<StopSignEntry> signs = args != null && args.Signs != null ? args.Signs : new List<StopSignEntry>();
            long highlightId = args != null ? args.HighlightSignId : 0;

            TitleText.Text = args != null && !string.IsNullOrEmpty(args.StationTitle) ? args.StationTitle : "";

            var log = new DebugLog();
            var background = new BackgroundRunner(log);
            var ui = new PhoneDispatcher(Dispatcher);
            var bus = new ModuleBus();

            // Reduced array per TRANSIT-UI-PLAN.md's "Setting: street labels on the stop map" -
            // this is genuinely a one-line conditional because MapView.Initialize already takes
            // an arbitrary module array; LabelModule (when present) is inserted directly above
            // RendererModule/below StopSignsModule by band order regardless of list position
            // (MapView.InsertInBandOrder sorts by MapLayerBand, not registration order).
            var modules = new List<IMapModule> { new RendererModule(), new StopSignsModule(signs, highlightId) };
            if (StopMapSettings.Load()) modules.Add(new LabelModule());

            Map.ChromeVisible = false;
            Map.Initialize(modules, log, background, ui, bus);

            double lat, lon;
            int zoom;
            ComputeFitView(signs, out lat, out lon, out zoom);
            Map.CenterOnGps(lat, lon, zoom);
        }

        /// <summary>Centers on the signs' own bounding box, picking a zoom from its span - not
        /// exact pixel-fit-to-viewport (MapView's ActualWidth/Height aren't reliably known this
        /// early, before layout/Loaded has run), just enough that a big multi-platform station
        /// (Svinov mosty spans ~9 poles, several hundred metres) isn't clipped down to one
        /// corner and a tiny two-pole stop doesn't render zoomed absurdly far out. Falls back to
        /// zoom 15 for an empty/degenerate list rather than dividing by zero.</summary>
        private static void ComputeFitView(List<StopSignEntry> signs, out double lat, out double lon, out int zoom)
        {
            if (signs.Count == 0) { lat = 0; lon = 0; zoom = 15; return; }

            double minLat = double.MaxValue, maxLat = double.MinValue;
            double minLon = double.MaxValue, maxLon = double.MinValue;
            foreach (StopSignEntry sign in signs)
            {
                if (sign.Lat < minLat) minLat = sign.Lat;
                if (sign.Lat > maxLat) maxLat = sign.Lat;
                if (sign.Lon < minLon) minLon = sign.Lon;
                if (sign.Lon > maxLon) maxLon = sign.Lon;
            }

            lat = (minLat + maxLat) / 2.0;
            lon = (minLon + maxLon) / 2.0;
            zoom = FitZoom(maxLon - minLon, maxLat - minLat);
        }

        /// <summary>A degrees-span -> zoom ladder, tuned by eye against the two real captures'
        /// own spans (a compact 2-pole stop vs. Svinov mosty's ~9-pole spread), not measured on
        /// a real device yet - the natural place to retune once this page is actually seen on
        /// hardware.</summary>
        private static int FitZoom(double lonSpan, double latSpan)
        {
            double span = Math.Max(Math.Max(Math.Abs(lonSpan), Math.Abs(latSpan)), 0.0002);
            if (span < 0.0015) return 18;
            if (span < 0.003) return 17;
            if (span < 0.006) return 16;
            if (span < 0.012) return 15;
            if (span < 0.025) return 14;
            return 13;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (Frame.CanGoBack) Frame.GoBack();
        }
    }
}
