using System;
using System.Collections.Generic;
using System.IO;
using System.IO.IsolatedStorage;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Web.Http;
using System.Runtime.InteropServices.WindowsRuntime;

namespace HikeMapy {
    #region --- 1. DATOVÉ MODELY ---

    public struct GpsNode {
        public double Lat;
        public double Lon;
        public double Altitude;
        public double CumulativeDistance;
        public double Importance;
        public int ColorArgb;
    }

    public class TrackSegment {
        public int ColorArgb;
        public List<GpsNode> Nodes = new List<GpsNode>();
    }

    public class TileDataChunk {
        public List<TrackSegment> Segments = new List<TrackSegment>();
    }

    public class TileMeta {
        public string Key { get; set; }
        public int UsageCount { get; set; }
        public DateTime LastUsed { get; set; }
    }

    #endregion

    #region --- 2. ZPRACOVATEL DAT (Indexer) ---

    public static class GpsTrackIndexer {
        public const int IndexZoom = 14;

        public static Dictionary<string, TileDataChunk> BuildIndex(List<GpsNode> rawPoints) {
            Dictionary<string, TileDataChunk> index = new Dictionary<string, TileDataChunk>();
            if (rawPoints == null || rawPoints.Count < 2) return index;

            string lastKey = "";
            int lastColor = rawPoints[0].ColorArgb;
            List<GpsNode> currentSegmentNodes = new List<GpsNode>();

            foreach (GpsNode node in rawPoints) {
                double n = Math.Pow(2, IndexZoom);
                int x = (int)((node.Lon + 180.0) / 360.0 * n);
                int y = (int)((1.0 - Math.Log(Math.Tan(node.Lat * Math.PI / 180.0) + 1.0 / Math.Cos(node.Lat * Math.PI / 180.0)) / Math.PI) / 2.0 * n);
                string currentKey = string.Format("{0}_{1}_{2}", IndexZoom, x, y);

                if ((currentKey != lastKey || node.ColorArgb != lastColor) && currentSegmentNodes.Count > 0) {
                    AddToIndex(index, lastKey, currentSegmentNodes, lastColor);
                    GpsNode overlap = currentSegmentNodes[currentSegmentNodes.Count - 1];
                    currentSegmentNodes = new List<GpsNode>();
                    currentSegmentNodes.Add(overlap);
                }

                currentSegmentNodes.Add(node);
                lastKey = currentKey;
                lastColor = node.ColorArgb;
            }

            if (currentSegmentNodes.Count > 0) {
                AddToIndex(index, lastKey, currentSegmentNodes, lastColor);
            }

            return index;
        }

        private static void AddToIndex(Dictionary<string, TileDataChunk> index, string key, List<GpsNode> nodes, int color) {
            if (string.IsNullOrEmpty(key)) return;

            if (!index.ContainsKey(key)) {
                index[key] = new TileDataChunk();
            }

            TrackSegment segment = new TrackSegment();
            segment.ColorArgb = color;
            segment.Nodes.AddRange(nodes);

            index[key].Segments.Add(segment);
        }
    }

    #endregion

    #region --- 3. KRESLIČ (Renderer) ---

    public static class TrackRenderer {
        public static WriteableBitmap RenderTileOverlay(int targetZ, int targetX, int targetY, Dictionary<string, TileDataChunk> index) {
            WriteableBitmap wb = new WriteableBitmap(256, 256);
            wb.Clear(Color.FromArgb(1, 255, 255, 255));
            bool hasDrawnAnything = false;

            double importanceThreshold = Math.Max(0, (15 - targetZ) * 0.1);
            List<string> chunkKeys = GetOverlappingIndexKeys(targetZ, targetX, targetY);

            foreach (string key in chunkKeys) {
                if (index.ContainsKey(key)) {
                    TileDataChunk chunk = index[key];

                    foreach (TrackSegment segment in chunk.Segments) {
                        List<int> pixelPoints = new List<int>();

                        foreach (GpsNode node in segment.Nodes) {
                            if (node.Importance >= importanceThreshold || node.Importance == 1.0) {
                                double n = Math.Pow(2, targetZ);
                                double globalPxX = ((node.Lon + 180.0) / 360.0) * n * 256.0;
                                double globalPxY = ((1.0 - Math.Log(Math.Tan(node.Lat * Math.PI / 180.0) + 1.0 / Math.Cos(node.Lat * Math.PI / 180.0)) / Math.PI) / 2.0) * n * 256.0;

                                int localX = (int)(globalPxX - (targetX * 256));
                                int localY = (int)(globalPxY - (targetY * 256));

                                pixelPoints.Add(localX);
                                pixelPoints.Add(localY);
                            }
                        }

                        if (pixelPoints.Count >= 4) {
                            const int strokeThickness = 3;

                            for (int i = 0; i <= pixelPoints.Count - 4; i += 2) {
                                wb.DrawLineAa(
                                    pixelPoints[i],
                                    pixelPoints[i + 1],
                                    pixelPoints[i + 2],
                                    pixelPoints[i + 3],
                                    segment.ColorArgb,
                                    strokeThickness);
                            }

                            hasDrawnAnything = true;
                        }
                    }
                }
            }

            return hasDrawnAnything ? wb : null;
        }

