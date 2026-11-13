using System;
using System.Collections.Generic;

namespace MapyCzWpClientRT.Terrain3D
{
    internal sealed class TerrainPeak
    {
        public double X, Z;
        public float Elevation;
        public string Name;     // null when no name could be found - the label then shows altitude only
    }

    /// <summary>A named point that might name a nearby summit (a POI's title and local position).</summary>
    internal struct NameCandidate
    {
        public string Title;
        public double X, Z;
    }

    /// <summary>
    /// Finds mountain summits in a height field and names them where it can.
    ///
    /// WHY DETECT THEM INSTEAD OF LOOKING THEM UP: checked 2026-11-12 against the live feeds - the
    /// POI lookup (/poiagg) returns no peak markers in ANY mapset (it has lakes, lifts,
    /// signposts, huts), and the z13-15 vector tiles carry no peak text labels in the map style
    /// this app uses. So summits come from the terrain itself, which also means the altitude on
    /// the label is the real surveyed value in the data being drawn, to within the 0.1 m
    /// precision and the ~6 m sample spacing - the label can never disagree with the mountain
    /// under it.
    ///
    /// DETECTION: a coarse grid (about 50 m cells) point counts as a summit when it is the
    /// highest thing within ~600 m AND stands at least MinRiseMeters above the lowest ground in
    /// that window - the second test is what keeps a bump on a plateau from being called a
    /// peak. Candidates are taken tallest-first and anything within MinSeparationMeters of an
    /// already-chosen taller peak is dropped (shoulders and sub-summits of the same mountain).
    /// The winner is then refined on the full-resolution grid so the label sits on the true top.
    ///
    /// NAMES: only from POI titles containing "vrch" (vrchol/vrch = summit/peak) near the top.
    /// Nearest-marker-of-any-kind was tried on paper and rejected: Chopok's summit has a cable-car
    /// station 10 m from it, which would have been labelled "Chopok, lanovka". A summit with no
    /// such marker stays unnamed and shows altitude only, rather than guessing.
    /// </summary>
    internal static class PeakFinder
    {
        private const int CoarseStepSamples = 8;
        private const int WindowRadiusCells = 12;      // ~600 m at 6 m samples
        private const int EdgeMarginCells = 4;         // ~200 m
        private const float MinRiseMeters = 100f;
        private const double MinSeparationMeters = 900.0;
        private const double NameRadiusMeters = 500.0;
        private const int RefineRadiusSamples = 14;    // ~85 m

        public static List<TerrainPeak> Find(HeightField field, int maxPeaks)
        {
            int step = CoarseStepSamples;
            int cols = (field.Width - 1) / step + 1;
            int rows = (field.Height - 1) / step + 1;
            var coarse = new float[cols * rows];
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                    coarse[j * cols + i] = field.Elevation[(j * step) * field.Width + i * step];

            int r = WindowRadiusCells;
            var candidates = new List<int[]>();
            // The window is CLIPPED at the grid edge rather than a wide border being skipped.
            // A slope that merely continues off the map cannot pass: the higher ground toward
            // the edge is inside the clipped window, so the cell is not its maximum. Only a thin
            // margin is skipped, because a "summit" on the very last cells can't be told apart
            // from the map simply ending. (Skipping a full window radius, as first written,
            // dropped the tallest peak in the Chopok scene - it stands 245 m from the east edge.)
            for (int j = EdgeMarginCells; j < rows - EdgeMarginCells; j++)
            {
                for (int i = EdgeMarginCells; i < cols - EdgeMarginCells; i++)
                {
                    float v = coarse[j * cols + i];
                    bool isMax = true;
                    float low = v;
                    for (int dj = -r; dj <= r && isMax; dj += 2)
                    {
                        int jj = j + dj;
                        if (jj < 0 || jj >= rows) continue;
                        for (int di = -r; di <= r; di += 2)
                        {
                            int ii = i + di;
                            if (ii < 0 || ii >= cols) continue;
                            float w = coarse[jj * cols + ii];
                            if (w > v) { isMax = false; break; }
                            if (w < low) low = w;
                        }
                    }
                    if (isMax && v - low >= MinRiseMeters) candidates.Add(new[] { i, j });
                }
            }

            candidates.Sort((a, b) => coarse[b[1] * cols + b[0]].CompareTo(coarse[a[1] * cols + a[0]]));

            var peaks = new List<TerrainPeak>();
            foreach (int[] c in candidates)
            {
                if (peaks.Count >= maxPeaks) break;

                // Refine on the full-resolution grid around the coarse maximum.
                int cx = c[0] * step, cy = c[1] * step;
                int bestX = cx, bestY = cy;
                float best = float.MinValue;
                for (int sy = Math.Max(0, cy - RefineRadiusSamples); sy <= Math.Min(field.Height - 1, cy + RefineRadiusSamples); sy++)
                {
                    for (int sx = Math.Max(0, cx - RefineRadiusSamples); sx <= Math.Min(field.Width - 1, cx + RefineRadiusSamples); sx++)
                    {
                        float e = field.Elevation[sy * field.Width + sx];
                        if (e > best) { best = e; bestX = sx; bestY = sy; }
                    }
                }

                double x, z;
                field.SampleToLocal(bestX, bestY, out x, out z);

                bool tooClose = false;
                foreach (TerrainPeak p in peaks)
                {
                    double dx = p.X - x, dz = p.Z - z;
                    if (dx * dx + dz * dz < MinSeparationMeters * MinSeparationMeters) { tooClose = true; break; }
                }
                if (tooClose) continue;

                peaks.Add(new TerrainPeak { X = x, Z = z, Elevation = best });
            }
            return peaks;
        }

        public static void AssignNames(List<TerrainPeak> peaks, List<NameCandidate> candidates)
        {
            foreach (TerrainPeak peak in peaks)
            {
                double bestDistSq = NameRadiusMeters * NameRadiusMeters;
                string bestName = null;
                foreach (NameCandidate c in candidates)
                {
                    if (c.Title == null) continue;
                    if (c.Title.IndexOf("vrch", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    double dx = c.X - peak.X, dz = c.Z - peak.Z;
                    double d = dx * dx + dz * dz;
                    if (d < bestDistSq) { bestDistSq = d; bestName = CleanTitle(c.Title); }
                }
                peak.Name = bestName;
            }
        }

        /// <summary>"Chopok, vrchol" -&gt; "Chopok". The marker titles are signpost-style
        /// ("Name, vrchol"), but the label already says it is a summit by being above one.</summary>
        private static string CleanTitle(string title)
        {
            foreach (string suffix in new[] { ", vrchol", " - vrchol", " vrchol", ", vrch", " - vrch" })
            {
                int i = title.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
                if (i > 0) return title.Substring(0, i).Trim();
            }
            return title.Trim();
        }
    }
}
