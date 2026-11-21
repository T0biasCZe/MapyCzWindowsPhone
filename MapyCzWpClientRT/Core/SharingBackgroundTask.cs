using System;
using System.Threading.Tasks;
using Windows.ApplicationModel.Background;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Registers / removes the "Find phone" timer background task that lives in the MapyCzWpClientRT.Background
    /// WinRT component (<c>SharePositionTask</c>, own process at run time). Not wired to any UI yet: the Settings
    /// "Účet" section (br4-research/PHONE-ACCOUNT-SHARING-PLAN.md) will call these two methods.
    ///
    /// Platform rules (WP8.1): RequestAccessAsync must succeed before any registration, minimum TimeTrigger interval
    /// is 15 min (30 min on the phone in practice), a task is only registered once per name, and after an app update
    /// RemoveAccess + RequestAccessAsync must be called again (see RefreshAccessAfterUpdate).
    /// </summary>
    public static class SharingBackgroundTask
    {
        public const string TaskName = "MapyCzSharePosition";
        private const string EntryPoint = "MapyCzWpClientRT.Background.SharePositionTask";

        /// <summary>True if a task with our name is currently registered.</summary>
        public static bool IsRegistered
        {
            get
            {
                foreach (var kv in BackgroundTaskRegistration.AllTasks)
                    if (kv.Value.Name == TaskName) return true;
                return false;
            }
        }

        /// <summary>(Re)registers the timer task; an existing registration is replaced so an interval change takes effect.
        /// Returns false if the user/system denied background access.</summary>
        public static async Task<bool> RegisterAsync(uint intervalMinutes)
        {
            if (intervalMinutes < 15) intervalMinutes = 15;
            BackgroundAccessStatus status = await BackgroundExecutionManager.RequestAccessAsync();
            if (status == BackgroundAccessStatus.Denied) return false;

            Unregister();
            var builder = new BackgroundTaskBuilder();
            builder.Name = TaskName;
            builder.TaskEntryPoint = EntryPoint;
            builder.SetTrigger(new TimeTrigger(intervalMinutes, false));
            builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
            builder.Register();
            return true;
        }

        public static void Unregister()
        {
            foreach (var kv in BackgroundTaskRegistration.AllTasks)
                if (kv.Value.Name == TaskName || kv.Value.Name == TestTaskName) kv.Value.Unregister(true);
        }

        /// <summary>Developer test: the same task also fired by a time zone change (Settings > time + language on the
        /// phone), so it can be run on demand without waiting for the timer.</summary>
        public const string TestTaskName = "MapyCzSharePositionTest";

        public static async Task<bool> RegisterTestTriggerAsync()
        {
            BackgroundAccessStatus status = await BackgroundExecutionManager.RequestAccessAsync();
            if (status == BackgroundAccessStatus.Denied) return false;
            foreach (var kv in BackgroundTaskRegistration.AllTasks)
                if (kv.Value.Name == TestTaskName) kv.Value.Unregister(true);
            var builder = new BackgroundTaskBuilder();
            builder.Name = TestTaskName;
            builder.TaskEntryPoint = EntryPoint;
            builder.SetTrigger(new SystemTrigger(SystemTriggerType.TimeZoneChange, false));
            builder.Register();
            return true;
        }

        /// <summary>Call once at launch after the app was updated to a newer version (platform requirement).</summary>
        public static async Task RefreshAccessAfterUpdate()
        {
            BackgroundExecutionManager.RemoveAccess();
            await BackgroundExecutionManager.RequestAccessAsync();
        }
    }
}
