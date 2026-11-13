using System.Collections.Generic;
using System.IO;
using System.Windows.Media;

namespace MapRender.TestApp
{
    /// <summary>
    /// Phase 6a: resolves a style face-name (e.g. "Liberation Sans Narrow Bold") to a real
    /// WPF FontFamily backed by the actual real font file extracted from the wasm bundle
    /// (repo has 8 of these, see RENDERER-PLAN.md's Phase 6 "What the style actually asks
    /// for" section) - not a system font substitute, so labels look like the real map.
    ///
    /// This is deliberately the simple desktop-viewer version: loads directly from the
    /// extracted-corpus file path on disk, same lookup pattern FileTileStore already uses.
    /// The real WP8.1 target needs the fonts bundled as build-time Content and referenced via
    /// a pack URI instead (see RENDERER-PLAN.md) - genuinely platform-specific, Phase 5's job,
    /// not this class's.
    /// </summary>
    public sealed class WpfFontStore
    {
        private readonly List<string> _roots;
        private readonly Dictionary<string, FontFamily> _cache = new Dictionary<string, FontFamily>();

        public WpfFontStore(List<string> roots)
        {
            _roots = roots;
        }

        public FontFamily Resolve(string faceName)
        {
            if (string.IsNullOrEmpty(faceName)) faceName = "Liberation Sans Narrow Bold";

            FontFamily cached;
            if (_cache.TryGetValue(faceName, out cached)) return cached;

            // Real files on disk are named with literal "%20" for spaces (URL-encoded), not
            // real spaces - e.g. "Liberation%20Sans%20Narrow%20Bold.ttf" - matching the real
            // fetch URL BR4-FORMAT-SPEC.md's font investigation already confirmed.
            string diskName = faceName.Replace(" ", "%20") + ".ttf";
            string found = null;
            foreach (var root in _roots)
            {
                if (!Directory.Exists(root)) continue;
                var matches = Directory.GetFiles(root, diskName, SearchOption.AllDirectories);
                if (matches.Length > 0) { found = matches[0]; break; }
            }

            FontFamily family;
            if (found != null)
            {
                string dir = Path.GetDirectoryName(found).Replace('\\', '/');
                var uri = new System.Uri("file:///" + dir + "/");
                family = new FontFamily(uri, "./#" + faceName);
            }
            else
            {
                // Graceful degradation - a missing font file shouldn't crash label rendering,
                // just look wrong until the real file is available. Never silently crash.
                family = new FontFamily("Segoe UI");
            }

            _cache[faceName] = family;
            return family;
        }
    }
}
