using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI;
using Windows.UI.Input;
using Windows.UI.Popups;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapRender.Backpack;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Pages
{
    /// <summary>Baťůžek - br4-research plan (2026-09-13), reworked three times - see
    /// BackpackPage.xaml's own doc comment for the current shape (no Domov/Práce slot, every row
    /// is an ordinary favourite, renamed in place via its own pencil).
    ///
    /// FavoritesListPanel lives inside the HubSection's DataTemplate, so - same as SettingsPage -
    /// it gets NO compiler-generated field; FavoritesPanel_Loaded captures it via the sender
    /// argument once it's actually in the tree (FindName isn't even needed here any more now that
    /// there's only the one named element to reach).</summary>
    public sealed partial class BackpackPage : Page
    {
        private static readonly SolidColorBrush DarkText = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20));
        private static readonly SolidColorBrush GrayText = new SolidColorBrush(Colors.Gray);
        private static readonly SolidColorBrush Transparent = new SolidColorBrush(Colors.Transparent);
        private static readonly SolidColorBrush BlackBrush = new SolidColorBrush(Colors.Black);

        private StackPanel _favoritesListPanel;

        public BackpackPage()
        {
            InitializeComponent();

            // Caption only - PageHeaderBand's own Title stays unset (collapses that Viewbox
            // entirely) since the actual big title is FavoritesSection's own HeaderTemplate. See
            // PageHeaderBand.Title's own doc comment and this page's XAML comment for why.
            // ToUpperInvariant, not a hardcoded "BAŤŮŽEK" literal - keeps the resource/Loc.S
            // string itself normal-case (readable, and correct if it's ever shown anywhere else),
            // with the all-caps rendering as BackpackPage's own presentational choice. Diacritics
            // (Ť/Ů/Ž) uppercase correctly under Invariant - it's a plain Unicode case mapping, not
            // something that needs Czech-specific culture rules.
            HeaderBand.Caption = Loc.S("Backpack_Title", "Baťůžek").ToUpperInvariant();
            FavoritesSection.Header = Loc.S("Backpack_SectionFavorites", "oblíbené");
        }

        /// <summary>Fires once per navigation (this page's NavigationCacheMode is the default
        /// Disabled, so a fresh Page - and a fresh Hub/HubSection/DataTemplate instance - is
        /// created every time BackpackPage is navigated to), which is exactly what keeps the list
        /// fresh after a place was (un)starred or renamed elsewhere in between visits.</summary>
        private void FavoritesPanel_Loaded(object sender, RoutedEventArgs e)
        {
            _favoritesListPanel = (StackPanel)sender;
            var ignoredFavorites = RefreshFavoritesAsync();
        }

        private async Task RefreshFavoritesAsync()
        {
            List<BackpackRecord> favorites = null;
            await Task.Run(() => favorites = BackpackStore.GetFavorites());

            if (_favoritesListPanel == null) return;
            _favoritesListPanel.Children.Clear();

            if (favorites == null || favorites.Count == 0)
            {
                _favoritesListPanel.Children.Add(new TextBlock
                {
                    Text = Loc.S("Backpack_Empty", "Zatím žádná oblíbená místa. Otevřete místo na mapě a přidejte ho do baťůžku."),
                    FontSize = 14, Foreground = GrayText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                });
                return;
            }

            foreach (BackpackRecord record in favorites)
                _favoritesListPanel.Children.Add(BuildFavoriteRow(record));
        }

        /// <summary>Balloon | title(+subtitle) | pencil-in-a-circle. Tap opens PlacePage
        /// (consistent with every other place row in this app); Holding offers removal, the
        /// standard WP press-and-hold gesture; the pencil renames THIS row's own display title in
        /// place - see CommitRename's own doc comment for what that actually changes. No special
        /// casing for any particular row - "Domov"/"Práce" are just favourites someone renamed
        /// this same way (2026-09-13 correction).</summary>
        private Grid BuildFavoriteRow(BackpackRecord record)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 18), Background = Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // BalloonRedNormalSelected.png (91x152 native) - the TALL balloon the user asked for
            // in place of the earlier "Micro" one, scaled down keeping its own aspect ratio.
            var balloon = new Image
            {
                Source = new BitmapImage(new Uri("ms-appx:///Assets/Baloons/BalloonRedNormalSelected.png")),
                Width = 28, Height = 28 * 152.0 / 91.0,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0),
            };
            Grid.SetColumn(balloon, 0);

            var titleText = new TextBlock
            {
                Text = string.IsNullOrEmpty(record.Title) ? Loc.S("Common_Unnamed", "(bez názvu)") : record.Title,
                FontSize = 17, FontWeight = FontWeights.Bold, Foreground = DarkText, TextWrapping = TextWrapping.Wrap,
            };
            var subtitleText = new TextBlock
            {
                Text = record.Subtitle ?? "", FontSize = 13, Foreground = GrayText, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0), Visibility = string.IsNullOrEmpty(record.Subtitle) ? Visibility.Collapsed : Visibility.Visible,
            };
            var displayStack = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Children = { titleText, subtitleText } };
            Grid.SetColumn(displayStack, 1);

            // Edit mode - a plain TextBox standing in for the title while renaming. Pre-filled
            // with the CURRENT display title (which may already be a previous rename), not the
            // original place name - renaming again edits from wherever it currently stands.
            var editBox = new TextBox { Text = titleText.Text, FontSize = 17, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(editBox, 1);

            // Pencil in a black circle, matching the reference screenshot exactly (the earlier
            // green bare glyph was wrong on two counts - colour and the missing ring).
            var pencilGlyph = new TextBlock
            {
                Text = "✎", FontSize = 18, Foreground = BlackBrush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            var pencilCircle = new Ellipse { Width = 40, Height = 40, Stroke = BlackBrush, StrokeThickness = 1.5, Fill = Transparent };
            var pencilButton = new Grid { Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) };
            pencilButton.Children.Add(pencilCircle);
            pencilButton.Children.Add(pencilGlyph);
            Grid.SetColumn(pencilButton, 2);

            row.Children.Add(balloon);
            row.Children.Add(displayStack);
            row.Children.Add(editBox);
            row.Children.Add(pencilButton);

            BackpackRecord captured = record;
            bool editing = false;

            Action enterEdit = () =>
            {
                editing = true;
                displayStack.Visibility = Visibility.Collapsed;
                editBox.Text = titleText.Text;
                editBox.Visibility = Visibility.Visible;
                editBox.SelectAll();
                editBox.Focus(FocusState.Programmatic);
            };

            Action<bool> commitOrCancel = null;
            commitOrCancel = save =>
            {
                if (!editing) return;
                editing = false;
                string newTitle = editBox.Text != null ? editBox.Text.Trim() : "";
                // A blank rename is refused, not saved - an empty title would be worse than
                // whatever it replaced, and the row would have nothing to display.
                if (save && newTitle.Length > 0 && !string.Equals(newTitle, titleText.Text, StringComparison.Ordinal))
                {
                    titleText.Text = newTitle;
                    string source = captured.Source;
                    long poiId = captured.PoiId;
                    var ignored = Task.Run(() => BackpackStore.RenameFavorite(source, poiId, newTitle));
                }
                editBox.Visibility = Visibility.Collapsed;
                displayStack.Visibility = Visibility.Visible;
            };

            pencilButton.Tapped += (s, e) => { e.Handled = true; if (!editing) enterEdit(); };
            editBox.LostFocus += (s, e) => commitOrCancel(true);
            editBox.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Enter) { e.Handled = true; commitOrCancel(true); }
                else if (e.Key == VirtualKey.Escape) { e.Handled = true; commitOrCancel(false); }
            };

            row.Tapped += (s, e) => { if (!editing) OpenPlace(captured); };
            row.Holding += (s, e) => { if (!editing && e.HoldingState == HoldingState.Started) ConfirmRemove(captured); };
            return row;
        }

        private void OpenPlace(BackpackRecord record)
        {
            var navArgs = new PlaceNavigationArgs
            {
                PoiId = record.PoiId,
                Title = record.Title,
                Source = record.Source,
                Lat = record.Lat,
                Lon = record.Lon,
            };
            // Posted via Dispatcher.RunAsync, not called directly - a synchronous Frame.Navigate
            // from an input handler crashes natively on this platform, same trap
            // [[wp81-navigate-from-input-handler]] RouteButton_Click already works around.
            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                Frame?.Navigate(typeof(PlacePage), navArgs);
            });
        }

        private async void ConfirmRemove(BackpackRecord record)
        {
            var dialog = new MessageDialog(
                string.Format(Loc.S("Backpack_RemoveConfirm", "Odebrat \"{0}\" z oblíbených?"), record.Title),
                Loc.S("Backpack_RemoveTitle", "Odebrat"));
            var yes = new UICommand(Loc.S("Backpack_RemoveYes", "Odebrat"));
            var no = new UICommand(Loc.S("Common_Cancel", "Zrušit"));
            dialog.Commands.Add(yes);
            dialog.Commands.Add(no);
            dialog.DefaultCommandIndex = 1;
            dialog.CancelCommandIndex = 1;

            IUICommand result = await dialog.ShowAsync();
            if (result != yes) return;

            string source = record.Source;
            long poiId = record.PoiId;
            await Task.Run(() => BackpackStore.RemoveFavorite(source, poiId));
            var ignored = RefreshFavoritesAsync();
        }
    }
}
