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

    /// <summary>Creates an entity-type storage scope.</summary>
    internal VersionedEntityStore(AfsVersionStorage storage, string area, string schemaId) {
      _Storage = storage;
      _Area = area;
      _SchemaId = schemaId;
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
      foreach (string area in _Storage.ListAreas(_Area)) {
        string[] heads;
        JObject data = this.ReadArea(area, null, out heads);
        if (data != null) { result.Add(new KeyValuePair<JObject, string[]>(data, heads)); }
      }
      return result.ToArray();
    }

    /// <summary>Resolves valid versions, refusing partial inventory or damaged data.</summary>
    private JObject ReadArea(string area, JToken expectedKey, out string[] heads) {
      List<JObject> versions = new List<JObject>();
      JToken observedKey = expectedKey;
      foreach (string file in _Storage.List(area)) {
        JObject version = VersionCodec.Decode(_Storage.Read(file));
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
      return VersionGraph.Resolve(versions.ToArray(), out heads);
    }

    /// <summary>Publishes a complete snapshot or tombstone with its causal parents.</summary>
    internal void Publish(JToken key, JObject previous, JObject data, string[] parents) {
      if (parents.Length > 0 && JToken.DeepEquals(previous, data)) { return; }
      string id = Guid.NewGuid().ToString("N");
      JObject payload = new JObject();
      payload.Add("format", 1);
      payload.Add("id", id);
      payload.Add("mutationId", id);
      payload.Add("key", key.DeepClone());
      payload.Add("schemaId", _SchemaId);
      payload.Add("parents", new JArray(parents));
      payload.Add("deleted", data == null);
      payload.Add("data", data == null ? JValue.CreateNull() : (JToken)data.DeepClone());
      string time = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
      payload.Add("createdUtc", time);
      _Storage.Publish(this.GetArea(key) + "/" + time + "-" + id + ".json", VersionCodec.Encode(payload));
    }
  }
}
