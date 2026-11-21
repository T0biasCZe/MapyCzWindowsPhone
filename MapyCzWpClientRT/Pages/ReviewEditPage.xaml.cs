using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Popups;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Reviews;
using MapyCzWpClientRT.Sharing;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>Navigation parameter of ReviewEditPage.</summary>
    public sealed class ReviewEditArgs
    {
        public string Source;
        public long PoiId;
        public string Title;
    }

    /// <summary>
    /// Write / edit / delete my review of one place: star rating (required), text (max 2500) and up to 20 photos (jpeg/png, at least 800x600, unique names;
    /// sent untouched). A photo is uploaded on "Save"; the review then goes in one upsert call. See Reviews/ReviewDraft.cs for why the draft is persisted.
    /// </summary>
    public sealed partial class ReviewEditPage : Page
    {
        private static readonly SolidColorBrush Dark = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20));
        private static readonly SolidColorBrush Gray = new SolidColorBrush(Colors.Gray);
        private static readonly SolidColorBrush Gold = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xB4, 0x00));
        private static readonly SolidColorBrush Green = new SolidColorBrush(Color.FromArgb(255, 0x4D, 0xA6, 0x21));
        private static readonly SolidColorBrush Red = new SolidColorBrush(Color.FromArgb(255, 0xC6, 0x28, 0x28));

        private ReviewDraft _d;
        private ReviewItem _existing;
        private readonly List<ReviewPhoto> _keep = new List<ReviewPhoto>();     // photos of the saved review that stay
        private bool _built, _busy, _loaded;
        private int _stars;

        private readonly List<TextBlock> _starGlyphs = new List<TextBlock>();
        private TextBox _text;
        private StackPanel _strip;
        private TextBlock _status, _stateNote;
        private Button _save, _delete, _add;

        public ReviewEditPage()
        {
            InitializeComponent();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            var a = e.Parameter as ReviewEditArgs;
            bool resume = false;
            if (a != null)
            {
                ReviewDraft.Clear();
                _d = new ReviewDraft { Source = a.Source ?? "", PoiId = a.PoiId, Title = a.Title ?? "" };
            }
            else
            {
                _d = ReviewDraft.Load();
                resume = true;
                if (_d == null) { Back(); return; }
            }

            HeaderText.Text = Loc.S("Review_Title", "Hodnocení");
            _stars = _d.Stars;
            BuildUi();
            _text.Text = _d.Text ?? "";
            RenderStars();
            RenderStrip();

            await LoadExistingAsync(resume && _d.Stars > 0);
            _loaded = true;
            if (ReviewDraft.PendingPicked != null) await AddPickedAsync();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            ReviewDraft.Clear();
        }

        /// <summary>Called by App.OnActivated when the picker returned while this page is already shown.</summary>
        public async void OnPicked()
        {
            if (_built && _loaded) await AddPickedAsync();
        }

        private void Back()
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (Frame != null && Frame.CanGoBack) Frame.GoBack(); });
        }

        // ---------- UI ----------

        private void BuildUi()
        {
            if (_built) return;
            _built = true;
            StackPanel p = Root;
            p.Children.Clear();

            p.Children.Add(new TextBlock { Text = _d.Title, FontSize = 24, FontWeight = FontWeights.SemiBold, Foreground = Dark, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });

            var stars = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            for (int i = 1; i <= 5; i++)
            {
                int n = i;
                var g = new TextBlock { Text = "☆", FontSize = 44, Foreground = Gray, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
                g.Tapped += (s, ev) => { ev.Handled = true; if (!_busy) { _stars = n; RenderStars(); } };
                _starGlyphs.Add(g);
                stars.Children.Add(g);
            }
            p.Children.Add(stars);

            _stateNote = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
            p.Children.Add(_stateNote);

            p.Children.Add(new TextBlock { Text = Loc.S("Review_TextLabel", "Vaše zkušenost (nepovinné)"), FontSize = 14, Foreground = Gray });
            _text = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 140, MaxLength = ReviewsApi.MaxText, Margin = new Thickness(0, 4, 0, 12) };
            p.Children.Add(_text);

            p.Children.Add(new TextBlock { Text = Loc.S("Review_PhotosLabel", "Fotografie"), FontSize = 14, Foreground = Gray });
            var sv = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, Margin = new Thickness(0, 4, 0, 4) };
            _strip = new StackPanel { Orientation = Orientation.Horizontal };
            sv.Content = _strip;
            p.Children.Add(sv);

            _add = new Button { Content = Loc.S("Review_AddPhotos", "Přidat fotky…"), Foreground = Dark, BorderBrush = Dark, Margin = new Thickness(0, 4, 0, 4) };
            _add.Click += AddButton_Click;
            p.Children.Add(_add);
            p.Children.Add(new TextBlock { Text = Loc.S("Review_PhotoRules", "JPEG nebo PNG, nejméně 800 × 600 px, nejvýš 20 fotek. Fotky se posílají v původní kvalitě."), FontSize = 12, Foreground = Gray, TextWrapping = TextWrapping.Wrap });

            _status = new TextBlock { FontSize = 14, Foreground = Dark, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 4) };
            p.Children.Add(_status);

            _save = new Button { Content = Loc.S("Review_Save", "Uložit hodnocení"), Foreground = new SolidColorBrush(Colors.White), Background = Green, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 4) };
            _save.Click += async (s, ev) => await SaveAsync();
            p.Children.Add(_save);

            _delete = new Button { Content = Loc.S("Review_Delete", "Smazat hodnocení"), Foreground = Red, BorderBrush = Red, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
            _delete.Click += async (s, ev) => await DeleteAsync();
            p.Children.Add(_delete);

            p.Children.Add(new TextBlock { Text = Loc.S("Review_Consent", "Odesláním souhlasíte s podmínkami služby Mapy.com. Hodnocení a fotky jsou veřejné a před zveřejněním je kontroluje moderace."), FontSize = 12, Foreground = Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        }

        private void RenderStars()
        {
            for (int i = 0; i < _starGlyphs.Count; i++)
            {
                bool on = i < _stars;
                _starGlyphs[i].Text = on ? "★" : "☆";
                _starGlyphs[i].Foreground = on ? Gold : Gray;
            }
        }

        private async Task LoadExistingAsync(bool keepDraftValues)
        {
            _status.Text = Loc.S("Common_Loading", "Načítám…");
            ReviewItem r = await ReviewsApi.GetOwnReviewAsync(_d.Source, _d.PoiId);
            _status.Text = "";
            _existing = r;
            if (r == null) return;

            if (!keepDraftValues)
            {
                _stars = r.Rating / 20;
                _text.Text = r.Text ?? "";
                RenderStars();
            }
            _keep.Clear();
            _keep.AddRange(r.Photos);
            _delete.Visibility = Visibility.Visible;
            _add.IsEnabled = !r.PhotoIdsUnknown;

            string note = null; Brush color = Gray;
            if (r.State == "waiting" || r.State == "new" || r.State == "manual") note = Loc.S("Review_StateWaiting", "Čeká na schválení moderací (zatím je vidět).");
            else if (r.State == "rejected") { note = Loc.S("Review_StateRejected", "Zamítnuto moderací") + (string.IsNullOrEmpty(r.RejectReason) ? "" : ": " + r.RejectReason); color = Red; }
            if (!r.EnableEdit) { note = (note == null ? "" : note + " ") + Loc.S("Review_NoEdit", "Toto hodnocení už nelze upravit."); _save.Visibility = Visibility.Collapsed; _add.IsEnabled = false; }
            if (note != null) { _stateNote.Text = note; _stateNote.Foreground = color; _stateNote.Visibility = Visibility.Visible; }
            RenderStrip();
        }

        private int PhotoCount { get { return _keep.Count + _d.Photos.Count; } }

        private void RenderStrip()
        {
            _strip.Children.Clear();
            foreach (ReviewPhoto ph in _keep)
            {
                ReviewPhoto cur = ph;
                string url = cur.Thumb(400);
                var img = new Image { Width = 96, Height = 96, Stretch = Stretch.UniformToFill };
                if (url != null) { try { img.Source = new BitmapImage(new Uri(url)); } catch (Exception) { } }
                _strip.Children.Add(PhotoTile(img, StatusText(cur.Status), delegate { _keep.Remove(cur); RenderStrip(); }));
            }
            foreach (DraftPhoto dp in _d.Photos)
            {
                DraftPhoto cur = dp;
                var img = new Image { Width = 96, Height = 96, Stretch = Stretch.UniformToFill };
                var ignored = LoadThumbAsync(img, cur);
                _strip.Children.Add(PhotoTile(img, cur.MediaId != 0 ? Loc.S("Review_PhotoUploaded", "nahráno") : null, delegate { _d.Photos.Remove(cur); _d.Save(); RenderStrip(); }));
            }
        }

        private static string StatusText(string status)
        {
            if (status == "pending") return Loc.S("Review_PhotoPending", "čeká");
            if (status == "rejected") return Loc.S("Review_PhotoRejected", "zamítnuto");
            return null;
        }

        private UIElement PhotoTile(Image img, string badge, Action remove)
        {
            var g = new Grid { Width = 96, Height = 96, Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromArgb(255, 0xEE, 0xEE, 0xEE)) };
            g.Children.Add(img);
            if (badge != null)
            {
                var b = new Border { Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)), VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(4, 1, 4, 1) };
                b.Child = new TextBlock { Text = badge, Foreground = new SolidColorBrush(Colors.White), FontSize = 11 };
                g.Children.Add(b);
            }
            var x = new Border { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)) };
            x.Child = new TextBlock { Text = "✕", Foreground = new SolidColorBrush(Colors.White), FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            x.Tapped += (s, ev) => { ev.Handled = true; if (!_busy) remove(); };
            g.Children.Add(x);
            return g;
        }

        private async Task LoadThumbAsync(Image img, DraftPhoto dp)
        {
            try
            {
                StorageFolder tmp = await ApplicationData.Current.LocalFolder.GetFolderAsync(ReviewDraft.TmpFolder);
                StorageFile f = await tmp.GetFileAsync(dp.Path);
                using (StorageItemThumbnail th = await f.GetThumbnailAsync(ThumbnailMode.PicturesView, 200))
                {
                    var bi = new BitmapImage();
                    await bi.SetSourceAsync(th);
                    img.Source = bi;
                }
            }
            catch (Exception) { }
        }

        // ---------- photos ----------

        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (PhotoCount >= ReviewsApi.MaxPhotos) { var ignoredMsg = new MessageDialog(Loc.S("Review_TooMany", "Nejvýš 20 fotek.")).ShowAsync(); return; }
            CaptureDraft();
            _d.Save();
            var picker = new FileOpenPicker { ViewMode = PickerViewMode.Thumbnail, SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            // The app is left here and activated again in App.OnActivated (FileOpenPickerContinuationEventArgs).
            picker.PickMultipleFilesAndContinue();
        }

        private void CaptureDraft()
        {
            _d.Stars = _stars;
            _d.Text = _text.Text ?? "";
        }

        private async Task AddPickedAsync()
        {
            IReadOnlyList<StorageFile> files = ReviewDraft.PendingPicked;
            ReviewDraft.PendingPicked = null;
            if (files == null || files.Count == 0) return;

            var errors = new List<string>();
            try
            {
                StorageFolder tmp = await ApplicationData.Current.LocalFolder.CreateFolderAsync(ReviewDraft.TmpFolder, CreationCollisionOption.OpenIfExists);
                int seq = 0;
                foreach (StorageFile pf in files)
                {
                    if (PhotoCount >= ReviewsApi.MaxPhotos) { errors.Add(Loc.S("Review_TooMany", "Nejvýš 20 fotek.")); break; }
                    if (!ReviewsApi.IsAllowedType(pf.ContentType)) { errors.Add(pf.Name + ": " + Loc.S("Review_BadType", "jen JPEG nebo PNG")); continue; }
                    if (_d.Photos.Exists(x => string.Equals(x.Name, pf.Name, StringComparison.OrdinalIgnoreCase))) { errors.Add(pf.Name + ": " + Loc.S("Review_Duplicate", "stejný název už je přidaný")); continue; }
                    ImageProperties props = await pf.Properties.GetImagePropertiesAsync();
                    if (props.Width == 0 || props.Height == 0) { errors.Add(pf.Name + ": " + Loc.S("Review_Unreadable", "obrázek nelze přečíst")); continue; }
                    if (props.Width < ReviewsApi.MinWidth || props.Height < ReviewsApi.MinHeight)
                    {
                        errors.Add(pf.Name + ": " + Loc.S("Review_TooSmall", "příliš malý") + " (" + props.Width + "×" + props.Height + ", " + Loc.S("Review_Min", "min.") + " " + ReviewsApi.MinWidth + "×" + ReviewsApi.MinHeight + ")");
                        continue;
                    }
                    StorageFile copy = await pf.CopyAsync(tmp, (_d.Photos.Count + (++seq)).ToString() + "_" + pf.Name, NameCollisionOption.GenerateUniqueName);
                    _d.Photos.Add(new DraftPhoto { Path = copy.Name, Name = pf.Name });
                }
            }
            catch (Exception ex) { errors.Add(ex.GetType().Name + ": " + ex.Message); }

            _d.Save();
            RenderStrip();
            if (errors.Count > 0) await new MessageDialog(string.Join("\n", errors), Loc.S("Review_PhotosSkipped", "Některé fotky nebyly přidány")).ShowAsync();
        }

        // ---------- save / delete ----------

        private void SetBusy(bool busy, string status)
        {
            _busy = busy;
            _save.IsEnabled = !busy;
            _delete.IsEnabled = !busy;
            _add.IsEnabled = !busy && (_existing == null || !_existing.PhotoIdsUnknown) && (_existing == null || _existing.EnableEdit);
            _text.IsEnabled = !busy;
            _status.Text = status ?? "";
        }

        private async Task SaveAsync()
        {
            if (_busy) return;
            if (_stars < 1) { await new MessageDialog(Loc.S("Review_NeedStars", "Nejdřív vyberte počet hvězdiček."), Loc.S("Review_Title", "Hodnocení")).ShowAsync(); return; }
            CaptureDraft();
            _d.Save();

            // 1) upload the new photos (once each, the ids are kept in the draft)
            int total = _d.Photos.FindAll(x => x.MediaId == 0).Count, done = 0;
            foreach (DraftPhoto dp in _d.Photos)
            {
                if (dp.MediaId != 0) continue;
                done++;
                SetBusy(true, Loc.S("Review_Uploading", "Nahrávám fotku") + " " + done + "/" + total + "…");
                KeyValuePair<long, string> up;
                try
                {
                    StorageFolder tmp = await ApplicationData.Current.LocalFolder.GetFolderAsync(ReviewDraft.TmpFolder);
                    StorageFile f = await tmp.GetFileAsync(dp.Path);
                    up = await ReviewsApi.UploadPhotoAsync(f);
                }
                catch (Exception ex) { up = new KeyValuePair<long, string>(0, ex.GetType().Name); }
                if (up.Key == 0)
                {
                    SetBusy(false, null);
                    await new MessageDialog(dp.Name + ": " + up.Value, Loc.S("Review_UploadFailed", "Fotku se nepodařilo nahrát")).ShowAsync();
                    return;
                }
                dp.MediaId = up.Key;
                _d.Save();
            }

            // 2) the review itself (media_ids = the complete wanted list)
            SetBusy(true, Loc.S("Review_Saving", "Ukládám hodnocení…"));
            List<long> ids = null;
            if (_existing == null || !_existing.PhotoIdsUnknown)
            {
                ids = new List<long>();
                foreach (ReviewPhoto k in _keep) ids.Add(k.MediaId);
                foreach (DraftPhoto dp in _d.Photos) ids.Add(dp.MediaId);
            }
            ApiResponse r = await ReviewsApi.SaveReviewAsync(_d.Source, _d.PoiId, _stars, _text.Text ?? "", ids);
            SetBusy(false, null);
            if (!r.Ok)
            {
                string detail = r.Short;
                if (r.Status == 422) detail += " – " + Loc.S("Review_Rejected422", "server hodnocení nepřijal (zkontrolujte text a hvězdičky)");
                await new MessageDialog(detail, Loc.S("Review_SaveFailed", "Hodnocení se nepodařilo uložit")).ShowAsync();
                return;
            }
            ReviewDraft.Clear();
            await new MessageDialog(Loc.S("Review_Saved", "Hodnocení je uložené. Po kontrole moderací se zveřejní (zatím je vidět vám i ostatním jako čekající)."), Loc.S("Review_Title", "Hodnocení")).ShowAsync();
            Back();
        }

        private async Task DeleteAsync()
        {
            if (_busy || _existing == null) return;
            bool yes = false;
            var dlg = new MessageDialog(Loc.S("Review_DeleteAsk", "Opravdu smazat toto hodnocení včetně fotek?"), Loc.S("Review_Delete", "Smazat hodnocení"));
            dlg.Commands.Add(new UICommand(Loc.S("Review_DeleteYes", "Smazat"), c => yes = true));
            dlg.Commands.Add(new UICommand(Loc.S("Common_Cancel", "Zrušit")));
            await dlg.ShowAsync();
            if (!yes) return;
            SetBusy(true, Loc.S("Review_Deleting", "Mažu…"));
            ApiResponse r = await ReviewsApi.DeleteReviewAsync(_existing.Id);
            SetBusy(false, null);
            if (!r.Ok) { await new MessageDialog(r.Short, Loc.S("Review_DeleteFailed", "Smazání se nepodařilo")).ShowAsync(); return; }
            Back();
        }
    }
}
