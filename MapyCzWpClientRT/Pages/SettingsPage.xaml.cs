using System;
using System.Globalization;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Pages
{
    public sealed partial class SettingsPage : Page
    {
        // Suppresses the Save() call the initial IsChecked-from-storage sync below would
        // otherwise trigger via RadioButton's own Checked event - harmless (it would just
        // re-save the same value that was loaded), but pointless, so skip it.
        private bool _syncingFromStorage;

        // Captured from the "Obecné" panel via FindName in ScalePanel_Loaded (see that method's
        // doc comment) so the two Clear*CacheButton_Click handlers can refresh their own block
        // without re-walking the tree. Two separate fields (not one combined stat) since the two
        // caches are now shown/cleared independently - see SettingsPage.xaml's own comment.
        private TextBlock _renderedCacheStatsText;
        private TextBlock _sourceCacheStatsText;

        public SettingsPage()
        {
            InitializeComponent();

            // Only the two elements that are direct children of the PAGE can be localized here;
            // everything else on this page lives inside the HubSection's DataTemplate and has no
            // field until that template is instantiated - see LocalizePanel.
            HeaderBand.Title = Loc.S("Settings_Title", "Nastavení");
            GeneralSection.Header = Loc.S("Settings_SectionMap", "Mapa");
            AccountSection.Header = Loc.S("Settings_SectionAccount", "Účet");
            DataSection.Header = Loc.S("Settings_SectionData", "Data");
            NetworkSection.Header = Loc.S("Settings_SectionNetwork", "Síť");
            PositionSection.Header = Loc.S("Settings_SectionPosition", "Poloha");
            DiagnosticsSection.Header = Loc.S("Settings_SectionDiagnostics", "Diagnostika");
            AboutSection.Header = Loc.S("Settings_SectionAbout", "O aplikaci");
        }

        private void AboutPanel_Loaded(object sender, RoutedEventArgs e)
        {
            var panel = (Panel)sender;
            var text = panel.FindName("AboutVersionText") as TextBlock;
            if (text == null) return;
            Loc.ApplyText(panel.FindName("AboutTitle") as TextBlock, "About_Title");
            Loc.ApplyText(panel.FindName("AboutModelsHeading") as TextBlock, "About_ModelsHeading");
            Loc.ApplyText(panel.FindName("AboutModelsText") as TextBlock, "About_ModelsText");
            Loc.ApplyText(panel.FindName("AboutLibsHeading") as TextBlock, "About_LibsHeading");
            Loc.ApplyText(panel.FindName("AboutLibsText") as TextBlock, "About_LibsText");
            Loc.ApplyText(panel.FindName("AboutDataHeading") as TextBlock, "About_DataHeading");
            Loc.ApplyText(panel.FindName("AboutDataText") as TextBlock, "About_DataText");
            string version = "?";
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                version = v.Major + "." + v.Minor + "." + v.Build + "." + v.Revision;
            }
            catch { }
            string architecture = "";
            try { architecture = ", " + Windows.ApplicationModel.Package.Current.Id.Architecture; } catch { }
            text.Text = Loc.S("About_Version", "Verze") + " " + version + architecture;
        }

        /// <summary>See SettingsPage.xaml's comment on why this can't just be three x:Name
        /// fields - walks the "Obecné" StackPanel's own RadioButton children and checks
        /// whichever one's Tag matches the currently-persisted scale.</summary>
        private void ScalePanel_Loaded(object sender, RoutedEventArgs e)
        {
            var panel = (Panel)sender;
            LocalizePanel(panel);
            double current = TileScaleSettings.Load();

            _syncingFromStorage = true;
            try
            {
                foreach (var child in panel.Children)
                {
                    var radio = child as RadioButton;
                    if (radio == null || radio.GroupName == "CacheSize") continue;
                    double optionValue;
                    if (double.TryParse((string)radio.Tag, NumberStyles.Float, CultureInfo.InvariantCulture, out optionValue))
                        radio.IsChecked = Math.Abs(optionValue - current) < 0.01;
                }
            }
            finally
            {
                _syncingFromStorage = false;
            }

            // Same DataTemplate-namescope reasoning as the RadioButton loop above - FindName
            // works here even without a compiler-generated field because the template's root
            // (this panel) registers its own namescope when instantiated.
            var heading = panel.FindName("CacheSizeHeading") as TextBlock;
            if (heading != null) heading.Text = Loc.S("Settings_CacheSizeHeading", "Velikost mezipaměti");
            var hint = panel.FindName("CacheSizeHintText") as TextBlock;
            if (hint != null) hint.Text = Loc.S("Settings_CacheSizeHint",
                "Násobek výchozího limitu (500 vykreslených a 1000 zdrojových dlaždic). Větší mezipaměť = méně stahování, ale víc místa na disku.");
            int curCache = CacheSizeSettings.Load();
            _syncingFromStorage = true;
            try
            {
                foreach (var child in panel.Children)
                {
                    var radio = child as RadioButton;
                    if (radio == null || radio.GroupName != "CacheSize") continue;
                    radio.IsChecked = (string)radio.Tag == curCache.ToString(CultureInfo.InvariantCulture);
                }
            }
            finally { _syncingFromStorage = false; }

            // This handler runs for every section's panel (each has its own namescope and only its own elements), so a field is set only
            // when this panel has the element - otherwise the next panel would overwrite it with null.
            var crashText = panel.FindName("CrashLogText") as TextBlock;
            if (crashText != null) { _crashLogText = crashText; RefreshCrashLog(); }

            if (panel.FindName("AccountStateText") != null) HookAccountPanel(panel);

            var bgText = panel.FindName("BgTaskText") as TextBlock;
            if (bgText != null)
            {
                _bgTaskText = bgText;
                _bgHistoryToggle = panel.FindName("BgHistoryUnlimitedToggle") as ToggleSwitch;
                _syncingFromStorage = true;
                try { _bgHistoryToggle.IsOn = BgHistory.Unlimited; } finally { _syncingFromStorage = false; }
                _bgHistoryToggle.Toggled += (s2, e2) => { if (!_syncingFromStorage) BgHistory.Unlimited = _bgHistoryToggle.IsOn; };
                ((Button)panel.FindName("BgHistoryAllButton")).Click += async (s2, e2) => { _bgHistoryShowAll = true; await RefreshBgHistoryAsync(); };
                ((Button)panel.FindName("BgHistoryClearButton")).Click += async (s2, e2) => { await BgHistory.ClearAsync(); _bgHistoryShowAll = false; RefreshBgTaskStatus(); };
                RefreshBgTaskStatus();
            }

            var renderedStats = panel.FindName("RenderedCacheStatsText") as TextBlock;
            if (renderedStats != null)
            {
                _renderedCacheStatsText = renderedStats;
                _sourceCacheStatsText = panel.FindName("SourceCacheStatsText") as TextBlock;
                var ignoredRendered = RefreshRenderedCacheStatsAsync();
                var ignoredSource = RefreshSourceCacheStatsAsync();
            }

            var hillshadeToggle = panel.FindName("HillshadeToggle") as ToggleSwitch;
            if (hillshadeToggle != null)
            {
                _syncingFromStorage = true;
                try { hillshadeToggle.IsOn = HillshadeSettings.Load(); }
                finally { _syncingFromStorage = false; }
            }

            var gpsSmoothingToggle = panel.FindName("GpsSmoothingToggle") as ToggleSwitch;
            if (gpsSmoothingToggle != null)
            {
                _syncingFromStorage = true;
                try { gpsSmoothingToggle.IsOn = GpsSmoothingSettings.Load(); }
                finally { _syncingFromStorage = false; }
            }

            var coarseToggle = panel.FindName("CoarseFirstToggle") as ToggleSwitch;
            var abortToggle = panel.FindName("AbortFarToggle") as ToggleSwitch;
            _syncingFromStorage = true;
            try
            {
                if (coarseToggle != null) coarseToggle.IsOn = TileLoadingSettings.CoarseFirst;
                if (abortToggle != null) abortToggle.IsOn = TileLoadingSettings.AbortFar;
            }
            finally { _syncingFromStorage = false; }

            var tlsToggle = panel.FindName("BuiltInTlsToggle") as ToggleSwitch;
            if (tlsToggle != null)
            {
                _syncingFromStorage = true;
                try { tlsToggle.IsOn = ProxySettings.LoadBuiltInTls(); }
                finally { _syncingFromStorage = false; }
            }
            var tlsStatus = panel.FindName("BuiltInTlsStatusText") as TextBlock;
            if (tlsStatus != null) { _tlsStatusText = tlsStatus; RefreshTlsStatus(); }

            // Same DataTemplate-namescope FindName reasoning as everything else on this panel.
            var proxyUrlBox = panel.FindName("ProxyUrlBox") as TextBox;
            if (proxyUrlBox != null)
            {
                _syncingFromStorage = true;
                try { proxyUrlBox.Text = ProxySettings.Load(); }
                finally { _syncingFromStorage = false; }
            }
        }

        /// <summary>Every visible string on this page except the two set in the constructor -
        /// they all live inside the HubSection's DataTemplate, so they have no code-behind fields
        /// and can only be reached once the template is instantiated (same namescope-FindName
        /// reasoning as ScalePanel_Loaded's other lookups). Called FIRST from there, before the
        /// stats refreshes, so that the async refresh's own text wins rather than being
        /// overwritten back to the placeholder.
        ///
        /// Every call is a no-op on a Czech phone - Loc.ApplyText/ApplyContent return immediately
        /// when the UI isn't English, so the XAML literal stands. See Platform/Loc.cs.</summary>
        private static void LocalizePanel(Panel panel)
        {
            Loc.ApplyText(panel.FindName("TileScaleHeading") as TextBlock, "Settings_TileScaleHeading");
            Loc.ApplyText(panel.FindName("TileScaleHintText") as TextBlock, "Settings_TileScaleHint");
            Loc.ApplyContent(panel.FindName("TileScale10Option") as ContentControl, "Settings_TileScale10");
            Loc.ApplyContent(panel.FindName("TileScale15Option") as ContentControl, "Settings_TileScale15");
            Loc.ApplyContent(panel.FindName("TileScale20Option") as ContentControl, "Settings_TileScale20");

            Loc.ApplyText(panel.FindName("RenderedCacheHeading") as TextBlock, "Settings_RenderedCacheHeading");
            // The two stats lines carry a "Načítání…" placeholder that the async refresh replaces
            // moments later; localized anyway so the placeholder isn't briefly Czech in English.
            Loc.ApplyText(panel.FindName("RenderedCacheStatsText") as TextBlock, "Settings_Loading");
            Loc.ApplyText(panel.FindName("SourceCacheStatsText") as TextBlock, "Settings_Loading");
            Loc.ApplyContent(panel.FindName("ClearRenderedCacheButton") as ContentControl, "Settings_ClearRenderedCache");
            Loc.ApplyText(panel.FindName("SourceCacheHeading") as TextBlock, "Settings_SourceCacheHeading");
            Loc.ApplyContent(panel.FindName("ClearSourceCacheButton") as ContentControl, "Settings_ClearSourceCache");

            // ToggleSwitch.Header is a plain object property, not ContentControl.Content, so it
            // needs the raw Loc.S rather than ApplyContent.
            var hillshadeToggle = panel.FindName("HillshadeToggle") as ToggleSwitch;
            if (hillshadeToggle != null)
                hillshadeToggle.Header = Loc.S("Settings_Hillshade", "Stínování terénu (hillshade)");
            var gpsSmoothingToggle = panel.FindName("GpsSmoothingToggle") as ToggleSwitch;
            if (gpsSmoothingToggle != null)
                gpsSmoothingToggle.Header = Loc.S("Settings_GpsSmoothing", "Vyhlazování polohy GPS");
            Loc.ApplyText(panel.FindName("GpsSmoothingHintText") as TextBlock, "Settings_GpsSmoothingHint");

            Loc.ApplyText(panel.FindName("ProxyHeading") as TextBlock, "Settings_ProxyHeading");
            Loc.ApplyText(panel.FindName("ProxyHintText") as TextBlock, "Settings_ProxyHint");

            var tlsToggle = panel.FindName("BuiltInTlsToggle") as ToggleSwitch;
            if (tlsToggle != null)
            {
                tlsToggle.Header = Loc.S("Settings_BuiltInTls", "Přímé připojení k vectmap (vlastní TLS)");
                tlsToggle.OnContent = Loc.S("Settings_BuiltInTlsOn", "Vestavěné TLS");
                tlsToggle.OffContent = Loc.S("Settings_BuiltInTlsOff", "Proxy");
            }
            Loc.ApplyText(panel.FindName("BuiltInTlsHintText") as TextBlock, "Settings_BuiltInTlsHint");

            var coarseToggle = panel.FindName("CoarseFirstToggle") as ToggleSwitch;
            if (coarseToggle != null) coarseToggle.Header = Loc.S("Settings_CoarseFirst", "Nejdřív hrubá mapa (z13)");
            Loc.ApplyText(panel.FindName("CoarseFirstHintText") as TextBlock, "Settings_CoarseFirstHint");
            var abortToggle = panel.FindName("AbortFarToggle") as ToggleSwitch;
            if (abortToggle != null) abortToggle.Header = Loc.S("Settings_AbortFar", "Rušit vzdálené rozpracované dlaždice (pokročilé)");
            Loc.ApplyText(panel.FindName("AbortFarHintText") as TextBlock, "Settings_AbortFarHint");
        }

        /// <summary>Shared by both caches' stat lines, which differ only in which cache they
        /// counted. Singular gets its own key because Czech and English disagree about it in
        /// different places ("1 dlaždice uložena" changes the noun AND the participle; "1 tile
        /// stored" changes only the noun) - a single format string with a swapped-in noun cannot
        /// express both. The MB number stays InvariantCulture: it is formatted next to an
        /// InvariantCulture-formatted count and this app never switches the numeric paths.</summary>
        private static string FormatCacheStats(int count, long bytes)
        {
            if (count == 0) return Loc.S("Settings_CacheEmpty", "Mezipaměť je prázdná.");

            string format = count == 1
                ? Loc.S("Settings_CacheStatsOne", "{0} dlaždice uložena ({1} MB).")
                : Loc.S("Settings_CacheStatsMany", "{0} dlaždic uloženo ({1} MB).");
            double mb = bytes / (1024.0 * 1024.0);
            return string.Format(CultureInfo.InvariantCulture, format, count, mb.ToString("F1", CultureInfo.InvariantCulture));
        }

        /// <summary>Saved on EVERY keystroke, deliberately - the first version saved on LostFocus
        /// only, and the value was silently lost whenever the user typed the URL and then left
        /// via the back button or by the app suspending, neither of which reliably produces a
        /// LostFocus on this platform. The symptom was maddening: the setting looked entered, but
        /// after a restart the box was empty and every fetch still went direct. A settings string
        /// is a few bytes into LocalSettings, so per-keystroke writes cost nothing worth
        /// optimizing against losing the value.
        ///
        /// Takes effect on the next fetch - ProxySettings keeps the value cached in memory and
        /// updates that cache on Save, so nothing needs restarting.</summary>
        private void ProxyUrlBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_syncingFromStorage) return;
            ProxySettings.Save(((TextBox)sender).Text);
        }

        private TextBlock _tlsStatusText;

        private void BuiltInTlsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            ProxySettings.SaveBuiltInTls(((ToggleSwitch)sender).IsOn);
            RefreshTlsStatus();
        }

        private void BuiltInTlsRefreshButton_Click(object sender, RoutedEventArgs e) { RefreshTlsStatus(); }

        private void BuiltInTlsResetButton_Click(object sender, RoutedEventArgs e)
        {
            MapyCzWpClientRT.Platform.BuiltInTls.ResetStats();
            RefreshTlsStatus();
        }

        private void RefreshTlsStatus()
        {
            if (_tlsStatusText != null) _tlsStatusText.Text = MapyCzWpClientRT.Platform.BuiltInTls.StatusText;
        }

        private TextBlock _crashLogText;

        private void RefreshCrashLog()
        {
            if (_crashLogText == null) return;
            string log = MapyCzWpClientRT.Platform.CrashLog.ReadAll();
            _crashLogText.Text = log.Length == 0 ? Loc.S("Settings_NoErrors", "(žádné chyby)") : (log.Length > 3000 ? log.Substring(0, 3000) + "\n…" : log);
        }

        // ---- developer test of the background task (Diagnostika) ----

        private TextBlock _bgTaskText;
        private ToggleSwitch _bgHistoryToggle;
        private bool _bgHistoryShowAll;
        private const int HistoryShown = 60, HistoryShownAll = 1500;
        private string _bgStatusPart = "";

        /// <summary>Appends the newest runs from the history file (BgHistory) to the status text: 60 lines, or up to 1500 after "show whole history".</summary>
        private async Task RefreshBgHistoryAsync()
        {
            if (_bgTaskText == null) return;
            Tuple<int, System.Collections.Generic.List<string>> h = await BgHistory.ReadNewestAsync(_bgHistoryShowAll ? HistoryShownAll : HistoryShown);
            string nl2 = "\n";
            string head = "Historie spuštění: " + h.Item1 + " v souboru, zobrazeno " + h.Item2.Count + " (nejnovější nahoře)";
            string body = h.Item2.Count == 0 ? "(zatím žádné)" : string.Join(nl2, h.Item2);
            _bgTaskText.Text = _bgStatusPart + nl2 + nl2 + head + nl2 + body;
            // The history (with the error text of each run) also goes to the VS Output window, oldest first, so it can be copied from there.
            System.Diagnostics.Debug.WriteLine("[BGHIST] " + head);
            for (int i = h.Item2.Count - 1; i >= 0; i--) System.Diagnostics.Debug.WriteLine("[BGHIST] " + h.Item2[i]);
        }

        private void RefreshBgTaskStatus()
        {
            if (_bgTaskText == null) return;
            var v = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            Func<string, string> get = k => v.ContainsKey(k) && v[k] != null ? v[k].ToString() : "-";
            _bgTaskText.Text =
                "Registrováno: " + (SharingBackgroundTask.IsRegistered ? "ano" : "ne") + " (od " + get("BgTask.RegisteredUtc") + ")\n" +
                "Test (změna pásma): " + (IsTaskRegistered(SharingBackgroundTask.TestTaskName) ? "ano" : "ne") + "\n" +
                "Počet spuštění: " + get("BgTask.Runs") + " (poslední spouštěč: " + get("BgTask.LastTrigger") + ")\n" +
                "Verze úlohy: " + get("BgTask.Build") + " (očekávaná: 6: run history)\n" +
                "Poslední start (UTC): " + get("BgTask.LastStartUtc") + "\n" +
                "Trvání posledního běhu: " + get("BgTask.LastElapsedMs") + " ms\n" +
                "CPU čas běhu: " + get("BgTask.LastCpuRunMs") + " ms (celý proces: " + get("BgTask.LastCpuProcessMs") + " ms, kvóta 2000 ms / 15 min)\n" +
                "Chyba měření CPU: " + get("BgTask.CpuError") + "\n" +
                "Odeslání: " + get("BgTask.P.Upload") + "\n" +
                "GPS: " + get("BgTask.P.Gps") + "\n" +
                "Zrušeno systémem: " + get("BgTask.LastCancelled") + " " + get("BgTask.LastCancelReason") + "\n" +
                "Chyba: " + get("BgTask.LastError") + "\n\n" +
                "(historie běhů níže)";

            // Same text to the VS Output window (one line each, tagged), so it can be copied from the log instead of the phone.
            _bgStatusPart = _bgTaskText.Text;
            var ignoredHistory = RefreshBgHistoryAsync();
            foreach (string line in _bgTaskText.Text.Split('\n'))
                System.Diagnostics.Debug.WriteLine("[BGTASK] " + line);
        }

        private async void BgTaskRegisterButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool ok = await SharingBackgroundTask.RegisterAsync(30);
                var v = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
                if (ok)
                {
                    v["BgTask.RegisteredUtc"] = DateTimeOffset.UtcNow.ToString("o");
                    v["BgTask.Runs"] = 0;
                    v.Remove("BgTask.LastError");
                }
                else v["BgTask.LastError"] = "RequestAccessAsync: Denied";
            }
            catch (Exception ex)
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values["BgTask.LastError"] = ex.GetType().Name + ": " + ex.Message;
            }
            RefreshBgTaskStatus();
        }

        private void BgTaskUnregisterButton_Click(object sender, RoutedEventArgs e)
        {
            try { SharingBackgroundTask.Unregister(); }
            catch (Exception ex) { Windows.Storage.ApplicationData.Current.LocalSettings.Values["BgTask.LastError"] = ex.GetType().Name + ": " + ex.Message; }
            RefreshBgTaskStatus();
        }

        private void BgTaskRefreshButton_Click(object sender, RoutedEventArgs e) { RefreshBgTaskStatus(); }

        private static bool IsTaskRegistered(string name)
        {
            foreach (var kv in Windows.ApplicationModel.Background.BackgroundTaskRegistration.AllTasks)
                if (kv.Value.Name == name) return true;
            return false;
        }

        private async void BgTaskTestButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!await SharingBackgroundTask.RegisterTestTriggerAsync())
                    Windows.Storage.ApplicationData.Current.LocalSettings.Values["BgTask.LastError"] = "RequestAccessAsync: Denied";
            }
            catch (Exception ex)
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values["BgTask.LastError"] = ex.GetType().Name + ": " + ex.Message;
            }
            RefreshBgTaskStatus();
        }

        private void ClearCrashLogButton_Click(object sender, RoutedEventArgs e)
        {
            MapyCzWpClientRT.Platform.CrashLog.Clear();
            RefreshCrashLog();
        }

        private void CacheSizeOption_Checked(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            int m;
            if (int.TryParse((string)((RadioButton)sender).Tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out m))
                CacheSizeSettings.Save(m);
        }

        private async void TileScaleOption_Checked(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;

            double scale;
            if (!double.TryParse((string)((RadioButton)sender).Tag, NumberStyles.Float, CultureInfo.InvariantCulture, out scale))
                return;

            double previous = TileScaleSettings.Load();
            TileScaleSettings.Save(scale);
            if (Math.Abs(previous - scale) < 0.01) return;

            // Every cached tile file was rasterized at the OLD scale. DiskTileCache keys include
            // the scale, so those files can never be wrongly served at the new one - this is
            // housekeeping (they'd otherwise sit as dead weight until LRU eviction pushed them
            // out), which is why it lives here, on the actual user-driven scale change, rather
            // than in RendererModule where a startup false-positive used to wipe the cache on
            // every launch. See that class's scaleChanged branch for the full story.
            await Task.Run(() => DiskTileCache.ClearAll());
            await RefreshRenderedCacheStatsAsync();
        }

        /// <summary>DiskTileCache.GetStats/SourceTileDiskCache.GetStats both block on WinRT I/O
        /// (see either method's doc comment) - run off the UI thread and marshal only the
        /// resulting text back. Each cache gets its own stat line/Clear button (2026-09-10,
        /// explicit request) rather than one folded-together total, so either can be wiped
        /// independently of the other.</summary>
        private async Task RefreshRenderedCacheStatsAsync()
        {
            if (_renderedCacheStatsText == null) return;
            int count = 0;
            long bytes = 0;
            await Task.Run(() => DiskTileCache.GetStats(out count, out bytes));
            _renderedCacheStatsText.Text = FormatCacheStats(count, bytes);
        }

        private async Task RefreshSourceCacheStatsAsync()
        {
            if (_sourceCacheStatsText == null) return;
            int count = 0;
            long bytes = 0;
            await Task.Run(() => SourceTileDiskCache.GetStats(out count, out bytes));
            _sourceCacheStatsText.Text = FormatCacheStats(count, bytes);
        }

        private async void ClearRenderedCacheButton_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            button.IsEnabled = false;
            if (_renderedCacheStatsText != null) _renderedCacheStatsText.Text = Loc.S("Settings_Clearing", "Mažu…");
            await Task.Run(() => DiskTileCache.ClearAll());
            button.IsEnabled = true;
            await RefreshRenderedCacheStatsAsync();
        }

        private async void ClearSourceCacheButton_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            button.IsEnabled = false;
            if (_sourceCacheStatsText != null) _sourceCacheStatsText.Text = Loc.S("Settings_Clearing", "Mažu…");
            await Task.Run(() => SourceTileDiskCache.ClearAll());
            button.IsEnabled = true;
            await RefreshSourceCacheStatsAsync();
        }

        private void CoarseFirstToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            TileLoadingSettings.CoarseFirst = ((ToggleSwitch)sender).IsOn;
        }

        private void AbortFarToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            TileLoadingSettings.AbortFar = ((ToggleSwitch)sender).IsOn;
        }

        private void HillshadeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            HillshadeSettings.Save(((ToggleSwitch)sender).IsOn);
        }

        private void GpsSmoothingToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingFromStorage) return;
            GpsSmoothingSettings.Save(((ToggleSwitch)sender).IsOn);
        }
    }
}
