using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// The 3D terrain test scene's renderer: a lit, altitude-coloured, fogged terrain mesh (one
    /// draw per source elevation tile) plus POI icons as camera-facing billboards standing on it.
    ///
    /// Modelled on RotatingCubeRenderer (same proven pieces: runtime HLSL at *_level_9_3, depth
    /// buffer, row-vector mul with transposed matrices, culling off) - owns no device and no
    /// swap chain, just draws into whatever RenderTargetView it is handed. Like the cube, the
    /// shaders are compiled at runtime, so a HLSL typo shows up as an exception on first
    /// construction, not at build time.
    ///
    /// All GPU work happens on the thread that calls it (the UI thread) - see Terrain3DPage.
    /// </summary>
    internal sealed class TerrainRenderer : IDisposable
    {
        /// <summary>Sky colour AND fog colour, so distant terrain fades into the background
        /// instead of ending at a hard edge.</summary>
        public static readonly Color4 SkyColor = new Color4(0.62f, 0.75f, 0.88f, 1f);

        private const float NearPlane = 30f;
        private const float FarPlane = 300000f;

        // Colour ramp range, absolute and fixed (not the scene's own min/max): the far rings change the
        // scene's range as they arrive, and the near terrain must not change colour when they do.
        private const float RampMinElevation = 250f;
        private const float RampMaxElevation = 2400f;

        private const float EarthRadiusMeters = 6371000f;

        [StructLayout(LayoutKind.Sequential)]
        private struct FrameConstants
        {
            public Matrix ViewProj;
            public Vector3 CameraPos; public float Exaggeration;
            public Vector3 SunDir; public float FogDensity;
            public Vector3 SunColor; public float MinElev;
            public Vector3 AmbientColor; public float MaxElev;
            public Vector3 FogColor; public float Curvature;
            public Vector2 ViewportPx; public Vector2 _pad1;
            public Vector4 TexRect;          // minX, minZ, maxX, maxZ of the map-textured block
            public Vector4 ScreenAxes;       // screen-right and screen-forward as (x, z) in the world: right.x, right.z, fwd.x, fwd.z
            public Vector4 ShadeParams;      // hillshade: slope gain K, centre opacity, max opacity, unused
        }

        private const string Hlsl = @"
cbuffer Frame : register(b0)
{
    matrix ViewProj;
    float3 CameraPos;    float Exaggeration;
    float3 SunDir;       float FogDensity;
    float3 SunColor;     float MinElev;
    float3 AmbientColor; float MaxElev;
    float3 FogColor;     float Curvature;     // 1 = real Earth, scaled by the page slider
    float2 ViewportPx;   float2 _pad1;
    float4 TexRect;      // minX, minZ, maxX, maxZ of the map-textured block (local metres)
    float4 ScreenAxes;   // right.x, right.z, fwd.x, fwd.z (world x = east, z = north)
    float4 ShadeParams;  // hillshade gain K, centre opacity, max opacity
};

// Drop of the ground below the tangent plane at the camera, in real metres: d^2 / 2R, times the
// slider. Applied before vertical exaggeration so the whole planet stretches consistently.
float CurveDrop(float x, float z)
{
    float2 d = float2(x, z) - CameraPos.xz;
    return Curvature * dot(d, d) * (0.5 / 6371000.0);
}

// ---- terrain ----
struct TerrainVSIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float  elev   : TEXCOORD0;
    float2 uv     : TEXCOORD1;
};

struct TerrainVSOut
{
    float4 pos    : SV_POSITION;
    float3 normal : NORMAL0;
    float  elev   : TEXCOORD0;
    float  dist   : TEXCOORD1;
    float2 uv     : TEXCOORD2;
    float2 xz     : TEXCOORD3;
};

// Exaggeration scales Y only. A surface y = k*h(x,z) has normal proportional to
// (nx, ny/k, nz) where (nx, ny, nz) was the normal of y = h(x,z) - that is the whole reason the
// mesh stores UNexaggerated normals and the slider never needs a buffer rebuild.
TerrainVSOut VSTerrain(TerrainVSIn i)
{
    TerrainVSOut o;
    float3 p = float3(i.pos.x, (i.pos.y - CurveDrop(i.pos.x, i.pos.z)) * Exaggeration, i.pos.z);
    o.pos = mul(float4(p, 1.0), ViewProj);
    o.normal = normalize(float3(i.normal.x, i.normal.y / Exaggeration, i.normal.z));
    o.elev = i.elev;
    o.dist = length(p - CameraPos);
    o.uv = i.uv;
    o.xz = i.pos.xz;
    return o;
}

// Colour for terrain without a map tile, tuned to sit next to the mapy.cz outdoor map (light
// greens, cream fields, pale grey rock) rather than a dark hypsometric tint. Keyed on absolute
// altitude (metres) plus slope, so steep faces turn rock-grey and high ground whitens.
float3 Ramp(float elev, float ny)
{
    float3 field  = float3(0.86, 0.87, 0.74);   // lowland fields
    float3 forest = float3(0.60, 0.75, 0.52);   // forest
    float3 meadow = float3(0.70, 0.78, 0.57);   // sub-alpine meadow / dwarf pine
    float3 rock   = float3(0.80, 0.78, 0.74);   // bare rock
    float3 snow   = float3(0.97, 0.97, 0.99);   // snow
    float3 c = lerp(field, forest, saturate((elev - 300.0) / 400.0));
    c = lerp(c, meadow, saturate((elev - 1300.0) / 350.0));
    c = lerp(c, rock, saturate((elev - 1650.0) / 350.0));
    c = lerp(c, snow, saturate((elev - 1950.0) / 450.0));
    // Steep faces: bare rock above the valleys; snow does not cling to them.
    float steep = saturate((0.80 - ny) / 0.25) * saturate((elev - 700.0) / 500.0);
    float3 steepRock = lerp(rock * 0.92, snow * 0.9, saturate((elev - 2300.0) / 500.0) * 0.5);
    return lerp(c, steepRock, steep);
}

float4 PSTerrain(TerrainVSOut i) : SV_TARGET
{
    float3 n = normalize(i.normal);
    float diffuse = saturate(dot(n, -SunDir));
    float3 lit = Ramp(i.elev, n.y) * (AmbientColor + SunColor * diffuse);
    float fog = saturate(1.0 - exp(-i.dist * FogDensity));
    return float4(lerp(lit, FogColor, fog), 1.0);
}

// The draped map: the chunk's map-tile mosaic, lit the same way as the colour ramp. The map is
// already light, so ambient+sun is kept near 1.0 on level ground (0.34 + 0.68) and only the
// slope shading changes it - the texture stays readable instead of being darkened.
Texture2D MapTex : register(t0);
SamplerState MapSampler : register(s0);

// Which quarter of the chunk this draw covers: the mesh's 0..1 UV spans the whole chunk, and each
// quarter carries its own map-tile texture, so uv*2 - offset puts that quarter back on 0..1.
cbuffer TileInfo : register(b1)
{
    float2 TileOffset;   // (0,0) NW, (1,0) NE, (0,1) SW, (1,1) SE
    float2 _tilePad;
};

float4 PSTerrainTex(TerrainVSOut i) : SV_TARGET
{
    float3 n = normalize(i.normal);
    float diffuse = saturate(dot(n, -SunDir));
    float3 albedo = MapTex.Sample(MapSampler, i.uv * 2.0 - TileOffset).rgb;
    // Past the textured block there is only the colour ramp (the far rings), so over the last
    // 1.5 km inside the block the map is blended into it - no hard edge where the map just stops.
    float edge = min(min(i.xz.x - TexRect.x, TexRect.z - i.xz.x), min(i.xz.y - TexRect.y, TexRect.w - i.xz.y));
    albedo = lerp(Ramp(i.elev, n.y), albedo, saturate(edge / 1500.0));
    float3 lit = albedo * (AmbientColor + SunColor * diffuse);
    float fog = saturate(1.0 - exp(-i.dist * FogDensity));
    return float4(lerp(lit, FogColor, fog), 1.0);
}

// Streaming-quadtree nodes: the node's own map tile, or a sub-rectangle of an ancestor's tile while
// the finer one is still being drawn. UvXform = (scaleU, scaleV, offsetU, offsetV).
cbuffer MapXform : register(b1)
{
    float4 UvXform;
};

// The map's relief shading is the same as the 2D map's hillshade (mapy.cz's own): a BLACK overlay whose opacity is
// zero on flat ground, so flat ground keeps the tile's colour, and grows with how steep the slope is and how far it
// turns from the light. The light is fixed to the SCREEN (upper right, 35 degrees up), not to the world, as in 2D.
// Slopes are exaggerated by K (8 x the style's shade-zFactor, about 11 at the 2D zoom 15) before the lighting.
float4 PSTerrainMap(TerrainVSOut i) : SV_TARGET
{
    float3 albedo = MapTex.Sample(MapSampler, i.uv * UvXform.xy + UvXform.zw).rgb;
    float3 n = normalize(i.normal);
    float ny = max(n.y, 0.05);
    float ge = -n.x / ny;                                   // rise per metre going east
    float gn = -n.z / ny;                                   // rise per metre going north
    float gRight = ge * ScreenAxes.x + gn * ScreenAxes.y;   // rise per metre going right on the screen
    float gDown = -(ge * ScreenAxes.z + gn * ScreenAxes.w); // rise per metre going down on the screen
    float3 n2 = normalize(float3(ShadeParams.x * gRight, ShadeParams.x * gDown, 1.0));
    float3 sun2 = float3(-0.57735, 0.57735, 0.57735);
    float diffuse = (1.0 - dot(n2, sun2)) * 0.5;
    float steep = 1.0 - pow(saturate(n2.z), 5.0);
    float f = diffuse * steep;
    float alpha = (f <= 0.5) ? lerp(0.0, ShadeParams.y, saturate(f / 0.5))
                             : lerp(ShadeParams.y, ShadeParams.z, saturate((f - 0.5) / 0.5));
    float3 lit = albedo * (1.0 - alpha);
    float fog = saturate(1.0 - exp(-i.dist * FogDensity));
    return float4(lerp(lit, FogColor, fog), 1.0);
}

// ---- map text (glyph quads from the atlas; R = fill coverage, G = halo coverage) ----
struct TextVSIn
{
    float2 pos  : POSITION;      // screen pixels, y down
    float2 uv   : TEXCOORD0;
    float4 fill : TEXCOORD1;
    float4 halo : TEXCOORD2;
};

struct TextVSOut
{
    float4 pos  : SV_POSITION;
    float2 uv   : TEXCOORD0;
    float4 fill : TEXCOORD1;
    float4 halo : TEXCOORD2;
};

TextVSOut VSText(TextVSIn i)
{
    TextVSOut o;
    o.pos = float4(i.pos.x / ViewportPx.x * 2.0 - 1.0, 1.0 - i.pos.y / ViewportPx.y * 2.0, 0.0, 1.0);
    o.uv = i.uv; o.fill = i.fill; o.halo = i.halo;
    return o;
}

Texture2D GlyphTex : register(t0);
SamplerState GlyphSampler : register(s0);

float4 PSText(TextVSOut i) : SV_TARGET
{
    float2 c = GlyphTex.Sample(GlyphSampler, i.uv).rg;
    float af = i.fill.a * c.x;
    float ah = i.halo.a * c.y * (1.0 - af);
    return float4(i.fill.rgb * af + i.halo.rgb * ah, af + ah);      // premultiplied
}

// ---- POI lines (cable cars, lifts, metro lines): a ribbon of constant screen width along the ground ----
struct LineVSIn
{
    float3 a   : POSITION;       // segment start (world)
    float3 b   : TEXCOORD0;      // segment end (world)
    float4 prm : TEXCOORD1;      // x = which end this vertex is (0 / 1), y = side (-1 / +1), z = half width in px
    float4 col : COLOR0;
};

struct LineVSOut
{
    float4 pos : SV_POSITION;
    float4 col : COLOR0;
};

LineVSOut VSLine(LineVSIn i)
{
    LineVSOut o;
    float3 pa = float3(i.a.x, (i.a.y - CurveDrop(i.a.x, i.a.z)) * Exaggeration, i.a.z);
    float3 pb = float3(i.b.x, (i.b.y - CurveDrop(i.b.x, i.b.z)) * Exaggeration, i.b.z);
    float4 ca = mul(float4(pa, 1.0), ViewProj);
    float4 cb = mul(float4(pb, 1.0), ViewProj);
    float2 sa = ca.xy / max(ca.w, 0.01) * ViewportPx * 0.5;
    float2 sb = cb.xy / max(cb.w, 0.01) * ViewportPx * 0.5;
    float2 d = sb - sa;
    float len = length(d);
    d = (len > 0.0001) ? d / len : float2(1.0, 0.0);
    float2 n = float2(-d.y, d.x);
    float endSel = i.prm.x;
    float4 c = lerp(ca, cb, endSel);
    float3 p = lerp(pa, pb, endSel);
    float2 off = n * (i.prm.y * i.prm.z) + d * ((endSel * 2.0 - 1.0) * i.prm.z);
    float3 toEye = CameraPos - p;
    float dEye = max(length(toEye), 1.0);
    float4 clipD = mul(float4(p + toEye / dEye * (dEye * 0.02 + 6.0), 1.0), ViewProj);
    c.xy += off * (2.0 / ViewportPx) * c.w;
    c.z = clipD.z / max(clipD.w, 0.01) * c.w;
    o.pos = c;
    o.col = i.col;
    return o;
}

float4 PSLine(LineVSOut i) : SV_TARGET
{
    return i.col;
}

// ---- POI billboards ----
struct BBVSIn
{
    float3 anchor : POSITION;
    float2 corner : TEXCOORD0;   // screen pixels from the anchor, y up
    float2 uv     : TEXCOORD1;
};

struct BBVSOut
{
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

// The quad is built in CLIP space: project the anchor, then push the corner out by a fixed
// number of pixels (scaled by w so it survives the perspective divide). That keeps icons a
// constant on-screen size like map icons, and always facing the camera, with no per-icon CPU
// work per frame.
BBVSOut VSBillboard(BBVSIn i)
{
    BBVSOut o;
    float3 p = float3(i.anchor.x, (i.anchor.y - CurveDrop(i.anchor.x, i.anchor.z)) * Exaggeration, i.anchor.z);
    float4 clip = mul(float4(p, 1.0), ViewProj);
    // Depth comes from a point pulled toward the camera (4% of the distance + 15 m), so the slope the icon
    // stands on - which is nearer the camera than the anchor when looking down - does not cut into it.
    // A ridge in front of the icon is still far nearer than that and still hides it.
    float3 toEye = CameraPos - p;
    float dEye = max(length(toEye), 1.0);
    float4 clipD = mul(float4(p + toEye / dEye * (dEye * 0.04 + 15.0), 1.0), ViewProj);
    clip.xy += i.corner * (2.0 / ViewportPx) * clip.w;
    clip.z = clipD.z / clipD.w * clip.w;
    o.pos = clip;
    o.uv = i.uv;
    return o;
}

Texture2D IconTex : register(t0);
SamplerState IconSampler : register(s0);

float4 PSBillboard(BBVSOut i) : SV_TARGET
{
    return IconTex.Sample(IconSampler, i.uv);
}

";

