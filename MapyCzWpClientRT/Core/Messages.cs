using System;
using System.Collections.Generic;
using MapRender.Label;
using MapRender.Search;
using MapRender.Route;

namespace MapyCzWpClientRT.Core
{
    /// <summary>Plain data classes for IModuleBus - see PHONE-APP-PLAN.md "Module-to-module
    /// communication". Grows alongside real modules that need to talk to each other; not
    /// pre-built ahead of a consumer.</summary>

    /// <summary>One currently-active tile's labels, in the same screen-pixel space its render
    /// is displayed at.</summary>
    public sealed class TileLabelInfo
    {
        public double Left;
        public double Top;
        public IReadOnlyList<LabelCandidate> Labels;
    }

    /// <summary>Published by RendererModule every time the active tile set OR any active
    /// tile's screen position changes - i.e. every OnViewChanged, plus whenever a real render
    /// lands for a tile that's still on screen. LabelModule (or any future overlay that needs
    /// to know "what's on screen and where") replaces its whole local snapshot with this
    /// rather than tracking incremental add/remove - simpler, and RendererModule already has
    /// to recompute this every frame for its own tile positioning anyway.</summary>
    public sealed class ActiveTileLabels
    {
        public IReadOnlyDictionary<string, TileLabelInfo> Tiles;

        /// <summary>True while RendererModule still has tile renders queued or running for the
        /// CURRENT view (its _pending/_renderQueue aren't both empty) - see
        /// PHONE-LABEL-PERF-PLAN.md fix #1's "Update" section. LabelModule uses this to defer
        /// the expensive full re-collect+re-arbitrate pass until the tile set has actually
        /// settled, instead of repeating it (with an ever-growing candidate set) on every one
        /// of the many ActiveTileLabels publishes a single bulk tile load produces - each
        /// publish still carries the CURRENT tiles/positions (so panning/fallback tiles keep
        /// displaying correctly throughout), only the expensive label rebuild is deferred.</summary>
        public bool TilesInFlight;

        /// <summary>True from a zoom change until every tile it queued has finished rendering -
        /// unlike TilesInFlight, does NOT cover ordinary overscan tiles streaming in during a
        /// plain pan. SpinnerModule uses this (not TilesInFlight) so the loading spinner only
        /// shows for "a different zoom level's content is loading" - see
        /// RendererModule._zoomLoadInFlight's doc comment.</summary>
        public bool ZoomTilesLoading;
    }

    /// <summary>Published by CompassModule on tap - see br4-research/PHONE-ROTATION-PLAN.md
    /// Design §6. IModuleContext.View is deliberately read-only (a module never mutates view
    /// state directly - Bus messages or shared services only, per PHONE-APP-PLAN.md's "modules
    /// never reference other modules"), so this is the seam a module uses to ASK for a view
    /// change instead: MapView (which actually owns the mutable MapViewTransform) subscribes to
    /// its own message the same way any module would.</summary>
    public sealed class ResetRotationRequested
    {
    }

    /// <summary>Published by CompassModule when its icon is tapped. Same ask-don't-do seam as
    /// ResetRotationRequested above, but the decision of WHAT the next mode is belongs to MapView:
    /// it owns the transform, tracks whether the user has manually rotated since, and knows
    /// whether a route is active at all (auto-follow-path is meaningless without one).
    ///
    /// Replaces the old "tap = snap to north": tap now advances
    /// NorthUp -> FollowPath -> NorthUp while navigating (plain snap-to-north with no route), and
    /// from Manual it returns to whichever of the two was last active - per the user's own call
    /// (2026-09-12): "if user manually rotates the map, it should stay in that rotation, until he
    /// taps the compass button, then it should go back to auto rotation/fixed to north".</summary>
    public sealed class CycleRotationModeRequested
    {
    }

    /// <summary>Published by MapView (see MapView.xaml.cs's TryNavigate) right before it defers
    /// a navigation until tile rendering finishes - drops every QUEUED-but-not-yet-started
    /// tile render (RendererModule._visibleQueue/_overscanQueue) without touching the couple
    /// already active on the thread pool. Without this, "wait for tiles to finish" meant
    /// waiting for the WHOLE viewport+overscan queue to drain one by one (15s on a real
    /// device) instead of just the already-in-flight renders (MaxConcurrentRenders=2, ~1-2s) -
    /// see RendererModule.CancelQueuedRenders's doc comment for why only the ACTIVE ones still
    /// need to be waited out (the real native-thread-safety reason, not just impatience).</summary>
    public sealed class CancelPendingRendersRequested
    {
    }

