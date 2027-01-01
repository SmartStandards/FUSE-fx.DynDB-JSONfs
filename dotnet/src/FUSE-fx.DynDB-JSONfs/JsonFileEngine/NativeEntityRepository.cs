using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Data.Fuse.LinqSupport;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Schema-only access to the same immutable entity store used by typed adapters.</summary>
  internal sealed class NativeEntityRepository {
    private readonly VersionedEntityStore _Store;
    private readonly SchemaRecordMapper _Mapper;
    private readonly ConditionalWeakTable<Dictionary<string, object>, Snapshot> _Snapshots = new ConditionalWeakTable<Dictionary<string, object>, Snapshot>();

    private sealed class Snapshot {
      internal readonly JObject _Data;
      internal readonly JObject _Projection;
      internal readonly JToken _Key;
      internal readonly string[] _Heads;
      /// <summary>Captures a detached fieldbag's causal base.</summary>
      internal Snapshot(JObject data, JObject projection, JToken key, string[] heads) {
        _Data = data;
        _Projection = projection;
        _Key = key;
        _Heads = heads;
      }
    }

    /// <summary>Binds a native repository to shared storage and schema.</summary>
    internal NativeEntityRepository(VersionedEntityStore store, SchemaRecordMapper mapper) {
      _Store = store;
      _Mapper = mapper;
    }

    /// <summary>Returns a detached full fieldbag and records its original causal base.</summary>
    private Dictionary<string, object> Materialize(JObject data, string[] heads) {
      if (data == null) { return null; }
      Dictionary<string, object> fields = _Mapper.Project(data, null);
      _Snapshots.Add(fields, new Snapshot((JObject)data.DeepClone(), _Mapper.Normalize(JObject.FromObject(fields)),
        _Mapper.Key(_Mapper.GetKey(data)), heads));
      return fields;
    }

    /// <summary>Loads full fieldbags in requested key order.</summary>
    internal object[] Load(object[] keys) {
      return keys.Select((key) => {
        string[] heads;
        JObject data = _Store.Read(_Mapper.Key(key), out heads);
        return (object)this.Materialize(data, heads);
      }).ToArray();
    }

    /// <summary>Reads selected fields without materializing a CLR entity or a full fieldbag.</summary>
    internal Dictionary<string, object>[] LoadFields(object[] keys, string[] fields) {
      return keys.Select((key) => {
        string[] heads;
        return _Mapper.Project(_Store.Read(_Mapper.Key(key), out heads), fields);
      }).ToArray();
    }

    /// <summary>Reads references directly from resolved JSON.</summary>
    internal EntityRef[] LoadRefs(object[] keys) {
      return keys.Select((key) => {
        string[] heads;
        return _Mapper.Reference(_Store.Read(_Mapper.Key(key), out heads));
      }).ToArray();
    }

    /// <summary>Checks the currently visible record lifecycle.</summary>
    internal bool Contains(object key) {
      string[] heads;
      return _Store.Read(_Mapper.Key(key), out heads) != null;
    }

    /// <summary>Counts visible records without constructing entity instances.</summary>
    internal int CountAll() {
      return _Store.ReadAll().Length;
    }

    /// <summary>Executes canonical structured predicates directly over JSON records.</summary>
    internal KeyValuePair<JObject, string[]>[] Scan(ExpressionTree filter, string[] sortedBy, int limit, int skip) {
      IEnumerable<KeyValuePair<JObject, string[]>> rows;
      if (filter == null) {
        rows = _Store.ReadAll();
      } else {
        Func<JObject, bool> predicate = ExpressionTreeMapper.BuildLinqExpressionFromTree<JObject>(
          filter, true, _Mapper.BuildFieldAccess).Compile();
        // Culture-sensitive case conversion is part of the original FUSE semantics.
        string identity = "filter:" + System.Globalization.CultureInfo.CurrentCulture.Name + ":" +
          VersionCodec.Canonical(JObject.FromObject(filter, Newtonsoft.Json.JsonSerializer.Create(
            new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.None })))
          .ToString(Newtonsoft.Json.Formatting.None);
        rows = _Store.ReadMatching(VersionCodec.Hash(identity), predicate);
      }
      return this.OrderAndPage(rows, sortedBy, limit, skip);
    }

    /// <summary>Applies the shared FUSE sorting grammar and typed comparators to resolved JSON rows.</summary>
    private KeyValuePair<JObject, string[]>[] OrderAndPage(IEnumerable<KeyValuePair<JObject, string[]>> rows, string[] sortedBy, int limit, int skip) {
      // The record accessor works on JObject; substitute its parameter with the row's document.
      return rows.ApplySorting(sortedBy, this.BuildRowFieldAccess).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Adapts the schema field expression to the storage row without materializing a fieldbag.</summary>
    private Expression BuildRowFieldAccess(ParameterExpression row, string field) {
      ParameterExpression document = Expression.Parameter(typeof(JObject), "document");
      Expression access = _Mapper.BuildFieldAccess(document, field);
      return new RowParameterVisitor(document, Expression.Property(row, "Key")).Visit(access);
    }

    private sealed class RowParameterVisitor : ExpressionVisitor {
      private readonly ParameterExpression _Parameter;
      private readonly Expression _Replacement;
      /// <summary>Replaces the document parameter with a row accessor.</summary>
      internal RowParameterVisitor(ParameterExpression parameter, Expression replacement) {
        _Parameter = parameter;
        _Replacement = replacement;
      }
      /// <summary>Substitutes only the designated parameter.</summary>
      protected override Expression VisitParameter(ParameterExpression node) {
        if (node == _Parameter) { return _Replacement; }
        return base.VisitParameter(node);
      }
    }

    /// <summary>Executes canonical FUSE text search over schema-defined fields.</summary>
    internal KeyValuePair<JObject, string[]>[] Search(string text, string[] sortedBy, int limit, int skip) {
      Func<JObject, bool> predicate = TextualSearchExpressionHelper.BuildSearchExpression<JObject>(
        text, _Mapper.SearchFields(), _Mapper.BuildFieldAccess).Compile();
      string identity = "search:" + System.Globalization.CultureInfo.CurrentCulture.Name + ":" + text;
      return this.OrderAndPage(_Store.ReadMatching(VersionCodec.Hash(identity), predicate), sortedBy, limit, skip);
    }

    /// <summary>Returns native search results with tracked causal bases.</summary>
    internal object[] SearchEntities(string text, string[] sortedBy, int limit, int skip) {
      return this.Search(text, sortedBy, limit, skip).Select((row) => (object)this.Materialize(row.Key, row.Value)).ToArray();
    }

    /// <summary>Returns selected fields of matching records.</summary>
    internal Dictionary<string, object>[] SearchFields(string text, string[] fields, string[] sortedBy, int limit, int skip) {
      return this.Search(text, sortedBy, limit, skip).Select((row) => _Mapper.Project(row.Key, fields)).ToArray();
    }

    /// <summary>Returns references of matching records.</summary>
    internal EntityRef[] SearchRefs(string text, string[] sortedBy, int limit, int skip) {
      return this.Search(text, sortedBy, limit, skip).Select((row) => _Mapper.Reference(row.Key)).ToArray();
    }

    /// <summary>Materializes native fieldbags for an unfiltered scan.</summary>
    internal object[] Entities(ExpressionTree filter, string[] sortedBy, int limit, int skip) {
      return this.Scan(filter, sortedBy, limit, skip).Select((row) => (object)this.Materialize(row.Key, row.Value)).ToArray();
    }

    /// <summary>Projects native fields without a typed intermediate object.</summary>
    internal Dictionary<string, object>[] Fields(ExpressionTree filter, string[] fields, string[] sortedBy, int limit, int skip) {
      return this.Scan(filter, sortedBy, limit, skip).Select((row) => _Mapper.Project(row.Key, fields)).ToArray();
    }

    /// <summary>Projects native references directly from JSON.</summary>
    internal EntityRef[] Refs(ExpressionTree filter, string[] sortedBy, int limit, int skip) {
      return this.Scan(filter, sortedBy, limit, skip).Select((row) => _Mapper.Reference(row.Key)).ToArray();
    }

    /// <summary>Publishes a new record with an externally supplied key.</summary>
    internal object Add(Dictionary<string, object> fields) {
      JObject proposed = _Mapper.Normalize(JObject.FromObject(fields));
      if (!_Mapper.HasKey(proposed)) { return null; }
      object key = _Mapper.GetKey(proposed);
      JToken token = _Mapper.Key(key);
      string[] heads;
      _Store.Read(token, out heads);
      if (heads.Length != 0) { return null; }
      _Store.Publish(token, null, proposed, heads);
      return key;
    }

    /// <summary>Updates supplied active values against the original tracked base or latest visible base.</summary>
    internal Dictionary<string, object> Update(Dictionary<string, object> fields, bool allowCreate, bool tracked) {
      JObject proposed = _Mapper.Normalize(JObject.FromObject(fields));
      if (!_Mapper.HasKey(proposed)) {
        if (allowCreate) { return null; }
        throw new ArgumentException("Key fields required.");
      }
      JToken token = _Mapper.Key(_Mapper.GetKey(proposed));
      JObject original;
      string[] heads;
      Snapshot snapshot;
      if (tracked && _Snapshots.TryGetValue(fields, out snapshot)) {
        if (!JToken.DeepEquals(snapshot._Key, token)) { throw new InvalidOperationException("Key changes are not supported."); }
        original = snapshot._Data;
        heads = snapshot._Heads;
        foreach (JProperty property in proposed.Properties().ToArray()) {
          if (JToken.DeepEquals(property.Value, snapshot._Projection[property.Name])) { property.Remove(); }
        }
      } else {
        original = _Store.Read(token, out heads);
        if (original == null && (!allowCreate || heads.Length != 0)) { return null; }
      }
      JObject merged = new JObject();
      if (original != null) { merged = (JObject)original.DeepClone(); }
      foreach (JProperty property in proposed.Properties()) { merged[property.Name] = property.Value.DeepClone(); }
      string[] published = _Store.Publish(token, original, merged, heads);
      if (tracked) {
        _Snapshots.Remove(fields);
        _Snapshots.Add(fields, new Snapshot((JObject)merged.DeepClone(), _Mapper.Normalize(JObject.FromObject(fields)), token, published));
      }
      return this.Materialize(merged, published);
    }

    /// <summary>Returns only field values different from the submitted fieldbag.</summary>
    internal Dictionary<string, object> Patch(Dictionary<string, object> fields, bool allowCreate) {
      Dictionary<string, object> result = this.Update(fields, allowCreate, false);
      if (result == null) { return null; }
      return result.Where((pair) => !fields.ContainsKey(pair.Key) || !object.Equals(fields[pair.Key], pair.Value))
        .ToDictionary((pair) => pair.Key, (pair) => pair.Value, StringComparer.Ordinal);
    }

    /// <summary>Applies a schema-normalized patch to existing records without typed intermediates.</summary>
    internal object[] MassupdateByKeys(object[] keys, Dictionary<string, object> fields) {
      JObject patch = _Mapper.NormalizeBulkPatch(fields);
      return _Store.ApplyBulk(keys, _Mapper.Key, (record) => {
        foreach (JProperty property in patch.Properties()) { record[property.Name] = property.Value.DeepClone(); }
        return record;
      });
    }

    /// <summary>Updates the keys selected by the native canonical filter.</summary>
    internal object[] Massupdate(ExpressionTree filter, Dictionary<string, object> fields) {
      return this.MassupdateByKeys(this.Scan(filter, new string[0], 0, 0).Select((row) => _Mapper.GetKey(row.Key)).ToArray(), fields);
    }

    /// <summary>Updates the keys selected by the native canonical text search.</summary>
    internal object[] MassupdateBySearchExpression(string search, Dictionary<string, object> fields) {
      return this.MassupdateByKeys(this.Search(search, new string[0], 0, 0).Select((row) => _Mapper.GetKey(row.Key)).ToArray(), fields);
    }

    /// <summary>Consolidates compatible native heads.</summary>
    internal bool Reconcile(object key) {
      return _Store.Reconcile(_Mapper.Key(key));
    }

    /// <summary>Compacts native physical history during externally quiesced maintenance.</summary>
    internal HistoryCompactionResult CompactHistory(object key, bool offlineMaintenanceConfirmed) {
      return _Store.CompactHistory(_Mapper.Key(key), offlineMaintenanceConfirmed);
    }

    /// <summary>Publishes tombstones for currently visible keys.</summary>
    internal object[] Delete(object[] keys) {
      List<object> deleted = new List<object>();
      foreach (object key in keys) {
        JToken token = _Mapper.Key(key);
        string[] heads;
        JObject data = _Store.Read(token, out heads);
        if (data == null) { continue; }
        _Store.Publish(token, data, null, heads);
        deleted.Add(key);
      }
      return deleted.ToArray();
    }
  }
}
