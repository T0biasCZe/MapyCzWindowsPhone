using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MapRender.Backpack
{
    /// <summary>BackpackRecord &lt;-&gt; one TSV line. Portable/testable in isolation (Br4Decoder's
    /// own "backpacktest") - see BackpackRecord's own doc comment for why this is split out of
    /// BackpackStore rather than living alongside the Windows.Storage I/O.
    ///
    /// Field order: source, poiId, title, subtitle, lat, lon - tab-separated, one record per
    /// line. NO kind field any more (dropped 2026-09-13 along with the Home/Work concept - see
    /// BackpackRecord's own doc comment). Title/subtitle are free text from real POI data (or a
    /// user's own rename) and WILL contain tabs and newlines sometimes (multi-line descriptions,
    /// odd copy-paste sources) - those are escaped, not just assumed absent, unlike
    /// DiskTileCache's own _index.tsv whose keys are machine-generated and never need it.</summary>
    public static class BackpackCodec
    {
        private const char FieldSeparator = '\t';

        public static string Encode(BackpackRecord record)
        {
            var sb = new StringBuilder();
            sb.Append(Escape(record.Source)).Append(FieldSeparator);
            sb.Append(record.PoiId.ToString(CultureInfo.InvariantCulture)).Append(FieldSeparator);
            sb.Append(Escape(record.Title)).Append(FieldSeparator);
            sb.Append(Escape(record.Subtitle)).Append(FieldSeparator);
            sb.Append(record.Lat.ToString("R", CultureInfo.InvariantCulture)).Append(FieldSeparator);
            sb.Append(record.Lon.ToString("R", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>Returns null for a line that doesn't parse - a caller (BackpackStore.Load)
        /// skips it rather than throwing, same graceful-degrade contract every other disk-backed
        /// index in this app already follows (DiskTileCache/SourceTileDiskCache's own
        /// EnsureIndexLoadedLocked). One corrupted line must not lose every OTHER saved place.</summary>
        public static BackpackRecord Decode(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] parts = line.Split(FieldSeparator);
            if (parts.Length != 6) return null;

            long poiId;
            double lat, lon;
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out poiId)) return null;
            if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)) return null;
            if (!double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out lon)) return null;

            return new BackpackRecord
            {
                Source = Unescape(parts[0]),
                PoiId = poiId,
                Title = Unescape(parts[2]),
                Subtitle = Unescape(parts[3]),
                Lat = lat,
                Lon = lon,
            };
        }

        /// <summary>Splits a whole-file blob into decoded records, silently dropping any line
        /// that fails to parse (see Decode's own doc comment) - never throws on a partially
        /// corrupted file.</summary>
        public static List<BackpackRecord> DecodeAll(string fileText)
        {
            var result = new List<BackpackRecord>();
            if (string.IsNullOrEmpty(fileText)) return result;

            foreach (string rawLine in fileText.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length == 0) continue;
                BackpackRecord record = Decode(line);
                if (record != null) result.Add(record);
            }
            return result;
        }

        public static string EncodeAll(IEnumerable<BackpackRecord> records)
        {
            var sb = new StringBuilder();
            foreach (BackpackRecord record in records)
                sb.Append(Encode(record)).Append('\n');
            return sb.ToString();
        }

        // Backslash-escaped, same convention as most line-oriented text formats - \\ first (so
        // it can't collide with the escapes it introduces), then the three characters that would
        // otherwise break the one-record-per-line/tab-separated-fields shape.
        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\")
                     .Replace("\t", "\\t")
                     .Replace("\r", "\\r")
                     .Replace("\n", "\\n");
        }

        private static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    if (next == '\\') { sb.Append('\\'); i++; continue; }
                    if (next == 't') { sb.Append('\t'); i++; continue; }
                    if (next == 'r') { sb.Append('\r'); i++; continue; }
                    if (next == 'n') { sb.Append('\n'); i++; continue; }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