    /// <summary>Published by LabelModule whenever a background label rebuild starts/finishes
    /// (see SetResolveInFlight) - lets SpinnerModule show a loading indicator without needing a
    /// direct reference to LabelModule (modules only ever talk via the Bus).</summary>
    public sealed class LabelRebuildStateChanged
    {
        public bool InFlight;
    }

    /// <summary>Published by HillshadeModule whenever its combined background GPU work state
    /// changes (a per-tile bake via PumpRenderQueue/_activeRenderCount, OR a rotation reshade
    /// batch via _reshadeInFlight - either one is real SharpDX/Direct2D work on a background
    /// thread). Added alongside LabelRebuildStateChanged/ActiveTileLabels.TilesInFlight - see
    /// MapView.xaml.cs's _tilesInFlight/_labelsInFlight/_hillshadeInFlight fields' own doc
    /// comment for why a THIRD such flag was needed (navigating away while ANY of the three is
    /// in flight crashes the process with a native access violation, not a catchable managed
    /// exception - hillshade's own background GPU work was the one nothing subscribed to yet,
    /// which went from "rarely long enough to matter" to a real, hit-in-practice race once
    /// elevation tiles started coming from a live network fetch instead of always being
    /// instantly available from a bundled asset (RTTileStore.GetElevationTileBytes).</summary>
    public sealed class HillshadeReshadeStateChanged
    {
        public bool InFlight;
    }

    /// <summary>Published by GpsMarkerModule whenever the device-location state changes (a new
    /// fix, or the fix going away). GpsButtonModule subscribes to keep the latest position for
    /// its "center on me" tap - modules never reference each other directly, so the Bus is how
    /// the button learns where "me" currently is. HasFix false means every other field is
    /// meaningless (never yet fixed, or location turned off/denied).</summary>
    public sealed class GpsFixChanged
    {
        public bool HasFix;
        public double Latitude;
        public double Longitude;

        /// <summary>Horizontal accuracy in metres, straight from Geocoordinate.Accuracy. 0 (or
        /// negative) means "unknown" - GpsMarkerModule draws no accuracy circle for those.</summary>
        public double AccuracyMeters;

        /// <summary>When the GPS actually MEASURED this fix (Geocoordinate.Timestamp), which is
        /// not when the app received it. GpsMarkerModule polls at PollIntervalMs but the receiver
        /// only produces a fix about once a second (confirmed on-device 2026-09-14), so timing a
        /// fix by its arrival was wrong by up to a whole poll interval - and velocity derived by
        /// differencing positions divides by exactly that interval. GpsSmoothingModule uses this
        /// for spacing, not its own clock.</summary>
        public DateTimeOffset Timestamp;

        /// <summary>Ground speed in m/s from Geocoordinate.Speed, or NEGATIVE when the chip did
        /// not report one. 0 is a real value ("stationary") and is not the same as unavailable.
        ///
        /// This matters far more than it looks. Deriving velocity by differencing two fixes
        /// divides their position noise by dt, so at the ~18m accuracy seen in a moving vehicle
        /// and a 1s interval the derived velocity carries roughly 12 m/s of noise - about 100%
        /// error for a bus. Speed/Heading come from Doppler, an independent measurement that
        /// stays good to ~0.1 m/s even when position accuracy is poor.</summary>
        public double SpeedMps;

        /// <summary>Course over ground in degrees (0 = north, clockwise) from
        /// Geocoordinate.Heading, or NEGATIVE when unavailable - which it usually is while
        /// stationary, where a direction of travel does not exist to report.</summary>
        public double HeadingDegrees;
    }

    /// <summary>Published by GpsSmoothingModule many times per second - the position to actually
    /// DRAW, as opposed to GpsFixChanged's raw once-per-poll truth. See
    /// br4-research/PHONE-GPS-SMOOTHING-PLAN.md.
    ///
    /// Deliberately a SEPARATE message rather than a faster GpsFixChanged. GpsFixChanged has
    /// subscribers that must not run at this rate and would be actively harmed by it - RouteModule
    /// recomputes progress over the whole route geometry on each one, SearchPanel re-renders
    /// distance labels - and, more importantly, turn prompts and off-route detection must keep
    /// working off measured positions rather than predicted ones. Only two things subscribe here:
    /// GpsMarkerModule (the dot) and MapView (the follow-the-GPS viewport).
    ///
    /// HasBearing is false while stationary: the direction is taken from the fix velocity, and
    /// standing still yields only noise, which is not a direction.</summary>
    public sealed class GpsSmoothedPositionChanged
    {
        public double Latitude;
        public double Longitude;
        public double BearingDegrees;
        public bool HasBearing;
    }

