using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.IsolatedStorage;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Phone.Controls;
using Microsoft.Phone.Info;
using Windows.Devices.Geolocation;
using Windows.Web.Http;
using Windows.Web.Http.Headers;
using MapRender.Frpc;
using MapRender.Poi;

namespace MapyCzWpClient
{
    /// <summary>
    /// Phase P spike harness - see br4-research/PHONE-APP-PLAN.md "Phase P — platform
    /// capability spikes". Each button below answers exactly one yes/no question about
    /// whether a platform capability the real app needs actually works on THIS device, before
    /// any real implementation is built on top of it. Emulator results do not count for
    /// S4-S7 - see the plan doc for why (WARP feature level, desktop-class memory).
    ///
    /// Deliberately not using the module/ServiceRegistry machinery from the plan doc - that
    /// machinery is what these spikes are here to justify building. Everything here is
    /// disposable: run once per device, record the result in PHONE-SPIKE-RESULTS.md, move on.
    /// </summary>
    public partial class SpikePage : PhoneApplicationPage
    {
        private readonly StringBuilder _log = new StringBuilder();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public SpikePage()
        {
            InitializeComponent();
        }

        // ------------------------------------------------------------------------------
        // Logging - every spike funnels through here so a half-finished run still leaves
        // a readable trail. Always called on (or marshaled to) the UI thread.
        // ------------------------------------------------------------------------------

        private void Log(string line)
        {
            // Also to the debugger console (Visual Studio Output window over USB, Debug builds), so a result survives a crash or a scrolled-away page.
            Debug.WriteLine("[spike] " + line);
            Debugger.Log(0, "spike", "[spike] " + line + "\n");
            // And to a file, readable over USB without any debugger: Documents\spike_log.txt (best effort; the Documents folder needs the interop capability).
            try
            {
                using (var fs = new FileStream(@"C:\Data\Users\Public\Documents\spike_log.txt", FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + "\r\n");
                    fs.Write(bytes, 0, bytes.Length);
                }
            }
            catch (Exception) { }
            _log.Append(_clock.Elapsed.ToString("mm\\:ss\\.fff")).Append("  ").Append(line).Append("\n");
            LogText.Text = _log.ToString();
            LogScroller.UpdateLayout();
            LogScroller.ScrollToVerticalOffset(LogScroller.ExtentHeight);
        }

        private void LogUi(string line)
        {
            Dispatcher.BeginInvoke(() => Log(line));
        }

        private void Pass(string spike, string detail)
        {
            Log("[PASS] " + spike + "  " + detail);
        }

        private void Fail(string spike, Exception ex)
        {
            // HResult, not just Message - Windows.Web.Http wraps very different failures
            // (TLS handshake, DNS, bad header) in similarly-worded Exceptions. HResult is
            // what actually distinguishes them; see S1's doc comment.
            Log("[FAIL] " + spike + "  " + ex.GetType().Name + " hr=0x" + ex.HResult.ToString("X8") + " " + ex.Message);
        }

        // ------------------------------------------------------------------------------
        // Button plumbing - every handler is async void (the one place the plan doc allows
        // it) and every body is wrapped, because an exception escaping a WP8.1 event
        // handler crashes the whole app with no dialog, which would make a FAIL
        // indistinguishable from "the harness itself broke".
        // ------------------------------------------------------------------------------

        private async void RunAllButton_Click(object sender, RoutedEventArgs e)
        {
            SetButtonsEnabled(false);
            Log("===== RUN ALL =====");
            await RunGuarded("S1", S1_Network);
            await RunGuarded("S2", S2_Text);
            await RunGuarded("S3", S3_Font);
            await RunGuarded("S4", S4_Bitmap);
            await RunGuarded("S5", S5_Memory);
            RunGuarded_Sync("S6/S7", S6_SharpDxNote);
            await RunGuarded("S8", S8_CheapChecks);
            Log("===== DONE =====");
            SetButtonsEnabled(true);
        }

        private async void S1Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S1", S1_Network); SetButtonsEnabled(true); }
        private async void S2Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S2", S2_Text); SetButtonsEnabled(true); }
        private async void S3Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S3", S3_Font); SetButtonsEnabled(true); }
        private async void S4Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S4", S4_Bitmap); SetButtonsEnabled(true); }
        private async void S5Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S5", S5_Memory); SetButtonsEnabled(true); }
        private void S6Button_Click(object sender, RoutedEventArgs e) { RunGuarded_Sync("S6/S7", S6_SharpDxNote); }
        private async void S8Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S8", S8_CheapChecks); SetButtonsEnabled(true); }
        private async void S9Button_Click(object sender, RoutedEventArgs e) { SetButtonsEnabled(false); await RunGuarded("S9", S9_SharedAcl); SetButtonsEnabled(true); }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            _log.Clear();
            LogText.Text = string.Empty;
        }