        private static List<string> GetOverlappingIndexKeys(int z, int x, int y) {
            List<string> keys = new List<string>();
            int iZoom = GpsTrackIndexer.IndexZoom;

            if (z == iZoom) {
                keys.Add(string.Format("{0}_{1}_{2}", iZoom, x, y));
            }
            else if (z < iZoom) {
                int diff = iZoom - z;
                int mult = 1 << diff;
                int startX = x * mult;
                int startY = y * mult;

                for (int i = 0; i < mult; i++)
                    for (int j = 0; j < mult; j++)
                        keys.Add(string.Format("{0}_{1}_{2}", iZoom, startX + i, startY + j));
            }
            else {
                int diff = z - iZoom;
                int div = 1 << diff;
                keys.Add(string.Format("{0}_{1}_{2}", iZoom, x / div, y / div));
            }
            return keys;
        }
    }

    #endregion

    #region --- 4. HLAVNÍ MAPOVÝ CONTROL ---

    public partial class TileMapControl : UserControl {
        private const int TileSize = 256;
        private const string CacheFolder = "MapCache";

        private Dictionary<string, Image> _activeTiles = new Dictionary<string, Image>();
        private Dictionary<string, Image> _activeOverlays = new Dictionary<string, Image>();
        private Dictionary<string, TileMeta> _tileCatalog;

        private Dictionary<string, TileDataChunk> _trackIndex;
        private bool _hasTrackData = false;

        private double _mapCenterX;
        private double _mapCenterY;
        private double _zoomLevel = 12.0;

        // User Location properties
        private bool _hasUserLocation = false;
        private double _userLat;
        private double _userLon;

        private static readonly HttpClient _httpClient = new HttpClient();

        public TileMapControl() {
            InitializeComponent();
            LoadCatalog();

            CenterOnGps(48.94f, 19.59f, 10);

            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("WP8AppMapControl/1.0");

            this.Loaded += (s, e) => { UpdateTiles(); };
        }

        public void SetUserLocation(double latitude, double longitude, double heading) {
            _userLat = latitude;
            _userLon = longitude;
            _hasUserLocation = true;

            UserLocationRotation.Angle = heading;
            UpdateTiles();
        }

        public void SetTrackData(List<GpsNode> points) {
            System.Threading.Tasks.Task.Run(() => {
                var index = GpsTrackIndexer.BuildIndex(points);

                Dispatcher.BeginInvoke(() => {
                    ClearActiveOverlays();
                    _trackIndex = index;
                    _hasTrackData = points != null && points.Count > 1;

                    UpdateTiles();
                });
            });
        }

        private void ClearActiveOverlays() {
            foreach (var overlay in _activeOverlays.Values) {
                MapCanvas.Children.Remove(overlay);
                overlay.Source = null;
            }
            _activeOverlays.Clear();
        }

        public void CenterOnGps(double latitude, double longitude, double zoom) {
            double x = (longitude + 180.0) / 360.0;
            double sinLatitude = Math.Sin(latitude * Math.PI / 180.0);
            double y = 0.5 - Math.Log((1.0 + sinLatitude) / (1.0 - sinLatitude)) / (4.0 * Math.PI);

            _mapCenterX = x;
            _mapCenterY = y;
            _zoomLevel = zoom;
            UpdateTiles();
        }

        private void LoadCatalog() {
            Dictionary<string, TileMeta> savedCatalog = null;
            if (IsolatedStorageSettings.ApplicationSettings.TryGetValue("TileCatalog", out savedCatalog))
                _tileCatalog = savedCatalog;
            else
                _tileCatalog = new Dictionary<string, TileMeta>();
        }

