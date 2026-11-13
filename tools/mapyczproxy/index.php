<?php
/**
 * mapy.cz / mapy.com pass-through proxy for MapyCzWpClientRT (Windows Phone 8.1).
 *
 * WHY THIS EXISTS
 * ---------------
 * vectmap.mapy.cz (the vector-tile / terrain / raster-background host) presents an RSA
 * certificate and, under TLS 1.2, accepts ONLY these cipher suites:
 *     ECDHE-RSA-AES128-GCM-SHA256, ECDHE-RSA-AES256-GCM-SHA384, ECDHE-RSA-CHACHA20-POLY1305
 * Windows 8.1-era schannel offers ECDHE with CBC only for RSA certificates (its AES-GCM suites
 * are ECDHE_ECDSA / DHE_RSA / static-RSA), so the phone and that host share no cipher and the
 * connection never establishes - the app sees ERROR_INTERNET_CANNOT_CONNECT (0x80072EFD).
 * vectmap also has no plaintext port 80 (it times out), so there is no http:// fallback.
 *
 * Every OTHER mapy host (mapy.com, api.mapy.com, mapy.cz, mapserver.mapy.cz) uses the shared
 * *.mapy.cz ECDSA wildcard and works fine from the phone - so the fix is simply to fetch the
 * unreachable host from a server that CAN reach it, and re-serve the bytes over a connection the
 * phone can actually make.
 *
 * CONTRACT
 * --------
 *     GET <this script>?url=<urlencoded absolute URL>
 * e.g. ?url=https%3A%2F%2Fvectmap.mapy.cz%2Fwasm%2Ftiles%2F19%2F16-36063-22253.br4
 *
 * Responds with the upstream bytes and Content-Type, or a plain-text error with a matching
 * status code. Binary-safe (tiles are application/barrel-data, terrain/raster are image/png).
 *
 * SECURITY
 * --------
 * This is a CLOSED proxy: the host is parsed with parse_url and matched against an explicit
 * suffix whitelist, so it can only ever fetch mapy.cz / mapy.com. It deliberately does NOT
 * substring-match the URL - "https://evil-mapy.cz.attacker.com/" contains "mapy.cz" but its real
 * host is attacker.com, and a naive strpos() check would happily proxy it, turning this into an
 * open relay. Redirects are NOT followed for the same reason (an upstream 302 could otherwise
 * point anywhere).
 */

// ---------------------------------------------------------------------------------------------
// Config
// ---------------------------------------------------------------------------------------------

/** Only these host suffixes may be fetched. Exact host, or any subdomain of them. */
const ALLOWED_HOST_SUFFIXES = ['mapy.cz', 'mapy.com'];

/** Seconds to keep a cached copy. Upstream itself sends Cache-Control: max-age=604800 (7 days)
 *  for tiles/terrain, so this mirrors that. Set to 0 to disable caching entirely. */
const CACHE_TTL_SECONDS = 604800;

/** Where to keep cached files. Must be writable by the web server. Caching silently disables
 *  itself if this can't be created/written - the proxy still works, just without a cache. */
const CACHE_DIR = __DIR__ . '/cache';

/** Upstream request timeouts, seconds. */
const CONNECT_TIMEOUT = 10;
const TOTAL_TIMEOUT   = 30;

// ---------------------------------------------------------------------------------------------

function fail(int $status, string $message): void {
    http_response_code($status);
    header('Content-Type: text/plain; charset=utf-8');
    header('Cache-Control: no-store');
    echo $message . "\n";
    exit;
}

/**
 * True if $host is exactly an allowed host, or a subdomain of one.
 * Suffix-matched on a dot boundary specifically so "evil-mapy.cz.attacker.com" cannot pass.
 */
function host_allowed(string $host): bool {
    $host = strtolower(rtrim($host, '.'));
    foreach (ALLOWED_HOST_SUFFIXES as $allowed) {
        if ($host === $allowed) return true;
        if (substr($host, -(strlen($allowed) + 1)) === '.' . $allowed) return true;
    }
    return false;
}

// --- validate the request -----------------------------------------------------------------

