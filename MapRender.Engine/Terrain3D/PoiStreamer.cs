using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using MapRender.Poi;
using MapRender.Raster;
using MapyCzWpClientRT.Modules.Poi;
using MapyCzWpClientRT.Modules.Renderer;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>One map POI standing on the terrain. Built on a worker thread; the renderer owns the
    /// per-frame fields (YFrame, Pick sizes).</summary>
    internal sealed class StreamedPoi
    {
        public double X, Z;
        public float Y;                 // ground height + lift; refreshed by the renderer as finer terrain arrives
        public int YFrame = -100000;
        public ulong Id;
        public int Zoom;                // block zoom this POI came from
        public StreamedPoi Lead;        // group anchor (itself for a lone icon); icons that would overlap spread around it
        public float SlotX, SlotY;      // grid slot in the group (0,0 = the lead)
        public long IconId;
        public TerrainPickable Pick;    // reused every frame; Info is filled in at creation
    }

    /// <summary>One part of a line-geometry POI (a cable car, a lift, a metro line): world positions plus the style the server sends.</summary>
    internal sealed class StreamedLine
    {
        public ulong Id;
        public int Zoom;
        public double[] X, Z;
        public float[] Y;
        public float R, G, B, Alpha, Width;                 // main stroke: colour, opacity, width in screen pixels
        public float OR, OG, OB, OAlpha, OWidth;            // casing: the same, OWidth = total width (0 = none)
        public TerrainPickInfo Info;                        // the POI this line belongs to: a tap on the line opens it
    }

    internal sealed class PoiIconPixels
    {
        public int Width, Height;
        public int[] Pixels;            // 0xAARRGGBB, straight alpha
    }

    /// <summary>
    /// Streams map POIs exactly as the 2D map asks for them: 4x4-tile blocks at the LIVE DISPLAY ZOOM (the
    /// server answers with a density that suits that zoom; one fixed zoom hid most POIs), the same block keys
    /// and the same disk cache as the 2D map (PoiGridCache). Nearest the screen centre first, kept in a small LRU. Icons are
    /// fetched/decoded once and shared. No SharpDX types; all network and decoding on dedicated
    /// threads. The renderer decides what to draw each frame.
    /// </summary>
    internal sealed class PoiStreamer
    {
        private const int BlockTiles = 4;
        private const int MaxPerCell = 800;
        private const int MaxCells = 40;
        private const int MaxLinesPerCell = 150;
        public const double IconRequestScale = 2.0;
        private const double LiftMeters = 6.0;
        private const long StaleMs = 2000;

        public sealed class Cell
        {
            public int Zoom, Tx, Ty;                    // block coordinates (4x4 tiles) at Zoom
            public volatile List<StreamedPoi> Pois;     // null until fetched
            public volatile List<StreamedLine> Lines;   // set before Pois
            public bool Queued;
            public double Priority;
            public long LastWantedMs, RetryAtMs;
        }

        private readonly HeightField _field;
        private readonly IHeightSource _heights;
        private readonly object _lock = new object();
        private readonly Dictionary<long, Cell> _cells = new Dictionary<long, Cell>();
        private readonly List<Cell> _queue = new List<Cell>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ConcurrentDictionary<long, PoiIconPixels> _icons = new ConcurrentDictionary<long, PoiIconPixels>();
        private readonly HashSet<long> _iconTried = new HashSet<long>();
        private readonly RTImageDecoder _decoder = new RTImageDecoder();
        private PoiIconCatalog _catalog;
        private bool _catalogTried;
        private int _workers, _iconsPending;
        private volatile bool _cancelled;

        private readonly MapyCzWpClientRT.Core.MapStyleInfo _style;

        private readonly Func<long, bool> _typeFilter;      // null = every type
        private readonly PoiTypeStats _stats;

        /// <param name="typeFilter">Which POI types to keep (by the server's typeId); null keeps all. Applied to icons AND line geometry (a lift is both).</param>
        /// <param name="stats">Told about every type that arrives, before the filter.</param>
        public PoiStreamer(HeightField field, IHeightSource heights, Func<long, bool> typeFilter = null, PoiTypeStats stats = null)
        {
            _typeFilter = typeFilter;
            _stats = stats;
            _style = MapyCzWpClientRT.Core.MapStyleSettings.Current;
            _field = field;
            _heights = heights;
        }

        public void Cancel() { _cancelled = true; }

        /// <summary>Cells queued or being fetched, or icons still downloading.</summary>
        public bool Pending { get { lock (_lock) return _queue.Count > 0 || _workers > 0 || _iconsPending > 0; } }

        public bool TryGetIcon(long iconId, out PoiIconPixels pixels) { return _icons.TryGetValue(iconId, out pixels); }

        public static long CellKey(int zoom, int tx, int ty) { return ((long)zoom << 48) | ((long)(tx & 0xFFFFFF) << 24) | (long)(ty & 0xFFFFFF); }

        /// <summary>Bumped when a cell finishes or is dropped: the renderer re-groups its icons.</summary>
        public volatile int Version;

        /// <summary>Called every frame for the cells around the camera target.</summary>
        public void Want(int zoom, int tx, int ty, double priority)
        {
            long now = _clock.ElapsedMilliseconds;
            lock (_lock)
            {
                Cell c;
                long key = CellKey(zoom, tx, ty);
                if (!_cells.TryGetValue(key, out c))
                {
                    if (_cells.Count >= MaxCells) TrimLocked(now);
                    c = new Cell { Zoom = zoom, Tx = tx, Ty = ty };
                    _cells[key] = c;
                }
                c.LastWantedMs = now;
                c.Priority = priority;
                if (c.Pois == null && !c.Queued && now >= c.RetryAtMs)
                {
                    c.Queued = true;
                    _queue.Add(c);
                    if (_workers < 1 && !_cancelled)
                    {
                        _workers++;
                        LowPriorityWork.Run(WorkerLoop);
                    }
                }
            }
        }

        private void TrimLocked(long now)
        {
            // Drop the least recently wanted finished cells (never ones queued / being fetched).
            Cell oldest = null;
            foreach (var c in _cells.Values)
            {
                if (c.Queued || c.Pois == null) continue;
                if (oldest == null || c.LastWantedMs < oldest.LastWantedMs) oldest = c;
            }
            if (oldest != null) { _cells.Remove(CellKey(oldest.Zoom, oldest.Tx, oldest.Ty)); Version++; }
        }

        /// <summary>Appends the POI lists of the finished cells at <paramref name="zoom"/>. While the cell under
        /// the camera has not arrived yet at that zoom, the finished cells of other zooms fill in (so zooming
        /// does not blank the icons).</summary>
        public void CopyReady(int zoom, int centreTx, int centreTy, List<List<StreamedPoi>> into)
        {
            lock (_lock)
            {
                Cell centre;
                bool centreReady = _cells.TryGetValue(CellKey(zoom, centreTx, centreTy), out centre) && centre.Pois != null;
                foreach (var c in _cells.Values)
                {
                    List<StreamedPoi> p = c.Pois;
                    if (p == null || p.Count == 0) continue;
                    if (centreReady && c.Zoom != zoom) continue;
                    into.Add(p);
                }
            }
        }

        /// <summary>Appends the line parts of the finished cells (same rule as <see cref="CopyReady"/>).</summary>
        public void CopyReadyLines(int zoom, int centreTx, int centreTy, List<List<StreamedLine>> into)
        {
            lock (_lock)
            {
                Cell centre;
                bool centreReady = _cells.TryGetValue(CellKey(zoom, centreTx, centreTy), out centre) && centre.Pois != null;
                foreach (var c in _cells.Values)
                {
                    List<StreamedLine> l = c.Lines;
                    if (l == null || l.Count == 0) continue;
                    if (centreReady && c.Zoom != zoom) continue;
                    into.Add(l);
                }
            }
        }

        private static double StyleDouble(System.Collections.Generic.IDictionary<string, object> style, string key, double fallback)
        {
            object v;
            if (style != null && style.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch (Exception) { }
            }
            return fallback;
        }

        private static void StyleColor(System.Collections.Generic.IDictionary<string, object> style, string key, string fallback, out float r, out float g, out float b)
        {
            object v;
            string hex = fallback;
            if (style != null && style.TryGetValue(key, out v) && v is string && ((string)v).Length == 7) hex = (string)v;
            r = g = b = 0.5f;
            try
            {
                r = Convert.ToByte(hex.Substring(1, 2), 16) / 255f;
                g = Convert.ToByte(hex.Substring(3, 2), 16) / 255f;
                b = Convert.ToByte(hex.Substring(5, 2), 16) / 255f;
            }
            catch (Exception) { }
        }

        /// <summary>The line parts of a linestring POI, in world metres, with the server's style.</summary>
        private void AddLines(PoiMarker m, int zoom, List<StreamedLine> into, TerrainPickInfo info)
        {
            if (m.Geometry == null || m.Geometry.Type != "linestring" || m.Geometry.Data == null || into.Count >= MaxLinesPerCell) return;
            var style = m.Geometry.Style;
            double width = StyleDouble(style, "width", 4.0);
            if (width <= 0) width = 4.0;
            double outlineW = StyleDouble(style, "outlineWidth", 0.0);
            double outlineA = StyleDouble(style, "outlineOpacity", 0.0);
            var line = new StreamedLine
            {
                Zoom = zoom,
                Alpha = (float)StyleDouble(style, "opacity", 0.8),
                Width = (float)width,
                OAlpha = (float)outlineA,
                OWidth = outlineW > 0 && outlineA > 0 ? (float)(width + 2.0 * outlineW) : 0f,
            };
            StyleColor(style, "color", "#3388FF", out line.R, out line.G, out line.B);
            StyleColor(style, "outlineColor", "#FFFFFF", out line.OR, out line.OG, out line.OB);
            int part = 0;
            foreach (string raw in m.Geometry.Data)
            {
                part++;
                List<MapRender.Route.GeoPoint> pts;
                try { pts = MapRender.Route.MapyGeometryCodec.Decode(raw); }
                catch (FormatException) { continue; }
                if (pts == null || pts.Count < 2) continue;
                var xs = new double[pts.Count];
                var zs = new double[pts.Count];
                var ys = new float[pts.Count];
                for (int i = 0; i < pts.Count; i++)
                {
                    _field.LatLonToLocal(pts[i].Lat, pts[i].Lon, out xs[i], out zs[i]);
                    ys[i] = _heights.HeightAt(xs[i], zs[i]) + 3f;
                }
                into.Add(new StreamedLine
                {
                    Id = (ulong)m.Id * 16UL + (ulong)Math.Min(part, 15), Zoom = zoom, X = xs, Z = zs, Y = ys,
                    R = line.R, G = line.G, B = line.B, Alpha = line.Alpha, Width = line.Width,
                    OR = line.OR, OG = line.OG, OB = line.OB, OAlpha = line.OAlpha, OWidth = line.OWidth, Info = info,
                });
                if (into.Count >= MaxLinesPerCell) return;
            }
        }

        private void WorkerLoop()
        {
            while (!_cancelled)
            {
                Cell cell = null;
                lock (_lock)
                {
                    long now = _clock.ElapsedMilliseconds;
                    for (int i = _queue.Count - 1; i >= 0; i--)
                    {
                        if (now - _queue[i].LastWantedMs > StaleMs)
                        {
                            _queue[i].Queued = false;
                            _queue.RemoveAt(i);
                        }
                    }
                    if (_queue.Count == 0) { _workers--; return; }
                    int best = 0;
                    for (int i = 1; i < _queue.Count; i++)
                        if (_queue[i].Priority < _queue[best].Priority) best = i;
                    cell = _queue[best];
                    _queue.RemoveAt(best);
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    FetchCell(cell);
                    Terrain3DLog.Write("POI block z" + cell.Zoom + "/" + cell.Tx + "/" + cell.Ty + ": " +
                                       (cell.Pois != null ? cell.Pois.Count + " POIs" : "failed") + " in " + sw.ElapsedMilliseconds + " ms");
                    Version++;
                }
                catch (Exception ex)
                {
                    Terrain3DLog.Write("POI cell " + cell.Tx + "/" + cell.Ty + " EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                    cell.RetryAtMs = _clock.ElapsedMilliseconds + 15000;
                }
                finally
                {
                    lock (_lock) cell.Queued = false;
                }
            }
            lock (_lock) _workers--;
        }

        private void EnsureCatalog()
        {
            if (_catalogTried) return;
            _catalogTried = true;
            PoiIconCatalog catalog = null;
            byte[] cached = PoiIconCache.TryLoadCatalogBytes();
            if (cached != null)
            {
                try { catalog = PoiIconCatalog.Parse(cached); } catch { catalog = null; }
            }
            if (catalog == null || catalog.TypeCount == 0)
            {
                byte[] resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint, PoiIconCatalog.BuildRequest());
                if (resp != null)
                {
                    try
                    {
                        var fetched = PoiIconCatalog.Parse(resp);
                        if (fetched.TypeCount > 0) { catalog = fetched; PoiIconCache.SaveCatalogBytes(resp); }
                    }
                    catch { }
                }
            }
            _catalog = catalog;
        }

        private void FetchCell(Cell cell)
        {
            EnsureCatalog();
            if (_catalog == null)
            {
                _catalogTried = false;          // try again later
                cell.RetryAtMs = _clock.ElapsedMilliseconds + 15000;
                return;
            }

            double x0, z0, x1, z1, lat0, lon0, lat1, lon1;
            _field.TileToLocal(cell.Zoom, cell.Tx * BlockTiles, cell.Ty * BlockTiles, out x0, out z0);
            _field.TileToLocal(cell.Zoom, (cell.Tx + 1) * BlockTiles, (cell.Ty + 1) * BlockTiles, out x1, out z1);
            _field.LocalToLatLon(x0, z0, out lat0, out lon0);
            _field.LocalToLatLon(x1, z1, out lat1, out lon1);
            var box = new BoundingBox(Math.Min(lon0, lon1), Math.Min(lat0, lat1), Math.Max(lon0, lon1), Math.Max(lat0, lat1));

            // Same key and disk cache as the 2D map's block fetch (PoiModule.StartBlockFetch).
            string cacheKey = PoiGridCache.Key(cell.Zoom, cell.Tx, cell.Ty, _style.PoiMapsetId);
            byte[] resp = PoiGridCache.TryLoad(cacheKey);
            if (resp == null)
            {
                resp = MapyHttpClient.PostFrpc(PoiAggProtocol.DefaultEndpoint,
                    PoiAggProtocol.BuildLookupBox(box, cell.Zoom, new PoiLookupOptions { MapsetId = _style.PoiMapsetId }));
                if (resp != null) PoiGridCache.Save(cacheKey, resp);
            }
            if (resp == null) { cell.RetryAtMs = _clock.ElapsedMilliseconds + 15000; return; }
            PoiLookupResult result = PoiAggProtocol.ParseLookupResponse(resp);

            var list = new List<StreamedPoi>();
            var lines = new List<StreamedLine>();
            var iconIds = new HashSet<long>();
            foreach (PoiMarker m in result.Markers)
            {
                if (list.Count >= MaxPerCell) break;
                if (_stats != null) _stats.Note(m.TypeId, m.Title);
                if (_typeFilter != null && !_typeFilter(m.TypeId)) continue;
                // What a tap on this POI (its icon, or its line: a lift is a line plus an icon) resolves to.
                var info = new TerrainPickInfo
                {
                    Title = string.IsNullOrEmpty(m.Title) ? "(unnamed)" : m.Title,
                    Subtitle = m.Lat.ToString("F5", System.Globalization.CultureInfo.InvariantCulture) + ", " +
                               m.Lon.ToString("F5", System.Globalization.CultureInfo.InvariantCulture),
                    PoiId = m.Id,
                    Source = m.Source,
                    Lat = m.Lat,
                    Lon = m.Lon,
                };
                AddLines(m, cell.Zoom, lines, info);
                // Line-geometry POIs (cable cars, lifts, metro lines) have their own icon at their lat/lon, as on the 2D map; only the
                // line is not drawn here. They used to be skipped altogether, which is why the lift icons were missing.
                if (m.Lat == 0 && m.Lon == 0) continue;
                PoiIconInfo icon;
                if (!_catalog.TryGetIcon(m.TypeId, out icon)) continue;

                double x, z;
                _field.LatLonToLocal(m.Lat, m.Lon, out x, out z);
                list.Add(new StreamedPoi
                {
                    X = x, Z = z,
                    Y = _heights.HeightAt(x, z) + (float)LiftMeters,
                    IconId = icon.Id,
                    Id = (ulong)m.Id,
                    Zoom = cell.Zoom,
                    Pick = new TerrainPickable { X = (float)x, Z = (float)z, Info = info },
                });
                info.IconId = icon.Id;
                iconIds.Add(icon.Id);
            }
            cell.Lines = lines;
            cell.Pois = list;       // drawable as soon as each icon below arrives

            foreach (long id in iconIds) LoadIcon(id);
        }

        private void LoadIcon(long iconId)
        {
            lock (_lock)
            {
                if (_icons.ContainsKey(iconId) || !_iconTried.Add(iconId)) return;
                _iconsPending++;
            }
            try
            {
                byte[] png = PoiIconCache.TryLoadIcon(iconId, IconRequestScale);
                if (png == null)
                {
                    png = MapyHttpClient.GetBytes(PoiIconCatalog.IconUrl(iconId, IconRequestScale));
                    if (png != null) PoiIconCache.SaveIcon(iconId, IconRequestScale, png);
                }
                SpriteImage sprite = png != null ? _decoder.Decode(png) : null;
                if (sprite != null)
                    _icons[iconId] = new PoiIconPixels { Width = sprite.Width, Height = sprite.Height, Pixels = sprite.Pixels };
            }
            catch (Exception ex)
            {
                Terrain3DLog.Write("POI icon " + iconId + " EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                lock (_lock) _iconsPending--;
            }
        }
    }
}
