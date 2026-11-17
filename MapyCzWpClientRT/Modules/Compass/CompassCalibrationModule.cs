using System;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Compass
{
    /// <summary>
    /// The phone's magnetometer says how far it can be trusted (<see cref="CompassQuality"/>, published by GpsMarkerModule). While it is not High this
    /// module shows a red / purple "!" button just above the compass widget; a tap opens a short how-to with the two calibration movements (the figure 8
    /// and the tilting), each as a small looping animation. WP8.1 has no system calibration dialog, so this is the whole feature: the sensor
    /// recalibrates itself once the phone is moved around.
    ///
    /// The animations are the supplied GIFs turned into sprite sheets (Assets/compass): a XAML Image does not animate a GIF on this OS, so a timer
    /// slides a sheet behind a clipped frame.
    /// </summary>
    public sealed class CompassCalibrationModule : IMapModule, IMapOverlay
    {
        public string Id => "CompassCalibration";
        public MapLayerBand Band => MapLayerBand.Chrome;

        private const double ButtonSize = 80;       // band units (physical pixels), like the compass widget it sits above
        private const double Gap = 12;

        private static readonly Color Red = Color.FromArgb(0xFF, 0xE5, 0x39, 0x35);
        private static readonly Color Purple = Color.FromArgb(0xFF, 0x8E, 0x24, 0xAA);

        private IModuleContext _context;
        private Canvas _root;
        private Ellipse _disc;
        private CompassQuality _quality = CompassQuality.Unknown;
        private MapViewState _latestView;
        private double _bottomObscuredHeight;

        private Popup _popup;
        private TextBlock _qualityText;
        private readonly SheetAnimation[] _animations = new SheetAnimation[2];

        public object CreateLayerVisual()
        {
            _root = new Canvas { Width = ButtonSize, Height = ButtonSize, Visibility = Visibility.Collapsed };
            _disc = new Ellipse { Width = ButtonSize, Height = ButtonSize, Fill = new SolidColorBrush(Red), Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 4 };
            _root.Children.Add(_disc);
            var mark = new TextBlock
            {
                Text = "!",
                FontSize = 56,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.White),
                Width = ButtonSize,
                TextAlignment = TextAlignment.Center,
            };
            Canvas.SetTop(mark, 2);
            _root.Children.Add(mark);
            _root.Tapped += Root_Tapped;
            return _root;
        }

        public void Initialize(IModuleContext context)
        {
            _context = context;
            context.Bus.Subscribe<CompassAccuracyChanged>(msg =>
            {
                _quality = msg.Quality;
                ApplyQuality();
            });
            context.Bus.Subscribe<BottomPanelHeightChanged>(msg =>
            {
                _bottomObscuredHeight = msg.Height;
                Reposition();
            });
        }

        public void OnViewChanged(MapViewState view)
        {
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) return;
            _latestView = view;
            Reposition();
        }

        private bool NeedsHelp { get { return _quality == CompassQuality.Unreliable || _quality == CompassQuality.Approximate; } }

        private void ApplyQuality()
        {
            if (_root == null) return;
            _root.Visibility = NeedsHelp ? Visibility.Visible : Visibility.Collapsed;
            _disc.Fill = new SolidColorBrush(_quality == CompassQuality.Unreliable ? Red : Purple);
            if (_qualityText != null) _qualityText.Text = QualityText();
        }

        /// <summary>Directly above the compass widget, same right-hand column (the widget's own size/margin, so the two stay aligned).</summary>
        private void Reposition()
        {
            if (_root == null || _latestView.ViewportWidth <= 0) return;
            double scale = _latestView.DisplayScale > 0 ? _latestView.DisplayScale : 1.0;
            double compassLeft = _latestView.ViewportWidth - CompassModule.Size - CompassModule.Margin;
            double compassTop = _latestView.ViewportHeight - CompassModule.Size - CompassModule.Margin - _bottomObscuredHeight * scale;
            Canvas.SetLeft(_root, compassLeft + (CompassModule.Size - ButtonSize) / 2);
            Canvas.SetTop(_root, compassTop - Gap - ButtonSize);
        }

        private string QualityText()
        {
            switch (_quality)
            {
                case CompassQuality.Unreliable: return Loc.S("Compass_QualityUnreliable", "Přesnost kompasu: nespolehlivá");
                case CompassQuality.Approximate: return Loc.S("Compass_QualityApproximate", "Přesnost kompasu: přibližná");
                case CompassQuality.High: return Loc.S("Compass_QualityHigh", "Přesnost kompasu: vysoká");
                default: return "";
            }
        }

        private void Root_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            ShowHelp();
        }

        private void ShowHelp()
        {
            Rect window = Window.Current.Bounds;
            double width = Math.Min(window.Width - 24, 420);
            double animationWidth = Math.Min(width - 32, 260);

            var content = new StackPanel { Margin = new Thickness(16) };
            content.Children.Add(Text(Loc.S("Compass_HelpTitle", "Kalibrace kompasu"), 22, FontWeights.SemiBold, 4));
            _qualityText = Text(QualityText(), 15, FontWeights.Normal, 12);
            _qualityText.Opacity = 0.8;
            content.Children.Add(_qualityText);
            content.Children.Add(Text(Loc.S("Compass_HelpIntro", "Kompas hlásí nízkou přesnost, šipka směru pak může ukazovat špatně. Pomůže pohybovat telefonem:"), 15, FontWeights.Normal, 12));

            AddStep(content, 0, "ms-appx:///Assets/compass/calibrate_figure8.png", 51, 200, 178, 8, 120, Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2), animationWidth,
                Loc.S("Compass_HelpFigure8", "Držte telefon a opisujte jím ve vzduchu osmičku, dokud se kompas nezkalibruje. Obvykle stačí jen několik opakování."));
            AddStep(content, 1, "ms-appx:///Assets/compass/calibrate_tilt.png", 55, 220, 188, 8, 160, Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2), animationWidth,
                Loc.S("Compass_HelpTilt", "Naklánějte telefon dozadu a dopředu (jako když kýváte hlavou). Pak jím pohybujte zleva doprava. Pak ho nakloňte doleva a doprava. Opakujte, dokud se kompas nezkalibruje."));
            content.Children.Add(Text(Loc.S("Compass_HelpInterference", "Kov, magnety (třeba v pouzdru) a elektronika v okolí kompas ruší."), 13, FontWeights.Normal, 0));

            var scroll = new ScrollViewer
            {
                Content = content,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(200, window.Height - 48),
            };
            var card = new Border { Width = width, Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x10, 0x10, 0x10)), Child = scroll };
            card.Measure(new Size(width, double.PositiveInfinity));

            if (_popup == null)
            {
                _popup = new Popup { IsLightDismissEnabled = true };
                _popup.Closed += (s, e) => { foreach (SheetAnimation a in _animations) if (a != null) a.Stop(); };
            }
            _popup.Child = card;
            _popup.HorizontalOffset = Math.Max(0, (window.Width - width) / 2);
            _popup.VerticalOffset = Math.Max(0, (window.Height - card.DesiredSize.Height) / 2);
            _popup.IsOpen = true;
            foreach (SheetAnimation a in _animations) if (a != null) a.Start();
        }

        private void AddStep(StackPanel parent, int index, string sheetUri, int frames, int frameWidth, int frameHeight, int columns, int frameMs,
            Color background, double displayWidth, string caption)
        {
            double displayHeight = displayWidth * frameHeight / frameWidth;
            var frame = new Border { Width = displayWidth, Height = displayHeight, Background = new SolidColorBrush(background), HorizontalAlignment = HorizontalAlignment.Center };
            var anim = new SheetAnimation(sheetUri, frames, frameWidth, frameHeight, columns, frameMs, displayWidth / frameWidth);
            frame.Child = anim.Visual;
            _animations[index] = anim;
            parent.Children.Add(frame);
            parent.Children.Add(Text(caption, 15, FontWeights.Normal, 16));
            ((TextBlock)parent.Children[parent.Children.Count - 1]).Margin = new Thickness(0, 8, 0, 16);
        }

        private static TextBlock Text(string text, double size, FontWeight weight, double bottom)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = size,
                FontWeight = weight,
                Foreground = new SolidColorBrush(Colors.White),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, bottom),
            };
        }

        /// <summary>A looping animation from a sprite sheet: the whole sheet is one Image on a Canvas that is slid so one frame shows through the clip.</summary>
        private sealed class SheetAnimation
        {
            public readonly Canvas Visual;
            private readonly Image _sheet;
            private readonly int _frames, _columns;
            private readonly double _cellWidth, _cellHeight;
            private readonly DispatcherTimer _timer;
            private int _frame;

            public SheetAnimation(string uri, int frames, int frameWidth, int frameHeight, int columns, int frameMs, double scale)
            {
                _frames = frames;
                _columns = columns;
                _cellWidth = frameWidth * scale;
                _cellHeight = frameHeight * scale;
                int rows = (frames + columns - 1) / columns;
                Visual = new Canvas { Width = _cellWidth, Height = _cellHeight, Clip = new RectangleGeometry { Rect = new Rect(0, 0, _cellWidth, _cellHeight) } };
                _sheet = new Image
                {
                    Width = _cellWidth * columns,
                    Height = _cellHeight * rows,
                    Stretch = Stretch.Fill,
                    Source = new BitmapImage(new Uri(uri)),
                };
                Visual.Children.Add(_sheet);
                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(frameMs) };
                _timer.Tick += (s, e) => { _frame = (_frame + 1) % _frames; Show(); };
            }

            public void Start() { _frame = 0; Show(); _timer.Start(); }
            public void Stop() { _timer.Stop(); }

            private void Show()
            {
                Canvas.SetLeft(_sheet, -(_frame % _columns) * _cellWidth);
                Canvas.SetTop(_sheet, -(_frame / _columns) * _cellHeight);
            }
        }
    }
}
