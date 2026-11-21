using System;
using System.Collections.Generic;
using Windows.Data.Json;
using Windows.Storage;

namespace MapyCzWpClientRT.Reviews
{
    /// <summary>One photo chosen for a review: a private copy in LocalFolder\review_tmp (the picker's own file may be gone after the app was suspended/terminated).</summary>
    internal sealed class DraftPhoto
    {
        public string Path = "";        // file name inside review_tmp
        public string Name = "";        // original file name (the web rule: no two photos with the same name)
        public long MediaId;            // 0 until uploaded
    }

    /// <summary>
    /// The review being written. Windows Phone 8.1 has no in-process file picker: FileOpenPicker.PickMultipleFilesAndContinue hands the app over to the
    /// photo chooser and the app is activated again afterwards (App.OnActivated), possibly after a termination. So the editor saves this draft right before
    /// picking and restores it afterwards. The picked files arrive in <see cref="PendingPicked"/>.
    /// </summary>
    internal sealed class ReviewDraft
    {
        private const string Key = "Review.Draft";
        public const string TmpFolder = "review_tmp";

        public string Source = "";
        public long PoiId;
        public string Title = "";
        public int Stars;
        public string Text = "";
        public List<DraftPhoto> Photos = new List<DraftPhoto>();

        /// <summary>Files returned by the picker, consumed by the editor page.</summary>
        public static IReadOnlyList<StorageFile> PendingPicked;

        public void Save()
        {
            var o = new JsonObject();
            o["source"] = JsonValue.CreateStringValue(Source ?? "");
            o["poi"] = JsonValue.CreateStringValue(PoiId.ToString());
            o["title"] = JsonValue.CreateStringValue(Title ?? "");
            o["stars"] = JsonValue.CreateNumberValue(Stars);
            o["text"] = JsonValue.CreateStringValue(Text ?? "");
            var a = new JsonArray();
            foreach (DraftPhoto p in Photos)
            {
                var po = new JsonObject();
                po["path"] = JsonValue.CreateStringValue(p.Path);
                po["name"] = JsonValue.CreateStringValue(p.Name);
                po["media"] = JsonValue.CreateStringValue(p.MediaId.ToString());
                a.Add(po);
            }
            o["photos"] = a;
            try { ApplicationData.Current.LocalSettings.Values[Key] = o.Stringify(); } catch (Exception) { }
        }

        public static ReviewDraft Load()
        {
            try
            {
                object v;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out v)) return null;
                JsonObject o;
                if (!JsonObject.TryParse(v as string ?? "", out o)) return null;
                var d = new ReviewDraft { Source = o.GetNamedString("source", ""), Title = o.GetNamedString("title", ""), Stars = (int)o.GetNamedNumber("stars", 0), Text = o.GetNamedString("text", "") };
                long.TryParse(o.GetNamedString("poi", "0"), out d.PoiId);
                JsonArray a = o.GetNamedArray("photos", new JsonArray());
                foreach (IJsonValue pv in a)
                {
                    JsonObject po = pv.GetObject();
                    var p = new DraftPhoto { Path = po.GetNamedString("path", ""), Name = po.GetNamedString("name", "") };
                    long.TryParse(po.GetNamedString("media", "0"), out p.MediaId);
                    d.Photos.Add(p);
                }
                return d;
            }
            catch (Exception) { return null; }
        }

        public static void Clear()
        {
            try { ApplicationData.Current.LocalSettings.Values.Remove(Key); } catch (Exception) { }
            try
            {
                var ignored = DeleteTmpAsync();
            }
            catch (Exception) { }
        }

        private static async System.Threading.Tasks.Task DeleteTmpAsync()
        {
            try
            {
                StorageFolder f = await ApplicationData.Current.LocalFolder.GetFolderAsync(TmpFolder);   // throws when absent
                await f.DeleteAsync();
            }
            catch (Exception) { }
        }
    }
}