    /// <summary>Published by GpsButtonModule when its button is tapped with a known fix in hand.
    /// Exactly the same shape of indirection as ResetRotationRequested (see its doc comment):
    /// MapView owns the only mutable MapViewTransform, so a module ASKS for a view change rather
    /// than performing one - here by handing over the coordinates it got from GpsFixChanged.</summary>
    public sealed class CenterOnGpsRequested
    {
        public double Latitude;
        public double Longitude;
    }

    /// <summary>Published by PoiModule.TryHandleTap (a single hit) or its chooser popup (a
    /// choice among several hits) - PHONE-POI-PLAN's follow-on "open a place page" work. Only
    /// portable, platform-free fields here (an id and a title, both already on PoiPlacement) -
    /// per PHONE-APP-PLAN.md's "a module never touches a platform type directly", PoiModule has
    /// no business knowing about Frame/Page navigation types. MapView (which already owns the
    /// one real Frame reference via TryNavigate) subscribes to this and turns it into an actual
    /// navigation to Pages.PlacePage.</summary>
    public sealed class OpenPlaceRequested
    {
        public long PoiId;
        public string Title;

        /// <summary>PoiPlacement.Source ("base"/"firm"/...) - see that field's own doc comment.
        /// PlacePage needs this to build its own detail/photos/reviews requests.</summary>
        public string Source;

        /// <summary>The tapped POI's own coordinates (PoiPlacement.Lat/Lon, the real position -
        /// not spiral-nudged) - known immediately from the lookupbox marker, unlike everything
        /// else PlacePage shows, so its "Trasa" (route) button doesn't need to wait on the
        /// detail fetch to become usable.</summary>
        public double Lat;
        public double Lon;
    }

    /// <summary>Published by Controls/SearchPanel whenever the result set behind the drawer
    /// changes (a new full search, or the single-item list a place suggestion shortcuts
    /// straight to a card with) - SearchPinsModule subscribes to know what to draw. NOT
    /// published on every selection change (see SearchSelectionChanged below) - the list itself
    /// is comparatively rare to change, the selection changes on every tap.</summary>
    public sealed class SearchResultsChanged
    {
        public List<SearchResultItem> Results;
    }

    /// <summary>Bidirectional - published by SearchPanel when a drawer row or the card's own
    /// back button changes which result is selected (Index -1 = none, showing every pin),
    /// and by SearchPinsModule when a pin is tapped directly on the map (so the panel can show
    /// that result's card, same as tapping its drawer row would). Each side applies an incoming
    /// selection it didn't just publish itself and does NOT re-publish while doing so - see
    /// either subscriber's own doc comment for the loop-guard this relies on.</summary>
    public sealed class SearchSelectionChanged
    {
        public int Index;
    }

    /// <summary>Published by SearchPanel.Clear() (the TopBar's "x", or backing all the way out
    /// of the drawer) - SearchPinsModule removes every pin. Simpler than inferring "cleared"
    /// from an empty SearchResultsChanged, which would conflate "no results found" (still a
    /// valid state - the drawer shows "Nic nenalezeno") with "search abandoned entirely".</summary>
    public sealed class SearchCleared
    {
    }

    /// <summary>Published by Controls/SearchPanel whenever the bottom-docked drawer/card's own
    /// occupied height changes (opened, closed, or the drawer's tall/short toggle) - 0 means
    /// nothing is covering the bottom of the screen. Chrome elements that self-position from the
    /// bottom (GpsButtonModule's "center on me" button) subscribe so they can shift up rather
    /// than sit hidden underneath it.</summary>
    public sealed class BottomPanelHeightChanged
    {
        public double Height;
    }

    /// <summary>Published by whatever UI asks for a route (the plan/picker page, once it exists) -
    /// RouteModule subscribes and does the actual FRPC round trip. PHONE-ROUTE-BACKEND-PLAN.md
    /// step 6. Waypoints/Criterion/Options are exactly RoutePlanProtocol's own request shape - no
    /// translation layer, since the plan page already has to build these to show a criterion
    /// picker anyway.</summary>
    public sealed class PlanRouteRequested
    {
        public List<RouteRequestWaypoint> Waypoints;
        public int Criterion;
        public RouteRequestOptions Options;
    }

