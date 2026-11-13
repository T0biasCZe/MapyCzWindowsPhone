using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MapRender.Frpc;
using MapRender.Poi;
using ParserTest.Poi;

namespace ParserTest {
    public partial class MainWindow : Window {
        public MainWindow() {
            InitializeComponent();
        }

        // Wired from MainWindow.xaml's RichTextBox - keeps the view scrolled to the newest
        // output as markers get appended during a fetch.
        private void OutputBox_TextChanged(object sender, TextChangedEventArgs e) {
            OutputBox.ScrollToEnd();
        }

        private void BtnParseFixture_Click(object sender, RoutedEventArgs e) {
            OutputBox.Document.Blocks.Clear();
            try {
                string path = FindFixtureFile("response");
                if (path == null) {
                    AppendLine("Could not find a 'response' fixture file anywhere above " + AppDomain.CurrentDomain.BaseDirectory, Brushes.Red);
                    return;
                }

                byte[] bytes = LoadFrpcBytes(path);
                AppendLine("Loaded " + bytes.Length + " bytes from " + path, Brushes.Gray);

                PoiLookupResult result = PoiAggClient.ParseLookupResponse(bytes);
                DumpResult(result, null);
            } catch (Exception ex) {
                AppendLine("ERROR: " + ex, Brushes.Red);
            }
        }

        private async void BtnFetchLive_Click(object sender, RoutedEventArgs e) {
            OutputBox.Document.Blocks.Clear();
            BtnFetchLive.IsEnabled = false;
            try {
                double centerLon = ParseDouble(TxtCenterLon.Text, "center lon");
                double centerLat = ParseDouble(TxtCenterLat.Text, "center lat");
                double zoom = ParseDouble(TxtZoom.Text, "zoom");
                double viewportWidth = ParseDouble(TxtViewportWidth.Text, "viewport width");
                double viewportHeight = ParseDouble(TxtViewportHeight.Text, "viewport height");

                var options = new PoiLookupOptions();
                string mapsetIdText = TxtMapsetId.Text.Trim();
                long mapsetId;
                options.MapsetId = long.TryParse(mapsetIdText, out mapsetId) ? mapsetId : (long?)null;

                BoundingBox box = BoundingBox.FromCenter(centerLon, centerLat, zoom, viewportWidth, viewportHeight);
                AppendLine(string.Format("center {0},{1} @ zoom {2}, viewport {3}x{4}px -> bbox {5:F6},{6:F6} .. {7:F6},{8:F6}{9}",
                    centerLon, centerLat, zoom, viewportWidth, viewportHeight,
                    box.MinLon, box.MinLat, box.MaxLon, box.MaxLat,
                    options.MapsetId.HasValue ? " mapsetId=" + options.MapsetId.Value : " (no mapsetId/type set)"), Brushes.Gray);

                using (var client = new PoiAggClient()) {
                    PoiLookupResult result = await client.GetMarkersAsync(box, zoom, options);
                    AppendLine("Fetching icon catalog (poiicons)...", Brushes.Gray);
                    PoiIconCatalog icons = await client.GetIconCatalogAsync();
                    DumpResult(result, icons);
                }
            } catch (Exception ex) {
                AppendLine("ERROR: " + ex, Brushes.Red);
            } finally {
                BtnFetchLive.IsEnabled = true;
            }
        }

        private static double ParseDouble(string text, string fieldName) {
            double value;
            if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value))
                throw new FormatException("'" + text + "' is not a valid number for " + fieldName);
            return value;
        }

        private void DumpResult(PoiLookupResult result, PoiIconCatalog icons) {
            AppendLine(string.Format("status={0} statusMessage={1} markers={2}",
                result.Status, result.StatusMessage, result.Markers.Count), Brushes.DarkGreen);
            AppendLine("", null);

            foreach (PoiMarker marker in result.Markers) {
                AppendLine(marker.ToString(), Brushes.Black);
                if (marker.Geometry != null) {
                    AppendLine(string.Format("    geom: type={0} parts={1} style={2}",
                        marker.Geometry.Type, marker.Geometry.Data.Count, FormatStyle(marker.Geometry.Style)), Brushes.DimGray);
                }
                if (icons != null) {
                    string iconUrl = icons.GetIconUrl(marker.TypeId);
                    AppendLine("    icon: " + (iconUrl ?? "(none for this typeId)"), Brushes.DimGray);
                }
            }
        }

        private static string FormatStyle(System.Collections.Generic.IDictionary<string, object> style) {
            if (style == null) return "(none)";
            var sb = new StringBuilder();
            foreach (var kv in style) {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.ToString();
        }

        private void AppendLine(string text, Brush color) {
            var paragraph = new Paragraph(new Run(text)) { Margin = new Thickness(0) };
            if (color != null) paragraph.Foreground = color;
            OutputBox.Document.Blocks.Add(paragraph);
        }

        /// <summary>Walks up from the exe's folder looking for a fixture file with the given name
        /// (e.g. the "request"/"response" files you dropped at the repo root).</summary>
        private static string FindFixtureFile(string fileName) {
            DirectoryInfo dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++) {
                string candidate = Path.Combine(dir.FullName, fileName);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return null;
        }

        /// <summary>
        /// Fixture files captured via a browser's "copy response as base64" come back as base64
        /// TEXT, not raw bytes (unlike a proxy-saved raw body). Detect and handle both.
        /// </summary>
        private static byte[] LoadFrpcBytes(string path) {
            byte[] raw = File.ReadAllBytes(path);

            // Raw FRPC always starts 0xCA 0x11 - if that's already true, don't touch it.
            if (raw.Length >= 2 && raw[0] == 0xCA && raw[1] == 0x11) return raw;

            try {
                string text = Encoding.UTF8.GetString(raw).Trim();
                if (LooksLikeBase64(text)) return Convert.FromBase64String(text);
            } catch {
                // fall through and use the raw bytes as-is
            }

            return raw;
        }

        private static bool LooksLikeBase64(string text) {
            if (text.Length == 0 || text.Length % 4 != 0) return false;
            foreach (char c in text) {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                          c == '+' || c == '/' || c == '=';
                if (!ok) return false;
            }
            return true;
        }
    }
}
