using System;
using System.Collections.Generic;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Bounded in-memory secondary index of canonical predicate outcomes.
  /// Indexed by record area, schema/query identity and exact inventory fingerprint.
  /// No persistent index, additional publication writes or independent operator semantics.
  /// </summary>
  internal sealed class PredicateResultIndex {
    private readonly object _Gate = new object();
    private readonly Dictionary<Tuple<string, string>, LinkedListNode<Entry>> _Entries =
      new Dictionary<Tuple<string, string>, LinkedListNode<Entry>>();
    private readonly LinkedList<Entry> _Lru = new LinkedList<Entry>();
    private readonly int _MaxEntries;

    private sealed class Entry {
      internal readonly Tuple<string, string> _Key;
      internal readonly string _Fingerprint;
      internal readonly bool _Matches;

      /// <summary>Stores an outcome of a successful canonical evaluation.</summary>
      internal Entry(Tuple<string, string> key, string fingerprint, bool matches) {
        _Key = key;
        _Fingerprint = fingerprint;
        _Matches = matches;
      }
    }

    /// <summary>Sets the shared entry budget; zero disables the index.</summary>
    internal PredicateResultIndex(int maxEntries) {
      if (maxEntries < 0) { throw new ArgumentOutOfRangeException(nameof(maxEntries)); }
      _MaxEntries = maxEntries;
    }

    /// <summary>Looks up a predicate outcome only for the same immutable inventory.</summary>
    internal bool TryRead(string area, string query, string fingerprint, out bool matches) {
      matches = false;
      if (_MaxEntries == 0) { return false; }
      Tuple<string, string> key = Tuple.Create(area, query);
      lock (_Gate) {
        LinkedListNode<Entry> node;
        if (!_Entries.TryGetValue(key, out node) || node.Value._Fingerprint != fingerprint) { return false; }
        _Lru.Remove(node);
        _Lru.AddFirst(node);
        matches = node.Value._Matches;
        return true;
      }
    }

    /// <summary>Records the result of a successfully resolved and evaluated live record.</summary>
    internal void Remember(string area, string query, string fingerprint, bool matches) {
      if (_MaxEntries == 0) { return; }
      Tuple<string, string> key = Tuple.Create(area, query);
      lock (_Gate) {
        LinkedListNode<Entry> existing;
        if (_Entries.TryGetValue(key, out existing)) { this.Remove(existing); }
        while (_Entries.Count >= _MaxEntries) { this.Remove(_Lru.Last); }
        LinkedListNode<Entry> node = _Lru.AddFirst(new Entry(key, fingerprint, matches));
        _Entries.Add(key, node);
      }
    }

    /// <summary>Removes one entry while holding the index gate.</summary>
    private void Remove(LinkedListNode<Entry> node) {
      _Entries.Remove(node.Value._Key);
      _Lru.Remove(node);
    }
  }
}