        private void UpdateTiles() {
            if (Viewport.ActualWidth == 0 || Viewport.ActualHeight == 0) return;

            int z = (int)Math.Floor(_zoomLevel);
            double mapSizeAtIntZoom = TileSize * Math.Pow(2, z);
            double scale = Math.Pow(2, _zoomLevel - z);

            double viewWidth = Viewport.ActualWidth / scale;
            double viewHeight = Viewport.ActualHeight / scale;
            double centerPx = _mapCenterX * mapSizeAtIntZoom;
            double centerPy = _mapCenterY * mapSizeAtIntZoom;
            double startX = centerPx - (viewWidth / 2);
            double startY = centerPy - (viewHeight / 2);

            int startTileX = (int)Math.Floor(startX / TileSize);
            int startTileY = (int)Math.Floor(startY / TileSize);
            int endTileX = (int)Math.Floor((startX + viewWidth) / TileSize);
            int endTileY = (int)Math.Floor((startY + viewHeight) / TileSize);

            int maxTiles = (int)Math.Pow(2, z);
            List<string> visibleTileKeys = new List<string>();

            MapCanvas.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };

            for (int x = startTileX; x <= endTileX; x++) {
                for (int y = startTileY; y <= endTileY; y++) {
                    int wrappedX = (x % maxTiles + maxTiles) % maxTiles;
                    if (y < 0 || y >= maxTiles) continue;

                    string tileKey = string.Format("{0}_{1}_{2}", z, wrappedX, y);
                    visibleTileKeys.Add(tileKey);

                    if (!_activeTiles.ContainsKey(tileKey))
                        LoadTile(wrappedX, y, z, x, y, startX, startY);
                    else {
                        Canvas.SetLeft(_activeTiles[tileKey], (x * TileSize) - startX);
                        Canvas.SetTop(_activeTiles[tileKey], (y * TileSize) - startY);
                    }

                    if (_hasTrackData) {
                        if (!_activeOverlays.ContainsKey(tileKey)) {
                            WriteableBitmap overlayImg = TrackRenderer.RenderTileOverlay(z, wrappedX, y, _trackIndex);
                            if (overlayImg != null) {
                                Image img = new Image { Width = TileSize, Height = TileSize, Source = overlayImg };
                                Canvas.SetLeft(img, (x * TileSize) - startX);
                                Canvas.SetTop(img, (y * TileSize) - startY);
                                Canvas.SetZIndex(img, 10);

                                MapCanvas.Children.Add(img);
                                _activeOverlays[tileKey] = img;
                            }
                        }
                        else {
                            Canvas.SetLeft(_activeOverlays[tileKey], (x * TileSize) - startX);
                            Canvas.SetTop(_activeOverlays[tileKey], (y * TileSize) - startY);
                        }
                    }
                }
            }

            var keysToRemove = _activeTiles.Keys.Except(visibleTileKeys).ToList();
            foreach (var key in keysToRemove) {
                MapCanvas.Children.Remove(_activeTiles[key]);
                _activeTiles[key].Source = null;
                _activeTiles.Remove(key);
            }

            var overlaysToRemove = _activeOverlays.Keys.Except(visibleTileKeys).ToList();
            foreach (var key in overlaysToRemove) {
                MapCanvas.Children.Remove(_activeOverlays[key]);
                _activeOverlays[key].Source = null;
                _activeOverlays.Remove(key);
            }

            // --- Positioning the User Location Icon ---
            if (_hasUserLocation) {
                double currentMapSize = TileSize * Math.Pow(2, _zoomLevel);

                double userX = ((_userLon + 180.0) / 360.0) * currentMapSize;
                double sinLat = Math.Sin(_userLat * Math.PI / 180.0);
                double userY = (0.5 - Math.Log((1.0 + sinLat) / (1.0 - sinLat)) / (4.0 * Math.PI)) * currentMapSize;

                double centerPxUser = _mapCenterX * currentMapSize;
                double centerPyUser = _mapCenterY * currentMapSize;

                double screenX = (Viewport.ActualWidth / 2) + (userX - centerPxUser);
                double screenY = (Viewport.ActualHeight / 2) + (userY - centerPyUser);

                UserLocationIcon.Visibility = Visibility.Visible;
                UserLocationIcon.Margin = new Thickness(screenX - 12, screenY - 12, 0, 0);
            }
        }