    /// <summary>Published by RouteModule once a plan comes back successfully (status "OK", at
    /// least one alternative). AlternativeIndex is which of Plan.Alternatives is the one currently
    /// selected/drawn - RouteModule owns this selection; a later UI can change it by re-publishing
    /// PlanRouteRequested is NOT how you switch alternatives (that would re-fetch) - see
    /// SelectRouteAlternativeRequested instead.</summary>
    public sealed class RoutePlanChanged
    {
        public RoutePlan Plan;
        public int AlternativeIndex;

        /// <summary>The mode criterion the plan was requested with (132/121/111/144/200) - a
        /// non-PT RouteAlternative carries no mode marker of its own (car/bike/walk/boat all
        /// share the same Legs shape), so RouteModule threads this through from whoever asked
        /// for the plan. Used for line colour (walking vs. car vs. ...) - see RouteModule's own
        /// BrushForCriterion.</summary>
        public int Criterion;
    }

    /// <summary>Published by RouteModule when a requested plan fails (network, parse, or a
    /// non-OK status) - Reason is for logging/diagnostics, not meant to be shown to the user
    /// verbatim (mirrors every other client's [Route]-tagged Debug.WriteLine).</summary>
    public sealed class RoutePlanFailed
    {
        public string Reason;
    }

    /// <summary>Published by a route results UI to switch which already-fetched alternative is
    /// selected/drawn, without re-fetching - RouteModule re-publishes RoutePlanChanged with the
    /// new AlternativeIndex. A no-op (not republished) if the index is out of range or nothing is
    /// currently planned.</summary>
    public sealed class SelectRouteAlternativeRequested
    {
        public int AlternativeIndex;
    }

    /// <summary>Published by RouteModule (or whatever "end navigation" UI exists) to drop the
    /// current plan and clear the drawn line - the counterpart to PlanRouteRequested, same shape
    /// of "ask, don't mutate directly" as every other Requested message here.</summary>
    public sealed class RoutePlanCleared
    {
    }

    /// <summary>Published by MapPage.OnNavigatedTo (see Platform.PendingRoutePlan's own doc
    /// comment for why a static holder, not a navigation parameter, carries the plan across the
    /// PlacePage/RoutePlanPage detour) when a plan was already fetched by RoutePlanPage and the
    /// user tapped "Jet touto trasou" - RouteModule subscribes and adopts it directly (no new
    /// FRPC call, unlike PlanRouteRequested), then publishes its own RoutePlanChanged exactly as
    /// if it had just fetched the plan itself.</summary>
    /// <summary>Published by RouteModule on every GpsFixChanged while a plan is active -
    /// PHONE-ROUTE-UI-PLAN.md step 6, MapRender.Route.RouteProgress's own result carried onto
    /// the bus. NavigationPanel subscribes and swaps its static totals for these live numbers.
    /// Not published while no plan is active (RouteModule simply doesn't compute it) - a
    /// subscriber that never receives this for the current session should keep showing whatever
    /// static totals RoutePlanChanged already gave it.</summary>
    public sealed class RouteProgressChanged
    {
        public double DistanceRemainingMeters;
        public double TimeRemainingSeconds;
        public bool OffRoute;

        /// <summary>MHD only - the itinerary item (ride or walk) nearest the live fix right now,
        /// and the next non-Transfer item after it (for the "pak ..." preview row) - both null
        /// for a non-PT route. A Transfer item is never returned as CurrentTransitItem either,
        /// since it carries no geometry to ever be "nearest" to - standing at a transfer point
        /// resolves to whichever neighbouring ride/walk segment's endpoint is physically closer,
        /// a known simplification (see RouteModule.ResolveTransitItems's own doc comment).</summary>
        public RouteTransitLeg CurrentTransitItem;
        public RouteTransitLeg NextTransitItem;

        /// <summary>Compass bearing of the route ahead of the fix (0 = north), or NaN when there
        /// is none - already at the destination, or no route. MapView uses it to rotate the map so
        /// the path ahead points up while auto-rotate is on. Check for NaN: 0 is a legitimate
        /// bearing (due north), so it cannot double as "no value".</summary>
        public double BearingAheadDegrees;
    }

    public sealed class RoutePlanAdopted
    {
        public RoutePlan Plan;
        public int AlternativeIndex;

        /// <summary>See RoutePlanChanged.Criterion's own doc comment - same reason, threaded one
        /// hop further back (RoutePlanPage knew it at search time; Platform.PendingRoutePlan
        /// carries it across the page-navigation gap the same way it carries the plan itself).</summary>
        public int Criterion;
    }
}
