using System;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT;

namespace MapyCzWpClientRT.Pages
{
    public sealed partial class PlaceGalleryPage : Page, IBackPressOverride
    {
        private const int Columns = 4;

        /// <summary>The CDN's resize query DOES work reliably - the earlier "?fl=res,{width},
        /// {height},1" attempt (substituting BOTH dimensions) was the thing rejecting most sizes
        /// with a 400, not the resize feature itself. Leaving width EMPTY and specifying only
        /// height ("?fl=res,,{height},1") resizes proportionally and works for arbitrary values -
        /// confirmed directly (200 -> ~13KB vs a 3.7MB original, a ~280x reduction) and is what
        /// actually fixes the real complaint here (~5s per photo in a 4-column grid because every
        /// thumbnail was loading its full original). 200 comfortably covers a ~192px-per-tile
        /// grid cell (4 columns on this app's own reference width) with some DPI headroom.</summary>
        private const int ThumbnailHeight = 200;

        private PlaceNavigationArgs _args;

        /// <summary>The currently-shown photo's own decoded pixel size - 0 until
        /// FullscreenImage_ImageOpened fires for it (BitmapImage.PixelWidth/Height aren't
        /// populated before that). Needed for ClampFullscreenPan's own fit-scale/letterbox math;
        /// reset to 0 before a new photo's Source is even set, so a pinch/pan that somehow lands
        /// in the brief window before the new image decodes clamps against "unknown" (a no-op)
        /// rather than the PREVIOUS photo's now-wrong dimensions.</summary>
        private double _fullscreenImageNaturalWidth;
        private double _fullscreenImageNaturalHeight;

        public PlaceGalleryPage()
        {
            InitializeComponent();
            SizeChanged += PlaceGalleryPage_SizeChanged;
            Loc.ApplyText(StatusText, "Common_Loading");
        }

        /// <summary>Reuses PlaceNavigationArgs verbatim (Source/PoiId/Title - exactly what this
        /// page needs too) rather than a page-specific type - PlacePage's own PhotoImage_Tapped
        /// hands it straight through.</summary>
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _args = e.Parameter as PlaceNavigationArgs;
            HeaderBand.Title = _args != null && !string.IsNullOrEmpty(_args.Title) ? _args.Title : Loc.S("Common_Unnamed", "(bez názvu)");

            if (_args != null && _args.PoiId != 0 && !string.IsNullOrEmpty(_args.Source))
            {
                var ignored = LoadPhotosAsync(_args.Source, _args.PoiId);
            }
            else
            {
                StatusText.Text = Loc.S("Gallery_CannotLoad", "Nelze načíst fotografie.");
            }
        }

        private async Task LoadPhotosAsync(string source, long id)
        {
            var photos = await Task.Run(() => PoiPhotosClient.FetchPhotos(source, id));

            if (photos.Count == 0)
            {
                StatusText.Text = Loc.S("Gallery_NoPhotos", "Žádné fotografie.");
                return;
            }

            StatusText.Visibility = Visibility.Collapsed;
            foreach (PoiPhotoInfo photo in photos)
            {
                var thumb = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    Source = new BitmapImage(new Uri(ToThumbnailUrl(ToBareUrl(photo.UrlTemplate), ThumbnailHeight))),
                    // The whole PoiPhotoInfo kept on the element itself - the fullscreen overlay
                    // reads the full-res URL AND the author/date/view/like metadata straight back
                    // at tap time rather than needing a parallel lookup table.
                    Tag = photo,
                };
                thumb.Tapped += Thumbnail_Tapped;
                PhotoGrid.Children.Add(thumb);
            }

