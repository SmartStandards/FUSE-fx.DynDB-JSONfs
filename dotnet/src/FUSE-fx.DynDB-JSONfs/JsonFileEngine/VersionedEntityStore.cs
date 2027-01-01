using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Coordinates publication and discovery without a shared writer service.</summary>
  internal sealed class VersionedEntityStore {
    private readonly AfsVersionStorage _Storage;
    private readonly string _Area;
    private readonly string _SchemaId;
    private readonly VersionCache _Cache;
    private readonly ResolvedRecordCache _Resolved;
    private readonly PredicateResultIndex _Predicates;
    private readonly DiagnosticCounters _Diagnostics;

    /// <summary>Creates an entity-type storage scope.</summary>
    internal VersionedEntityStore(AfsVersionStorage storage, string area, string schemaId, VersionCache cache, ResolvedRecordCache resolved, PredicateResultIndex predicates, DiagnosticCounters diagnostics) {
      _Storage = storage;
      _Area = area;
      _SchemaId = schemaId;
      _Cache = cache;
      _Resolved = resolved;
      _Predicates = predicates;
      _Diagnostics = diagnostics;
    }

    /// <summary>Gets the deterministic record area for a canonical key.</summary>
    internal string GetArea(JToken key) {
      return _Area + "/" + VersionCodec.Hash(VersionCodec.Canonical(key).ToString(Newtonsoft.Json.Formatting.None));
    }

    /// <summary>Loads all known version files for one record and verifies their identities.</summary>
    internal JObject Read(JToken key, out string[] heads) {
      return this.ReadArea(this.GetArea(key), key, out heads);
    }

    /// <summary>Scans record areas; no persistent global index is maintained.</summary>
    internal KeyValuePair<JObject, string[]>[] ReadAll() {
      List<KeyValuePair<JObject, string[]>> result = new List<KeyValuePair<JObject, string[]>>();
      foreach (KeyValuePair<string, string[]> inventory in _Storage.ListRecordInventories(_Area)) {
        string[] heads;
        JObject data = this.ResolveInventory(inventory.Key, null, inventory.Value, out heads);
        if (data != null) { result.Add(new KeyValuePair<JObject, string[]>(data, heads)); }
      }
      return result.ToArray();
    }

    /// <summary>Executes a canonical predicate with an inventory-bound, rebuildable result index.
    /// A negative cached result can skip resolution only for an identical fresh file inventory.
    /// Conflicts and failed predicate evaluations are never indexed.
    /// </summary>
    internal KeyValuePair<JObject, string[]>[] ReadMatching(string queryIdentity, Func<JObject, bool> predicate) {
      if (predicate == null) { throw new ArgumentNullException(nameof(predicate)); }
      List<KeyValuePair<JObject, string[]>> result = new List<KeyValuePair<JObject, string[]>>();
      foreach (KeyValuePair<string, string[]> inventory in _Storage.ListRecordInventories(_Area)) {
        Array.Sort(inventory.Value, StringComparer.Ordinal);
        string fingerprint = VersionCodec.Hash(new JArray(inventory.Value).ToString(Newtonsoft.Json.Formatting.None));
        bool matches;
        if (_Predicates.TryRead(inventory.Key, queryIdentity, fingerprint, out matches) && !matches) {
          _Diagnostics.Add(DiagnosticCounters.Counter.PredicateExclusions);
          continue;
        }
        string[] heads;
        JObject data = this.ResolveInventory(inventory.Key, null, inventory.Value, out heads);
        if (data == null) { continue; }
        // Always evaluate the canonical predicate on returned rows. The index is only an exclusion accelerator.
        _Diagnostics.Add(DiagnosticCounters.Counter.PredicateEvaluations);
        matches = predicate(data);
        _Predicates.Remember(inventory.Key, queryIdentity, fingerprint, matches);
        if (matches) { result.Add(new KeyValuePair<JObject, string[]>(data, heads)); }
      }
      return result.ToArray();
    }

    /// <summary>Resolves valid versions, refusing partial inventory or damaged data.</summary>
    private JObject ReadArea(string area, JToken expectedKey, out string[] heads) {
      return this.ResolveInventory(area, expectedKey, _Storage.List(area), out heads);
    }

    /// <summary>Resolves one record using a fresh inventory supplied by a keyed or batched listing.</summary>
    private JObject ResolveInventory(string area, JToken expectedKey, string[] files, out string[] heads) {
      Array.Sort(files, StringComparer.Ordinal);
      JObject cached;
      if (_Resolved.TryRead(area, files, expectedKey, out cached, out heads)) {
        _Diagnostics.Add(DiagnosticCounters.Counter.ResolvedCacheHits);
        return cached;
      }
      JObject[] versions = this.ReadInventory(area, expectedKey, files);
      _Diagnostics.Add(DiagnosticCounters.Counter.GraphResolutions);
      JObject data = VersionGraph.Resolve(versions, out heads);
      if (versions.Length != 0) {
        _Resolved.Remember(area, files, versions[0]["key"], data, heads);
      }
      return data;
    }

    /// <summary>Loads the immutable inventory for inspection or reconciliation.</summary>
    internal JObject[] ReadVersions(string area, JToken expectedKey) {
      return this.ReadInventory(area, expectedKey, _Storage.List(area));
    }

    /// <summary>Validates an already obtained inventory without repeating the provider listing.</summary>
    private JObject[] ReadInventory(string area, JToken expectedKey, string[] files) {
      return this.ReadInventoryCore(area, expectedKey, files, false);
    }

    /// <summary>Expands physically packed ancestry into the original logical version graph.
    /// Duplicate logical nodes must have identical immutable content.
    /// </summary>
    private JObject[] ReadInventoryCore(string area, JToken expectedKey, string[] files, bool direct) {
      Dictionary<string, JObject> versions = new Dictionary<string, JObject>(StringComparer.Ordinal);
      JToken observedKey = expectedKey;
      foreach (string file in files) {
        JObject version;
        if (direct) { version = VersionCodec.Decode(_Storage.ReadProvider(file)); }
        else { version = _Cache.Read(file, _Storage); }
        string id = (string)version["id"];
        if (!file.EndsWith("-" + id + ".json", StringComparison.Ordinal)) {
          throw new InvalidDataException("Invalid version filename: " + file);
        }
        JArray archive = version["archivedVersions"] as JArray;
        if (version.Property("archivedVersions") != null && archive == null) {
          throw new InvalidDataException("Invalid packed ancestry.");
        }
        if (archive != null) { version.Property("archivedVersions").Remove(); }
        this.AddLogicalVersion(versions, version, area, ref observedKey);
        if (archive != null) {
          foreach (JToken item in archive) {
            JObject historical = item as JObject;
            if (historical == null || historical.Property("archivedVersions") != null) {
              throw new InvalidDataException("Invalid nested packed ancestry.");
            }
            this.AddLogicalVersion(versions, historical, area, ref observedKey);
          }
        }
      }
      return versions.Values.ToArray();
    }

    /// <summary>Validates an original or archived logical version, rejecting divergent copies.</summary>
    private void AddLogicalVersion(Dictionary<string, JObject> versions, JObject version, string area, ref JToken observedKey) {
      JToken key = version["key"];
      if (key == null || this.GetArea(key) != area || (observedKey != null && !JToken.DeepEquals(key, observedKey))) {
        throw new InvalidDataException("Version key mismatch in: " + area);
      }
      observedKey = key;
      string id = (string)version["id"];
      Guid parsed;
      if ((int)version["format"] != 1 || !Guid.TryParseExact(id, "N", out parsed)) {
        throw new InvalidDataException("Invalid logical version identity.");
      }
      JObject existing;
      if (versions.TryGetValue(id, out existing)) {
        if (!JToken.DeepEquals(VersionCodec.Canonical(existing), VersionCodec.Canonical(version))) {
          throw new InvalidDataException("Divergent copies of logical version: " + id);
        }
      } else {
        versions.Add(id, version);
      }
    }

    /// <summary>Writes a merge checkpoint only when multiple compatible heads exist.</summary>
    internal bool Reconcile(JToken key) {
      string[] heads;
      JObject data = this.Read(key, out heads);
      if (heads.Length < 2) { return false; }
      this.Publish(key, data, data, heads, true, "checkpoint");
      return true;
    }

    /// <summary>Losslessly packs a record's full ancestry into one immutable checkpoint.
    /// External quiescence and a verified backup are mandatory caller responsibilities.
    /// No time-based deletion, no history pruning, and no autonomous GC.
    /// </summary>
    internal HistoryCompactionResult CompactHistory(JToken key, bool offlineMaintenanceConfirmed) {
      _Storage.RequireWriteThrough();
      if (!offlineMaintenanceConfirmed) {
        throw new InvalidOperationException("Compaction requires all clients quiesced, a verified backup and upgraded readers.");
      }
      string area = this.GetArea(key);
      string[] physical = _Storage.ListProviderFiles(area);
      string[] visible = _Storage.List(area);
      if (!physical.SequenceEqual(visible, StringComparer.Ordinal)) {
        throw new InvalidOperationException("Unobserved local publications prevent compaction.");
      }
      if (physical.Length < 2) { return new HistoryCompactionResult(string.Empty, new string[0], new string[0]); }
      JObject[] history = this.ReadInventoryCore(area, key, physical, true);
      string[] heads;
      JObject data = VersionGraph.Resolve(history, out heads);
      string id = Guid.NewGuid().ToString("N");
      string time = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
      JObject checkpoint = this.CreatePayload(key, data, heads, id, time, "checkpoint");
      checkpoint.Add("archivedVersions", new JArray(history.OrderBy((node) => (string)node["id"], StringComparer.Ordinal)));
      string destination = area + "/" + time + "-" + id + ".json";
      byte[] bytes = VersionCodec.Encode(checkpoint);
      // Validate the full logical graph before writing and before removing any file.
      JObject logical = (JObject)checkpoint.DeepClone();
      logical.Property("archivedVersions").Remove();
      JObject[] expanded = history.Concat(new JObject[] { logical }).ToArray();
      string[] compactedHeads;
      JObject compacted = VersionGraph.Resolve(expanded, out compactedHeads);
      if (!JToken.DeepEquals(data, compacted) || !compactedHeads.SequenceEqual(new string[] { id })) {
        throw new InvalidDataException("Compaction does not preserve resolved state.");
      }
      _Storage.Publish(destination, bytes);
      if (!_Storage.ReadProvider(destination).SequenceEqual(bytes)) {
        throw new IOException("Compaction checkpoint failed direct readback.");
      }
      string[] expected = physical.Concat(new string[] { destination }).OrderBy((file) => file, StringComparer.Ordinal).ToArray();
      if (!_Storage.ListProviderFiles(area).SequenceEqual(expected, StringComparer.Ordinal)) {
        throw new InvalidOperationException("Inventory changed during compaction; no historical file was deleted.");
      }
      // Prove the checkpoint alone can reconstruct all original logical nodes.
      JObject[] recovered = this.ReadInventoryCore(area, key, new string[] { destination }, true);
      if (recovered.Length != expanded.Length) { throw new InvalidDataException("Incomplete archive."); }
      JObject restored = VersionGraph.Resolve(recovered, out compactedHeads);
      if (!JToken.DeepEquals(data, restored) || !compactedHeads.SequenceEqual(new string[] { id })) {
        throw new InvalidDataException("Archive readback does not preserve state.");
      }
      _Storage.List(area); // retire the acknowledged checkpoint from the visibility overlay
      List<string> deleted = new List<string>();
      foreach (string file in physical) {
        if (!_Storage.DeleteArchivedFile(file)) { break; }
        deleted.Add(file);
      }
      return new HistoryCompactionResult(destination, deleted.ToArray(), physical.Except(deleted, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Applies a prepared patch to selected records in independent causal publications.
    /// No distributed transaction or rollback is implied. Missing keys are skipped.
    /// </summary>
    internal TKey[] ApplyBulk<TKey>(TKey[] keys, Func<TKey, JToken> keySelector, Func<JObject, JObject> prepare) {
      if (keys == null) { throw new ArgumentNullException(nameof(keys)); }
      // Normalize all identities before the first write and deduplicate by canonical key.
      HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
      List<KeyValuePair<TKey, JToken>> targets = new List<KeyValuePair<TKey, JToken>>();
      foreach (TKey key in keys) {
        JToken token = keySelector(key);
        if (seen.Add(this.GetArea(token))) { targets.Add(new KeyValuePair<TKey, JToken>(key, token)); }
      }
      List<TKey> completed = new List<TKey>();
      foreach (KeyValuePair<TKey, JToken> target in targets) {
        try {
          string[] heads;
          JObject original = this.Read(target.Value, out heads);
          if (original == null) { continue; }
          JObject merged = prepare((JObject)original.DeepClone());
          this.Publish(target.Value, original, merged, heads);
          completed.Add(target.Key);
        } catch (IOException ex) {
          throw new BulkMutationException<TKey>(completed.ToArray(), target.Key, ex);
        } catch (InvalidDataException ex) {
          throw new BulkMutationException<TKey>(completed.ToArray(), target.Key, ex);
        } catch (Newtonsoft.Json.JsonException ex) {
          throw new BulkMutationException<TKey>(completed.ToArray(), target.Key, ex);
        } catch (EntityConflictException ex) {
          throw new BulkMutationException<TKey>(completed.ToArray(), target.Key, ex);
        }
      }
      return completed.ToArray();
    }

    /// <summary>Publishes a complete snapshot or tombstone with its causal parents.</summary>
    internal string[] Publish(JToken key, JObject previous, JObject data, string[] parents, bool force = false, string kind = "mutation") {
      if (!force && parents.Length > 0 && JToken.DeepEquals(previous, data)) {
        _Diagnostics.Add(DiagnosticCounters.Counter.NoOpPublications);
        return parents;
      }
      string id = Guid.NewGuid().ToString("N");
      string time = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
      JObject payload = this.CreatePayload(key, data, parents, id, time, kind);
      string file = this.GetArea(key) + "/" + time + "-" + id + ".json";
      byte[] bytes = VersionCodec.Encode(payload);
      _Storage.Publish(file, bytes);
      _Cache.Remember(file, VersionCodec.Decode(bytes), bytes.Length);
      return new string[] { id };
    }

    /// <summary>Builds the canonical logical version envelope for normal and maintenance publications.</summary>
    private JObject CreatePayload(JToken key, JObject data, string[] parents, string id, string time, string kind) {
      JObject payload = new JObject();
      payload.Add("format", 1);
      payload.Add("id", id);
      payload.Add("mutationId", id);
      payload.Add("kind", kind);
      payload.Add("key", key.DeepClone());
      payload.Add("schemaId", _SchemaId);
      payload.Add("parents", new JArray(parents));
      payload.Add("deleted", data == null);
      if (data == null) { payload.Add("data", JValue.CreateNull()); }
      else { payload.Add("data", data.DeepClone()); }
      payload.Add("createdUtc", time);
      return payload;
    }
  }
}
