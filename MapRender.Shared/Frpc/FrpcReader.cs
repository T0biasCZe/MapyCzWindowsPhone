using System;
using System.Collections.Generic;
using System.Text;

namespace MapRender.Frpc {
    public enum FrpcMessageType {
        Response,
        Call
    }

    /// <summary>Result of decoding one top-level FRPC message.</summary>
    public sealed class FrpcMessage {
        public FrpcMessageType Type { get; set; }
        public object Value { get; set; }          // for Response
        public string Method { get; set; }         // for Call
        public List<object> Args { get; set; }      // for Call
    }

    /// <summary>
    /// Decoder for Seznam's FRPC binary protocol. Ported from the real decoder found in
    /// Seznam's own bundled JS (functions M()/y()/f()/_(), the "Missing FRPC magic" check),
    /// and verified against a real captured /poiagg response (magic CA 11 02 01, Response tag
    /// 0x70 wrapping a Struct with "poi"/"status"/"statusMessage").
    /// </summary>
    public sealed class FrpcReader {
        private readonly byte[] _data;
        private int _pos;

        public FrpcReader(byte[] data) {
            _data = data;
            _pos = 0;
        }

        /// <summary>Bytes not yet consumed - 0 after a ReadMessage() that used the whole buffer.
        /// Used by tooling (Br4Decoder's frpcdump) to sanity-check a decode against leftover
        /// trailing garbage, not needed by any real production caller.</summary>
        public int BytesRemaining { get { return _data.Length - _pos; } }

        public static FrpcMessage Decode(byte[] data) {
            return new FrpcReader(data).ReadMessage();
        }

        public FrpcMessage ReadMessage() {
            byte m1 = ReadByte();
            byte m2 = ReadByte();
            if (m1 != 0xCA || m2 != 0x11)
                throw new FrpcParseException("Missing FRPC magic (got 0x" + m1.ToString("X2") + " 0x" + m2.ToString("X2") + ")");

            ReadByte(); // major version - ignored, same as Seznam's own client
            ReadByte(); // minor version - ignored

            byte tag = ReadByte();
            int type = tag >> 3;

            if (type == 15) { // Fault
                object code = ReadValue();
                object message = ReadValue();
                throw new FrpcFaultException(ToLong(code), message == null ? "" : message.ToString());
            }

            if (type == 14) { // Response
                return new FrpcMessage { Type = FrpcMessageType.Response, Value = ReadValue() };
            }

            if (type == 13) { // Call
                int nameLen = ReadByte(); // method name always uses a single fixed length byte
                string method = ReadUtf8(nameLen);
                var args = new List<object>();
                while (_pos < _data.Length) args.Add(ReadValue());
                return new FrpcMessage { Type = FrpcMessageType.Call, Method = method, Args = args };
            }

            throw new FrpcParseException("Unknown top-level FRPC message type " + type);
        }

        public object ReadValue() {
            byte tag = ReadByte();
            int type = tag >> 3;
            int lenInfo = tag & 0x07;

            switch (type) {
                case 1: { // legacy signed int (magnitude stored as n-byte two's complement)
                    int n = lenInfo + 1;
                    ulong raw = ReadUIntLE(n);
                    double max = Math.Pow(2, 8 * n);
                    long signed = (long)raw;
                    if (raw >= max / 2) signed -= (long)max;
                    return signed;
                }
                case 2: // bool
                    return (tag & 0x01) != 0;
                case 3: // double, always 8 bytes little-endian
                    return ReadDouble();
                case 4: { // string
                    int n = lenInfo + 1;
                    int len = (int)ReadUIntLE(n);
                    return ReadUtf8(len);
                }
                case 5: // datetime
                    return ReadDateTime();
                case 6: { // binary
                    int n = lenInfo + 1;
                    int len = (int)ReadUIntLE(n);
                    return ReadBytes(len);
                }
                case 7: { // positive int shorthand
                    int n = lenInfo + 1;
                    return (long)ReadUIntLE(n);
                }
                case 8: { // negative int shorthand
                    int n = lenInfo + 1;
                    return -(long)ReadUIntLE(n);
                }
                case 10: { // struct
                    int n = lenInfo + 1;
                    int count = (int)ReadUIntLE(n);
                    var dict = new Dictionary<string, object>(count);
                    for (int i = 0; i < count; i++) {
                        int keyLen = ReadByte(); // struct keys always use a single fixed length byte
                        string key = ReadUtf8(keyLen);
                        dict[key] = ReadValue();
                    }
                    return dict;
                }
                case 11: { // array
                    int n = lenInfo + 1;
                    int count = (int)ReadUIntLE(n);
                    var list = new List<object>(count);
                    for (int i = 0; i < count; i++) list.Add(ReadValue());
                    return list;
                }
                case 12: // null
                    return null;
                default:
                    throw new FrpcParseException("Unknown FRPC value type " + type + " at offset " + (_pos - 1));
            }
        }

        private DateTime ReadDateTime() {
            ReadByte(); // timezone offset (15-min units) - ignored, we surface UTC
            long unixSeconds = (long)ReadUIntLE(4);
            ReadBytes(5); // packed weekday/seconds/hour/minute/day/month/year - redundant with unixSeconds
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unixSeconds);
        }

        private double ReadDouble() {
            byte[] bytes = ReadBytes(8); // wire order is little-endian
            if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return BitConverter.ToDouble(bytes, 0);
        }

        private byte ReadByte() {
            if (_pos >= _data.Length) throw new FrpcParseException("Unexpected end of FRPC data at offset " + _pos);
            return _data[_pos++];
        }

        private byte[] ReadBytes(int count) {
            if (_pos + count > _data.Length) throw new FrpcParseException("Unexpected end of FRPC data at offset " + _pos);
            byte[] result = new byte[count];
            Array.Copy(_data, _pos, result, 0, count);
            _pos += count;
            return result;
        }

        private ulong ReadUIntLE(int byteCount) {
            ulong value = 0;
            ulong mul = 1;
            for (int i = 0; i < byteCount; i++) {
                value += mul * ReadByte();
                mul *= 256;
            }
            return value;
        }

        private string ReadUtf8(int byteLength) {
            byte[] bytes = ReadBytes(byteLength);
            // Not Encoding.GetString(byte[]) - Silverlight only has the (byte[], int, int)
            // overload, and this file compiles into the WP8.1 target via MapRender.Shared.
            return Encoding.UTF8.GetString(bytes, 0, bytes.Length);
        }

        private static long ToLong(object value) {
            if (value == null) return 0;
            return Convert.ToInt64(value);
        }
    }
}
