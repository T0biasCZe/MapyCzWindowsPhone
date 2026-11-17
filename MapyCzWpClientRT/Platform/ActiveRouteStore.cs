using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using MapRender.Route;
using Windows.Storage;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// The route being navigated, kept on disk so that an app that was closed or crashed in the middle of one can offer to carry on. What is stored
    /// is the planner's own response (RoutePlan.RawResponse), which parses back into exactly the same plan, with the chosen alternative and the
    /// planning criterion beside it. Saved when the route is adopted, deleted when navigation ends (RoutePlanCleared); a route older than
    /// <see cref="MaxAge"/> is not offered. A failure to read or write only means no offer.
    /// </summary>
    public static class ActiveRouteStore
    {
        private const string FileName = "active_route.bin";
        private const string AlternativeKey = "ActiveRouteAlternative", CriterionKey = "ActiveRouteCriterion", SavedKey = "ActiveRouteSavedTicks";
        public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

        public static async Task SaveAsync(RoutePlan plan, int alternativeIndex, int criterion)
        {
            try
            {
                if (plan == null || plan.RawResponse == null) return;
                StorageFile file = await ApplicationData.Current.LocalFolder.CreateFileAsync(FileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, plan.RawResponse);
                var values = ApplicationData.Current.LocalSettings.Values;
                values[AlternativeKey] = alternativeIndex;
                values[CriterionKey] = criterion;
                values[SavedKey] = DateTime.UtcNow.Ticks;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ActiveRoute] save failed: " + ex.Message);
            }
        }

        /// <summary>The saved route, or null when there is none (or it is too old, or unreadable - then it is deleted).</summary>
        public static async Task<SavedRoute> LoadAsync()
        {
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                object saved, alt, crit;
                if (!values.TryGetValue(SavedKey, out saved) || !(saved is long)) return null;
                if (DateTime.UtcNow - new DateTime((long)saved, DateTimeKind.Utc) > MaxAge) { await ClearAsync(); return null; }

                StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(FileName);
                var buffer = await FileIO.ReadBufferAsync(file);
                RoutePlan plan = RoutePlanProtocol.ParseRouteResponse(buffer.ToArray());
                if (plan.Alternatives.Count == 0) { await ClearAsync(); return null; }

                var result = new SavedRoute { Plan = plan };
                if (values.TryGetValue(AlternativeKey, out alt) && alt is int) result.AlternativeIndex = (int)alt;
                if (values.TryGetValue(CriterionKey, out crit) && crit is int) result.Criterion = (int)crit;
                if (result.AlternativeIndex < 0 || result.AlternativeIndex >= plan.Alternatives.Count) result.AlternativeIndex = 0;
                return result;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ActiveRoute] load failed: " + ex.Message);
                await ClearAsync();
                return null;
            }
        }

        public static async Task ClearAsync()
        {
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values.Remove(AlternativeKey); values.Remove(CriterionKey); values.Remove(SavedKey);
                try
                {
                    StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(FileName);
                    await file.DeleteAsync();
                }
                catch (System.IO.FileNotFoundException) { }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ActiveRoute] clear failed: " + ex.Message);
            }
        }

        public sealed class SavedRoute
        {
            public RoutePlan Plan;
            public int AlternativeIndex, Criterion;
        }
    }
}
