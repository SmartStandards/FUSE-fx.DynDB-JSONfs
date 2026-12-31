using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Reports incompatible concurrent record versions.</summary>
  public sealed class EntityConflictException : InvalidOperationException {
    /// <summary>Creates an explicit conflict error without discarding either branch.</summary>
    public EntityConflictException(string message) : base(message) { }
  }

  /// <summary>Resolves an append-only version graph without relying on timestamps.</summary>
  internal static class VersionGraph {
    /// <summary>Resolves all maximal heads and merges compatible top-level field changes.</summary>
    internal static JObject Resolve(JObject[] versions, out string[] heads) {
      return Resolve(versions, out heads, false);
    }

    /// <summary>Validates graph and optionally returns only its heads for explicit resolution.</summary>
    internal static JObject Resolve(JObject[] versions, out string[] heads, bool inspectOnly) {
      Dictionary<string, JObject> nodes = versions.ToDictionary((v) => (string)v["id"], StringComparer.Ordinal);
      Dictionary<string, HashSet<string>> ancestors = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
      foreach (string id in nodes.Keys) {
        Visit(id, nodes, ancestors, new HashSet<string>(StringComparer.Ordinal));
      }
      heads = nodes.Keys.Where((id) => !ancestors.Values.Any((set) => set.Contains(id))).OrderBy((id) => id, StringComparer.Ordinal).ToArray();
      if (inspectOnly || heads.Length == 0) { return null; }
      if (heads.Length == 1) { return ReadData(nodes[heads[0]]); }
      string[] roots = nodes.Keys.Where((id) => ancestors[id].Count == 0).ToArray();
      if (roots.Length != 1) { throw new EntityConflictException("Concurrent record creation."); }
      // A unique maximal common ancestor is sufficient for the initial conservative merge.
      string[] currentHeads = heads;
      string[] common = nodes.Keys.Where((id) => currentHeads.All((head) => ancestors[head].Contains(id))).ToArray();
      string[] bases = common.Where((id) => !common.Any((other) => ancestors[other].Contains(id))).ToArray();
      if (bases.Length != 1) { throw new EntityConflictException("Ambiguous common ancestry; explicit resolution required."); }
      JObject original = ReadData(nodes[bases[0]]);
      if (original == null) { throw new EntityConflictException("Concurrent edits after deletion."); }
      JObject[] branches = currentHeads.Select((id) => ReadData(nodes[id])).ToArray();
      if (branches.All((branch) => branch == null)) { return null; }
      if (branches.Any((branch) => branch == null)) { throw new EntityConflictException("Concurrent delete and edit."); }
      return Merge(original, branches);
    }

    /// <summary>Traverses and validates parent references; missing parents are not silently ignored.</summary>
    private static HashSet<string> Visit(string id, Dictionary<string, JObject> nodes, Dictionary<string, HashSet<string>> cache, HashSet<string> active) {
      HashSet<string> known;
      if (cache.TryGetValue(id, out known)) { return known; }
      if (!nodes.ContainsKey(id) || !active.Add(id)) { throw new InvalidDataException("Missing or cyclic version ancestry: " + id); }
      HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
      JArray parents = nodes[id]["parents"] as JArray;
      if (parents == null) { throw new InvalidDataException("Missing parent list."); }
      foreach (string parent in parents.Values<string>()) {
        result.Add(parent);
        result.UnionWith(Visit(parent, nodes, cache, active));
      }
      active.Remove(id);
      cache.Add(id, result);
      return result;
    }

    /// <summary>Returns a detached document or a tombstone.</summary>
    private static JObject ReadData(JObject version) {
      if ((bool)version["deleted"]) { return null; }
      JObject data = version["data"] as JObject;
      if (data == null) { throw new InvalidDataException("Missing version data."); }
      return (JObject)data.DeepClone();
    }

    /// <summary>Merges disjoint changes; missing fields and JSON null remain distinct.</summary>
    private static JObject Merge(JObject original, JObject[] branches) {
      JObject result = (JObject)original.DeepClone();
      string[] names = original.Properties().Select((p) => p.Name).Concat(branches.SelectMany((b) => b.Properties().Select((p) => p.Name))).Distinct(StringComparer.Ordinal).ToArray();
      foreach (string name in names) {
        JToken baseline = original[name];
        JToken[] changed = branches.Select((b) => b[name]).Where((value) => !JToken.DeepEquals(value, baseline)).ToArray();
        if (changed.Length == 0) { continue; }
        if (changed.Any((value) => !JToken.DeepEquals(value, changed[0]))) {
          throw new EntityConflictException("Concurrent change to field: " + name);
        }
        if (changed[0] == null) { result.Remove(name); }
        else { result[name] = changed[0].DeepClone(); }
      }
      return result;
    }
  }
}
