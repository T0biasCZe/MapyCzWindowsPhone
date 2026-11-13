using System;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>The fixed draw order. Layers are sorted by pass, then by <see cref="IRenderLayer.Order"/>.</summary>
    internal enum LayerPass
    {
        /// <summary>Opaque ground: depth test and write.</summary>
        Terrain = 0,
        /// <summary>Opaque 3D objects standing on it (models, buildings, lift pylons): depth test and write, before anything transparent.</summary>
        Opaque3D = 1,
        /// <summary>Things laid on the ground (POI lines, routes, tracks): alpha blended, depth tested, no write.</summary>
        Overlay = 2,
        /// <summary>Camera-facing icons and labels (POIs, summits, GPS marker, pins): alpha blended, depth tested, no write.</summary>
        Billboard = 3,
        /// <summary>Map text: screen space, no depth, always last.</summary>
        Text = 4,
    }

    /// <summary>
    /// One thing the 3D map draws. A layer owns its shaders, buffers and GPU state and draws itself; the renderer only
    /// owns the device, the frame and the order. A new feature (route, GPS marker, a 3D model, buildings, lifts) is a
    /// new layer added with <c>TerrainRenderer.AddLayer</c>; nothing else in the renderer changes.
    ///
    /// Rules: <see cref="Update"/> does the CPU work for the frame (no draw calls except small uploads) and is called for
    /// every layer, enabled or not, in the order the layers were added, before any layer draws (so a layer that depends on
    /// another's per-frame result is added after it, and a disabled layer clears what it published); <see cref="Draw"/>
    /// is called for enabled layers only, in pass order, sets every pipeline state it needs and does not allocate; both
    /// return at once when there is nothing to do. Data arrives from worker threads as immutable snapshots that the layer
    /// swaps in during Update.
    /// </summary>
    internal interface IRenderLayer : IDisposable
    {
        string Name { get; }
        LayerPass Pass { get; }
        /// <summary>Within a pass, lower is drawn first.</summary>
        int Order { get; }
        bool Enabled { get; set; }
        /// <summary>Still loading or settling: the page must keep its full frame rate.</summary>
        bool Busy { get; }

        /// <summary>A scene was set (after the previous one was released). Create what depends on the coordinate frame.</summary>
        void SetScene(SceneInfo scene);
        /// <summary>The scene goes away (new scene, or the renderer is disposed): free everything that came from it.</summary>
        void ReleaseScene();
        /// <summary>The map style changed: drop whatever was drawn from the old style and start again.</summary>
        void OnMapReloaded();

        void Update(FrameInfo frame);
        void Draw(GpuContext gpu, FrameInfo frame);

        /// <summary>One line for the debug status (empty when there is nothing to say).</summary>
        string Describe();
    }

    /// <summary>No-op defaults, so a layer overrides only what it uses.</summary>
    internal abstract class RenderLayerBase : IRenderLayer
    {
        public abstract string Name { get; }
        public abstract LayerPass Pass { get; }
        public virtual int Order { get { return 0; } }
        public bool Enabled { get; set; } = true;
        public virtual bool Busy { get { return false; } }

        public virtual void SetScene(SceneInfo scene) { }
        public virtual void ReleaseScene() { }
        public virtual void OnMapReloaded() { }
        public virtual void Update(FrameInfo frame) { }
        public abstract void Draw(GpuContext gpu, FrameInfo frame);
        public virtual string Describe() { return ""; }
        public virtual void Dispose() { }
    }
}
