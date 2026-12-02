using System;
using System.Collections.Generic;

// Silverlight 8.1 has no System.Collections.Concurrent. Lock-based versions of the members the engine uses.
namespace System.Collections.Concurrent
{
    public class ConcurrentQueue<T>
    {
        private readonly Queue<T> _q = new Queue<T>();
        public void Enqueue(T item) { lock (_q) _q.Enqueue(item); }
        public bool TryDequeue(out T item) { lock (_q) { if (_q.Count > 0) { item = _q.Dequeue(); return true; } item = default(T); return false; } }
        public bool TryPeek(out T item) { lock (_q) { if (_q.Count > 0) { item = _q.Peek(); return true; } item = default(T); return false; } }
        public int Count { get { lock (_q) return _q.Count; } }
        public bool IsEmpty { get { lock (_q) return _q.Count == 0; } }
    }

    public class ConcurrentDictionary<K, V> : IEnumerable<KeyValuePair<K, V>>
    {
        private readonly Dictionary<K, V> _d = new Dictionary<K, V>();
        public bool TryGetValue(K key, out V value) { lock (_d) return _d.TryGetValue(key, out value); }
        public V GetOrAdd(K key, Func<K, V> factory) { lock (_d) { V v; if (!_d.TryGetValue(key, out v)) { v = factory(key); _d[key] = v; } return v; } }
        public bool TryAdd(K key, V value) { lock (_d) { if (_d.ContainsKey(key)) return false; _d[key] = value; return true; } }
        public bool TryRemove(K key, out V value) { lock (_d) { if (_d.TryGetValue(key, out value)) { _d.Remove(key); return true; } return false; } }
        public V this[K key] { get { lock (_d) return _d[key]; } set { lock (_d) _d[key] = value; } }
        public int Count { get { lock (_d) return _d.Count; } }
        public bool ContainsKey(K key) { lock (_d) return _d.ContainsKey(key); }
        public void Clear() { lock (_d) _d.Clear(); }
        public KeyValuePair<K, V>[] ToArray() { lock (_d) { var a = new KeyValuePair<K, V>[_d.Count]; int i = 0; foreach (var kv in _d) a[i++] = kv; return a; } }
        public ICollection<K> Keys { get { lock (_d) return new List<K>(_d.Keys); } }
        public IEnumerator<KeyValuePair<K, V>> GetEnumerator() { return ((IEnumerable<KeyValuePair<K, V>>)ToArray()).GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }
        public ICollection<V> Values { get { lock (_d) return new List<V>(_d.Values); } }
    }
}