        private sealed class ChunkBuffers
        {
            public SharpDX.Direct3D11.Buffer Vertices, Indices;
            public int IndexCount;
            public int[] RangeStart;                // see TerrainChunk.RangeStart
            public int[] BlockStart;                // see TerrainChunk.BlockStart (quadtree nodes only)
            // Raw (unexaggerated, uncurved) bounds of every vertex incl. skirts, for frustum culling.
            public float MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
            // One map-tile texture per quadrant (NW, NE, SW, SE); null until that tile has arrived.
            public readonly Texture2D[] MapTextures = new Texture2D[4];
            public readonly ShaderResourceView[] MapViews = new ShaderResourceView[4];
        }

        /// <summary>A map place name: its billboard plus a screen-rectangle stand-in used for
        /// the per-frame overlap test (never tappable).</summary>
        private sealed class PlaceLabelItem
        {
            public BillboardBuffers Buffers;
            public TerrainPickable Rect;
        }

        private sealed class BillboardBuffers
        {
            public SharpDX.Direct3D11.Buffer Vertices, Indices;
            public Texture2D Texture;
            public ShaderResourceView View;
            public int IndexCount;
            public bool Premultiplied;      // Direct2D-rendered label textures; POI icons are straight alpha
        }

        private readonly Device _device;
        private readonly DeviceContext _context;

        private VertexShader _terrainVs, _billboardVs;
        private PixelShader _terrainPs, _terrainTexPs, _terrainMapPs, _billboardPs;
        private SharpDX.Direct3D11.Buffer _uvXformBuffer;

        // ---- map text (Stage 3B) ----
        private VertexShader _textVs;
        private PixelShader _textPs;
        private InputLayout _textLayout;
        private SharpDX.Direct3D11.Buffer _textVb, _textIb;
        private Texture2D _atlasTex;
        private ShaderResourceView _atlasView;
        private DepthStencilState _depthOff;
        private const int MaxTextQuads = 4000;      // every glyph twice (halo pass + fill pass)
        private readonly float[] _textVerts = new float[MaxTextQuads * 4 * LabelSystem.FloatsPerVertex];
        private LabelSystem _labels;
        private double _lastLabelRequestMs;
        private int _lastLabelVersion = -1;
        private float[] _lastLabelVp = new float[16];
        private readonly float[] _vpScratch = new float[16];
        private bool _labelsDrawnLast;
        /// <summary>Physical pixels per DIP, so map text is the size the 2D map shows it (set by the page).</summary>
        public float UiScale = 2f;

        // Map textures for the streaming quadtree, keyed by MapTileStreamer.Key(z, x, y).
        private sealed class MapTexEntry
        {
            public Texture2D Texture;
            public ShaderResourceView View;
            public int LastUsedFrame;
            public int Z, X, Y;         // the web-Mercator tile this texture holds
        }
        private readonly Dictionary<long, MapTexEntry> _mapTex = new Dictionary<long, MapTexEntry>();
        private MapTileStreamer _mapStreamer;
        private int _mapFrame;
        private int MaxMapTextures = 110;           // set from TerrainMemoryBudget
        private TerrainMemoryBudget _budget;
        private const int OrthoMeshZoomCap = 16;
        /// <summary>Map texel density (texels per screen pixel) the texture level is chosen for. The old 2D map shows
        /// its tiles 1:1 (one tile pixel = one screen pixel) so its text and lines have their nominal size; the level
        /// whose density falls in [0.71, 1.41) - centred on 1.0 in log scale - gives the 3D view the same look.</summary>
        private const double MapTexelTarget = 0.71;
        private SamplerState _mapSampler;
        private readonly SharpDX.Direct3D11.Buffer[] _tileOffsetBuffers = new SharpDX.Direct3D11.Buffer[4];
        private readonly List<PlaceLabelItem> _placeLabels = new List<PlaceLabelItem>();

        /// <summary>Draw the draped map where a chunk has one; off = altitude colour ramp only.</summary>
        public bool DrapeEnabled = true;

        /// <summary>1 = real Earth curvature; the page slider scales it.</summary>
        public float Curvature = 1f;
        private float _lastCurvature = 1f;
        private readonly List<ChunkBuffers> _farChunks = new List<ChunkBuffers>();
        public bool PlaceNamesEnabled = true;
        private InputLayout _terrainLayout, _billboardLayout;
        private SharpDX.Direct3D11.Buffer _constants;
        private RasterizerState _rasterizer;
        private DepthStencilState _depthWrite, _depthNoWrite;
        private BlendState _alphaBlend, _premultipliedBlend;

        private SamplerState _sampler;

        private Texture2D _depthTexture;
        private DepthStencilView _depthView;
        private int _depthWidth, _depthHeight;

        private readonly List<ChunkBuffers> _chunks = new List<ChunkBuffers>();
        private readonly List<BillboardBuffers> _billboards = new List<BillboardBuffers>();
        private HeightField _field;
        private IHeightSource _heights;                 // the quadtree once a scene is set, else the start block
        private TerrainQuadtree _tree;
        private readonly List<QNode> _drawNodes = new List<QNode>();
        private readonly List<int> _drawMasks = new List<int>();
        private int _gpuNodeCount;
        private int MaxGpuNodes = 480;               // set from TerrainMemoryBudget
        private const int UploadsPerFrame = 4;
        public string TreeStats = "";

        // Everything a tap can hit, plus last frame's camera so a pick projects with exactly the
        // matrix the screen was drawn with.
        private readonly List<TerrainPickable> _pickables = new List<TerrainPickable>();
        private Matrix _lastViewProj;
        private Vector3 _lastEye;
        private int _lastWidthPx, _lastHeightPx;
        private float _lastExaggeration = 1f;
        private bool _hasFrame;

        public int TriangleCount { get; private set; }
        public int BillboardCount { get; private set; }

