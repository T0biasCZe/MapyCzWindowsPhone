using System;
using Windows.Storage;

namespace MapyCzWpClientRT.Modules.Renderer
{
    /// <summary>
    /// Where the cache database files live (<see cref="TileDb"/>). Preferred: the shared public folder Documents\MapyCzCache (so other apps using the same
    /// map library share the caches - br4-research/PHONE-SHARED-CACHE-PLAN.md). Tried in order: the Documents library (needs the documentsLibrary capability
    /// and the file types declared in Package.appxmanifest: .mcdb and .mcjournal for the databases), then the same folder by its path. When neither can be
    /// created and written (capability missing, access refused) the databases live in LocalFolder instead, so the app still has its caches.
    /// Resolved once per process; blocking calls, so only from background threads (like the caches themselves).
    ///
    /// Contents of the shared root: rendered_v{N}.mcdb  source.mcdb  poi.mcdb  (+ .mcjournal while a batch is open)  settings.ini
    /// </summary>
    internal static class CacheRoot
    {
        public const string RootName = "MapyCzCache";
        private const string PublicRootPath = @"C:\Data\Users\Public\Documents\MapyCzCache";
        private const string PublicParentPath = @"C:\Data\Users\Public\Documents";

        private static readonly object _lock = new object();
        private static bool _resolved;
        private static StorageFolder _root;
        private static bool _shared;
        private static string _how = "not resolved";

        /// <summary>True when the caches are in the shared Documents folder.</summary>
        public static bool IsShared { get { Resolve(); return _shared; } }

        public static StorageFolder Root { get { Resolve(); return _root; } }

        /// <summary>Which location is in use and how it was reached (for the log / settings page).</summary>
        public static string Description { get { Resolve(); return _how; } }

        /// <summary>False until some caller has resolved the location; lets code on the UI thread avoid triggering the (blocking) resolution.</summary>
        public static bool IsResolved { get { lock (_lock) return _resolved; } }

        private static void Resolve()
        {
            lock (_lock)
            {
                if (_resolved) return;
                StorageFolder f = TryDocumentsLibrary();
                if (f != null && Probe(f)) { _root = f; _shared = true; _how = "shared: Documents library \\" + RootName; }
                else
                {
                    f = TryPath();
                    if (f != null && Probe(f)) { _root = f; _shared = true; _how = "shared: " + PublicRootPath; }
                    else { _root = ApplicationData.Current.LocalFolder; _shared = false; _how = "private: LocalFolder (the shared folder could not be created or written)"; }
                }
                _resolved = true;
                MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("cache location: " + _how);
            }
        }

        private static StorageFolder TryDocumentsLibrary()
        {
            try { return KnownFolders.DocumentsLibrary.CreateFolderAsync(RootName, CreationCollisionOption.OpenIfExists).AsTask().Result; }
            catch (Exception ex) { MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("cache location: Documents library unavailable: " + Describe(ex)); return null; }
        }

        private static StorageFolder TryPath()
        {
            try { return StorageFolder.GetFolderFromPathAsync(PublicRootPath).AsTask().Result; }
            catch (Exception) { }
            try
            {
                StorageFolder parent = StorageFolder.GetFolderFromPathAsync(PublicParentPath).AsTask().Result;
                return parent.CreateFolderAsync(RootName, CreationCollisionOption.OpenIfExists).AsTask().Result;
            }
            catch (Exception ex) { MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("cache location: path " + PublicRootPath + " unavailable: " + Describe(ex)); return null; }
        }

        /// <summary>Write and delete a small file of a declared type: proves the folder is really usable, not just creatable.</summary>
        private static bool Probe(StorageFolder f)
        {
            try
            {
                StorageFile file = f.CreateFileAsync("probe.ini", CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, "ok").AsTask().Wait();
                file.DeleteAsync().AsTask().Wait();
                return true;
            }
            catch (Exception ex) { MapyCzWpClientRT.Terrain3D.Terrain3DLog.Write("cache location: write probe failed: " + Describe(ex)); return false; }
        }

        private static string Describe(Exception ex)
        {
            var agg = ex as AggregateException;
            if (agg != null && agg.InnerException != null) ex = agg.InnerException;
            return ex.GetType().Name + ": " + ex.Message;
        }

        // ---- small shared settings file (settings.ini: key=value lines) ----

        private const string SettingsFile = "settings.ini";

        /// <summary>Reads one key from settings.ini in the shared root; null when private, absent or unreadable.</summary>
        public static string ReadSetting(string key)
        {
            if (!IsShared) return null;
            try
            {
                StorageFile file = _root.GetFileAsync(SettingsFile).AsTask().Result;
                string text = FileIO.ReadTextAsync(file).AsTask().Result;
                foreach (string line in text.Split('\n'))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim();
                }
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>Every key=value line of settings.ini (empty when private, absent or unreadable).</summary>
        public static System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>> ReadAllSettings()
        {
            var all = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
            if (!IsShared) return all;
            try
            {
                StorageFile file = _root.GetFileAsync(SettingsFile).AsTask().Result;
                foreach (string line in FileIO.ReadTextAsync(file).AsTask().Result.Split('\n'))
                {
                    string t = line.Trim();
                    int eq = t.IndexOf('=');
                    if (eq > 0) all.Add(new System.Collections.Generic.KeyValuePair<string, string>(t.Substring(0, eq).Trim(), t.Substring(eq + 1).Trim()));
                }
            }
            catch (Exception) { }
            return all;
        }

        private static readonly object _settingsLock = new object();

        /// <summary>Sets one key in settings.ini (keeps the other keys); no-op when private. Best effort: the file is read, changed and replaced, so another APP writing at the same moment
        /// can make this fail (file in use) - it is tried a few times, and callers that write on every start (the app registry) heal themselves anyway.</summary>
        public static void WriteSetting(string key, string value)
        {
            if (!IsShared) return;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) System.Threading.Tasks.Task.Delay(120 * attempt).Wait();
                if (TryWriteSetting(key, value)) return;
            }
        }

        private static bool TryWriteSetting(string key, string value)
        {
            lock (_settingsLock)
            try
            {
                var lines = new System.Collections.Generic.List<string>();
                try
                {
                    StorageFile old = _root.GetFileAsync(SettingsFile).AsTask().Result;
                    foreach (string line in FileIO.ReadTextAsync(old).AsTask().Result.Split('\n'))
                    {
                        string t = line.Trim();
                        int eq = t.IndexOf('=');
                        if (t.Length == 0 || (eq > 0 && string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))) continue;
                        lines.Add(t);
                    }
                }
                catch (Exception) { }
                lines.Add(key + "=" + value);
                StorageFile file = _root.CreateFileAsync(SettingsFile, CreationCollisionOption.ReplaceExisting).AsTask().Result;
                FileIO.WriteTextAsync(file, string.Join("\n", lines) + "\n").AsTask().Wait();
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
