using System;
using System.Collections.Generic;
using System.Data.Fuse.Convenience;
using System.Data.ModelDescription;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Maps schema-described fields and ordered key components without generating entity types.</summary>
  internal sealed class SchemaRecordMapper {
    private readonly Dictionary<string, FieldSchema> _Fields;
    private readonly string[] _Keys;
    private readonly string _Label;
    private static readonly Dictionary<string, Type> _ScalarTypes = new Dictionary<string, Type>(StringComparer.Ordinal) {
      { "String", typeof(string) }, { "Boolean", typeof(bool) }, { "Byte", typeof(byte) },
      { "SByte", typeof(sbyte) }, { "Int16", typeof(short) }, { "UInt16", typeof(ushort) },
      { "Int32", typeof(int) }, { "UInt32", typeof(uint) }, { "Int64", typeof(long) },
      { "UInt64", typeof(ulong) }, { "Single", typeof(float) }, { "Double", typeof(double) },
      { "Decimal", typeof(decimal) }, { "Guid", typeof(Guid) }, { "DateTime", typeof(DateTime) },
      { "DateTimeOffset", typeof(DateTimeOffset) }, { "TimeSpan", typeof(TimeSpan) },
      { "Byte[]", typeof(byte[]) }, { "Char", typeof(char) }
    };

    /// <summary>Creates a schema-bound mapping; primary-key order is authoritative.</summary>
    internal SchemaRecordMapper(EntitySchema schema) {
      _Fields = schema.Fields.ToDictionary((field) => field.Name, StringComparer.Ordinal);
      _Keys = schema.Indices.Single((index) => index.Name == schema.PrimaryKeyIndexName).MemberFieldNames.ToArray();
      if (_Keys.Length == 0 || _Keys.Distinct(StringComparer.Ordinal).Count() != _Keys.Length) {
        throw new ArgumentException("Invalid primary key definition.");
      }
      foreach (string key in _Keys) { this.Field(key); }
      FieldSchema label = schema.Fields.FirstOrDefault((field) => field.IdentityLabel);
      if (label != null) { _Label = label.Name; }
    }

    /// <summary>Looks up an active field, refusing retired and unknown fields.</summary>
    private FieldSchema Field(string name) {
      FieldSchema field;
      if (!_Fields.TryGetValue(name, out field)) {
        throw new ArgumentException("Unknown active field: " + name);
      }
      return field;
    }

    /// <summary>Converts a scalar to its schema-declared type without arbitrary CLR type activation.</summary>
    private object ConvertValue(string name, JToken token) {
      FieldSchema field = this.Field(name);
      if (token == null || token.Type == JTokenType.Null) { return null; }
      Type type;
      if (!_ScalarTypes.TryGetValue(field.Type, out type)) {
        throw new NotSupportedException("Native schema conversion is not supported for field type: " + field.Type);
      }
      // Reject implicit lossy numeric conversions, e.g. fractional values to integral keys.
      if ((type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
          type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong)) &&
          token.Type == JTokenType.Float) {
        decimal value = token.Value<decimal>();
        if (decimal.Truncate(value) != value) {
          throw new ArgumentException("Fractional value for integral field: " + name);
        }
      }
      return token.ToObject(type, JsonSerializer.Create(new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None }));
    }

    /// <summary>Builds a typed access to a schema field for the original FUSE predicate builder.</summary>
    internal Expression BuildFieldAccess(ParameterExpression record, string name) {
      FieldSchema field = this.Field(name);
      Type type;
      if (!_ScalarTypes.TryGetValue(field.Type, out type)) {
        throw new NotSupportedException("Unsupported native query field type: " + field.Type);
      }
      if (!field.Required && type.IsValueType) {
        type = typeof(Nullable<>).MakeGenericType(type);
      }
      MethodInfo method = typeof(SchemaRecordMapper).GetMethod(nameof(ReadQueryValue), BindingFlags.Instance | BindingFlags.NonPublic);
      return Expression.Convert(Expression.Call(Expression.Constant(this), method, record, Expression.Constant(name)), type);
    }

    /// <summary>Reads a schema-typed scalar without generating an entity class.</summary>
    private object ReadQueryValue(JObject record, string name) {
      object value = this.ConvertValue(name, record[name]);
      FieldSchema field = this.Field(name);
      Type type;
      if (value == null && field.Required && _ScalarTypes.TryGetValue(field.Type, out type) && type.IsValueType) {
        return Activator.CreateInstance(type);
      }
      return value;
    }

    /// <summary>Returns effective search metadata from the active runtime schema.
    /// Explicit nonzero filterability takes precedence; absent metadata uses the
    /// FUSE default for otherwise unannotated records. System-internal fields are excluded.
    /// </summary>
    internal KeyValuePair<string, Filterability>[] SearchFields() {
      bool explicitSelection = _Fields.Values.Any((field) => field.Filterable != 0);
      List<KeyValuePair<string, Filterability>> result = new List<KeyValuePair<string, Filterability>>();
      foreach (FieldSchema field in _Fields.Values) {
        if (field.SystemInternal) { continue; }
        Type type;
        if (!_ScalarTypes.TryGetValue(field.Type, out type)) { continue; }
        Filterability mode = (Filterability)field.Filterable;
        if (!explicitSelection) {
          mode = Filterability.ExactMatch;
          if (type == typeof(string)) { mode = Filterability.Substring; }
        }
        if (mode != Filterability.None) {
          result.Add(new KeyValuePair<string, Filterability>(field.Name, mode));
        }
      }
      return result.ToArray();
    }

    /// <summary>Normalizes an incoming scalar or ordered FUSE composite key.</summary>
    internal JToken Key(object key) {
      if (key == null) { throw new ArgumentNullException(nameof(key)); }
      object[] values = key as object[];
      if (values == null) { values = key.GetKeyFieldValues(); }
      if (values.Length != _Keys.Length) { throw new ArgumentException("Incorrect key component count."); }
      JArray result = new JArray();
      for (int i = 0; i < _Keys.Length; i++) {
        if (values[i] == null) { throw new ArgumentException("Null primary key component."); }
        object value = this.ConvertValue(_Keys[i], JToken.FromObject(values[i]));
        if (value == null) { throw new ArgumentException("Null primary key component."); }
        result.Add(VersionCodec.Canonical(JToken.FromObject(value)));
      }
      return result;
    }

    /// <summary>Extracts primary-key values in schema index order.</summary>
    internal object GetKey(JObject data) {
      object[] values = new object[_Keys.Length];
      for (int i = 0; i < _Keys.Length; i++) {
        values[i] = this.ConvertValue(_Keys[i], data[_Keys[i]]);
        if (values[i] == null) { throw new ArgumentException("Missing key field: " + _Keys[i]); }
      }
      if (values.Length == 1) { return values[0]; }
      return values;
    }

    /// <summary>Checks whether all key fields are supplied.</summary>
    internal bool HasKey(JObject data) {
      return _Keys.All((name) => data[name] != null && data[name].Type != JTokenType.Null);
    }

    /// <summary>Validates and normalizes a bulk patch without permitting identity changes.</summary>
    internal JObject NormalizeBulkPatch(Dictionary<string, object> fields) {
      if (fields == null) { throw new ArgumentNullException(nameof(fields)); }
      foreach (string name in fields.Keys) {
        this.Field(name);
        if (_Keys.Contains(name)) { throw new ArgumentException("Cannot massupdate key field: " + name, nameof(fields)); }
      }
      return this.Normalize(JObject.FromObject(fields, JsonSerializer.Create(new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None })));
    }

    /// <summary>Normalizes explicit active field values and preserves absent fields.</summary>
    internal JObject Normalize(JObject data) {
      JObject result = new JObject();
      foreach (JProperty property in data.Properties()) {
        object value = this.ConvertValue(property.Name, property.Value);
        if (value == null) {
          result.Add(property.Name, JValue.CreateNull());
        } else {
          result.Add(property.Name, VersionCodec.Canonical(JToken.FromObject(value)));
        }
      }
      return result;
    }

    /// <summary>Projects active schema fields directly to a dictionary.</summary>
    internal Dictionary<string, object> Project(JObject data, string[] fields) {
      if (data == null) { return null; }
      Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
      string[] names = fields;
      if (names == null) { names = _Fields.Keys.ToArray(); }
      foreach (string name in names) { result[name] = this.ConvertValue(name, data[name]); }
      return result;
    }

    /// <summary>Creates a schema-based entity reference without an entity CLR type.</summary>
    internal EntityRef Reference(JObject data) {
      if (data == null) { return null; }
      string label = string.Empty;
      if (_Label != null) {
        object value = this.ConvertValue(_Label, data[_Label]);
        if (value != null) { label = value.ToString(); }
      }
      return new EntityRef(this.GetKey(data), label);
    }
  }
}
