using System;
using System.Collections.Generic;
using SharpDX;

namespace MapyCzWpClientRT.Terrain3D.Layers
{
    /// <summary>
    /// The single owner of everything a tap can hit. Layers register their tappable billboards here: "static" ones
    /// live as long as the scene (summit labels), "dynamic" ones are re-registered every frame (the POIs that were
    /// drawn). The text layer reads the same list as obstacles. A tap is resolved against the matrices of the frame
    /// that is on screen.
    /// </summary>
    internal sealed class PickingService
    {
        private readonly List<TerrainPickable> _items = new List<TerrainPickable>();
        private int _staticCount;

        /// <summary>What the last Pick call saw, in one line, shown on the test page: a tap that "does nothing" is otherwise
        /// indistinguishable from one that missed, was occluded, or never reached the renderer.</summary>
        public string LastReport { get; private set; }

        /// <summary>The line sets whose lines can be tapped (those carrying a <see cref="MapLine.Pick"/>); set by the renderer.</summary>
        public OverlayModel Overlays;

        public IList<TerrainPickable> Items { get { return _items; } }
        public int StaticCount { get { return _staticCount; } }
        public int Count { get { return _items.Count; } }

        /// <summary>A pickable that stays until the scene is released. Call before any dynamic ones are added.</summary>
        public void AddStatic(TerrainPickable p)
        {
            _items.Insert(_staticCount, p);
            _staticCount++;
        }

        /// <summary>Start of a frame: last frame's dynamic pickables leave the list.</summary>
        public void ClearDynamic()
        {
            if (_items.Count > _staticCount) _items.RemoveRange(_staticCount, _items.Count - _staticCount);
        }

        public void AddDynamic(TerrainPickable p) { _items.Add(p); }

        public void Clear()
        {
            _items.Clear();
            _staticCount = 0;
        }

        /// <summary>Picks the billboard NEAREST to a tap, among those within <paramref name="radiusPx"/> of it (physical
        /// pixels), measured as distance from the tap to the billboard's on-screen rectangle (0 inside it).
        ///
        /// WHY NEAREST-WITHIN-RADIUS, not "tap must land inside the rectangle": the targets are tiny (a POI icon is
        /// ~20 px, a summit label ~65x45 px on a 768x1280 screen), a fraction of a fingertip; the device log showed taps
        /// landing 38-117 px from the nearest target. Phone maps all pick this way: closest target to the touch wins.
        ///
        /// Terrain occlusion still applies (an icon behind a ridge isn't drawn, so it isn't pickable), tested at the
        /// icon's base, middle and top: at a typical orbit distance one pixel is ~7 m of world, so a 50 px icon is ~350 m
        /// tall and a ridge can hide its base while most of it is on screen.</summary>
        public TerrainPickInfo Pick(FrameInfo f, float tapXPx, float tapYPx, float radiusPx)
        {
            List<Hit> hits = Collect(f, tapXPx, tapYPx, radiusPx, true);
            return hits.Count > 0 ? hits[0].Info : null;
        }

        /// <summary>Every visible target within the radius, nearest first (the POI chooser).</summary>
        public List<TerrainPickInfo> PickAll(FrameInfo f, float tapXPx, float tapYPx, float radiusPx)
        {
            var result = new List<TerrainPickInfo>();
            foreach (Hit h in Collect(f, tapXPx, tapYPx, radiusPx, false)) result.Add(h.Info);
            return result;
        }

        /// <summary>Taps on lines (a lift, a metro line): the distance from the tap to the line on the screen, in this frame's projection. A segment with an end
        /// behind the camera is skipped. Terrain occlusion is not tested - a line is on the ground, and a tap is a deliberate act.</summary>
        private void CollectLines(FrameInfo f, float tapX, float tapY, float radiusPx, List<Hit> hits)
        {
            if (Overlays == null) return;
            foreach (KeyValuePair<string, List<MapLine>> set in Overlays.LineSets)
            {
                foreach (MapLine line in set.Value)
                {
                    if (line.Pick == null || !line.Placed || line.LocalX == null) continue;
                    float best = float.MaxValue, depth = 0f;
                    float px = 0, py = 0, pw = 0;
                    bool havePrev = false;
                    for (int i = 0; i < line.LocalX.Length; i++)
                    {
                        Vector4 clip = Vector4.Transform(new Vector4((float)line.LocalX[i], (line.LocalY[i] - f.Drop((float)line.LocalX[i], (float)line.LocalZ[i])) * f.Exaggeration, (float)line.LocalZ[i], 1f), f.ViewProj);
                        if (clip.W <= 0.0001f) { havePrev = false; continue; }
                        float sx = (clip.X / clip.W * 0.5f + 0.5f) * f.WidthPx, sy = (0.5f - clip.Y / clip.W * 0.5f) * f.HeightPx;
                        if (havePrev)
                        {
                            float d = DistanceToSegment(tapX, tapY, px, py, sx, sy);
                            if (d < best) { best = d; depth = (pw + clip.W) * 0.5f; }
                        }
                        px = sx; py = sy; pw = clip.W; havePrev = true;
                    }
                    if (best <= radiusPx) hits.Add(new Hit { Info = line.Pick, Dist = best, Depth = depth });
                }
            }
        }

