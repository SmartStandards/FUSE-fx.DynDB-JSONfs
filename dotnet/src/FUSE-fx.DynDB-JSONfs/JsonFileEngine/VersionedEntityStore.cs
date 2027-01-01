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
      List<JObject> versions = new List<JObject>();
      JToken observedKey = expectedKey;
      foreach (string file in files) {
        JObject version = _Cache.Read(file, _Storage);
        JToken key = version["key"];
        if (key == null || this.GetArea(key) != area || (observedKey != null && !JToken.DeepEquals(key, observedKey))) {
          throw new InvalidDataException("Version key mismatch: " + file);
        }
        observedKey = key;
        string id = (string)version["id"];
        Guid parsed;
        if ((int)version["format"] != 1 || !Guid.TryParseExact(id, "N", out parsed) || !file.EndsWith("-" + id + ".json", StringComparison.Ordinal)) {
          throw new InvalidDataException("Invalid version identity: " + file);
        }
        versions.Add(version);
      }
      return versions.ToArray();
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
      JObject payload = new JObject();
      payload.Add("format", 1);
      payload.Add("id", id);
      payload.Add("mutationId", id);
      payload.Add("kind", kind);
      payload.Add("key", key.DeepClone());
      payload.Add("schemaId", _SchemaId);
      payload.Add("parents", new JArray(parents));
      payload.Add("deleted", data == null);
      payload.Add("data", data == null ? JValue.CreateNull() : (JToken)data.DeepClone());
      string time = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
      payload.Add("createdUtc", time);
      string file = this.GetArea(key) + "/" + time + "-" + id + ".json";
      byte[] bytes = VersionCodec.Encode(payload);
      _Storage.Publish(file, bytes);
      _Cache.Remember(file, VersionCodec.Decode(bytes), bytes.Length);
      return new string[] { id };
    }
  }
}
