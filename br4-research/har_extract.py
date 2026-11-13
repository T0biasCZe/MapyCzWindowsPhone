"""
Extract matching response bodies out of a Firefox "Save All As HAR" export.

Usage:
    python har_extract.py capture.har [output_dir]

output_dir defaults to ./har_extracted next to the .har file.

Why this exists instead of the Tampermonkey capture script: mapy.com's WASM
renderer is a multithreaded (SharedArrayBuffer/pthreads) Emscripten build, so
its tile fetches almost certainly happen inside a Web Worker, not on the main
page - invisible to a userscript patching window.fetch/XMLHttpRequest. The
DevTools Network panel captures at the browser level instead, so it sees
everything regardless of which JS context made the request.

How to produce the .har file:
    1. Open DevTools -> Network tab, check "Disable Cache".
    2. IMPORTANT: response bodies over ~1MB are truncated/omitted by default.
       Go to about:config and set devtools.netmonitor.responseBodyLimit to 0
       (unlimited) or a large number (e.g. 104857600) BEFORE capturing, or
       large hillshade PNGs / dense wasm/tiles responses may come back empty.
    3. Ctrl+F5 to reload with a clean cache, then pan/zoom around the area(s)
       you want tiles for.
    4. Right-click any request row -> "Save All As HAR" (Ulozit vse jako HAR).
"""

import sys
import os
import json
import base64


PATTERNS = [
    "vectmap.mapy.cz/wasm/tiles/terrain-v1/",
    "vectmap.mapy.cz/poi/online/v7/3/",
    "vectmap.mapy.cz/wasm/tiles/",   # catches any zoom; terrain-v1 also matches this
                                      # prefix but is already covered above, dedup is
                                      # harmless since we key by path anyway
    "vectmap.mapy.cz/wasm/styles/",  # background-common/background-base raster tiles
                                      # (e.g. .../wasm/styles/17/108/map/background-base/6-39-21)
                                      # - these exist at EVERY zoom, including 2-6 where
                                      # terrain-v1/hillshade has no source at all
]

# Response bodies here often have no file extension in the URL itself (e.g.
# ".../background-base/6-39-21" with nothing after the tile coords) - infer one
# from the HAR's recorded mimeType so the saved file is directly openable.
MIME_EXT = {
    "image/png": ".png",
    "image/webp": ".webp",
    "image/jpeg": ".jpg",
}


def should_capture(url):
    return any(p in url for p in PATTERNS)


def path_from_url(url, mime_type=None):
    # Strip scheme+host, keep the path (and make it filesystem-safe).
    idx = url.find("://")
    rest = url[idx + 3:] if idx != -1 else url
    slash = rest.find("/")
    path = rest[slash + 1:] if slash != -1 else rest
    path = path.split("?", 1)[0].split("#", 1)[0]
    path = path.replace("\\", "_")
    if "." not in os.path.basename(path) and mime_type in MIME_EXT:
        path += MIME_EXT[mime_type]
    return path


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(1)
    har_path = sys.argv[1]
    out_dir = sys.argv[2] if len(sys.argv) > 2 else os.path.join(
        os.path.dirname(os.path.abspath(har_path)), "har_extracted"
    )

    with open(har_path, "r", encoding="utf-8") as f:
        har = json.load(f)

    entries = har.get("log", {}).get("entries", [])
    print(f"{len(entries)} total requests in HAR")

    saved = 0
    skipped_no_body = 0
    skipped_not_matched = 0
    seen_paths = set()

    for entry in entries:
        req = entry.get("request", {})
        url = req.get("url", "")
        if not should_capture(url):
            skipped_not_matched += 1
            continue

        resp = entry.get("response", {})
        content = resp.get("content", {})
        text = content.get("text")
        if text is None:
            skipped_no_body += 1
            print(f"  ! no body captured (truncated/limit?) for: {url}")
            continue

        encoding = content.get("encoding", "")
        if encoding == "base64":
            data = base64.b64decode(text)
        else:
            # Shouldn't normally happen for our binary endpoints, but handle
            # it rather than silently writing garbage.
            data = text.encode("utf-8")

        rel_path = path_from_url(url, content.get("mimeType"))
        out_path = os.path.join(out_dir, rel_path)
        os.makedirs(os.path.dirname(out_path), exist_ok=True)

        # If we've already seen this exact path in this HAR (e.g. re-requested
        # after a pan/zoom), just overwrite with the latest - same as the
        # Tampermonkey script's Map-based dedup behavior.
        with open(out_path, "wb") as out_f:
            out_f.write(data)

        if rel_path not in seen_paths:
            saved += 1
            seen_paths.add(rel_path)
            print(f"  + {rel_path}  ({len(data)} bytes)")

    print()
    print(f"Saved {saved} unique files to {out_dir}")
    print(f"Skipped (no URL match): {skipped_not_matched}")
    if skipped_no_body:
        print(f"Skipped (matched URL but body missing/truncated): {skipped_no_body}")
        print("  -> raise devtools.netmonitor.responseBodyLimit in about:config and re-capture")


if __name__ == "__main__":
    main()
