using System;
using System.Collections.Generic;
using System.Data.Fuse.LinqSupport;
using System.Linq;
using System.Reflection;
using System.Data.Fuse.Convenience;
using System.Linq.Expressions;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Executes queries over detached resolved records using public FUSE query helpers.</summary>
  internal sealed class EntityQueryEngine<TEntity> where TEntity : class {
    private readonly Dictionary<string, PropertyInfo> _Properties;
    private readonly EntityToDictionaryMapper<TEntity> _Mapper = new EntityToDictionaryMapper<TEntity>();

    /// <summary>Builds a schema-restricted CLR projection map once per repository.</summary>
    internal EntityQueryEngine(string[] activeFields) {
      _Properties = typeof(TEntity).GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where((property) => property.CanRead && property.GetIndexParameters().Length == 0 && activeFields.Contains(property.Name))
        .ToDictionary((property) => property.Name, StringComparer.Ordinal);
    }

    /// <summary>Executes the original FUSE structured filter, followed by sorting and paging.</summary>
    internal TEntity[] Query(TEntity[] entities, ExpressionTree filter, string[] sortedBy, int limit, int skip) {
      this.ValidateSort(sortedBy);
      IEnumerable<TEntity> result = entities;
      if (filter != null) {
        this.ValidateFilter(filter);
        Func<TEntity, bool> predicate = ExpressionTreeMapper.BuildLinqExpressionFromTree<TEntity>(filter, true).Compile();
        result = result.Where(predicate);
      }
      return result.AsQueryable().ApplySorting(sortedBy).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Rejects inactive root fields before invoking the canonical evaluator.</summary>
    private void ValidateFilter(ExpressionTree filter) {
      if (filter.Predicates != null) {
        foreach (FieldPredicate predicate in filter.Predicates) {
          this.ValidateField(predicate.FieldName);
        }
      }
      if (filter.SubTree != null) {
        foreach (ExpressionTree child in filter.SubTree) { this.ValidateFilter(child); }
      }
    }

    /// <summary>Checks the active root field; extension field expressions require separate schema validation.</summary>
    private void ValidateField(string name) {
      if (string.IsNullOrEmpty(name)) { throw new ArgumentException("Field name required."); }
      string root = name.Split('.')[0];
      if (!_Properties.ContainsKey(root)) { throw new ArgumentException("Unknown active field: " + name); }
    }

    /// <summary>Validates sorting without changing the FUSE sort grammar.</summary>
    private void ValidateSort(string[] sortedBy) {
      if (sortedBy == null) { return; }
      foreach (string field in sortedBy) {
        string path;
        bool descending;
        if (RepositoryExpressionExtensions.TryParseSortField(field, out path, out descending)) {
          this.ValidateField(path);
        }
      }
    }

    /// <summary>Uses the original FUSE textual search, sorting and paging semantics.</summary>
    internal TEntity[] Search(TEntity[] entities, string searchExpression, string[] sortedBy, int limit, int skip) {
      this.ValidateSort(sortedBy);
      return entities.AsQueryable().WhereContentContains(searchExpression).ApplySorting(sortedBy).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Returns CLR property values, not JSON-converted approximations.
    /// This is a schema gate around ordinary property access until the shared mapper is public.</summary>
    internal Dictionary<string, object> Project(TEntity entity, string[] includedFields) {
      if (entity == null) { return null; }
      if (includedFields == null) { throw new ArgumentNullException(nameof(includedFields)); }
      foreach (string name in includedFields) {
        PropertyInfo property;
        if (!_Properties.TryGetValue(name, out property)) {
          throw new ArgumentException("Unknown active CLR field: " + name, nameof(includedFields));
        }
      }
      return _Mapper.MapEntityToDictionary(entity, includedFields);
    }
  }
}
