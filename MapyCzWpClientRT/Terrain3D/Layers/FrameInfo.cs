using System;
using SharpDX;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>What does not change while a scene is shown: the coordinate frame, the height sources and the
    /// text scale. Handed to every layer when a scene is set.</summary>
    internal sealed class SceneInfo
    {
        public HeightField Field;
        /// <summary>The quadtree (finest resident height), or the start block when there is no tree.</summary>
        public IHeightSource Heights;
        public TerrainQuadtree Tree;
        /// <summary>Summits found in the start block (the peak labels).</summary>
        public System.Collections.Generic.List<TerrainPeak> Peaks;
        /// <summary>Physical pixels per DIP, so map text is the size the 2D map shows it.</summary>
        public float UiScale = 2f;
    }

    /// <summary>
    /// Everything a layer needs to know about the frame being drawn: camera, matrices, viewport, time, and the
    /// projection helpers (screen rectangle of a billboard, ground drop, terrain occlusion, frustum test). One
    /// object, rewritten by the renderer at the start of every frame, so layers never allocate for it.
    /// It also keeps the last frame's values afterwards, which is what tap picking projects with.
    /// </summary>
    internal sealed class FrameInfo
    {
        private const float EarthRadiusMeters = 6371000f;
        public const float NearPlane = 30f;
        public const float FarPlane = 300000f;

        public SceneInfo Scene;
        public TerrainCameraState Camera;
        public Vector3 Eye;
        public Matrix ViewProj;
        public int WidthPx, HeightPx;
        public float Exaggeration = 1f;
        /// <summary>Earth curvature in use this frame (0 in the top-down view).</summary>
        public float Curvature = 1f;
        public bool Ortho;
        /// <summary>Top-down: screen pixels per world metre. 0 in the tilted view.</summary>
        public float OrthoPxPerMeter;
        /// <summary>Perspective focal length in pixels (height / (2 tan(fov/2))).</summary>
        public float FocalPx = 1000f;
        /// <summary>Milliseconds since the renderer was created.</summary>
        public double NowMs;
        /// <summary>The page redraws from its slow idle timer.</summary>
        public bool Throttled;
        /// <summary>Texel size of one map tile (the 2D equivalent zoom depends on it).</summary>
        public int MapTileSize = 384;
        public bool Valid;

        // ---- frustum ----
        private readonly float[] _planes = new float[24];
        private readonly float[] _row4 = new float[4];

        /// <summary>Six frustum planes (a,b,c,d) from the row-vector view*proj matrix; inside means dot >= 0.</summary>
        public void SetViewProj(Matrix m)
        {
            ViewProj = m;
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

        /// <summary>Conservative: false only when the box (curvature drop and exaggeration accounted for) lies wholly
        /// outside one frustum plane. <paramref name="margin"/> widens the sides (a prefetch zone).</summary>
        public bool IsBoxVisible(float minX, float maxX, float minY, float maxY, float minZ, float maxZ, float margin = 0f)
        {
            // Drop grows with distance from the eye: smallest at the nearest xz point, largest at the farthest corner.
            float nx = Math.Max(minX, Math.Min(Eye.X, maxX)) - Eye.X;
            float nz = Math.Max(minZ, Math.Min(Eye.Z, maxZ)) - Eye.Z;
            float fx = Math.Max(Math.Abs(minX - Eye.X), Math.Abs(maxX - Eye.X));
            float fz = Math.Max(Math.Abs(minZ - Eye.Z), Math.Abs(maxZ - Eye.Z));
            float k = Curvature * (0.5f / EarthRadiusMeters);
            float dropMin = k * (nx * nx + nz * nz), dropMax = k * (fx * fx + fz * fz);
            float yLo = (minY - dropMax) * Exaggeration, yHi = (maxY - dropMin) * Exaggeration;
            if (yLo > yHi) { float t = yLo; yLo = yHi; yHi = t; }

            for (int i = 0; i < 6; i++)
            {
                float a = _planes[i * 4], b = _planes[i * 4 + 1], cc = _planes[i * 4 + 2], d = _planes[i * 4 + 3];
                if (margin > 0f && i < 4 && i != 2)     // not the bottom plane: the ground at the camera's feet needs no prefetch
                {
                    // Left/right/top only: widen by margin x the w row, i.e. |x| <= (1+margin) w.
                    a += margin * _row4[0]; b += margin * _row4[1]; cc += margin * _row4[2]; d += margin * _row4[3];
                }
                float px = a >= 0 ? maxX : minX;
                float py = b >= 0 ? yHi : yLo;
                float pz = cc >= 0 ? maxZ : minZ;
                if (a * px + b * py + cc * pz + d < 0) return false;
            }
            return true;
        }

        /// <summary>Distance from the eye to the nearest point of a quadtree node's box (horizontal only when top-down).</summary>
        public double NodeDistance(QNode n)
        {
            double dx = Math.Max(Math.Max(n.MinX - Eye.X, 0.0), Eye.X - n.MaxX);
            double dz = Math.Max(Math.Max(n.MinZ - Eye.Z, 0.0), Eye.Z - n.MaxZ);
            double dy = 0.0;
            if (!Ortho)
            {
                double lo = n.MinY * Exaggeration, hi = n.MaxY * Exaggeration;
                dy = Math.Max(Math.Max(lo - Eye.Y, 0.0), Eye.Y - hi);
            }
            return Math.Sqrt(dx * dx + dz * dz + dy * dy);
        }

        /// <summary>On-screen size of one cell of the node's mesh, in pixels.</summary>
        public double NodeCellPixels(QNode n)
        {
            double cell = (n.MaxX - n.MinX) / TerrainQuadtree.Cells;
            if (Ortho) return cell * OrthoPxPerMeter;
            return cell * FocalPx / Math.Max(NodeDistance(n), NearPlane);
        }

        /// <summary>Is the node's box inside the view (or, with a margin, inside the widened prefetch zone)?</summary>
        public bool IsNodeVisible(QNode n, float margin = 0f)
        {
            return IsBoxVisible((float)n.MinX, (float)n.MaxX, n.MinY, n.MaxY, (float)n.MinZ, (float)n.MaxZ, margin);
        }

        /// <summary>The ground drop the vertex shader applies (real metres), for this frame's eye.</summary>
        public float Drop(float x, float z)
        {
            float dx = x - Eye.X, dz = z - Eye.Z;
            return Curvature * (dx * dx + dz * dz) * (0.5f / EarthRadiusMeters);
        }

        /// <summary>True if terrain stands between the eye and <paramref name="target"/> (given in RENDERED space,
        /// i.e. altitude already exaggerated).</summary>
        public bool IsOccluded(Vector3 target)
        {
            if (Ortho) return false;   // straight down: nothing can stand between eye and ground
            const int steps = 48;
            for (int i = 1; i < steps; i++)
            {
                float t = i / (float)steps;
                if (t > 0.97f) break;                        // the last few % are the slope the icon stands on
                Vector3 pt = Eye + (target - Eye) * t;
                float ground = (Scene.Heights.HeightAt(pt.X, pt.Z) - Drop(pt.X, pt.Z)) * Exaggeration;
                if (pt.Y < ground - 4f) return true;
            }
            return false;
        }

        /// <summary>On-screen rectangle of a billboard in physical pixels plus its view depth. The billboard stands on
        /// its anchor: centred horizontally, extending UP. False when the anchor is behind the camera.</summary>
        public bool ScreenRect(TerrainPickable p, out float left, out float top, out float right, out float bottom, out float depth)
        {
            Vector4 clip = Vector4.Transform(new Vector4(p.X, (p.Y - Drop(p.X, p.Z)) * Exaggeration, p.Z, 1f), ViewProj);
            if (clip.W <= 0.0001f)
            {
                left = top = right = bottom = depth = 0f;
                return false;
            }
            float sx = (clip.X / clip.W * 0.5f + 0.5f) * WidthPx;
            float sy = (0.5f - clip.Y / clip.W * 0.5f) * HeightPx;
            sx += p.OffXPx; sy += p.OffYPx;
            left = sx - p.WidthPx * 0.5f;
            right = sx + p.WidthPx * 0.5f;
            top = sy - p.HeightPx;
            bottom = sy;
            depth = clip.W;
            return true;
        }

        /// <summary>The 2D map's zoom for this view (log2 of the equator metres per tile pixel over the metres per
        /// screen pixel at the target), and the latitude there.</summary>
        public double Zoom2D(out double lat)
        {
            double lon;
            Scene.Field.LocalToLatLon(Camera.TargetX, Camera.TargetZ, out lat, out lon);
            double ppm = Ortho ? OrthoPxPerMeter : FocalPx / Math.Max(Camera.Distance, 1.0);
            double equatorMpp = 40075016.686 * Math.Cos(lat * Math.PI / 180.0) / MapTileSize;
            return Math.Log(equatorMpp * ppm, 2);
        }
    }
}
