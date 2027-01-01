using System;
using System.Collections.Generic;
using System.Data.ModelDescription;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Reports a schema evolution that cannot safely share the same logical database.</summary>
  public sealed class SchemaCompatibilityException : InvalidOperationException {
    /// <summary>Creates a schema compatibility error with the violated invariant.</summary>
    public SchemaCompatibilityException(string message) : base(message) { }
  }

  /// <summary>Validates pairwise compatibility of independent schema projections.
  /// No global active schema or mutable schema head is required.
  /// </summary>
  internal static class SchemaCompatibilityGuard {
    /// <summary>Rejects ambiguous local entity names, field names and key definitions.</summary>
    internal static void Validate(SchemaRoot schema) {
      if (schema == null || schema.Entities == null) { throw new SchemaCompatibilityException("Schema entities required."); }
      HashSet<string> entities = new HashSet<string>(StringComparer.Ordinal);
      foreach (EntitySchema entity in schema.Entities) {
        if (entity == null || string.IsNullOrWhiteSpace(entity.Name) || !entities.Add(entity.Name)) {
          throw new SchemaCompatibilityException("Duplicate or invalid entity name.");
        }
        if (entity.Fields == null) { throw new SchemaCompatibilityException("Missing fields: " + entity.Name); }
        HashSet<string> fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (FieldSchema field in entity.Fields) {
          if (field == null || string.IsNullOrWhiteSpace(field.Name) || string.IsNullOrWhiteSpace(field.Type) || !fields.Add(field.Name)) {
            throw new SchemaCompatibilityException("Invalid or duplicate field in: " + entity.Name);
          }
        }
        string[] keys = GetKeys(entity);
        if (keys.Length == 0 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length || keys.Any((key) => !fields.Contains(key))) {
          throw new SchemaCompatibilityException("Invalid primary key: " + entity.Name);
        }
      }
    }

    /// <summary>Returns the ordered primary identity fields.</summary>
    private static string[] GetKeys(EntitySchema entity) {
      if (entity.Indices == null) { throw new SchemaCompatibilityException("Missing indices: " + entity.Name); }
      // A primary identity is defined by its members, not the label of the index.
      if (entity.Indices.Count((index) => index.Name == entity.PrimaryKeyIndexName) != 1) {
        throw new SchemaCompatibilityException("Missing or ambiguous primary identity: " + entity.Name);
      }
      string[] keys = entity.Indices.Single((index) => index.Name == entity.PrimaryKeyIndexName).MemberFieldNames;
      if (keys == null) { throw new SchemaCompatibilityException("Missing primary key members: " + entity.Name); }
      return keys;
    }

    /// <summary>Checks two projections symmetrically, including optional additions and hidden fields.</summary>
    internal static void EnsureCompatible(SchemaRoot first, SchemaRoot second) {
      Validate(first);
      Validate(second);
      foreach (EntitySchema entity in first.Entities) {
        EntitySchema other = second.Entities.FirstOrDefault((item) => item.Name == entity.Name);
        if (other == null) { continue; }
        string[] keys = GetKeys(entity);
        if (!keys.SequenceEqual(GetKeys(other), StringComparer.Ordinal)) {
          throw new SchemaCompatibilityException("Primary key members or order differ: " + entity.Name);
        }
        foreach (FieldSchema field in entity.Fields) {
          FieldSchema counterpart = other.Fields.FirstOrDefault((item) => item.Name == field.Name);
          if (counterpart == null) {
            if (field.Required && !keys.Contains(field.Name)) {
              throw new SchemaCompatibilityException("Required field is absent from another projection: " + entity.Name + "." + field.Name);
            }
            continue;
          }
          if (!string.Equals(field.Type, counterpart.Type, StringComparison.Ordinal) || field.Required != counterpart.Required) {
            throw new SchemaCompatibilityException("Field type or requiredness differs: " + entity.Name + "." + field.Name);
          }
        }
        foreach (FieldSchema field in other.Fields) {
          if (field.Required && !entity.Fields.Any((item) => item.Name == field.Name)) {
            throw new SchemaCompatibilityException("Required field is absent from another projection: " + entity.Name + "." + field.Name);
          }
        }
      }
    }
  }

  /// <summary>Immutable schema registry for a logical database, with pairwise admission checks.</summary>
  internal sealed class SchemaRegistry {
    private readonly AfsVersionStorage _Storage;
    private readonly string _Area;
    private readonly Dictionary<string, SchemaRoot> _Known = new Dictionary<string, SchemaRoot>(StringComparer.Ordinal);
    private readonly object _Gate = new object();

    /// <summary>Binds the registry to the same immutable storage as records.</summary>
    internal SchemaRegistry(AfsVersionStorage storage, string databaseRoot) {
      _Storage = storage;
      _Area = databaseRoot + "/schemas";
    }

    /// <summary>Loads all registered schema identities and validates their contents against each other and the candidate.</summary>
    internal void Check(SchemaRoot candidate) {
      lock (_Gate) {
        SchemaCompatibilityGuard.Validate(candidate);
        foreach (string area in _Storage.ListAreas(_Area)) {
          string id = area.Substring(_Area.Length + 1);
          foreach (string path in _Storage.List(area)) {
            SchemaRoot schema;
            if (!_Known.TryGetValue(path, out schema)) {
              JObject document = VersionCodec.Decode(_Storage.Read(path));
              if (VersionCodec.Hash(VersionCodec.Canonical(document).ToString(Formatting.None)) != id) {
                throw new InvalidDataException("Schema fingerprint mismatch: " + path);
              }
              schema = document.ToObject<SchemaRoot>(JsonSerializer.Create(new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None }));
              SchemaCompatibilityGuard.Validate(schema);
              _Known.Add(path, schema);
            }
          }
        }
        SchemaRoot[] schemas = _Known.Values.ToArray();
        for (int i = 0; i < schemas.Length; i++) {
          SchemaCompatibilityGuard.EnsureCompatible(candidate, schemas[i]);
          for (int j = 0; j < i; j++) { SchemaCompatibilityGuard.EnsureCompatible(schemas[i], schemas[j]); }
        }
      }
    }
  }
}