        private static float DistanceToSegment(float x, float y, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax, dy = by - ay;
            float len2 = dx * dx + dy * dy;
            float t = len2 > 0f ? Math.Max(0f, Math.Min(1f, ((x - ax) * dx + (y - ay) * dy) / len2)) : 0f;
            float cx = ax + t * dx - x, cy = ay + t * dy - y;
            return (float)Math.Sqrt(cx * cx + cy * cy);
        }

        private struct Hit { public TerrainPickInfo Info; public float Dist, Depth; }

        private List<Hit> Collect(FrameInfo f, float tapXPx, float tapYPx, float radiusPx, bool report)
        {
            var hits = new List<Hit>();
            if (!f.Valid || f.Scene == null)
            {
                if (report) LastReport = "tap " + (int)tapXPx + "," + (int)tapYPx + ": no frame yet";
                return hits;
            }

            float tanHalfFov = (float)Math.Tan(TerrainCameraState.FovDegrees * Math.PI / 360.0);
            int behind = 0, inRadius = 0, occludedCount = 0;
            var closest = new List<string>();
            var closestDist = new List<float>();

            foreach (TerrainPickable p in _items)
            {
                if (p.ObstacleOnly) continue;
                float l, t, r, b, w;
                if (!f.ScreenRect(p, out l, out t, out r, out b, out w)) { behind++; continue; }

                float dx = Math.Max(0f, Math.Max(l - tapXPx, tapXPx - r));
                float dy = Math.Max(0f, Math.Max(t - tapYPx, tapYPx - b));
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);

                string why = "too far";
                if (dist <= radiusPx)
                {
                    inRadius++;
                    float worldPerPixel = w * 2f * tanHalfFov / f.HeightPx;
                    float iconWorldHeight = p.HeightPx * worldPerPixel;
                    float baseY = (p.Y - f.Drop(p.X, p.Z)) * f.Exaggeration;
                    bool visible =
                        !f.IsOccluded(new Vector3(p.X, baseY, p.Z)) ||
                        !f.IsOccluded(new Vector3(p.X, baseY + 0.5f * iconWorldHeight, p.Z)) ||
                        !f.IsOccluded(new Vector3(p.X, baseY + iconWorldHeight, p.Z));
                    if (!visible) { occludedCount++; why = "hidden by terrain"; }
                    else
                    {
                        why = "candidate";
                        hits.Add(new Hit { Info = p.Info, Dist = dist, Depth = w });
                    }
                }

                if (report)
                {
                    string line = "'" + p.Info.Title + "' " + (int)dist + "px [" + (int)l + "," + (int)t + " - " + (int)r + "," + (int)b + "] " + why;
                    int at = closestDist.Count;
                    for (int i = 0; i < closestDist.Count; i++) if (dist < closestDist[i]) { at = i; break; }
                    if (at < 3) { closestDist.Insert(at, dist); closest.Insert(at, line); }
                    if (closest.Count > 3) { closest.RemoveAt(3); closestDist.RemoveAt(3); }
                }
            }

            CollectLines(f, tapXPx, tapYPx, radiusPx, hits);

            // Closest wins; within 2 px of a tie the nearer-to-camera one does.
            hits.Sort((a, b) =>
            {
                if (Math.Abs(a.Dist - b.Dist) > 2f) return a.Dist.CompareTo(b.Dist);
                return a.Depth.CompareTo(b.Depth);
            });

            if (report)
            {
                LastReport = "tap " + (int)tapXPx + "," + (int)tapYPx + " of " + f.WidthPx + "x" + f.HeightPx +
                             ", radius " + (int)radiusPx + "px | " + _items.Count + " targets (" + behind + " behind cam, " +
                             inRadius + " in radius, " + occludedCount + " hidden) | RESULT " +
                             (hits.Count > 0 ? "'" + hits[0].Info.Title + "'" : "nothing") +
                             " | nearest: " + string.Join(" ; ", closest);
            }
            return hits;
        }
    }
}
