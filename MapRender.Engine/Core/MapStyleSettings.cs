using Windows.Storage;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Core
{
    /// <summary>One selectable map style: the style file, the tile cache key suffix, the POI set.</summary>
    public sealed class MapStyleInfo
    {
        public string Id;                   // as in the server's stylesets/sets.xml: "tourist", "winter"
        public string NameCs, NameEn;       // shown in the layers panel
        public string ThumbnailUri;         // ms-appx:///Assets/icons/...
        /// <summary>Appended to the rendered-tile and POI cache keys; empty for the original (tourist) style so
        /// its existing caches stay valid. One letter, no underscore (cache keys are split at the last '_').</summary>
        public string Suffix;
        public int PoiMapsetId;             // /poiagg mapsetId: the server's poiSets value for the style
        public string FileName;             // the style file in the package: Assets/MapData/<FileName>
        /// <summary>The vector tile revision the style was written for (the <source url=".../tiles/NN/"> of the style file): type ids differ between
        /// revisions, so a style drawn from another revision loses most roads and all text. Revision 19 is identical in structure to the "17" the
        /// tourist style file names.</summary>
        public string TileRevision;
        /// <summary>The fewest map texels per screen pixel the texture level may have before the next coarser level takes over (the level in use then has between this and
        /// twice this). Lower = coarser levels sooner, which looks softer and draws the style's widths larger (the winter ski runs are fat in a coarse level); higher =
        /// the finer level is kept longer, so it is crisper but a little smaller than the style's nominal size just before the switch.</summary>
        public double TexelTarget = 0.71;

        public string Name { get { return Loc.S("MapStyle_" + Id, NameCs); } }
    }

    /// <summary>
    /// Which map style is drawn. Stored in ApplicationData.LocalSettings like the other map settings. Every style ships in the
    /// package (Assets/MapData/, copied from the server's styles/19/108/map/), so choosing one needs no network. Everything keyed on the style (rendered
    /// tile cache, POI blocks) carries <see cref="MapStyleInfo.Suffix"/>; objects that outlive a switch (tile
    /// streamers) keep the MapStyleInfo they were created with instead of re-reading this.
    /// </summary>
    public static class MapStyleSettings
    {
        private const string Key = "MapStyleId";

        public static readonly MapStyleInfo Tourist = new MapStyleInfo
        {
            Id = "tourist", NameCs = "Turistická", NameEn = "Outdoor",
            ThumbnailUri = "ms-appx:///Assets/icons/style_tourist.png",
            Suffix = "", PoiMapsetId = 3, FileName = "style.xml", TileRevision = "19",
        };

        public static readonly MapStyleInfo Winter = new MapStyleInfo
        {
            Id = "winter", NameCs = "Zimní", NameEn = "Winter",
            ThumbnailUri = "ms-appx:///Assets/icons/style_winter.png",
            Suffix = "v", PoiMapsetId = 7, FileName = "map_winter.xml", TileRevision = "30", TexelTarget = 1.0,
        };

        /// <summary>The styles the app can draw, in the order of the layers panel.</summary>
        public static readonly MapStyleInfo[] All = { Tourist, Winter };

        public static MapStyleInfo Get(string id)
        {
            foreach (MapStyleInfo s in All) if (s.Id == id) return s;
            return Tourist;
        }

        /// <summary>The selected style; the tourist one when the saved choice is unknown.</summary>
        public static MapStyleInfo Current
        {
            get
            {
                object stored;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) || !(stored is string)) return Tourist;
                return Get((string)stored);
            }
        }

        public static void SetCurrent(MapStyleInfo style)
        {
            ApplicationData.Current.LocalSettings.Values[Key] = style.Id;
        }
    }
}