$url = isset($_GET['url']) ? (string)$_GET['url'] : '';
if ($url === '') {
    fail(400, 'Missing ?url= parameter.');
}
if (strlen($url) > 2048) {
    fail(414, 'URL too long.');
}

$parts = parse_url($url);
if ($parts === false || empty($parts['scheme']) || empty($parts['host'])) {
    fail(400, 'Malformed URL.');
}
$scheme = strtolower($parts['scheme']);
if ($scheme !== 'http' && $scheme !== 'https') {
    fail(400, 'Only http/https URLs are allowed.');
}
if (!host_allowed($parts['host'])) {
    fail(403, 'Host not allowed: ' . $parts['host']);
}

// --- cache lookup -------------------------------------------------------------------------

$cacheEnabled = CACHE_TTL_SECONDS > 0;
$cacheFile = null;
$metaFile  = null;

if ($cacheEnabled) {
    if (!is_dir(CACHE_DIR)) {
        @mkdir(CACHE_DIR, 0775, true);
    }
    if (is_dir(CACHE_DIR) && is_writable(CACHE_DIR)) {
        $key = sha1($url);
        $cacheFile = CACHE_DIR . '/' . $key . '.bin';
        $metaFile  = CACHE_DIR . '/' . $key . '.type';
    } else {
        $cacheEnabled = false; // not fatal - just serve uncached
    }
}

if ($cacheEnabled && is_file($cacheFile) && (time() - filemtime($cacheFile)) < CACHE_TTL_SECONDS) {
    $contentType = is_file($metaFile) ? trim((string)file_get_contents($metaFile)) : 'application/octet-stream';
    header('Content-Type: ' . $contentType);
    header('Content-Length: ' . filesize($cacheFile));
    header('Cache-Control: public, max-age=' . CACHE_TTL_SECONDS);
    header('X-Proxy-Cache: HIT');
    readfile($cacheFile);
    exit;
}

// --- fetch upstream -----------------------------------------------------------------------

$ch = curl_init($url);
curl_setopt_array($ch, [
    CURLOPT_RETURNTRANSFER => true,
    CURLOPT_FOLLOWLOCATION => false,   // see the SECURITY note at the top
    CURLOPT_CONNECTTIMEOUT => CONNECT_TIMEOUT,
    CURLOPT_TIMEOUT        => TOTAL_TIMEOUT,
    CURLOPT_SSL_VERIFYPEER => true,
    CURLOPT_SSL_VERIFYHOST => 2,
    // mapy.cz serves these to its own web client; sending a matching Referer/UA keeps us
    // indistinguishable from an ordinary browser fetch. vectmap does not currently require
    // either (verified anonymously), but it costs nothing to be well-behaved.
    CURLOPT_USERAGENT      => 'Mozilla/5.0 (compatible; MapyCzWpClientRT-proxy/1.0)',
    CURLOPT_REFERER        => 'https://mapy.com/',
    CURLOPT_ENCODING       => '',      // accept gzip/br and transparently decode
]);

$body = curl_exec($ch);
if ($body === false) {
    $err = curl_error($ch);
    curl_close($ch);
    fail(502, 'Upstream fetch failed: ' . $err);
}
$status      = (int)curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
$contentType = (string)curl_getinfo($ch, CURLINFO_CONTENT_TYPE);
curl_close($ch);

if ($status < 200 || $status >= 300) {
    fail($status ?: 502, 'Upstream returned HTTP ' . $status);
}
if ($contentType === '') {
    $contentType = 'application/octet-stream';
}

// --- store + serve ------------------------------------------------------------------------

if ($cacheEnabled) {
    // Write via a temp file + rename so a concurrent request can never read a half-written tile.
    $tmp = $cacheFile . '.' . getmypid() . '.tmp';
    if (@file_put_contents($tmp, $body) !== false) {
        @rename($tmp, $cacheFile);
        @file_put_contents($metaFile, $contentType);
    } else {
        @unlink($tmp);
    }
}

header('Content-Type: ' . $contentType);
header('Content-Length: ' . strlen($body));
header('Cache-Control: public, max-age=' . CACHE_TTL_SECONDS);
header('X-Proxy-Cache: MISS');
echo $body;
