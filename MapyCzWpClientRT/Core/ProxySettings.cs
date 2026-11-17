using System;
using Windows.Storage;

namespace MapyCzWpClientRT.Core
{
    /// <summary>
    /// Optional pass-through proxy for mapy.cz/mapy.com GETs - see tools/mapyczproxy/index.php in
    /// this repo for the server side and the full "why" writeup.
    ///
    /// Short version: vectmap.mapy.cz (vector tiles, terrain, raster backgrounds) has an RSA cert
    /// and accepts only ECDHE-RSA AEAD cipher suites, which Windows 8.1-era schannel does not
    /// offer for RSA certificates - so this phone physically cannot complete a TLS handshake with
    /// it (ERROR_INTERNET_CANNOT_CONNECT, 0x80072EFD), and it has no plaintext port either. Every
    /// other mapy host uses the *.mapy.cz ECDSA wildcard and works fine. Pointing this at a server
    /// that CAN reach vectmap fixes it without touching anything else.
    ///
    /// Empty (the default) means "no proxy, connect directly" - so a device that can reach
    /// vectmap on its own, or a future OS that can, needs no configuration at all and this whole
    /// mechanism stays inert.
    ///
    /// Same ApplicationData.LocalSettings shape as this folder's other preferences (see
    /// TileScaleSettings' doc comment for why that's the right seam), with one addition: the
    /// value is cached in memory because Apply() runs on EVERY tile fetch, and hitting
    /// LocalSettings per request would be needless overhead on the hot path.
    /// </summary>
    public static class ProxySettings
    {
        private const string Key = "TileProxyBaseUrl";

        private static readonly object _lock = new object();
        private static string _cached;
        private static bool _loaded;

        /// <summary>The configured proxy base URL, or "" when direct connection is wanted.</summary>
        public static string Load()
        {
            lock (_lock)
            {
                if (_loaded) return _cached;
                _loaded = true;
                object stored;
                _cached = ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out stored) && stored is string
                    ? ((string)stored).Trim()
                    : "";
                return _cached;
            }
        }

        // ---- the built-in TLS switch (proxy vs. BouncyCastle) ----
        private const string BuiltInTlsKey = "BuiltInTls";
        private static bool? _builtInTls;

        /// <summary>True = vectmap tiles are fetched directly through the app's own TLS (Platform/BuiltInTls.cs, BouncyCastle) instead of the proxy.
        /// Off by default.</summary>
        public static bool LoadBuiltInTls()
        {
            lock (_lock)
            {
                if (_builtInTls.HasValue) return _builtInTls.Value;
                object stored;
                // On unless the user switched it off: the phone cannot reach vectmap.mapy.cz without it (or a proxy).
                _builtInTls = !(ApplicationData.Current.LocalSettings.Values.TryGetValue(BuiltInTlsKey, out stored) && stored is bool && !(bool)stored);
                return _builtInTls.Value;
            }
        }

        public static void SaveBuiltInTls(bool on)
        {
            lock (_lock)
            {
                ApplicationData.Current.LocalSettings.Values[BuiltInTlsKey] = on;
                _builtInTls = on;
            }
        }

        public static void Save(string baseUrl)
        {
            string value = (baseUrl ?? "").Trim();
            lock (_lock)
            {
                ApplicationData.Current.LocalSettings.Values[Key] = value;
                _cached = value;
                _loaded = true;
            }
        }

        /// <summary>Rewrites an upstream URL to go through the configured proxy, or returns it
        /// unchanged when no proxy is set (or when the URL isn't a mapy host - the proxy only
        /// whitelists those, so sending it anything else would just earn a 403).
        ///
        /// Contract matches the PHP: <c>{base}?url={urlencoded absolute url}</c>. A base that
        /// already carries a query string gets "&amp;url=" instead, so a proxy deployed at
        /// something like ".../proxy.php?token=abc" still works.</summary>
        public static string Apply(string upstreamUrl)
        {
            string baseUrl = Load();
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(upstreamUrl)) return upstreamUrl;
            if (!IsMapyHost(upstreamUrl)) return upstreamUrl;

            string separator = baseUrl.IndexOf('?') >= 0 ? "&" : "?";
            return baseUrl + separator + "url=" + Uri.EscapeDataString(upstreamUrl);
        }

        /// <summary>Matches the PHP's own host whitelist. Deliberately parsed as a Uri and
        /// suffix-matched on a dot boundary rather than substring-searched: "evil-mapy.cz.
        /// attacker.com" contains "mapy.cz" but is not a mapy host, and this must agree with the
        /// server's stricter check or we'd just be generating requests it rejects.
        ///
        /// sdn.cz (the d34-a/d48-a-style media CDN behind PlacePage's photo AND search result
        /// icons) is deliberately NOT in this list - a real device confirmed its images load
        /// fine directly, and a direct openssl/curl check found no TLS or access difference from
        /// vectmap.mapy.cz's actually-broken cert (same wildcard cert, same GCM-only cipher
        /// policy, plain 200 OK with no auth) - so whatever WAS breaking on vectmap isn't a
        /// generic "RSA+GCM-only fails on WP8.1" rule after all. Don't re-add sdn.cz here without
        /// new on-device evidence that it's actually needed.</summary>
        private static bool IsMapyHost(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            string host = uri.Host.ToLowerInvariant().TrimEnd('.');
            return host == "mapy.cz" || host.EndsWith(".mapy.cz", StringComparison.Ordinal)
                || host == "mapy.com" || host.EndsWith(".mapy.com", StringComparison.Ordinal);
        }
    }
}