        public TerrainRenderer(Device device, DeviceContext context)
        {
            _device = device;
            _context = context;

            Terrain3DLog.Write("TerrainRenderer ctor: compiling 4 shaders at runtime, creating states");
            using (var vs = Compile("VSTerrain", "vs_4_0_level_9_3"))
            {
                _terrainVs = new VertexShader(_device, vs);
                _terrainLayout = new InputLayout(_device, vs, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new InputElement("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                    new InputElement("TEXCOORD", 0, Format.R32_Float, 24, 0),
                    new InputElement("TEXCOORD", 1, Format.R32G32_Float, 28, 0),
                });
            }
            using (var ps = Compile("PSTerrain", "ps_4_0_level_9_3"))
                _terrainPs = new PixelShader(_device, ps);
            using (var ps = Compile("PSTerrainTex", "ps_4_0_level_9_3"))
                _terrainTexPs = new PixelShader(_device, ps);
            using (var ps = Compile("PSTerrainMap", "ps_4_0_level_9_3"))
                _terrainMapPs = new PixelShader(_device, ps);
            using (var vs = Compile("VSText", "vs_4_0_level_9_3"))
            {
                _textVs = new VertexShader(_device, vs);
                _textLayout = new InputLayout(_device, vs, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32_Float, 0, 0),
                    new InputElement("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                    new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 16, 0),
                    new InputElement("TEXCOORD", 2, Format.R32G32B32A32_Float, 32, 0),
                });
            }
            using (var ps = Compile("PSText", "ps_4_0_level_9_3"))
                _textPs = new PixelShader(_device, ps);
            _textVb = new SharpDX.Direct3D11.Buffer(_device, MaxTextQuads * 4 * LabelSystem.FloatsPerVertex * sizeof(float),
                ResourceUsage.Dynamic, BindFlags.VertexBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
            var textIdx = new ushort[MaxTextQuads * 6];
            for (int q = 0; q < MaxTextQuads; q++)
            {
                ushort b = (ushort)(q * 4);
                textIdx[q * 6] = b; textIdx[q * 6 + 1] = (ushort)(b + 1); textIdx[q * 6 + 2] = (ushort)(b + 2);
                textIdx[q * 6 + 3] = b; textIdx[q * 6 + 4] = (ushort)(b + 2); textIdx[q * 6 + 5] = (ushort)(b + 3);
            }
            _textIb = CreateImmutable(textIdx, BindFlags.IndexBuffer);
            _atlasTex = new Texture2D(_device, new Texture2DDescription
            {
                Width = GlyphAtlas3D.Size, Height = GlyphAtlas3D.Size, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            });
            _atlasView = new ShaderResourceView(_device, _atlasTex);
            _depthOff = new DepthStencilState(_device, new DepthStencilStateDescription { IsDepthEnabled = false, IsStencilEnabled = false, DepthWriteMask = DepthWriteMask.Zero, DepthComparison = Comparison.Always });

            _uvXformBuffer = new SharpDX.Direct3D11.Buffer(_device, 16,
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

            // Streamed POIs: one dynamic vertex buffer rewritten every frame, one static quad index buffer.
            _poiVb = new SharpDX.Direct3D11.Buffer(_device, MaxPoiQuads * 4 * PoiBillboardGroup.FloatsPerVertex * sizeof(float),
                ResourceUsage.Dynamic, BindFlags.VertexBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
            var quadIndices = new ushort[MaxPoiQuads * 6];
            for (int q = 0; q < MaxPoiQuads; q++)
            {
                ushort b = (ushort)(q * 4);
                quadIndices[q * 6 + 0] = b; quadIndices[q * 6 + 1] = (ushort)(b + 1); quadIndices[q * 6 + 2] = (ushort)(b + 2);
                quadIndices[q * 6 + 3] = b; quadIndices[q * 6 + 4] = (ushort)(b + 2); quadIndices[q * 6 + 5] = (ushort)(b + 3);
            }
            _poiIb = CreateImmutable(quadIndices, BindFlags.IndexBuffer);

            using (var vs = Compile("VSBillboard", "vs_4_0_level_9_3"))
            {
                _billboardVs = new VertexShader(_device, vs);
                _billboardLayout = new InputLayout(_device, vs, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new InputElement("TEXCOORD", 0, Format.R32G32_Float, 12, 0),
                    new InputElement("TEXCOORD", 1, Format.R32G32_Float, 20, 0),
                });
            }
            using (var ps = Compile("PSBillboard", "ps_4_0_level_9_3"))
                _billboardPs = new PixelShader(_device, ps);

            using (var vs = Compile("VSLine", "vs_4_0_level_9_3"))
            {
                _lineVs = new VertexShader(_device, vs);
                _lineLayout = new InputLayout(_device, vs, new[]
                {
                    new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                    new InputElement("TEXCOORD", 0, Format.R32G32B32_Float, 12, 0),
                    new InputElement("TEXCOORD", 1, Format.R32G32B32A32_Float, 24, 0),
                    new InputElement("COLOR", 0, Format.R32G32B32A32_Float, 40, 0),
                });
            }
            using (var ps = Compile("PSLine", "ps_4_0_level_9_3"))
                _linePs = new PixelShader(_device, ps);
            _lineVb = new SharpDX.Direct3D11.Buffer(_device, MaxLineQuads * 4 * LineFloatsPerVertex * sizeof(float),
                ResourceUsage.Dynamic, BindFlags.VertexBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
            var lineIdx = new ushort[MaxLineQuads * 6];
            for (int q = 0; q < MaxLineQuads; q++)
            {
                ushort b = (ushort)(q * 4);
                lineIdx[q * 6 + 0] = b; lineIdx[q * 6 + 1] = (ushort)(b + 1); lineIdx[q * 6 + 2] = (ushort)(b + 2);
                lineIdx[q * 6 + 3] = b; lineIdx[q * 6 + 4] = (ushort)(b + 2); lineIdx[q * 6 + 5] = (ushort)(b + 3);
            }
            _lineIb = CreateImmutable(lineIdx, BindFlags.IndexBuffer);

            _constants = new SharpDX.Direct3D11.Buffer(_device, Utilities.SizeOf<FrameConstants>(),
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

            // Culling off, same reasoning as the cube: terrain is only ever seen from above, so
            // back-face culling would save almost nothing, and one wrong winding assumption
            // would silently make the whole thing invisible.
            _rasterizer = new RasterizerState(_device, new RasterizerStateDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                IsDepthClipEnabled = true,
            });

            _depthWrite = CreateDepthState(DepthWriteMask.All);
            _depthNoWrite = CreateDepthState(DepthWriteMask.Zero);

            BlendStateDescription blend = BlendStateDescription.Default();
            blend.RenderTarget[0].IsBlendEnabled = true;
            blend.RenderTarget[0].SourceBlend = BlendOption.SourceAlpha;
            blend.RenderTarget[0].DestinationBlend = BlendOption.InverseSourceAlpha;
            blend.RenderTarget[0].BlendOperation = BlendOperation.Add;
            blend.RenderTarget[0].SourceAlphaBlend = BlendOption.One;
            blend.RenderTarget[0].DestinationAlphaBlend = BlendOption.InverseSourceAlpha;
            blend.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
            blend.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
            _alphaBlend = new BlendState(_device, blend);

            // Direct2D label textures are premultiplied: colour is already scaled by alpha, so
            // the source factor is One. SourceAlpha on them would darken the halo edges.
            blend.RenderTarget[0].SourceBlend = BlendOption.One;
            _premultipliedBlend = new BlendState(_device, blend);

            _sampler = new SamplerState(_device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });

            // Terrain is seen at grazing angles, where plain trilinear smears the map into mush a
            // short way out. 4x anisotropic is within the 9_3 limit and keeps roads readable.
            _mapSampler = new SamplerState(_device, new SamplerStateDescription
            {
                Filter = Filter.Anisotropic,
                MaximumAnisotropy = 4,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue,
            });

            // Four tiny immutable constant buffers (one per quadrant) so a draw just binds one: no
            // per-draw map/discard. Constant buffers must be 16-byte multiples: float2 + padding.
            for (int q = 0; q < 4; q++)
            {
                _tileOffsetBuffers[q] = CreateImmutable(new float[] { q & 1, q >> 1, 0f, 0f }, BindFlags.ConstantBuffer);
            }
        }

        private DepthStencilState CreateDepthState(DepthWriteMask writeMask)
        {
            var keep = new DepthStencilOperationDescription
            {
                FailOperation = StencilOperation.Keep,
                DepthFailOperation = StencilOperation.Keep,
                PassOperation = StencilOperation.Keep,
                Comparison = Comparison.Always,
            };
            return new DepthStencilState(_device, new DepthStencilStateDescription
            {
                IsDepthEnabled = true,
                DepthWriteMask = writeMask,
                DepthComparison = Comparison.LessEqual,
                IsStencilEnabled = false,
                StencilReadMask = 0xFF,
                StencilWriteMask = 0xFF,
                FrontFace = keep,
                BackFace = keep,
            });
        }

        private static ShaderBytecode Compile(string entryPoint, string profile)
        {
            var sw = Stopwatch.StartNew();
            CompilationResult result = ShaderBytecode.Compile(Hlsl, entryPoint, profile, ShaderFlags.None, EffectFlags.None);
            Terrain3DLog.Write("HLSL compile " + entryPoint + " (" + profile + "): " + sw.ElapsedMilliseconds + " ms");
            if (result.HasErrors || result.Bytecode == null)
                throw new InvalidOperationException("Terrain.hlsl [" + entryPoint + "/" + profile + "] compile failed: " + result.Message);
            return result.Bytecode;
        }

        /// <summary>Uploads a scene's CPU data to immutable GPU buffers and textures,
        /// replacing whatever was loaded before. UI thread only.</summary>
        public void SetScene(TerrainScene scene)
        {
            ReleaseScene();
            if (scene == null) return;
            var sceneClock = Stopwatch.StartNew();
            _field = scene.Field;
            _tree = scene.Tree;
            _heights = _tree != null ? (IHeightSource)_tree : _field;
            if (_tree != null) _tree.ResetGpu();
            _gpuNodeCount = 0;
            if (_tree != null)
            {
                _mapStreamer = new MapTileStreamer(scene.Field);
                _budget = new TerrainMemoryBudget(_mapStreamer.TileSize, TerrainQuadtree.Cells, Terrain3DLog.Write);
                MaxMapTextures = _budget.Textures; MaxGpuNodes = _budget.Nodes;
            }
            if (_tree != null) _labels = new LabelSystem(scene.Field, _heights, UiScale, Terrain3DLog.Write);
            _lastLabelVersion = -1;
            if (_tree != null) _poiStreamer = new PoiStreamer(scene.Field, _heights);
            _pickables.AddRange(scene.Pickables);

            foreach (TerrainChunk chunk in scene.Chunks)
            {
                var nb = new ChunkBuffers
                {
                    Vertices = CreateImmutable(chunk.Vertices, BindFlags.VertexBuffer),
                    Indices = CreateImmutable(chunk.Indices, BindFlags.IndexBuffer),
                    IndexCount = chunk.Indices.Length,
                    RangeStart = chunk.RangeStart,
                };
                ComputeBounds(nb, chunk);
                _chunks.Add(nb);
                TriangleCount += chunk.Indices.Length / 3;
            }

            Terrain3DLog.Write("SetScene: " + _chunks.Count + " terrain chunks uploaded in " + sceneClock.ElapsedMilliseconds + " ms");
            sceneClock.Restart();

            foreach (PoiBillboardGroup group in scene.Billboards)
            {
                var rgba = new byte[group.IconWidth * group.IconHeight * 4];
                for (int i = 0; i < group.IconPixels.Length; i++)
                {
                    int p = group.IconPixels[i];
                    rgba[i * 4 + 0] = (byte)((p >> 16) & 0xFF);
                    rgba[i * 4 + 1] = (byte)((p >> 8) & 0xFF);
                    rgba[i * 4 + 2] = (byte)(p & 0xFF);
                    rgba[i * 4 + 3] = (byte)((p >> 24) & 0xFF);
                }

                var texDesc = new Texture2DDescription
                {
                    Width = group.IconWidth,
                    Height = group.IconHeight,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                };
                Texture2D texture;
                using (var stream = DataStream.Create(rgba, true, false))
                    texture = new Texture2D(_device, texDesc, new[] { new DataBox(stream.DataPointer, group.IconWidth * 4, 0) });

                _billboards.Add(new BillboardBuffers
                {
                    Vertices = CreateImmutable(group.Vertices, BindFlags.VertexBuffer),
                    Indices = CreateImmutable(group.Indices, BindFlags.IndexBuffer),
                    Texture = texture,
                    View = new ShaderResourceView(_device, texture),
                    IndexCount = group.Indices.Length,
                });
                BillboardCount += group.QuadCount;
            }

            Terrain3DLog.Write("SetScene: " + scene.Billboards.Count + " POI icon textures uploaded in " + sceneClock.ElapsedMilliseconds + " ms");
            sceneClock.Restart();

            BuildPeakLabels(scene);
            _poiStaticPicks = _pickables.Count;     // everything after this index is this frame's streamed POIs
            Terrain3DLog.Write("SetScene: peak labels done in " + sceneClock.ElapsedMilliseconds + " ms");

            // After a device re-creation (rotation, resize) the draped map and place names that had
            // already arrived are re-uploaded from the scene's CPU copies.
            sceneClock.Restart();
            if (scene.TileTextures != null)
                for (int i = 0; i < scene.TileTextures.Length; i++)
                    if (scene.TileTextures[i] != null) SetTileTexture(i, scene.TileTextures[i]);
            if (scene.PlaceLabels != null) AddPlaceLabels(scene.PlaceLabels);
            foreach (TerrainRing ring in scene.Rings) AddRing(ring);
            if (scene.TileTextures != null || scene.PlaceLabels != null)
                Terrain3DLog.Write("SetScene: re-applied draped map + place names in " + sceneClock.ElapsedMilliseconds + " ms");
        }

        /// <summary>Uploads a distant ring's chunks (no textures: ramp colour only). UI thread only.</summary>
        public void AddRing(TerrainRing ring)
        {
            var clock = Stopwatch.StartNew();
            foreach (TerrainChunk chunk in ring.Chunks)
            {
                var fb = new ChunkBuffers
                {
                    Vertices = CreateImmutable(chunk.Vertices, BindFlags.VertexBuffer),
                    Indices = CreateImmutable(chunk.Indices, BindFlags.IndexBuffer),
                    IndexCount = chunk.Indices.Length,
                    RangeStart = chunk.RangeStart,
                };
                ComputeBounds(fb, chunk);
                _farChunks.Add(fb);
                TriangleCount += chunk.Indices.Length / 3;
            }
            Terrain3DLog.Write("ring z" + ring.Zoom + " uploaded: " + ring.Chunks.Count + " chunks, " + ring.TriangleCount +
                               " triangles in " + clock.ElapsedMilliseconds + " ms (UI thread)");
        }

        /// <summary>Uploads one map tile (immutable, full mip chain built on the CPU side) as the
        /// texture of one chunk quadrant. slot = chunk * 4 + quadrant, quadrant = row * 2 + column.
        /// UI thread only.</summary>
        public void SetTileTexture(int slot, TerrainTexture tex)
        {
            int chunkIndex = slot >> 2, quadrant = slot & 3;
            if (chunkIndex < 0 || chunkIndex >= _chunks.Count || tex == null) return;
            ChunkBuffers chunk = _chunks[chunkIndex];
            if (chunk.MapViews[quadrant] != null) { chunk.MapViews[quadrant].Dispose(); chunk.MapViews[quadrant] = null; }
            if (chunk.MapTextures[quadrant] != null) { chunk.MapTextures[quadrant].Dispose(); chunk.MapTextures[quadrant] = null; }

            var clock = Stopwatch.StartNew();
            var streams = new List<DataStream>();
            try
            {
                var boxes = new DataBox[tex.Levels.Length];
                for (int level = 0; level < tex.Levels.Length; level++)
                {
                    var stream = DataStream.Create(tex.Levels[level], true, false);
                    streams.Add(stream);
                    boxes[level] = new DataBox(stream.DataPointer, Math.Max(1, tex.Width >> level) * 4, 0);
                }
                chunk.MapTextures[quadrant] = new Texture2D(_device, new Texture2DDescription
                {
                    Width = tex.Width,
                    Height = tex.Height,
                    MipLevels = tex.Levels.Length,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, boxes);
                chunk.MapViews[quadrant] = new ShaderResourceView(_device, chunk.MapTextures[quadrant]);
            }
            finally
            {
                foreach (var st in streams) st.Dispose();
            }
            Terrain3DLog.Write("map tile slot " + slot + " uploaded: " + tex.Width + "x" + tex.Height +
                               ", " + tex.Levels.Length + " mips, " + clock.ElapsedMilliseconds + " ms (UI thread)");
        }

        /// <summary>Creates the place-name billboards (Direct2D text, one small texture each).
        /// Replaces any set made before. Order matters: earlier = more important, wins overlaps.</summary>
        public void AddPlaceLabels(List<PlaceLabel> labels)
        {
            foreach (var p in _placeLabels) DisposeBillboard(p.Buffers);
            _placeLabels.Clear();
            if (labels == null || labels.Count == 0) return;

            var clock = Stopwatch.StartNew();
            using (var factory = new LabelTextureFactory(_device))
            {
                foreach (PlaceLabel label in labels)
                {
                    int w, h;
                    Texture2D texture = factory.CreateSingleLine(label.Text, label.SizePx, out w, out h);
                    float halfW = w * 0.5f;
                    var vertices = new float[]
                    {
                        label.X, label.Y, label.Z, -halfW, 0, 0, 1,
                        label.X, label.Y, label.Z,  halfW, 0, 1, 1,
                        label.X, label.Y, label.Z,  halfW, h, 1, 0,
                        label.X, label.Y, label.Z, -halfW, h, 0, 0,
                    };
                    var indices = new ushort[] { 0, 1, 2, 0, 2, 3 };
                    _placeLabels.Add(new PlaceLabelItem
                    {
                        Buffers = new BillboardBuffers
                        {
                            Vertices = CreateImmutable(vertices, BindFlags.VertexBuffer),
                            Indices = CreateImmutable(indices, BindFlags.IndexBuffer),
                            Texture = texture,
                            View = new ShaderResourceView(_device, texture),
                            IndexCount = 6,
                            Premultiplied = true,
                        },
                        Rect = new TerrainPickable { X = label.X, Y = label.Y, Z = label.Z, WidthPx = w, HeightPx = h },
                    });
                }
            }
            Terrain3DLog.Write("place names: " + _placeLabels.Count + " label textures created in " + clock.ElapsedMilliseconds + " ms (UI thread)");
        }

        private static void DisposeBillboard(BillboardBuffers b)
        {
            b.Vertices.Dispose(); b.Indices.Dispose(); b.View.Dispose(); b.Texture.Dispose();
        }

        /// <summary>One textured quad per summit, standing on the true top and extending upward.
        /// Each label is its own small texture (a handful per scene), rendered by Direct2D at
        /// upload time - see LabelTextureFactory.</summary>
        private void BuildPeakLabels(TerrainScene scene)
        {
            if (scene.Peaks.Count == 0) return;

            var labelClock = Stopwatch.StartNew();
            using (var factory = new LabelTextureFactory(_device))
            {
                Terrain3DLog.Write("peak labels: Direct2D/DirectWrite factory created in " + labelClock.ElapsedMilliseconds + " ms");
                foreach (TerrainPeak peak in scene.Peaks)
                {
                    labelClock.Restart();
                    int w, h;
                    string altitude = Math.Round(peak.Elevation).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m";
                    Texture2D texture = factory.Create(peak.Name, altitude, out w, out h);
                    Terrain3DLog.Write("peak label '" + (peak.Name ?? "(unnamed)") + " " + altitude + "' rendered in " + labelClock.ElapsedMilliseconds + " ms (" + w + "x" + h + ")");

                    float halfW = w * 0.5f;
                    float y = peak.Elevation;
                    // BL, BR, TR, TL; anchor = bottom-centre, same layout as the POI billboards.
                    var vertices = new float[]
                    {
                        (float)peak.X, y, (float)peak.Z, -halfW, 0, 0, 1,
                        (float)peak.X, y, (float)peak.Z,  halfW, 0, 1, 1,
                        (float)peak.X, y, (float)peak.Z,  halfW, h, 1, 0,
                        (float)peak.X, y, (float)peak.Z, -halfW, h, 0, 0,
                    };
                    var indices = new ushort[] { 0, 1, 2, 0, 2, 3 };

                    _billboards.Add(new BillboardBuffers
                    {
                        Vertices = CreateImmutable(vertices, BindFlags.VertexBuffer),
                        Indices = CreateImmutable(indices, BindFlags.IndexBuffer),
                        Texture = texture,
                        View = new ShaderResourceView(_device, texture),
                        IndexCount = 6,
                        Premultiplied = true,
                    });

                    _pickables.Add(new TerrainPickable
                    {
                        X = (float)peak.X, Y = y, Z = (float)peak.Z,
                        WidthPx = w, HeightPx = h,
                        Info = new TerrainPickInfo
                        {
                            IsPeak = true,
                            Title = string.IsNullOrEmpty(peak.Name) ? "Peak" : peak.Name,
                            Subtitle = altitude,
                        },
                    });
                }
            }
        }

        /// <summary>What the last Pick call saw, in one line - tap position, how many billboards
        /// there were, and for the NEAREST one why it was or wasn't chosen. Shown on the test page
        /// because a tap that "does nothing" is otherwise indistinguishable from a tap that
        /// missed, one that was occluded, or one that never reached the renderer.</summary>
        public string LastPickReport { get; private set; }

        /// <summary>Picks the billboard NEAREST to a tap, among those within
        /// <paramref name="radiusPx"/> of it (physical pixels), measured as distance from the tap to
        /// the billboard's on-screen rectangle (0 when the tap is inside it). Uses last frame's
        /// matrices, so what is picked is what was drawn.
        ///
        /// WHY NEAREST-WITHIN-RADIUS, not "tap must land inside the rectangle": the targets are
        /// tiny. A POI icon is ~20 px and a summit label ~65x45 px on a 768x1280 screen, i.e. a
        /// fraction of a fingertip, and the first version required the tap to fall within a fixed
        /// 18 DIP of the rectangle. The device log showed taps landing 38-117 px away from the
        /// nearest target and, once, a hit at 34 px - the rule was simply too strict for a finger.
        /// Phone maps all pick this way: closest target to the touch wins.
        ///
        /// Terrain occlusion still applies (an icon behind a ridge isn't drawn, so it isn't
        /// pickable), tested at the icon's base, middle and top: at a typical orbit distance one
        /// pixel is ~7 m of world, so a 50 px icon is ~350 m tall and a ridge can hide its base
        /// while most of it is on screen. UI thread only.</summary>
        public TerrainPickInfo Pick(float tapXPx, float tapYPx, float radiusPx)
        {
            if (!_hasFrame || _field == null)
            {
                LastPickReport = "tap " + (int)tapXPx + "," + (int)tapYPx + ": no frame yet";
                return null;
            }

            float tanHalfFov = (float)Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0);
            TerrainPickable best = null;
            float bestDist = float.MaxValue, bestDepth = float.MaxValue;
            int behind = 0, inRadius = 0, occludedCount = 0;

            // For the log: the three closest targets whatever happened to them.
            var closest = new List<string>();
            var closestDist = new List<float>();

            foreach (TerrainPickable p in _pickables)
            {
                float l, t, r, b, w;
                if (!ScreenRect(p, out l, out t, out r, out b, out w)) { behind++; continue; }

                float dx = Math.Max(0f, Math.Max(l - tapXPx, tapXPx - r));
                float dy = Math.Max(0f, Math.Max(t - tapYPx, tapYPx - b));
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);

                string why = "too far";
                if (dist <= radiusPx)
                {
                    inRadius++;
                    float worldPerPixel = w * 2f * tanHalfFov / _lastHeightPx;
                    float iconWorldHeight = p.HeightPx * worldPerPixel;
                    float baseY = (p.Y - Drop(p.X, p.Z)) * _lastExaggeration;
                    bool visible =
                        !IsOccluded(new Vector3(p.X, baseY, p.Z)) ||
                        !IsOccluded(new Vector3(p.X, baseY + 0.5f * iconWorldHeight, p.Z)) ||
                        !IsOccluded(new Vector3(p.X, baseY + iconWorldHeight, p.Z));
                    if (!visible) { occludedCount++; why = "hidden by terrain"; }
                    else
                    {
                        why = "candidate";
                        // Closest wins; within 2 px of a tie the nearer-to-camera one does.
                        if (dist < bestDist - 2f || (Math.Abs(dist - bestDist) <= 2f && w < bestDepth))
                        {
                            bestDist = dist; bestDepth = w; best = p;
                        }
                    }
                }

                // keep the three nearest, as text
                string line = "'" + p.Info.Title + "' " + (int)dist + "px [" + (int)l + "," + (int)t + " - " + (int)r + "," + (int)b + "] " + why;
                int at = closestDist.Count;
                for (int i = 0; i < closestDist.Count; i++) if (dist < closestDist[i]) { at = i; break; }
                if (at < 3) { closestDist.Insert(at, dist); closest.Insert(at, line); }
                if (closest.Count > 3) { closest.RemoveAt(3); closestDist.RemoveAt(3); }
            }

            LastPickReport = "tap " + (int)tapXPx + "," + (int)tapYPx + " of " + _lastWidthPx + "x" + _lastHeightPx +
                             ", radius " + (int)radiusPx + "px | " + _pickables.Count + " targets (" + behind + " behind cam, " +
                             inRadius + " in radius, " + occludedCount + " hidden) | RESULT " +
                             (best != null ? "'" + best.Info.Title + "'" : "nothing") +
                             " | nearest: " + string.Join(" ; ", closest);
            return best != null ? best.Info : null;
        }

