using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace MapRender.Perf
{
    /// <summary>
    /// Global, thread-safe perf counters - buckets accumulate over time and are periodically
    /// flushed as ONE compact table instead of one log line per event (tile render, rebuild,
    /// ...). "Where did the 25s at app start go" is a sum-over-time question; per-event logs
    /// make you do that arithmetic by hand across ~100 lines, and the two coarse phase timers
    /// LabelModule had before this (sortSw/drawSw) were even STARTED on the same line, so one
    /// silently included the other's time - exactly the kind of mistake this replaces.
    ///
    /// Hierarchical names using '/' as a separator (e.g. "Tile/Raster/Fill") - FlushReport
    /// sorts by total time when flushing, so the name IS the grouping key, not a separate
    /// dimension to slice by.
    ///
    /// Lives in MapRender.Shared (portable, no platform type) so TileRenderer/GlyphAtlas/etc.
    /// can record directly - the actual FLUSH TRIGGER (a timer deciding WHEN to print a
    /// report) is platform-specific and lives in MapyCzWpClientRT/Platform/PerfFlusher.cs.
    /// </summary>
    public static class PerfCounters
    {
        private struct Bucket
        {
            public long TotalTicks;
            public long MaxTicks;
            public int Count;
        }

        private static readonly Dictionary<string, Bucket> _buckets = new Dictionary<string, Bucket>();
        private static readonly Dictionary<string, long> _counters = new Dictionary<string, long>();
        private static readonly object _lock = new object();

        // What actually determines whether the app FEELS frozen is UI-thread occupancy, not
        // total work done - nothing measured this before. Every Time()/Record() call declares
        // which side of that line it ran on.
        private static long _uiThreadTicks;
        private static long _backgroundTicks;

        private static long _windowStartTicks = Stopwatch.GetTimestamp();
        private static long _lastActivityTicks = Stopwatch.GetTimestamp();

        public static void Record(string bucket, long elapsedTicks, bool onUiThread)
        {
            lock (_lock)
            {
                Bucket b;
                _buckets.TryGetValue(bucket, out b);
                b.TotalTicks += elapsedTicks;
                b.Count++;
                if (elapsedTicks > b.MaxTicks) b.MaxTicks = elapsedTicks;
                _buckets[bucket] = b;

                if (onUiThread) _uiThreadTicks += elapsedTicks;
                else _backgroundTicks += elapsedTicks;

                _lastActivityTicks = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>Plain named counter (not timed) - rebuild count, REUSED vs RESOLVED,
        /// atlas hit/miss, blit count, etc. Cheaper and more honest than inferring a count from
        /// a timed bucket's own Count when the two aren't actually the same event.</summary>
        public static void Increment(string name, long by = 1)
        {
            lock (_lock)
            {
                long v;
                _counters.TryGetValue(name, out v);
                _counters[name] = v + by;
                _lastActivityTicks = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>Scope helper - <c>using (PerfCounters.Time("Tile/Parse", onUiThread: false)) { ... }</c>.
        /// A struct, not a class, so this allocates nothing on the hot path (many of these run
        /// per tile, per rebuild).</summary>
        public struct Scope : IDisposable
        {
            private readonly string _bucket;
            private readonly bool _onUiThread;
            private readonly long _start;

            internal Scope(string bucket, bool onUiThread)
            {
                _bucket = bucket;
                _onUiThread = onUiThread;
                _start = Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                Record(_bucket, Stopwatch.GetTimestamp() - _start, _onUiThread);
            }
        }

        public static Scope Time(string bucket, bool onUiThread)
        {
            return new Scope(bucket, onUiThread);
        }

        /// <summary>True once either (a) nothing has been recorded for `idleMs` - the natural
        /// "a burst of activity just finished" signal, e.g. right after the initial view
        /// finishes loading, or (b) the current window has been open for `maxWindowMs`
        /// regardless of idleness, so a long continuous load (e.g. active panning) still
        /// yields periodic intermediate snapshots instead of one giant report at the end.
        /// False (and cheap) when there is nothing recorded yet.</summary>
        public static bool ShouldFlush(long idleMs, long maxWindowMs)
        {
            lock (_lock)
            {
                if (_buckets.Count == 0 && _counters.Count == 0) return false;
                double freq = Stopwatch.Frequency;
                long now = Stopwatch.GetTimestamp();
                double sinceActivityMs = (now - _lastActivityTicks) * 1000.0 / freq;
                double windowMs = (now - _windowStartTicks) * 1000.0 / freq;
                return sinceActivityMs >= idleMs || windowMs >= maxWindowMs;
            }
        }

        /// <summary>Builds and clears a report. Returns null if nothing was recorded since the
        /// last flush (callers should not print an empty table).</summary>
        public static string FlushReport()
        {
            lock (_lock)
            {
                if (_buckets.Count == 0 && _counters.Count == 0) return null;

                double freq = Stopwatch.Frequency;
                long now = Stopwatch.GetTimestamp();
                double windowMs = (now - _windowStartTicks) * 1000.0 / freq;
                double uiMs = _uiThreadTicks * 1000.0 / freq;
                double bgMs = _backgroundTicks * 1000.0 / freq;

                var sb = new StringBuilder();
                sb.Append("===== PERF window=").Append(windowMs.ToString("F0")).Append("ms")
                  .Append("  UI-thread busy=").Append(uiMs.ToString("F0")).Append("ms(")
                  .Append((uiMs / Math.Max(1.0, windowMs) * 100).ToString("F0")).Append("%)")
                  .Append("  background busy=").Append(bgMs.ToString("F0")).Append("ms =====");

                var rows = new List<KeyValuePair<string, Bucket>>(_buckets);
                rows.Sort((a, b) => b.Value.TotalTicks.CompareTo(a.Value.TotalTicks));
                foreach (var kv in rows)
                {
                    double totalMs = kv.Value.TotalTicks * 1000.0 / freq;
                    double maxMs = kv.Value.MaxTicks * 1000.0 / freq;
                    double avgMs = totalMs / Math.Max(1, kv.Value.Count);
                    sb.Append("\n  ").Append(kv.Key.PadRight(26))
                      .Append(" total=").Append(totalMs.ToString("F0")).Append("ms")
                      .Append("  n=").Append(kv.Value.Count)
                      .Append("  avg=").Append(avgMs.ToString("F1")).Append("ms")
                      .Append("  max=").Append(maxMs.ToString("F0")).Append("ms");
                }

                if (_counters.Count > 0)
                {
                    var cKeys = new List<string>(_counters.Keys);
                    cKeys.Sort(StringComparer.Ordinal);
                    sb.Append("\n  counters: ");
                    for (int i = 0; i < cKeys.Count; i++)
                    {
                        if (i > 0) sb.Append("  ");
                        sb.Append(cKeys[i]).Append('=').Append(_counters[cKeys[i]]);
                    }
                }

                _buckets.Clear();
                _counters.Clear();
                _uiThreadTicks = 0;
                _backgroundTicks = 0;
                _windowStartTicks = now;
                _lastActivityTicks = now;

                return sb.ToString();
            }
        }
    }
}
