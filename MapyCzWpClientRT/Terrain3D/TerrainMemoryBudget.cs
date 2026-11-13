using System;

namespace MapyCzWpClientRT.Terrain3D
{
    /// <summary>
    /// Decides how many map textures and terrain meshes the 3D view may keep on the GPU, from the memory the
    /// OS says this app may use (Windows.System.MemoryManager) minus what the rest of the app already holds.
    /// Re-evaluated every couple of seconds: it shrinks at once when memory gets tight and grows back slowly.
    /// UI thread only.
    /// </summary>
    internal sealed class TerrainMemoryBudget
    {
        // Share of the OS limit the app as a whole may reach; the rest is headroom for transient decode /
        // render buffers, GC slack and the old map's caches growing while the 3D page is open.
        private const double UsableShare = 0.80;
        // Above this share of the limit the caps are cut hard, whatever the estimate says.
        private const double PressureShare = 0.90;
        // Of the room left for the terrain, textures get this share (the rest goes to meshes).
        private const double TextureShare = 0.70;

        private const int MinTextures = 48, MaxTextures = 320;
        private const int MinNodes = 200, MaxNodes = 1200;
        private const int FallbackTextures = 110, FallbackNodes = 480;
        private const double UpdateEveryMs = 2000;
        private const int GrowTextures = 6, GrowNodes = 24;     // per update

        private readonly Action<string> _log;
        private readonly bool _known;
        private double _lastUpdateMs = -1e9;

        /// <summary>Bytes one map texture costs: BGRA with a full mip chain, plus ~25 % for its labels/lines on the CPU side.</summary>
        public readonly long TextureBytes;
        /// <summary>Bytes one terrain mesh costs: vertex + index buffers incl. skirts, plus node bookkeeping.</summary>
        public readonly long NodeBytes;

        public long LimitBytes { get; private set; }
        public long UsageBytes { get; private set; }
        public int Textures { get; private set; }
        public int Nodes { get; private set; }
        public string Text { get; private set; }

        /// <param name="tileSize">Map texture side in pixels.</param>
        /// <param name="cells">Quadtree mesh cells per side.</param>
        public TerrainMemoryBudget(int tileSize, int cells, Action<string> log)
        {
            _log = log;
            TextureBytes = (long)(tileSize * (double)tileSize * 4.0 * (4.0 / 3.0) * 1.25);
            int verts = (cells + 1) * (cells + 1) + 4 * (cells + 1);                 // grid + skirt ring
            int indices = (cells * cells + 4 * cells) * 6;
            NodeBytes = (long)((verts * 36L + indices * 4L) * 1.3);                  // 9 floats/vertex, 32-bit indices worst case
            Textures = FallbackTextures;
            Nodes = FallbackNodes;
            try
            {
                LimitBytes = (long)Windows.System.MemoryManager.AppMemoryUsageLimit;
                UsageBytes = (long)Windows.System.MemoryManager.AppMemoryUsage;
                _known = LimitBytes > 0;
            }
            catch (Exception ex)
            {
                _known = false;
                _log("memory budget: MemoryManager unavailable (" + ex.GetType().Name + ": " + ex.Message + ")");
            }
            if (_known)
            {
                // First evaluation: no previous caps to grow slowly from, take the computed target straight away.
                int t, n;
                Compute(0, 0, out t, out n);
                Textures = t; Nodes = n;
            }
            Text = Describe();
            _log("memory budget: " + Text);
        }

        /// <summary>Re-read the OS figures and move the caps. Returns true when they changed.</summary>
        public bool Update(double nowMs, int texturesHeld, int nodesHeld)
        {
            if (!_known || nowMs - _lastUpdateMs < UpdateEveryMs) return false;
            _lastUpdateMs = nowMs;
            try
            {
                LimitBytes = (long)Windows.System.MemoryManager.AppMemoryUsageLimit;
                UsageBytes = (long)Windows.System.MemoryManager.AppMemoryUsage;
            }
            catch { return false; }

            int t, n;
            Compute(texturesHeld, nodesHeld, out t, out n);
            bool pressure = UsageBytes > PressureShare * LimitBytes;
            int nt = Textures, nn = Nodes;
            // Down at once, up in small steps (a cap that flaps would evict and re-upload the same tiles).
            if (t < nt || pressure) nt = Math.Max(MinTextures, pressure ? Math.Min(t, nt - nt / 5) : t);
            else nt = Math.Min(t, nt + GrowTextures);
            if (n < nn || pressure) nn = Math.Max(MinNodes, pressure ? Math.Min(n, nn - nn / 5) : n);
            else nn = Math.Min(n, nn + GrowNodes);

            bool changed = nt != Textures || nn != Nodes;
            Textures = nt; Nodes = nn;
            Text = Describe();
            if (changed) _log("memory budget: " + Text + (pressure ? " [PRESSURE]" : ""));
            return changed;
        }

        // Target caps. What the terrain holds now is part of the usage reading, so it is taken out to get the
        // memory used by everything else, then the usable share of the limit is split between textures and meshes.
        private void Compute(int texturesHeld, int nodesHeld, out int textures, out int nodes)
        {
            long terrain = texturesHeld * TextureBytes + nodesHeld * NodeBytes;
            long others = Math.Max(0, UsageBytes - terrain);
            long room = (long)(LimitBytes * UsableShare) - others;
            if (room < 0) room = 0;
            long texBytes = (long)(room * TextureShare);
            long nodeBytes = room - texBytes;
            textures = (int)Math.Max(MinTextures, Math.Min(MaxTextures, texBytes / TextureBytes));
            nodes = (int)Math.Max(MinNodes, Math.Min(MaxNodes, nodeBytes / NodeBytes));
        }

        private string Describe()
        {
            if (!_known) return "limit unknown, using fixed caps: " + Textures + " textures, " + Nodes + " meshes";
            return "OS limit " + Mb(LimitBytes) + " MB, app uses " + Mb(UsageBytes) + " MB (usable " + Mb((long)(LimitBytes * UsableShare)) +
                   " MB) -> map textures " + Textures + " (" + (TextureBytes / 1048576.0).ToString("0.00") + " MB each, " + Mb(Textures * TextureBytes) +
                   " MB), meshes " + Nodes + " (" + (NodeBytes / 1024) + " KB each, " + Mb(Nodes * NodeBytes) + " MB)";
        }

        private static long Mb(long bytes) { return bytes / (1024 * 1024); }
    }
}
