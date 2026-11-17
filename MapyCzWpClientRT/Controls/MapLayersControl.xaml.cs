using System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Controls
{
    /// <summary>The map-style / 3D control (see the XAML). Raises events only; it knows nothing about the renderer.</summary>
    public sealed partial class MapLayersControl : UserControl
    {
        public event Action<MapStyleInfo> StyleSelected;
        public event Action<bool> Mode3DChanged;

        private bool _settingToggle;
        private MapStyleInfo _selected = MapStyleSettings.Tourist;

        public MapLayersControl()
        {
            InitializeComponent();
            Label3D.Text = Loc.S("MapLayers_3D", "3D pohled");
            Refresh();
        }

        /// <summary>Shows 3D on/off without raising Mode3DChanged.</summary>
        public bool Is3D
        {
            get { return Toggle3D.IsOn; }
            set
            {
                _settingToggle = true;
                Toggle3D.IsOn = value;
                _settingToggle = false;
                UpdateIcon();
            }
        }

        /// <summary>The colour icon while 3D is on, the grey one while it is off.</summary>
        private void UpdateIcon()
        {
            string file = Toggle3D.IsOn ? "3d_icon.png" : "3d_icon_off.png";
            Icon3D.Source = new BitmapImage(new Uri("ms-appx:///Assets/icons/" + file));
            Button3DIcon.Visibility = Toggle3D.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }

        private static readonly SolidColorBrush WhiteBrush = new SolidColorBrush(Colors.White);
        private static readonly SolidColorBrush PressBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush ClearBrush = new SolidColorBrush(Colors.Transparent);
        private static readonly SolidColorBrush ButtonBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0));
        private static readonly SolidColorBrush SeparatorBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));

        /// <summary>Rebuilds the style list for the current selection and updates the button caption. Rows are menu-sized (like the hamburger menu's),
        /// the current style has a white frame on its thumbnail and bold text.</summary>
        public void Refresh()
        {
            _selected = MapStyleSettings.Current;
            CurrentName.Text = _selected.Name;
            StyleList.Children.Clear();
            for (int i = 0; i < MapStyleSettings.All.Length; i++)
            {
                MapStyleInfo style = MapStyleSettings.All[i];
                bool selected = style.Id == _selected.Id;
                var row = new Grid { Height = 64, Background = ClearBrush, Tag = style };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var thumb = new Border
                {
                    Width = 72, Height = 48, Margin = new Thickness(14, 8, 0, 8),
                    BorderThickness = new Thickness(selected ? 3 : 0), BorderBrush = WhiteBrush,
                    Child = new Image { Source = new BitmapImage(new Uri(style.ThumbnailUri)), Stretch = Stretch.UniformToFill },
                };
                row.Children.Add(thumb);
                var name = new TextBlock
                {
                    Text = style.Name, FontSize = 16, Foreground = WhiteBrush, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(14, 0, 14, 0), IsHitTestVisible = false,
                    FontWeight = selected ? Windows.UI.Text.FontWeights.Bold : Windows.UI.Text.FontWeights.Normal,
                };
                Grid.SetColumn(name, 1);
                row.Children.Add(name);
                row.Tapped += Row_Tapped;
                row.PointerPressed += Press_Pressed;
                row.PointerReleased += Press_Released;
                row.PointerExited += Press_Released;
                row.PointerCanceled += Press_Released;
                row.PointerCaptureLost += Press_Released;
                StyleList.Children.Add(row);
                if (i + 1 < MapStyleSettings.All.Length) StyleList.Children.Add(new Windows.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = SeparatorBrush });
            }
        }

        // The same translucent white wash the hamburger menu gives a row while a finger is down.
        private void Press_Pressed(object sender, PointerRoutedEventArgs e)
        {
            var g = sender as Grid;
            if (g != null) g.Background = PressBrush;
        }

        private void Press_Released(object sender, PointerRoutedEventArgs e)
        {
            var g = sender as Grid;
            // Back to what the element had before the wash: the open button is translucent black, the rows are transparent.
            if (g != null) g.Background = ReferenceEquals(g, OpenButton) ? ButtonBrush : ClearBrush;
        }

        public void Collapse() { Panel.Visibility = Visibility.Collapsed; }

        public bool IsOpen { get { return Panel.Visibility == Visibility.Visible; } }

        private void OpenButton_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            Panel.Visibility = IsOpen ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Row_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var style = (MapStyleInfo)((FrameworkElement)sender).Tag;
            if (style.Id == _selected.Id) return;
            Action<MapStyleInfo> handler = StyleSelected;
            if (handler != null) handler(style);
        }

        private void Toggle3D_Toggled(object sender, RoutedEventArgs e)
        {
            UpdateIcon();
            if (_settingToggle) return;
            Action<bool> handler = Mode3DChanged;
            if (handler != null) handler(Toggle3D.IsOn);
        }
    }
}