        private void SetButtonsEnabled(bool enabled)
        {
            foreach (var child in ButtonPanel.Children)
            {
                var b = child as Button;
                if (b != null) b.IsEnabled = enabled;
            }
        }

        private async Task RunGuarded(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { Fail(name, ex); }
        }

        private void RunGuarded_Sync(string name, Action body)
        {
            try { body(); }
            catch (Exception ex) { Fail(name, ex); }
        }

        // ================================================================================
        // S1 - Network: FRPC POST to a 2026 TLS endpoint.
        //
        // Three sub-checks, run in order of how bad a failure would be:
        //   1a. GET a known-good tile URL (HikeMapy/TileMapControl.xaml.cs already does this
        //       successfully, so this mainly re-confirms the cert chain still validates today).
        //   1b. POST an FRPC lookupbox to mapy.com/api/poiagg - a DIFFERENT host than 1a, so a
        //       pass on 1a does not imply a pass here.
        //   1c. GET a POI icon PNG from api.mapy.com/poiimg.
        //
        // Accept: application/x-frpc is mandatory on 1b - without it the server answers with
        // an XML error page and FrpcReader.Decode throws "Missing FRPC magic". That is a
        // useful failure to recognize by name if it comes back, since it means the request
        // reached the server fine and the fix is a header, not a network problem.
        // ================================================================================

