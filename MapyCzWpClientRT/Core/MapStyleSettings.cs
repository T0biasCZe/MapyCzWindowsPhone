using System;
using System.Collections.Generic;
using System.IO;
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
        public string FileName;             // style file in LocalFolder\Styles (null = bundled style.xml)
        public string Url;                  // where the style file comes from (null = bundled)

        public string Name { get { return Loc.S("MapStyle_" + Id, NameCs); } }
    }

    /// <summary>
    /// Which map style is drawn. Stored in ApplicationData.LocalSettings like the other map settings. The tourist style
    /// ships in the package; others are downloaded the first time they are chosen (EnsureInstalled) and kept in
    /// LocalFolder, so a style that cannot be fetched is never selected. Everything keyed on the style (rendered
    /// tile cache, POI blocks) carries <see cref="MapStyleInfo.Suffix"/>; objects that outlive a switch (tile
    /// streamers) keep the MapStyleInfo they were created with instead of re-reading this.
    /// </summary>
    public static class MapStyleSettings
    {
        private const string Key = "MapStyleId";
        private const string StylesFolder = "Styles";
        private const string BaseUrl = "https://vectmap.mapy.cz/wasm/styles/19/108/map/";

        public static readonly MapStyleInfo Tourist = new MapStyleInfo
        {
            Id = "tourist", NameCs = "Turistická", NameEn = "Outdoor",
            ThumbnailUri = "ms-appx:///Assets/icons/style_tourist.png",
            Suffix = "", PoiMapsetId = 3, FileName = null, Url = null,
        };

        public static readonly MapStyleInfo Winter = new MapStyleInfo
        {
            Id = "winter", NameCs = "Zimní", NameEn = "Winter",
            ThumbnailUri = "ms-appx:///Assets/icons/style_winter.png",
            Suffix = "w", PoiMapsetId = 7, FileName = "map_winter.xml", Url = BaseUrl + "map_winter.xml",
        };

        /// <summary>The styles the app can draw, in the order of the layers panel.</summary>
        public static readonly MapStyleInfo[] All = { Tourist, Winter };

        private static readonly object _lock = new object();
        private static readonly HashSet<string> _installed = new HashSet<string>();

        public static MapStyleInfo Get(string id)
        {
            foreach (MapStyleInfo s in All) if (s.Id == id) return s;
            return Tourist;
        }

        /// <summary>The selected style; the tourist one when the saved choice is unknown or its file is gone.</summary>
        public static MapStyleInfo Current
        {
            get
            {
                object stored;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) || !(stored is string)) return Tourist;
                MapStyleInfo s = Get((string)stored);
                return IsInstalled(s) ? s : Tourist;
            }
        }

        public static void SetCurrent(MapStyleInfo style)
        {
            ApplicationData.Current.LocalSettings.Values[Key] = style.Id;
        }

        public static bool IsInstalled(MapStyleInfo style)
        {
            if (style.FileName == null) return true;
            lock (_lock) if (_installed.Contains(style.Id)) return true;
            byte[] bytes = ReadInstalled(style);
            if (bytes == null) return false;
            lock (_lock) _installed.Add(style.Id);
            return true;
        }

        /// <summary>The style file's bytes from LocalFolder, or null when it has not been downloaded.</summary>
        public static byte[] ReadInstalled(MapStyleInfo style)
        {
            if (style.FileName == null) return null;
            try
            {
                StorageFolder folder = ApplicationData.Current.LocalFolder.CreateFolderAsync(StylesFolder, CreationCollisionOption.OpenIfExists).AsTask().Result;
                StorageFile file = folder.GetFileAsync(style.FileName).AsTask().Result;
                using (var stream = file.OpenReadAsync().AsTask().Result)
                using (var reader = new BinaryReader(stream.AsStreamForRead()))
                    return reader.ReadBytes((int)stream.Size);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Downloads the style file unless it is already there. Blocking: call from a background thread.
        /// Returns false when it could not be fetched (nothing is changed then).</summary>
        public static bool EnsureInstalled(MapStyleInfo style)
        {
            if (IsInstalled(style)) return true;
            try
            {
                byte[] bytes = MapyHttpClient.GetBytes(style.Url);
                // A style file is a few MB of XML starting with "<map"; anything else is an error page.
                if (bytes == null || bytes.Length < 100000 || bytes[0] != (byte)'<') return false;
                StorageFolder folder = ApplicationData.Current.LocalFolder.CreateFolderAsync(StylesFolder, CreationCollisionOption.OpenIfExists).AsTask().Result;
                StorageFile file = folder.CreateFileAsync(style.FileName, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                using (var stream = file.OpenAsync(FileAccessMode.ReadWrite).AsTask().Result)
                using (var writer = new BinaryWriter(stream.AsStreamForWrite()))
                {
                    writer.Write(bytes);
                    writer.Flush();
                }
                lock (_lock) _installed.Add(style.Id);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[MapStyleSettings] style download failed: " + ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }
    }
}
