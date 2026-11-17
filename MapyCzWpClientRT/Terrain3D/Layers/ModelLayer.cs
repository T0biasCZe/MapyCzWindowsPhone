using System;
using System.Collections.Generic;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using MapyCzWpClientRT.Terrain3D.Gpu;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// 3D models standing on the map (every model set of the <see cref="OverlayModel"/>): a tram or car for the user's own position while
    /// navigating, later buildings, lift cars, a skier. A mesh is uploaded once, in its own metres (a static one into an immutable buffer; a
    /// skinned one is re-skinned on the CPU only when its animation frame changes, once for all its instances). Each frame only the place of
    /// every instance (position, ground height, heading, scale) is worked out and handed to the vertex shader in a small constant buffer.
    /// Drawn depth-written. A model has its real size, but never less than <see cref="MapModel.MinLengthPx"/> on screen, so it is still
    /// there when the map is zoomed out. Drawn in the perspective view only - a flat map has no use for it.
    /// </summary>
    internal sealed class ModelLayer : RenderLayerBase
    {
        private const int MaxInstancesPerMesh = 4;
        private const int FloatsPerVertex = 13;     // x, y, z, nx, ny, nz, u, v, (unused), r, g, b, texMix
        private const int Stride = FloatsPerVertex * sizeof(float);

        private sealed class GpuMesh
        {
            public MapMesh Source;
            public SharpDX.Direct3D11.Buffer Vertices, Indices;
            public Texture2D[] Textures;
            public ShaderResourceView[] Views;
            public float[] Staging;             // skinned meshes only: the vertices of the current frame
            public bool Skinned;
            public int SkinnedFrame = -1;       // the animation frame in the buffer now
            public int Frame;                   // the frame wanted this time
            public float HeightMeters;
            public int Instances;
            public readonly Vector4[] Places = new SharpDX.Vector4[MaxInstancesPerMesh * 2];
        }

        private readonly GpuContext _gpu;
        private readonly VertexShader _vs;
        private readonly PixelShader _ps;
        private readonly InputLayout _layout;
        private readonly SamplerState _sampler;
        private readonly SharpDX.Direct3D11.Buffer _placeBuffer;
        // What moves the reflections: the distance driven (metres, wrapped at the period of the roadside pattern in the shader) and a slow clock for the clouds.
        private const double OdometerWrap = 1024.0, SkyClockWrap = 209.4395;
        private double _odometer, _lastSeconds;
        private float _skyClock;
        private readonly Dictionary<string, GpuMesh> _meshes = new Dictionary<string, GpuMesh>();
        private readonly List<GpuMesh> _drawn = new List<GpuMesh>();
        private SceneInfo _scene;
        private readonly List<float> _anchors = new List<float>();

        /// <summary>Where the models drawn this frame stand, as x, z pairs in local metres (the marker layer hides what sits under them).</summary>
        public IList<float> Anchors { get { return _anchors; } }

        /// <summary>Where the models come from; set by the renderer.</summary>
        public OverlayModel Model;

        public ModelLayer(GpuContext gpu)
        {
            _gpu = gpu;
            _vs = gpu.CreateVertexShader(ModelHlsl.Source, "VSModel", new[]
            {
                new InputElement("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElement("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElement("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
                new InputElement("TEXCOORD", 1, Format.R32_Float, 32, 0),
                new InputElement("COLOR", 0, Format.R32G32B32A32_Float, 36, 0),
            }, out _layout);
            _ps = gpu.CreatePixelShader(ModelHlsl.Source, "PSModel");
            // Repeating: a model's texture coordinates may run past 0..1 (tiled parts).
            _sampler = new SamplerState(gpu.Device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap,
                AddressW = TextureAddressMode.Wrap,
                MaximumLod = float.MaxValue,
            });
            _placeBuffer = new SharpDX.Direct3D11.Buffer(gpu.Device, 48,
                ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
        }

        public override string Name { get { return "models"; } }
        // Drawn in the overlay pass, after the ground lines: the lines are pulled toward the camera in depth (so they do not sink into the
        // terrain) and would be painted over a model drawn before them. The model still tests against the terrain's depth.
        public override LayerPass Pass { get { return LayerPass.Overlay; } }
        public override int Order { get { return 100; } }

        /// <summary>The picking service, to tell the map text where the models are (set by the renderer).</summary>
        public PickingService Picking;

        public override void SetScene(SceneInfo scene) { _scene = scene; }
        public override void ReleaseScene() { _scene = null; _drawn.Clear(); }

        /// <summary>The GPU copy of a mesh the model defined (uploaded on first use, again if it was redefined).</summary>
        private GpuMesh GetMesh(string id)
        {
            MapMesh source;
            if (!Model.TryGetMesh(id, out source)) return null;
            GpuMesh m;
            if (_meshes.TryGetValue(id, out m))
            {
                if (ReferenceEquals(m.Source, source)) return m;
                Free(m);
            }
            var sources = new OverlayTexture[source.Textures.Length];
            for (int i = 0; i < sources.Length; i++)
                if (!Model.TryGetTexture(source.Textures[i], out sources[i])) return null;      // a texture is still loading
            int vertexCount = source.Vertices.Length / MapMesh.FloatsPerVertex;
            bool skinned = source.BoneCount > 0 && source.FrameCount > 0;
            m = new GpuMesh
            {
                Source = source,
                Skinned = skinned,
                Indices = _gpu.CreateImmutable(source.Indices, BindFlags.IndexBuffer),
                Textures = new Texture2D[sources.Length],
                Views = new ShaderResourceView[sources.Length],
                Staging = new float[vertexCount * FloatsPerVertex],
            };
            if (skinned)
            {
                m.Vertices = _gpu.CreateDynamicVertexBuffer(vertexCount * Stride);
            }
            else
            {
                // Uploaded once, never touched again.
                Pose(source, 0, m.Staging);
                m.Vertices = _gpu.CreateImmutable(m.Staging, BindFlags.VertexBuffer);
                m.Staging = null;
            }
            for (int i = 0; i < source.Vertices.Length; i += MapMesh.FloatsPerVertex) m.HeightMeters = Math.Max(m.HeightMeters, source.Vertices[i + 1]);
            for (int i = 0; i < sources.Length; i++)
            {
                m.Textures[i] = CreateMipped(sources[i]);
                m.Views[i] = new ShaderResourceView(_gpu.Device, m.Textures[i]);
            }
            _meshes[id] = m;
            return m;
        }

        /// <summary>The texture with a full mip chain (box filter), so a model seen small does not shimmer.</summary>
        private Texture2D CreateMipped(OverlayTexture source)
        {
            var levels = new List<int[]> { source.Argb };
            int w = source.Width, h = source.Height;
            while (w > 1 || h > 1)
            {
                int[] src = levels[levels.Count - 1];
                int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
                var dst = new int[nw * nh];
                for (int y = 0; y < nh; y++)
                    for (int x = 0; x < nw; x++)
                    {
                        int x0 = Math.Min(w - 1, x * 2), x1 = Math.Min(w - 1, x * 2 + 1), y0 = Math.Min(h - 1, y * 2), y1 = Math.Min(h - 1, y * 2 + 1);
                        int a = src[y0 * w + x0], b = src[y0 * w + x1], c = src[y1 * w + x0], d = src[y1 * w + x1];
                        int r = (((a >> 16) & 255) + ((b >> 16) & 255) + ((c >> 16) & 255) + ((d >> 16) & 255)) >> 2;
                        int g = (((a >> 8) & 255) + ((b >> 8) & 255) + ((c >> 8) & 255) + ((d >> 8) & 255)) >> 2;
                        int bl = ((a & 255) + (b & 255) + (c & 255) + (d & 255)) >> 2;
                        int al = (((a >> 24) & 255) + ((b >> 24) & 255) + ((c >> 24) & 255) + ((d >> 24) & 255)) >> 2;
                        dst[y * nw + x] = (al << 24) | (r << 16) | (g << 8) | bl;
                    }
                levels.Add(dst);
                w = nw; h = nh;
            }
            return _gpu.CreateMippedTexture(new TerrainTexture { Width = source.Width, Height = source.Height, Levels = levels.ToArray() });
        }

        private static void Free(GpuMesh m)
        {
            for (int i = 0; i < m.Views.Length; i++) { m.Views[i].Dispose(); m.Textures[i].Dispose(); }
            m.Vertices.Dispose(); m.Indices.Dispose();
        }

        public override void Update(FrameInfo f)
        {
            _drawn.Clear();
            _anchors.Clear();
            foreach (GpuMesh m in _meshes.Values) m.Instances = 0;
            if (!Enabled || _scene == null || Model == null || f.Ortho) return;
            double nowSeconds = f.NowMs / 1000.0;
            double dt = Math.Min(0.5, Math.Max(0.0, nowSeconds - _lastSeconds));
            _lastSeconds = nowSeconds;
            _skyClock = (float)(nowSeconds % SkyClockWrap);
            float drivingSpeed = 0f;

            foreach (KeyValuePair<string, List<MapModel>> set in Model.ModelSets)
            {
                foreach (MapModel inst in set.Value)
                {
                    GpuMesh m = inst.Mesh != null ? GetMesh(inst.Mesh) : null;
                    if (m == null || m.Instances >= MaxInstancesPerMesh) continue;
                    drivingSpeed = Math.Max(drivingSpeed, inst.ReflectionSpeedMps);

                    double x, z;
                    _scene.Field.LatLonToLocal(inst.Lat, inst.Lon, out x, out z);
                    float ground = _scene.Heights.HeightAt(x, z) + inst.LiftMeters;

                    // Real size, but at least MinLengthPx long on screen.
                    float scale = inst.Scale;
                    double dx = x - f.Eye.X, dy = ground - f.Eye.Y, dz = z - f.Eye.Z;
                    double distance = Math.Max(Math.Sqrt(dx * dx + dy * dy + dz * dz), FrameInfo.NearPlane);
                    // Further than 150 m the model is never shorter than MinLengthPx on screen (so it is blown up against the ground). Nearer, it keeps
                    // the size relative to the ground it had at 150 m - it must not shrink against the map while zooming in - and grows smoothly up to
                    // 30 % more at 40 m.
                    const double RefDistance = 150.0;
                    double refLengthPx = m.Source.LengthMeters * scale * f.FocalPx / RefDistance;
                    if (refLengthPx < inst.MinLengthPx) scale *= (float)(inst.MinLengthPx / Math.Max(refLengthPx, 1e-3));      // the size held at 150 m
                    if (distance >= RefDistance)
                    {
                        double lengthPx = m.Source.LengthMeters * inst.Scale * f.FocalPx / distance;
                        scale = inst.Scale;
                        if (lengthPx < inst.MinLengthPx) scale *= (float)(inst.MinLengthPx / Math.Max(lengthPx, 1e-3));
                    }
                    else scale *= 1f + 0.3f * (float)Math.Min(1.0, (RefDistance - distance) / 110.0);

                    int frame = inst.Animate && m.Source.FrameCount > 0 ? (int)(f.NowMs / 1000.0 * m.Source.FramesPerSecond) % m.Source.FrameCount : 0;
                    if (m.Instances == 0) m.Frame = frame;      // all instances of a mesh share one pose
                    Place(m, m.Instances, (float)x, ground, (float)z, inst.HeadingDegrees, scale);
                    m.Instances++;
                    _anchors.Add((float)x); _anchors.Add((float)z);
                    AddObstacle(m, f, x, ground, z, scale);

                    // Cars behind it: one length further back along the path for each.
                    if (inst.Trailers > 0)
                    {
                        BuildTrail(inst, x, z);
                        float length = m.Source.LengthMeters * scale;
                        for (int k = 1; k <= inst.Trailers && m.Instances < MaxInstancesPerMesh; k++)
                        {
                            double tx, tz, heading;
                            PointAlongTrail(k * length, inst.HeadingDegrees, out tx, out tz, out heading);
                            float tg = _scene.Heights.HeightAt(tx, tz) + inst.LiftMeters;
                            Place(m, m.Instances, (float)tx, tg, (float)tz, (float)(inst.TrailersReversed ? heading + 180.0 : heading), scale);
                            m.Instances++;
                            AddObstacle(m, f, tx, tg, tz, scale);
                        }
                    }
                }
            }

            _odometer = (_odometer + drivingSpeed * dt) % OdometerWrap;
            foreach (GpuMesh m in _meshes.Values)
            {
                if (m.Instances == 0) continue;
                if (m.Skinned && m.Frame != m.SkinnedFrame)
                {
                    Pose(m.Source, m.Frame, m.Staging);
                    _gpu.WriteDynamic(m.Vertices, m.Staging, m.Staging.Length);
                    m.SkinnedFrame = m.Frame;
                }
                _drawn.Add(m);
            }
        }

        /// <summary>The model's screen box as an obstacle for the map text, so road names and the like do not print over a vehicle.</summary>
        private void AddObstacle(GpuMesh m, FrameInfo f, double x, float ground, double z, float scale)
        {
            if (Picking == null) return;
            double dx = x - f.Eye.X, dy = ground - f.Eye.Y, dz = z - f.Eye.Z;
            double distance = Math.Max(Math.Sqrt(dx * dx + dy * dy + dz * dz), FrameInfo.NearPlane);
            float pxPerMeter = (float)(f.FocalPx / distance);
            Picking.AddDynamic(new TerrainPickable
            {
                X = (float)x, Y = ground, Z = (float)z,
                WidthPx = m.Source.LengthMeters * scale * pxPerMeter,
                HeightPx = m.HeightMeters * scale * pxPerMeter,
                ObstacleOnly = true,
            });
        }

        // The path of the instance being placed, in local metres, newest first (reused every frame).
        private readonly List<double> _trailX = new List<double>(), _trailZ = new List<double>();

        private void BuildTrail(MapModel inst, double x, double z)
        {
            _trailX.Clear(); _trailZ.Clear();
            _trailX.Add(x); _trailZ.Add(z);
            if (inst.TrailLat == null) return;
            for (int i = 0; i < inst.TrailLat.Length && i < inst.TrailLon.Length; i++)
            {
                double px, pz;
                _scene.Field.LatLonToLocal(inst.TrailLat[i], inst.TrailLon[i], out px, out pz);
                double dx = px - _trailX[_trailX.Count - 1], dz = pz - _trailZ[_trailZ.Count - 1];
                if (dx * dx + dz * dz < 0.25) continue;         // under half a metre from the last point: no new direction in it
                _trailX.Add(px); _trailZ.Add(pz);
            }
        }

        /// <summary>The point <paramref name="distance"/> metres back along the path, and the heading of the path there (the way it was travelled).
        /// Past the end of the recorded path - just started - it carries on straight behind the model, along <paramref name="fallbackHeading"/>.</summary>
        private void PointAlongTrail(double distance, float fallbackHeading, out double x, out double z, out double heading)
        {
            double remaining = distance;
            for (int i = 0; i + 1 < _trailX.Count; i++)
            {
                double dx = _trailX[i + 1] - _trailX[i], dz = _trailZ[i + 1] - _trailZ[i];
                double len = Math.Sqrt(dx * dx + dz * dz);
                if (len <= 1e-9) continue;
                if (remaining <= len)
                {
                    double t = remaining / len;
                    x = _trailX[i] + dx * t; z = _trailZ[i] + dz * t;
                    heading = Math.Atan2(-dx, -dz) * 180.0 / Math.PI;       // travelled from the older point to the newer one
                    return;
                }
                remaining -= len;
            }
            // beyond the recorded path: straight back from its oldest point
            int last = _trailX.Count - 1;
            double rad = fallbackHeading * Math.PI / 180.0;
            double h = fallbackHeading;
            if (last >= 1)
            {
                double dx = _trailX[last - 1] - _trailX[last], dz = _trailZ[last - 1] - _trailZ[last];
                if (dx * dx + dz * dz > 1e-9) { h = Math.Atan2(dx, dz) * 180.0 / Math.PI; rad = h * Math.PI / 180.0; }
            }
            x = _trailX[last] - Math.Sin(rad) * remaining;
            z = _trailZ[last] - Math.Cos(rad) * remaining;
            heading = h;
        }

        /// <summary>Remembers where one instance stands, for the vertex shader: position, ground altitude, scale, and the heading (clockwise from
        /// north; the model's +z is its front) as its cosine and sine.</summary>
        private static void Place(GpuMesh m, int instance, float x, float ground, float z, float headingDegrees, float scale)
        {
            double rad = headingDegrees * Math.PI / 180.0;
            m.Places[instance * 2] = new Vector4(x, ground, z, scale);
            m.Places[instance * 2 + 1] = new Vector4((float)Math.Cos(rad), (float)Math.Sin(rad), 0f, 0f);
        }

        /// <summary>The mesh's vertices in its own metres, in the GPU layout, skinned to the animation frame when the mesh has bones.</summary>
        private static void Pose(MapMesh mesh, int frame, float[] staging)
        {
            float[] src = mesh.Vertices;
            int count = src.Length / MapMesh.FloatsPerVertex;
            bool skinned = mesh.BoneCount > 0 && mesh.FrameCount > 0;
            int matrixBase = frame * mesh.BoneCount * 12;
            int o = 0;
            for (int i = 0; i < count; i++)
            {
                int s = i * MapMesh.FloatsPerVertex;
                float px = src[s], py = src[s + 1], pz = src[s + 2];
                float nx = src[s + 3], ny = src[s + 4], nz = src[s + 5];
                if (skinned)
                {
                    float qx = 0, qy = 0, qz = 0, rx = 0, ry = 0, rz = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int weight = mesh.BoneWeights[i * 4 + k];
                        if (weight == 0) continue;
                        float w = weight * (1f / 255f);
                        int b = matrixBase + mesh.BoneIndices[i * 4 + k] * 12;
                        float[] mat = mesh.FrameMatrices;
                        qx += w * (mat[b] * px + mat[b + 1] * py + mat[b + 2] * pz + mat[b + 3]);
                        qy += w * (mat[b + 4] * px + mat[b + 5] * py + mat[b + 6] * pz + mat[b + 7]);
                        qz += w * (mat[b + 8] * px + mat[b + 9] * py + mat[b + 10] * pz + mat[b + 11]);
                        rx += w * (mat[b] * nx + mat[b + 1] * ny + mat[b + 2] * nz);
                        ry += w * (mat[b + 4] * nx + mat[b + 5] * ny + mat[b + 6] * nz);
                        rz += w * (mat[b + 8] * nx + mat[b + 9] * ny + mat[b + 10] * nz);
                    }
                    px = qx; py = qy; pz = qz;
                    float len = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz);
                    if (len > 1e-6f) { nx = rx / len; ny = ry / len; nz = rz / len; }
                }
                staging[o++] = px;
                staging[o++] = py;
                staging[o++] = pz;
                staging[o++] = nx;
                staging[o++] = ny;
                staging[o++] = nz;
                staging[o++] = src[s + 6];
                staging[o++] = src[s + 7];
                staging[o++] = 0f;
                staging[o++] = src[s + 8];
                staging[o++] = src[s + 9];
                staging[o++] = src[s + 10];
                staging[o++] = src[s + 11];
            }
        }

        public override void Draw(GpuContext gpu, FrameInfo f)
        {
            if (_drawn.Count == 0) return;
            DeviceContext ctx = gpu.Context;
            ctx.OutputMerger.SetDepthStencilState(gpu.ModelWrite, 1);       // stencil 1 marks the model: the text pass leaves those pixels alone
            ctx.OutputMerger.SetBlendState(null);
            ctx.InputAssembler.InputLayout = _layout;
            ctx.VertexShader.Set(_vs);
            ctx.PixelShader.Set(_ps);
            ctx.PixelShader.SetSampler(0, _sampler);
            ctx.VertexShader.SetConstantBuffer(1, _placeBuffer);
            ctx.PixelShader.SetConstantBuffer(1, _placeBuffer);
            // Opaque runs first (depth-written), then the see-through ones (glass, lamp covers) blended over them without writing depth.
            for (int pass = 0; pass < 2; pass++)
            {
                bool glass = pass == 1;
                if (glass)
                {
                    ctx.OutputMerger.SetDepthStencilState(gpu.ModelNoWrite, 1);
                    ctx.OutputMerger.SetBlendState(gpu.AlphaBlend);
                }
                foreach (GpuMesh m in _drawn)
                {
                    int[] runs = m.Source.Submeshes;
                    bool any = false;
                    for (int r = 0; r + 2 < runs.Length; r += 3) if ((((runs[r + 2] >> 8) & 127) != 0) == glass) { any = true; break; }
                    if (!any) continue;
                    ctx.InputAssembler.SetVertexBuffers(0, new VertexBufferBinding(m.Vertices, Stride, 0));
                    ctx.InputAssembler.SetIndexBuffer(m.Indices, Format.R16_UInt, 0);
                    for (int i = 0; i < m.Instances; i++)
                    {
                        for (int r = 0; r + 2 < runs.Length; r += 3)
                        {
                            // the run's third word: texture slot in the low byte, opacity percent above it (0 = opaque)
                            int percent = (runs[r + 2] >> 8) & 127;
                            if ((percent != 0) != glass) continue;
                            Vector4 place1 = m.Places[i * 2], place2 = m.Places[i * 2 + 1];
                            place2.Z = percent == 0 ? 1f : percent / 100f;
                            var material = new Vector4(((runs[r + 2] >> 15) & 127) / 100f, ((runs[r + 2] >> 22) & 127) / 100f, (float)_odometer, _skyClock);
                            SharpDX.DataStream place;
                            ctx.MapSubresource(_placeBuffer, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None, out place);
                            using (place) { place.Write(place1); place.Write(place2); place.Write(material); }
                            ctx.UnmapSubresource(_placeBuffer, 0);
                            ctx.PixelShader.SetShaderResource(0, m.Views[Math.Min(runs[r + 2] & 255, m.Views.Length - 1)]);
                            ctx.DrawIndexed(runs[r + 1], runs[r], 0);
                        }
                    }
                }
            }
            ctx.OutputMerger.SetBlendState(null);
            ctx.PixelShader.SetShaderResource(0, null);
            ctx.VertexShader.SetConstantBuffer(1, null);
            ctx.PixelShader.SetConstantBuffer(1, null);
        }

        public override void Dispose()
        {
            foreach (GpuMesh m in _meshes.Values) Free(m);
            _meshes.Clear();
            _placeBuffer.Dispose(); _sampler.Dispose(); _ps.Dispose(); _layout.Dispose(); _vs.Dispose();
        }
    }
}
