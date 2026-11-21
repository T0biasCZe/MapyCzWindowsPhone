using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Popups;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Reviews;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>
    /// "Moje hodnocení" (paged 20 at a time, All / Rejected filter; edit, delete, open the place) and "Moje fotky" (photos uploaded on their own, 60 at a time,
    /// delete through FRPC media.del). Photos of a review are shown inside the review, the author gallery does not list them.
    /// </summary>
    public sealed partial class MyContributionsPage : Page
    {
        private const int ReviewPage = 20, PhotoPage = 60;

        private static readonly SolidColorBrush Dark = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20));
        private static readonly SolidColorBrush Gray = new SolidColorBrush(Colors.Gray);
        private static readonly SolidColorBrush Gold = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xB4, 0x00));
        private static readonly SolidColorBrush Green = new SolidColorBrush(Color.FromArgb(255, 0x4D, 0xA6, 0x21));
        private static readonly SolidColorBrush Red = new SolidColorBrush(Color.FromArgb(255, 0xC6, 0x28, 0x28));
        private static readonly SolidColorBrush Hair = new SolidColorBrush(Color.FromArgb(255, 0xDD, 0xDD, 0xDD));

        private int _tab;                       // 0 = reviews, 1 = photos
        private bool _rejectedOnly;
        private MyDashboard _dash;
        private bool _busy;
        private int _generation;                // drops answers of a superseded load

        private readonly List<ReviewItem> _reviews = new List<ReviewItem>();
        private int _reviewTotal;
        private readonly List<MyPhoto> _photos = new List<MyPhoto>();
        private bool _photosMore;
        private string _error;

        private TextBlock _tabReviews, _tabPhotos;

        public MyContributionsPage()
        {
            InitializeComponent();
            HeaderText.Text = Loc.S("MyMaps_Ratings", "Hodnocení a fotografie");
            BuildTabs();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            if (!Core.SharingService.SignedIn)
            {
                ListPanel.Children.Add(Note(Loc.S("Review_SignIn", "Pro psaní hodnocení se přihlaste účtem Seznam v Nastavení > Účet.")));
                return;
            }
            await Reload();
        }

        // ---------- tabs ----------

        private void BuildTabs()
        {
            TabBar.ColumnDefinitions.Add(new ColumnDefinition());
            TabBar.ColumnDefinitions.Add(new ColumnDefinition());
            _tabReviews = TabLabel(Loc.S("Contrib_Reviews", "Hodnocení"), 0);
            _tabPhotos = TabLabel(Loc.S("Contrib_Photos", "Fotky"), 1);
            RenderTabs();
        }

        private TextBlock TabLabel(string text, int index)
        {
            var host = new Grid { Height = 44, Background = new SolidColorBrush(Colors.Transparent) };
            var t = new TextBlock { Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            host.Children.Add(t);
            host.Tapped += async (s, e) => { if (_tab != index && !_busy) { _tab = index; RenderTabs(); await Reload(); } };
            Grid.SetColumn(host, index);
            TabBar.Children.Add(host);
            return t;
        }

        private void RenderTabs()
        {
            _tabReviews.Foreground = _tab == 0 ? Green : Gray;
            _tabPhotos.Foreground = _tab == 1 ? Green : Gray;
        }

        // ---------- loading ----------

        private async Task Reload()
        {
            _reviews.Clear(); _photos.Clear(); _photosMore = false; _error = null;
            int gen = ++_generation;
            _busy = true;
            Render(true);

            if (_dash == null) _dash = await ReviewsApi.GetDashboardAsync();
            if (gen != _generation) return;
            if (_tab == 0) await LoadMoreReviews(gen); else await LoadMorePhotos(gen);
            if (gen != _generation) return;
            _busy = false;
            Render(false);
        }

        private async Task LoadMoreReviews(int gen)
        {
            MyReviewsPage p = await ReviewsApi.ListMyReviewsAsync(_reviews.Count, ReviewPage, _rejectedOnly);
            if (gen != _generation) return;
            if (p == null) { _error = Loc.S("Contrib_LoadFailed", "Nepodařilo se načíst."); return; }
            _reviewTotal = _rejectedOnly ? p.TotalRejected : p.TotalAll;
            _reviews.AddRange(p.Items);
            if (_dash != null) { _dash.ReviewsAll = p.TotalAll; _dash.ReviewsRejected = p.TotalRejected; }
        }

        private async Task LoadMorePhotos(int gen)
        {
            List<MyPhoto> l = await ReviewsApi.ListMyPhotosAsync(_photos.Count, PhotoPage);
            if (gen != _generation) return;
            if (l == null) { _error = Loc.S("Contrib_LoadFailed", "Nepodařilo se načíst."); return; }
            _photos.AddRange(l);
            _photosMore = l.Count >= PhotoPage;
        }

        private async void MoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _busy = true;
            int gen = _generation;
            if (_tab == 0) await LoadMoreReviews(gen); else await LoadMorePhotos(gen);
            _busy = false;
            Render(false);
        }

        // ---------- rendering ----------

        private TextBlock Note(string text)
        {
            return new TextBlock { Text = text, Foreground = Gray, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 8) };
        }

        private void Render(bool loading)
        {
            ListPanel.Children.Clear();
            if (loading) { ListPanel.Children.Add(Note(Loc.S("Common_Loading", "Načítám…"))); return; }
            if (_error != null) ListPanel.Children.Add(Note(_error));
            if (_tab == 0) RenderReviews(); else RenderPhotos();
        }

        private void RenderReviews()
        {
            // All / Rejected filter with counters (rejected ones can be edited and sent again)
            var filter = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
            filter.Children.Add(FilterChip(Loc.S("Contrib_All", "Všechna") + (_dash != null ? " (" + _dash.ReviewsAll + ")" : ""), !_rejectedOnly, false));
            filter.Children.Add(FilterChip(Loc.S("Contrib_RejectedOnly", "Zamítnutá") + (_dash != null ? " (" + _dash.ReviewsRejected + ")" : ""), _rejectedOnly, true));
            ListPanel.Children.Add(filter);

            if (_reviews.Count == 0 && _error == null)
            {
                ListPanel.Children.Add(Note(_rejectedOnly ? Loc.S("Contrib_NoRejected", "Žádná zamítnutá hodnocení.") : Loc.S("Contrib_NoReviews", "Zatím jste nic neohodnotili. Hodnocení napíšete na stránce místa tlačítkem Ohodnotit.")));
                return;
            }
            foreach (ReviewItem r in _reviews) ListPanel.Children.Add(ReviewRow(r));
            if (_reviews.Count < _reviewTotal) ListPanel.Children.Add(MoreButton());
        }

        private UIElement FilterChip(string text, bool on, bool rejected)
        {
            var b = new Border { Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), Background = on ? Green : new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xEE)) };
            b.Child = new TextBlock { Text = text, FontSize = 14, Foreground = on ? new SolidColorBrush(Colors.White) : Dark };
            b.Tapped += async (s, e) => { if (_rejectedOnly != rejected && !_busy) { _rejectedOnly = rejected; await Reload(); } };
            return b;
        }

        private UIElement MoreButton()
        {
            var b = new Button { Content = Loc.S("Contrib_More", "Načíst další"), Foreground = Dark, BorderBrush = Dark, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
            b.Click += MoreButton_Click;
            return b;
        }

        private static string StateText(ReviewItem r, out Brush color)
        {
            color = Gray;
            switch (r.State)
            {
                case "waiting": case "new": case "manual": return Loc.S("Review_StateWaitingShort", "čeká na schválení");
                case "rejected": color = Red; return Loc.S("Review_StateRejected", "Zamítnuto moderací") + (string.IsNullOrEmpty(r.RejectReason) ? "" : ": " + r.RejectReason);
                case "hidden": return Loc.S("Review_StateHidden", "skryto");
                default: return null;
            }
        }

        private UIElement ReviewRow(ReviewItem r)
        {
            var box = new StackPanel();
            box.Children.Add(new Border { Height = 1, Background = Hair, Margin = new Thickness(0, 4, 0, 10) });

            var head = new StackPanel { Background = new SolidColorBrush(Colors.Transparent) };
            head.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(r.PlaceTitle) ? r.PlaceSource + " " + r.PlaceId : r.PlaceTitle, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Dark, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(r.PlaceAddress)) head.Children.Add(new TextBlock { Text = r.PlaceAddress, FontSize = 13, Foreground = Gray, TextWrapping = TextWrapping.Wrap });
            int stars = Math.Max(0, Math.Min(5, r.Rating / 20));
            head.Children.Add(new TextBlock { Text = new string('★', stars) + new string('☆', 5 - stars), FontSize = 22, Foreground = Gold, Margin = new Thickness(0, 2, 0, 0) });
            Brush sc; string st = StateText(r, out sc);
            if (st != null) head.Children.Add(new TextBlock { Text = st, FontSize = 13, Foreground = sc, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(r.Text)) head.Children.Add(new TextBlock { Text = r.Text, FontSize = 15, Foreground = Dark, TextWrapping = TextWrapping.Wrap, MaxLines = 6, Margin = new Thickness(0, 4, 0, 0) });
            head.Tapped += (s, e) => { e.Handled = true; OpenPlace(r); };
            box.Children.Add(head);

            if (r.Photos.Count > 0)
            {
                var sv = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, Margin = new Thickness(0, 6, 0, 0) };
                var strip = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (ReviewPhoto ph in r.Photos)
                {
                    var g = new Grid { Width = 72, Height = 72, Margin = new Thickness(0, 0, 6, 0), Background = new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xEE)) };
                    string url = ph.Thumb(400);
                    if (url != null) { try { g.Children.Add(new Image { Source = new BitmapImage(new Uri(url)), Stretch = Stretch.UniformToFill }); } catch (Exception) { } }
                    string badge = ph.Status == "pending" ? Loc.S("Review_PhotoPending", "čeká") : ph.Status == "rejected" ? Loc.S("Review_PhotoRejected", "zamítnuto") : null;
                    if (badge != null)
                    {
                        var b = new Border { Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)), VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(3, 0, 3, 0) };
                        b.Child = new TextBlock { Text = badge, FontSize = 11, Foreground = new SolidColorBrush(Colors.White) };
                        g.Children.Add(b);
                    }
                    strip.Children.Add(g);
                }
                sv.Content = strip;
                box.Children.Add(sv);
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
            if (r.EnableEdit)
            {
                var edit = new Button { Content = Loc.S("Contrib_Edit", "Upravit"), Foreground = Dark, BorderBrush = Dark, Margin = new Thickness(0, 0, 8, 0) };
                edit.Click += (s, e) => EditReview(r);
                actions.Children.Add(edit);
            }
            var del = new Button { Content = Loc.S("Review_DeleteYes", "Smazat"), Foreground = Red, BorderBrush = Red };
            del.Click += async (s, e) => await DeleteReview(r);
            actions.Children.Add(del);
            box.Children.Add(actions);
            return box;
        }

        private void RenderPhotos()
        {
            if (_dash != null)
                ListPanel.Children.Add(new TextBlock
                {
                    Text = _dash.PhotoCount + " " + Loc.S("Contrib_PhotosWord", "fotek") + " · " + _dash.PhotoVisits + " " + Loc.S("Contrib_Views", "zobrazení") + " · " + _dash.PhotoLikes + " ♥",
                    FontSize = 15, Foreground = Dark, Margin = new Thickness(0, 4, 0, 8),
                });
            ListPanel.Children.Add(new TextBlock { Text = Loc.S("Contrib_PhotosHint", "Zde jsou fotky nahrané k místům samostatně. Fotky z hodnocení jsou u příslušného hodnocení."), FontSize = 12, Foreground = Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });

            if (_photos.Count == 0 && _error == null) { ListPanel.Children.Add(Note(Loc.S("Contrib_NoPhotos", "Zatím žádné fotky."))); return; }

            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 106, ItemHeight = 106 };
            foreach (MyPhoto p in _photos)
            {
                MyPhoto cur = p;
                var g = new Grid { Width = 100, Height = 100, Background = new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xEE)) };
                string url = cur.Thumb.Length > 0 ? cur.Thumb : cur.Original;
                if (url.Length > 0)
                {
                    try
                    {
                        if (url.StartsWith("//")) url = "https:" + url;
                        g.Children.Add(new Image { Source = new BitmapImage(new Uri(url)), Stretch = Stretch.UniformToFill });
                    }
                    catch (Exception) { }
                }
                if (!cur.Approved)
                {
                    var b = new Border { Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)), VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(3, 0, 3, 0) };
                    b.Child = new TextBlock { Text = cur.Status == "rejected" ? Loc.S("Review_PhotoRejected", "zamítnuto") : Loc.S("Review_PhotoPending", "čeká"), FontSize = 11, Foreground = new SolidColorBrush(Colors.White) };
                    g.Children.Add(b);
                }
                g.Tapped += (s, e) =>
                {
                    e.Handled = true;
                    var menu = new MenuFlyout();
                    var del = new MenuFlyoutItem { Text = Loc.S("Contrib_DeletePhoto", "Smazat fotku") };
                    del.Click += async (x, y) => await DeletePhoto(cur);
                    menu.Items.Add(del);
                    menu.ShowAt((FrameworkElement)s);
                };
                grid.Children.Add(g);
            }
            ListPanel.Children.Add(grid);
            if (_photosMore) ListPanel.Children.Add(MoreButton());
        }

        // ---------- actions ----------

        private void OpenPlace(ReviewItem r)
        {
            if (r.PlaceId == 0 || string.IsNullOrEmpty(r.PlaceSource)) return;
            var args = new PlaceNavigationArgs { PoiId = r.PlaceId, Source = r.PlaceSource, Title = r.PlaceTitle };
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => Frame.Navigate(typeof(PlacePage), args));
        }

        private void EditReview(ReviewItem r)
        {
            if (r.PlaceId == 0 || string.IsNullOrEmpty(r.PlaceSource)) return;
            var args = new ReviewEditArgs { Source = r.PlaceSource, PoiId = r.PlaceId, Title = r.PlaceTitle };
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => Frame.Navigate(typeof(ReviewEditPage), args));
        }

        private async Task<bool> Confirm(string text, string title, string yesText)
        {
            bool yes = false;
            var dlg = new MessageDialog(text, title);
            dlg.Commands.Add(new UICommand(yesText, c => yes = true));
            dlg.Commands.Add(new UICommand(Loc.S("Common_Cancel", "Zrušit")));
            await dlg.ShowAsync();
            return yes;
        }

        private async Task DeleteReview(ReviewItem r)
        {
            if (_busy) return;
            if (!await Confirm(Loc.S("Review_DeleteAsk", "Opravdu smazat toto hodnocení včetně fotek?"), Loc.S("Review_Delete", "Smazat hodnocení"), Loc.S("Review_DeleteYes", "Smazat"))) return;
            _busy = true;
            ApiResponse resp = await ReviewsApi.DeleteReviewAsync(r.Id);
            _busy = false;
            if (!resp.Ok) { await new MessageDialog(resp.Short, Loc.S("Review_DeleteFailed", "Smazání se nepodařilo")).ShowAsync(); return; }
            _dash = null;               // counters changed
            await Reload();
        }

        private async Task DeletePhoto(MyPhoto p)
        {
            if (_busy) return;
            if (!await Confirm(Loc.S("Contrib_DeletePhotoAsk", "Opravdu smazat tuto fotku?"), Loc.S("Contrib_DeletePhoto", "Smazat fotku"), Loc.S("Review_DeleteYes", "Smazat"))) return;
            _busy = true;
            string err = await ReviewsApi.DeletePhotoAsync(p.Id);
            _busy = false;
            if (err != null) { await new MessageDialog(err, Loc.S("Review_DeleteFailed", "Smazání se nepodařilo")).ShowAsync(); return; }
            _dash = null;
            await Reload();
        }
    }
}