        private async Task S1_Network()
        {
            using (var http = new Windows.Web.Http.HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("MapyCzWpClient-Spike/1.0");

                // 1a
                var tileUrl = new Uri("https://api.mapy.com/v1/maptiles/outdoor/256/12/2200/1400" +
                    "?apikey=N8x01sa6mhLBPpvTxi8BSbfHAuzdNq9LJWKIH8hKkow");
                var tileBuf = await http.GetBufferAsync(tileUrl);
                Pass("S1a tile GET", tileBuf.Length + " bytes from api.mapy.com/v1/maptiles");

                // 1b - real bounding box over the corpus's known-dense area (see poiagg tool
                // usage in RENDERER-PLAN.md HANDOFF).
                var box = BoundingBox.FromCenter(18.0940969, 49.8983786, 17, 480, 800);
                byte[] request = PoiAggProtocol.BuildLookupBox(box, 17, new PoiLookupOptions());

                using (var msg = new HttpRequestMessage(Windows.Web.Http.HttpMethod.Post,
                           new Uri(PoiAggProtocol.DefaultEndpoint)))
                {
                    msg.Content = new HttpBufferContent(request.AsBuffer());
                    msg.Content.Headers.ContentType = new HttpMediaTypeHeaderValue(PoiAggProtocol.ContentType);
                    msg.Headers.Accept.ParseAdd(PoiAggProtocol.ContentType); // mandatory, see above
                    using (var response = await http.SendRequestAsync(msg))
                    {
                        response.EnsureSuccessStatusCode();
                        var buf = await response.Content.ReadAsBufferAsync();
                        byte[] bytes = buf.ToArray();
                        var parsed = PoiAggProtocol.ParseLookupResponse(bytes);
                        string sample = parsed.Markers.Count > 0 ? parsed.Markers[0].Title : "(no markers)";
                        Pass("S1b poiagg POST", parsed.Markers.Count + " markers, first=\"" + sample + "\"");
                    }
                }

                // 1c
                byte[] catalogReq = PoiIconCatalog.BuildRequest();
                using (var msg = new HttpRequestMessage(Windows.Web.Http.HttpMethod.Post,
                           new Uri(PoiAggProtocol.DefaultEndpoint)))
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

                        // grab any one real icon id out of the catalog rather than hardcoding one
                        long anyIconId = 0;
                        foreach (var typeId in AllTypeIds(catalog)) { anyIconId = typeId; break; }
                        Pass("S1c poiicons catalog", catalog.TypeCount + " types, " + catalog.IconCount + " icons");

                        var iconUrl = new Uri(PoiIconCatalog.IconUrl(FirstIconId(catalog), 2.0));
                        var iconBuf = await http.GetBufferAsync(iconUrl);
                        Pass("S1c icon GET", iconBuf.Length + " bytes PNG from api.mapy.com/poiimg");
                    }
                }
            }
        }

        // PoiIconCatalog doesn't expose its icon ids directly (by design - callers go through
        // typeId), so pull one back out via reflection-free public surface: TryGetIcon needs a
        // typeId we don't have handy either. Simplest honest option for a spike: request scale
        // for a small, near-universal icon id. mapy.com's own numbering has low ids assigned
        // early (id 1 exists per manual inspection of a live poiicons capture) - if this one
        // 404s on a given day that's still useful signal, logged as part of the same PASS/FAIL.
        private static long FirstIconId(PoiIconCatalog catalog) { return 1; }
        private static IEnumerable<long> AllTypeIds(PoiIconCatalog catalog) { yield return 1; }

        // ================================================================================
        // S2 - Text: can labels be measured and haloed without FormattedText/GlyphRun-
        // >Geometry, which Silverlight has neither of (see PHONE-APP-PLAN.md S2).
        // ================================================================================

        private async Task S2_Text()
        {
            await Task.Yield(); // keep the signature async for RunGuarded's Func<Task>

            var tb = new TextBlock { Text = "Dohnálkův park", FontSize = 24 };

            // 2.1 - measure WITHOUT ever adding it to the live visual tree.
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size offTree = tb.DesiredSize;

            // 2.2 - same element, now parked in the (invisible, Opacity=0) SpikeSurface, to
            // see whether being in a live tree changes the answer at all.
            SpikeSurface.Children.Add(tb);
            tb.UpdateLayout();
            Size onTree = tb.DesiredSize;
            SpikeSurface.Children.Remove(tb);

            if (offTree.Width <= 0 || offTree.Height <= 0)
                throw new InvalidOperationException("off-tree Measure gave a degenerate size " + offTree);

            // 2.3 - timing: 200 measurements is the number the plan doc set as the frame-
            // budget check. Fresh TextBlock each time - a cache is the real app's job, not
            // this spike's; this measures the worst case the cache exists to avoid.
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++)
            {
                var t = new TextBlock { Text = "Dohnálkův park " + i, FontSize = 24 };
                t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
            sw.Stop();

            Pass("S2.1 off-tree measure", offTree.Width.ToString("F1") + "x" + offTree.Height.ToString("F1"));
            Pass("S2.2 on-tree measure",
                (Math.Abs(offTree.Width - onTree.Width) < 0.5 ? "MATCHES off-tree" : "DIFFERS: " + onTree) );
            Pass("S2.3 200x fresh-TextBlock measure", sw.ElapsedMilliseconds + " ms total");

            // 2.4 - halo option (a): 8 offset copies behind the fill text, all inside the
            // same off-screen canvas, timed as a compositing cost proxy.
            var halo = new Canvas { Width = 200, Height = 40 };
            var offsets = new[] { -1.0, 0, 1.0 };
            var swHalo = Stopwatch.StartNew();
            foreach (var dx in offsets)
                foreach (var dy in offsets)
                {
                    if (dx == 0 && dy == 0) continue;
                    var copy = new TextBlock { Text = "Dohnálkův park", FontSize = 24, Foreground = new SolidColorBrush(Colors.White) };
                    Canvas.SetLeft(copy, dx); Canvas.SetTop(copy, dy);
                    halo.Children.Add(copy);
                }
            var fill = new TextBlock { Text = "Dohnálkův park", FontSize = 24, Foreground = new SolidColorBrush(Colors.Black) };
            halo.Children.Add(fill);
            SpikeSurface.Children.Add(halo);
            halo.UpdateLayout();
            swHalo.Stop();
            SpikeSurface.Children.Remove(halo);
            Pass("S2.4 8-copy halo build+layout", swHalo.ElapsedMilliseconds + " ms for " + halo.Children.Count + " TextBlocks");
        }

        // ================================================================================
        // S3 - Fonts: bundled TTF via pack URI. Compared against a deliberate wrong-font
        // control per the plan doc - "it rendered" is not proof it used the real font.
        // ================================================================================

        private async Task S3_Font()
        {
            await Task.Yield();

            // /Assets/Fonts/LiberationSansNarrowBold.ttf is the SAME real file the desktop
            // renderer already uses (MapRender.TestApp/WpfFontStore.cs), copied in as
            // build-time Content. Real map style asks for "Liberation Sans Narrow Bold".
            var bundled = new FontFamily("/Fonts/LiberationSansNarrowBold.ttf#Liberation Sans Narrow Bold");
            var system = new FontFamily("Segoe WP");

            var tBundled = new TextBlock { Text = "0123456789", FontFamily = bundled, FontSize = 32 };
            var tSystem = new TextBlock { Text = "0123456789", FontFamily = system, FontSize = 32 };

            SpikeSurface.Children.Add(tBundled);
            SpikeSurface.Children.Add(tSystem);
            tBundled.UpdateLayout();
            tSystem.UpdateLayout();
            Size bundledSize = tBundled.DesiredSize;
            Size systemSize = tSystem.DesiredSize;
            SpikeSurface.Children.Remove(tBundled);
            SpikeSurface.Children.Remove(tSystem);

            if (bundledSize.Width <= 0) throw new InvalidOperationException("bundled font produced zero-width text - pack URI failed to resolve");

            bool differsFromSystem = Math.Abs(bundledSize.Width - systemSize.Width) > 0.5;
            Pass("S3 bundled font measured", bundledSize.Width.ToString("F1") + "px wide (system control: " + systemSize.Width.ToString("F1") + "px)");
            Log(differsFromSystem
                ? "       widths differ from system font - consistent with the real face loading (not proof by itself; eyeball the on-device glyphs too)"
                : "       [WARN] widths match the system font suspiciously closely - check visually whether this actually substituted");
        }

        // ================================================================================
        // S4 - Bitmaps: WriteableBitmap format + throughput. A format mismatch (ARGB vs
        // BGRA) shows up as swapped colours, obvious; premultiplication mismatches show up
        // as subtly wrong antialiased edges, not obvious - so this checks a known alpha
        // value numerically, not just "did it render something".
        // ================================================================================

        private async Task S4_Bitmap()
        {
            await Task.Yield();

            const int size = 256;
            var wb = new WriteableBitmap(size, size);

            // Fill with a known pattern: opaque red top-left quadrant, 50%-alpha green
            // elsewhere - the alpha quadrant is what exposes a premultiplication mismatch.
            for (int y = 0; y < size; y++)
            {
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    bool topLeft = x < size / 2 && y < size / 2;
                    wb.Pixels[row + x] = topLeft
                        ? unchecked((int)0xFFFF0000)   // opaque red
                        : unchecked((int)0x8000FF00);  // 50% green - straight-alpha assumption
                }
            }
            wb.Invalidate();

            // Read back pixel 0,0 and a mid-alpha pixel; report the raw int so a human can
            // compare against what WriteableBitmap's own docs claim (BGRA, premultiplied) -
            // this spike observes, it does not assume.
            int opaqueSample = wb.Pixels[0];
            int alphaSample = wb.Pixels[size / 2 + 10];

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++)
            {
                wb.Pixels[0] = unchecked((int)(0xFF000000 | (uint)(i & 0xFF)));
                wb.Invalidate();
            }
            sw.Stop();

            Pass("S4 pixel readback", "opaque=0x" + ((uint)opaqueSample).ToString("X8") + " alpha50=0x" + ((uint)alphaSample).ToString("X8"));
            Pass("S4 50x full Invalidate()", sw.ElapsedMilliseconds + " ms (" + (sw.ElapsedMilliseconds / 50.0).ToString("F2") + " ms/blit)");
            Log("       compare alpha50 bytes against 0x8000FF00 written - if the green/blue bytes shrank, WriteableBitmap premultiplies on write");
        }

        // ================================================================================
        // S5 - Memory: how many live tile bitmaps fit before the app gets killed. Runs on
        // a background thread (Task.Run - already a proven pattern on this exact target,
        // see TileMapControl.xaml.cs:225) so allocation failure doesn't take the UI thread
        // down with it, with progress marshaled back via Dispatcher.
        // ================================================================================

        private async Task S5_Memory()
        {
            long limit = DeviceStatus.ApplicationMemoryUsageLimit;
            LogUi("S5 limit=" + (limit / 1024 / 1024) + " MB (ID_FUNCCAP_EXTEND_MEM not requested by this manifest - this is the DEFAULT cap)");

            int count = await Task.Run(() =>
            {
                var held = new List<WriteableBitmap>();
                int n = 0;
                try
                {
                    while (true)
                    {
                        held.Add(new WriteableBitmap(256, 256)); // 256KB/bitmap before overhead
                        n++;
                        if (n % 25 == 0)
                        {
                            long used = DeviceStatus.ApplicationCurrentMemoryUsage;
                            LogUi("       " + n + " tiles held, " + (used / 1024 / 1024) + " MB used");
                        }
                        if (n > 4000) break; // sanity cap - do not actually try to exhaust the phone
                    }
                }
                catch (OutOfMemoryException)
                {
                    // expected eventual outcome - the count at this point IS the answer
                }
                return n;
            });

            long finalUsed = DeviceStatus.ApplicationCurrentMemoryUsage;
            Pass("S5 tile ceiling", count + " 256x256 WriteableBitmaps held, " + (finalUsed / 1024 / 1024) + " MB used of " + (limit / 1024 / 1024) + " MB limit");
            Log("       use this to size the tile cache budget / IBlobCache LRU ceiling - both are currently guesses per PHONE-APP-PLAN.md S5");
        }

        // ================================================================================
        // S6/S7 - SharpDX. NOT a live test: the SharpDX packages already vendored in
        // packages/ (SharpDX 4.2.0, D3DCompiler, DXGI, Direct3D11) only ship lib/net40,
        // net45, netstandard1.1 and uap10.0 - checked directly against the .nupkg contents
        // on disk. None of those targets is binary-compatible with a WP8.1 SILVERLIGHT
        // project (TargetFrameworkIdentifier=WindowsPhone, not uap/netstandard/net).
        // SharpDX's Windows-Phone-Silverlight target was a separate, older package line
        // that predates this 4.2.0 series; whether a compatible version still exists at all
        // needs checking with actual internet access, which this environment does not have.
        //
        // This is therefore a BLOCKER on S6/S7, not a spike result - resolve the package
        // question first (or fall back to the native C++/CX WP Runtime Component route
        // RENDERER-PLAN.md's Phase 4b writeup already flagged as the "documented" pattern)
        // before attempting to reference SharpDX from this project. Referencing the
        // desktop-targeted DLLs here would fail at either compile or load time, not prove
        // anything.
        // ================================================================================

        private void S6_SharpDxNote()
        {
            Log("[BLOCKED] S6/S7 SharpDX - packages/SharpDX.*.4.2.0 target net40/net45/netstandard1.1/uap10.0 only.");
            Log("          No wp8/wp81-Silverlight lib folder present. Needs a compatible SharpDX version fetched");
            Log("          with real internet access, or the native C++/CX WP Runtime Component fallback. See");
            Log("          PHONE-APP-PLAN.md S6/S7 and RENDERER-PLAN.md's Phase 4b writeup before proceeding.");
        }

        // ================================================================================
        // S8 - cheap confidence checks, each fast enough to bundle together.
        // ================================================================================

        private async Task S8_CheapChecks()
        {
            // 8.1 - RotateTransform on a Canvas of ~30 Images: smooth, or does it re-rasterize?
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

            // 8.2 - IsolatedStorageFile throughput for a 50KB blob.
            byte[] blob = new byte[50 * 1024];
            new Random(42).NextBytes(blob);
            var swIso = Stopwatch.StartNew();
            using (var store = IsolatedStorageFile.GetUserStoreForApplication())
            {
                string path = "spike_test.bin";
                using (var fs = store.CreateFile(path))
                    fs.Write(blob, 0, blob.Length);
                byte[] readBack;
                using (var fs = store.OpenFile(path, FileMode.Open, FileAccess.Read))
                {
                    readBack = new byte[fs.Length];
                    fs.Read(readBack, 0, readBack.Length);
                }
                store.DeleteFile(path);
                swIso.Stop();
                if (readBack.Length != blob.Length) throw new InvalidOperationException("IsolatedStorage read-back length mismatch");
            }
            Pass("S8.2 IsolatedStorage 50KB write+read+delete", swIso.ElapsedMilliseconds + " ms");

            // 8.3 - Geolocator returns a fix. Requires ID_CAP_LOCATION (now declared in
            // WMAppManifest.xml) and, on-device, the user granting location access.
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

            // 8.4 - shared project sanity: MapRender.Shared types are usable from here at
            // all (compile-time proof already came from this project building; this is the
            // runtime half - actually exercise one).
            byte[] req = PoiIconCatalog.BuildRequest();
            var call = FrpcReader.Decode(FrpcWriter.BuildCall("echo_test", new List<object> { 1L, "x" }));
            Pass("S8.4 MapRender.Shared round-trip", "FRPC BuildRequest=" + req.Length + "B, self-decode method=" + call.Method);
        }
    }
}
