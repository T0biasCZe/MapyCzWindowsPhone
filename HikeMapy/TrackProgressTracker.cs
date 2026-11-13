using System;
using System.Collections.Generic;

namespace HikeMapy {
    public class TrackProgressTracker {
        private const double ProximityThresholdMeters = 20.0;

        // This is now public so MainPage can read it for the elevation chart
        public int LastPassedIndex { get; private set; } = -1;

        public bool UpdateProgress(List<GpsNode> nodes, double currentLat, double currentLon) {
            if (nodes == null || nodes.Count == 0) return false;

            bool hasChanges = false;
            int closestIndex = -1;
            double minDistance = double.MaxValue;

            int searchStart = Math.Max(0, LastPassedIndex);
            for (int i = searchStart; i < nodes.Count; i++) {
                double dist = CalculateDistance(currentLat, currentLon, nodes[i].Lat, nodes[i].Lon);
                if (dist < minDistance) {
                    minDistance = dist;
                    closestIndex = i;
                }
            }

            if (closestIndex > LastPassedIndex && minDistance <= ProximityThresholdMeters) {
                for (int i = 0; i <= closestIndex; i++) {
                    var node = nodes[i];
                    if (node.ColorArgb != GpxParser.PassedColor) {
                        node.ColorArgb = GpxParser.PassedColor;
                        nodes[i] = node;
                        hasChanges = true;
                    }
                }
                LastPassedIndex = closestIndex;
            }

            return hasChanges;
        }

        private double CalculateDistance(double lat1, double lon1, double lat2, double lon2) {
            double r = 6371000;
            double dLat = (lat2 - lat1) * Math.PI / 180.0;
            double dLon = (lon2 - lon1) * Math.PI / 180.0;

            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                       Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return r * c;
        }

        public void Reset() {
            LastPassedIndex = -1;
        }
    }
}