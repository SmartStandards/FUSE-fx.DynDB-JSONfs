using System;
using System.Collections.Generic;
using System.Data.Fuse.Convenience;
using System.Data.Fuse.LinqSupport;
using System.Data.ModelDescription;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Typed FUSE adapter over immutable JSON entity versions.</summary>
  public sealed class FilesystemRepository<TEntity, TKey> : IRepository<TEntity, TKey> where TEntity : class {
    private readonly VersionedEntityStore _Store;
    private readonly SchemaRoot _Schema;
    private readonly Func<TEntity, TKey> _KeySelector;
    private readonly string[] _Fields;
    private readonly string[] _KeyFields;
    private readonly string _Origin;
    private readonly ConditionalWeakTable<TEntity, Snapshot> _Snapshots = new ConditionalWeakTable<TEntity, Snapshot>();

    private sealed class Snapshot {
      internal readonly JObject _Data;
      internal readonly JObject _Projection;
      internal readonly string[] _Heads;
      internal readonly JToken _Key;

      /// <summary>Captures the original detached projection and causal base.</summary>
      internal Snapshot(JObject data, JObject projection, string[] heads, JToken key) {
        _Data = data;
        _Projection = projection;
        _Heads = heads;
        _Key = key;
      }
    }

    /// <summary>Creates a schema-bound repository.</summary>
    internal FilesystemRepository(VersionedEntityStore store, SchemaRoot schema, string origin) {
      _Store = store;
      _Schema = schema;
      _Origin = origin;
      EntitySchema entity = schema.Entities.Single((item) => item.Name == typeof(TEntity).Name);
      _Fields = entity.Fields.Select((field) => field.Name).ToArray();
      _KeyFields = entity.Indices.Single((index) => index.Name == entity.PrimaryKeyIndexName).MemberFieldNames;
      _KeySelector = ConversionHelper.GetKeyExtractor<TEntity, TKey>(schema);
    }

    /// <summary>Returns the technical origin identity.</summary>
    public string GetOriginIdentity() { return _Origin; }

    /// <summary>Advertises supported operations; strict cross-key guarantees are unavailable.</summary>
    public RepositoryCapabilities GetCapabilities() {
      return new RepositoryCapabilities {
        CanReadContent = true, CanAddNewEntities = true, CanUpdateContent = true,
        CanDeleteEntities = true, RequiresExternalKeys = true,
        SupportsMassupdate = false, SupportsKeyUpdate = false,
        SupportsStringBasedSearchExpressions = false
      };
    }

    /// <summary>Uses the shared FUSE key representation.</summary>
    private JToken Key(TKey key) {
      if (object.Equals(key, null)) { throw new ArgumentNullException(nameof(key)); }
      return JToken.FromObject(key.GetKeyFieldValues());
    }

    /// <summary>Projects active schema fields only.</summary>
    private JObject Project(JObject data) {
      JObject result = new JObject();
      foreach (string field in _Fields) {
        JToken value = data[field];
        if (value != null) { result.Add(field, value.DeepClone()); }
      }
      return result;
    }

    /// <summary>Serializes only active fields, with explicit null values.</summary>
    private JObject Serialize(TEntity entity) {
      JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings {
        TypeNameHandling = TypeNameHandling.None, NullValueHandling = NullValueHandling.Include,
        DateParseHandling = DateParseHandling.None
      });
      return this.Project(JObject.FromObject(entity, serializer));
    }

    /// <summary>Creates a detached typed view and remembers its causal base.</summary>
    private TEntity Materialize(JObject data, string[] heads) {
      if (data == null) { return null; }
      JObject projection = this.Project(data);
      TEntity entity = projection.ToObject<TEntity>(JsonSerializer.Create(new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None }));
      _Snapshots.Add(entity, new Snapshot((JObject)data.DeepClone(), this.Serialize(entity), heads, this.Key(_KeySelector(entity))));
      return entity;
    }

    /// <summary>Loads a record with its currently visible causal heads.</summary>
    private TEntity Load(TKey key) {
      string[] heads;
      JObject data = _Store.Read(this.Key(key), out heads);
      return this.Materialize(data, heads);
    }

    /// <summary>Loads requested keys in caller order, including missing slots.</summary>
    public TEntity[] GetEntitiesByKey(TKey[] keysToLoad) {
      return keysToLoad.Select((key) => this.Load(key)).ToArray();
    }

    /// <summary>Enumerates records and applies the shared FUSE sorting/paging functions.
    /// Nonempty filters are rejected until the FUSE evaluator is publicly accessible.</summary>
    public TEntity[] GetEntities(ExpressionTree filter, string[] sortedBy, int limit = 500, int skip = 0) {
      if (filter != null && (filter.Negate || !filter.MatchAll ||
        (filter.Predicates != null && filter.Predicates.Count != 0) ||
        (filter.SubTree != null && filter.SubTree.Count != 0))) {
        throw new NotSupportedException("Nonempty FUSE filters require the shared evaluator integration.");
      }
      List<TEntity> entities = new List<TEntity>();
      foreach (KeyValuePair<JObject, string[]> document in _Store.ReadAll()) {
        entities.Add(this.Materialize(document.Key, document.Value));
      }
      return entities.Where((entity) => entity != null).AsQueryable().ApplySorting(sortedBy).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Creates a FUSE entity reference.</summary>
    private EntityRef<TKey> Reference(TEntity entity) {
      if (entity == null) { return null; }
      return new EntityRef<TKey>(_KeySelector(entity), ConversionHelper.GetLabel(entity, _Schema));
    }

    /// <summary>Projects requested active fields.</summary>
    private Dictionary<string, object> Fields(TEntity entity, string[] names) {
      if (entity == null) { return null; }
      JObject data = this.Serialize(entity);
      Dictionary<string, object> fields = new Dictionary<string, object>();
      foreach (string name in names) {
        if (!_Fields.Contains(name)) { throw new ArgumentException("Unknown active field: " + name); }
        JToken value = data[name];
        fields.Add(name, value == null ? null : value.ToObject<object>());
      }
      return fields;
    }

    /// <summary>Queries entity references.</summary>
    public EntityRef<TKey>[] GetEntityRefs(ExpressionTree filter, string[] sortedBy, int limit = 500, int skip = 0) {
      return this.GetEntities(filter, sortedBy, limit, skip).Select((entity) => this.Reference(entity)).ToArray();
    }

    /// <summary>Loads entity references in key order.</summary>
    public EntityRef<TKey>[] GetEntityRefsByKey(TKey[] keysToLoad) {
      return this.GetEntitiesByKey(keysToLoad).Select((entity) => this.Reference(entity)).ToArray();
    }

    /// <summary>Queries active field projections.</summary>
    public Dictionary<string, object>[] GetEntityFields(ExpressionTree filter, string[] includedFieldNames, string[] sortedBy, int limit = 500, int skip = 0) {
      return this.GetEntities(filter, sortedBy, limit, skip).Select((entity) => this.Fields(entity, includedFieldNames)).ToArray();
    }

    /// <summary>Loads active field projections in key order.</summary>
    public Dictionary<string, object>[] GetEntityFieldsByKey(TKey[] keysToLoad, string[] includedFieldNames) {
      return this.GetEntitiesByKey(keysToLoad).Select((entity) => this.Fields(entity, includedFieldNames)).ToArray();
    }

    /// <summary>Counts visible live records.</summary>
    public int CountAll() { return this.Count(null); }

    /// <summary>Counts matching records.</summary>
    public int Count(ExpressionTree filter) { return this.GetEntities(filter, new string[0], int.MaxValue, 0).Length; }

    /// <summary>Checks whether a live record is currently visible.</summary>
    public bool ContainsKey(TKey key) { return this.Load(key) != null; }

    /// <summary>Publishes a new record if no prior visible version exists.
    /// Concurrent creates can still conflict; this is not a global uniqueness guarantee.</summary>
    public TKey TryAddEntity(TEntity entity) {
      TKey key = _KeySelector(entity);
      string[] heads;
      JToken keyToken = this.Key(key);
      _Store.Read(keyToken, out heads);
      if (heads.Length != 0) { return default(TKey); }
      _Store.Publish(keyToken, null, this.Serialize(entity), heads);
      return key;
    }

    /// <summary>Publishes changes against the tracked base or an explicit blind active-field replacement.</summary>
    private TEntity Update(TEntity entity, bool allowCreate) {
      TKey key = _KeySelector(entity);
      JToken keyToken = this.Key(key);
      JObject proposed = this.Serialize(entity);
      Snapshot snapshot;
      JObject original;
      JObject merged;
      string[] heads;
      if (_Snapshots.TryGetValue(entity, out snapshot)) {
        if (!JToken.DeepEquals(snapshot._Key, keyToken)) { throw new InvalidOperationException("Key changes are not supported."); }
        original = snapshot._Data;
        heads = snapshot._Heads;
        merged = (JObject)original.DeepClone();
        foreach (JProperty property in proposed.Properties()) {
          if (!JToken.DeepEquals(property.Value, snapshot._Projection[property.Name])) {
            merged[property.Name] = property.Value.DeepClone();
          }
        }
      } else {
        original = _Store.Read(keyToken, out heads);
        if (original == null && (!allowCreate || heads.Length != 0)) { return null; }
        merged = new JObject();
        if (original != null) { merged = (JObject)original.DeepClone(); }
        foreach (JProperty property in proposed.Properties()) {
          merged[property.Name] = property.Value.DeepClone();
        }
      }
      string[] publishedHeads = _Store.Publish(keyToken, original, merged, heads);
      // Reusing the same object must base the next edit on the accepted publication.
      _Snapshots.Remove(entity);
      _Snapshots.Add(entity, new Snapshot((JObject)merged.DeepClone(), proposed, publishedHeads, keyToken));
      return this.Materialize(merged, publishedHeads);
    }

    /// <summary>Publishes a full entity update or creates a new record.</summary>
    public TEntity AddOrUpdateEntity(TEntity entity) { return this.Update(entity, true); }

    /// <summary>Publishes an update without creating a missing record.</summary>
    public TEntity TryUpdateEntity(TEntity entity) { return this.Update(entity, false); }

    /// <summary>Applies an explicit field patch while retaining inactive fields.</summary>
    private Dictionary<string, object> Patch(Dictionary<string, object> fields, bool allowCreate) {
      foreach (string name in fields.Keys) {
        if (!_Fields.Contains(name)) { throw new ArgumentException("Unknown active field: " + name); }
      }
      if (_KeyFields.Any((name) => !fields.ContainsKey(name))) {
        if (allowCreate) { return null; }
        throw new ArgumentException("Key fields required.");
      }
      JObject patch = JObject.FromObject(fields);
      TEntity keyEntity = patch.ToObject<TEntity>();
      TKey key = _KeySelector(keyEntity);
      JToken keyToken = this.Key(key);
      string[] heads;
      JObject original = _Store.Read(keyToken, out heads);
      if (original == null && (!allowCreate || heads.Length != 0)) { return null; }
      JObject merged = new JObject();
      if (original != null) { merged = (JObject)original.DeepClone(); }
      foreach (JProperty property in patch.Properties()) { merged[property.Name] = property.Value.DeepClone(); }
      TEntity typed = this.Project(merged).ToObject<TEntity>();
      if (!JToken.DeepEquals(this.Key(_KeySelector(typed)), keyToken)) { throw new InvalidOperationException("Patch changes record identity."); }
      // Normalize supplied active fields only, preserving absent and hidden fields.
      JObject normalized = this.Serialize(typed);
      foreach (JProperty property in patch.Properties()) {
        merged[property.Name] = normalized[property.Name].DeepClone();
      }
      _Store.Publish(keyToken, original, merged, heads);
      Dictionary<string, object> difference = new Dictionary<string, object>();
      foreach (JProperty property in normalized.Properties()) {
        if (!JToken.DeepEquals(property.Value, patch[property.Name])) {
          difference.Add(property.Name, property.Value.ToObject<object>());
        }
      }
      return difference;
    }

    /// <summary>Upserts explicit fields.</summary>
    public Dictionary<string, object> AddOrUpdateEntityFields(Dictionary<string, object> fields) { return this.Patch(fields, true); }

    /// <summary>Updates explicit fields on an existing record.</summary>
    public Dictionary<string, object> TryUpdateEntityFields(Dictionary<string, object> fields) { return this.Patch(fields, false); }

    /// <summary>Publishes tombstones without physically deleting history.</summary>
    public TKey[] TryDeleteEntities(TKey[] keysToDelete) {
      List<TKey> deleted = new List<TKey>();
      foreach (TKey key in keysToDelete) {
        string[] heads;
        JToken keyToken = this.Key(key);
        JObject data = _Store.Read(keyToken, out heads);
        if (data == null) { continue; }
        _Store.Publish(keyToken, data, null, heads);
        deleted.Add(key);
      }
      return deleted.ToArray();
    }

    /// <summary>Returns detached full envelopes of the currently visible maximal versions, including unresolved branches.</summary>
    public JObject[] InspectHeads(TKey key) {
      JToken token = this.Key(key);
      JObject[] versions = _Store.ReadVersions(_Store.GetArea(token), token);
      string[] heads;
      VersionGraph.Resolve(versions, out heads, true);
      return versions.Where((version) => heads.Contains((string)version["id"])).ToArray();
    }

    /// <summary>Publishes an automatically resolved checkpoint only if multiple compatible heads exist.</summary>
    public bool Reconcile(TKey key) {
      JToken token = this.Key(key);
      string[] heads;
      JObject data = _Store.Read(token, out heads);
      if (heads.Length < 2) { return false; }
      _Store.Publish(token, data, data, heads, true, "checkpoint");
      return true;
    }

    /// <summary>Explicitly chooses a complete existing branch, preserving all other branches in immutable history.
    /// The caller must acknowledge exactly the inspected heads; newly arriving heads remain concurrent.</summary>
    public void ResolveConflict(TKey key, string[] expectedHeads, string selectedHead) {
      JObject[] heads = this.InspectHeads(key);
      string[] actual = heads.Select((version) => (string)version["id"]).OrderBy((id) => id, StringComparer.Ordinal).ToArray();
      if (actual.Length < 2 || !actual.SequenceEqual(expectedHeads.OrderBy((id) => id, StringComparer.Ordinal))) {
        throw new EntityConflictException("The visible heads have changed; inspect again.");
      }
      JObject selected = heads.Single((version) => (string)version["id"] == selectedHead);
      JObject data = selected["data"] as JObject;
      // Do not discard fields absent in the chosen branch. Ambiguous values require a later field-level resolver.
      if (data != null) {
        data = (JObject)data.DeepClone();
        foreach (JObject head in heads) {
          JObject other = head["data"] as JObject;
          if (other == null) { continue; }
          foreach (JProperty property in other.Properties()) {
            if (data.Property(property.Name) == null) { data.Add(property.Name, property.Value.DeepClone()); }
          }
        }
      }
      _Store.Publish(this.Key(key), null, data, actual, true, "resolution");
    }

    /// <summary>Resolves visible branches by explicitly supplying the desired values of conflicting fields.
    /// Nonconflicting changes are preserved; conflicting fields must be supplied by the caller.</summary>
    public void ResolveFields(TKey key, string[] expectedHeads, Dictionary<string, object> resolutions) {
      JToken token = this.Key(key);
      JObject[] versions = _Store.ReadVersions(_Store.GetArea(token), token);
      string[] heads;
      VersionGraph.Resolve(versions, out heads, true);
      if (heads.Length < 2 || !heads.SequenceEqual(expectedHeads.OrderBy((id) => id, StringComparer.Ordinal))) {
        throw new EntityConflictException("The visible heads have changed; inspect again.");
      }
      foreach (string name in resolutions.Keys) {
        if (!_Fields.Contains(name) || _KeyFields.Contains(name)) {
          throw new ArgumentException("Cannot resolve inactive or key field: " + name);
        }
      }
      JObject data = VersionGraph.ResolveFields(versions, JObject.FromObject(resolutions));
      if (!JToken.DeepEquals(this.Key(_KeySelector(this.Project(data).ToObject<TEntity>())), token)) {
        throw new InvalidOperationException("Resolution changes record identity.");
      }
      _Store.Publish(token, null, data, heads, true, "resolution");
    }

    /// <summary>Cross-key migration is deliberately unsupported.</summary>
    public bool TryUpdateKey(TKey currentKey, TKey newKey) { throw new NotSupportedException(); }
    /// <summary>Bulk mutations require a later partial-outcome protocol.</summary>
    public TKey[] Massupdate(ExpressionTree filter, Dictionary<string, object> fields) { throw new NotSupportedException(); }
    /// <summary>Bulk mutations require a later partial-outcome protocol.</summary>
    public TKey[] MassupdateByKeys(TKey[] keysToUpdate, Dictionary<string, object> fields) { throw new NotSupportedException(); }
    /// <summary>Text search is not yet supported.</summary>
    public TKey[] MassupdateBySearchExpression(string searchExpression, Dictionary<string, object> fields) { throw new NotSupportedException(); }
    /// <summary>Text search is not yet supported.</summary>
    public TEntity[] GetEntitiesBySearchExpression(string searchExpression, string[] sortedBy, int limit = 500, int skip = 0) { throw new NotSupportedException(); }
    /// <summary>Text search is not yet supported.</summary>
    public EntityRef<TKey>[] GetEntityRefsBySearchExpression(string searchExpression, string[] sortedBy, int limit = 500, int skip = 0) { throw new NotSupportedException(); }
    /// <summary>Text search is not yet supported.</summary>
    public Dictionary<string, object>[] GetEntityFieldsBySearchExpression(string searchExpression, string[] includedFieldNames, string[] sortedBy, int limit = 500, int skip = 0) { throw new NotSupportedException(); }
    /// <summary>Text search is not yet supported.</summary>
    public int CountBySearchExpression(string searchExpression) { throw new NotSupportedException(); }
  }
}
