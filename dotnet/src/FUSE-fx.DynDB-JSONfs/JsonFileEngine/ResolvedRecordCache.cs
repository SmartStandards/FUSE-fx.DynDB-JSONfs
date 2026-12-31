using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Bounded cache of resolved record snapshots, keyed by an exact fresh immutable file inventory.
  /// Never suppresses provider discovery or treats an incomplete listing as authoritative history.
  /// Cached snapshots assume immutable files; external corruption is detected on a cold read.
  /// </summary>
  internal sealed class ResolvedRecordCache {
    private readonly object _Gate = new object();
    private readonly Dictionary<string, LinkedListNode<Entry>> _Entries = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _Lru = new LinkedList<Entry>();
    private readonly int _MaxEntries;
    private readonly long _MaxBytes;
    private long _Bytes;

    private sealed class Entry {
      internal readonly string _Area;
      internal readonly string[] _Files;
      internal readonly JToken _Key;
      internal readonly JObject _Data;
      internal readonly string[] _Heads;
      internal readonly long _Bytes;

      /// <summary>Captures a detached immutable snapshot and its exact inventory.</summary>
      internal Entry(string area, string[] files, JToken key, JObject data, string[] heads, long bytes) {
        _Area = area;
        _Files = (string[])files.Clone();
        _Key = key.DeepClone();
        if (data != null) { _Data = (JObject)data.DeepClone(); }
        _Heads = (string[])heads.Clone();
        _Bytes = bytes;
      }
    }

    /// <summary>Creates a bounded cache; bytes represent an estimated serialized size.</summary>
    internal ResolvedRecordCache(int maxEntries, long maxBytes) {
      if (maxEntries < 0 || maxBytes < 0) { throw new ArgumentOutOfRangeException(); }
      _MaxEntries = maxEntries;
      _MaxBytes = maxBytes;
    }

    /// <summary>Returns a detached cached result only when the freshly listed file names exactly match.</summary>
    internal bool TryRead(string area, string[] files, JToken expectedKey, out JObject data, out string[] heads) {
      data = null;
      heads = null;
      lock (_Gate) {
        LinkedListNode<Entry> node;
        if (!_Entries.TryGetValue(area, out node)) { return false; }
        Entry entry = node.Value;
        if (!entry._Files.SequenceEqual(files, StringComparer.Ordinal)) { return false; }
        if (expectedKey != null && !JToken.DeepEquals(expectedKey, entry._Key)) { return false; }
        _Lru.Remove(node);
        _Lru.AddFirst(node);
        if (entry._Data != null) { data = (JObject)entry._Data.DeepClone(); }
        heads = (string[])entry._Heads.Clone();
        return true;
      }
    }

    /// <summary>Stores a successfully resolved inventory, including tombstones but never errors.</summary>
    internal void Remember(string area, string[] files, JToken key, JObject data, string[] heads) {
      if (_MaxEntries <= 0 || _MaxBytes <= 0) { return; }
      long bytes = 2L * area.Length + 2L * key.ToString(Formatting.None).Length;
      foreach (string file in files) { bytes += 2L * file.Length; }
      foreach (string head in heads) { bytes += 2L * head.Length; }
      if (data != null) { bytes += 2L * data.ToString(Formatting.None).Length; }
      if (bytes > _MaxBytes) { return; }
      lock (_Gate) {
        LinkedListNode<Entry> existing;
        if (_Entries.TryGetValue(area, out existing)) { this.Remove(existing); }
        while (_Entries.Count >= _MaxEntries || _Bytes > _MaxBytes - bytes) {
          this.Remove(_Lru.Last);
        }
        LinkedListNode<Entry> node = _Lru.AddFirst(new Entry(area, files, key, data, heads, bytes));
        _Entries.Add(area, node);
        _Bytes += bytes;
      }
    }

    /// <summary>Removes one entry while holding the cache gate.</summary>
    private void Remove(LinkedListNode<Entry> node) {
      _Entries.Remove(node.Value._Area);
      _Bytes -= node.Value._Bytes;
      _Lru.Remove(node);
    }
  }
}
