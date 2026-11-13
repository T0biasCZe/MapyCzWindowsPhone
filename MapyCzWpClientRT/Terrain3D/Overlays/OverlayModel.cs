using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>A sprite for markers: ARGB pixels (straight alpha) and the pixel inside it that sits on the marker's position.</summary>
    public sealed class OverlayTexture
    {
        public string Id;
        public int Width, Height;
        public int[] Argb;
        /// <summary>The position pixel, counted from the image's top-left corner (e.g. the middle of a dot, the tip of a pin).</summary>
        public float AnchorX, AnchorY;
    }

    /// <summary>One sprite standing on the map at a lat/lon. Sizes are physical pixels, like the POI icons.</summary>
    public sealed class MapMarker
    {
        public string Texture;
        public double Lat, Lon;
        /// <summary>Screen rotation about the anchor, degrees clockwise (heading arrows). The map's own rotation is not applied.</summary>
        public float Rotation;
        public float Scale = 1f;
        /// <summary>Lift above the ground, metres.</summary>
        public float LiftMeters = 0.5f;
        /// <summary>When set, a tap near the marker resolves to it (<see cref="TerrainPickInfo.Source"/> = "marker:" + set, PoiId = Id).</summary>
        public bool Tappable;
        public long Id;
        public string Title;
    }

    /// <summary>A line laid on the ground: a ribbon of constant screen width, with an optional casing under it. Given either as
    /// lat/lon (<see cref="Lat"/>/<see cref="Lon"/>) or, by layers that already work in the renderer's frame, as local metres
    /// (<see cref="X"/>/<see cref="Z"/>). Colours are 0..1 straight alpha.</summary>
    public sealed class MapLine
    {
        public double[] Lat, Lon;
        public double[] X, Z;
        public float Width = 4f;
        public float R, G, B, A = 1f;
        public float CasingWidth;
        public float CasingR, CasingG, CasingB, CasingA = 1f;

        // Filled in by the line layer (cache): positions in the renderer's frame, heights re-read now and then.
        internal double[] LocalX, LocalZ;
        internal float[] LocalY;
        internal bool Placed;
        internal object LocalScene;      // the scene whose frame LocalX/LocalZ are in
    }

    /// <summary>
    /// Everything the host app wants drawn on the map besides the map itself, as plain data: sprites, marker sets and line sets, by name.
    /// Owned by the map control (not the renderer), so it survives the renderer being recreated (rotation, resize); the marker and
    /// line layers read it every frame and redraw when <see cref="Version"/> changes. UI thread only.
    ///
    /// Sets are drawn in the order they were first created; a module that owns a set replaces it wholesale with SetMarkers / SetLines
    /// and removes it with Remove.
    /// </summary>
    public sealed class OverlayModel
    {
        private readonly Dictionary<string, OverlayTexture> _textures = new Dictionary<string, OverlayTexture>();
        private readonly List<string> _markerOrder = new List<string>();
        private readonly Dictionary<string, List<MapMarker>> _markers = new Dictionary<string, List<MapMarker>>();
        private readonly List<string> _lineOrder = new List<string>();
        private readonly Dictionary<string, List<MapLine>> _lines = new Dictionary<string, List<MapLine>>();

        /// <summary>Changes whenever a line set changes (the line layer rebuilds its ribbons then). Markers are read fresh every frame and need no version.</summary>
        public int LineVersion { get; private set; }

        public void DefineTexture(OverlayTexture texture)
        {
            _textures[texture.Id] = texture;
        }

        public bool TryGetTexture(string id, out OverlayTexture texture) { return _textures.TryGetValue(id, out texture); }
        public IEnumerable<OverlayTexture> Textures { get { return _textures.Values; } }

        public void SetMarkers(string set, List<MapMarker> markers)
        {
            if (!_markers.ContainsKey(set)) _markerOrder.Add(set);
            _markers[set] = markers ?? new List<MapMarker>();
        }

        public void SetLines(string set, List<MapLine> lines)
        {
            if (!_lines.ContainsKey(set)) _lineOrder.Add(set);
            _lines[set] = lines ?? new List<MapLine>();
            LineVersion++;
        }

        public void RemoveMarkers(string set)
        {
            if (_markers.Remove(set)) _markerOrder.Remove(set);
        }

        public void RemoveLines(string set)
        {
            if (_lines.Remove(set)) { _lineOrder.Remove(set); LineVersion++; }
        }

        /// <summary>Marker sets in drawing order.</summary>
        public IEnumerable<KeyValuePair<string, List<MapMarker>>> MarkerSets
        {
            get { foreach (string id in _markerOrder) yield return new KeyValuePair<string, List<MapMarker>>(id, _markers[id]); }
        }

        /// <summary>Line sets in drawing order.</summary>
        public IEnumerable<KeyValuePair<string, List<MapLine>>> LineSets
        {
            get { foreach (string id in _lineOrder) yield return new KeyValuePair<string, List<MapLine>>(id, _lines[id]); }
        }
    }
}
