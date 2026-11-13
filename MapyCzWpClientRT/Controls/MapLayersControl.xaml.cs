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
        }

        /// <summary>Rebuilds the style list for the current selection and updates the button caption.</summary>
        public void Refresh()
        {
            _selected = MapStyleSettings.Current;
            CurrentName.Text = _selected.Name;
            StyleList.Children.Clear();
            foreach (MapStyleInfo style in MapStyleSettings.All)
            {
                bool selected = style.Id == _selected.Id;
                var row = new Grid { Margin = new Thickness(0, 4, 0, 4), Background = new SolidColorBrush(Colors.Transparent), Tag = style };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var thumb = new Border
                {
                    Width = 84, Height = 56, CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(selected ? 3 : 0), BorderBrush = new SolidColorBrush(Color.FromArgb(255, 27, 154, 0)),
                    Child = new Image { Source = new BitmapImage(new Uri(style.ThumbnailUri)), Stretch = Stretch.UniformToFill },
                };
                row.Children.Add(thumb);
                var name = new TextBlock
                {
                    Text = style.Name, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
                    FontWeight = selected ? Windows.UI.Text.FontWeights.Bold : Windows.UI.Text.FontWeights.Normal,
                    Foreground = new SolidColorBrush(selected ? Color.FromArgb(255, 27, 154, 0) : Color.FromArgb(255, 32, 32, 32)),
                };
                Grid.SetColumn(name, 1);
                row.Children.Add(name);
                row.Tapped += Row_Tapped;
                StyleList.Children.Add(row);
            }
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
