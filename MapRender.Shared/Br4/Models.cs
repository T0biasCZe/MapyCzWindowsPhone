using System.Collections.Generic;

namespace Br4Decoder
{
    /// <summary>A tile-local point, in Mercator meters relative to the tile's own
    /// origin - see CTileMath (spec 6.8/6.6b). No lat/lon or global component.</summary>
    public struct LocalPoint
    {
        public double X;
        public double Y;
        public LocalPoint(double x, double y) { X = x; Y = y; }
        public override string ToString() => $"({X:F2}, {Y:F2})";
    }

    public sealed class PointGeometry
    {
        public LocalPoint Point;
    }

    /// <summary>geomKind=2 - every road, path, trail, railway, watercourse, power line.
    /// Confirmed against the real WASM: CDataQTree::ReadDataBlock's br_table dispatches
    /// geomKind=2 to CGeometryDecoder::ReadMultiLine (func9479) - see GeometryDecoder.cs.</summary>
    public sealed class MultiLineGeometry
    {
        public List<List<LocalPoint>> Lines = new List<List<LocalPoint>>();
    }

    /// <summary>geomKind=1 - filled areas (forest, buildings, water, ...). Confirmed against
    /// the real WASM: CDataQTree::ReadDataBlock's br_table dispatches geomKind=1 to
    /// CGeometryDecoder::ReadMultiPolygon (func9481), which reads each ring via
    /// ReadPolygonRing (func9482) - see GeometryDecoder.cs. Ring winding/hole convention is
    /// unconfirmed, so the rasterizer should use even-odd fill (spec section 6.9/10).</summary>
    public sealed class PolygonGeometry
    {
        public List<List<LocalPoint>> Rings = new List<List<LocalPoint>>();
    }

    /// <summary>One decoded feature: its per-tile typeId (from CDataQTree's item-type
    /// catalog, spec 6.4) plus its geometry (PointGeometry or MultiLineGeometry -
    /// MultiPolygon not implemented yet, spec 6.9).</summary>
    public sealed class DecodedFeature
    {
        public long TypeId;
        public object Geometry;

        /// <summary>Keyed by the attribute's FNV-1 name-hash (the real name string
        /// is never on the wire, only its hash - see spec 5.1). Sparse: only
        /// attributes actually present on this feature appear here. Values are
        /// bool/long/ulong/double/string/(uint,uint) depending on the declared
        /// type - see AttributeValueDecoder.</summary>
        public Dictionary<uint, object> Attributes;
    }

    public struct BBox
    {
        public long MinX, MinY, MaxX, MaxY;
        public override string ToString() => $"[{MinX},{MinY} - {MaxX},{MaxY}]";
    }

    /// <summary>One entry from CDataQTree::LoadItemTypeDefinitions (spec 6.4).
    /// GeomKind is ReadDataBlock's "secondField" reinterpreted as a geometry-kind
    /// selector - CONFIRMED against the real WASM br_table dispatch (not inferred):
    /// 0=Point, 1=MultiPolygon, 2=MultiLine (spec 6.6). Previously documented/implemented
    /// as 0=Point/1=MultiLine/2=MultiPolygon, which was wrong - see spec section 10.</summary>
    public struct ItemTypeDef
    {
        public long TypeId;
        public long GeomKind;
    }

    /// <summary>One entry from CDataQTree::ReadDataBlocksMeta (spec 6.5). Offset here
    /// is reused as an INDEX into the ItemTypeDef list, not a byte position -
    /// confirmed in spec 6.6.</summary>
    public struct DataBlockMeta
    {
        public long Length;
        public long TypeIndex; // called "offset" in the wire format / spec, but that's its real meaning
    }

    public struct AttributeDeclaration
    {
        public uint NameHash; // FNV-1 hash of the original (unrecovered) attribute name
        public int TypeSelector;
    }

    /// <summary>Decoded value of attribute type 14 (PoiZoomMinMax) - a plain struct instead
    /// of a ValueTuple since this file is compiled into the WP8.1 Silverlight target via
    /// MapRender.Shared, which only supports C#6 syntax (no ValueTuple literals).</summary>
    public struct PoiZoomRange
    {
        public uint MinZoom;
        public uint MaxZoom;
        public PoiZoomRange(uint minZoom, uint maxZoom) { MinZoom = minZoom; MaxZoom = maxZoom; }
        public override string ToString() => $"({MinZoom},{MaxZoom})";
    }

    /// <summary>One fully-decoded BarrelV4 payload (= one outer-container block).</summary>
    public sealed class BarrelBlock
    {
        public ulong InnerVersion;
        public ulong BodyLength;
        public List<AttributeDeclaration> AttributeSchema = new List<AttributeDeclaration>();
        public DataQTreeHead Tree;
        public List<DecodedFeature> Features = new List<DecodedFeature>();

        /// <summary>Non-null if leaf-data reading failed before any individual data
        /// block could even be attempted - most commonly outer-container block2
        /// (spec section 2's still-unresolved "mystery layer") or a non-leaf root
        /// node (quad-tree descent, not implemented yet). Header/schema/Tree above
        /// are still valid even when this is set.</summary>
        public System.Exception LeafReadError;

        /// <summary>Per-data-block failures. Features from every OTHER data block in
        /// this same leaf still decoded fine and are in Features above.</summary>
        public List<DataBlockError> DataBlockErrors = new List<DataBlockError>();
    }

    /// <summary>One entry in BarrelBlock.DataBlockErrors - a plain struct instead of a
    /// ValueTuple since this file is compiled into the WP8.1 Silverlight target via
    /// MapRender.Shared, which only supports C#6 syntax (no ValueTuple literals).</summary>
    public struct DataBlockError
    {
        public long TypeIndex;
        public System.Exception Error;
        public DataBlockError(long typeIndex, System.Exception error) { TypeIndex = typeIndex; Error = error; }
    }

    /// <summary>CDataQTree's own head fields - see spec 6.2. Names reflect what's
    /// been resolved so far; Field4Unknown is still genuinely unresolved.</summary>
    public sealed class DataQTreeHead
    {
        public long FineZoom;        // tag1 (field@0) - RESOLVED, see spec 6.6b
        public long Field4Unknown;   // tag2 (field@4) - still unresolved
        public List<BBox> BBoxes = new List<BBox>();
        public List<ItemTypeDef> ItemTypes = new List<ItemTypeDef>();
        public long SelfZoom;        // tag5 (field@40) - RESOLVED: tile's own zoom
        public long SelfX;           // tag6 (field@32) - RESOLVED: tile's own x
        public long SelfY;           // tag7 (field@36) - RESOLVED: tile's own y
        public long BulkDataOffset;  // tag8 (field@48) - absolute BIT offset of bulk/leaf data (used
                                      // directly as a CBitStream::Seek argument - confirmed empirically,
                                      // was mis-documented as bytes before and caused every leaf read to
                                      // start 8x too early)
    }
}
