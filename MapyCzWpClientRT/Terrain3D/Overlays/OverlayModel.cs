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
        /// <summary>Not drawn while a 3D model stands within a few metres of it (the GPS dot under the vehicle that stands for the user).</summary>
        public bool HideUnderModel;
    }

    /// <summary>A 3D mesh for <see cref="MapModel"/>s: a triangle list in metres, y up, the model's front along +z, standing on y = 0.
    /// <see cref="Vertices"/> has 12 floats per vertex (x y z, normal xyz, u v, r g b texMix: texMix 1 = the texture, 0 = the colour);
    /// <see cref="Textures"/> names the sprites (defined with <see cref="OverlayModel.DefineTexture"/>, the same pool as marker sprites) the
    /// <see cref="Submeshes"/> draw with: the index list is cut into runs, each with its own texture.
    /// A skinned (animated) mesh also has up to 4 bones per vertex and one 3x4 skinning matrix per bone per animation frame.</summary>
    public sealed class MapMesh
    {
        public const int FloatsPerVertex = 12;
        public string Id;
        public string[] Textures;
        /// <summary>3 ints per run of the index list: first index, index count, texture slot (into <see cref="Textures"/>) in the low byte, and above it (>> 8) how opaque the run is in percent (0 = fully opaque; 1..99 = see-through, drawn after the opaque runs, blended).</summary>
        public int[] Submeshes;
        public float[] Vertices;
        public ushort[] Indices;
        /// <summary>4 bone indices and 4 weights (0..255, sum 255) per vertex; null when the mesh is not skinned.</summary>
        public byte[] BoneIndices, BoneWeights;
        public int BoneCount, FrameCount;
        public float FramesPerSecond;
        /// <summary>FrameCount * BoneCount * 12 floats: row-major 3x4 matrices.</summary>
        public float[] FrameMatrices;
        /// <summary>The model's real length, for the minimum on-screen size.</summary>
        public float LengthMeters;
    }

    /// <summary>One 3D model standing on the map: a vehicle, later a building or a lift car. Real size (times <see cref="Scale"/>), but never
    /// shorter than <see cref="MinLengthPx"/> on screen. Drawn in the perspective view only.</summary>
    public sealed class MapModel
    {
        public string Mesh;
        public double Lat, Lon;
        /// <summary>Degrees clockwise from north that the model's front points to.</summary>
        public float HeadingDegrees;
        public float Scale = 1f;
        public float MinLengthPx = 56f;
        /// <summary>Lift above the ground, metres.</summary>
        public float LiftMeters;
        /// <summary>Plays the mesh's animation (a walking figure that is moving); false holds its first frame.</summary>
        public bool Animate;
        /// <summary>How fast the model is moving, m/s: what makes the reflections in its glass and paint slide past (0 = standing; they then only drift slowly).
        /// Only meaningful for a model with reflecting materials.</summary>
        public float ReflectionSpeedMps;
        /// <summary>Further copies of the same mesh coupled behind this one, each following the path the model has travelled (a train made of one
        /// model: the cars are turned round, back to back, and each is placed one length behind the previous along <see cref="TrailLat"/>/<see cref="TrailLon"/>,
        /// so they turn corners separately). Their size, including the minimum on screen, is the model's own.</summary>
        public int Trailers;
        /// <summary>The trailers face the other way (the model is a driving car: the cars behind stand back to back with it).</summary>
        public bool TrailersReversed;
        /// <summary>The path the model has come along, newest first, starting at its own position (degrees).</summary>
        public double[] TrailLat, TrailLon;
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
        /// <summary>When set, a tap near the line resolves to this (the POI a lift line belongs to).</summary>
        public TerrainPickInfo Pick;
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
        private readonly Dictionary<string, MapMesh> _meshes = new Dictionary<string, MapMesh>();
        private readonly List<string> _modelOrder = new List<string>();
        private readonly Dictionary<string, List<MapModel>> _models = new Dictionary<string, List<MapModel>>();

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

        public void DefineMesh(MapMesh mesh) { _meshes[mesh.Id] = mesh; }
        public bool TryGetMesh(string id, out MapMesh mesh) { return _meshes.TryGetValue(id, out mesh); }

        public void SetModels(string set, List<MapModel> models)
        {
            if (!_models.ContainsKey(set)) _modelOrder.Add(set);
            _models[set] = models ?? new List<MapModel>();
            UpdateAnimationActive();
        }

        public void RemoveModels(string set)
        {
            if (_models.Remove(set)) _modelOrder.Remove(set);
            UpdateAnimationActive();
        }

        /// <summary>A model is playing an animation: the map must keep drawing at the full frame rate even with no touch input.</summary>
        public bool AnimationActive { get; private set; }

        private void UpdateAnimationActive()
        {
            bool active = false;
            foreach (List<MapModel> list in _models.Values) foreach (MapModel m in list) if (m.Animate || m.ReflectionSpeedMps > 0.5f) active = true;
            AnimationActive = active;
        }

        /// <summary>Model sets in drawing order.</summary>
        public IEnumerable<KeyValuePair<string, List<MapModel>>> ModelSets
        {
            get { foreach (string id in _modelOrder) yield return new KeyValuePair<string, List<MapModel>>(id, _models[id]); }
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
