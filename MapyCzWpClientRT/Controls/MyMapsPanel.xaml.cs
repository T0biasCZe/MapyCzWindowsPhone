using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Geolocation;
using Windows.UI;
using Windows.UI.Popups;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Modules.Sharing;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Controls
{
    /// <summary>
    /// "Moje Mapy" overlay: account tiles, location sharing (who shares with me / what I share), invitation from the clipboard, share dialog and the small
    /// card for a tapped marker. Data comes from SharingModule over the bus (SharingListChanged); actions call SharePositionApi directly and then ask the
    /// module to reload. See br4-research/PHONE-ACCOUNT-SHARING-PLAN.md.
    /// </summary>
    public sealed partial class MyMapsPanel : UserControl
    {
        private static readonly Regex InviteLink = new Regex("share-position=([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})", RegexOptions.IgnoreCase);

        private static readonly Brush White = new SolidColorBrush(Colors.White);
        private static readonly Brush Dim = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
        private static readonly Brush Accent = new SolidColorBrush(Color.FromArgb(255, 0x7C, 0xD1, 0x4F));
        private static readonly Brush Warn = new SolidColorBrush(Color.FromArgb(255, 255, 107, 74));
        private static readonly Brush PressWash = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255));
        private static readonly Brush Clear = new SolidColorBrush(Colors.Transparent);

        private IModuleBus _bus;
        private Action<Type> _navigate;
        private List<ShareSubscription> _items = new List<ShareSubscription>();
        private List<MySharing> _myShares = new List<MySharing>();
        private bool _loading, _myLoaded, _myLoading;
        private string _error, _myError;
        private int _level;                 // 0 = tiles, 1 = location sharing
        private bool _hasGps;
        private double _gpsLat, _gpsLon, _gpsAcc;
        private string _clipInvitation, _clipMessage;   // the id found in the pasted link
        private ShareSubscription _cardFor;
        private bool _busy;

        public MyMapsPanel()
        {
            InitializeComponent();
            SheetRoot.SizeChanged += (s, e) => PublishHeight();
            CardRoot.SizeChanged += (s, e) => PublishHeight();
        }

        public bool IsOpen { get { return SheetRoot.Visibility == Visibility.Visible; } }

        public void Initialize(IModuleBus bus, Action<Type> navigate)
        {
            _bus = bus;
            _navigate = navigate;
            bus.Subscribe<GpsFixChanged>(m => { _hasGps = m.HasFix; _gpsLat = m.Latitude; _gpsLon = m.Longitude; _gpsAcc = m.AccuracyMeters; });
            bus.Subscribe<SharingListChanged>(m =>
            {
                _items = m.Items; _loading = m.Loading; _error = m.Error;
                if (IsOpen) Render();
                if (CardRoot.Visibility == Visibility.Visible && _cardFor != null) ShowCard(_cardFor.SubscriptionId);
            });
            bus.Subscribe<SharingStateChanged>(_ => { if (IsOpen) { _myLoaded = false; Render(); } });
            bus.Subscribe<SharingMarkerTapped>(m => ShowCard(m.SubscriptionId));
        }

        // ----- open / close / back -----

        public void Open()
        {
            CardRoot.Visibility = Visibility.Collapsed;
            SheetRoot.Visibility = Visibility.Visible;
            _dash = null;
            SetLevel(0);
            _bus.Publish(new SharingPanelOpenChanged { Open = true });
        }

        public void Close()
        {
            SheetRoot.Visibility = Visibility.Collapsed;
            CardRoot.Visibility = Visibility.Collapsed;
            _bus.Publish(new SharingPanelOpenChanged { Open = false });
            PublishHeight();
        }

        public bool TryHandleBackPress()
        {
            if (CardRoot.Visibility == Visibility.Visible) { CardRoot.Visibility = Visibility.Collapsed; PublishHeight(); return true; }
            if (!IsOpen) return false;
            if (_level > 0) SetLevel(0); else Close();
            return true;
        }

        private void PublishHeight()
        {
            double h = 0;
            if (SheetRoot.Visibility == Visibility.Visible) h = SheetRoot.ActualHeight;
            else if (CardRoot.Visibility == Visibility.Visible) h = CardRoot.ActualHeight;
            _bus?.Publish(new BottomPanelHeightChanged { Height = h });
        }

        private void BackButton_Tapped(object sender, TappedRoutedEventArgs e) { e.Handled = true; TryHandleBackPress(); }
        private void CloseButton_Tapped(object sender, TappedRoutedEventArgs e) { e.Handled = true; Close(); }

        private void SetLevel(int level)
        {
            _level = level;
            BackButton.Visibility = level > 0 ? Visibility.Visible : Visibility.Collapsed;
            TitleText.Text = level == 0 ? Loc.S("MyMaps_Title", "Moje Mapy") : Loc.S("MyMaps_Sharing", "Sdílení polohy");
            Render();
            if (level == 1)
            {
                var ignored = LoadMySharesAsync();
                _bus.Publish(new SharingRefreshRequested());
            }
        }

        private void Render()
        {
            MenuLevel.Visibility = _level == 0 ? Visibility.Visible : Visibility.Collapsed;
            SharingLevel.Visibility = _level == 1 ? Visibility.Visible : Visibility.Collapsed;
            if (_level == 0) BuildMenu(); else BuildSharing();
        }

        // ----- level 0 -----

        private void BuildMenu()
        {
            MenuLevel.Children.Clear();
            bool signedIn = SharingService.SignedIn;

            // account
            MenuLevel.Children.Add(TileRow(
                AvatarCircle(signedIn ? SharingService.AccountName : "?", 0, 44, null, false),
                signedIn ? SharingService.AccountName : Loc.S("MyMaps_NotSignedIn", "Nepřihlášen"),
                signedIn ? Loc.S("MyMaps_AccountHint", "Účet Seznam (odhlášení v Nastavení)") : Loc.S("MyMaps_SignInHint", "Přihlaste se v Nastavení > Účet"),
                delegate { Close(); if (_navigate != null) _navigate(typeof(MapyCzWpClientRT.Pages.SettingsPage)); }));

            int sharedWithMe = 0;
            foreach (ShareSubscription s in _items) if (!s.IsDevice) sharedWithMe++;
            string sub = !signedIn ? Loc.S("MyMaps_NeedAccount", "vyžaduje přihlášení")
                       : sharedWithMe == 0 ? Loc.S("MyMaps_NobodySharing", "s vámi zatím nikdo nesdílí")
                       : sharedWithMe + " " + Loc.S("MyMaps_SharingWithMe", "sdílí s vámi");
            MenuLevel.Children.Add(TileRow(GlyphDisc(""), Loc.S("MyMaps_Sharing", "Sdílení polohy"), sub, delegate { SetLevel(1); }));

            MenuLevel.Children.Add(TileRow(GlyphDisc(""), Loc.S("MyMaps_Backpack", "Baťůžek (uložená místa)"), null,
                delegate { Close(); if (_navigate != null) _navigate(typeof(MapyCzWpClientRT.Pages.BackpackPage)); }));

            string ratingsSub = !signedIn ? Loc.S("MyMaps_NeedAccount", "vyžaduje přihlášení")
                : _dash == null ? null
                : _dash.ReviewsAll + " " + Loc.S("MyMaps_RatingsCount", "hodnocení") + " · " + _dash.PhotoCount + " " + Loc.S("MyMaps_PhotosCount", "fotek");
            MenuLevel.Children.Add(TileRow(GlyphDisc(""), Loc.S("MyMaps_Ratings", "Hodnocení a fotografie"), ratingsSub,
                delegate { Close(); if (_navigate != null) _navigate(typeof(MapyCzWpClientRT.Pages.MyContributionsPage)); }));
            if (signedIn && _dash == null) { var ignoredDash = LoadDashAsync(); }
        }

        private MapyCzWpClientRT.Reviews.MyDashboard _dash;
        private bool _dashLoading;

        /// <summary>Counters for the "Hodnocení a fotografie" tile (one small call; the tile shows no subtitle until it arrives).</summary>
        private async Task LoadDashAsync()
        {
            if (_dashLoading) return;
            _dashLoading = true;
            try { _dash = await MapyCzWpClientRT.Reviews.ReviewsApi.GetDashboardAsync(); }
            catch (Exception) { }
            finally { _dashLoading = false; }
            if (_dash != null && IsOpen && _level == 0) Render();
        }

        // ----- level 1 -----

        private void BuildSharing()
        {
            StackPanel p = SharingLevel;
            p.Children.Clear();

            if (!SharingService.SignedIn)
            {
                p.Children.Add(Note(Loc.S("MyMaps_SignInFirst", "Přihlaste se účtem Seznam v Nastavení > Účet, pak tu uvidíte lidi, kteří s vámi sdílí polohu, a můžete sdílet tu svou.")));
                return;
            }

            if (SharingSettings.Enabled)
            {
                var pause = new ToggleSwitch
                {
                    Header = Loc.S("MyMaps_UploadSwitch", "Odesílat mou polohu"), OnContent = Loc.S("MyMaps_UploadOn", "zapnuto"), OffContent = Loc.S("MyMaps_UploadOff", "pozastaveno (sdílení zůstává)"),
                    Foreground = White, IsOn = !SharingSettings.Paused, Margin = new Thickness(16, 4, 16, 0),
                };
                pause.Toggled += (s, e) => { SharingSettings.Paused = !pause.IsOn; };
                p.Children.Add(pause);
            }

            p.Children.Add(InviteBox());

            // --- shared with me ---
            p.Children.Add(SectionHeader(Loc.S("MyMaps_SharedWithMe", "SDÍLÍ SE MNOU")));
            int n = 0;
            foreach (ShareSubscription s in _items)
            {
                if (s.IsDevice) continue;
                n++;
                p.Children.Add(PersonRow(s));
            }
            if (n == 0) p.Children.Add(Note(_loading ? Loc.S("MyMaps_Loading", "Načítám…") : _error != null ? Loc.S("MyMaps_LoadFailed", "Nepodařilo se načíst") + " (" + _error + ")" : Loc.S("MyMaps_NobodySharingLong", "Zatím s vámi nikdo nesdílí polohu. Požádejte kamaráda o odkaz na sdílení a vložte ho do pole nahoře.")));

            // --- what I share ---
            p.Children.Add(SectionHeader(Loc.S("MyMaps_IShare", "SDÍLÍM")));
            foreach (ShareSubscription s in _items) if (s.IsDevice) p.Children.Add(PersonRow(s));
            foreach (MySharing m in _myShares) p.Children.Add(MySharingRow(m));
            if (_myError != null) p.Children.Add(Note(Loc.S("MyMaps_LoadFailed", "Nepodařilo se načíst") + " (" + _myError + ")"));

            var share = new Button
            {
                Content = Loc.S("MyMaps_ShareButton", "Sdílet polohu…"), Foreground = White, BorderBrush = White,
                Margin = new Thickness(16, 12, 16, 0), HorizontalAlignment = HorizontalAlignment.Left,
            };
            share.Click += async (s, e) => await ShowShareDialogAsync();
            p.Children.Add(share);
        }

        private UIElement SectionHeader(string text)
        {
            return new TextBlock { Text = text, Foreground = Accent, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 16, 16, 4) };
        }

        private UIElement Note(string text)
        {
            return new TextBlock { Text = text, Foreground = Dim, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 6, 16, 6) };
        }

        private Grid PersonRow(ShareSubscription s)
        {
            string line2 = SubtitleOf(s);
            Grid row = TileRow(AvatarFor(s, 44), s.Title, line2, delegate
            {
                _bus.Publish(new SharingFocusRequested { SubscriptionId = s.SubscriptionId });
                Close();
            });
            if (!s.IsLive && s.HasPosition) row.Opacity = 0.65;

            var more = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 20, Foreground = White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var hit = new Grid { Width = 48, Background = Clear };
            hit.Children.Add(more);
            Grid.SetColumn(hit, 2);
            hit.Tapped += (a, b) =>
            {
                b.Handled = true;
                var menu = new MenuFlyout();
                var show = new MenuFlyoutItem { Text = s.ShowOnMap ? Loc.S("MyMaps_HideOnMap", "Nezobrazovat trvale na mapě") : Loc.S("MyMaps_ShowOnMap", "Zobrazit trvale na mapě") };
                show.Click += async (x, y) => { await SharePositionApi.SetShowOnMapAsync(s.SubscriptionId, !s.ShowOnMap); _bus.Publish(new SharingRefreshRequested()); };
                menu.Items.Add(show);
                if (!s.IsDevice)
                {
                    var stop = new MenuFlyoutItem { Text = Loc.S("MyMaps_Unfollow", "Přestat sledovat") };
                    stop.Click += async (x, y) =>
                    {
                        ApiResponse r = await SharePositionApi.DeleteSubscriptionAsync(s.SubscriptionId);
                        if (!r.Ok) await new MessageDialog(r.Short, Loc.S("MyMaps_Unfollow", "Přestat sledovat")).ShowAsync();
                        _bus.Publish(new SharingRefreshRequested());
                    };
                    menu.Items.Add(stop);
                }
                menu.ShowAt(hit);
            };
            row.Children.Add(hit);
            return row;
        }

        private Grid MySharingRow(MySharing m)
        {
            string title = m.SharingType == "navigation" ? Loc.S("MyMaps_NavShare", "Sdílení navigace (odkaz)") : Loc.S("MyMaps_LinkShare", "Sdílení s lidmi (odkaz)");
            string until = m.NeverExpires ? Loc.S("MyMaps_Unlimited", "bez omezení") : Loc.S("MyMaps_Until", "platí do") + " " + m.Expires.Value.LocalDateTime.ToString("d. M. HH:mm");
            Grid row = TileRow(GlyphDisc(""), title, until, delegate { var ignored = ShareLinkAsync(m.Url); });

            var more = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 20, Foreground = White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var hit = new Grid { Width = 48, Background = Clear };
            hit.Children.Add(more);
            Grid.SetColumn(hit, 2);
            hit.Tapped += (a, b) =>
            {
                b.Handled = true;
                var menu = new MenuFlyout();
                var send = new MenuFlyoutItem { Text = Loc.S("MyMaps_SendAgain", "Poslat odkaz znovu") };
                send.Click += async (x, y) => await ShareLinkAsync(m.Url);
                var stop = new MenuFlyoutItem { Text = Loc.S("MyMaps_StopSharing", "Zastavit sdílení") };
                stop.Click += async (x, y) =>
                {
                    ApiResponse r = await SharePositionApi.StopSharingAsync(m.SharingId);
                    if (!r.Ok) { await new MessageDialog(r.Short, Loc.S("MyMaps_StopSharing", "Zastavit sdílení")).ShowAsync(); return; }
                    var ids = SharingSettings.ExtraSharingIds; ids.Remove(m.SharingId); SharingSettings.ExtraSharingIds = ids;
                    await LoadMySharesAsync();
                };
                menu.Items.Add(send);
                menu.Items.Add(stop);
                menu.ShowAt(hit);
            };
            row.Children.Add(hit);
            return row;
        }

        /// <summary>"Praha..." (place name) is not available yet; age and battery only.</summary>
        private static string SubtitleOf(ShareSubscription s)
        {
            var parts = new List<string>();
            if (s.IsDevice) parts.Add(Loc.S("MyMaps_ThisAccountDevice", "moje zařízení"));
            if (s.PositionTime.HasValue) parts.Add(Loc.S("MyMaps_Updated", "aktualizováno") + " " + SharingService.AgoText(s.PositionTime.Value));
            else parts.Add(Loc.S("MyMaps_NoPosition", "zatím bez polohy"));
            if (s.Battery >= 0) parts.Add(s.Battery + " %");
            if (s.HasPosition && !s.IsLive) parts.Add(Loc.S("MyMaps_Inactive", "neaktivní"));
            return string.Join(" · ", parts);
        }

        // ----- my sharings, share dialog -----

        private async Task LoadMySharesAsync()
        {
            if (_myLoading || !SharingService.SignedIn) return;
            _myLoading = true;
            try
            {
                ApiResponse r = await SharePositionApi.GetInvitationsAsync();
                if (r.Ok)
                {
                    var all = SharingParser.ParseInvitations(r.Json);
                    _myShares = all.FindAll(m => m.Status == "active" && m.SharingType != "device");
                    _myError = null;
                    _myLoaded = true;
                    // uploads also feed the sharings this phone created
                    var mine = new List<string>();
                    foreach (MySharing m in _myShares) if (m.OwnDevice && !string.IsNullOrEmpty(m.SharingId)) mine.Add(m.SharingId);
                    SharingSettings.ExtraSharingIds = mine;
                }
                else _myError = r.Short;
            }
            catch (Exception ex) { _myError = ex.GetType().Name; }
            finally { _myLoading = false; }
            if (IsOpen && _level == 1) Render();
        }

        private async Task ShowShareDialogAsync()
        {
            var r1 = new RadioButton { Content = Loc.S("MyMaps_Dur1", "1 hodina"), GroupName = "dur", Tag = 1 };
            var r2 = new RadioButton { Content = Loc.S("MyMaps_Dur2", "2 hodiny"), GroupName = "dur", Tag = 2 };
            var r8 = new RadioButton { Content = Loc.S("MyMaps_Dur8", "8 hodin"), GroupName = "dur", Tag = 8, IsChecked = true };
            var rInf = new RadioButton { Content = Loc.S("MyMaps_DurInf", "bez omezení"), GroupName = "dur", Tag = 0 };
            var mutual = new CheckBox { Content = Loc.S("MyMaps_Mutual", "Požádat i o sdílení polohy druhé strany") };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = Loc.S("MyMaps_ShareText", "Vytvoří se odkaz, který pošlete přes Zprávy, Messenger nebo e-mail. Kdo ho otevře v Mapy.com s účtem Seznam, uvidí vaši polohu."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), FontSize = 14 });
            panel.Children.Add(new TextBlock { Text = Loc.S("MyMaps_Duration", "Jak dlouho sdílet"), FontSize = 14, Opacity = 0.7 });
            panel.Children.Add(r1); panel.Children.Add(r2); panel.Children.Add(r8); panel.Children.Add(rInf);
            panel.Children.Add(mutual);
            if (!SharingSettings.Enabled)
                panel.Children.Add(new TextBlock { Text = Loc.S("MyMaps_WillEnable", "Tím se zapne i odesílání polohy tohoto telefonu (Nastavení > Účet)."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), FontSize = 13, Opacity = 0.7 });

            var dialog = new ContentDialog
            {
                Title = Loc.S("MyMaps_ShareTitle", "Sdílet polohu"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 360 },
                PrimaryButtonText = Loc.S("MyMaps_CreateLink", "Vytvořit odkaz"),
                SecondaryButtonText = Loc.S("Common_Cancel", "Zrušit"),
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            int hours = r1.IsChecked == true ? 1 : r2.IsChecked == true ? 2 : r8.IsChecked == true ? 8 : 0;
            await CreateAndShareAsync(hours == 0 ? (int?)null : hours, mutual.IsChecked == true);
        }

        private async Task CreateAndShareAsync(int? hours, bool mutual)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                if (!SharingSettings.Enabled)
                {
                    string denied = await SharingService.EnableAsync();
                    if (denied != null && denied != "not-signed-in")
                        System.Diagnostics.Debug.WriteLine("[SHARE] background registration: " + denied);
                }

                double lat = _gpsLat, lon = _gpsLon, acc = _gpsAcc > 0 ? _gpsAcc : 50;
                if (!_hasGps)
                {
                    try
                    {
                        Geoposition g = await new Geolocator { DesiredAccuracyInMeters = 100 }.GetGeopositionAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15));
                        lat = g.Coordinate.Point.Position.Latitude; lon = g.Coordinate.Point.Position.Longitude; acc = g.Coordinate.Accuracy;
                    }
                    catch (Exception)
                    {
                        await new MessageDialog(Loc.S("MyMaps_NoGps", "Nepodařilo se zjistit polohu. Zapněte GPS a zkuste to znovu."), Loc.S("MyMaps_ShareTitle", "Sdílet polohu")).ShowAsync();
                        return;
                    }
                }

                ApiResponse r = await SharePositionApi.CreateSharingAsync("generic", hours, mutual, lat, lon, acc, DateTimeOffset.Now);
                if (!r.Ok || r.Json == null || !r.Json.ContainsKey("url"))
                {
                    await new MessageDialog(Loc.S("MyMaps_CreateFailed", "Odkaz se nepodařilo vytvořit") + ": " + r.Short + "\n" + (r.Body ?? ""), Loc.S("MyMaps_ShareTitle", "Sdílet polohu")).ShowAsync();
                    return;
                }
                string url = r.Json.GetNamedString("url");
                if (r.Json.ContainsKey("sharingId"))
                {
                    var ids = SharingSettings.ExtraSharingIds;
                    ids.Add(r.Json.GetNamedString("sharingId"));
                    SharingSettings.ExtraSharingIds = ids;
                }
                _bus.Publish(new SharingStateChanged());
                var reload = LoadMySharesAsync();
                await ShareLinkAsync(url);
            }
            finally { _busy = false; }
        }

        /// <summary>The Windows Phone share dialog with the invitation link.</summary>
        private Task ShareLinkAsync(string url)
        {
            try
            {
                DataTransferManager dtm = DataTransferManager.GetForCurrentView();
                Windows.Foundation.TypedEventHandler<DataTransferManager, DataRequestedEventArgs> handler = null;
                handler = (s, a) =>
                {
                    dtm.DataRequested -= handler;
                    a.Request.Data.Properties.Title = Loc.S("MyMaps_ShareSubject", "Moje poloha na Mapy.com");
                    a.Request.Data.SetText(Loc.S("MyMaps_ShareMessage", "Sleduj, kde jsem, na Mapy.com:") + " " + url);
                };
                dtm.DataRequested += handler;
                DataTransferManager.ShowShareUI();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[SHARE] share UI failed: " + ex.Message);
            }
            return Task.FromResult(0);
        }

        // ----- invitation: pasted link -----
        // Windows Phone 8.1 apps have no clipboard API (Windows.ApplicationModel.DataTransfer.Clipboard is Windows 10), so the link is pasted by the user
        // into a text box (long-press > paste); the box recognises the share-position=<guid> link by itself.

        private StackPanel _inviteStack;
        private TextBox _inviteBox;
        private Button _inviteAccept;
        private TextBlock _inviteNote;

        private UIElement InviteBox()
        {
            if (_inviteStack == null)
            {
                _inviteBox = new TextBox { PlaceholderText = Loc.S("MyMaps_PastePlaceholder", "Vložte odkaz z pozvánky ke sdílení"), InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Url } } } };
                _inviteBox.TextChanged += (s, e) => UpdateInvite();
                _inviteAccept = new Button { Content = Loc.S("MyMaps_Accept", "Přijmout pozvánku"), Foreground = White, BorderBrush = White, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
                _inviteAccept.Click += async (s, e) => await AcceptInvitationAsync();
                _inviteNote = new TextBlock { Foreground = Dim, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
                _inviteStack = new StackPanel { Margin = new Thickness(16, 12, 16, 0) };
                _inviteStack.Children.Add(new TextBlock { Text = Loc.S("MyMaps_HaveInvite", "Máte pozvánku od kamaráda?"), Foreground = White, FontSize = 16 });
                _inviteStack.Children.Add(_inviteBox);
                _inviteStack.Children.Add(_inviteAccept);
                _inviteStack.Children.Add(_inviteNote);
            }
            return _inviteStack;
        }

        private void UpdateInvite()
        {
            Match m = InviteLink.Match(_inviteBox.Text ?? "");
            _clipInvitation = m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
            _inviteAccept.Visibility = _clipInvitation != null ? Visibility.Visible : Visibility.Collapsed;
            if (_clipInvitation != null) { _clipMessage = null; _inviteNote.Visibility = Visibility.Collapsed; }
        }

        private void ShowInviteNote(string text)
        {
            _inviteNote.Text = text;
            _inviteNote.Visibility = Visibility.Visible;
        }

        private async Task AcceptInvitationAsync()
        {
            string id = _clipInvitation;
            if (id == null) return;
            _inviteAccept.IsEnabled = false;
            ApiResponse r = await SharePositionApi.AcceptInvitationAsync(id);
            _inviteAccept.IsEnabled = true;
            if (r.Ok)
            {
                _inviteBox.Text = "";
                ShowInviteNote(Loc.S("MyMaps_Accepted", "Pozvánka přijata, polohu uvidíte, jakmile ji druhá strana pošle."));
                _bus.Publish(new SharingRefreshRequested());
            }
            else
            {
                string detail = r.Body ?? "";
                ShowInviteNote(Loc.S("MyMaps_AcceptFailed", "Pozvánku se nepodařilo přijmout") + " (" + r.Short + ")" +
                               (detail.Length > 0 && detail.Length < 160 ? "\n" + detail : ""));
            }
        }

        // ----- marker card -----

        private void ShowCard(string subscriptionId)
        {
            ShareSubscription s = _items.Find(x => x.SubscriptionId == subscriptionId);
            if (s == null) return;
            _cardFor = s;
            SheetRoot.Visibility = Visibility.Collapsed;
            CardRoot.Visibility = Visibility.Visible;
            CardContent.Children.Clear();

            var head = TileRow(AvatarFor(s, 44), s.Title, SubtitleOf(s), null);
            head.MinHeight = 0;
            CardContent.Children.Add(head);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var close = new Button { Content = Loc.S("Common_Close", "Zavřít"), Foreground = White, BorderBrush = White };
            close.Click += (a, b) => { CardRoot.Visibility = Visibility.Collapsed; _cardFor = null; PublishHeight(); };
            var list = new Button { Content = Loc.S("MyMaps_Open", "Moje Mapy"), Foreground = White, BorderBrush = White, Margin = new Thickness(8, 0, 0, 0) };
            list.Click += (a, b) => { CardRoot.Visibility = Visibility.Collapsed; _cardFor = null; Open(); SetLevel(1); };
            buttons.Children.Add(close);
            buttons.Children.Add(list);
            CardContent.Children.Add(buttons);
            PublishHeight();
        }

        // ----- row / avatar building blocks -----

        private Grid TileRow(UIElement icon, string title, string subtitle, Action tap)
        {
            var row = new Grid { MinHeight = 64, Background = Clear };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var iconBox = new Grid { Width = 64 };
            iconBox.Children.Add(icon);
            ((FrameworkElement)icon).HorizontalAlignment = HorizontalAlignment.Center;
            ((FrameworkElement)icon).VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(iconBox);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6) };
            texts.Children.Add(new TextBlock { Text = title, Foreground = White, FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrEmpty(subtitle))
                texts.Children.Add(new TextBlock { Text = subtitle, Foreground = Dim, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);

            if (tap != null)
            {
                row.Tapped += (s, e) => { e.Handled = true; tap(); };
                row.PointerPressed += (s, e) => row.Background = PressWash;
                row.PointerReleased += (s, e) => row.Background = Clear;
                row.PointerExited += (s, e) => row.Background = Clear;
                row.PointerCanceled += (s, e) => row.Background = Clear;
                row.PointerCaptureLost += (s, e) => row.Background = Clear;
            }
            return row;
        }

        private static UIElement GlyphDisc(string glyph)
        {
            var g = new Grid { Width = 44, Height = 44 };
            g.Children.Add(new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x3A)) });
            g.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 22, Foreground = White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            return g;
        }

        private UIElement AvatarFor(ShareSubscription s, double size)
        {
            return AvatarCircle(s.Title, s.ColorIndex, size, s.IsDevice ? null : s.AvatarUrl, s.IsDevice);
        }

        private static readonly Color[] ColorSlots =
        {
            Color.FromArgb(255, 0xE4, 0x57, 0x2E), Color.FromArgb(255, 0x17, 0xA8, 0xA5), Color.FromArgb(255, 0xF0, 0xA3, 0x0A),
            Color.FromArgb(255, 0x5F, 0xA0, 0x2F), Color.FromArgb(255, 0x7E, 0x57, 0xC2), Color.FromArgb(255, 0x3D, 0x84, 0xE6),
        };

        /// <summary>A coloured disc with the initials (or a phone drawing for a device). A real photo, when the server gives one the phone can show
        /// (PNG/JPEG; the default SVG avatars cannot be shown, they fail to load and the initials stay), is laid over the disc.</summary>
        private static UIElement AvatarCircle(string name, int colorIndex, double size, string avatarUrl, bool phone)
        {
            var g = new Grid { Width = size, Height = size };
            g.Children.Add(new Ellipse { Fill = new SolidColorBrush(ColorSlots[Math.Abs(colorIndex) % ColorSlots.Length]) });
            if (phone)
            {
                g.Children.Add(new Border
                {
                    Width = size * 0.34, Height = size * 0.58, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(2.5), BorderBrush = White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                string t = (name ?? "?").Trim();
                string[] parts = t.Split(new[] { ' ', '.', '_', '-', '@' }, StringSplitOptions.RemoveEmptyEntries);
                string initials = parts.Length >= 2 ? parts[0].Substring(0, 1) + parts[1].Substring(0, 1) : (t.Length > 0 ? t.Substring(0, Math.Min(2, t.Length)) : "?");
                g.Children.Add(new TextBlock { Text = initials.ToUpperInvariant(), Foreground = White, FontSize = size * 0.4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            if (!string.IsNullOrEmpty(avatarUrl))
            {
                Uri uri;
                if (Uri.TryCreate(avatarUrl, UriKind.Absolute, out uri))
                {
                    var photo = new Ellipse();
                    var bitmap = new BitmapImage();
                    bitmap.ImageOpened += (s, e) => photo.Fill = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
                    bitmap.ImageFailed += (s, e) => { };
                    bitmap.UriSource = uri;
                    g.Children.Add(photo);
                }
            }
            return g;
        }
    }
}
