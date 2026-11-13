using System;
using System.Collections.Generic;
using MapRender.Route;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Route
{
    /// <summary>
    /// PHONE-ROUTE-BACKEND-PLAN.md step 5 - thin platform wrapper over RoutePlanProtocol, mirroring
    /// SearchPhotoClient's own split exactly: build request bytes (portable), POST via
    /// MapyHttpClient (the one place this app's FRPC calls actually go over the wire), parse the
    /// response (portable). No new logic lives here.
    ///
    /// Graceful-miss contract, same as SearchPhotoClient/SuggestClient/every other client in this
    /// app: returns null on any failure (network, malformed response, non-OK status), logs the
    /// reason under "[Route]", never throws across this boundary. Blocks on its HTTP like every
    /// other client here - MUST be called from IBackgroundRunner.Run, never the UI thread.
    /// </summary>
    public static class RoutePlannerClient
    {
        /// <summary>The only success code any capture has ever returned - see RoutePlan.Status.</summary>
        private const int HttpOkStatus = 200;

        public static RoutePlan Plan(IList<RouteRequestWaypoint> waypoints, int criterion, RouteRequestOptions options)
        {
            byte[] req;
            try
            {
                req = RoutePlanProtocol.BuildRouteRequest(waypoints, criterion, options);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[Route] BuildRouteRequest failed for criterion " + criterion + " - " + ex);
                return null;
            }

            byte[] resp = MapyHttpClient.PostFrpc(RoutePlanProtocol.DefaultEndpoint, req);
            if (resp == null)
            {
                // MapyHttpClient.PostFrpc already logged the actual reason under its own
                // "[MapyHttp]" tag (HTTP status / exception) - this just ties that back to routing.
                System.Diagnostics.Debug.WriteLine("[Route] PostFrpc returned null for criterion " + criterion + " - see [MapyHttp] above");
                return null;
            }

            RoutePlan plan;
            try
            {
                plan = RoutePlanProtocol.ParseRouteResponse(resp);
            }
            catch (Exception ex)
            {
                // Malformed/unexpected response shape - degrade to "no plan this time", same as a
                // network failure, rather than crash the caller.
                System.Diagnostics.Debug.WriteLine("[Route] ParseRouteResponse failed for criterion " + criterion + " - " + ex);
                return null;
            }

            // 200, not "OK" - the response's status is an Int64 code and statusMessage is the
            // string. Getting this backwards made every successful plan look like a failure.
            if (plan.Status != HttpOkStatus)
            {
                // Still a successful parse (RoutePlanProtocol never throws on a non-OK status) -
                // just tell the caller nothing usable came back, same shape as every other miss.
                System.Diagnostics.Debug.WriteLine("[Route] status=" + plan.Status + " (" + plan.StatusMessage + ") for criterion " + criterion);
                return null;
            }

            System.Diagnostics.Debug.WriteLine("[Route] criterion " + criterion + " -> " + plan.Alternatives.Count + " alternative(s)");
            return plan;
        }
    }
}
