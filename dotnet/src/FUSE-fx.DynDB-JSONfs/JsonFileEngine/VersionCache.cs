using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Bounded LRU cache of verified immutable version bodies, never a listing cache.</summary>
  internal sealed class VersionCache {
    private readonly object _Gate = new object();
    private readonly Dictionary<string, LinkedListNode<Entry>> _Entries = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _Lru = new LinkedList<Entry>();
    private readonly int _MaxEntries;
    private readonly DiagnosticCounters _Diagnostics;
    private readonly long _MaxBytes;
    private long _Bytes;

    private sealed class Entry {
      internal readonly string _Key;
      internal readonly JObject _Document;
      internal readonly int _Size;

      /// <summary>Stores an immutable decoded version and its serialized size.</summary>
      internal Entry(string key, JObject document, int size) {
        _Key = key;
        _Document = document;
        _Size = size;
      }
    }

    /// <summary>Sets independent count and serialized-byte budgets. Zero disables caching.</summary>
    internal VersionCache(int maxEntries, long maxBytes, DiagnosticCounters diagnostics) {
      if (maxEntries < 0 || maxBytes < 0) { throw new ArgumentOutOfRangeException(); }
      _MaxEntries = maxEntries;
      _Diagnostics = diagnostics;
      _MaxBytes = maxBytes;
    }

    /// <summary>Reads a cached version or validates it once from AFS.</summary>
    internal JObject Read(string key, AfsVersionStorage storage) {
      lock (_Gate) {
        LinkedListNode<Entry> node;
        if (_Entries.TryGetValue(key, out node)) {
          _Lru.Remove(node);
          _Lru.AddFirst(node);
          _Diagnostics.Add(DiagnosticCounters.Counter.BodyCacheHits);
          return (JObject)node.Value._Document.DeepClone();
        }
      }
      _Diagnostics.Add(DiagnosticCounters.Counter.BodyCacheMisses);
      byte[] bytes = storage.Read(key);
      JObject document = VersionCodec.Decode(bytes);
      this.Remember(key, document, bytes.Length);
      return document;
    }

    /// <summary>Caches a verified version without retaining caller-owned mutable objects.</summary>
    internal void Remember(string key, JObject document, int size) {
      if (_MaxEntries == 0 || size > _MaxBytes) { return; }
      lock (_Gate) {
        if (_Entries.ContainsKey(key)) { return; }
        while (_Entries.Count >= _MaxEntries || _Bytes > _MaxBytes - size) {
          LinkedListNode<Entry> tail = _Lru.Last;
          if (tail == null) { break; }
          _Entries.Remove(tail.Value._Key);
          _Bytes -= tail.Value._Size;
          _Lru.RemoveLast();
        }
        LinkedListNode<Entry> node = _Lru.AddFirst(new Entry(key, (JObject)document.DeepClone(), size));
        _Entries.Add(key, node);
        _Bytes += size;
      }
    }
  }
}
