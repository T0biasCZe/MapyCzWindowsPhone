using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml.Linq;

namespace HikeMapy {
    public static class GpxParser {
        public static readonly int ActiveColor = unchecked((int)0xFF0066FF);
        public static readonly int PassedColor = unchecked((int)0xFF888888);

        public static List<GpsNode> ParseGpx(Stream gpxStream) {
            List<GpsNode> nodes = new List<GpsNode>();
            XDocument doc = XDocument.Load(gpxStream);
            XNamespace ns = doc.Root.Name.Namespace;

            var trkpts = doc.Descendants(ns + "trkpt");
            double totalDistance = 0;
            GpsNode? previousNode = null;

            foreach (var pt in trkpts) {
                var latAttr = pt.Attribute("lat");
                var lonAttr = pt.Attribute("lon");
                var eleNode = pt.Element(ns + "ele");

                if (latAttr != null && lonAttr != null) {
                    double lat = double.Parse(latAttr.Value, CultureInfo.InvariantCulture);
                    double lon = double.Parse(lonAttr.Value, CultureInfo.InvariantCulture);

                    double altitude = 0;
                    if (eleNode != null) {
                        double.TryParse(eleNode.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out altitude);
                    }

                    if (previousNode.HasValue) {
                        totalDistance += CalculateDistance(previousNode.Value.Lat, previousNode.Value.Lon, lat, lon);
                    }

                    var node = new GpsNode {
                        Lat = lat,
                        Lon = lon,
                        Altitude = altitude,
                        CumulativeDistance = totalDistance,
                        Importance = 1.0,
                        ColorArgb = ActiveColor
                    };

                    nodes.Add(node);
                    previousNode = node;
                }
            }

            return nodes;
        }

        public static double CalculateDistance(double lat1, double lon1, double lat2, double lon2) {
            double r = 6371000;
            double dLat = (lat2 - lat1) * Math.PI / 180.0;
            double dLon = (lon2 - lon1) * Math.PI / 180.0;

            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                       Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

            // CRITICAL FIX: Clamp 'a' to prevent NaN square roots on identical GPS coordinates
            a = Math.Max(0.0, Math.Min(1.0, a));

            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return r * c;
        }
    }
}