using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MapRender.Platform;
using MapRender.Raster;

namespace MapyCzWpClientRT.Platform
{
    /// <summary>
    /// Remembers decoded images across tile renders. TileRenderer keeps decoded sprites only for the one render that asked for them, and decodes the
    /// base raster layer (one big PNG that serves a whole block of tiles) again for every tile; each decode is a WinRT BitmapDecoder round trip plus a
    /// per-pixel repack, so a neighbouring tile repeated identical work.
    ///
    /// Keyed by the REFERENCE of the encoded byte[]: RTTileStore hands out the same array while it holds it in its memory cache (sprites, raster tiles),
    /// so the same array means the same image. A store that returned a fresh array every time would simply never hit - harmless. Bounded by the
    /// decoded pixel count (least recently used leaves first), because a raster tile is far bigger than a sprite. Decoded images are only ever read
    /// (blits, pattern fills), so sharing them between the two render threads is safe.
    /// </summary>
    public sealed class CachingImageDecoder : IImageDecoder
    {
        private sealed class RefComparer : IEqualityComparer<byte[]>
        {
            public bool Equals(byte[] a, byte[] b) { return ReferenceEquals(a, b); }
            public int GetHashCode(byte[] a) { return RuntimeHelpers.GetHashCode(a); }
        }

        private sealed class Entry { public byte[] Key; public SpriteImage Image; public long Pixels; }

        private readonly IImageDecoder _inner;
        private readonly long _maxPixels;
        private readonly int _maxEntries;
        private readonly object _lock = new object();
        private readonly Dictionary<byte[], LinkedListNode<Entry>> _map = new Dictionary<byte[], LinkedListNode<Entry>>(new RefComparer());
        private readonly LinkedList<Entry> _lru = new LinkedList<Entry>();     // first = most recently used
        private long _pixels;

        public int Hits, Misses;      // for the log

        /// <param name="maxPixels">Budget in decoded pixels (4 bytes each): 6 million = 24 MB.</param>
        public CachingImageDecoder(IImageDecoder inner, long maxPixels, int maxEntries)
        {
            _inner = inner;
            _maxPixels = maxPixels;
            _maxEntries = maxEntries;
        }

        public SpriteImage Decode(byte[] pngBytes)
        {
            if (pngBytes == null) return null;
            lock (_lock)
            {
                LinkedListNode<Entry> node;
                if (_map.TryGetValue(pngBytes, out node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    Hits++;
                    return node.Value.Image;
                }
            }

            SpriteImage img = _inner.Decode(pngBytes);      // outside the lock: slow, and the other render thread must not wait for it
            if (img == null) return null;
            long px = (long)img.Width * img.Height;
            lock (_lock)
            {
                Misses++;
                if (px > _maxPixels / 2) return img;        // would evict most of the cache for one image
                if (_map.ContainsKey(pngBytes)) return img; // the other thread decoded the same one meanwhile
                var node = new LinkedListNode<Entry>(new Entry { Key = pngBytes, Image = img, Pixels = px });
                _lru.AddFirst(node);
                _map[pngBytes] = node;
                _pixels += px;
                while ((_pixels > _maxPixels || _map.Count > _maxEntries) && _lru.Count > 1)
                {
                    LinkedListNode<Entry> last = _lru.Last;
                    _lru.RemoveLast();
                    _map.Remove(last.Value.Key);
                    _pixels -= last.Value.Pixels;
                }
            }
            return img;
        }
    }
}