        private async void LoadTile(int tileX, int tileY, int zoom, int gridX, int gridY, double startX, double startY) {
            string tileKey = string.Format("{0}_{1}_{2}", zoom, tileX, tileY);
            if (_activeTiles.ContainsKey(tileKey)) return;

            string fileName = tileKey + ".jpg";

            try {
                using (var storage = IsolatedStorageFile.GetUserStoreForApplication()) {
                    if (!storage.DirectoryExists(CacheFolder)) storage.CreateDirectory(CacheFolder);
                    string filePath = System.IO.Path.Combine(CacheFolder, fileName);

                    if (storage.FileExists(filePath)) {
                        Dispatcher.BeginInvoke(() => { DisplayTile(filePath, tileKey, gridX, gridY, startX, startY); });
                        return;
                    }

                    // Requesting the 'outdoor' tileset for hiking/tourist map data
                    string url = string.Format("https://api.mapy.com/v1/maptiles/outdoor/256/{0}/{1}/{2}?apikey=N8x01sa6mhLBPpvTxi8BSbfHAuzdNq9LJWKIH8hKkow", zoom, tileX, tileY);
                    var buffer = await _httpClient.GetBufferAsync(new Uri(url));

                    using (var fileStream = storage.CreateFile(filePath)) {
                        var data = buffer.ToArray();
                        fileStream.Write(data, 0, data.Length);
                    }

                    Dispatcher.BeginInvoke(() => { DisplayTile(filePath, tileKey, gridX, gridY, startX, startY); });
                }
            }
            catch { }
        }

        private void DisplayTile(string filePath, string tileKey, int gridX, int gridY, double startX, double startY) {
            try {
                using (var storage = IsolatedStorageFile.GetUserStoreForApplication()) {
                    if (!storage.FileExists(filePath)) return;
                    using (var stream = storage.OpenFile(filePath, FileMode.Open, FileAccess.Read)) {
                        BitmapImage bmp = new BitmapImage();
                        bmp.SetSource(stream);

                        Image img = new Image { Width = TileSize, Height = TileSize, Stretch = Stretch.None, Source = bmp };
                        Canvas.SetLeft(img, (gridX * TileSize) - startX);
                        Canvas.SetTop(img, (gridY * TileSize) - startY);
                        Canvas.SetZIndex(img, 0);

                        if (!_activeTiles.ContainsKey(tileKey)) {
                            MapCanvas.Children.Add(img);
                            _activeTiles[tileKey] = img;
                        }
                    }
                }
            }
            catch { }
        }

        private void Viewport_ManipulationStarted(object sender, ManipulationStartedEventArgs e) {
            e.Handled = true;
        }

        private void Viewport_ManipulationDelta(object sender, ManipulationDeltaEventArgs e) {
            e.Handled = true;
            double pinchX = e.ManipulationOrigin.X;
            double pinchY = e.ManipulationOrigin.Y;
            double currentMapSize = TileSize * Math.Pow(2, _zoomLevel);

            double pinchGeoX = ((_mapCenterX * currentMapSize) - (Viewport.ActualWidth / 2) + pinchX) / currentMapSize;
            double pinchGeoY = ((_mapCenterY * currentMapSize) - (Viewport.ActualHeight / 2) + pinchY) / currentMapSize;

            double deltaScale = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) / 2;

            if (deltaScale > 0 && deltaScale != 1.0) {
                if (Math.Abs(deltaScale - 1.0) > 0.001) {
                    _zoomLevel += Math.Log(deltaScale, 2);
                    _zoomLevel = Math.Max(1.0, Math.Min(_zoomLevel, 18.0));
                }
            }

            double newMapSize = TileSize * Math.Pow(2, _zoomLevel);

            pinchX += e.DeltaManipulation.Translation.X;
            pinchY += e.DeltaManipulation.Translation.Y;

            _mapCenterX = pinchGeoX - (pinchX - (Viewport.ActualWidth / 2)) / newMapSize;
            _mapCenterY = pinchGeoY - (pinchY - (Viewport.ActualHeight / 2)) / newMapSize;

            _mapCenterX = Math.Max(0, Math.Min(_mapCenterX, 1.0));
            _mapCenterY = Math.Max(0, Math.Min(_mapCenterY, 1.0));

            UpdateTiles();
        }

        private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e) {
            if (Viewport.ActualWidth > 0 && Viewport.ActualHeight > 0) {
                Viewport.Clip = new RectangleGeometry {
                    Rect = new Rect(0, 0, Viewport.ActualWidth, Viewport.ActualHeight)
                };
            }
            UpdateTiles();
        }

        private void ZoomIn_Click(object sender, RoutedEventArgs e) {
            _zoomLevel += 1.0;
            _zoomLevel = Math.Min(_zoomLevel, 18.0);
            UpdateTiles();
        }

        private void ZoomOut_Click(object sender, RoutedEventArgs e) {
            _zoomLevel -= 1.0;
            _zoomLevel = Math.Max(_zoomLevel, 1.0);
            UpdateTiles();
        }

        private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
            Viewport.CaptureMouse();
        }

        private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
            Viewport.ReleaseMouseCapture();
        }

        private void Viewport_LostMouseCapture(object sender, MouseEventArgs e) {
            Viewport.ReleaseMouseCapture();
        }
    }
    #endregion
}