using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MapyCzWpClientRT.Controls
{
    /// <summary>
    /// See PageHeaderBand.xaml's doc comment for the visual shape. This class owns the actual
    /// crop math - see br4-research/PHONE-PAGE-CHROME-PLAN.md.
    ///
    /// backdrop.png is always rendered at its own true aspect ratio (never distorted), scaled
    /// to the page's current width - only the VISIBLE band height changes with orientation.
    /// Portrait's band height uses the image's own native ratio (209/768), so nothing is
    /// cropped; landscape uses a shorter, wider ratio (170/1280, the user's explicit "128:17"
    /// spec) - since that's LESS than the image's native ratio, the image's own rendered
    /// height at that width is taller than the visible band, and the excess (always the
    /// BOTTOM, since the image is top-aligned inside BackdropClipHost) simply falls outside
    /// BackdropClipHost's Clip.
    /// </summary>
    public sealed partial class PageHeaderBand : UserControl
    {
        private const double ImageNativeWidth = 768;
        private const double ImageNativeHeight = 209;

        // Not derived from the portrait ratio above - "crop from the bottom" means landscape
        // genuinely uses a different, wider target ratio, not a scaled version of portrait's.
        private const double LandscapeBandWidth = 1280;
        private const double LandscapeBandHeight = 170;

        public PageHeaderBand()
        {
            InitializeComponent();
        }

        /// <summary>Plain CLR property (not a DependencyProperty) - deliberately, since nothing
        /// here needs XAML data-binding, just `Title="..."` set once per page either in markup
        /// or code. Keeps this control's own code small.
        ///
        /// Empty/null COLLAPSES the whole Viewbox (added 2026-09-13 for BackpackPage, which shows
        /// only Caption in this control and gets its actual big title from a Hub section's own
        /// HeaderTemplate instead) - every other page always sets a real Title, so this is a
        /// behaviour-preserving addition, not a change for them.</summary>
        public string Title
        {
            get { return TitleText.Text; }
            set
            {
                TitleText.Text = value ?? "";
                TitleViewbox.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        /// <summary>Some of the original app's pages used a red accent line instead of green
        /// (per the user's own note) - exposed here for whenever a page actually needs that,
        /// rather than hardcoding green as the only option. Defaults to the green from
        /// PageHeaderBand.xaml (#FF4DA621).</summary>
        public Brush AccentBrush
        {
            get { return AccentLine.Fill; }
            set { AccentLine.Fill = value; }
        }

        /// <summary>Optional small all-caps line above Title - unset (null/empty, the default)
        /// on every page except BackpackPage, which uses it for "BAŤŮŽEK" above the big
        /// "oblíbené" Title (Baťůžek plan, 2026-09-13: the page's own pivot-style title needed to
        /// be the BIG text above AccentLine, with the app name demoted to a small caption above
        /// it, not the other way around as the page's first cut had it).</summary>
        public string Caption
        {
            get { return CaptionText.Text; }
            set
            {
                CaptionText.Text = value ?? "";
                CaptionText.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void PageHeaderBand_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double width = e.NewSize.Width;
            if (width <= 0) return;

            // Orientation deliberately NOT read from e.NewSize.Height - this control's OWN
            // Height is circularly derived from the very band it's about to draw
            // (BackdropClipHost's Auto Grid row), so an early/intermediate layout pass can
            // report a misleadingly small Height here, making width>height spuriously true in
            // portrait (confirmed: 768 * (170/1280) = 102, exactly the too-thin band the user
            // saw on a real portrait-mode device). Window.Current.Bounds is the actual window/
            // screen size, decoupled from this control's own layout.
            bool isLandscape = Window.Current.Bounds.Width > Window.Current.Bounds.Height;
            double bandHeight = isLandscape
                ? width * (LandscapeBandHeight / LandscapeBandWidth)
                : width * (ImageNativeHeight / ImageNativeWidth);
            double imageRenderHeight = width * (ImageNativeHeight / ImageNativeWidth);

            BackdropClipHost.Width = width;
            BackdropClipHost.Height = bandHeight;
            BackdropClipHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, bandHeight) };

            BackdropImage.Width = width;
            BackdropImage.Height = imageRenderHeight;
        }
    }
}
