using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Stage 0 module contract - see br4-research/PHONE-APP-PLAN.md "The module contract".
    /// Trimmed to what RendererModule (the only module that exists so far) actually needs;
    /// grow this alongside real modules, not ahead of them.
    /// </summary>
    public interface IMapModule
    {
        /// <summary>Stable identifier. Namespaces this module's log lines. Never shown to the user.</summary>
        string Id { get; }

        /// <summary>Called once, in registration order, before the first view update.
        /// Grab services here; do NOT start network/render work here - wait for OnViewChanged.</summary>
        void Initialize(IModuleContext context);

        /// <summary>The map moved: pan, zoom or size. Called on the UI thread - return fast,
        /// defer real work to context.Background.</summary>
        void OnViewChanged(MapViewState view);
    }

    /// <summary>Contributes a visual layer to the map. Band decides paint order; the host
    /// (MapView) owns actually placing CreateLayerVisual()'s result in the right band
    /// container - a module never sees or sets its own z-index.</summary>
    public interface IMapOverlay
    {
        MapLayerBand Band { get; }
        object CreateLayerVisual(); // host casts to UIElement, keeps this interface UI-free
    }

    /// <summary>See PHONE-APP-PLAN.md "Layer bands" - never assign a raw z-index, declare a band.</summary>
    public enum MapLayerBand
    {
        BaseTiles = 0,
        Terrain = 1,
        MapOverlay = 2,
        CurvedLabels = 3,
        PointLabels = 4,
        PoiIcons = 5,
        Markers = 6,
        Interaction = 7,
        Chrome = 8,
    }

    /// <summary>Immutable snapshot pushed to every module on pan/zoom/resize. CenterX/CenterY
    /// are normalized Web Mercator (0..1), same convention as the desktop TestApp's
    /// _centerX/_centerY - see MainWindow.xaml.cs's CenterOnGps.</summary>
    public struct MapViewState
    {
        public int Zoom;
        public double CenterX;
        public double CenterY;
        public double ViewportWidth;
        public double ViewportHeight;

        /// <summary>Clockwise map heading in degrees, 0 = north-up. See
        /// br4-research/PHONE-ROTATION-PLAN.md Design §1. Stage 1: plumbing only, always 0
        /// until Stage 5 wires the gesture (Stage 2's debug buttons set it before that).</summary>
        public double RotationDegrees;

        /// <summary>PHONE-TILE-SCALE-PLAN.md - re-render each tile's vector content at a
        /// bigger pixel budget (1.0/1.5/2.0) instead of just DPI-stretching 256px tiles, so
        /// text/roads/icons come out crisper AND physically bigger on the 4.5" screen.
        /// Multiplies MapViewTransform.TileSize everywhere a module computes a position/grid/
        /// buffer size from it - TileSize itself stays the fixed 256 addressing unit.</summary>
        public double TileRenderScale;

        /// <summary>Raw pixels per view pixel (DisplayInformation.RawPixelsPerViewPixel), >= 1.
        ///
        /// Every other field here, and every coordinate a module works in, is in PHYSICAL pixels -
        /// MapView feeds `ActualWidth * _displayScale` into SetViewportSize and compensates with a
        /// 1/_displayScale ScaleTransform on BandRoot. But values that come out of XAML layout
        /// (a SizeChanged's NewSize, a control's Height) are in DIPs, so anything mixing the two
        /// needs this to convert.
        ///
        /// Added 2026-09-12 for a real on-device bug: BottomPanelHeightChanged publishes a panel
        /// height straight from XAML layout (DIPs), and GpsButtonModule subtracted it from
        /// ViewportHeight (physical px). At scale 1.6 a 76-DIP nav panel shifted the button up by
        /// 76px instead of ~122px - about one button-height short, leaving it hidden behind the
        /// very panel it was trying to clear.</summary>
        public double DisplayScale;
    }

    /// <summary>Pull-based read of the same state OnViewChanged pushes - for a module that
    /// needs "where are we right now" outside of a view-changed callback (e.g. answering a tap).</summary>
    public interface IMapViewTransform
    {
        MapViewState Current { get; }
    }

    /// <summary>The only thing a module is given. No platform type appears in this file -
    /// see PHONE-APP-PLAN.md "A module never touches a platform type directly".</summary>
    public interface IModuleContext
    {
        /// <summary>The map's picture: what a module may draw on it (markers, lines) and ask it (what is under a tap).</summary>
        IMapScene Scene { get; }
        IMapViewTransform View { get; }
        IBackgroundRunner Background { get; }
        IDispatcher Ui { get; }
        ILog Log { get; }
        IModuleBus Bus { get; }
    }

    /// <summary>What a module can do with the map itself. No renderer or platform type appears here: overlays are plain data
    /// (sprites, marker sets, line sets) that the renderer's marker and line layers draw, and picking works in physical screen pixels.</summary>
    public interface IMapScene
    {
        /// <summary>Define sprites, set or remove marker sets and line sets by name; the map redraws them. UI thread only.</summary>
        MapyCzWpClientRT.Terrain3D.OverlayModel Overlays { get; }

        /// <summary>Everything tappable within <paramref name="radiusPx"/> of a point (physical screen pixels), nearest first: POIs,
        /// summits and tappable markers (<see cref="MapyCzWpClientRT.Terrain3D.TerrainPickInfo.Source"/> "marker:" + set name).</summary>
        System.Collections.Generic.IList<MapyCzWpClientRT.Terrain3D.TerrainPickInfo> PickAll(double screenXPx, double screenYPx, double radiusPx);
    }

    /// <summary>HANDOFF invariant #1, promoted to a type - see PHONE-APP-PLAN.md "Threading rule".
    /// Raw Task.Run is banned in modules specifically because an exception escaping it is
    /// silently discarded and leaves an in-flight flag stuck true; this exists to make that
    /// mistake structurally hard to make.</summary>
    public interface IBackgroundRunner
    {
        void Run(string what, Action body, Action<Exception> onFailure);
    }

    /// <summary>Marshal to the UI thread. Wraps CoreDispatcher on this host - see Platform/PhoneDispatcher.cs.</summary>
    public interface IDispatcher
    {
        void RunOnUiThread(Action action);
    }

    public interface ILog
    {
        void Info(string moduleId, string message);
        void Error(string moduleId, string message, Exception ex);
    }
}