        /// <summary>On-screen rectangle of a billboard in physical pixels (left, top, right, bottom)
        /// plus its view depth, using last frame's matrices. The billboard stands on its anchor:
        /// centred horizontally, extending UP. False when the anchor is behind the camera.</summary>
        private bool ScreenRect(TerrainPickable p, out float left, out float top, out float right, out float bottom, out float depth)
        {
            Vector4 clip = Vector4.Transform(new Vector4(p.X, (p.Y - Drop(p.X, p.Z)) * _lastExaggeration, p.Z, 1f), _lastViewProj);
            if (clip.W <= 0.0001f)
            {
                left = top = right = bottom = depth = 0f;
                return false;
            }
            float sx = (clip.X / clip.W * 0.5f + 0.5f) * _lastWidthPx;
            float sy = (0.5f - clip.Y / clip.W * 0.5f) * _lastHeightPx;
            sx += p.OffXPx; sy += p.OffYPx;
            left = sx - p.WidthPx * 0.5f;
            right = sx + p.WidthPx * 0.5f;
            top = sy - p.HeightPx;
            bottom = sy;
            depth = clip.W;
            return true;
        }

        /// <summary>Same ground drop the vertex shader applies (real metres), from last frame's eye.</summary>
        private static void ComputeBounds(ChunkBuffers b, TerrainChunk c)
        {
            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue;
            float x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            float[] v = c.Vertices;
            int n = c.VertexCount > 0 ? c.VertexCount : v.Length / TerrainChunk.FloatsPerVertex;
            for (int i = 0; i < n; i++)
            {
                int o = i * TerrainChunk.FloatsPerVertex;
                float x = v[o], y = v[o + 1], z = v[o + 2];
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (z < z0) z0 = z; if (z > z1) z1 = z;
            }
            b.MinX = x0; b.MaxX = x1; b.MinY = y0; b.MaxY = y1; b.MinZ = z0; b.MaxZ = z1;
        }

        // Six frustum planes (a,b,c,d) from the row-vector view*proj matrix; inside means dot >= 0.
        private readonly float[] _planes = new float[24];

        private void ExtractFrustum(Matrix m)
        {
            float[][] rows =
            {
                new[] { m.M14 + m.M11, m.M24 + m.M21, m.M34 + m.M31, m.M44 + m.M41 },   // left
                new[] { m.M14 - m.M11, m.M24 - m.M21, m.M34 - m.M31, m.M44 - m.M41 },   // right
                new[] { m.M14 + m.M12, m.M24 + m.M22, m.M34 + m.M32, m.M44 + m.M42 },   // bottom
                new[] { m.M14 - m.M12, m.M24 - m.M22, m.M34 - m.M32, m.M44 - m.M42 },   // top
                new[] { m.M13, m.M23, m.M33, m.M43 },                                   // near (D3D z >= 0)
                new[] { m.M14 - m.M13, m.M24 - m.M23, m.M34 - m.M33, m.M44 - m.M43 },   // far
            };
            for (int i = 0; i < 6; i++)
                for (int j = 0; j < 4; j++) _planes[i * 4 + j] = rows[i][j];
            _row4[0] = m.M14; _row4[1] = m.M24; _row4[2] = m.M34; _row4[3] = m.M44;
        }

        private readonly float[] _row4 = new float[4];

        /// <summary>Conservative: false only when the chunk's box (curvature drop and exaggeration
        /// accounted for) lies wholly outside one frustum plane.</summary>
        private bool IsChunkVisible(ChunkBuffers c, Vector3 eye, float exaggeration)
        {
            return IsBoxVisible(c.MinX, c.MaxX, c.MinY, c.MaxY, c.MinZ, c.MaxZ, eye, exaggeration);
        }

        private bool IsBoxVisible(float minX, float maxX, float minY, float maxY, float minZ, float maxZ, Vector3 eye, float exaggeration, float margin = 0f)
        {
            // Drop grows with distance from the eye: smallest at the nearest xz point, largest at the farthest corner.
            float nx = Math.Max(minX, Math.Min(eye.X, maxX)) - eye.X;
            float nz = Math.Max(minZ, Math.Min(eye.Z, maxZ)) - eye.Z;
            float fx = Math.Max(Math.Abs(minX - eye.X), Math.Abs(maxX - eye.X));
            float fz = Math.Max(Math.Abs(minZ - eye.Z), Math.Abs(maxZ - eye.Z));
            float k = _lastCurvature * (0.5f / EarthRadiusMeters);
            float dropMin = k * (nx * nx + nz * nz), dropMax = k * (fx * fx + fz * fz);
            float yLo = (minY - dropMax) * exaggeration, yHi = (maxY - dropMin) * exaggeration;
            if (yLo > yHi) { float t = yLo; yLo = yHi; yHi = t; }

            for (int i = 0; i < 6; i++)
            {
                float a = _planes[i * 4], b = _planes[i * 4 + 1], cc = _planes[i * 4 + 2], d = _planes[i * 4 + 3];
                if (margin > 0f && i < 4 && i != 2)     // not the bottom plane: the ground at the camera's feet needs no prefetch
                {
                    // Left/right/bottom/top only: widen by margin x the w row, i.e. |x| <= (1+margin) w.
                    a += margin * _row4[0]; b += margin * _row4[1]; cc += margin * _row4[2]; d += margin * _row4[3];
                }
                float px = a >= 0 ? maxX : minX;
                float py = b >= 0 ? yHi : yLo;
                float pz = cc >= 0 ? maxZ : minZ;
                if (a * px + b * py + cc * pz + d < 0) return false;
            }
            return true;
        }

        // ---- streaming quadtree: per-frame selection, uploads, eviction, drawing ----

        private Vector3 _selEye;
        private float _selEx = 1f, _selF = 1000f, _selOrthoPxPerMeter = 1f;
        private bool _selOrtho;
        private Func<QNode, bool> _visFn;
        private Func<QNode, double> _cellFn, _distFn;

        private Func<QNode, bool> _nearFn;

        /// <summary>The view frustum widened by 40% of the screen on every side: the prefetch zone.</summary>
        private bool NodeNearVisible(QNode n)
        {
            return IsBoxVisible((float)n.MinX, (float)n.MaxX, n.MinY, n.MaxY, (float)n.MinZ, (float)n.MaxZ, _selEye, _selEx, 0.4f);
        }

        private bool NodeVisible(QNode n)
        {
            return IsBoxVisible((float)n.MinX, (float)n.MaxX, n.MinY, n.MaxY, (float)n.MinZ, (float)n.MaxZ, _selEye, _selEx);
        }

        private double NodeDistance(QNode n)
        {
            double dx = Math.Max(Math.Max(n.MinX - _selEye.X, 0.0), _selEye.X - n.MaxX);
            double dz = Math.Max(Math.Max(n.MinZ - _selEye.Z, 0.0), _selEye.Z - n.MaxZ);
            double dy = 0.0;
            if (!_selOrtho)
            {
                double lo = n.MinY * _selEx, hi = n.MaxY * _selEx;
                dy = Math.Max(Math.Max(lo - _selEye.Y, 0.0), _selEye.Y - hi);
            }
            return Math.Sqrt(dx * dx + dz * dz + dy * dy);
        }

        private double NodeCellPixels(QNode n)
        {
            double cell = (n.MaxX - n.MinX) / TerrainQuadtree.Cells;
            if (_selOrtho) return cell * _selOrthoPxPerMeter;
            return cell * _selF / Math.Max(NodeDistance(n), NearPlane);
        }

        private void DrawQuadtree(Vector3 eye, float exaggeration, TerrainCameraState camera, int heightPx)
        {
            if (_tree == null) return;
            if (_visFn == null)
            {
                _visFn = NodeVisible; _cellFn = NodeCellPixels; _distFn = NodeDistance;
            }

            // Upload finished meshes: a few per frame so no frame stalls on a burst.
            int uploaded = 0;
            QNode up;
            var uploadClock = Stopwatch.StartNew();
            while (uploaded < 24 && (uploaded < 2 || uploadClock.ElapsedMilliseconds < (_throttled ? 30 : 6)) && _tree.TryDequeueUpload(out up))
            {
                TerrainChunk chunk = up.Cpu;
                if (chunk == null || up.Gpu != null) continue;
                var nb = new ChunkBuffers
                {
                    Vertices = CreateImmutable(chunk.Vertices, BindFlags.VertexBuffer),
                    Indices = CreateImmutable(chunk.Indices, BindFlags.IndexBuffer),
                    IndexCount = chunk.Indices.Length,
                    RangeStart = chunk.RangeStart,
                    BlockStart = chunk.BlockStart,
                };
                ComputeBounds(nb, chunk);
                up.Gpu = nb;
                up.Cpu = null;
                _gpuNodeCount++;
                uploaded++;
            }

            _selEye = eye;
            _selEx = exaggeration;
            _selOrtho = camera.Orthographic;
            _selF = (float)(heightPx / (2.0 * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0)));
            double nowMs = _frameClock.Elapsed.TotalMilliseconds;
            double frameMs = _lastSelectMs > 0 ? Math.Min(250.0, nowMs - _lastSelectMs) : 33.0;
            // Idle-throttled (5 / 2 fps from a timer): the gap between frames is deliberate, not cost.
            // Use the previous frame's MEASURED cost instead (CPU + GPU, see Terrain3DHost.MeasureFrame),
            // never below one vsync. 0 = not measured yet: the governor holds its speed-based decisions.
            if (Throttled) frameMs = _measuredFrameMs > 0 ? Math.Max(16.7, _measuredFrameMs) : 0;
            _tree.IdleThrottled = Throttled;
            // Straight down the relief is only shading: z16 cells (~12 m) are plenty and far cheaper than z20.
            _tree.MeshZoomCap = camera.Orthographic ? OrthoMeshZoomCap : TerrainQuadtree.MaxZoom;
            if (_resumeLogFrames > 0 && !Throttled)
            {
                Terrain3DLog.Write("resume frame " + (21 - _resumeLogFrames) + ": " + frameMs.ToString("0") + " ms, tau " + _tree.TauCellPixels.ToString("0.0"));
                _resumeLogFrames--;
            }
            _lastSelectMs = nowMs;
            if (_nearFn == null) _nearFn = NodeNearVisible;
            double msUpload = uploadClock.Elapsed.TotalMilliseconds;
            long tSel = Stopwatch.GetTimestamp();
            _tree.Select(camera.TargetX, camera.TargetZ, _visFn, _cellFn, _distFn, _drawNodes, _drawMasks, frameMs, _nearFn);
            double msSelect = (Stopwatch.GetTimestamp() - tSel) * 1000.0 / Stopwatch.Frequency;

            // The map waits until the terrain has settled: a complete first picture and a detail
            // threshold that has held steady (the governor is still swinging while it ramps in).
            // Time-based, not frame-based: at a throttled 3-5 fps "20 frames" is many seconds. Open when
            // tau has held 300 ms, or is already within 20% of its floor (the detail has all but arrived).
            double tau = _tree.TauCellPixels;
            double gateNow = _frameClock.Elapsed.TotalMilliseconds;
            if (Math.Abs(tau - _gateTau) > _gateTau * 0.02) { _gateTau = tau; _gateChangedMs = gateNow; }
            bool gateSteady = gateNow - _gateChangedMs >= 300.0 || tau <= TerrainQuadtree.BaseTauCellPixels * 1.2;
            if (!_mapGateOpen && _tree.PictureComplete && gateSteady)
            {
                _mapGateOpen = true;
                Terrain3DLog.Write("map gate open: first complete picture, tau steady at " + tau.ToString("0.0") + " px");
            }

            EvictNodes();
            long tMap = Stopwatch.GetTimestamp();
            UploadMapTextures();
            double msMap = (Stopwatch.GetTimestamp() - tMap) * 1000.0 / Stopwatch.Frequency;

            _context.OutputMerger.SetDepthStencilState(_depthWrite, 0);
            _context.InputAssembler.InputLayout = _terrainLayout;
            _context.VertexShader.Set(_terrainVs);
            _context.PixelShader.Set(_terrainPs);
            _context.PixelShader.SetSampler(0, _mapSampler);
            int stride = TerrainChunk.FloatsPerVertex * sizeof(float);
            int tris = 0, draws = 0;
            _boundEntry = null; _boundNode = null; _mapPsOn = false;
            bool useMap = DrapeEnabled && _mapStreamer != null;
            long tDraw = Stopwatch.GetTimestamp();
            for (int di = 0; di < _drawNodes.Count; di++)
            {
                var cb = _drawNodes[di].Gpu as ChunkBuffers;
                if (cb == null) continue;
                int mask = _drawMasks[di];
                QNode node = _drawNodes[di];

                _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(cb.Vertices, stride, 0));
                _context.InputAssembler.SetIndexBuffer(cb.Indices, Format.R16_UInt, 0);

