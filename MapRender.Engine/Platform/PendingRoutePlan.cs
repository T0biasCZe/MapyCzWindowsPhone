using MapRender.Route;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>Carries an already-fetched RoutePlan from RoutePlanPage back to MapPage's
    /// RouteModule across the PlacePage/RoutePlanPage detour. NOT a Frame.Navigate parameter,
    /// because MapPage is NavigationCacheMode="Required" (App.xaml.cs's rootFrame.CacheSize=1) -
    /// returning to it is a plain Frame.GoBack() to the cached instance, which does not carry a
    /// navigation parameter the way a fresh Navigate would. A plain static instead, mirroring
    /// LastKnownGps's own reasoning: RoutePlanPage sets this and pops the back stack; MapPage's
    /// OnNavigatedTo (which fires on every return, cached instance or not) reads and clears it,
    /// publishing RoutePlanAdopted on its own ModuleBus for RouteModule to pick up.</summary>
    public static class PendingRoutePlan
    {
        public static RoutePlan Plan;
        public static int AlternativeIndex;
        public static int Criterion;

        public static bool HasPlan { get { return Plan != null; } }

        public static void Set(RoutePlan plan, int alternativeIndex, int criterion)
        {
            Plan = plan;
            AlternativeIndex = alternativeIndex;
            Criterion = criterion;
        }

        public static void Clear()
        {
            Plan = null;
            AlternativeIndex = 0;
            Criterion = 0;
        }
    }
}
