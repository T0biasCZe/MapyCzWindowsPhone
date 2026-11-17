using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Crypto.Tls;
using Org.BouncyCastle.Security;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Certificates;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// Our own TLS for hosts the phone's schannel cannot talk to (vectmap.mapy.cz: RSA certificate, AEAD-only cipher suites - see Core/ProxySettings.cs): a plain
    /// StreamSocket carries the bytes, BouncyCastle's TlsClientProtocol does the handshake and the encryption (TLS 1.2, ECDHE-RSA + AES-GCM), and a minimal
    /// HTTP/1.1 client on top fetches one URL at a time. Idle connections are kept and reused, so the handshake is paid once per connection, not once per tile.
    ///
    /// The server certificate is checked for validity period and host name here, and its chain is validated against the phone's own trust store
    /// (Certificate.BuildChainAsync); if that API is unavailable the chain check is skipped and the status text says so.
    ///
    /// Everything is synchronous and meant for background threads (like the rest of MapyHttpClient). A failure to get ANY response returns false from
    /// <see cref="TryGet"/>, so the caller can fall back to the proxy / the system stack.
    /// </summary>
    public static class BuiltInTls
    {
        private const int Port = 443;
        private const int ConnectTimeoutMs = 10000, HandshakeTimeoutMs = 20000, RequestTimeoutMs = 30000;
        private const int MaxIdle = 6, MaxParallel = 6, IdleSeconds = 100;
        private const int MaxBody = 32 * 1024 * 1024;

        private static readonly object _lock = new object();
        private static readonly Stack<Conn> _idle = new Stack<Conn>();
        private static readonly SemaphoreSlim _gate = new SemaphoreSlim(MaxParallel);
        private static readonly HashSet<string> _trustedLeaves = new HashSet<string>();
        private static SecureRandom _random;

        // ---- what the Settings page shows ----
        private static int _requests, _handshakes, _failures, _reused;
        private static string _lastError = "", _protocol = "", _chain = "";

        /// <summary>Count, mean, extremes and the latest of one measured quantity.</summary>
        private sealed class Stat
        {
            public int N; public double Sum, Min = double.MaxValue, Max, Last;
            public void Add(double v) { N++; Sum += v; if (v < Min) Min = v; if (v > Max) Max = v; Last = v; }
            public string Show(string unit, string format)
            {
                if (N == 0) return "-";
                return Format(Sum / N, format) + " " + unit + "  (min " + Format(Min, format) + ", max " + Format(Max, format) + ", last " + Format(Last, format) + ", n " + N + ")";
            }
            private static string Format(double v, string format) { return v.ToString(format, System.Globalization.CultureInfo.InvariantCulture); }
        }

        // all in ms unless stated: the TCP connect, the TLS handshake, the wait for the first byte of the answer, the transfer of the body, the whole request;
        // the body size (KB) and the transfer rate (KB/s, bodies over 4 KB only, per request - parallel requests share the line)
        private static int _resumed;
        private static Stat _queuedMs = new Stat(), _tlsResumedMs = new Stat();
        private static Stat _tcpMs = new Stat(), _tlsMs = new Stat(), _firstByteMs = new Stat(), _bodyMs = new Stat(), _requestMs = new Stat(), _sizeKb = new Stat(), _rateKbs = new Stat();
        private static double _totalBytes;
        private static int _inFlight, _maxInFlight;                 // requests being served right now / at most at the same time
        private static long _reportAtTicks = Environment.TickCount;
        private const int ReportEveryRequests = 25, ReportEverySeconds = 15;
        private static DateTime _firstRequestUtc, _lastRequestUtc;

        public static void ResetStats()
        {
            lock (_lock)
            {
                _requests = _handshakes = _failures = _reused = _resumed = 0;
                _lastError = "";
                _queuedMs = new Stat(); _tlsResumedMs = new Stat();
                _tcpMs = new Stat(); _tlsMs = new Stat(); _firstByteMs = new Stat(); _bodyMs = new Stat(); _requestMs = new Stat(); _sizeKb = new Stat(); _rateKbs = new Stat();
                _totalBytes = 0; _firstRequestUtc = _lastRequestUtc = default(DateTime);
                _maxInFlight = _inFlight;
            }
        }

        public static string StatusText
        {
            get
            {
                lock (_lock)
                {
                    string overall = "-";
                    if (_requests > 1)
                    {
                        double seconds = (_lastRequestUtc - _firstRequestUtc).TotalSeconds;
                        if (seconds > 0.5) overall = (_requests / seconds).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " requests/s, "
                            + (_totalBytes / 1024.0 / seconds).ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " KB/s (first to last request, idle gaps included)";
                    }
                    return "requests " + _requests + " (on a reused connection " + _reused + "), handshakes " + _handshakes + " (resumed " + _resumed + "), failures " + _failures
                        + "\nparallel: " + _inFlight + " now, " + _maxInFlight + " at most (limit " + MaxParallel + "), idle connections kept " + _idle.Count
                        + "\nwait for a handshake slot (max " + MaxHandshakes + " at once): " + _queuedMs.Show("ms", "F0")
                        + "\nTCP connect: " + _tcpMs.Show("ms", "F0")
                        + "\nTLS handshake, full: " + _tlsMs.Show("ms", "F0")
                        + "\nTLS handshake, resumed: " + _tlsResumedMs.Show("ms", "F0")
                        + "\nfirst byte: " + _firstByteMs.Show("ms", "F0")
                        + "\nbody transfer: " + _bodyMs.Show("ms", "F0")
                        + "\nwhole request: " + _requestMs.Show("ms", "F0")
                        + "\nbody size: " + _sizeKb.Show("KB", "F1")
                        + "\nrate per request: " + _rateKbs.Show("KB/s", "F0")
                        + "\noverall: " + overall
                        + (_handshakes > 0 ? "\n" + _protocol : "")
                        + (_chain.Length > 0 ? "\nchain: " + _chain : "")
                        + (_lastError.Length > 0 ? "\nlast error: " + _lastError : "");
                }
            }
        }

        /// <summary>Only the host schannel cannot reach goes through here; every other host keeps using the system stack.</summary>
        public static bool Handles(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            return uri.Scheme == "https" && uri.Host.Equals("vectmap.mapy.cz", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when a complete HTTP response arrived (<paramref name="status"/> is its status, <paramref name="body"/> the payload, null unless 2xx);
        /// false when nothing usable did (no connection, handshake or certificate refused, timeout) - then the caller should try another way.
        /// </summary>
        public static bool TryGet(string url, out byte[] body, out int status)
        {
            body = null; status = 0;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            string host = uri.Host, path = uri.PathAndQuery;

            _gate.Wait();
            lock (_lock) { _inFlight++; if (_inFlight > _maxInFlight) _maxInFlight = _inFlight; }
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    Conn conn = attempt == 0 ? TakeIdle() : null;
                    bool fresh = conn == null;
                    try
                    {
                        if (fresh) conn = Open(host);
                        Conn c = conn;
                        var requestClock = System.Diagnostics.Stopwatch.StartNew();
                        Response r = Timed(() => Execute(c, host, path), RequestTimeoutMs, c);
                        double requestMs = requestClock.Elapsed.TotalMilliseconds;
                        lock (_lock)
                        {
                            _requests++; if (!fresh) _reused++;
                            DateTime now = DateTime.UtcNow;
                            if (_firstRequestUtc == default(DateTime)) _firstRequestUtc = now - TimeSpan.FromMilliseconds(requestMs);
                            _lastRequestUtc = now;
                            int size = r.Body != null ? r.Body.Length : 0;
                            _totalBytes += size;
                            double bodyMs = Math.Max(0.0, requestMs - c.HeadersMs);
                            _firstByteMs.Add(c.FirstByteMs); _bodyMs.Add(bodyMs); _requestMs.Add(requestMs); _sizeKb.Add(size / 1024.0);
                            if (size > 4096 && bodyMs >= 1.0) _rateKbs.Add(size / 1024.0 / (bodyMs / 1000.0));
                        }
                        System.Diagnostics.Debug.WriteLine("[BuiltInTls] GET " + path + " -> " + r.Status + ", " + (r.Body != null ? r.Body.Length : 0) + " B, first byte " + c.FirstByteMs.ToString("F0") + " ms, body " + Math.Max(0.0, requestMs - c.HeadersMs).ToString("F0") + " ms, " + (fresh ? "new connection" : "reused"));
                        ReportIfDue();
                        if (r.KeepAlive && !conn.Dead) Return(conn); else conn.Dispose();
                        status = r.Status;
                        body = r.Status >= 200 && r.Status < 300 ? r.Body : null;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        if (conn != null) conn.Dispose();
                        Exception inner = Unwrap(ex);
                        if (!fresh && attempt == 0) continue;   // an idle connection the server had closed: once more on a new one
                        lock (_lock) { _failures++; _lastError = inner.GetType().Name + ": " + inner.Message; }
                        System.Diagnostics.Debug.WriteLine("[BuiltInTls] " + url + " - " + inner);
                        if (_failures <= 5) CrashLog.Write("BuiltInTls " + url, inner);
                        return false;
                    }
                }
                return false;
            }
            finally { lock (_lock) { _inFlight--; } _gate.Release(); }
        }

        /// <summary>Every <see cref="ReportEveryRequests"/> requests, or <see cref="ReportEverySeconds"/> seconds after the last report, whichever comes first,
        /// the whole statistics go to the debug output (Visual Studio's Output window) as one block, ready to be copied.</summary>
        private static void ReportIfDue()
        {
            bool due;
            lock (_lock)
            {
                long now = Environment.TickCount;
                due = _requests % ReportEveryRequests == 0 || now - _reportAtTicks >= ReportEverySeconds * 1000L;
                if (due) _reportAtTicks = now;
            }
            if (due) System.Diagnostics.Debug.WriteLine("[BuiltInTls] ---- statistics ----\n" + StatusText + "\n[BuiltInTls] --------------------");
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // connections

        private sealed class Conn : IDisposable
        {
            public StreamSocket Socket;
            public TlsClientProtocol Protocol;
            public Stream Io;
            public byte[] Buf = new byte[16384];
            public int Pos, Len;
            public DateTime LastUsed = DateTime.UtcNow;
            public bool Dead;
            public double FirstByteMs, HeadersMs;       // of the last request: until the status line, until the end of the headers

            public int ReadByte()
            {
                if (Pos >= Len)
                {
                    Len = Io.Read(Buf, 0, Buf.Length); Pos = 0;
                    if (Len <= 0) { Len = 0; return -1; }
                }
                return Buf[Pos++];
            }

            public int Read(byte[] dst, int offset, int count)
            {
                if (Pos < Len)
                {
                    int n = Math.Min(count, Len - Pos);
                    Buffer.BlockCopy(Buf, Pos, dst, offset, n); Pos += n;
                    return n;
                }
                int got = Io.Read(dst, offset, count);
                return got < 0 ? 0 : got;
            }

            public void Dispose()
            {
                Dead = true;
                try { if (Protocol != null) Protocol.Close(); } catch { }
                try { if (Socket != null) Socket.Dispose(); } catch { }
                Protocol = null; Socket = null;
            }
        }

        private static Conn TakeIdle()
        {
            lock (_lock)
            {
                while (_idle.Count > 0)
                {
                    Conn c = _idle.Pop();
                    if (!c.Dead && (DateTime.UtcNow - c.LastUsed).TotalSeconds < IdleSeconds) return c;
                    c.Dispose();
                }
            }
            return null;
        }

        private static void Return(Conn c)
        {
            c.LastUsed = DateTime.UtcNow;
            lock (_lock)
            {
                if (_idle.Count < MaxIdle) { _idle.Push(c); return; }
            }
            c.Dispose();
        }

        private static SecureRandom Random()
        {
            lock (_lock)
            {
                if (_random == null)
                {
                    // The device's own random source as the seed (the portable build's default seeding is only clock-based).
                    var generator = new DigestRandomGenerator(new Sha256Digest());
                    byte[] seed;
                    CryptographicBuffer.CopyToByteArray(CryptographicBuffer.GenerateRandom(64), out seed);
                    generator.AddSeedMaterial(seed);
                    _random = new SecureRandom(generator);
                }
                return _random;
            }
        }

        /// <summary>At most this many connections are being opened at once. A full handshake is seconds of CPU on the phone, and six of them side by
        /// side on two cores (with the map rendering too) all finish late together; two at a time get the first connection up early.</summary>
        private const int MaxHandshakes = 2;
        private static readonly SemaphoreSlim _handshakeGate = new SemaphoreSlim(MaxHandshakes);

        /// <summary>The last session the server agreed to, offered again by every new connection: the server then skips the key exchange and the
        /// certificate (an abbreviated handshake, one round trip and almost no CPU). Kept in memory only, until the app ends.</summary>
        private static TlsSession _session;

        private static Conn Open(string host)
        {
            var queued = System.Diagnostics.Stopwatch.StartNew();
            _handshakeGate.Wait();
            try { return OpenNow(host, queued.Elapsed.TotalMilliseconds); }
            finally { _handshakeGate.Release(); }
        }

        private static Conn OpenNow(string host, double queuedMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var conn = new Conn();
            try
            {
                conn.Socket = new StreamSocket();
                conn.Socket.Control.NoDelay = true;
                using (var cts = new CancellationTokenSource(ConnectTimeoutMs))
                    conn.Socket.ConnectAsync(new HostName(host), Port.ToString(), SocketProtectionLevel.PlainSocket).AsTask(cts.Token).Wait();
                double tcpMs = sw.Elapsed.TotalMilliseconds;

                Stream input = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(conn.Socket.InputStream, 0);
                Stream output = System.IO.WindowsRuntimeStreamExtensions.AsStreamForWrite(conn.Socket.OutputStream, 0);
                var protocol = new TlsClientProtocol(input, output, Random());
                conn.Protocol = protocol;
                TlsSession offered;
                lock (_lock) offered = _session != null && _session.IsResumable ? _session : null;
                var client = new VectTlsClient(host, offered);
                Timed(() => { protocol.Connect(client); return true; }, HandshakeTimeoutMs, conn);
                conn.Io = protocol.Stream;

                double tlsMs = sw.Elapsed.TotalMilliseconds - tcpMs;
                lock (_lock)
                {
                    _handshakes++;
                    _tcpMs.Add(tcpMs);
                    _queuedMs.Add(queuedMs);
                    if (client.Resumed) { _resumed++; _tlsResumedMs.Add(tlsMs); }
                    else _tlsMs.Add(tlsMs);
                    if (client.NewSession != null && client.NewSession.IsResumable) _session = client.NewSession;
                    _protocol = client.Negotiated;
                }
                System.Diagnostics.Debug.WriteLine("[BuiltInTls] new connection to " + host + ": waited " + queuedMs.ToString("F0") + " ms for a handshake slot, TCP " + tcpMs.ToString("F0")
                    + " ms, TLS " + tlsMs.ToString("F0") + " ms (" + (client.Resumed ? "resumed session" : offered != null ? "full - the server refused the offered session" : "full") + "), " + client.Negotiated);
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        /// <summary>Runs a blocking call with a time limit; on timeout the connection is torn down, which makes the stuck read throw.</summary>
        /// <summary>Runs a blocking call (a handshake, a request) on a HIGH-priority pool thread: it is mostly decryption and key arithmetic, and with
        /// the map rendering on both cores at normal priority it was starved for seconds (a 20 KB body taking 5.8 s, handshakes 3-10 s instead of 0.3 s).</summary>
        private static Task<T> RunHigh<T>(Func<T> work)
        {
            var done = new TaskCompletionSource<T>();
            try
            {
                var ignored = Windows.System.Threading.ThreadPool.RunAsync(
                    delegate { try { done.SetResult(work()); } catch (Exception ex) { done.SetException(ex); } },
                    Windows.System.Threading.WorkItemPriority.Normal);
            }
            catch (Exception)
            {
                return Task.Run(work);      // the priority pool is not available: an ordinary thread
            }
            return done.Task;
        }

        private static T Timed<T>(Func<T> work, int ms, Conn conn)
        {
            Task<T> task = RunHigh(work);
            if (!task.Wait(ms))
            {
                conn.Dispose();
                task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException("no answer in " + ms + " ms");
            }
            return task.Result;     // rethrows as AggregateException, unwrapped by the caller
        }

        private static Exception Unwrap(Exception ex)
        {
            var agg = ex as AggregateException;
            while (agg != null && agg.InnerExceptions.Count > 0) { ex = agg.InnerExceptions[0]; agg = ex as AggregateException; }
            return ex;
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // HTTP/1.1

        private sealed class Response { public int Status; public byte[] Body; public bool KeepAlive; }

        private static Response Execute(Conn c, string host, string path)
        {
            byte[] request = Encoding.UTF8.GetBytes(
                "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: MapyCzWpClientRT/1.0\r\nAccept: */*\r\nAccept-Encoding: identity\r\nConnection: keep-alive\r\n\r\n");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            c.Io.Write(request, 0, request.Length);
            c.Io.Flush();

            string line = ReadLine(c);
            c.FirstByteMs = clock.Elapsed.TotalMilliseconds;
            if (line == null) throw new IOException("connection closed before the response");
            string[] parts = line.Split(' ');
            int status;
            if (parts.Length < 2 || !int.TryParse(parts[1], out status)) throw new IOException("bad status line: " + line);

            long contentLength = -1;
            bool chunked = false, close = parts[0] == "HTTP/1.0";
            string encoding = "";
            while (true)
            {
                string header = ReadLine(c);
                if (header == null) throw new IOException("connection closed in the headers");
                if (header.Length == 0) { c.HeadersMs = clock.Elapsed.TotalMilliseconds; break; }
                int colon = header.IndexOf(':');
                if (colon <= 0) continue;
                string name = header.Substring(0, colon).Trim().ToLowerInvariant(), value = header.Substring(colon + 1).Trim();
                if (name == "content-length") { long l; if (long.TryParse(value, out l)) contentLength = l; }
                else if (name == "transfer-encoding") chunked = value.ToLowerInvariant().Contains("chunked");
                else if (name == "connection") { string v = value.ToLowerInvariant(); if (v.Contains("close")) close = true; else if (v.Contains("keep-alive")) close = false; }
                else if (name == "content-encoding") encoding = value.ToLowerInvariant();
            }
            if (encoding.Length > 0 && encoding != "identity") throw new IOException("unsupported content-encoding " + encoding);

            var r = new Response { Status = status };
            if (status == 204 || status == 304 || (status >= 100 && status < 200)) { r.Body = new byte[0]; r.KeepAlive = !close; return r; }

            if (chunked)
            {
                var ms = new MemoryStream();
                while (true)
                {
                    string sizeLine = ReadLine(c);
                    if (sizeLine == null) throw new IOException("connection closed in a chunk header");
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    int size = Convert.ToInt32(sizeLine.Trim(), 16);
                    if (size == 0) break;
                    if (ms.Length + size > MaxBody) throw new IOException("response too large");
                    CopyExactly(c, ms, size);
                    ReadLine(c);                                    // the CRLF after the chunk
                }
                while (true) { string trailer = ReadLine(c); if (trailer == null || trailer.Length == 0) break; }
                r.Body = ms.ToArray(); r.KeepAlive = !close;
            }
            else if (contentLength >= 0)
            {
                if (contentLength > MaxBody) throw new IOException("response too large");
                var body = new byte[contentLength];
                int got = 0;
                while (got < body.Length)
                {
                    int n = c.Read(body, got, body.Length - got);
                    if (n <= 0) throw new IOException("connection closed in the body (" + got + "/" + body.Length + ")");
                    got += n;
                }
                r.Body = body; r.KeepAlive = !close;
            }
            else
            {
                var ms = new MemoryStream();
                var buf = new byte[16384];
                int n;
                while ((n = c.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > MaxBody) throw new IOException("response too large");
                }
                r.Body = ms.ToArray(); r.KeepAlive = false;
            }
            return r;
        }

        private static void CopyExactly(Conn c, Stream dst, int count)
        {
            var buf = new byte[Math.Min(count, 16384)];
            while (count > 0)
            {
                int n = c.Read(buf, 0, Math.Min(buf.Length, count));
                if (n <= 0) throw new IOException("connection closed in a chunk");
                dst.Write(buf, 0, n);
                count -= n;
            }
        }

        /// <summary>One line up to CRLF (without it); null at the end of the stream.</summary>
        private static string ReadLine(Conn c)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b = c.ReadByte();
                if (b < 0) return sb.Length == 0 ? null : sb.ToString();
                if (b == '\n') break;
                if (b != '\r') sb.Append((char)b);
                if (sb.Length > 16384) throw new IOException("header line too long");
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // TLS client

        private sealed class VectTlsClient : DefaultTlsClient
        {
            private readonly string _host;
            private ProtocolVersion _version;
            private int _suite;

            private readonly TlsSession _offered;

            public VectTlsClient(string host, TlsSession offered) { _host = host; _offered = offered; }

            /// <summary>The server took the offered session: an abbreviated handshake, no key exchange, no certificate.</summary>
            public bool Resumed { get; private set; }
            /// <summary>The session this handshake ended with (to be offered by the next connection).</summary>
            public TlsSession NewSession { get; private set; }

            public override TlsSession GetSessionToResume() { return _offered; }

            public override void NotifySessionID(byte[] sessionID)
            {
                base.NotifySessionID(sessionID);
                Resumed = _offered != null && sessionID != null && sessionID.Length > 0
                    && Org.BouncyCastle.Utilities.Arrays.AreEqual(sessionID, _offered.SessionID);
            }

            public override void NotifyHandshakeComplete()
            {
                base.NotifyHandshakeComplete();
                NewSession = mContext.ResumableSession;
            }

            public string Negotiated
            {
                get { return (_version != null ? _version.ToString() : "?") + " suite 0x" + _suite.ToString("X4"); }
            }

            public override ProtocolVersion MinimumVersion { get { return ProtocolVersion.TLSv12; } }

            public override int[] GetCipherSuites()
            {
                return new int[]
                {
                    CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                    CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                    CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                    CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
                    CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256,
                    CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA,
                };
            }

            public override IDictionary GetClientExtensions()
            {
                IDictionary extensions = TlsExtensionsUtilities.EnsureExtensionsInitialised(base.GetClientExtensions());
                var names = new List<object> { new ServerName(NameType.host_name, _host) };
                TlsExtensionsUtilities.AddServerNameExtension(extensions, new ServerNameList(names));
                return extensions;
            }

            public override void NotifyServerVersion(ProtocolVersion serverVersion)
            {
                base.NotifyServerVersion(serverVersion);
                _version = serverVersion;
            }

            public override void NotifySelectedCipherSuite(int selectedCipherSuite)
            {
                base.NotifySelectedCipherSuite(selectedCipherSuite);
                _suite = selectedCipherSuite;
            }

            public override TlsAuthentication GetAuthentication() { return new Authentication(_host); }
        }

        private sealed class Authentication : TlsAuthentication
        {
            private readonly string _host;
            public Authentication(string host) { _host = host; }

            public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest) { return null; }

            public void NotifyServerCertificate(Org.BouncyCastle.Crypto.Tls.Certificate serverCertificate)
            {
                X509CertificateStructure[] chain = serverCertificate.GetCertificateList();
                if (chain == null || chain.Length == 0) throw new TlsFatalAlert(AlertDescription.bad_certificate);

                var leaf = new Org.BouncyCastle.X509.X509Certificate(chain[0]);
                try { leaf.CheckValidity(); }
                catch (Exception ex) { Fail("certificate not valid now: " + ex.Message); }
                if (!HostMatches(leaf, _host)) Fail("certificate is not for " + _host);

                byte[] der = chain[0].GetEncoded();
                var sha = new Sha256Digest();
                sha.BlockUpdate(der, 0, der.Length);
                var hash = new byte[sha.GetDigestSize()];
                sha.DoFinal(hash, 0);
                string thumb = Convert.ToBase64String(hash);
                lock (_lock) { if (_trustedLeaves.Contains(thumb)) return; }

                string verdict = ValidateChain(chain);
                lock (_lock) { _chain = verdict; }
                if (verdict != "trusted" && !verdict.StartsWith("not checked")) Fail("chain: " + verdict);
                lock (_lock) { _trustedLeaves.Add(thumb); }
            }

            private static void Fail(string message)
            {
                lock (_lock) { _lastError = message; }
                throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }

            /// <summary>Builds the chain with the phone's own certificate store and asks it whether it is trusted.</summary>
            private static string ValidateChain(X509CertificateStructure[] chain)
            {
                try
                {
                    var leaf = new Windows.Security.Cryptography.Certificates.Certificate(CryptographicBuffer.CreateFromByteArray(chain[0].GetEncoded()));
                    var intermediates = new List<Windows.Security.Cryptography.Certificates.Certificate>();
                    for (int i = 1; i < chain.Length; i++)
                        intermediates.Add(new Windows.Security.Cryptography.Certificates.Certificate(CryptographicBuffer.CreateFromByteArray(chain[i].GetEncoded())));
                    CertificateChain built = leaf.BuildChainAsync(intermediates).AsTask().Result;
                    ChainValidationResult result = built.Validate();
                    if (result == ChainValidationResult.Success || result == ChainValidationResult.RevocationInformationMissing
                        || result == ChainValidationResult.RevocationFailure) return "trusted";
                    return result.ToString();
                }
                catch (Exception ex)
                {
                    return "not checked (" + Unwrap(ex).GetType().Name + ")";
                }
            }

            private static bool HostMatches(Org.BouncyCastle.X509.X509Certificate cert, string host)
            {
                ICollection names = cert.GetSubjectAlternativeNames();
                if (names == null) return false;
                foreach (object o in names)
                {
                    IList item = o as IList;
                    if (item == null || item.Count < 2) continue;
                    if (Convert.ToInt32(item[0]) != 2) continue;            // dNSName
                    string pattern = item[1] as string;
                    if (pattern != null && NameMatches(pattern.ToLowerInvariant(), host.ToLowerInvariant())) return true;
                }
                return false;
            }

            private static bool NameMatches(string pattern, string host)
            {
                if (pattern == host) return true;
                if (!pattern.StartsWith("*.")) return false;
                int dot = host.IndexOf('.');
                return dot > 0 && host.Substring(dot) == pattern.Substring(1);      // the wildcard covers exactly one label
            }
        }
    }
}