            UpdateTileSize();
        }

        /// <summary>Tapping a fullscreen overlay is dismiss (per its own XAML comment), so this
        /// handler must mark the tap Handled - otherwise it bubbles up and RootGrid-equivalent
        /// handling elsewhere could react to it too (same "e.Handled = true" discipline
        /// PoiModule's own chooser rows already use for the same reason).</summary>
        private void Thumbnail_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var photo = ((FrameworkElement)sender).Tag as PoiPhotoInfo;
            if (photo == null) return;

            ResetFullscreenZoom();
            _fullscreenImageNaturalWidth = 0;
            _fullscreenImageNaturalHeight = 0;
            FullscreenImage.Source = new BitmapImage(new Uri(ToBareUrl(photo.UrlTemplate)));

            PhotoAuthorText.Text = photo.AuthorName ?? "";
            PhotoAuthorText.Visibility = string.IsNullOrEmpty(photo.AuthorName) ? Visibility.Collapsed : Visibility.Visible;

            string dateText = FormatPhotoDate(photo.DateTaken);
            string meta = (string.IsNullOrEmpty(dateText) ? "" : dateText + "  •  ") +
                photo.ViewCount + " " + Loc.Plural("Gallery_View", photo.ViewCount, "zobrazení", "zobrazení", "zobrazení") +
                "  •  " + Loc.S("Gallery_Likes", "Líbí se ") + photo.LikeCount;
            PhotoMetaText.Text = meta;

            FullscreenOverlay.Visibility = Visibility.Visible;
        }

        private void FullscreenOverlay_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseFullscreenOverlay();
        }

        /// <summary>IBackPressOverride - the hardware back button closes the fullscreen photo
        /// viewer when it's open, instead of App's own default of navigating a whole page back
        /// to PlacePage (the reported "intuitive to press back, but it exits the gallery
        /// entirely" bug). Only consumes the press while the overlay is actually visible -
        /// otherwise falls through to normal back-navigation (leaving the gallery grid itself).</summary>
        public bool TryHandleBackPress()
        {
            if (FullscreenOverlay.Visibility != Visibility.Visible) return false;
            CloseFullscreenOverlay();
            return true;
        }

        private void CloseFullscreenOverlay()
        {
            FullscreenOverlay.Visibility = Visibility.Collapsed;
            // Drop the reference so the full-res bitmap can actually be collected instead of
            // sitting alive (still attached to a Collapsed-but-present element) until the next
            // photo replaces it or the page itself is torn down.
            FullscreenImage.Source = null;
        }

        /// <summary>Pinch-zoom + pan. CompositeTransform.CenterX/CenterY are left at their
        /// default (0,0) and NEVER touched here - an earlier version re-pointed them at the
        /// live pinch position every delta, which caused exactly the bugs reported on a real
        /// device: CompositeTransform re-applies Scale around whatever Center currently is, so
        /// relocating Center every frame discontinuously re-anchors the already-scaled content
        /// instead of smoothly translating it - the "grab the bottom, it yeets upward" and
        /// "immediately warps when a pinch starts" symptoms, and the reason plain panning wasn't
        /// 1:1 with the finger (each frame's Center jump added its own extra apparent motion on
        /// top of the real Delta.Translation). With Center fixed, TranslateX/Y do all the work
        /// via the standard "zoom to keep the point under the pointer fixed" formula: solve for
        /// the LOCAL point currently under e.Position at the OLD scale, then re-place that same
        /// local point at e.Position again under the NEW scale, before adding this frame's own
        /// pan delta - reduces to a plain additive translate when Delta.Scale is exactly 1 (a
        /// pure one-finger drag), which is what makes pan 1:1 with the finger.</summary>
        private void FullscreenImage_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            double oldScale = FullscreenImageTransform.ScaleX;
            double newScale = Math.Max(1.0, Math.Min(oldScale * e.Delta.Scale, 6.0));

            double localX = (e.Position.X - FullscreenImageTransform.TranslateX) / oldScale;
            double localY = (e.Position.Y - FullscreenImageTransform.TranslateY) / oldScale;

            FullscreenImageTransform.ScaleX = newScale;
            FullscreenImageTransform.ScaleY = newScale;
            FullscreenImageTransform.TranslateX = e.Position.X - localX * newScale + e.Delta.Translation.X;
            FullscreenImageTransform.TranslateY = e.Position.Y - localY * newScale + e.Delta.Translation.Y;

            ClampFullscreenPan();
        }

        private void FullscreenImage_ImageOpened(object sender, RoutedEventArgs e)
        {
            var bitmap = FullscreenImage.Source as BitmapImage;
            if (bitmap == null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return;
            _fullscreenImageNaturalWidth = bitmap.PixelWidth;
            _fullscreenImageNaturalHeight = bitmap.PixelHeight;
        }

        /// <summary>Keeps the photo from being panned/zoomed until it disappears off-screen,
        /// while still allowing the letterbox black margin Stretch="Uniform" naturally produces
        /// on whichever axis the photo's own aspect ratio doesn't fill (that's expected, not a
        /// bug - only actually DRAGGING it away is clamped). No-ops until the natural pixel size
        /// is known (see _fullscreenImageNaturalWidth's own doc comment) or before real layout
        /// has happened (ActualWidth/Height still 0).</summary>
        private void ClampFullscreenPan()
        {
            if (_fullscreenImageNaturalWidth <= 0 || _fullscreenImageNaturalHeight <= 0) return;
            double viewportWidth = FullscreenImage.ActualWidth;
            double viewportHeight = FullscreenImage.ActualHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0) return;

            // Stretch="Uniform"'s own implicit fit scale/letterbox position, BEFORE our own
            // CompositeTransform zoom is layered on top of it - CompositeTransform transforms
            // the whole element (already-letterboxed render included) as one unit, so this is
            // the "local" content rect our own Scale/Translate then apply to.
            double fitScale = Math.Min(viewportWidth / _fullscreenImageNaturalWidth, viewportHeight / _fullscreenImageNaturalHeight);
            double contentWidthLocal = _fullscreenImageNaturalWidth * fitScale;
            double contentHeightLocal = _fullscreenImageNaturalHeight * fitScale;
            double baseLeft = (viewportWidth - contentWidthLocal) / 2.0;
            double baseTop = (viewportHeight - contentHeightLocal) / 2.0;

            FullscreenImageTransform.TranslateX = ClampAxis(
                FullscreenImageTransform.TranslateX, FullscreenImageTransform.ScaleX, baseLeft, contentWidthLocal, viewportWidth);
            FullscreenImageTransform.TranslateY = ClampAxis(
                FullscreenImageTransform.TranslateY, FullscreenImageTransform.ScaleY, baseTop, contentHeightLocal, viewportHeight);
        }

        /// <summary>One axis of ClampFullscreenPan's own math. contentSizeLocal smaller than the
        /// viewport (even at the current zoom) means there's no legitimate panning room at all -
        /// force it centered rather than letting it sit off-center with a lopsided margin.
        /// Otherwise clamp so the content's own edges can reach the viewport's edges but never
        /// recede past them (no dragging the whole photo away).</summary>
        private static double ClampAxis(double translate, double scale, double contentOffsetLocal, double contentSizeLocal, double viewportSize)
        {
            double scaledContentSize = contentSizeLocal * scale;
            if (scaledContentSize <= viewportSize)
            {
                double centerLocal = contentOffsetLocal + contentSizeLocal / 2.0;
                return viewportSize / 2.0 - centerLocal * scale;
            }

            double scaledContentOffset = contentOffsetLocal * scale;
            double maxTranslate = -scaledContentOffset;                                        // left/top edge at the viewport's own edge
            double minTranslate = viewportSize - scaledContentOffset - scaledContentSize;       // right/bottom edge at the viewport's own edge
            return Math.Max(minTranslate, Math.Min(translate, maxTranslate));
        }

        /// <summary>Back to "fit to screen, centered" - called before showing each new photo, so
        /// zooming into one photo never carries over to the next.</summary>
        private void ResetFullscreenZoom()
        {
            FullscreenImageTransform.ScaleX = 1.0;
            FullscreenImageTransform.ScaleY = 1.0;
            FullscreenImageTransform.TranslateX = 0.0;
            FullscreenImageTransform.TranslateY = 0.0;
        }

        /// <summary>"2023-01-09T10:21:47" -> "9. 1. 2023" - Czech date convention, matching this
        /// app's own all-Czech UI elsewhere (e.g. ConnectionPage's FormatCzechDateShort, which
        /// this mirrors but also keeps the year - a photo's own capture date is meaningfully
        /// old, unlike a transit validity date which is always "this season").</summary>
        private static string FormatPhotoDate(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return "";
            int tIndex = iso.IndexOf('T');
            string datePart = tIndex >= 0 ? iso.Substring(0, tIndex) : iso;
            string[] parts = datePart.Split('-');
            if (parts.Length != 3) return "";
            int year, month, day;
            if (!int.TryParse(parts[0], out year)) return "";
            if (!int.TryParse(parts[1], out month)) return "";
            if (!int.TryParse(parts[2], out day)) return "";
            return day.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". " +
                month.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". " + year;
        }

        private void PlaceGalleryPage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTileSize();
        }

        /// <summary>Fixed 4-column grid at whatever the page's own current width is - not a
        /// hardcoded pixel guess for one screen size (portrait/landscape and different devices
        /// all get a correctly-square tile this way).</summary>
        private void UpdateTileSize()
        {
            if (ActualWidth <= 0) return;
            double tile = ActualWidth / Columns;
            PhotoGrid.ItemWidth = tile;
            PhotoGrid.ItemHeight = tile;
        }

        /// <summary>Strips the "?fl=res,..." query entirely, leaving the CDN's own original-
        /// resolution URL - used both as the fullscreen viewer's source and as the base
        /// ToThumbnailUrl appends its own resize query onto.</summary>
        private static string ToBareUrl(string urlOrTemplate)
        {
            int queryStart = urlOrTemplate.IndexOf('?');
            return queryStart >= 0 ? urlOrTemplate.Substring(0, queryStart) : urlOrTemplate;
        }

        /// <summary>See ThumbnailHeight's own doc comment for why this syntax (empty width,
        /// explicit height) is the one that actually works.</summary>
        private static string ToThumbnailUrl(string bareUrl, int height)
        {
            return bareUrl + "?fl=res,," + height.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",1";
        }
    }
}
