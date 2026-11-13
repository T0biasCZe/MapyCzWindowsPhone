using System;
using Windows.UI.Xaml;
using MapRender.Perf;
using MapyCzWpClientRT.Core;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// The platform-specific "when to print a report" half of MapRender.Perf.PerfCounters -
    /// that class stays portable (no platform type, so TileRenderer/GlyphAtlas can record
    /// directly from MapRender.Shared), but deciding WHEN to flush needs a timer, which is a
    /// platform concern.
    ///
    /// Polls PerfCounters.ShouldFlush on a DispatcherTimer rather than owning its own idle/
    /// window bookkeeping - PerfCounters already tracks last-activity/window-start under its
    /// own lock (recorded from whichever thread actually calls Record/Increment), and
    /// duplicating that here would just be two clocks that could disagree.
    /// </summary>
    public sealed class PerfFlusher
    {
        private const string ModuleId = "Perf";

        /// <summary>How often to check whether it's time to flush - not how often a report
        /// actually prints (that's gated by ShouldFlush's idle/window logic below).</summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

        /// <summary>Flush once nothing has been recorded for this long - the natural "a burst
        /// of activity just finished" signal, e.g. right after the initial view finishes
        /// loading, or after a pan gesture ends.</summary>
        private const long IdleMs = 1500;

        /// <summary>...or after this long regardless of idleness, so a long continuous burst
        /// (e.g. sustained panning while tiles keep streaming in) still yields periodic
        /// intermediate snapshots instead of one giant report only at the very end.</summary>
        private const long MaxWindowMs = 5000;

        private readonly DispatcherTimer _timer;
        private readonly ILog _log;

        public PerfFlusher(ILog log)
        {
            _log = log;
            _timer = new DispatcherTimer { Interval = PollInterval };
            _timer.Tick += (s, e) => Poll();
            _timer.Start();
        }

        private void Poll()
        {
            if (!PerfCounters.ShouldFlush(IdleMs, MaxWindowMs)) return;

            // DISABLED again (2026-09-11) - it spams the debug output, and the question it was
            // re-enabled for is answered. It was briefly on to investigate "why is a
            // disk-cache-hit tile still ~1.5s?", and this report's Tile/Store vs Tile/Parse vs
            // Tile/Raster/* split is what identified the cause (TileRenderer.Render being run in
            // full on a cache hit purely to re-derive labels) and then verified the fix:
            // l1020perflog17/18 show 1588ms/tile -> 12.4ms/tile once labels were cached too.
            //
            // Uncomment the two lines below to turn the periodic report back on - that is the
            // whole switch, everything else here keeps running (ShouldFlush still ticks, so
            // nothing about the window/idle bookkeeping changes when it's off).
            //
            // NOTE if you do: the next open question the report already points at is Hillshade -
            // with tile rendering out of the way it is now by far the largest background cost
            // (Hillshade/Bake total=16972ms n=8 avg=2122ms max=15392ms in l1020perflog18), with
            // Labels/Arbitrate (1323ms) second.
            //// string report = PerfCounters.FlushReport();
            //// if (report != null) _log.Info(ModuleId, report);
        }
    }
}
