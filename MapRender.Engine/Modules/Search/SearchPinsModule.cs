using System;
using System.Collections.Generic;
using MapRender.Search;
using MapyCzWpClientRT.Core;
using MapyCzWpClientRT.Platform;
using MapyCzWpClientRT.Terrain3D;

namespace MapyCzWpClientRT.Modules.Search
{
    /// <summary>
    /// The map-space half of search (PHONE-SEARCH-UI-PLAN.md): numbered balloons for the drawer's results, collapsing to just the selected
    /// one for the card. Reacts only to SearchResultsChanged / SearchSelectionChanged / SearchCleared, published by Controls/SearchPanel,
    /// and draws as the "search" marker set of the map; a tap on a balloon publishes the selection back (the panel then shows that card).
    /// </summary>
    public sealed class SearchPinsModule : IMapModule, IMapTapTarget
    {
        public string Id => "SearchPins";

        /// <summary>Above POI icons (50): a search pin wins a tap over a POI icon under it.</summary>
        public int TapPriority => 60;

        private const string SetName = "search";

        // Balloon PNGs (Assets/Baloons/) - the same asset family the original mapy.cz client uses for its pins. The anchor is NOT the image
        // centre: the balloon's tip, near the bottom, is the real map position. BalloonRedNormal.png is 67x106 with anchor (33,92); the selected
        // variant (91x152) has no separately measured anchor, so it is the normal one's anchor fraction scaled to its own size.
        private const string NormalSprite = "pin", SelectedSprite = "pin-selected";
        private const float NormalAnchorX = 33, NormalAnchorY = 92;
        private const float SelectedAnchorX = 91f * (NormalAnchorX / 67f), SelectedAnchorY = 152f * (NormalAnchorY / 106f);

        private IModuleContext _context;
        private List<SearchResultItem> _results = new List<SearchResultItem>();
        private int _selectedIndex = -1;

        public void Initialize(IModuleContext context)
        {
            _context = context;
            OverlayModel overlays = context.Scene.Overlays;
            var ignored1 = AssetImages.DefineSpriteAsync(overlays, NormalSprite, "ms-appx:///Assets/Baloons/BalloonRedNormal.png", NormalAnchorX, NormalAnchorY);
            var ignored2 = AssetImages.DefineSpriteAsync(overlays, SelectedSprite, "ms-appx:///Assets/Baloons/BalloonRedNormalSelected.png", SelectedAnchorX, SelectedAnchorY);

            context.Bus.Subscribe<SearchResultsChanged>(msg =>
            {
                _results = msg.Results ?? new List<SearchResultItem>();
                _selectedIndex = -1;        // a fresh result set always starts showing every pin
                Rebuild();
            });

            // Bidirectional (see SearchSelectionChanged): applied without publishing back - TryHandleTap is the only place this module publishes one.
            context.Bus.Subscribe<SearchSelectionChanged>(msg =>
            {
                _selectedIndex = msg.Index;
                Rebuild();
            });

            context.Bus.Subscribe<SearchCleared>(_ =>
            {
                _results = new List<SearchResultItem>();
                _selectedIndex = -1;
                Rebuild();
            });
        }

        public void OnViewChanged(MapViewState view) { }

        /// <summary>Which pins exist: every result, or just the selected one.</summary>
        private void Rebuild()
        {
            OverlayModel overlays = _context.Scene.Overlays;
            if (_results.Count == 0) { overlays.RemoveMarkers(SetName); return; }

            var markers = new List<MapMarker>();
            if (_selectedIndex >= 0 && _selectedIndex < _results.Count)
                markers.Add(Pin(_selectedIndex, true));
            else
                for (int i = 0; i < _results.Count; i++) markers.Add(Pin(i, false));
            overlays.SetMarkers(SetName, markers);
        }

        private MapMarker Pin(int index, bool selected)
        {
            return new MapMarker
            {
                Texture = selected ? SelectedSprite : NormalSprite,
                Lat = _results[index].Lat,
                Lon = _results[index].Lon,
                Tappable = true,
                Id = index,
                LiftMeters = 2f,
            };
        }

        // ----- IMapTapTarget -----

        /// <summary>The nearest search pin under the finger; publishes SearchSelectionChanged, which Controls/SearchPanel turns into the matching card.</summary>
        public bool TryHandleTap(MapTapContext tap)
        {
            if (_results.Count == 0) return false;
            foreach (TerrainPickInfo info in _context.Scene.PickAll(tap.ScreenX, tap.ScreenY, tap.SlopPixels))
            {
                if (info.Source != "marker:" + SetName) continue;
                _context.Bus.Publish(new SearchSelectionChanged { Index = (int)info.PoiId });
                return true;
            }
            return false;
        }
    }
}
