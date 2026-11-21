using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Storage;

namespace MapyCzWpClientRT.Sharing
{
    /// <summary>
    /// Run log of the background task: one text line per run in LocalFolder\bgtask-history.log (a LocalSettings value is limited to 8 KB, far too small
    /// for hundreds of runs). Written by the task, read / cleared by Settings > Diagnostika. Keeps the last <see cref="Cap"/> runs (480 = 10 days of
    /// 30-minute runs) unless "unlimited" is switched on. Shared (linked file) by the app and the background task.
    /// </summary>
    internal static class BgHistory
    {
        public const string FileName = "bgtask-history.log";
        public const int Cap = 480;
        private const int TrimSlack = 24;   // trimmed in batches (rewrite once per 12 h), so a normal run only appends

        public static bool Unlimited
        {
            get
            {
                object o;
                return ApplicationData.Current.LocalSettings.Values.TryGetValue("BgTask.HistoryUnlimited", out o) && o is bool && (bool)o;
            }
            set { ApplicationData.Current.LocalSettings.Values["BgTask.HistoryUnlimited"] = value; }
        }

        private static int Count
        {
            get
            {
                object o;
                return ApplicationData.Current.LocalSettings.Values.TryGetValue("BgTask.HistoryCount", out o) && o is int ? (int)o : 0;
            }
            set { ApplicationData.Current.LocalSettings.Values["BgTask.HistoryCount"] = value; }
        }

        public static async Task AppendAsync(string line)
        {
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.CreateFileAsync(FileName, CreationCollisionOption.OpenIfExists);
                await FileIO.AppendTextAsync(file, line.Replace("\r", " ").Replace("\n", " ") + "\n");
                int count = Count + 1;
                if (!Unlimited && count > Cap + TrimSlack)
                {
                    string text = await FileIO.ReadTextAsync(file);
                    string[] lines = text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    int skip = Math.Max(0, lines.Length - Cap);
                    var keep = new List<string>();
                    for (int i = skip; i < lines.Length; i++) keep.Add(lines[i]);
                    await FileIO.WriteTextAsync(file, string.Join("\n", keep) + "\n");
                    count = keep.Count;
                }
                Count = count;
            }
            catch (Exception) { }
        }

        /// <summary>The newest <paramref name="max"/> lines, newest first; <paramref name="total"/> = lines in the file.</summary>
        public static async Task<Tuple<int, List<string>>> ReadNewestAsync(int max)
        {
            int total = 0;
            var result = new List<string>();
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(FileName);
                string text = await FileIO.ReadTextAsync(file);
                string[] lines = text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                total = lines.Length;
                for (int i = lines.Length - 1; i >= 0 && result.Count < max; i--) result.Add(lines[i]);
            }
            catch (Exception) { }   // no file yet
            return Tuple.Create(total, result);
        }

        public static async Task ClearAsync()
        {
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.GetFileAsync(FileName);
                await file.DeleteAsync();
            }
            catch (Exception) { }
            Count = 0;
        }
    }
}
