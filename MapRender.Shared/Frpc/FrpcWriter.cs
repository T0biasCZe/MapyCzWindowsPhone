using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;

namespace MapRender.Frpc {
    /// <summary>
    /// Encoder for Seznam's FRPC ("Fast RPC") binary protocol - the wire format used by
    /// mapy.com's own frontend for things like the /poiagg "lookupbox" call.
    ///
    /// Ported from the real encoder found in Seznam's own bundled JS (functions D()/L()/C()/v(),
    /// module around "application/x-frpc" in userweb.<ver>.js). Verified byte-for-byte against a
    /// captured real request (magic CA 11 02 01, call tag 0x68, 1-byte method-name length, ...).
    ///
    /// Type mapping chosen for C#'s static typing (JS needed per-field "float" hints because
    /// numbers there have no int/double distinction - we don't):
    ///   string              -> FRPC String   (tag 0x20 | (lenBytes-1))
    ///   bool                -> FRPC Bool     (tag 0x10 | value)
    ///   sbyte/short/int/long-> FRPC Int      (tag 0x38/0x40 | (lenBytes-1), compact signed magnitude)
    ///   double/float        -> FRPC Double   (tag 0x18, 8-byte IEEE754, always full precision -
    ///                                          this is what mapy.com's "float" hint actually produces)
    ///   byte[]              -> FRPC Binary   (tag 0x30 | (lenBytes-1))
    ///   DateTime            -> FRPC DateTime (tag 0x28)
    ///   IDictionary&lt;string,object&gt; -> FRPC Struct (tag 0x50 | (lenBytes-1))
    ///   IEnumerable (else)  -> FRPC Array    (tag 0x58 | (lenBytes-1))
    ///   null                -> FRPC Null     (tag 0x60)
    /// </summary>
    public static class FrpcWriter {
        private const byte TagNull = 0x60;
        private const byte TagBoolBase = 0x10;
        private const byte TagDouble = 0x18;
        private const byte TagStringBase = 0x20;
        private const byte TagDateTime = 0x28;
        private const byte TagBinaryBase = 0x30;
        private const byte TagIntPositiveBase = 0x38;
        private const byte TagIntNegativeBase = 0x40;
        private const byte TagStructBase = 0x50;
        private const byte TagArrayBase = 0x58;

        /// <summary>Builds a full FRPC "Call" message: magic + version + call header + positional params.</summary>
        public static byte[] BuildCall(string method, IEnumerable<object> parameters) {
            byte[] nameBytes = Encoding.UTF8.GetBytes(method);
            if (nameBytes.Length > 255)
                throw new ArgumentException("FRPC method name too long (max 255 bytes): " + method);

            var buf = new List<byte>();
            buf.Add(0xCA);
            buf.Add(0x11);
            buf.Add(0x02); // protocol major version
            buf.Add(0x01); // protocol minor version
            buf.Add(0x68); // Call, 1-byte name-length field (matches Seznam's own encoder exactly)
            buf.Add((byte)nameBytes.Length);
            buf.AddRange(nameBytes);

            foreach (object param in parameters)
                WriteValue(buf, param);

            return buf.ToArray();
        }

        public static void WriteValue(List<byte> buf, object value) {
            if (value == null) { buf.Add(TagNull); return; }
            if (value is bool) { WriteBool(buf, (bool)value); return; }
            if (value is string) { WriteString(buf, (string)value); return; }
            if (value is byte[]) { WriteBinary(buf, (byte[])value); return; }
            if (value is DateTime) { WriteDateTime(buf, (DateTime)value); return; }
            if (value is double || value is float) { WriteDouble(buf, Convert.ToDouble(value)); return; }
            if (IsIntegral(value)) { WriteInt(buf, Convert.ToInt64(value)); return; }
            if (value is IDictionary<string, object>) { WriteStruct(buf, (IDictionary<string, object>)value); return; }
            if (value is IEnumerable) { WriteArray(buf, (IEnumerable)value); return; }
            throw new NotSupportedException("Cannot FRPC-encode value of type " + value.GetType());
        }

        private static bool IsIntegral(object value) {
            return value is sbyte || value is byte || value is short || value is ushort ||
                   value is int || value is uint || value is long || value is ulong;
        }

        private static void WriteBool(List<byte> buf, bool value) {
            buf.Add((byte)(TagBoolBase | (value ? 1 : 0)));
        }

        private static void WriteDouble(List<byte> buf, double value) {
            buf.Add(TagDouble);
            byte[] bytes = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
            buf.AddRange(bytes); // wire order is little-endian, matches .NET's native double layout
        }

        private static void WriteInt(List<byte> buf, long value) {
            bool negative = value < 0;
            byte[] mag = EncodeMagnitude(negative ? -value : value);
            byte baseTag = negative ? TagIntNegativeBase : TagIntPositiveBase;
            buf.Add((byte)(baseTag + (mag.Length - 1)));
            buf.AddRange(mag);
        }

        private static void WriteString(List<byte> buf, string value) {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            byte[] len = EncodeMagnitude(utf8.Length);
            buf.Add((byte)(TagStringBase + (len.Length - 1)));
            buf.AddRange(len);
            buf.AddRange(utf8);
        }

        private static void WriteBinary(List<byte> buf, byte[] value) {
            byte[] len = EncodeMagnitude(value.Length);
            buf.Add((byte)(TagBinaryBase + (len.Length - 1)));
            buf.AddRange(len);
            buf.AddRange(value);
        }

        private static void WriteStruct(List<byte> buf, IDictionary<string, object> value) {
            byte[] count = EncodeMagnitude(value.Count);
            buf.Add((byte)(TagStructBase + (count.Length - 1)));
            buf.AddRange(count);
            foreach (KeyValuePair<string, object> kv in value) {
                byte[] keyBytes = Encoding.UTF8.GetBytes(kv.Key);
                if (keyBytes.Length > 255)
                    throw new ArgumentException("FRPC struct key too long (max 255 bytes): " + kv.Key);
                buf.Add((byte)keyBytes.Length); // struct keys always use a single raw length byte
                buf.AddRange(keyBytes);
                WriteValue(buf, kv.Value);
            }
        }

        private static void WriteArray(List<byte> buf, IEnumerable value) {
            var items = new List<object>();
            foreach (object item in value) items.Add(item);

            byte[] count = EncodeMagnitude(items.Count);
            buf.Add((byte)(TagArrayBase + (count.Length - 1)));
            buf.AddRange(count);
            foreach (object item in items) WriteValue(buf, item);
        }

        private static void WriteDateTime(List<byte> buf, DateTime value) {
            // Implemented for completeness; not needed for the poiagg lookupbox call itself.
            buf.Add(TagDateTime);
            buf.Add(0); // timezone offset in 15-minute units - we always emit UTC
            DateTime utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
            long unixSeconds = (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (unixSeconds < 0) unixSeconds = 0;
            byte[] sec4 = new byte[4];
            for (int i = 0; i < 4; i++) { sec4[i] = (byte)(unixSeconds & 0xFF); unixSeconds >>= 8; }
            buf.AddRange(sec4);
            buf.AddRange(new byte[5]); // packed weekday/h/m/s/day/month/year - not round-tripped, zeroed
        }

        /// <summary>Base-256, least-significant-byte-first, minimum 1 byte (matches Seznam's C()).</summary>
        private static byte[] EncodeMagnitude(long value) {
            if (value == 0) return new byte[] { 0 };
            var bytes = new List<byte>();
            ulong v = (ulong)value;
            while (v > 0) { bytes.Add((byte)(v % 256)); v /= 256; }
            return bytes.ToArray();
        }
    }
}
