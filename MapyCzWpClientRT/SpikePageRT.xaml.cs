using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO; // AsStreamForWrite/AsStreamForRead (WindowsRuntimeStreamExtensions) - needed by S11's WriteSpikeFileAsync/ReadSpikeFileAsync
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Devices.Geolocation;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Web.Http;
using Windows.Web.Http.Headers;
using MapRender.Frpc;
using MapRender.Platform;
using MapRender.Poi;
using MapRender.Raster;
using MapRender.Render;
using MapRender.Style;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT
{
    /// <summary>
    /// Phase P spike harness, WinRT/wpa81 flavor - see br4-research/PHONE-APP-PLAN.md "Phase
    /// P". Sibling of MapyCzWpClient/SpikePage.xaml.cs (the Silverlight version); most of S1-S5
    /// and S8 are near-identical ports with the WinRT API names swapped in. S6/S7 are new here
    /// - they simply could not run on the Silverlight host (see DirectXSpike.cs).
    /// </summary>
    public sealed partial class SpikePageRT : Page
    {
        private readonly StringBuilder _log = new StringBuilder();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        // Deliberately `object`, not DirectXSpikeHost - see DirectXSpikeLauncher's doc comment.
        // A SharpDX-typed field here would make this whole class fail to load on a platform
        // where SharpDX can't bind.
        private object _dx;
        private bool _dxRunning;

        public SpikePageRT()
        {
            InitializeComponent();
            Windows.UI.Core.CoreDispatcher dispatcher = Window.Current.Dispatcher; // sanity - throws early if something's wrong with the window
        }

        // ------------------------------------------------------------------------------
        private void Log(string line)
        {
            string stamped = _clock.Elapsed.ToString("mm\\:ss\\.fff") + "  " + line;
            _log.Append(stamped).Append("\n");
            LogText.Text = _log.ToString();
            LogScroller.UpdateLayout();
            LogScroller.ChangeView(null, LogScroller.ExtentHeight, null, true);

            // Mirrored to Debug.WriteLine so it lands in VS's Output window and can be
            // copy-pasted whole - the on-screen log is easy to see but not easy to select/copy
            // off a phone or emulator screen.
            System.Diagnostics.Debug.WriteLine("[SpikeRT] " + stamped);
        }

        private async void LogUi(string line)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => Log(line));
        }

        private void Pass(string spike, string detail) { Log("[PASS] " + spike + "  " + detail); }

        private void Fail(string spike, Exception ex)
        {
            Log("[FAIL] " + spike + "  " + ex.GetType().Name + " hr=0x" + ex.HResult.ToString("X8") + " " + ex.Message);
        }

        // ------------------------------------------------------------------------------
        private async void RunAllButton_Click(object sender, RoutedEventArgs e)
        {
            SetButtonsEnabled(false);
            Log("===== RUN ALL (S6/S7 excluded - use its own Start button) =====");
            await RunGuarded("S1", S1_Network);
            await RunGuarded("S2", S2_Text);
            await RunGuarded("S3", S3_Font);
            await RunGuarded("S4", S4_Bitmap);
            await RunGuarded("S5", S5_Memory);
            await RunGuarded("S8", S8_CheapChecks);
            Log("===== DONE =====");
            SetButtonsEnabled(true);
        }

        private async void S1Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S1", S1_Network); SetButtonsEnabled(true); }
        private async void S2Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S2", S2_Text); SetButtonsEnabled(true); }
        private async void S3Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S3", S3_Font); SetButtonsEnabled(true); }
        private async void S4Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S4", S4_Bitmap); SetButtonsEnabled(true); }
        private async void S5Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S5", S5_Memory); SetButtonsEnabled(true); }
        private async void S8Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S8", S8_CheapChecks); SetButtonsEnabled(true); }
        private async void S9Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S9", S9_DirectWrite); SetButtonsEnabled(true); }
        private async void S9OffThreadButton_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S9.6", S9_DirectWriteOffThread); SetButtonsEnabled(true); }
        private async void S9SamplesButton_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S9 samples", S9_FontColorHaloSamples); SetButtonsEnabled(true); }
        private async void S10Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S10", S10_TileCompression); SetButtonsEnabled(true); }
        private async void S11Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S11", S11_TileDiskIO); SetButtonsEnabled(true); }

        private void ClearButton_Click(object sender, RoutedEventArgs e) { _log.Clear(); LogText.Text = string.Empty; }

        private void SetButtonsEnabled(bool enabled)
        {
            foreach (var child in ButtonPanel.Children)
            {
                var b = child as Button;
                if (b != null && b != S67StartButton && b != CubeStartButton && b != S67StopButton) b.IsEnabled = enabled;
            }
        }

        private async Task RunGuarded(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { Fail(name, ex); }
        }

        // ================================================================================
        // S1 - Network. Same endpoints/payloads as the Silverlight spike (MapyCzWpClient/
        // SpikePage.xaml.cs S1) - Windows.Web.Http is used natively here, not through a
        // curated bridge, but the API surface used is identical either way.
        // ================================================================================

        private async Task S1_Network()
        {
            using (var http = new Windows.Web.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("MapyCzWpClientRT-Spike/1.0");

                var tileUrl = new Uri("https://api.mapy.com/v1/maptiles/outdoor/256/12/2200/1400" +
                    "?apikey=N8x01sa6mhLBPpvTxi8BSbfHAuzdNq9LJWKIH8hKkow");
                var tileBuf = await http.GetBufferAsync(tileUrl);
                Pass("S1a tile GET", tileBuf.Length + " bytes from api.mapy.com/v1/maptiles");

                var box = BoundingBox.FromCenter(18.0940969, 49.8983786, 17, 480, 800);
                byte[] request = PoiAggProtocol.BuildLookupBox(box, 17, new PoiLookupOptions());

                using (var msg = new HttpRequestMessage(Windows.Web.Http.HttpMethod.Post, new Uri(PoiAggProtocol.DefaultEndpoint)))
                {
                    msg.Content = new HttpBufferContent(request.AsBuffer());
                    msg.Content.Headers.ContentType = new HttpMediaTypeHeaderValue(PoiAggProtocol.ContentType);
                    msg.Headers.Accept.ParseAdd(PoiAggProtocol.ContentType); // mandatory, see MapyCzWpClient's S1
                    using (var response = await http.SendRequestAsync(msg))
                    {
                        response.EnsureSuccessStatusCode();
                        byte[] bytes = (await response.Content.ReadAsBufferAsync()).ToArray();
                        var parsed = PoiAggProtocol.ParseLookupResponse(bytes);
                        string sample = parsed.Markers.Count > 0 ? parsed.Markers[0].Title : "(no markers)";
                        Pass("S1b poiagg POST", parsed.Markers.Count + " markers, first=\"" + sample + "\"");
                    }
                }

                byte[] catalogReq = PoiIconCatalog.BuildRequest();
                using (var msg = new HttpRequestMessage(Windows.Web.Http.HttpMethod.Post, new Uri(PoiAggProtocol.DefaultEndpoint)))
                {
                    msg.Content = new HttpBufferContent(catalogReq.AsBuffer());
                    msg.Content.Headers.ContentType = new HttpMediaTypeHeaderValue(PoiAggProtocol.ContentType);
                    msg.Headers.Accept.ParseAdd(PoiAggProtocol.ContentType);
                    using (var response = await http.SendRequestAsync(msg))
                    {
                        response.EnsureSuccessStatusCode();
                        byte[] bytes = (await response.Content.ReadAsBufferAsync()).ToArray();
                        var catalog = PoiIconCatalog.Parse(bytes);
                        if (catalog.IconCount == 0) throw new InvalidOperationException("catalog parsed but IconCount=0");
                        Pass("S1c poiicons catalog", catalog.TypeCount + " types, " + catalog.IconCount + " icons");

                        var iconUrl = new Uri(PoiIconCatalog.IconUrl(1, 2.0));
                        var iconBuf = await http.GetBufferAsync(iconUrl);
                        Pass("S1c icon GET", iconBuf.Length + " bytes PNG from api.mapy.com/poiimg");
                    }
                }
            }
        }

        // ================================================================================
        // S2 - Text measurement. WinRT XAML has the same gap as Silverlight: no
        // FormattedText, no GlyphRun->Geometry - TextBlock.Measure is still the tool.
        // ================================================================================

        private async Task S2_Text()
        {
            await Task.Yield();

            var tb = new TextBlock { Text = "Dohnálkův park", FontSize = 24 };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size offTree = tb.DesiredSize;

            SpikeSurface.Children.Add(tb);
            tb.UpdateLayout();
            Size onTree = tb.DesiredSize;
            SpikeSurface.Children.Remove(tb);

            if (offTree.Width <= 0 || offTree.Height <= 0)
                throw new InvalidOperationException("off-tree Measure gave a degenerate size " + offTree);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++)
            {
                var t = new TextBlock { Text = "Dohnálkův park " + i, FontSize = 24 };
                t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            sw.Stop();

            Pass("S2.1 off-tree measure", offTree.Width.ToString("F1") + "x" + offTree.Height.ToString("F1"));
            Pass("S2.2 on-tree measure", Math.Abs(offTree.Width - onTree.Width) < 0.5 ? "MATCHES off-tree" : "DIFFERS: " + onTree);
            Pass("S2.3 200x fresh-TextBlock measure", sw.ElapsedMilliseconds + " ms total");
        }

        // ================================================================================
        // S3 - Bundled font.
        // ================================================================================

        private async Task S3_Font()
        {
            await Task.Yield();

            // Two fixes already tried and NEITHER produced a visible difference (Liberation Sans
            // Narrow is only subtly different from Segoe UI at a glance anyway, which made it a
            // bad choice for this specific check): (1) the family name - confirmed by reading
            // the TTF's own name table - was "Liberation Sans Narrow", not "...Bold"; (2) the
            // ms-appx:/// URI form instead of the bare "/Assets/..." relative path. Switched to
            // Tinos Bold Italic instead - serif, bold, AND italic, so if this loads there is no
            // possible ambiguity with Segoe UI (sans-serif, upright) even in a quick glance. If
            // THIS still looks identical to the system control, that points away from a naming/
            // syntax mistake and toward something more structural about embedded fonts on this
            // host - a real, useful negative result either way.
            // Bare leading-slash form, no "ms-appx:///" scheme - per a StackOverflow answer
            // specifically for WP8.1 RT (not just Store/desktop WinRT), e.g.
            // "/Fonts/lanenar.ttf#Lane". Already tried once earlier in this debugging session
            // and it looked identical too, but that was BEFORE the family-name fix was
            // confirmed correct via the raw name-table parse and BEFORE swapping to Tinos -
            // so it's worth one more try now that those other two variables are controlled for.
            var bundled = new FontFamily("/Assets/Fonts/TinosBoldItalic.ttf#Tinos");
            var system = new FontFamily("Segoe UI");

            var tBundled = new TextBlock { Text = "0123456789 Aa", FontFamily = bundled, FontSize = 32, FontWeight = Windows.UI.Text.FontWeights.Bold, FontStyle = Windows.UI.Text.FontStyle.Italic };
            var tSystem = new TextBlock { Text = "0123456789 Aa", FontFamily = system, FontSize = 32 };
            SpikeSurface.Children.Add(tBundled);
            SpikeSurface.Children.Add(tSystem);
            tBundled.UpdateLayout();
            tSystem.UpdateLayout();
            Size bundledSize = tBundled.DesiredSize;
            Size systemSize = tSystem.DesiredSize;
            SpikeSurface.Children.Remove(tBundled);
            SpikeSurface.Children.Remove(tSystem);

            if (bundledSize.Width <= 0) throw new InvalidOperationException("bundled font produced zero-width text - pack URI failed to resolve");

            // Actually visible now, not just measured - see the preview row under the button
            // list. A matching width was never proof the pack URI resolved to the RIGHT font
            // rather than silently falling back to the system one; look at the glyphs.
            FontPreviewBundled.FontFamily = bundled;
            FontPreviewBundled.FontWeight = Windows.UI.Text.FontWeights.Bold;
            FontPreviewBundled.FontStyle = Windows.UI.Text.FontStyle.Italic;
            FontPreviewBundled.Text = "0123 Tinos Aa";

            Pass("S3 bundled font measured", bundledSize.Width.ToString("F1") + "px wide (system control: " + systemSize.Width.ToString("F1") + "px)");
            if (Math.Abs(bundledSize.Width - systemSize.Width) <= 0.5)
                Log("       [WARN] widths match the system font suspiciously closely - check the preview above too");
        }

        // ================================================================================
        // S4 - Bitmaps. WinRT WriteableBitmap exposes PixelBuffer (IBuffer), NOT the int[]
        // Pixels array Silverlight/WPF have - this alone is worth confirming works before
        // any tile-blit code gets written against it.
        // ================================================================================

        private async Task S4_Bitmap()
        {
            await Task.Yield();

            const int size = 256;
            var wb = new WriteableBitmap(size, size);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                byte[] row = new byte[size * 4];
                for (int y = 0; y < size; y++)
                {
                    bool topHalf = y < size / 2;
                    for (int x = 0; x < size; x++)
                    {
                        bool topLeft = topHalf && x < size / 2;
                        int o = x * 4;
                        if (topLeft) { row[o] = 0; row[o + 1] = 0; row[o + 2] = 0xFF; row[o + 3] = 0xFF; }   // opaque red (BGRA)
                        else { row[o] = 0; row[o + 1] = 0xFF; row[o + 2] = 0; row[o + 3] = 0x80; }           // 50% green
                    }
                    stream.Write(row, 0, row.Length);
                }
            }
            wb.Invalidate();

            // Actually visible now - see the preview row under the button list. Set BEFORE the
            // corrupting timing loop below (which deliberately dirties the top-left byte 50x)
            // so the preview shows the clean red/green split, not that artifact.
            BitmapPreviewImage.Source = wb;

            byte[] readBack = new byte[16];
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Read(readBack, 0, readBack.Length);
            }

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++)
            {
                using (var stream = wb.PixelBuffer.AsStream()) { stream.WriteByte((byte)i); }
                wb.Invalidate();
            }
            sw.Stop();

            Pass("S4 pixel readback (first 4px, BGRA bytes)", BitConverter.ToString(readBack, 0, 16));
            Pass("S4 50x full Invalidate()", sw.ElapsedMilliseconds + " ms (" + (sw.ElapsedMilliseconds / 50.0).ToString("F2") + " ms/blit)");
            Log("       compare green pixel's alpha byte against 0x80 written - if it's not 0x80, WriteableBitmap premultiplies on write");
        }

        // ================================================================================
        // S5 - Memory. Windows.System.MemoryManager replaces Microsoft.Phone.Info.DeviceStatus
        // on this app model - different API, same question.
        // ================================================================================

        private async Task S5_Memory()
        {
            ulong limit = MemoryManager.AppMemoryUsageLimit;
            LogUi("S5 limit=" + (limit / 1024 / 1024) + " MB");

            int count = await Task.Run(() =>
            {
                var held = new List<WriteableBitmap>();
                int n = 0;
                try
                {
                    while (true)
                    {
                        // WriteableBitmap must be constructed on the UI thread on this
                        // platform - if this throws immediately, that's itself the finding.
                        held.Add(new WriteableBitmap(256, 256));
                        n++;
                        if (n % 25 == 0)
                            LogUi("       " + n + " tiles held, " + (MemoryManager.AppMemoryUsage / 1024 / 1024) + " MB used");
                        if (n > 4000) break;
                    }
                }
                catch (OutOfMemoryException) { }
                catch (Exception ex) { LogUi("       S5 loop stopped early: " + ex.GetType().Name + " " + ex.Message); }
                return n;
            });

            Pass("S5 tile ceiling", count + " 256x256 WriteableBitmaps held, " + (MemoryManager.AppMemoryUsage / 1024 / 1024) + " MB used of " + (limit / 1024 / 1024) + " MB limit");
        }

        // ================================================================================
        // S6/S7 - the real DirectX test. See DirectXSpike.cs for what actually runs -
        // production HillshadeRenderer, real device/swapchain, composited under live XAML.
        // Started/stopped separately from the others since it runs a render loop rather
        // than a one-shot check.
        // ================================================================================

        private void S67StartButton_Click(object sender, RoutedEventArgs e)
        {
            StartDxDemo(DirectXSpikeLauncher.TryCreate, "S6/S7 hillshade",
                "watch the panel above; if the overlay text stays readable while it animates, S6 passed too");
        }

        private void CubeStartButton_Click(object sender, RoutedEventArgs e)
        {
            StartDxDemo(DirectXSpikeLauncher.TryCreateCube, "S6/S7 cube",
                "watch the panel above for a rotating, lit cube - if the overlay text stays readable over it, S6 passed too");
        }

        /// <summary>Shared start-up for either DX demo. The factory delegate's signature only
        /// mentions SwapChainPanel/int/Action&lt;string&gt;/object - no SharpDX type - so JITting
        /// THIS method never touches SharpDX; the actual SharpDX work only happens once the
        /// delegate is invoked inside the try block below, which is what keeps a load failure
        /// catchable (see DirectXSpikeLauncher's doc comment).</summary>
        private void StartDxDemo(Func<SwapChainPanel, int, int, Action<string>, object> factory, string label, string runningMessage)
        {
            try
            {
                double scale = Windows.Graphics.Display.DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
                int pw = Math.Max(1, (int)(DxPanel.ActualWidth * scale));
                int ph = Math.Max(1, (int)(DxPanel.ActualHeight * scale));
                Log(label + " starting Attach(), panel=" + DxPanel.ActualWidth + "x" + DxPanel.ActualHeight + " scale=" + scale + " -> " + pw + "x" + ph);

                _dx = factory(DxPanel, pw, ph, Log);
                Pass(label + " device+swapchain attach", DirectXSpikeLauncher.DescribeAttach(_dx, pw, ph));

                _dxRunning = true;
                CompositionTarget.Rendering += OnDxRendering;
                S67StartButton.IsEnabled = false;
                CubeStartButton.IsEnabled = false;
                S67StopButton.IsEnabled = true;
                Log("       running - " + runningMessage);

                // Log()'s own auto-scroll (LogScroller.ChangeView to the bottom) just fought
                // with this: now that LogScroller wraps the WHOLE page (see the layout-fix note
                // in SpikePageRT.xaml), the "starting Attach()"/"running" log lines above would
                // scroll the DxPanel itself out of view right as it starts animating - exactly
                // the "can't actually see it" failure mode this fix exists to prevent. Bring
                // DxPanel back into view explicitly, after Log()'s own scroll has already
                // happened, so the live D3D content (and the XAML-overlay text on top of it) is
                // what's actually on screen once this method returns. SwapChainPanel has no
                // StartBringIntoView on this profile (UIElement-level, not FrameworkElement-
                // level, in wpa81's reference surface) - computing the offset via
                // TransformToVisual and driving LogScroller directly works the same way
                // ChangeView-to-bottom above already does.
                Point dxPanelOrigin = DxPanel.TransformToVisual(LogScroller).TransformPoint(new Point(0, 0));
                double targetOffset = LogScroller.VerticalOffset + dxPanelOrigin.Y;
                LogScroller.ChangeView(null, Math.Max(0, targetOffset), null, true);
            }
            catch (Exception ex)
            {
                Fail(label, ex);
                // Matched by name: FileLoadException isn't even exposed in the wpa81 reference
                // profile, so `ex is System.IO.FileLoadException` won't compile here - which is
                // itself a small illustration of how much narrower this profile is.
                string exName = ex.GetType().FullName;
                if (exName == "System.IO.FileLoadException" || exName == "System.IO.FileNotFoundException" ||
                    ex is TypeLoadException)
                {
                    Log("       ^ ASSEMBLY LOAD failure, not a D3D failure. SharpDX 4.2.0's uap10.0 build");
                    Log("         references System.Runtime 4.0.20.0 (UWP/Win10 contracts); WP8.1 provides");
                    Log("         only 4.0.10.0, and WinRT apps cannot use binding redirects. See");
                    Log("         PHONE-SPIKE-RESULTS.md - this is a hard platform limit, not a bug to fix here.");
                }
                SafeDisposeDx();
            }
        }

        private void OnDxRendering(object sender, object e)
        {
            if (!_dxRunning || _dx == null) return;
            try { DirectXSpikeLauncher.RenderFrame(_dx, _clock.Elapsed.TotalSeconds); }
            catch (Exception ex)
            {
                Fail("S6/S7 frame", ex);
                S67StopButton_Click(null, null);
            }
        }

        private void S67StopButton_Click(object sender, RoutedEventArgs e)
        {
            _dxRunning = false;
            CompositionTarget.Rendering -= OnDxRendering;
            SafeDisposeDx();
            S67StartButton.IsEnabled = true;
            CubeStartButton.IsEnabled = true;
            S67StopButton.IsEnabled = false;
        }

        private void SafeDisposeDx()
        {
            if (_dx == null) return;
            try { DirectXSpikeLauncher.Dispose(_dx); }
            catch (Exception ex) { Log("       (dispose failed: " + ex.GetType().Name + ")"); }
            _dx = null;
        }

        // ================================================================================
        // GPU-plan Stage 0 - Direct2D real-tile draw + readback (PHONE-GPU-RENDERER-PLAN.md).
        // The D2D-specific half of Stage 0 that S6/S7 above did NOT cover - see
        // D2DTileSpike.cs's class doc comment for exactly what's new here.
        // ================================================================================

        private RTTileStore _spikeTileStore;
        private MapStyle _spikeStyle;

        /// <summary>One real bundled z15 data tile (Assets/MapData/tiles - RTTileStore's
        /// ~11MB curated slice, not the full corpus). SpikeDisplayX/Y is exactly this data
        /// tile's upper-left quadrant at z16 (dataX*2, dataY*2) - confirmed against
        /// style.xml's real `&lt;mapping zoom="16" dataGrid="15"&gt;` entry - so the D2D
        /// spike and the CPU reference below are drawing related real content, not two
        /// unrelated places, even though the framing isn't pixel-identical (see
        /// D2DTileButton_Click's own comment on why that's fine for an eyeball comparison).</summary>
        private const int SpikeDataZ = 15, SpikeDataX = 18027, SpikeDataY = 11124;
        private const int SpikeDisplayZ = 16, SpikeDisplayX = SpikeDataX * 2, SpikeDisplayY = SpikeDataY * 2;

        private async void D2DTileButton_Click(object sender, RoutedEventArgs e)
        {
            SetButtonsEnabled(false);
            try
            {
                if (_spikeTileStore == null) _spikeTileStore = new RTTileStore();

                Log("GPU-plan Stage 0: drawing real tile " + SpikeDataZ + "-" + SpikeDataX + "-" + SpikeDataY + " via Direct2D...");
                D2DTileSpikeResult result = await Task.Run(() =>
                    D2DTileSpikeLauncher.Run(_spikeTileStore, SpikeDataZ, SpikeDataX, SpikeDataY, 256, LogUi));

                if (!result.Success)
                {
                    Log("GPU-plan Stage 0 [FAIL] " + result.Error);
                }
                else
                {
                    Pass("GPU-plan Stage 0 D2D draw+readback", "feature level=" + result.FeatureLevel +
                        " polygons=" + result.PolygonCount + " lines=" + result.LineCount +
                        " gpuDrawMs=" + result.GpuDrawMs.ToString("F1") + " readbackMs=" + result.ReadbackMs.ToString("F1"));
                    AppendSampleRow("GPU (Direct2D) - real tile " + SpikeDataZ + "-" + SpikeDataX + "-" + SpikeDataY +
                        " - fixed placeholder colours, no symbolizer resolution (see D2DTileSpike.cs)",
                        BuildBgraBitmap(result.Bgra, result.Width, result.Height));
                }

                // CPU reference render of the SAME underlying data (its upper-left quadrant at
                // the real display zoom, see the constants' doc comment) via the real,
                // UNCHANGED TileRenderer/style pipeline - purely for eyeballing "does the GPU
                // version look like the same real place", not a pixel-diff (different
                // framing/zoom - exact alignment wasn't attempted, see the constants' comment).
                Log("GPU-plan Stage 0: rendering CPU reference (real TileRenderer, z" + SpikeDisplayZ + " " + SpikeDisplayX + "," + SpikeDisplayY + ")...");
                int[] cpuPixels = await Task.Run(() =>
                {
                    if (_spikeStyle == null)
                    {
                        byte[] styleBytes = _spikeTileStore.GetStyleBytes();
                        using (var ms = new System.IO.MemoryStream(styleBytes))
                            _spikeStyle = StyleReader.Load(ms);
                    }
                    return TileRenderer.Render(_spikeStyle, _spikeTileStore, new RTImageDecoder(), SpikeDisplayZ, SpikeDisplayX, SpikeDisplayY);
                });
                AppendSampleRow("CPU reference (existing TileRenderer, unchanged) - same real data, z" + SpikeDisplayZ + " quadrant",
                    BuildArgbIntBitmap(cpuPixels, 256));

                Log("GPU-plan Stage 0: scroll down to compare the two rows above by eye");
            }
            catch (Exception ex)
            {
                LogAssemblyLoadHint(ex);
                Fail("GPU-plan Stage 0", ex);
            }
            SetButtonsEnabled(true);
        }

        /// <summary>Same BlockCopy convention RendererModule.DisplayTile already uses for
        /// TileRenderer.Render's premultiplied-ARGB int[] output: an int packed as
        /// (A&lt;&lt;24)|(R&lt;&lt;16)|(G&lt;&lt;8)|B is already byte-order BGRA in memory on
        /// this little-endian platform, so a straight BlockCopy needs no channel reordering -
        /// unlike BuildBgraBitmap, whose input is already a BGRA byte[] from a different
        /// source (D2D readback).</summary>
        private WriteableBitmap BuildArgbIntBitmap(int[] argbPixels, int size)
        {
            var wb = new WriteableBitmap(size, size);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                var bytes = new byte[argbPixels.Length * 4];
                System.Buffer.BlockCopy(argbPixels, 0, bytes, 0, bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
            wb.Invalidate();
            return wb;
        }

        // ================================================================================
        // S8 - cheap checks, WinRT flavor.
        // ================================================================================

        private async Task S8_CheapChecks()
        {
            // 8.1 - RotateTransform on ~30 images.
            var grid = new Canvas { Width = 256, Height = 256, RenderTransformOrigin = new Point(0.5, 0.5) };
            var bmp = new WriteableBitmap(32, 32);
            for (int i = 0; i < 30; i++)
            {
                var img = new Image { Source = bmp, Width = 32, Height = 32 };
                Canvas.SetLeft(img, (i % 6) * 32);
                Canvas.SetTop(img, (i / 6) * 32);
                grid.Children.Add(img);
            }
            SpikeSurface.Children.Add(grid);
            grid.UpdateLayout();
            var rt = new RotateTransform();
            grid.RenderTransform = rt;
            var swRot = Stopwatch.StartNew();
            for (int deg = 0; deg <= 360; deg += 12)
            {
                rt.Angle = deg;
                grid.UpdateLayout();
            }
            swRot.Stop();
            SpikeSurface.Children.Remove(grid);
            Pass("S8.1 RotateTransform/30 images", swRot.ElapsedMilliseconds + " ms for 31 angle steps");

            // 8.2 - Windows.Storage round trip (replaces IsolatedStorageFile on this app model).
            byte[] blob = new byte[50 * 1024];
            new Random(42).NextBytes(blob);
            var swIso = Stopwatch.StartNew();
            StorageFolder folder = ApplicationData.Current.LocalFolder;
            StorageFile file = await folder.CreateFileAsync("spike_test.bin", CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteBufferAsync(file, blob.AsBuffer());
            IBuffer readBuf = await FileIO.ReadBufferAsync(file);
            await file.DeleteAsync();
            swIso.Stop();
            if (readBuf.Length != (uint)blob.Length) throw new InvalidOperationException("ApplicationData read-back length mismatch");
            Pass("S8.2 ApplicationData 50KB write+read+delete", swIso.ElapsedMilliseconds + " ms");

            // 8.3 - Geolocator, native (no capability bridge needed on this app model - see
            // Package.appxmanifest's <DeviceCapability Name="location"/>).
            try
            {
                var geo = new Geolocator { DesiredAccuracyInMeters = 50 };
                var pos = await geo.GetGeopositionAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15));
                Pass("S8.3 Geolocator fix", pos.Coordinate.Point.Position.Latitude.ToString("F5") + "," + pos.Coordinate.Point.Position.Longitude.ToString("F5"));
            }
            catch (Exception ex)
            {
                Fail("S8.3 Geolocator", ex);
                Log("       likely causes: location services off in phone Settings, or the capability prompt was denied");
            }

            // 8.4 - shared project round trip.
            byte[] req = PoiIconCatalog.BuildRequest();
            var call = FrpcReader.Decode(FrpcWriter.BuildCall("echo_test", new List<object> { 1L, "x" }));
            Pass("S8.4 MapRender.Shared round-trip", "FRPC BuildRequest=" + req.Length + "B, self-decode method=" + call.Method);
        }

        // ================================================================================
        // S9 - DirectWrite glyph rasterization spike. PHONE-TEXT-RASTER-PLAN.md Stage 0 -
        // "nothing below Stage 1 gets built until this passes". See DirectWriteSpike.cs for
        // the actual DirectWrite work; this class only calls through the NoInlining launcher
        // (object/POCO-typed signatures) so a SharpDX.Direct2D1 load failure lands in the
        // RunGuarded try/catch below instead of crashing page construction with no output -
        // same lesson as S6/S7, see DirectXSpikeLauncher's doc comment.
        // ================================================================================

        private const string S9TestString = "Dohnálkův"; // same string S3 already uses - real diacritics, BMP-only

        private string S9FontPath()
        {
            // Package.Current.InstalledLocation.Path is a real Win32 filesystem path once the
            // app is deployed (unlike the "ms-appx:///" URI scheme RTTileStore needs for
            // StorageFile) - DirectWrite's FontFile(Factory, string) ctor wants exactly that,
            // per PHONE-TEXT-RASTER-PLAN.md's "try the plain file-path reference first" note.
            return Package.Current.InstalledLocation.Path + "\\Assets\\Fonts\\LiberationSansNarrowBold.ttf";
        }

        private async Task S9_DirectWrite()
        {
            await Task.Yield();
            string fontPath = S9FontPath();
            Log("S9 font path: " + fontPath);

            DirectWriteSpikeResult result;
            try
            {
                result = DirectWriteSpikeLauncher.RunAll(fontPath, S9TestString, Log);
            }
            catch (Exception ex)
            {
                LogAssemblyLoadHint(ex);
                throw;
            }

            if (result.Pass94) AliasedGlyphPreviewImage.Source = BuildGrayscaleBitmap(result.AliasedAlpha, result.AliasedWidth, result.AliasedHeight);
            if (result.Pass95) ClearTypeGlyphPreviewImage.Source = BuildGrayscaleBitmap(result.ClearTypeAlpha, result.ClearTypeWidth, result.ClearTypeHeight);

            bool allCorePassed = result.Pass91 && result.Pass92 && result.Pass93 && result.Pass94;
            Log(allCorePassed
                ? "S9 core (9.1-9.4) PASSED - see previews above; 9.5/9.7 detail already logged per sub-check"
                : "S9 core FAILED - see per-check lines above");
            if (!result.Pass95) Log("       [WARN] 9.5 antialiasing check failed - see the Cleartype3x1 preview, it may look identical to the aliased one");
        }

        private async Task S9_DirectWriteOffThread()
        {
            string fontPath = S9FontPath();
            Log("S9.6 starting on a background thread via Task.Run...");
            try
            {
                DirectWriteSpikeResult result = await Task.Run(() => DirectWriteSpikeLauncher.RunOffThreadCheck(fontPath, S9TestString, LogUi));
                Log("S9.6 " + (result.Pass96 ? "PASSED" : "FAILED") + " - " + result.Detail96);
            }
            catch (Exception ex)
            {
                LogAssemblyLoadHint(ex);
                throw;
            }
        }

        /// <summary>Multi-font + colour-fill + halo samples - see
        /// <see cref="DirectWriteSpikeHost.RunFontColorHaloSamples"/> for what each one proves.
        /// Appends one labeled row per sample to <see cref="PreviewPanel"/> below the fixed
        /// S3/S4/S9.4/S9.5 rows, rather than needing dedicated named XAML elements per sample -
        /// the count/labels depend on how many fonts are wired in, not fixed in markup.</summary>
        private async Task S9_FontColorHaloSamples()
        {
            await Task.Yield();
            string root = Package.Current.InstalledLocation.Path + "\\Assets\\Fonts\\";
            string[] paths =
            {
                root + "LiberationSansNarrowBold.ttf",
                root + "TinosBoldItalic.ttf",
                root + "InterRegular.ttf",
            };
            string[] labels = { "Liberation Sans Narrow Bold", "Tinos Bold Italic", "Inter Regular" };

            List<DirectWriteSampleImage> samples;
            try
            {
                samples = DirectWriteSpikeLauncher.RunFontColorHaloSamples(paths, labels, S9TestString, Log);
            }
            catch (Exception ex)
            {
                LogAssemblyLoadHint(ex);
                throw;
            }

            foreach (var sample in samples)
                AppendSampleRow(sample.Label, BuildBgraBitmap(sample.Bgra, sample.Width, sample.Height));

            Log("S9 samples: added " + samples.Count + " bitmaps to the preview list below - scroll down to see them");
        }

        // ================================================================================
        // S10 - DiskTileCache compression spike. Answers a real question raised while planning
        // the live tile-download work: is it worth compressing cached rendered-pixel tiles
        // (currently a raw 32bpp dump, see DiskTileCache's own doc comment for why raw was
        // chosen over PNG) instead of just dropping the always-255 alpha byte (32bpp -&gt; 24bpp,
        // a free win - see PixelBuffer.Clear/BlendPixel's "src over premultiplied-dst" math,
        // which forces every final pixel fully opaque)? mapy.cz's own tile servers ship 80%
        // JPEG (even with text baked in) - real precedent that JPEG quality is fine for map
        // tiles - but that's a one-time SERVER-side encode; here both encode (DiskTileCache.Save)
        // and decode (DiskTileCache.TryLoad) happen ON this phone's own CPU, which this whole
        // project's history says is the actual scarce resource, not disk. This spike gets a real
        // number instead of guessing: encodes+decodes the SAME real rendered tile via RLE
        // (SimpleRlePixelCodec, pixel-level PackBits - cheap by construction, only useful if map
        // tiles are flat enough for it to actually compress well) and via JPEG 80%
        // (Windows.Graphics.Imaging.BitmapEncoder/Decoder - the same WIC-backed API this
        // platform's photo pipeline uses, which may or may not route through hardware).
        // Encode and decode are measured, reported, and pass-counted SEPARATELY (not lumped into
        // one loop) because they don't happen with the same frequency in real use: a tile is
        // encoded once (RendererModule renders it once, DiskTileCache.Save writes it once) but
        // decoded every time it's reused - see S10_TileCompression's own comment on the exact
        // pass counts chosen for each.
        // ================================================================================

        /// <summary>Shared setup for S10/S11 - renders the same real reference tile both spikes
        /// compress/store, so their numbers are directly comparable. Not itself a spike-numbered
        /// method since it doesn't measure anything on its own.</summary>
        private sealed class SpikeTileData
        {
            public int[] Argb;
            public byte[] Bgra;
            public byte[] Rgb; // 24bpp - alpha byte dropped, see S10's doc comment on why that's safe
            public int PixelCount;
            public int Size;
            public int RawSize; // Rgb.Length, i.e. the 24bpp baseline every codec is compared against
        }

        private async Task<SpikeTileData> RenderSpikeTileAsync()
        {
            if (_spikeTileStore == null) _spikeTileStore = new RTTileStore();
            if (_spikeStyle == null)
            {
                byte[] styleBytes = _spikeTileStore.GetStyleBytes();
                using (var ms = new System.IO.MemoryStream(styleBytes))
                    _spikeStyle = StyleReader.Load(ms);
            }

            const int size = 256;
            int[] argbPixels = await Task.Run(() =>
                TileRenderer.Render(_spikeStyle, _spikeTileStore, new RTImageDecoder(), SpikeDisplayZ, SpikeDisplayX, SpikeDisplayY));

            int pixelCount = size * size;
            var bgra = new byte[pixelCount * 4];
            System.Buffer.BlockCopy(argbPixels, 0, bgra, 0, bgra.Length);

            var rgb = new byte[pixelCount * 3];
            for (int i = 0; i < pixelCount; i++)
            {
                rgb[i * 3] = bgra[i * 4];
                rgb[i * 3 + 1] = bgra[i * 4 + 1];
                rgb[i * 3 + 2] = bgra[i * 4 + 2];
            }

            return new SpikeTileData { Argb = argbPixels, Bgra = bgra, Rgb = rgb, PixelCount = pixelCount, Size = size, RawSize = rgb.Length };
        }

        private async Task S10_TileCompression()
        {
            Log("S10: rendering real reference tile (z" + SpikeDisplayZ + " " + SpikeDisplayX + "," + SpikeDisplayY + ")...");
            SpikeTileData tile = await RenderSpikeTileAsync();
            int[] argbPixels = tile.Argb;
            byte[] bgra = tile.Bgra;
            byte[] rgb = tile.Rgb;
            int pixelCount = tile.PixelCount;
            int size = tile.Size;
            int rawSize = tile.RawSize;

            // 24bpp = the "free win" baseline (drop the always-255 alpha byte, no compression at
            // all) - both codecs below are measured against THIS, not the current 32bpp format,
            // since 32bpp->24bpp needs no spike to justify (see this method's own doc comment).
            Log("S10: source tile " + size + "x" + size + " - baseline 24bpp = " + rawSize + " bytes");

            // Deliberately asymmetric, matching the real access pattern: a tile is ENCODED once
            // (RendererModule renders it once, DiskTileCache.Save writes it once) but DECODED
            // every time it's reused (app launch, pan back into a seen area, over and over for
            // the lifetime of that cache entry) - so encode cost only has to be "cheap enough to
            // not matter as a one-off", while decode cost is the one that actually adds up and
            // is worth averaging over many passes. EncodePasses stays >1 purely to smooth out
            // JIT-warmup/timer-resolution noise on what would otherwise be a single sub-ms
            // sample, not because encoding 5x reflects anything real.
            const int encodePasses = 5;
            const int decodePasses = 20;

            // ---- RLE ----
            Log("S10 RLE - encode (x" + encodePasses + ", real usage: once per tile)...");
            byte[] rleBytes = null;
            var swRleEncode = Stopwatch.StartNew();
            for (int n = 0; n < encodePasses; n++) rleBytes = SimpleRlePixelCodec.Encode(rgb, pixelCount);
            swRleEncode.Stop();
            Log("S10 RLE encode: " + rleBytes.Length + " bytes (" + (100.0 * rleBytes.Length / rawSize).ToString("F1") +
                "% of 24bpp raw) - " + (swRleEncode.ElapsedMilliseconds / (double)encodePasses).ToString("F2") + " ms/pass");

            bool rleCorrect = ByteArraysEqual(rgb, SimpleRlePixelCodec.Decode(rleBytes, pixelCount));

            Log("S10 RLE - decode (x" + decodePasses + ", real usage: every cache load)...");
            var swRleDecode = Stopwatch.StartNew();
            for (int n = 0; n < decodePasses; n++) SimpleRlePixelCodec.Decode(rleBytes, pixelCount);
            swRleDecode.Stop();
            Log("S10 RLE decode: " + (rleCorrect ? "round-trip OK" : "[FAIL] ROUND-TRIP MISMATCH") +
                " - " + (swRleDecode.ElapsedMilliseconds / (double)decodePasses).ToString("F2") + " ms/pass");

            // ---- JPEG 80% ----
            Log("S10 JPEG 80% - encode (x" + encodePasses + ", real usage: once per tile)...");
            byte[] jpegBytes = null;
            var swJpegEncode = Stopwatch.StartNew();
            for (int n = 0; n < encodePasses; n++) jpegBytes = await EncodeJpegAsync(bgra, size, size, 0.8);
            swJpegEncode.Stop();
            Log("S10 JPEG encode: " + jpegBytes.Length + " bytes (" + (100.0 * jpegBytes.Length / rawSize).ToString("F1") +
                "% of 24bpp raw) - " + (swJpegEncode.ElapsedMilliseconds / (double)encodePasses).ToString("F2") + " ms/pass");

            byte[] jpegRoundTrip = await DecodeJpegAsync(jpegBytes);
            // JPEG is lossy by design - "correct" here just means the decode produced the right
            // PIXEL COUNT back, not a byte-exact match (which would never happen for JPEG).
            bool jpegSizeOk = jpegRoundTrip.Length == bgra.Length;

            Log("S10 JPEG 80% - decode (x" + decodePasses + ", real usage: every cache load)...");
            var swJpegDecode = Stopwatch.StartNew();
            for (int n = 0; n < decodePasses; n++) await DecodeJpegAsync(jpegBytes);
            swJpegDecode.Stop();
            Log("S10 JPEG decode: " + (jpegSizeOk ? "decoded size OK (lossy - not byte-exact)" : "[FAIL] DECODED SIZE MISMATCH") +
                " - " + (swJpegDecode.ElapsedMilliseconds / (double)decodePasses).ToString("F2") + " ms/pass");

            Pass("S10 tile compression", "RLE " + (100.0 * rleBytes.Length / rawSize).ToString("F1") + "% of raw, encode " +
                (swRleEncode.ElapsedMilliseconds / (double)encodePasses).ToString("F2") + " ms/pass, decode " +
                (swRleDecode.ElapsedMilliseconds / (double)decodePasses).ToString("F2") + " ms/pass  |  JPEG 80% " +
                (100.0 * jpegBytes.Length / rawSize).ToString("F1") + "% of raw, encode " +
                (swJpegEncode.ElapsedMilliseconds / (double)encodePasses).ToString("F2") + " ms/pass, decode " +
                (swJpegDecode.ElapsedMilliseconds / (double)decodePasses).ToString("F2") + " ms/pass");

            AppendSampleRow("S10 source tile (24bpp raw reference, real TileRenderer output)", BuildArgbIntBitmap(argbPixels, size));
        }

        // ================================================================================
        // S11 - same three formats as S10 (24bpp raw, RLE, JPEG 80%), but through REAL
        // Windows.Storage disk I/O instead of pure in-memory encode/decode - S10 only measures
        // CPU cost, and on a device this "kinda slow disk" was worried about in the first place,
        // so the actual DiskTileCache.Save/TryLoad cost is encode-PLUS-write and read-PLUS-
        // decode, not the codec alone.
        //
        // Each format gets its own 20 files (fileCount, one write per file, one read per file)
        // rather than repeatedly overwriting/re-reading a single file - a single reused filename
        // would very likely stay resident in whatever file-content caching the OS/flash
        // controller does underneath Windows.Storage, which would silently turn this into
        // another RAM-speed measurement exactly like the thing this spike exists to avoid.
        // NOTE this is a mitigation, not a guarantee: there is no managed API on this platform to
        // force-evict the OS page cache, and the read phase runs moments after the write phase
        // finishes, so these numbers are a LOWER BOUND on real cold-flash cost, not proof of it -
        // still far more informative than S10's pure in-memory numbers alone.
        //
        // Write and read are measured as fully separate loops per format (all 20 writes, THEN
        // all 20 reads) rather than interleaved per-file, each folding the codec's own
        // encode/decode into the timed span - i.e. this reports "encode+write" and "read+decode"
        // combined, matching exactly what DiskTileCache.Save/TryLoad each do as one operation.
        // ================================================================================

        private async Task S11_TileDiskIO()
        {
            Log("S11: rendering real reference tile (z" + SpikeDisplayZ + " " + SpikeDisplayX + "," + SpikeDisplayY + ")...");
            SpikeTileData tile = await RenderSpikeTileAsync();

            const int fileCount = 20;
            StorageFolder folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("S11_Spike", CreationCollisionOption.OpenIfExists);

            try
            {
                // ---- raw 24bpp ----
                Log("S11 raw24 - write x" + fileCount + "...");
                var swRawWrite = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++) await WriteSpikeFileAsync(folder, "raw_" + n + ".bin", tile.Rgb);
                swRawWrite.Stop();
                Log("S11 raw24 write: " + (swRawWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    " ms/file (" + tile.Rgb.Length + " bytes/file)");

                Log("S11 raw24 - read x" + fileCount + "...");
                byte[] rawLast = null;
                var swRawRead = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++) rawLast = await ReadSpikeFileAsync(folder, "raw_" + n + ".bin");
                swRawRead.Stop();
                bool rawOk = ByteArraysEqual(tile.Rgb, rawLast);
                Log("S11 raw24 read: " + (rawOk ? "OK" : "[FAIL] MISMATCH") + " - " +
                    (swRawRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") + " ms/file");

                // ---- RLE ----
                Log("S11 RLE - encode+write x" + fileCount + "...");
                int rleLastLen = 0;
                var swRleWrite = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++)
                {
                    byte[] encoded = SimpleRlePixelCodec.Encode(tile.Rgb, tile.PixelCount);
                    rleLastLen = encoded.Length;
                    await WriteSpikeFileAsync(folder, "rle_" + n + ".bin", encoded);
                }
                swRleWrite.Stop();
                Log("S11 RLE encode+write: " + (swRleWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    " ms/file (" + rleLastLen + " bytes/file, " + (100.0 * rleLastLen / tile.RawSize).ToString("F1") + "% of raw)");

                Log("S11 RLE - read+decode x" + fileCount + "...");
                bool rleOk = true;
                var swRleRead = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++)
                {
                    byte[] encoded = await ReadSpikeFileAsync(folder, "rle_" + n + ".bin");
                    byte[] decoded = SimpleRlePixelCodec.Decode(encoded, tile.PixelCount);
                    if (n == 0) rleOk = ByteArraysEqual(tile.Rgb, decoded);
                }
                swRleRead.Stop();
                Log("S11 RLE read+decode: " + (rleOk ? "OK" : "[FAIL] MISMATCH") + " - " +
                    (swRleRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") + " ms/file");

                // ---- JPEG 80% ----
                Log("S11 JPEG 80% - encode+write x" + fileCount + "...");
                int jpegLastLen = 0;
                var swJpegWrite = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++)
                {
                    byte[] encoded = await EncodeJpegAsync(tile.Bgra, tile.Size, tile.Size, 0.8);
                    jpegLastLen = encoded.Length;
                    await WriteSpikeFileAsync(folder, "jpg_" + n + ".bin", encoded);
                }
                swJpegWrite.Stop();
                Log("S11 JPEG encode+write: " + (swJpegWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    " ms/file (" + jpegLastLen + " bytes/file, " + (100.0 * jpegLastLen / tile.RawSize).ToString("F1") + "% of raw)");

                Log("S11 JPEG 80% - read+decode x" + fileCount + "...");
                bool jpegOk = true;
                var swJpegRead = Stopwatch.StartNew();
                for (int n = 0; n < fileCount; n++)
                {
                    byte[] encoded = await ReadSpikeFileAsync(folder, "jpg_" + n + ".bin");
                    byte[] decoded = await DecodeJpegAsync(encoded);
                    if (n == 0) jpegOk = decoded.Length == tile.Bgra.Length;
                }
                swJpegRead.Stop();
                Log("S11 JPEG 80% read+decode: " + (jpegOk ? "decoded size OK (lossy)" : "[FAIL] SIZE MISMATCH") + " - " +
                    (swJpegRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") + " ms/file");

                Pass("S11 tile disk I/O", "raw24 write " + (swRawWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    "/read " + (swRawRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    " ms  |  RLE write " + (swRleWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    "/read " + (swRleRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    " ms  |  JPEG write " + (swJpegWrite.ElapsedMilliseconds / (double)fileCount).ToString("F2") +
                    "/read " + (swJpegRead.ElapsedMilliseconds / (double)fileCount).ToString("F2") + " ms (all ms/file)");
            }
            finally
            {
                // Best-effort cleanup - don't leave 60 spike files sitting on the phone's flash
                // permanently. Not wrapped in its own try/catch per file since a failure here
                // isn't worth surfacing - it's throwaway spike output either way.
                try
                {
                    foreach (StorageFile f in await folder.GetFilesAsync())
                        await f.DeleteAsync();
                }
                catch { /* best-effort, see above */ }
            }
        }

        private static async Task WriteSpikeFileAsync(StorageFolder folder, string name, byte[] bytes)
        {
            StorageFile file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            using (var writer = new System.IO.BinaryWriter(stream.AsStreamForWrite()))
            {
                writer.Write(bytes);
                writer.Flush();
            }
        }

        private static async Task<byte[]> ReadSpikeFileAsync(StorageFolder folder, string name)
        {
            StorageFile file = await folder.GetFileAsync(name);
            using (var stream = await file.OpenReadAsync())
            using (var reader = new System.IO.BinaryReader(stream.AsStreamForRead()))
                return reader.ReadBytes((int)stream.Size);
        }

        private static async Task<byte[]> EncodeJpegAsync(byte[] bgra, int width, int height, double quality)
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                var propertySet = new BitmapPropertySet();
                propertySet.Add("ImageQuality", new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single));
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, propertySet);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
                await encoder.FlushAsync();

                var result = new byte[stream.Size];
                stream.Seek(0);
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(result);
                }
                return result;
            }
        }

        private static async Task<byte[]> DecodeJpegAsync(byte[] jpegBytes)
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                await stream.WriteAsync(jpegBytes.AsBuffer());
                stream.Seek(0);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                return pixelData.DetachPixelData();
            }
        }

        private static bool ByteArraysEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private void AppendSampleRow(string label, WriteableBitmap bitmap)
        {
            var row = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            row.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap });
            var border = new Border
            {
                BorderBrush = new SolidColorBrush(Colors.Gray),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Colors.Black),
                Margin = new Thickness(0, 2, 0, 0),
                Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new Image { Source = bitmap, Stretch = Stretch.None },
            };
            row.Children.Add(border);
            PreviewPanel.Children.Add(row);
        }

        /// <summary>Builds a WriteableBitmap from an already-composited premultiplied BGRA
        /// buffer (unlike <see cref="BuildGrayscaleBitmap"/>, which takes a bare alpha map) -
        /// used for the fonts/halo/colour samples, which arrive fully colour-composited.</summary>
        private WriteableBitmap BuildBgraBitmap(byte[] bgra, int width, int height)
        {
            var wb = new WriteableBitmap(Math.Max(1, width), Math.Max(1, height));
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(bgra, 0, bgra.Length);
            }
            wb.Invalidate();
            return wb;
        }

        private void LogAssemblyLoadHint(Exception ex)
        {
            string exName = ex.GetType().FullName;
            if (exName == "System.IO.FileLoadException" || exName == "System.IO.FileNotFoundException" || ex is TypeLoadException)
            {
                Log("       ^ ASSEMBLY LOAD failure for SharpDX.Direct2D1 - same failure class the uap10.0");
                Log("         SharpDX packages hit (see S6/S7's note). If this net45 build hits it too, stop");
                Log("         per PHONE-TEXT-RASTER-PLAN.md's Stage 0 fallback and reconsider RenderTargetBitmap.");
            }
        }

        /// <summary>Builds a premultiplied-white-on-transparent WriteableBitmap from a 1-byte/px
        /// alpha coverage map - i.e. R=G=B=A=coverage, so the preview shows white glyph ink at
        /// full coverage fading to nothing, matching how a text halo/fill would actually be
        /// tinted+blitted later (MaskBlitter, per the subplan) rather than showing raw alpha as
        /// a grayscale image (which would look inverted/confusing).</summary>
        private WriteableBitmap BuildGrayscaleBitmap(byte[] alpha, int width, int height)
        {
            var wb = new WriteableBitmap(Math.Max(1, width), Math.Max(1, height));
            using (var stream = wb.PixelBuffer.AsStream())
            {
                byte[] row = new byte[width * 4];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte a = alpha[y * width + x];
                        int o = x * 4;
                        row[o] = a; row[o + 1] = a; row[o + 2] = a; row[o + 3] = a; // premultiplied BGRA
                    }
                    stream.Write(row, 0, row.Length);
                }
            }
            wb.Invalidate();
            return wb;
        }
    }
}
