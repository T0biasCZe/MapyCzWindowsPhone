using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MapRender.Raster;

namespace MapRender.Label
{
    /// <summary>
    /// Binary serializer for the raw label candidates TileRenderer.Render emits, so
    /// DiskTileCache can persist them alongside the tile's cached pixels and a cache hit can
    /// skip TileRenderer.Render entirely (see br4-research/PHONE-LABEL-DISK-CACHE-PLAN.md -
    /// that Render call, kept alive purely to re-derive labels, was costing ~1.5s per tile
    /// even at a 100% pixel-cache hit rate).
    ///
    /// Deliberately dumb and explicit: every field written by hand in a fixed order, no
    /// reflection (none on this WinRT profile worth relying on), no versioning of its own -
    /// the containing tile file's version byte covers that, and a format change there just
    /// invalidates the cache, which self-heals by re-rendering.
    ///
    /// NOT a general-purpose format: it round-trips PRE-ASSEMBLY candidates only, i.e. exactly
    /// what comes out of Render before LabelModule hands them to LineAssembler. See
    /// PartVertexStarts below.
    /// </summary>
    public static class LabelCandidateCodec
    {
        /// <summary>Length prefix for a null string/list, distinguishing it from an empty one
        /// (both Text and Polyline legitimately occur as null - Polyline on every Point
        /// candidate).</summary>
        private const int NullLength = -1;

        public static byte[] Write(List<LabelCandidate> labels)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(labels == null ? 0 : labels.Count);
                if (labels != null)
                {
                    for (int i = 0; i < labels.Count; i++) WriteOne(w, labels[i]);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        /// <summary>Reads back the candidates occupying blob[offset .. offset+count). Returns
        /// null if the slice is empty (a tile that genuinely had no labels writes a 4-byte
        /// zero-count blob, not an empty slice, so "empty" here means "this file predates
        /// labels" - the caller treats that as a pixels-only hit).</summary>
        public static List<LabelCandidate> Read(byte[] blob, int offset, int count)
        {
            if (blob == null || count <= 0) return null;
            using (var ms = new MemoryStream(blob, offset, count, false))
            using (var r = new BinaryReader(ms, Encoding.UTF8))
            {
                int n = r.ReadInt32();
                var result = new List<LabelCandidate>(n);
                for (int i = 0; i < n; i++) result.Add(ReadOne(r));
                return result;
            }
        }

        private static void WriteOne(BinaryWriter w, LabelCandidate l)
        {
            WriteString(w, l.Text);
            WriteString(w, l.FaceName);
            w.Write(l.Size);
            w.Write(l.Fill);

            // uint? - presence byte then the value, rather than a sentinel value, since every
            // uint is a legal color including 0 (transparent black).
            w.Write(l.HaloFill.HasValue);
            if (l.HaloFill.HasValue) w.Write(l.HaloFill.Value);
            w.Write(l.HaloRadius);

            w.Write(l.WrapWidth);
            WriteString(w, l.VerticalAlignment);
            WriteString(w, l.HorizontalAlignment);
            WriteString(w, l.JustifyAlignment);

            w.Write((byte)l.Kind);
            w.Write(l.X);
            w.Write(l.Y);

            if (l.Polyline == null)
            {
                w.Write(NullLength);
            }
            else
            {
                w.Write(l.Polyline.Count);
                for (int i = 0; i < l.Polyline.Count; i++)
                {
                    w.Write(l.Polyline[i].X);
                    w.Write(l.Polyline[i].Y);
                }
            }

            // PartVertexStarts is deliberately NOT written, and this is not an oversight.
            // It is set only by LineAssembler, which runs downstream in LabelModule and
            // RETURNS NEW candidates rather than mutating the ones it was given - so a
            // candidate straight out of TileRenderer.Render (the only kind that ever reaches
            // this codec, via _labelCache) always has it null. Writing a field that is
            // provably always null would just be bytes and a future reader's confusion. If
            // assembled candidates ever need caching, this is the field to add.

            w.Write(l.MaxCharAngleDeltaDegrees);
            w.Write(l.Spacing);
            w.Write(l.RepeatDistance);
            w.Write(l.PerpendicularOffset);
            w.Write(l.Margin);
            w.Write(l.DrawOrderIndex);
        }

        private static LabelCandidate ReadOne(BinaryReader r)
        {
            var l = new LabelCandidate();
            l.Text = ReadString(r);
            l.FaceName = ReadString(r);
            l.Size = r.ReadSingle();
            l.Fill = r.ReadUInt32();

            bool hasHalo = r.ReadBoolean();
            l.HaloFill = hasHalo ? (uint?)r.ReadUInt32() : null;
            l.HaloRadius = r.ReadSingle();

            l.WrapWidth = r.ReadSingle();
            l.VerticalAlignment = ReadString(r);
            l.HorizontalAlignment = ReadString(r);
            l.JustifyAlignment = ReadString(r);

            l.Kind = (LabelGeometryKind)r.ReadByte();
            l.X = r.ReadSingle();
            l.Y = r.ReadSingle();

            int ptCount = r.ReadInt32();
            if (ptCount == NullLength)
            {
                l.Polyline = null;
            }
            else
            {
                l.Polyline = new List<Vec2>(ptCount);
                for (int i = 0; i < ptCount; i++)
                {
                    float x = r.ReadSingle();
                    float y = r.ReadSingle();
                    l.Polyline.Add(new Vec2(x, y));
                }
            }

            l.PartVertexStarts = null; // never written - see WriteOne
            l.MaxCharAngleDeltaDegrees = r.ReadSingle();
            l.Spacing = r.ReadSingle();
            l.RepeatDistance = r.ReadSingle();
            l.PerpendicularOffset = r.ReadSingle();
            l.Margin = r.ReadSingle();
            l.DrawOrderIndex = r.ReadInt32();
            return l;
        }

        /// <summary>BinaryWriter.Write(string) can't represent null, and null vs "" is a real
        /// distinction here (Text is null on candidates whose feature had no name attribute,
        /// and the three alignment strings are null whenever the symbolizer omitted them -
        /// placement code does `?? "auto"`-style checks against exactly that). So: an explicit
        /// int length prefix, -1 meaning null, then raw UTF-8 bytes.</summary>
        private static void WriteString(BinaryWriter w, string s)
        {
            if (s == null) { w.Write(NullLength); return; }
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            w.Write(bytes.Length);
            if (bytes.Length > 0) w.Write(bytes);
        }

        private static string ReadString(BinaryReader r)
        {
            int len = r.ReadInt32();
            if (len == NullLength) return null;
            if (len == 0) return string.Empty;
            byte[] bytes = r.ReadBytes(len);
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length);
        }
    }
}
