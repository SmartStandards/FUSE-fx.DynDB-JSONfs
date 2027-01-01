using System;
using System.Collections.Generic;
using System.Data.ModelDescription;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Native FUSE universal repository over JSON documents, without typed repository facades.</summary>
  public sealed class FilesystemUniversalRepository : IUniversalRepository {
    private readonly string _Origin;
    private readonly Dictionary<string, NativeEntityRepository> _Entities;

    /// <summary>Creates one native adapter per schema entity; no CLR entity types are required.</summary>
    internal FilesystemUniversalRepository(FilesystemAccessContext context, string origin) {
      _Origin = origin;
      _Entities = context.GetSchemaRoot().Entities.ToDictionary((entity) => entity.Name,
        (entity) => new NativeEntityRepository(context.GetStore(entity.Name), new SchemaRecordMapper(entity)), StringComparer.Ordinal);
    }

    /// <summary>Resolves an entity name in the active schema.</summary>
    private NativeEntityRepository Entity(string name) {
      NativeEntityRepository result;
      if (!_Entities.TryGetValue(name, out result)) { throw new ArgumentException("Unknown entity: " + name); }
      return result;
    }

    /// <summary>Accepts native dictionaries or JSON objects, not arbitrary runtime entity types.</summary>
    private Dictionary<string, object> Bag(object entity) {
      Dictionary<string, object> fields = entity as Dictionary<string, object>;
      if (fields != null) { return fields; }
      JObject json = entity as JObject;
      if (json != null) { return json.ToObject<Dictionary<string, object>>(); }
      throw new ArgumentException("Native entity must be a field dictionary or JObject.", nameof(entity));
    }

    /// <summary>Returns the technical origin identity.</summary>
    public string GetOriginIdentity() { return _Origin; }
    /// <summary>Reports only the implemented native capability subset.</summary>
    public RepositoryCapabilities GetCapabilities() {
      return new RepositoryCapabilities {
        CanReadContent = true, CanAddNewEntities = true, CanUpdateContent = true, CanDeleteEntities = true,
        RequiresExternalKeys = true, SupportsMassupdate = true, SupportsKeyUpdate = false,
        SupportsStringBasedSearchExpressions = true
      };
    }
    /// <summary>Lists all schema entities, whether or not a record exists.</summary>
    public string[] GetEntityNames() { return _Entities.Keys.OrderBy((name) => name, StringComparer.Ordinal).ToArray(); }
    /// <summary>Reads entities in key order.</summary>
    public object[] GetEntitiesByKey(string entityName, object[] keysToLoad) { return this.Entity(entityName).Load(keysToLoad); }
    /// <summary>Reads selected fields in key order.</summary>
    public Dictionary<string, object>[] GetEntityFieldsByKey(string entityName, object[] keysToLoad, string[] includedFieldNames) {
      return this.Entity(entityName).LoadFields(keysToLoad, includedFieldNames);
    }
    /// <summary>Reads references in key order.</summary>
    public EntityRef[] GetEntityRefsByKey(string entityName, object[] keysToLoad) { return this.Entity(entityName).LoadRefs(keysToLoad); }
    /// <summary>Scans native records, rejecting unsupported query features explicitly.</summary>
    public object[] GetEntities(string entityName, ExpressionTree filter, string[] sortedBy, int limit = 500, int skip = 0) {
      return this.Entity(entityName).Entities(filter, sortedBy, limit, skip);
    }
    /// <summary>Projects native records.</summary>
    public Dictionary<string, object>[] GetEntityFields(string entityName, ExpressionTree filter, string[] includedFieldNames, string[] sortedBy, int limit = 500, int skip = 0) {
      return this.Entity(entityName).Fields(filter, includedFieldNames, sortedBy, limit, skip);
    }
    /// <summary>Projects entity references.</summary>
    public EntityRef[] GetEntityRefs(string entityName, ExpressionTree filter, string[] sortedBy, int limit = 500, int skip = 0) {
      return this.Entity(entityName).Refs(filter, sortedBy, limit, skip);
    }
    /// <summary>Counts currently visible records.</summary>
    public int CountAll(string entityName) { return this.Entity(entityName).CountAll(); }
    /// <summary>Counts an unfiltered or empty-filter result.</summary>
    public int Count(string entityName, ExpressionTree filter) { return this.Entity(entityName).Scan(filter, new string[0], int.MaxValue, 0).Length; }
    /// <summary>Checks whether the given key has a visible record.</summary>
    public bool ContainsKey(string entityName, object key) { return this.Entity(entityName).Contains(key); }
    /// <summary>Publishes a new record with an external key.</summary>
    public object TryAddEntity(string entityName, object entity) { return this.Entity(entityName).Add(this.Bag(entity)); }
    /// <summary>Publishes a tracked update or creates a new record.</summary>
    public object AddOrUpdateEntity(string entityName, object entity) { return this.Entity(entityName).Update(this.Bag(entity), true, true); }
    /// <summary>Publishes an update without creating a missing record.</summary>
    public object TryUpdateEntity(string entityName, object entity) { return this.Entity(entityName).Update(this.Bag(entity), false, true); }
    /// <summary>Upserts explicit fields, retaining inactive data.</summary>
    public Dictionary<string, object> AddOrUpdateEntityFields(string entityName, Dictionary<string, object> fields) { return this.Entity(entityName).Patch(fields, true); }
    /// <summary>Updates explicit fields on an existing record.</summary>
    public Dictionary<string, object> TryUpdateEntityFields(string entityName, Dictionary<string, object> fields) { return this.Entity(entityName).Patch(fields, false); }
    /// <summary>Publishes tombstones for visible entities.</summary>
    public object[] TryDeleteEntities(string entityName, object[] keysToDelete) { return this.Entity(entityName).Delete(keysToDelete); }
    /// <summary>Executes the shared FUSE text-search pipeline.</summary>
    public object[] GetEntitiesBySearchExpression(string entityName, string searchExpression, string[] sortedBy, int limit = 500, int skip = 0) { return this.Entity(entityName).SearchEntities(searchExpression, sortedBy, limit, skip); }
    /// <summary>Executes the shared FUSE text-search pipeline.</summary>
    public EntityRef[] GetEntityRefsBySearchExpression(string entityName, string searchExpression, string[] sortedBy, int limit = 500, int skip = 0) { return this.Entity(entityName).SearchRefs(searchExpression, sortedBy, limit, skip); }
    /// <summary>Executes the shared FUSE text-search pipeline.</summary>
    public Dictionary<string, object>[] GetEntityFieldsBySearchExpression(string entityName, string searchExpression, string[] includedFieldNames, string[] sortedBy, int limit = 500, int skip = 0) { return this.Entity(entityName).SearchFields(searchExpression, includedFieldNames, sortedBy, limit, skip); }
    /// <summary>Executes the shared FUSE text-search pipeline.</summary>
    public int CountBySearchExpression(string entityName, string searchExpression) { return this.Entity(entityName).Search(searchExpression, new string[0], 0, 0).Length; }
    /// <summary>Applies a native non-atomic bulk patch with explicit partial outcomes.</summary>
    public object[] MassupdateByKeys(string entityName, object[] keysToUpdate, Dictionary<string, object> fields) { return this.Entity(entityName).MassupdateByKeys(keysToUpdate, fields); }
    /// <summary>Applies a native non-atomic bulk patch with explicit partial outcomes.</summary>
    public object[] Massupdate(string entityName, ExpressionTree filter, Dictionary<string, object> fields) { return this.Entity(entityName).Massupdate(filter, fields); }
    /// <summary>Applies a native non-atomic bulk patch with explicit partial outcomes.</summary>
    public object[] MassupdateBySearchExpression(string entityName, string searchExpression, Dictionary<string, object> fields) { return this.Entity(entityName).MassupdateBySearchExpression(searchExpression, fields); }
    /// <summary>Consolidates compatible heads without deleting any physical file.</summary>
    public bool Reconcile(string entityName, object key) {
      return this.Entity(entityName).Reconcile(key);
    }

    /// <summary>Compacts physical history only under explicit external maintenance guarantees.</summary>
    public HistoryCompactionResult CompactHistory(string entityName, object key, bool offlineMaintenanceConfirmed) {
      return this.Entity(entityName).CompactHistory(key, offlineMaintenanceConfirmed);
    }

    /// <summary>Cross-record key changes require a recoverable protocol.</summary>
    public bool TryUpdateKey(string entityName, object currentKey, object newKey) { throw new NotSupportedException(); }
  }
}
