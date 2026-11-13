using System.Collections.Generic;
using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>
    /// Phase 6d, Stage B5 (RENDERER-PLAN.md's "Phase 6d/7 implementation plan") - fixes "a
    /// road name repeats once per tile it crosses" by merging a road's per-tile fragments
    /// into one continuous polyline BEFORE the repeat-anchor algorithm (6d.1) runs on it, so
    /// the repeat count is computed once for the whole road, not once per short tile-clipped
    /// piece.
    ///
    /// A real, deliberate simplification of the actual wasm renderer's approach (not a fake
    /// stand-in for it) - the real engine's MapControl::LinkedLines maintains a persistent,
    /// incrementally-updated cross-session registry (RegisterLinePart/ReleaseLinePart) keyed
    /// by an exact FNV-1a-64 hash of each fragment's endpoint + attribute values, because a
    /// real continuously-running map engine has a much larger tile universe than what's ever
    /// simultaneously in memory. This project's viewer already rebuilds its ENTIRE active-tile
    /// label set from scratch on every debounced RefreshLabelsCore pass (see MainWindow's own
    /// architecture notes) - there is no persistent per-tile label cache to incrementally
    /// update in the first place, so redoing assembly fresh every rebuild, from the currently-
    /// active tile set, is consistent with how everything else here already works and far
    /// simpler than porting the real incremental registry.
    ///
    /// Matching is by spatial endpoint PROXIMITY (a small pixel epsilon), not an exact hash -
    /// verified empirically first (not assumed) via Br4Decoder.exe linestitchtest against two
    /// real adjacent data tiles: a shared road's endpoint converts to IDENTICAL world Mercator
    /// coordinates (0.000000m distance at double precision) on both sides of the tile
    /// boundary. The pixel-space coordinates LabelCandidate.Polyline actually carries have
    /// been through several float Matrix/transform hops since that double-precision world
    /// point, so a small epsilon (not bit-exact float equality) is used here rather than
    /// trusting float determinism through that whole pipeline - a deliberate, documented
    /// looser match than the real engine's exact hash, not an oversight.
    ///
    /// Grouped by (DrawOrderIndex, Text) - same symbolizer position AND same resolved label
    /// text - before merging, so two DIFFERENT real roads that happen to share a name (or an
    /// intentional gap in the same named road) never merge just because they're both named
    /// e.g. "Hlavní": only fragments whose endpoints are ALSO spatially close ever join a
    /// chain, which two unrelated same-named segments won't be.
    ///
    /// The assembled chain keeps its PART BOUNDARIES (see LabelCandidate.PartVertexStarts) -
    /// it is not just a flattened point soup. That mirrors the real engine's CMultipartLine,
    /// and it matters: repeat anchors are generated per part from that part's own (tile-decode-
    /// time fixed, therefore pan-stable) length, while the text itself is laid out along the
    /// WHOLE chain and may freely cross part boundaries. Merging is therefore useful for BOTH
    /// modes - a long name no longer has to fit inside one tile's clipped fragment to render
    /// at all, which is what made trail/cycle-route names disappear when this was briefly
    /// changed to draw repeating labels straight from raw unmerged fragments.
    ///
    /// Real, reported jitter bug (2026-08-28): a chain's assembled POINT ORDER used to depend
    /// on which fragment the greedy walk started from (whichever tile's fragment happened to
    /// be first in _activeTiles' enumeration that rebuild) - not stable across pans, since
    /// tiles load/evict as the view moves. DrawCurvedLabel measures every repeat-anchor's arc
    /// length from chain[0], so a chain that came out reversed on one rebuild vs. the next
    /// shifted every instance's position on screen even when the underlying road hadn't
    /// changed at all. Fixed below by canonicalizing chain direction (smaller-endpoint-first,
    /// lexicographic X then Y) after assembly, independent of which fragment seeded the walk.
    /// </summary>
    public static class LineAssembler
    {
        /// <summary>Endpoint-match tolerance, in the global display-tile pixel space
        /// LabelCandidate.Polyline uses. The underlying world coordinates match exactly (see
        /// the class doc comment), so this only needs to absorb float rounding through the
        /// transform pipeline, not real positional slop - kept small on purpose.</summary>
        private const float EndpointEpsilon = 0.5f;

        /// <summary>Takes every Line-kind LabelCandidate from the currently active tile set
        /// and returns one candidate per assembled chain (a chain of length 1 - i.e. a road
        /// that doesn't cross a tile boundary at all in the current view - passes through
        /// unchanged, just copied into a fresh candidate). Point-kind candidates are not this
        /// method's concern at all - callers should filter to Line kind before calling.</summary>
        public static List<LabelCandidate> Assemble(List<LabelCandidate> lineLabels)
        {
            var groups = new Dictionary<string, List<LabelCandidate>>();
            foreach (var l in lineLabels)
            {
                string key = l.DrawOrderIndex.ToString() + "|" + l.Text;
                List<LabelCandidate> g;
                if (!groups.TryGetValue(key, out g))
                {
                    g = new List<LabelCandidate>();
                    groups[key] = g;
                }
                g.Add(l);
            }

            var result = new List<LabelCandidate>();
            foreach (var g in groups.Values)
                result.AddRange(AssembleGroup(g));
            return result;
        }

        private static List<LabelCandidate> AssembleGroup(List<LabelCandidate> group)
        {
            var fragments = new List<List<Vec2>>(group.Count);
            foreach (var l in group) fragments.Add(l.Polyline);

            var used = new bool[fragments.Count];
            // Each chain is kept as an ORDERED LIST OF PARTS (not a pre-flattened point list)
            // right up until the end - the real engine's CMultipartLine keeps its parts
            // individually addressable too, and this project now needs the same thing:
            // repeat anchors are generated per part, from that part's own length, which is
            // what makes them stable while panning (see LabelCandidate.PartVertexStarts).
            var chains = new List<List<List<Vec2>>>();

            for (int seed = 0; seed < fragments.Count; seed++)
            {
                if (used[seed] || fragments[seed] == null || fragments[seed].Count < 2) { used[seed] = true; continue; }
                used[seed] = true;
                var parts = new List<List<Vec2>> { fragments[seed] };

                // Greedy chain walk (the real engine's CLineCollection::MergeLines idea,
                // simplified to a per-rebuild pass - see the class doc comment): repeatedly
                // sweep every still-unused fragment and attach anything whose EITHER endpoint
                // touches the chain's current head or tail, reversing it first if it attaches
                // "backwards" - until a full sweep finds nothing left to attach.
                bool merged;
                do
                {
                    merged = false;
                    for (int i = 0; i < fragments.Count; i++)
                    {
                        if (used[i]) continue;
                        var frag = fragments[i];
                        if (frag == null || frag.Count < 2) { used[i] = true; continue; }

                        Vec2 fStart = frag[0], fEnd = frag[frag.Count - 1];
                        List<Vec2> firstPart = parts[0], lastPart = parts[parts.Count - 1];
                        Vec2 cStart = firstPart[0], cEnd = lastPart[lastPart.Count - 1];

                        if (Close(cEnd, fStart)) { parts.Add(frag); used[i] = true; merged = true; }
                        else if (Close(cEnd, fEnd)) { parts.Add(Reversed(frag)); used[i] = true; merged = true; }
                        else if (Close(cStart, fEnd)) { parts.Insert(0, frag); used[i] = true; merged = true; }
                        else if (Close(cStart, fStart)) { parts.Insert(0, Reversed(frag)); used[i] = true; merged = true; }
                    }
                } while (merged);

                // Canonicalize direction/arc-origin: which fragment happened to be the greedy
                // walk's "seed" - and therefore which end became the chain's start - depends on
                // _activeTiles' enumeration order, which is NOT stable across rebuilds as tiles
                // load/evict while panning. Two rebuilds of the exact same fragment set could
                // otherwise produce the same POINTS in opposite order, flipping reading
                // direction and every arc-length coordinate measured from the chain start. Pin
                // it deterministically by comparing the two overall endpoints lexicographically
                // (X, then Y) - independent of assembly order, so the same physical line always
                // comes out the same way regardless of which tile loaded or merged first.
                List<Vec2> headPart = parts[0], tailPart = parts[parts.Count - 1];
                Vec2 chainStart = headPart[0], chainEnd = tailPart[tailPart.Count - 1];
                if (chainEnd.X < chainStart.X || (chainEnd.X == chainStart.X && chainEnd.Y < chainStart.Y))
                {
                    parts.Reverse();
                    for (int i = 0; i < parts.Count; i++) parts[i] = Reversed(parts[i]);
                }

                chains.Add(parts);
            }

            var result = new List<LabelCandidate>(chains.Count);
            LabelCandidate template = group[0];
            foreach (var parts in chains)
            {
                // Flatten to one polyline, recording where each part starts. Consecutive parts
                // SHARE their joining vertex (the second part contributes everything but its
                // first point), so part k's first vertex is the last vertex already emitted -
                // hence `poly.Count - 1` rather than `poly.Count` for k > 0.
                var poly = new List<Vec2>();
                var starts = new int[parts.Count];
                for (int k = 0; k < parts.Count; k++)
                {
                    List<Vec2> part = parts[k];
                    if (poly.Count == 0) { starts[k] = 0; poly.AddRange(part); }
                    else { starts[k] = poly.Count - 1; poly.AddRange(part.GetRange(1, part.Count - 1)); }
                }

                result.Add(new LabelCandidate
                {
                    Kind = LabelGeometryKind.Line,
                    Text = template.Text,
                    FaceName = template.FaceName,
                    Size = template.Size,
                    Fill = template.Fill,
                    HaloFill = template.HaloFill,
                    HaloRadius = template.HaloRadius,
                    Polyline = poly,
                    PartVertexStarts = starts,
                    MaxCharAngleDeltaDegrees = template.MaxCharAngleDeltaDegrees,
                    Spacing = template.Spacing,
                    RepeatDistance = template.RepeatDistance,
                    PerpendicularOffset = template.PerpendicularOffset,
                    Margin = template.Margin,
                    DrawOrderIndex = template.DrawOrderIndex,
                });
            }
            return result;
        }

        private static List<Vec2> Reversed(List<Vec2> pts)
        {
            var copy = new List<Vec2>(pts);
            copy.Reverse();
            return copy;
        }

        private static bool Close(Vec2 a, Vec2 b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y;
            return dx * dx + dy * dy <= EndpointEpsilon * EndpointEpsilon;
        }
    }
}
