using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using Windows.Devices.Geolocation;
using Windows.Storage.Pickers;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Phone.Controls;

namespace HikeMapy {
    public partial class MainPage : PhoneApplicationPage {
        private List<GpsNode> _trackNodes = new List<GpsNode>();
        private TrackProgressTracker _progressTracker = new TrackProgressTracker();
        private Geolocator _geolocator;
        private bool _isTracking = false;
        private DateTime? _trackingStartTime;
        private double _distanceAtTrackingStart = 0; // distanceWalked when _trackingStartTime was set - lets us measure speed from "now", not from the trailhead, when the hike is started mid-route
        private double _minEle = 0;
        private double _maxEle = 0;
        private double _totalDistance = 0;

        // Rolling ~15-minute average speed: (time, cumulative distance walked) samples, oldest first.
        private readonly List<KeyValuePair<DateTime, double>> _speedSamples = new List<KeyValuePair<DateTime, double>>();
        private static readonly TimeSpan AverageSpeedWindow = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan AverageSpeedSampleInterval = TimeSpan.FromMinutes(1);

        public MainPage() {
            InitializeComponent();
        }

        private void OpenGpx_Click(object sender, RoutedEventArgs e) {
            FileOpenPicker picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".gpx");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            // Use the Continuation method for WP8.1
            picker.PickSingleFileAndContinue();
        }
        private void Geolocator_PositionChanged(Geolocator sender, PositionChangedEventArgs args) {
            try {
                double lat = args.Position.Coordinate.Latitude;
                double lon = args.Position.Coordinate.Longitude;
                double heading = args.Position.Coordinate.Heading ?? 0.0;

                Dispatcher.BeginInvoke(() => {
                    try {
                        MapControl.SetUserLocation(lat, lon, heading);
                        MapControl.CenterOnGps(lat, lon, 15.0);

                        if (_trackNodes != null && _trackNodes.Count > 0) {
                            bool updated = _progressTracker.UpdateProgress(_trackNodes, lat, lon);
                            if (updated) MapControl.SetTrackData(_trackNodes);

                            // --- NEW ETA & CHART LOGIC ---
                            int currentIndex = Math.Max(0, _progressTracker.LastPassedIndex);
                            var currentNode = _trackNodes[currentIndex];

                            double distanceWalked = currentNode.CumulativeDistance;
                            double distanceRemaining = _totalDistance - distanceWalked;

                            DateTime now = DateTime.Now;

                            // Start the timer on the first movement - remember the distance we were
                            // already at (e.g. 2km in, if the hike was started mid-route) so speed
                            // is measured from here, not from the trailhead.
                            if (_isTracking && _trackingStartTime == null && distanceWalked > 50) {
                                _trackingStartTime = now;
                                _distanceAtTrackingStart = distanceWalked;
                            }

                            // Update Distance UI: Elapsed / Remaining
                            TxtDistance.Text = string.Format("Dist: {0:F1} / Rem: {1:F1} km", distanceWalked / 1000.0, distanceRemaining / 1000.0);

                            // Rolling average speed over the last ~15 minutes: keep (time, distance)
                            // samples roughly a minute apart, drop ones older than the window, and
                            // compare the current distance against the oldest sample still in range.
                            double? avgSpeedKmh = UpdateAverageSpeed(now, distanceWalked);

                            // ETA & Speed Calculation
                            if (_trackingStartTime != null && distanceWalked > 50) {
                                TimeSpan elapsed = now - _trackingStartTime.Value;
                                double hoursElapsed = elapsed.TotalHours;

                                // Distance covered SINCE tracking started, not the total distance from
                                // the trailhead - otherwise a mid-route start makes the very first fix
                                // look like "2km covered in ~0s" and the speed/ETA never recovers.
                                double distanceSinceStart = distanceWalked - _distanceAtTrackingStart;
                                double currentSpeedKmh = (distanceSinceStart / 1000.0) / hoursElapsed;

                                if (currentSpeedKmh > 0.5) {
                                    double hoursRemaining = (distanceRemaining / 1000.0) / currentSpeedKmh;
                                    TimeSpan eta = TimeSpan.FromHours(hoursRemaining);

                                    string avgPart = avgSpeedKmh.HasValue ? string.Format("{0:F1}km/h", avgSpeedKmh.Value) : "--";
                                    TxtSpeed.Text = string.Format("Speed: {0:F1}km/h ({1})", currentSpeedKmh, avgPart);

                                    // Update Time UI: Elapsed / Remaining
                                    TxtETA.Text = string.Format("Time: {0:hh\\:mm} / ETA: {1:hh\\:mm}", elapsed, eta);
                                }
                            }

                            // Update Chart Position Indicator
                            if (ElevationCanvas.ActualWidth > 0) {
                                double x = (distanceWalked / _totalDistance) * ElevationCanvas.ActualWidth;
                                double yRatio = (currentNode.Altitude - _minEle) / (_maxEle - _minEle);
                                double y = ElevationCanvas.ActualHeight - (yRatio * ElevationCanvas.ActualHeight);

                                ChartPositionMarker.Visibility = Visibility.Visible;
                                ChartPositionLine.Visibility = Visibility.Visible;

                                Canvas.SetLeft(ChartPositionMarker, x);
                                Canvas.SetTop(ChartPositionMarker, y);

                                ChartPositionLine.X1 = x;
                                ChartPositionLine.Y1 = y;
                                ChartPositionLine.X2 = x;
                                ChartPositionLine.Y2 = ElevationCanvas.ActualHeight;
                            }
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }
        // Keeps a "distance walked at time T" sample roughly once a minute, drops samples older
        // than AverageSpeedWindow, and returns distance-since-oldest-remaining-sample / time-since
        // that sample as the rolling average - so it's always comparing against a point ~15 minutes
        // (or less, while the window is still filling up) in the past rather than the trailhead.
        // Returns null until at least one full sample interval has elapsed.
        private double? UpdateAverageSpeed(DateTime now, double distanceWalked) {
            if (_speedSamples.Count == 0 || (now - _speedSamples[_speedSamples.Count - 1].Key) >= AverageSpeedSampleInterval) {
                _speedSamples.Add(new KeyValuePair<DateTime, double>(now, distanceWalked));
            }

            // Always keep at least one sample so there's a baseline to compare against.
            while (_speedSamples.Count > 1 && (now - _speedSamples[0].Key) > AverageSpeedWindow) {
                _speedSamples.RemoveAt(0);
            }

            KeyValuePair<DateTime, double> baseline = _speedSamples[0];
            double hoursSinceBaseline = (now - baseline.Key).TotalHours;
            if (hoursSinceBaseline <= 0) return null;

            return ((distanceWalked - baseline.Value) / 1000.0) / hoursSinceBaseline;
        }

        private void ElevationCanvas_SizeChanged(object sender, SizeChangedEventArgs e) {
            DrawElevationChart();
        }
        private void ToggleDrawer_Click(object sender, RoutedEventArgs e) {
            if (DrawerContent.Visibility == Visibility.Visible) {
                DrawerContent.Visibility = Visibility.Collapsed;
                ToggleDrawerButton.Content = "▲ Show Stats";
            }
            else {
                DrawerContent.Visibility = Visibility.Visible;
                ToggleDrawerButton.Content = "▼ Hide Stats";

                // Force the chart to redraw in case canvas dimensions changed while hidden
                DrawElevationChart();
            }
        }

        // This method will be called by App.xaml.cs when the app resumes
        public async void ContinueFileOpenPicker(Windows.Storage.StorageFile file) {
            if (file != null) {
                using (var stream = await file.OpenStreamForReadAsync()) {
                    _trackNodes = GpxParser.ParseGpx(stream);
                }

                if (_trackNodes.Count > 0) {
                    _progressTracker.Reset();
                    MapControl.SetTrackData(_trackNodes);
                    MapControl.CenterOnGps(_trackNodes[0].Lat, _trackNodes[0].Lon, 14.0);

                    // ADD THIS LINE: Tells the app to build the elevation graph and calculate totals
                    SetupElevationChart();
                }
            }
        }

        private void ToggleGps_Click(object sender, RoutedEventArgs e) {
            if (!_isTracking) {
                StartLocationUpdates();
                GpsButton.Content = "GPS On";
                _isTracking = true;
            }
            else {
                StopLocationUpdates();
                GpsButton.Content = "GPS Off";
                _isTracking = false;
            }
        }

        private void StartLocationUpdates() {
            try {
                if (_geolocator == null) {
                    _geolocator = new Geolocator {
                        DesiredAccuracy = PositionAccuracy.High,
                        MovementThreshold = 5
                    };
                    _geolocator.PositionChanged += Geolocator_PositionChanged;
                }
            }
            catch (UnauthorizedAccessException) {
                // Gracefully handle the case where the user turned off GPS in system settings
                MessageBox.Show("Location services are disabled. Please turn on GPS in your phone settings.");
                GpsButton.Content = "GPS Off";
                _isTracking = false;
            }
            catch (Exception) {
                MessageBox.Show("Unable to access the GPS device.");
                GpsButton.Content = "GPS Off";
                _isTracking = false;
            }
        }

        private void StopLocationUpdates() {
            if (_geolocator != null) {
                _geolocator.PositionChanged -= Geolocator_PositionChanged;
                _geolocator = null;
            }
        }
        private void SetupElevationChart() {
            if (_trackNodes.Count == 0) return;

            _totalDistance = _trackNodes[_trackNodes.Count - 1].CumulativeDistance;
            _minEle = double.MaxValue;
            _maxEle = double.MinValue;

            double ascent = 0;
            double descent = 0;

            for (int i = 0; i < _trackNodes.Count; i++) {
                var node = _trackNodes[i];

                // Min/Max bounds
                if (node.Altitude < _minEle) _minEle = node.Altitude;
                if (node.Altitude > _maxEle) _maxEle = node.Altitude;

                // Ascent/Descent calculation
                if (i > 0) {
                    double diff = node.Altitude - _trackNodes[i - 1].Altitude;
                    if (diff > 0) ascent += diff;
                    else descent -= diff; // Subtract because diff is negative
                }
            }

            // Pad the graph vertically so lines don't hit the absolute edges
            _minEle -= 10;
            _maxEle += 20;

            // Populate UI Text
            TxtAscent.Text = string.Format("↗ {0:F0} m", ascent);
            TxtDescent.Text = string.Format("↘ {0:F0} m", descent);

            TxtStartEle.Text = string.Format("{0:F0}\nm n. m.", _trackNodes[0].Altitude);
            TxtEndEle.Text = string.Format("{0:F0}\nm n. m.", _trackNodes[_trackNodes.Count - 1].Altitude);

            double thirdDist = _totalDistance / 3.0;
            TxtDist1.Text = string.Format("{0:F1} km", thirdDist / 1000.0);
            TxtDist2.Text = string.Format("{0:F1} km", (thirdDist * 2.0) / 1000.0);
            TxtDist3.Text = string.Format("{0:F1} km", _totalDistance / 1000.0);

            // --- THE FIX: Initialize the real-time stats immediately upon loading ---
            TxtDistance.Text = string.Format("Dist: 0.0 / Rem: {0:F1} km", _totalDistance / 1000.0);
            TxtSpeed.Text = "Speed: 0km/h (--)";
            TxtETA.Text = "Time: 00:00 / ETA: --:--";
            _trackingStartTime = null; // Reset the timer so it starts clean
            _distanceAtTrackingStart = 0;
            _speedSamples.Clear();

            DrawElevationChart();
        }

        private void DrawElevationChart() {
            if (_trackNodes.Count == 0 || ElevationCanvas.ActualWidth == 0) return;

            double width = ElevationCanvas.ActualWidth;
            double height = ElevationCanvas.ActualHeight;

            PointCollection fillPoints = new PointCollection();
            PointCollection linePoints = new PointCollection();

            // Start fill polygon at bottom-left
            fillPoints.Add(new Point(0, height));

            double eleDiff = _maxEle - _minEle;
            if (eleDiff <= 0) eleDiff = 1.0; // Failsafe against division by zero

            foreach (var node in _trackNodes) {
                // Failsafe against division by zero if total track distance is 0
                double distRatio = _totalDistance > 0 ? (node.CumulativeDistance / _totalDistance) : 0;

                double x = distRatio * width;
                double yRatio = (node.Altitude - _minEle) / eleDiff;
                double y = height - (yRatio * height);

                Point pt = new Point(x, y);
                fillPoints.Add(pt);
                linePoints.Add(pt);
            }

            // End fill polygon at bottom-right
            fillPoints.Add(new Point(width, height));

            ElevationFill.Points = fillPoints;
            ElevationLine.Points = linePoints;
        }


    }
}