                if (useMap && node.Z >= MapTileStreamer.MinZoom && cb.BlockStart != null)
                {
                    ResolveBlocks(node, camera);
                    DrawTextured(cb, node, mask, ref tris, ref draws);
                    continue;
                }
                BindRamp();
                if (mask == 0xF)
                {
                    _context.DrawIndexed(cb.IndexCount, 0, 0);
                    tris += cb.IndexCount / 3;
                    continue;
                }
                // Only some quarters: the others are drawn by finer nodes. Skirts go with it.
                for (int q = 0; q < 4; q++)
                {
                    if ((mask & (1 << q)) == 0) continue;
                    int start = cb.RangeStart[q], count = cb.RangeStart[q + 1] - start;
                    _context.DrawIndexed(count, start, 0);
                    tris += count / 3;
                }
                int skirt = cb.RangeStart[5] - cb.RangeStart[4];
                _context.DrawIndexed(skirt, cb.RangeStart[4], 0);
                tris += skirt / 3;
            }
            _context.PixelShader.SetShaderResource(0, null);
            TriangleCount = tris;
            double msDraw = (Stopwatch.GetTimestamp() - tDraw) * 1000.0 / Stopwatch.Frequency;

            // Anything still arriving or settling keeps the page at full frame rate (see the idle throttle).
            Busy = uploaded > 0 || _mapUploadedLast > 0 || _tree.QueuedCount > 0 || !_mapGateOpen ||
                   (_mapStreamer != null && _mapGateOpen && !_mapStreamer.Idle) ||
                   (_poiStreamer != null && _poiStreamer.Pending) ||
                   (_labels != null && (_labels.Busy || _labels.Fading));

            if (!FirstLoadDone && _mapGateOpen && _mapStreamer != null && _mapStreamer.Idle && _tree.QueuedCount == 0 &&
                uploaded == 0 && _mapUploadedLast == 0)
            {
                if (++_quietFrames >= 3) { FirstLoadDone = true; Terrain3DLog.Write("first load complete (terrain + map tiles)"); }
            }
            else _quietFrames = 0;

            _accUpload += msUpload; _accSelect += msSelect; _accMap += msMap; _accDraw += msDraw;
            if (msUpload + msSelect + msMap + msDraw > _maxCpu) _maxCpu = msUpload + msSelect + msMap + msDraw;
            _statFrames++;
            if (_statFrames >= 30)
            {
                double n = _statFrames;
                _statFrames = 0;
                TreeStats = _tree.Describe() + ", " + _gpuNodeCount + " on GPU, " + tris + " tris, " + draws + " draws" +
                            (_mapStreamer != null ? "; map " + _mapTex.Count + " tex, " + _mapStreamer.Queued + " queued, " + _mapStreamer.Delivered + " done, " + _mapStreamer.Failed + " failed" : "") +
                            "; cpu ms/frame: select " + (_accSelect / n).ToString("0.0") + ", mesh up " + (_accUpload / n).ToString("0.0") +
                            ", map up " + (_accMap / n).ToString("0.0") + ", draw " + (_accDraw / n).ToString("0.0") + " (worst " + _maxCpu.ToString("0") + ")" +
                            (_budget != null ? "; memory: " + _budget.Text : "") +
                            (_labels != null ? "; text " + _labels.StatShown + " shown (" + _labels.StatAccepted + " placed of " + _labels.StatEligible + " eligible, roads " + _labels.StatLinesPlaced + " of " + _labels.StatLinesCandidates + ", pass " + _labels.StatPassMs.ToString("0") + " ms)" : "") +
                            (camera.Orthographic ? OrthoZoomText(camera) : "") +
                            "; builds base " + _tree.WantedBase + " visible " + _tree.WantedVisible + " stone " + _tree.WantedStone + " prefetch " + _tree.WantedPrefetch;
                _accUpload = _accSelect = _accMap = _accDraw = _maxCpu = 0;
            }
        }

        // The 2D map's hillshade settings per display zoom (hillshadeAndSlope has_5 .. has_16 in the style): shade-zFactor and
        // centre opacity; max opacity is 0.45 throughout. Both opacities are scaled by 0.6, as the 2D map does on request.
        private static readonly float[] ShadeZFactor = { 18f, 13f, 10f, 6f, 5f, 3.5f, 3.2f, 2.3f, 2.1f, 1.8f, 1.4f, 1.2f };
        private static readonly float[] ShadeCenter = { 0.20f, 0.20f, 0.24f, 0.28f, 0.28f, 0.32f, 0.32f, 0.32f, 0.32f, 0.275f, 0.275f, 0.275f };
        private const float ShadeOpacityScale = 0.6f, ShadeMaxOpacity = 0.45f;
        /// <summary>Slope gain in the tilted view: the geometry already shows the relief there, so a gentler gain than the top-down one.</summary>
        private const float ShadeGainTilted = 3.0f;

        /// <summary>Map zoom of the top-down view in the 2D map's terms (fractional); 15 when it cannot be told.</summary>
        private double OrthoDisplayZoom(TerrainCameraState camera)
        {
            if (_field == null || _mapStreamer == null || _selOrthoPxPerMeter <= 0f) return 15.0;
            double lat, lon;
            _field.LocalToLatLon(camera.TargetX, camera.TargetZ, out lat, out lon);
            double mpp = 1.0 / _selOrthoPxPerMeter;
            double equatorMpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / _mapStreamer.TileSize;
            return Math.Log(equatorMpp / mpp, 2);
        }

        private Vector4 ShadeFor(TerrainCameraState camera)
        {
            int zd = 15;
            if (camera.Orthographic) zd = (int)Math.Floor(OrthoDisplayZoom(camera) + 0.5);
            int idx = Math.Max(5, Math.Min(16, zd)) - 5;
            float k = camera.Orthographic ? 8f * ShadeZFactor[idx] : ShadeGainTilted;
            return new Vector4(k, ShadeCenter[idx] * ShadeOpacityScale, ShadeMaxOpacity * ShadeOpacityScale, 0f);
        }

        /// <summary>Top-down scale expressed as the old 2D map's zoom: metres per screen pixel, the fractional zoom
        /// whose tiles are shown 1:1 at that scale, and the tile zoom the texture choice picks for it.</summary>
        private string OrthoZoomText(TerrainCameraState camera)
        {
            if (_field == null || _mapStreamer == null || _selOrthoPxPerMeter <= 0f) return "";
            double lat, lon;
            _field.LocalToLatLon(camera.TargetX, camera.TargetZ, out lat, out lon);
            double mpp = 1.0 / _selOrthoPxPerMeter;
            double equatorMpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / _mapStreamer.TileSize;
            double zoom2D = Math.Log(equatorMpp / mpp, 2);
            return "; top-down " + mpp.ToString("0.00") + " m/px = 2D zoom " + zoom2D.ToString("0.00") + " (texture z" + (int)Math.Max(MapTileStreamer.MinZoom, Math.Min(MapTileStreamer.MaxZoom, Math.Ceiling(zoom2D + Math.Log(MapTexelTarget, 2)))) + ")";
        }

        private double _accUpload, _accSelect, _accMap, _accDraw, _maxCpu;
        private int _mapUploadedLast;

        /// <summary>The last frame uploaded something, or loads/refinement are still in progress.</summary>
        public bool Busy;

        /// <summary>Set by the page while it redraws from its slow idle timer.</summary>
        public bool Throttled
        {
            get { return _throttled; }
            // On either switch, forget the last frame time: the first gap across the switch (up to
            // 500 ms) is the timer's, not a frame's cost.
            set { if (value != _throttled) { if (!value) _resumeLogFrames = 20; _throttled = value; _measuredFrameMs = 0; _lastSelectMs = 0; } }
        }
        private bool _throttled;
        private int _resumeLogFrames;
        private double _measuredFrameMs, _accMeasCpu, _accMeasGpu;
        private int _measCount;

        /// <summary>One idle frame's cost: CPU until the commands were flushed, then GPU until done.
        /// Negative = measuring failed (the governor then holds).</summary>
        public void ReportMeasuredFrame(double cpuMs, double gpuMs)
        {
            if (cpuMs < 0) { _measuredFrameMs = 0; return; }
            _measuredFrameMs = Math.Max(cpuMs, gpuMs);      // CPU and GPU overlap at full rate: the larger one is the closer estimate
            _accMeasCpu += cpuMs; _accMeasGpu += gpuMs; _measCount++;
            if (_measCount >= 10)
            {
                Terrain3DLog.Write("idle frame cost (avg of 10): cpu " + (_accMeasCpu / _measCount).ToString("0.0") +
                                   " ms + gpu " + (_accMeasGpu / _measCount).ToString("0.0") + " ms, tau " +
                                   (_tree != null ? _tree.TauCellPixels.ToString("0.0") : "-"));
                _accMeasCpu = _accMeasGpu = 0; _measCount = 0;
            }
        }
        private bool _mapGateOpen;
        private double _gateTau;
        private double _gateChangedMs;
        private int _quietFrames;

        /// <summary>Latched: the first complete load (terrain + map tiles) has finished. Until then the page must not throttle.</summary>
        public bool FirstLoadDone;

        // ---- map textures, decoupled from the mesh level of detail ----
        // A texture tile is chosen by on-screen texel density only. A mesh node is split into 16 blocks
        // (4x4 of 8x8 cells); each block uses the finest RESIDENT tile that covers it, looking up to the
        // ancestors and at most two zoom levels finer than the node. A tile that is already good enough
        // (>= 0.9 texels per pixel; was 0.7, which kept the coarser zoom's sparser labels too long) is never replaced and nothing coarser is requested again, so the
        // mesh level changing never changes the map; only a clearly blurrier tile asks for a sharper
        // one (>= 1.0 texels per pixel), after the coarse z10 underlay.
        private readonly MapTexEntry[] _blkE = new MapTexEntry[16];
        private MapTexEntry _skirtE;
        private MapTexEntry _boundEntry;
        private QNode _boundNode;
        private bool _mapPsOn;

        private void ResolveBlocks(QNode n, TerrainCameraState camera)
        {
            int Z = n.Z;
            int minZ = MapTileStreamer.MinZoom;
            int zFine = Math.Min(Z + 2, MapTileStreamer.MaxZoom);
            // Far ground gets no sharper map than its distance deserves (same caps as the mesh).
            if (!_selOrtho) zFine = Math.Max(minZ, Math.Min(zFine, TerrainQuadtree.DistanceZoomCap(NodeDistance(n))));

            // The level is chosen by texel density alone, for the 2D map's look: one tile pixel per screen pixel
            // (between 0.71 and 1.41 texels per pixel). A finer tile that happens to be resident from an earlier,
            // closer view is NOT used when the right one is - it would shrink every line and letter.
            int zIdeal = zFine;
            double prio = 0;
            if (_mapGateOpen)
            {
                double ppm = _selOrtho ? _selOrthoPxPerMeter : _selF / Math.Max(NodeDistance(n), NearPlane);
                double d0 = (_mapStreamer.TileSize / Math.Max(1.0, n.MaxX - n.MinX)) / Math.Max(1e-6, ppm);   // texels/pixel at zoom Z
                zIdeal = Math.Max(minZ, Math.Min(zFine, Z + (int)Math.Ceiling(Math.Log(MapTexelTarget / d0, 2))));
                double dx = Math.Max(Math.Max(n.MinX - camera.TargetX, 0.0), camera.TargetX - n.MaxX);
                double dz = Math.Max(Math.Max(n.MinZ - camera.TargetZ, 0.0), camera.TargetZ - n.MaxZ);
                prio = Math.Sqrt(dx * dx + dz * dz);
            }

            long lastReq = -1;
            for (int b = 0; b < 16; b++)
            {
                int q = b >> 2, s = b & 3;
                int fx = n.X * 4 + (((q & 1) << 1) | (s & 1));
                int fy = n.Y * 4 + (((q >> 1) << 1) | (s >> 1));        // block coordinates at zoom Z+2
                MapTexEntry e = null;
                // Preference: the ideal level, then finer ones, then coarser ones.
                int zTry = zIdeal;
                for (int step = 0; step <= zFine - minZ + 1 && e == null; step++)
                {
                    int zz;
                    if (step == 0) zz = zIdeal;
                    else if (zIdeal + step <= zFine) zz = zIdeal + step;
                    else zz = zIdeal - (step - (zFine - zIdeal));
                    if (zz < minZ || zz > zFine) continue;
                    int d = Z + 2 - zz;
                    if (_mapTex.TryGetValue(MapTileStreamer.Key(zz, fx >> d, fy >> d), out e)) { e.LastUsedFrame = _mapFrame; break; }
                    e = null;
                }
                _blkE[b] = e;

                if (_mapGateOpen && (e == null || e.Z < zIdeal))
                {
                    int d2 = Z + 2 - zIdeal;
                    int tx = fx >> d2, ty = fy >> d2;
                    long k = MapTileStreamer.Key(zIdeal, tx, ty);
                    if (k != lastReq)
                    {
                        lastReq = k;
                        _mapStreamer.Request(zIdeal, tx, ty, prio);
                    }
                    if (e == null)
                    {
                        int d3 = Z - minZ;
                        _mapStreamer.Request(minZ, n.X >> d3, n.Y >> d3, prio - 1e5);      // coarse underlay first
                    }
                }
            }

            // Skirts hang off all four edges: they take the node-level tile (or an ancestor's).
            _skirtE = null;
            for (int z = Math.Min(Z, MapTileStreamer.MaxZoom); z >= minZ; z--)
            {
                int d = Z - z;
                MapTexEntry e;
                if (_mapTex.TryGetValue(MapTileStreamer.Key(z, n.X >> d, n.Y >> d), out e)) { e.LastUsedFrame = _mapFrame; _skirtE = e; break; }
            }
            if (_skirtE == null) _skirtE = _blkE[0];
        }

        private void BindRamp()
        {
            if (_mapPsOn) { _context.PixelShader.Set(_terrainPs); _mapPsOn = false; }
        }

        private void BindMap(MapTexEntry e, QNode n)
        {
            if (!(_boundEntry == e && _boundNode == n))
            {
                // node-uv -> tile-uv: scale 2^(z - Z), offset X*scale - tileX (all powers of two, exact).
                double s = e.Z >= n.Z ? (double)(1 << (e.Z - n.Z)) : 1.0 / (1 << (n.Z - e.Z));
                var xf = new Vector4((float)s, (float)s, (float)(n.X * s - e.X), (float)(n.Y * s - e.Y));
                DataStream xs;
                _context.MapSubresource(_uvXformBuffer, MapMode.WriteDiscard, MapFlags.None, out xs);
                using (xs) xs.Write(xf);
                _context.UnmapSubresource(_uvXformBuffer, 0);
                _context.PixelShader.SetShaderResource(0, e.View);
                _boundEntry = e; _boundNode = n;
            }
            if (!_mapPsOn)
            {
                _context.PixelShader.Set(_terrainMapPs);
                _context.PixelShader.SetConstantBuffer(1, _uvXformBuffer);
                _mapPsOn = true;
            }
        }

        private void DrawRange(MapTexEntry e, QNode n, int start, int end, ref int tris, ref int draws)
        {
            int count = end - start;
            if (count <= 0) return;
            if (e == null) BindRamp(); else BindMap(e, n);
            _context.DrawIndexed(count, start, 0);
            tris += count / 3;
            draws++;
        }

        private void DrawTextured(ChunkBuffers cb, QNode n, int mask, ref int tris, ref int draws)
        {
            int[] bs = cb.BlockStart;
            if (mask == 0xF)
            {
                bool same = true;
                for (int b = 1; b < 16 && same; b++) same = _blkE[b] == _blkE[0];
                if (same && _skirtE == _blkE[0])
                {
                    DrawRange(_blkE[0], n, 0, cb.IndexCount, ref tris, ref draws);
                    return;
                }
            }
            for (int q = 0; q < 4; q++)
            {
                if ((mask & (1 << q)) == 0) continue;
                int b0 = q * 4;
                if (_blkE[b0] == _blkE[b0 + 1] && _blkE[b0] == _blkE[b0 + 2] && _blkE[b0] == _blkE[b0 + 3])
                {
                    DrawRange(_blkE[b0], n, bs[b0], b0 + 4 < 16 ? bs[b0 + 4] : bs[16], ref tris, ref draws);
                }
                else
                {
                    for (int b = b0; b < b0 + 4; b++)
                        DrawRange(_blkE[b], n, bs[b], b + 1 < 16 ? bs[b + 1] : bs[16], ref tris, ref draws);
                }
            }
            DrawRange(_skirtE, n, bs[16], cb.IndexCount, ref tris, ref draws);
        }

        /// <summary>Uploads finished map tiles (a few per frame, time-boxed) and trims the cache.</summary>
        private void UploadMapTextures()
        {
            _mapUploadedLast = 0;
            if (_mapStreamer == null) return;
            _mapFrame++;
            if (_budget != null && _budget.Update(_frameClock.Elapsed.TotalMilliseconds, _mapTex.Count, _gpuNodeCount)) { MaxMapTextures = _budget.Textures; MaxGpuNodes = _budget.Nodes; }

            var clock = Stopwatch.StartNew();
            int count = 0;
            MapTileStreamer.Ready r;
            int maxTex = _throttled ? 12 : 3, texMs = _throttled ? 40 : 5;
            while (count < maxTex && (count < 1 || clock.ElapsedMilliseconds < texMs) && _mapStreamer.TryDequeueReady(out r))
            {
                if (_mapTex.ContainsKey(r.Key) || r.Texture == null) continue;
                TerrainTexture tex = r.Texture;
                var streams = new List<DataStream>();
                try
                {
                    var boxes = new DataBox[tex.Levels.Length];
                    for (int level = 0; level < tex.Levels.Length; level++)
                    {
                        var stream = DataStream.Create(tex.Levels[level], true, false);
                        streams.Add(stream);
                        boxes[level] = new DataBox(stream.DataPointer, Math.Max(1, tex.Width >> level) * 4, 0);
                    }
                    var texture = new Texture2D(_device, new Texture2DDescription
                    {
                        Width = tex.Width,
                        Height = tex.Height,
                        MipLevels = tex.Levels.Length,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                    }, boxes);
                    if (_labels != null && r.Labels != null)
                        _labels.AddTile(r.Key, (int)(r.Key >> 48), (int)((r.Key >> 24) & 0xFFFFFF), (int)(r.Key & 0xFFFFFF), r.Labels, r.Lines);
                    _mapTex[r.Key] = new MapTexEntry
                    {
                        Texture = texture,
                        View = new ShaderResourceView(_device, texture),
                        LastUsedFrame = _mapFrame,
                        Z = (int)(r.Key >> 48),
                        X = (int)((r.Key >> 24) & 0xFFFFFF),
                        Y = (int)(r.Key & 0xFFFFFF),
                    };
                    count++;
                    _mapUploadedLast++;
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("map texture upload EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    foreach (var st in streams) st.Dispose();
                }
            }

            if (_mapTex.Count > MaxMapTextures)
            {
                // Soft limit: only textures unused for ~2 s go. Far over it (a hard cap), anything not
                // drawn in the last few frames may go - the textures in use this frame are never touched.
                int age = _mapTex.Count > MaxMapTextures + Math.Max(15, MaxMapTextures / 4) ? 5 : 60;
                var old = new List<KeyValuePair<long, MapTexEntry>>();
                foreach (var kv in _mapTex)
                    if (_mapFrame - kv.Value.LastUsedFrame > age) old.Add(kv);
                old.Sort((a, b) => a.Value.LastUsedFrame.CompareTo(b.Value.LastUsedFrame));
                int evict = Math.Min(old.Count, _mapTex.Count - (MaxMapTextures - Math.Max(5, MaxMapTextures / 10)));
                for (int i = 0; i < evict; i++)
                {
                    old[i].Value.View.Dispose();
                    old[i].Value.Texture.Dispose();
                    _mapTex.Remove(old[i].Key);
                    if (_labels != null) _labels.RemoveTile(old[i].Key);
                    _mapStreamer.Forget(old[i].Key);
                }
            }
        }

        private int _statFrames;
        private readonly Stopwatch _frameClock = Stopwatch.StartNew();
        private double _lastSelectMs;

        /// <summary>Frees the GPU buffers of nodes that have not been drawn for a while once too many
        /// are resident. They are simply rebuilt from the cached terrain tile if needed again.</summary>
        private void EvictNodes()
        {
            if (_gpuNodeCount <= MaxGpuNodes) return;
            int frame = _tree.Frame;
            var candidates = new List<QNode>();
            foreach (QNode n in _tree.AllNodes)
                if (n.Gpu != null && frame - n.LastUsedFrame > 90) candidates.Add(n);
            candidates.Sort((a, b) => a.LastUsedFrame.CompareTo(b.LastUsedFrame));
            int evict = Math.Min(candidates.Count, _gpuNodeCount - (MaxGpuNodes - Math.Max(10, MaxGpuNodes / 20)));
            for (int i = 0; i < evict; i++)
            {
                var cb = candidates[i].Gpu as ChunkBuffers;
                if (cb != null) { cb.Vertices.Dispose(); cb.Indices.Dispose(); }
                _tree.Forget(candidates[i]);
                _gpuNodeCount--;
            }
        }

        private float Drop(float x, float z)
        {
            float dx = x - _lastEye.X, dz = z - _lastEye.Z;
            return _lastCurvature * (dx * dx + dz * dz) * (0.5f / EarthRadiusMeters);
        }

        /// <summary>True if terrain stands between the eye and <paramref name="target"/> (given in
        /// RENDERED space, i.e. altitude already exaggerated).</summary>
        private bool _lastOrtho;

        private bool IsOccluded(Vector3 target)
        {
            if (_lastOrtho) return false;   // straight down: nothing can stand between eye and ground
            const int steps = 48;
            for (int i = 1; i < steps; i++)
            {
                float t = i / (float)steps;
                if (t > 0.97f) break;                        // the last few % are the slope the icon stands on
                Vector3 pt = _lastEye + (target - _lastEye) * t;
                float ground = (_heights.HeightAt(pt.X, pt.Z) - Drop(pt.X, pt.Z)) * _lastExaggeration;
                if (pt.Y < ground - 4f) return true;
            }
            return false;
        }

        private SharpDX.Direct3D11.Buffer CreateImmutable<T>(T[] data, BindFlags bind) where T : struct
        {
            using (var stream = DataStream.Create(data, true, false))
                return new SharpDX.Direct3D11.Buffer(_device, stream, new BufferDescription
                {
                    SizeInBytes = data.Length * Utilities.SizeOf<T>(),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = bind,
                });
        }

        /// <summary>The map style changed: drop everything drawn from the old style (map textures, label placements, POIs) and start
        /// streaming again with whatever style is now selected. The terrain itself is untouched. UI thread, between frames.</summary>
        public void ReloadMap()
        {
            if (_tree == null || _field == null) return;
            if (_mapStreamer != null) _mapStreamer.Cancel();
            if (_poiStreamer != null) _poiStreamer.Cancel();
            if (_labels != null) _labels.Cancel();
            foreach (var e in _mapTex.Values) { e.View.Dispose(); e.Texture.Dispose(); }
            _mapTex.Clear();
            _boundEntry = null; _skirtE = null;
            for (int i = 0; i < _blkE.Length; i++) _blkE[i] = null;
            foreach (var g in _poiIcons.Values) { g.View.Dispose(); g.Texture.Dispose(); }
            _poiIcons.Clear();
            if (_pickables.Count > _poiStaticPicks) _pickables.RemoveRange(_poiStaticPicks, _pickables.Count - _poiStaticPicks);
            _poiQuadCount = 0; _lineQuadCount = 0; _lineVersion = -1; _lineZoom = -1; _poiGroupVersion = -1; _poiGroupZoom = -1;
            _mapStreamer = new MapTileStreamer(_field);
            _labels = new LabelSystem(_field, _heights, UiScale, Terrain3DLog.Write);
            _poiStreamer = new PoiStreamer(_field, _heights);
            _lastLabelVersion = -1;
            Terrain3DLog.Write("map reloaded for style " + MapyCzWpClientRT.Core.MapStyleSettings.Current.Id);
        }

        private void ReleaseScene()
        {
            foreach (var c in _chunks)
            {
                c.Vertices.Dispose(); c.Indices.Dispose();
                for (int q = 0; q < 4; q++)
                {
                    if (c.MapViews[q] != null) c.MapViews[q].Dispose();
                    if (c.MapTextures[q] != null) c.MapTextures[q].Dispose();
                }
            }
            _chunks.Clear();
            foreach (var c in _farChunks) { c.Vertices.Dispose(); c.Indices.Dispose(); }
            _farChunks.Clear();
            if (_tree != null)
            {
                foreach (QNode n in _tree.AllNodes)
                {
                    var cb = n.Gpu as ChunkBuffers;
                    if (cb != null) { cb.Vertices.Dispose(); cb.Indices.Dispose(); }
                }
                _tree.ResetGpu();
            }
            _tree = null;
            if (_mapStreamer != null) { _mapStreamer.Cancel(); _mapStreamer = null; }
            if (_poiStreamer != null) { _poiStreamer.Cancel(); _poiStreamer = null; }
            if (_labels != null) { _labels.Cancel(); _labels = null; }
            foreach (var g in _poiIcons.Values) { g.View.Dispose(); g.Texture.Dispose(); }
            _poiIcons.Clear();
            _poiQuadCount = 0; _poiStaticPicks = 0;
            _mapGateOpen = false; _gateChangedMs = 0; _gateTau = 0; _quietFrames = 0; FirstLoadDone = false;
            _boundEntry = null; _boundNode = null; _skirtE = null;
            for (int i = 0; i < _blkE.Length; i++) _blkE[i] = null;
            foreach (var e in _mapTex.Values) { e.View.Dispose(); e.Texture.Dispose(); }
            _mapTex.Clear();
            _heights = null;
            _drawNodes.Clear();
            _gpuNodeCount = 0;
            foreach (var b in _billboards) DisposeBillboard(b);
            _billboards.Clear();
            foreach (var p in _placeLabels) DisposeBillboard(p.Buffers);
            _placeLabels.Clear();
            _pickables.Clear();
            _hasFrame = false;
            TriangleCount = 0;
            BillboardCount = 0;
            _field = null;
        }

        private void EnsureDepthBuffer(int width, int height)
        {
            if (_depthView != null && _depthWidth == width && _depthHeight == height) return;
            _depthView?.Dispose();
            _depthTexture?.Dispose();
            _depthTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D24_UNorm_S8_UInt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil,
            });
            _depthView = new DepthStencilView(_device, _depthTexture);
            _depthWidth = width;
            _depthHeight = height;
        }

        /// <summary>Draws one frame into <paramref name="target"/> (already cleared by the
        /// caller). Does nothing visible until SetScene has been called.</summary>
        public void Render(RenderTargetView target, int widthPx, int heightPx, TerrainCameraState camera, float exaggeration)
        {
            widthPx = Math.Max(1, widthPx);
            heightPx = Math.Max(1, heightPx);
            EnsureDepthBuffer(widthPx, heightPx);
            _context.ClearDepthStencilView(_depthView, DepthStencilClearFlags.Depth, 1.0f, 0);
            if (_field == null) return;

            camera.Clamp();
            double ex, ey, ez, lx, ly, lz;
            camera.ComputeEye(_heights ?? (IHeightSource)_field, exaggeration, out ex, out ey, out ez, out lx, out ly, out lz);

            Vector3 eye = new Vector3((float)ex, (float)ey, (float)ez);
            float aspect = (float)widthPx / heightPx;
            Matrix view, proj;
            _lastOrtho = camera.Orthographic;
            if (camera.Orthographic)
            {
                // Straight down; screen-up is the compass bearing the camera looks toward.
                double yawRad = camera.YawDegrees * Math.PI / 180.0;
                view = Matrix.LookAtLH(eye, new Vector3((float)lx, (float)ly, (float)lz),
                                       new Vector3((float)Math.Sin(yawRad), 0f, (float)Math.Cos(yawRad)));
                float h = (float)(2.0 * camera.Distance * Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0));
                proj = Matrix.OrthoLH(h * aspect, h, 100f, 40000f * Math.Max(1f, exaggeration));
                _selOrthoPxPerMeter = heightPx / h;
            }
            else
            {
                view = Matrix.LookAtLH(eye, new Vector3((float)lx, (float)ly, (float)lz), Vector3.UnitY);
                proj = Matrix.PerspectiveFovLH((float)(TerrainCameraState.FovDegrees * Math.PI / 180.0), aspect, NearPlane, FarPlane);
            }
            // Flat map in 2D: no fog (distance means nothing) and no Earth curvature.
            float curvature = camera.Orthographic ? 0f : Curvature;

            double yawR = camera.YawDegrees * Math.PI / 180.0;
            var constants = new FrameConstants
            {
                ViewProj = Matrix.Transpose(view * proj),
                CameraPos = eye,
                Exaggeration = exaggeration,
                SunDir = Vector3.Normalize(new Vector3(-0.45f, -0.65f, 0.55f)),
                FogDensity = camera.Orthographic ? 0f : 0.000015f,
                // Ambient + sun*cos: flat ground 0.88, a slope facing the sun at most ~1.08, shade 0.46.
                // (Was 0.34 + 1.0*cos: flat 1.0, sun-facing slopes 1.34 -> clipped to white.)
                SunColor = new Vector3(0.62f, 0.58f, 0.50f),
                MinElev = RampMinElevation,
                AmbientColor = new Vector3(0.46f, 0.48f, 0.54f),
                MaxElev = RampMaxElevation,
                FogColor = new Vector3(SkyColor.Red, SkyColor.Green, SkyColor.Blue),
                Curvature = curvature,
                ViewportPx = new Vector2(widthPx, heightPx),
                TexRect = new Vector4((float)_field.MinX, (float)_field.MinZ, (float)_field.MaxX, (float)_field.MaxZ),
                ScreenAxes = new Vector4((float)Math.Cos(yawR), (float)-Math.Sin(yawR), (float)Math.Sin(yawR), (float)Math.Cos(yawR)),
                ShadeParams = ShadeFor(camera),
            };

            DataStream cbStream;
            _context.MapSubresource(_constants, MapMode.WriteDiscard, MapFlags.None, out cbStream);
            using (cbStream) cbStream.Write(constants);
            _context.UnmapSubresource(_constants, 0);

            _lastViewProj = view * proj;
            _lastEye = eye;
            _lastWidthPx = widthPx;
            _lastHeightPx = heightPx;
            _lastExaggeration = exaggeration;
            _lastCurvature = curvature;
            _hasFrame = true;

            _context.OutputMerger.SetRenderTargets(_depthView, target);
            _context.Rasterizer.SetViewport(new Viewport(0, 0, widthPx, heightPx, 0f, 1f));
            _context.Rasterizer.State = _rasterizer;
            _context.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleList;
            _context.VertexShader.SetConstantBuffer(0, _constants);
            _context.PixelShader.SetConstantBuffer(0, _constants);

            // ---- terrain ----
            _context.OutputMerger.SetDepthStencilState(_depthWrite, 0);
            _context.OutputMerger.SetBlendState(null);
            _context.InputAssembler.InputLayout = _terrainLayout;
            _context.VertexShader.Set(_terrainVs);
            _context.PixelShader.SetSampler(0, _mapSampler);
            int stride = TerrainChunk.FloatsPerVertex * sizeof(float);
            ExtractFrustum(_lastViewProj);
            int culled = 0;
            foreach (ChunkBuffers chunk in _chunks)
            {
                if (!IsChunkVisible(chunk, eye, exaggeration)) { culled++; continue; }
                _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(chunk.Vertices, stride, 0));
                _context.InputAssembler.SetIndexBuffer(chunk.Indices, Format.R16_UInt, 0);

                // Four quadrants, each its own draw: a quadrant whose map tile has arrived is drawn
                // with it, the rest keep the altitude colour ramp until theirs does.
                for (int q = 0; q < 4; q++)
                {
                    int start = chunk.RangeStart[q], count = chunk.RangeStart[q + 1] - start;
                    if (count <= 0) continue;
                    if (DrapeEnabled && chunk.MapViews[q] != null)
                    {
                        _context.PixelShader.Set(_terrainTexPs);
                        _context.PixelShader.SetShaderResource(0, chunk.MapViews[q]);
                        _context.PixelShader.SetConstantBuffer(1, _tileOffsetBuffers[q]);
                    }
                    else
                    {
                        _context.PixelShader.Set(_terrainPs);
                    }
                    _context.DrawIndexed(count, start, 0);
                }

                // Skirts (strips hanging below the block's edge) in the plain ramp.
                int skirts = chunk.RangeStart[5] - chunk.RangeStart[4];
                if (skirts > 0)
                {
                    _context.PixelShader.Set(_terrainPs);
                    _context.DrawIndexed(skirts, chunk.RangeStart[4], 0);
                }
            }
            _context.PixelShader.SetShaderResource(0, null);

            DrawQuadtree(eye, exaggeration, camera, heightPx);

            // Distant rings: ramp colour only, quadrants and skirts in a single draw per chunk.
            if (_farChunks.Count > 0)
            {
                _context.PixelShader.Set(_terrainPs);
                foreach (ChunkBuffers chunk in _farChunks)
                {
                    if (!IsChunkVisible(chunk, eye, exaggeration)) { culled++; continue; }
                    _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(chunk.Vertices, stride, 0));
                    _context.InputAssembler.SetIndexBuffer(chunk.Indices, Format.R16_UInt, 0);
                    _context.DrawIndexed(chunk.RangeStart[5], 0, 0);
                }
            }

            // ---- POI billboards: depth-TESTED (a ridge hides icons behind it) but not
            // depth-WRITTEN (transparent edges must not punch holes in anything drawn after). ----
            UpdatePois(eye, camera, widthPx, heightPx);
            if (_lineQuadCount > 0)
            {
                _context.OutputMerger.SetDepthStencilState(_lastOrtho ? _depthOff : _depthNoWrite, 0);
                _context.OutputMerger.SetBlendState(_alphaBlend);
                _context.InputAssembler.InputLayout = _lineLayout;
                _context.VertexShader.Set(_lineVs);
                _context.PixelShader.Set(_linePs);
                _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_lineVb, LineFloatsPerVertex * sizeof(float), 0));
                _context.InputAssembler.SetIndexBuffer(_lineIb, Format.R16_UInt, 0);
                _context.DrawIndexed(_lineQuadCount * 6, 0, 0);
                _context.OutputMerger.SetBlendState(null);
            }
            if (_billboards.Count > 0 || _placeLabels.Count > 0 || _poiQuadCount > 0)
            {
                // Straight down nothing can stand between the camera and an icon: no depth test at all.
                _context.OutputMerger.SetDepthStencilState(_lastOrtho ? _depthOff : _depthNoWrite, 0);
                _context.InputAssembler.InputLayout = _billboardLayout;
                _context.VertexShader.Set(_billboardVs);
                _context.PixelShader.Set(_billboardPs);
                _context.PixelShader.SetSampler(0, _sampler);
                int bbStride = PoiBillboardGroup.FloatsPerVertex * sizeof(float);

                // Place names go UNDER the icons and summit labels, and any name that would overlap
                // one of them, or a more important name, is skipped this frame. Done on the CPU per
                // frame with the same projection picking uses: <= ~40 names, trivial cost.
                if (PlaceNamesEnabled && _placeLabels.Count > 0)
                {
                    foreach (PlaceLabelItem item in VisiblePlaceLabels(widthPx, heightPx))
                    {
                        _context.OutputMerger.SetBlendState(_premultipliedBlend);
                        _context.PixelShader.SetShaderResource(0, item.Buffers.View);
                        _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(item.Buffers.Vertices, bbStride, 0));
                        _context.InputAssembler.SetIndexBuffer(item.Buffers.Indices, Format.R16_UInt, 0);
                        _context.DrawIndexed(item.Buffers.IndexCount, 0, 0);
                    }
                }

                if (_poiQuadCount > 0)
                {
                    _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_poiVb, bbStride, 0));
                    _context.InputAssembler.SetIndexBuffer(_poiIb, Format.R16_UInt, 0);
                    _context.OutputMerger.SetBlendState(_alphaBlend);
                    for (int g = 0; g < _poiGroupIcon.Count; g++)
                    {
                        _context.PixelShader.SetShaderResource(0, _poiIcons[_poiGroupIcon[g]].View);
                        _context.DrawIndexed(_poiGroupCount[g] * 6, _poiGroupStart[g] * 6, 0);
                    }
                }

                foreach (BillboardBuffers group in _billboards)
                {
                    _context.OutputMerger.SetBlendState(group.Premultiplied ? _premultipliedBlend : _alphaBlend);
                    _context.PixelShader.SetShaderResource(0, group.View);
                    _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(group.Vertices, bbStride, 0));
                    _context.InputAssembler.SetIndexBuffer(group.Indices, Format.R16_UInt, 0);
                    _context.DrawIndexed(group.IndexCount, 0, 0);
                }
                _context.PixelShader.SetShaderResource(0, null);
                _context.OutputMerger.SetBlendState(null);
            }

            DrawMapText(eye, widthPx, heightPx, exaggeration);
        }

        // ---- map text: snapshot -> placement worker, per-frame quads, one draw call ----

        private void DrawMapText(Vector3 eye, int widthPx, int heightPx, float exaggeration)
        {
            if (_labels == null || !PlaceNamesEnabled || _field == null) return;

            // Send a snapshot to the placement worker: at most ~4 per second, and only when the view,
            // the label set or the on-screen icons changed.
            double now = _frameClock.Elapsed.TotalMilliseconds;
            Matrix m = _lastViewProj;
            _vpScratch[0] = m.M11; _vpScratch[1] = m.M12; _vpScratch[2] = m.M13; _vpScratch[3] = m.M14;
            _vpScratch[4] = m.M21; _vpScratch[5] = m.M22; _vpScratch[6] = m.M23; _vpScratch[7] = m.M24;
            _vpScratch[8] = m.M31; _vpScratch[9] = m.M32; _vpScratch[10] = m.M33; _vpScratch[11] = m.M34;
            _vpScratch[12] = m.M41; _vpScratch[13] = m.M42; _vpScratch[14] = m.M43; _vpScratch[15] = m.M44;
            bool moved = false;
            for (int i = 0; i < 16; i++) if (_vpScratch[i] != _lastLabelVp[i]) { moved = true; break; }
            int version = _labels.Version;
            double minGap = Throttled ? 500.0 : 250.0;
            if (!_labels.Busy && now - _lastLabelRequestMs >= minGap && (moved || version != _lastLabelVersion || !_labelsDrawnLast))
            {
                _lastLabelRequestMs = now;
                _lastLabelVersion = version;
                Array.Copy(_vpScratch, _lastLabelVp, 16);

                var inUse = new HashSet<long>();
                foreach (var kv in _mapTex) if (_mapFrame - kv.Value.LastUsedFrame < 40) inUse.Add(kv.Key);

                var obstacles = new float[_pickables.Count * 4];
                int oc = 0;
                foreach (TerrainPickable p in _pickables)
                {
                    float l, t, r, b, w;
                    if (!ScreenRect(p, out l, out t, out r, out b, out w)) continue;
                    if (r < 0 || l > widthPx || b < 0 || t > heightPx) continue;
                    obstacles[oc * 4] = l; obstacles[oc * 4 + 1] = t; obstacles[oc * 4 + 2] = r; obstacles[oc * 4 + 3] = b;
                    oc++;
                }
                _labels.RequestPass(new LabelSnapshot
                {
                    ViewProj = (float[])_vpScratch.Clone(),
                    EyeX = eye.X, EyeY = eye.Y, EyeZ = eye.Z,
                    Exaggeration = exaggeration, Curvature = _lastCurvature,
                    Width = widthPx, Height = heightPx, Ortho = _lastOrtho,
                    InUse = inUse, Obstacles = obstacles, ObstacleCount = oc,
                });
            }

            int quads = _labels.BuildQuads(_vpScratch, eye.X, eye.Z, exaggeration, _lastCurvature, widthPx, heightPx, now, _textVerts, MaxTextQuads);
            _labelsDrawnLast = quads > 0;

            // New glyphs rasterised since last frame: copy just the touched rows to the atlas texture.
            _labels.Atlas.CopyDirtyTo((pixels, y0, y1) =>
            {
                int pitch = GlyphAtlas3D.Size * 4;
                using (var stream = DataStream.Create(pixels, true, false))
                {
                    var box = new DataBox(stream.DataPointer + y0 * pitch, pitch, 0);
                    _context.UpdateSubresource(box, _atlasTex, 0, new ResourceRegion(0, y0, 0, GlyphAtlas3D.Size, y1, 1));
                }
            });
            if (quads == 0) return;

            DataStream vs;
            _context.MapSubresource(_textVb, MapMode.WriteDiscard, MapFlags.None, out vs);
            using (vs) vs.WriteRange(_textVerts, 0, quads * 4 * LabelSystem.FloatsPerVertex);
            _context.UnmapSubresource(_textVb, 0);

            _context.OutputMerger.SetDepthStencilState(_depthOff, 0);
            _context.OutputMerger.SetBlendState(_premultipliedBlend);
            _context.InputAssembler.InputLayout = _textLayout;
            _context.VertexShader.Set(_textVs);
            _context.PixelShader.Set(_textPs);
            _context.PixelShader.SetSampler(0, _sampler);
            _context.PixelShader.SetShaderResource(0, _atlasView);
            _context.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(_textVb, LabelSystem.FloatsPerVertex * sizeof(float), 0));
            _context.InputAssembler.SetIndexBuffer(_textIb, Format.R16_UInt, 0);
            _context.DrawIndexed(quads * 6, 0, 0);
            _context.PixelShader.SetShaderResource(0, null);
            _context.OutputMerger.SetBlendState(null);
            _context.OutputMerger.SetDepthStencilState(_depthWrite, 0);
        }

        // ---- streamed POIs (Stage 3) ----
        // PoiStreamer fetches the POIs of the z12 cells around the camera target. Each frame: collect the
        // POIs of all finished cells, drop what is too far or off screen, take the nearest first and skip
        // any whose icon would overlap one already taken (or a summit label), draw them from one dynamic
        // vertex buffer (one draw per icon texture), and expose them to tap picking.
        private sealed class PoiIconGpu
        {
            public Texture2D Texture;
            public ShaderResourceView View;
            public int W, H;
        }

        private PoiStreamer _poiStreamer;

        // POI lines: one dynamic vertex buffer rebuilt when the set changes, one static quad index buffer.
        private const int MaxLineQuads = 3000;
        private const int LineFloatsPerVertex = 14;
        private VertexShader _lineVs;
        private PixelShader _linePs;
        private InputLayout _lineLayout;
        private SharpDX.Direct3D11.Buffer _lineVb, _lineIb;
        private readonly float[] _lineVerts = new float[MaxLineQuads * 4 * LineFloatsPerVertex];
        private readonly List<List<StreamedLine>> _lineCells = new List<List<StreamedLine>>();
        private readonly List<StreamedLine> _lineAll = new List<StreamedLine>();
        private int _lineQuadCount, _lineVersion = -1, _lineZoom = -1, _lineBuiltFrame, _lineBuiltOrtho;
        private readonly Dictionary<long, PoiIconGpu> _poiIcons = new Dictionary<long, PoiIconGpu>();
        private SharpDX.Direct3D11.Buffer _poiVb, _poiIb;
        private const int MaxPoiQuads = 500;
        private const int PoiCandidateMax = 4000;
        private const float PoiMaxDistance = 15000f;
        private const float PoiDrawScale = 0.8f;
        private readonly float[] _poiVerts = new float[MaxPoiQuads * 4 * PoiBillboardGroup.FloatsPerVertex];
        private readonly List<List<StreamedPoi>> _poiCells = new List<List<StreamedPoi>>();
        private readonly StreamedPoi[] _candPoi = new StreamedPoi[PoiCandidateMax];
        private readonly float[] _candKey = new float[PoiCandidateMax];
        private readonly int[] _candIdx = new int[PoiCandidateMax];
        private readonly float[] _candRect = new float[PoiCandidateMax * 4];
        private readonly float[] _takenRects = new float[(MaxPoiQuads + 64) * 4];
        private int _poiGroupZoom = -1, _poiGroupVersion = -1;
        private readonly List<StreamedPoi> _poiAll = new List<StreamedPoi>();
        private readonly Dictionary<long, List<StreamedPoi>> _poiByIcon = new Dictionary<long, List<StreamedPoi>>();
        private readonly List<long> _poiGroupIcon = new List<long>();
        private readonly List<int> _poiGroupStart = new List<int>(), _poiGroupCount = new List<int>();
        private int _poiQuadCount, _poiStaticPicks, _poiFrame;
        private float[] _candSortKeys;
        private readonly int[] _candSortTmp = new int[PoiCandidateMax];
        private CandidateComparer _candComparer;

        private sealed class CandidateComparer : IComparer<int>
        {
            private readonly TerrainRenderer _r;
            public CandidateComparer(TerrainRenderer r) { _r = r; }
            public int Compare(int a, int b) { return _r._candSortKeys[a].CompareTo(_r._candSortKeys[b]); }
        }
        public bool PoiEnabled = true;
        public int PoiDrawn { get { return _poiQuadCount; } }

        private PoiIconGpu GetPoiIcon(long id, ref int uploads)
        {
            PoiIconGpu g;
            if (_poiIcons.TryGetValue(id, out g)) return g;
            if (uploads >= 3) return null;
            PoiIconPixels px;
            if (!_poiStreamer.TryGetIcon(id, out px)) return null;

            var rgba = new byte[px.Width * px.Height * 4];
            for (int i = 0; i < px.Pixels.Length; i++)
            {
                int p = px.Pixels[i];
                rgba[i * 4 + 0] = (byte)((p >> 16) & 0xFF);
                rgba[i * 4 + 1] = (byte)((p >> 8) & 0xFF);
                rgba[i * 4 + 2] = (byte)(p & 0xFF);
                rgba[i * 4 + 3] = (byte)((p >> 24) & 0xFF);
            }
            Texture2D texture;
            using (var stream = DataStream.Create(rgba, true, false))
                texture = new Texture2D(_device, new Texture2DDescription
                {
                    Width = px.Width,
                    Height = px.Height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, new[] { new DataBox(stream.DataPointer, px.Width * 4, 0) });
            g = new PoiIconGpu { Texture = texture, View = new ShaderResourceView(_device, texture), W = px.Width, H = px.Height };
            _poiIcons[id] = g;
            uploads++;
            return g;
        }

        /// <summary>The 2D map's zoom for the current view (log2 of the equator metres per tile pixel over the metres
        /// per screen pixel at the target), and the latitude there.</summary>
        private double ViewZoom2D(TerrainCameraState camera, out double lat)
        {
            double lon;
            _field.LocalToLatLon(camera.TargetX, camera.TargetZ, out lat, out lon);
            double ppm = _lastOrtho ? _selOrthoPxPerMeter : _selF / Math.Max(camera.Distance, 1.0);
            double equatorMpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / (_mapStreamer != null ? _mapStreamer.TileSize : 384);
            return Math.Log(equatorMpp * ppm, 2);
        }

        private void UpdatePois(Vector3 eye, TerrainCameraState camera, int widthPx, int heightPx)
        {
            // Last frame's streamed POIs leave the pick list; this frame's are added below.
            if (_pickables.Count > _poiStaticPicks) _pickables.RemoveRange(_poiStaticPicks, _pickables.Count - _poiStaticPicks);
            _poiQuadCount = 0;
            _lineQuadCount = 0;
            _poiGroupIcon.Clear(); _poiGroupStart.Clear(); _poiGroupCount.Clear();
            if (_poiStreamer == null || !PoiEnabled || _field == null) return;
            _poiFrame++;

            // Blocks (4x4 tiles) at the display zoom, like the 2D map: the server's answer suits that zoom.
            double lat;
            double zoomF = ViewZoom2D(camera, out lat);
            int zd = Math.Max(12, Math.Min(19, (int)Math.Round(zoomF)));
            double tx, ty;
            _field.LocalToTile(zd, camera.TargetX, camera.TargetZ, out tx, out ty);
            int bx0 = (int)Math.Floor(tx) >> 2, by0 = (int)Math.Floor(ty) >> 2;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    _poiStreamer.Want(zd, bx0 + dx, by0 + dy, dx * dx + dy * dy);

            // Group what would overlap, once per (zoom, set of finished blocks): icons closer than about their own
            // size are spread around the first of them in the 2D map's square spiral (its same-mark rule), so they
            // sit next to each other instead of hiding one another.
            _poiCells.Clear();
            _poiStreamer.CopyReady(zd, bx0, by0, _poiCells);
            int version = _poiStreamer.Version;
            UpdateLines(zd, bx0, by0, version);
            if (zd != _poiGroupZoom || version != _poiGroupVersion)
            {
                _poiGroupZoom = zd; _poiGroupVersion = version;
                GroupPois(zd, lat);
            }

            int uploads = 0, n = 0, rects = 0;
            for (int i = 0; i < _poiStaticPicks && rects < _takenRects.Length / 4; i++)
            {
                float l, t, r, b, w;
                if (ScreenRect(_pickables[i], out l, out t, out r, out b, out w))
                {
                    _takenRects[rects * 4] = l; _takenRects[rects * 4 + 1] = t; _takenRects[rects * 4 + 2] = r; _takenRects[rects * 4 + 3] = b;
                    rects++;
                }
            }

            _poiStaticPicksRects = rects;
            // Spiral step: one icon (drawn size) plus a little air.
            for (int k = 0; k < _poiAll.Count && n < PoiCandidateMax; k++)
            {
                StreamedPoi poi = _poiAll[k];
                PoiIconGpu icon = GetPoiIcon(poi.IconId, ref uploads);
                if (icon == null) continue;
                StreamedPoi lead = poi.Lead ?? poi;

                float ddx = (float)lead.X - eye.X, ddy = lead.Y * _lastExaggeration - eye.Y, ddz = (float)lead.Z - eye.Z;
                float dist = (float)Math.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz);
                if (!_lastOrtho && dist > PoiMaxDistance) continue;

                TerrainPickable pk = poi.Pick;
                pk.X = (float)lead.X; pk.Z = (float)lead.Z; pk.Y = lead.Y;
                pk.WidthPx = icon.W * PoiDrawScale; pk.HeightPx = icon.H * PoiDrawScale;
                pk.OffXPx = poi.SlotX * (pk.WidthPx + 2f);
                pk.OffYPx = poi.SlotY * (pk.HeightPx * 0.85f + 2f);
                float l, t, r, b, w;
                if (!ScreenRect(pk, out l, out t, out r, out b, out w)) continue;
                if (r < 0 || l > widthPx || b < 0 || t > heightPx) continue;

                // Ground height only becomes exact once the finest terrain tile is in: refresh now and then.
                if (_poiFrame - lead.YFrame > 120)
                {
                    lead.Y = _heights.HeightAt(lead.X, lead.Z) + 6f;
                    lead.YFrame = _poiFrame + (int)(lead.IconId % 60);
                    pk.Y = lead.Y;
                }

                _candPoi[n] = poi; _candKey[n] = dist; _candIdx[n] = n;
                _candRect[n * 4] = l; _candRect[n * 4 + 1] = t; _candRect[n * 4 + 2] = r; _candRect[n * 4 + 3] = b;
                n++;
            }
            if (n == 0) return;

            // Nearest first: sort the index list by distance (this profile's Array.Sort has no
            // keys+items overload with a range, hence the comparer).
            _candSortKeys = _candKey;
            Array.Sort(_candIdx, 0, n, _candComparer ?? (_candComparer = new CandidateComparer(this)));

            // Like the 2D map, icons are not thinned out against each other (only against the summit labels, which
            // are already on screen); crowded ones were grouped and spread above.
            foreach (var kv in _poiByIcon) kv.Value.Clear();
            int accepted = 0;
            const float pad = 2f;
            for (int s = 0; s < n && accepted < MaxPoiQuads; s++)
            {
                int idx = _candIdx[s];
                float l = _candRect[idx * 4], t = _candRect[idx * 4 + 1], r = _candRect[idx * 4 + 2], b = _candRect[idx * 4 + 3];
                bool overlaps = false;
                for (int o = 0; o < _poiStaticPicksRects && o < rects; o++)
                {
                    int q = o * 4;
                    if (l < _takenRects[q + 2] + pad && r > _takenRects[q] - pad && t < _takenRects[q + 3] + pad && b > _takenRects[q + 1] - pad) { overlaps = true; break; }
                }
                if (overlaps) continue;

                StreamedPoi poi = _candPoi[idx];
                List<StreamedPoi> group;
                if (!_poiByIcon.TryGetValue(poi.IconId, out group)) { group = new List<StreamedPoi>(); _poiByIcon[poi.IconId] = group; }
                group.Add(poi);
                _pickables.Add(poi.Pick);
                accepted++;
            }
            if (accepted == 0) return;

            int quad = 0;
            foreach (var kv in _poiByIcon)
            {
                if (kv.Value.Count == 0) continue;
                PoiIconGpu g = _poiIcons[kv.Key];
                float halfW = g.W * PoiDrawScale * 0.5f, h = g.H * PoiDrawScale;
                int start = quad;
                foreach (StreamedPoi poi in kv.Value)
                {
                    StreamedPoi lead = poi.Lead ?? poi;
                    float ox = poi.Pick.OffXPx, oy = -poi.Pick.OffYPx;          // corner y is up, the pickable's offset is down
                    int v = quad * 4 * PoiBillboardGroup.FloatsPerVertex;
                    float[,] corner = { { -halfW + ox, oy, 0, 1 }, { halfW + ox, oy, 1, 1 }, { halfW + ox, h + oy, 1, 0 }, { -halfW + ox, h + oy, 0, 0 } };
                    for (int c = 0; c < 4; c++)
                    {
                        _poiVerts[v++] = (float)lead.X; _poiVerts[v++] = lead.Y; _poiVerts[v++] = (float)lead.Z;
                        _poiVerts[v++] = corner[c, 0]; _poiVerts[v++] = corner[c, 1];
                        _poiVerts[v++] = corner[c, 2]; _poiVerts[v++] = corner[c, 3];
                    }
                    quad++;
                }
                _poiGroupIcon.Add(kv.Key); _poiGroupStart.Add(start); _poiGroupCount.Add(quad - start);
            }

            DataStream vs;
            _context.MapSubresource(_poiVb, MapMode.WriteDiscard, MapFlags.None, out vs);
            using (vs) vs.WriteRange(_poiVerts, 0, quad * 4 * PoiBillboardGroup.FloatsPerVertex);
            _context.UnmapSubresource(_poiVb, 0);
            _poiQuadCount = quad;
        }

        private int _poiStaticPicksRects;

        /// <summary>Gathers the finished line parts (each id once, nearest zoom first) and writes their ribbons into the
        /// vertex buffer. Rebuilt when the POI set or the zoom changes, and now and then in 3D so the lines follow terrain
        /// that has refined since.</summary>
        private void UpdateLines(int zd, int bx0, int by0, int version)
        {
            int ortho = _lastOrtho ? 1 : 0;
            bool refresh = !_lastOrtho && _poiFrame - _lineBuiltFrame > 120;
            if (version == _lineVersion && zd == _lineZoom && ortho == _lineBuiltOrtho && !refresh) { _lineQuadCount = _lineQuadsBuilt; return; }
            _lineVersion = version; _lineZoom = zd; _lineBuiltOrtho = ortho; _lineBuiltFrame = _poiFrame;

            _lineCells.Clear();
            _poiStreamer.CopyReadyLines(zd, bx0, by0, _lineCells);
            _lineAll.Clear();
            foreach (List<StreamedLine> l in _lineCells) _lineAll.AddRange(l);
            _lineAll.Sort((a, b) =>
            {
                int c = a.Id.CompareTo(b.Id);
                return c != 0 ? c : Math.Abs(a.Zoom - zd).CompareTo(Math.Abs(b.Zoom - zd));
            });
            int keep = 0;
            for (int i = 0; i < _lineAll.Count; i++)
                if (i == 0 || _lineAll[i].Id != _lineAll[i - 1].Id) _lineAll[keep++] = _lineAll[i];
            _lineAll.RemoveRange(keep, _lineAll.Count - keep);

            int v = 0, quad = 0;
            for (int pass = 0; pass < 2; pass++)                    // casings first, then the main strokes on top
            {
                foreach (StreamedLine l in _lineAll)
                {
                    float width = pass == 0 ? l.OWidth : l.Width;
                    float alpha = pass == 0 ? l.OAlpha : l.Alpha;
                    if (width <= 0f || alpha <= 0f) continue;
                    float r = pass == 0 ? l.OR : l.R, g = pass == 0 ? l.OG : l.G, b = pass == 0 ? l.OB : l.B;
                    if (!_lastOrtho)
                        for (int k = 0; k < l.X.Length; k++) l.Y[k] = _heights.HeightAt(l.X[k], l.Z[k]) + 3f;
                    for (int k = 0; k + 1 < l.X.Length && quad < MaxLineQuads; k++)
                    {
                        for (int c = 0; c < 4; c++)
                        {
                            float endSel = (c == 1 || c == 2) ? 1f : 0f;
                            float side = (c == 0 || c == 1) ? -1f : 1f;
                            _lineVerts[v++] = (float)l.X[k]; _lineVerts[v++] = l.Y[k]; _lineVerts[v++] = (float)l.Z[k];
                            _lineVerts[v++] = (float)l.X[k + 1]; _lineVerts[v++] = l.Y[k + 1]; _lineVerts[v++] = (float)l.Z[k + 1];
                            _lineVerts[v++] = endSel; _lineVerts[v++] = side; _lineVerts[v++] = width * 0.5f; _lineVerts[v++] = 0f;
                            _lineVerts[v++] = r; _lineVerts[v++] = g; _lineVerts[v++] = b; _lineVerts[v++] = alpha;
                        }
                        quad++;
                    }
                }
            }
            _lineQuadsBuilt = quad;
            _lineQuadCount = quad;
            if (quad > 0)
            {
                DataStream ls;
                _context.MapSubresource(_lineVb, MapMode.WriteDiscard, MapFlags.None, out ls);
                using (ls) ls.WriteRange(_lineVerts, 0, quad * 4 * LineFloatsPerVertex);
                _context.UnmapSubresource(_lineVb, 0);
            }
        }
        private int _lineQuadsBuilt;

        /// <summary>Greedy grouping in world space (so panning never regroups): an icon within about one icon width
        /// (at this zoom) of an existing group's lead joins it and takes the next slot of the square spiral; the order
        /// inside a group follows the POI id, so it is stable.</summary>
        private void GroupPois(int zoom, double lat)
        {
            _poiAll.Clear();
            foreach (List<StreamedPoi> list in _poiCells) _poiAll.AddRange(list);
            // The same POI comes back from several blocks (neighbours reach over their borders; other zooms stay
            // while a new zoom loads). The 2D map keys its icons by POI id, so each id shows once: keep the copy from
            // the block at this zoom (or the nearest zoom).
            _poiAll.Sort((a, b) =>
            {
                int c = a.Id.CompareTo(b.Id);
                return c != 0 ? c : Math.Abs(a.Zoom - zoom).CompareTo(Math.Abs(b.Zoom - zoom));
            });
            int keep = 0;
            for (int i = 0; i < _poiAll.Count; i++)
                if (i == 0 || _poiAll[i].Id != _poiAll[i - 1].Id || _poiAll[i].Id == 0) _poiAll[keep++] = _poiAll[i];
            _poiAll.RemoveRange(keep, _poiAll.Count - keep);

            double mpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / (_mapStreamer != null ? _mapStreamer.TileSize : 384) / Math.Pow(2, zoom);
            double radius = Math.Max(1.0, 16.0 * mpp);                          // ~ half an icon (px) in metres at this zoom
            var cellsOf = new Dictionary<long, List<StreamedPoi>>();
            var order = new Dictionary<StreamedPoi, int>();
            foreach (StreamedPoi p in _poiAll)
            {
                p.Lead = p; p.SlotX = p.SlotY = 0f;
                long cx = (long)Math.Floor(p.X / radius), cz = (long)Math.Floor(p.Z / radius);
                StreamedPoi lead = null;
                for (long dx = -1; dx <= 1 && lead == null; dx++)
                    for (long dz = -1; dz <= 1 && lead == null; dz++)
                    {
                        List<StreamedPoi> leads;
                        if (!cellsOf.TryGetValue(((cx + dx) << 32) ^ ((cz + dz) & 0xFFFFFFFFL), out leads)) continue;
                        foreach (StreamedPoi l in leads)
                        {
                            double ddx = l.X - p.X, ddz = l.Z - p.Z;
                            if (ddx * ddx + ddz * ddz < radius * radius) { lead = l; break; }
                        }
                    }
                if (lead == null)
                {
                    List<StreamedPoi> mine;
                    long key = (cx << 32) ^ (cz & 0xFFFFFFFFL);
                    if (!cellsOf.TryGetValue(key, out mine)) { mine = new List<StreamedPoi>(); cellsOf[key] = mine; }
                    mine.Add(p);
                    order[p] = 0;
                }
                else
                {
                    int o = order[lead] + 1;
                    order[lead] = o;
                    p.Lead = lead;
                    float sx, sy;
                    MapRender.Poi.SameMarkSpiral.GetOffset(o, out sx, out sy);
                    p.SlotX = sx; p.SlotY = sy;
                }
            }
        }

        /// <summary>The place names to draw this frame, in priority order: on screen, and not
        /// overlapping an icon / summit label / already accepted name (4 px breathing room).</summary>
        private List<PlaceLabelItem> VisiblePlaceLabels(int widthPx, int heightPx)
        {
            var taken = new List<float[]>();
            foreach (TerrainPickable p in _pickables)
            {
                float l, t, r, b, w;
                if (ScreenRect(p, out l, out t, out r, out b, out w)) taken.Add(new[] { l, t, r, b });
            }

            var result = new List<PlaceLabelItem>();
            foreach (PlaceLabelItem item in _placeLabels)
            {
                float l, t, r, b, w;
                if (!ScreenRect(item.Rect, out l, out t, out r, out b, out w)) continue;
                if (r < 0 || l > widthPx || b < 0 || t > heightPx) continue;

                const float pad = 4f;
                bool overlaps = false;
                foreach (float[] o in taken)
                {
                    if (l < o[2] + pad && r > o[0] - pad && t < o[3] + pad && b > o[1] - pad) { overlaps = true; break; }
                }
                if (overlaps) continue;

                taken.Add(new[] { l, t, r, b });
                result.Add(item);
            }
            return result;
        }

        public void Dispose()
        {
            ReleaseScene();
            _mapSampler?.Dispose();
            _terrainTexPs?.Dispose();
            _terrainMapPs?.Dispose();
            _uvXformBuffer?.Dispose();
            _poiVb?.Dispose();
            _lineVb?.Dispose(); _lineIb?.Dispose(); _lineVs?.Dispose(); _linePs?.Dispose(); _lineLayout?.Dispose();
            _poiIb?.Dispose();
            _textVs?.Dispose(); _textPs?.Dispose(); _textLayout?.Dispose(); _textVb?.Dispose(); _textIb?.Dispose();
            _atlasView?.Dispose(); _atlasTex?.Dispose(); _depthOff?.Dispose();
            _depthView?.Dispose();
            _depthTexture?.Dispose();
            _sampler?.Dispose();
            foreach (var cb in _tileOffsetBuffers) if (cb != null) cb.Dispose();
            _premultipliedBlend?.Dispose();
            _alphaBlend?.Dispose();
            _depthNoWrite?.Dispose();
            _depthWrite?.Dispose();
            _rasterizer?.Dispose();
            _constants?.Dispose();
            _billboardLayout?.Dispose();
            _terrainLayout?.Dispose();
            _billboardPs?.Dispose();
            _terrainPs?.Dispose();
            _billboardVs?.Dispose();
            _terrainVs?.Dispose();
        }
    }
}
