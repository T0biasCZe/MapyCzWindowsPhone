using System;
using System.Collections.Generic;
using Br4Decoder;

namespace MapRender.Poi
{
    /// <summary>One POI decoded out of a poi/online/v7 tile, already in GLOBAL map-pixel space
    /// for a chosen display zoom - the same space MainWindow's label pass works in.</summary>
    public sealed class PoiFeature
    {
        /// <summary>Point type from poi_multiset.xml's mapping: 1 = point, 2 = paid (marker with
        /// shadow), 8 = paid (custom icon), 9 = point with rotation. Line/polygon POI types
        /// (3-7, 10-13) are not point features and are not returned.</summary>
        public long PointType;

        /// <summary>Global map pixel X at the requested display zoom.</summary>
        public double GlobalX;
        /// <summary>Global map pixel Y at the requested display zoom.</summary>
        public double GlobalY;

        /// <summary>The POI category id - the key into PoiIconCatalog (poitype[].id). This is
        /// resolvePoiIcon's input.</summary>
        public long TypeId;

        /// <summary>Localized name. Only used for tap/detail UI: poi_multiset.xml declares no
        /// textsymbolizer at all, so mapy.cz does NOT draw POI names from the tile.</summary>
        public string Name;

        /// <summary>Per-POI branded image list, "size;url" repeated at 20/40/80px, or null. Real
        /// examples: Kaufland, TQM. Precedence over the category icon is not yet decided - see
        /// RENDERER-PLAN.md Stage C step 6.</summary>
        public string BrandedImages;

        /// <summary>Stable per-POI database id - good enough to key a collision identity on.</summary>
        public ulong PoiId;
    }

    /// <summary>
    /// Reads the point POIs out of one poi/online/v7 .br4 tile.
    ///
    /// Attribute hashes, all confirmed against real tiles with Br4Decoder.exe poidump (see
    /// RENDERER-PLAN.md 6d.6 items 8-10):
    ///   1923555355  localized string  the name
    ///   2014561120  Int64             the POI typeId - resolvePoiIcon's input
    ///   1827778371  string            "size;url" branded-image list (optional)
    ///   3607263080  UInt64            POI database id
    ///   3121074024  UInt64            display-zoom bitmask - observed as exactly 2^(dataZoom+1)
    ///                                 on every real tile checked (2^12 on the z11 grid, 2^15 on
    ///                                 the z14 grid), i.e. the server already ships one tile per
    ///                                 display zoom and pre-filters. Nothing to filter on here.
    /// </summary>
    public static class PoiTileReader
    {
        public const uint AttrName = 1923555355;
        public const uint AttrTypeId = 2014561120;
        public const uint AttrBrandedImages = 1827778371;
        public const uint AttrPoiId = 3607263080;
        public const uint AttrZoomMask = 3121074024;

        /// <summary>poi_multiset.xml's dataGrid column is simply zoom-1, all the way to
        /// dataGrid="19" at zoom 20 - it is NOT capped at 16 the way map_tourist.xml is, so
        /// reusing that cap here would request the wrong tiles at z18+.</summary>
        public static int DataGridForZoom(int displayZoom)
        {
            int grid = displayZoom - 1;
            if (grid < 1) grid = 1;
            if (grid > 19) grid = 19;
            return grid;
        }

        /// <summary>
        /// Decodes one tile. <paramref name="dataZoom"/> is the tile's own zoom (its filename's
        /// first number, i.e. DataGridForZoom(displayZoom)); <paramref name="displayZoom"/> is
        /// the zoom the returned global pixel coordinates should be expressed in.
        /// Returns an empty list for a missing/empty/undecodable tile - same
        /// not-a-hard-failure contract the rest of the renderer uses for tile data.
        /// </summary>
        public static List<PoiFeature> Read(byte[] br4, int dataZoom, long dataX, long dataY,
                                            int displayZoom, int tileSizePixels)
        {
            var result = new List<PoiFeature>();
            if (br4 == null || br4.Length < 8) return result;

            List<BarrelBlock> blocks;
            try { blocks = Br4Tile.Load(br4, dataZoom); }
            catch (Br4FormatException) { return result; }

            // Same transform as Render/TileTransform, but straight to global pixels: local
            // coordinates are metres inside the data tile, with Y increasing NORTHWARD (see
            // TileTransform's doc comment for the empirical confirmation), so Y is flipped
            // before scaling.
            double tileSizeMeters = Br4Decoder.Utils.CGeoMath.TileSizeInMercatorsAtZoom(dataZoom);
            double pixelsPerDataTile = tileSizePixels * Math.Pow(2, displayZoom - dataZoom);

            foreach (var block in blocks)
            {
                if (block.LeafReadError != null || block.Features == null) continue;
                foreach (var f in block.Features)
                {
                    var pg = f.Geometry as PointGeometry;
                    if (pg == null) continue;
                    if (!IsPointPoiType(f.TypeId)) continue;

                    var poi = new PoiFeature();
                    poi.PointType = f.TypeId;
                    poi.GlobalX = (dataX + pg.Point.X / tileSizeMeters) * pixelsPerDataTile;
                    poi.GlobalY = (dataY + (tileSizeMeters - pg.Point.Y) / tileSizeMeters) * pixelsPerDataTile;

                    if (f.Attributes != null)
                    {
                        object v;
                        if (f.Attributes.TryGetValue(AttrTypeId, out v)) poi.TypeId = ToLong(v);
                        if (f.Attributes.TryGetValue(AttrName, out v)) poi.Name = v as string;
                        if (f.Attributes.TryGetValue(AttrBrandedImages, out v)) poi.BrandedImages = v as string;
                        if (f.Attributes.TryGetValue(AttrPoiId, out v)) poi.PoiId = ToULong(v);
                    }
                    result.Add(poi);
                }
            }
            return result;
        }

        /// <summary>The four point kinds poi_multiset.xml maps to a pointsymbolizer. Everything
        /// else in that file is a line/polygon symbolizer (invisible hit areas, traffic overlays,
        /// cadastral outlines) and has no icon.</summary>
        public static bool IsPointPoiType(long type)
        {
            return type == 1 || type == 2 || type == 8 || type == 9;
        }

        private static long ToLong(object v)
        {
            if (v is long) return (long)v;
            if (v is ulong) return unchecked((long)(ulong)v);
            if (v is int) return (int)v;
            if (v is uint) return (uint)v;
            return 0;
        }

        private static ulong ToULong(object v)
        {
            if (v is ulong) return (ulong)v;
            if (v is long) return unchecked((ulong)(long)v);
            if (v is uint) return (uint)v;
            if (v is int) return unchecked((ulong)(int)v);
            return 0;
        }
    }
}
