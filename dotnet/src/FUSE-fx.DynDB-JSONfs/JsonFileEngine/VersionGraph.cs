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

  /// <summary>Resolves causal field registers using immutable versions, independent of clock order.</summary>
  internal static class VersionGraph {
    private const string _Lifecycle = "";

    private sealed class Assignment {
      internal readonly string _Version;
      internal readonly JToken _Value;
      /// <summary>Represents a value (null reference means absent) assigned by one version.</summary>
      internal Assignment(string version, JToken value) {
        _Version = version;
        _Value = value;
      }
    }

    private sealed class State {
      internal readonly Dictionary<string, Assignment[]> _Fields = new Dictionary<string, Assignment[]>(StringComparer.Ordinal);
    }

    /// <summary>Resolves all visible heads.</summary>
    internal static JObject Resolve(JObject[] versions, out string[] heads) {
      return Resolve(versions, out heads, false);
    }

    /// <summary>Validates graph and optionally returns only its heads.</summary>
    internal static JObject Resolve(JObject[] versions, out string[] heads, bool inspectOnly) {
      return ResolveCore(versions, out heads, inspectOnly, null);
    }

    /// <summary>Resolves conflicting registers using explicit field values.</summary>
    internal static JObject ResolveFields(JObject[] versions, JObject resolutions) {
      string[] heads;
      return ResolveCore(versions, out heads, false, resolutions);
    }

    /// <summary>Shared causal graph resolution.</summary>
    private static JObject ResolveCore(JObject[] versions, out string[] heads, bool inspectOnly, JObject resolutions) {
      Dictionary<string, JObject> nodes = versions.ToDictionary((v) => (string)v["id"], StringComparer.Ordinal);
      Dictionary<string, HashSet<string>> ancestors = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
      Dictionary<string, State> states = new Dictionary<string, State>(StringComparer.Ordinal);
      foreach (string id in nodes.Keys) {
        Visit(id, nodes, ancestors, states, new HashSet<string>(StringComparer.Ordinal));
      }
      HashSet<string> parentIds = new HashSet<string>(nodes.Values.SelectMany((v) => ((JArray)v["parents"]).Values<string>()), StringComparer.Ordinal);
      heads = nodes.Keys.Where((id) => !parentIds.Contains(id)).OrderBy((id) => id, StringComparer.Ordinal).ToArray();
      if (inspectOnly || heads.Length == 0) { return null; }
      State merged = Combine(heads.Select((id) => states[id]).ToArray(), ancestors);
      // Independent creations must not be silently combined, even if their values agree.
      Assignment[] lifecycle = merged._Fields[_Lifecycle];
      if (lifecycle.Select((a) => (string)a._Value).Distinct(StringComparer.Ordinal).Count() != 1) {
        throw new EntityConflictException("Concurrent record creation or deletion.");
      }
      if ((string)lifecycle[0]._Value == "deleted") {
        if (resolutions != null) { throw new EntityConflictException("Deleted record requires lifecycle resolution."); }
        return null;
      }
      JObject result = new JObject();
      foreach (string name in merged._Fields.Keys.OrderBy((name) => name, StringComparer.Ordinal)) {
        if (name == _Lifecycle) { continue; }
        Assignment[] assignments = merged._Fields[name];
        JToken value;
        if (resolutions != null && resolutions.Property(name) != null) {
          value = resolutions[name];
        } else {
          value = ResolveValue(assignments, name);
        }
        if (value != null) { result.Add(name, value.DeepClone()); }
      }
      return result;
    }

    /// <summary>Combines causal registers, removing assignments superseded by descendants.</summary>
    private static State Combine(State[] parents, Dictionary<string, HashSet<string>> ancestors) {
      State result = new State();
      foreach (string name in parents.SelectMany((p) => p._Fields.Keys).Distinct(StringComparer.Ordinal)) {
        Assignment[] values = parents.Where((p) => p._Fields.ContainsKey(name))
          .SelectMany((p) => p._Fields[name]).GroupBy((a) => a._Version, StringComparer.Ordinal)
          .Select((group) => group.First()).ToArray();
        result._Fields.Add(name, values.Where((a) => !values.Any((b) => ancestors[b._Version].Contains(a._Version))).ToArray());
      }
      return result;
    }

    /// <summary>Reads an unambiguous register or reports a conflict.</summary>
    private static JToken ResolveValue(Assignment[] assignments, string name) {
      JToken value = assignments[0]._Value;
      if (assignments.Any((a) => !JToken.DeepEquals(a._Value, value))) {
        throw new EntityConflictException("Concurrent change to field: " + name);
      }
      return value;
    }

    /// <summary>Builds a causal state, preserving unchanged registers across merge checkpoints.</summary>
    private static void Visit(string id, Dictionary<string, JObject> nodes, Dictionary<string, HashSet<string>> ancestors, Dictionary<string, State> states, HashSet<string> active) {
      if (states.ContainsKey(id)) { return; }
      if (!nodes.ContainsKey(id) || !active.Add(id)) { throw new InvalidDataException("Missing or cyclic version ancestry: " + id); }
      JObject node = nodes[id];
      JArray parentArray = node["parents"] as JArray;
      if (parentArray == null) { throw new InvalidDataException("Missing parent list."); }
      string[] parents = parentArray.Values<string>().ToArray();
      HashSet<string> history = new HashSet<string>(StringComparer.Ordinal);
      foreach (string parent in parents) {
        Visit(parent, nodes, ancestors, states, active);
        history.Add(parent);
        history.UnionWith(ancestors[parent]);
      }
      ancestors.Add(id, history);
      State state = Combine(parents.Select((parent) => states[parent]).ToArray(), ancestors);
      bool deleted = (bool)node["deleted"];
      JObject data = node["data"] as JObject;
      if (!deleted && data == null) { throw new InvalidDataException("Missing version data."); }
      // A lifecycle register identifies independent creations. Live edits also carry
      // their creation identity forward; a concurrent tombstone must conflict with an edit.
      string lifecycle = id;
      if (parents.Length > 0) {
        Assignment[] inherited = state._Fields[_Lifecycle];
        string[] live = inherited.Select((a) => (string)a._Value).Where((v) => v != "deleted").Distinct(StringComparer.Ordinal).ToArray();
        if (live.Length == 1) { lifecycle = live[0]; }
      }
      if (deleted) { lifecycle = "deleted"; }
      bool checkpoint = (string)node["kind"] == "checkpoint";
      bool explicitResolution = (string)node["kind"] == "resolution";
      if (!checkpoint || parents.Length == 0) {
        state._Fields[_Lifecycle] = new Assignment[] { new Assignment(id, new JValue(lifecycle)) };
      }
      if (!deleted) {
        string[] names = state._Fields.Keys.Where((name) => name != _Lifecycle)
          .Concat(data.Properties().Select((p) => p.Name)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (string name in names) {
          if (name == _Lifecycle) { throw new InvalidDataException("Empty property names are unsupported."); }
          Assignment[] inherited;
          JToken value = data[name];
          if (!state._Fields.TryGetValue(name, out inherited)) {
            state._Fields[name] = new Assignment[] { new Assignment(id, value) };
            continue;
          }
          bool equal = inherited.All((a) => JToken.DeepEquals(a._Value, value));
          if (equal) { continue; }
          if (checkpoint) { throw new InvalidDataException("Checkpoint changes causal field: " + name); }
          if (!explicitResolution && inherited.Any((a) => !JToken.DeepEquals(a._Value, inherited[0]._Value))) {
            throw new EntityConflictException("Unresolved parent conflict: " + name);
          }
          state._Fields[name] = new Assignment[] { new Assignment(id, value) };
        }
      }
      states.Add(id, state);
      active.Remove(id);
    }
  }
}
