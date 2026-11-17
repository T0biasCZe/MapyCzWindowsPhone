using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Poi
{
    /// <summary>
    /// A tap on the map that lands on POIs. The 3D renderer draws the POI icons itself (PoiLayer); this module only answers the tap:
    /// every POI within ~9 mm of the finger (the renderer's picking, nearest first). One hit opens its place page straight away
    /// (<see cref="OpenPlaceRequested"/>); several - a crowded spot - open a centred list of icon + title to choose from, like the
    /// mapy.cz app. Summits have no place page and search pins belong to <c>SearchPinsModule</c>, so neither is offered.
    /// </summary>
    public sealed class PoiTapModule : IMapModule, IMapTapTarget
    {
        public string Id => "PoiTap";

        /// <summary>Below search pins (60), above the base map - see IMapTapTarget.</summary>
        public int TapPriority => 50;

        private IModuleContext _context;
        private Popup _chooserPopup;

        public void Initialize(IModuleContext context) { _context = context; }

        public void OnViewChanged(MapViewState view) { }

        public bool TryHandleTap(MapTapContext tap)
        {
            var hits = new List<TerrainPickInfo>();
            var seen = new HashSet<long>();
            foreach (TerrainPickInfo info in _context.Scene.PickAll(tap.ScreenX, tap.ScreenY, tap.SlopPixels))
            {
                if (info.IsPeak) continue;
                if (info.Source != null && info.Source.StartsWith("marker:")) continue;
                if (!seen.Add(info.PoiId)) continue;        // a lift is a line plus an icon: both hit, one POI
                hits.Add(info);
            }
            if (hits.Count == 0) return false;

            // A single hit needs no disambiguation - straight to the place page instead of a one-item list.
            if (hits.Count == 1) RequestOpenPlace(hits[0]);
            else ShowChooser(hits);
            return true;
        }

        private void RequestOpenPlace(TerrainPickInfo poi)
        {
            _context.Bus.Publish(new OpenPlaceRequested { PoiId = poi.PoiId, Title = poi.Title, Source = poi.Source, Lat = poi.Lat, Lon = poi.Lon });
        }

        /// <summary>A translucent list of icon + title rows in a popup centred on the screen (not at the tap: near a screen edge a popup
        /// anchored there would be half off-screen). Picking a row closes it and opens that POI; a tap anywhere else dismisses it.</summary>
        private void ShowChooser(List<TerrainPickInfo> hits)
        {
            var panel = new StackPanel { MinWidth = 220 };
            foreach (TerrainPickInfo poi in hits)
            {
                TerrainPickInfo chosen = poi;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 10, 12, 10), Background = new SolidColorBrush(Colors.Transparent) };

                var icon = new Image { Width = 28, Height = 28, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 10, 0) };
                row.Children.Add(icon);
                var ignored = LoadIconAsync(icon, poi.IconId);

                row.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(poi.Title) ? Platform.Loc.S("Common_Unnamed", "(bez nazvu)") : poi.Title,
                    Foreground = new SolidColorBrush(Colors.Black),
                    FontSize = 18,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                row.Tapped += (s, e) =>
                {
                    e.Handled = true;       // don't let it bubble to the map's tap and open something else
                    if (_chooserPopup != null) _chooserPopup.IsOpen = false;
                    RequestOpenPlace(chosen);
                };
                panel.Children.Add(row);
            }

            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Colors.Gray),
                BorderThickness = new Thickness(1),
                Child = panel,
            };

            // Popup offsets are logical (DIP) window coordinates, and a popup has no auto-centring: measure, then centre.
            border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size desired = border.DesiredSize;
            Rect window = Window.Current.Bounds;

            if (_chooserPopup == null) _chooserPopup = new Popup();
            _chooserPopup.Child = border;
            _chooserPopup.HorizontalOffset = Math.Max(0, (window.Width - desired.Width) / 2.0);
            _chooserPopup.VerticalOffset = Math.Max(0, (window.Height - desired.Height) / 2.0);
            _chooserPopup.IsLightDismissEnabled = true;     // a tap outside (or back) closes it
            _chooserPopup.IsOpen = true;
        }

        /// <summary>The POI's icon from the shared icon cache (the renderer has fetched it to draw the icon on the map). A missing icon leaves the row icon-less.</summary>
        private async Task LoadIconAsync(Image target, long iconId)
        {
            if (iconId == 0) return;
            try
            {
                byte[] png = await Task.Run(() => PoiIconCache.TryLoadIcon(iconId, PoiStreamer.IconRequestScale));
                if (png == null) return;
                using (var stream = new InMemoryRandomAccessStream())
                {
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(png);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    target.Source = bitmap;
                }
            }
            catch { /* icon-less row */ }
        }
    }
}
