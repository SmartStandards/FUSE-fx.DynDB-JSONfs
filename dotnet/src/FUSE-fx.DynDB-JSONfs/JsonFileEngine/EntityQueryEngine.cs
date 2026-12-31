using System;
using System.Collections.Generic;
using System.Data.Fuse.LinqSupport;
using System.Linq;
using System.Reflection;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Executes queries over detached resolved records using public FUSE query helpers.</summary>
  internal sealed class EntityQueryEngine<TEntity> where TEntity : class {
    private readonly Dictionary<string, PropertyInfo> _Properties;

    /// <summary>Builds a schema-restricted CLR projection map once per repository.</summary>
    internal EntityQueryEngine(string[] activeFields) {
      _Properties = typeof(TEntity).GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where((property) => property.CanRead && property.GetIndexParameters().Length == 0 && activeFields.Contains(property.Name))
        .ToDictionary((property) => property.Name, StringComparer.Ordinal);
    }

    /// <summary>Executes an unfiltered or empty-filter query. Nonempty trees require the upstream public mapper.</summary>
    internal TEntity[] Query(TEntity[] entities, ExpressionTree filter, string[] sortedBy, int limit, int skip) {
      if (filter != null && (filter.Negate || !filter.MatchAll ||
        (filter.Predicates != null && filter.Predicates.Count != 0) ||
        (filter.SubTree != null && filter.SubTree.Count != 0))) {
        throw new NotSupportedException("Nonempty FUSE filters require public ExpressionTreeMapper access.");
      }
      return entities.AsQueryable().ApplySorting(sortedBy).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Uses the original FUSE textual search, sorting and paging semantics.</summary>
    internal TEntity[] Search(TEntity[] entities, string searchExpression, string[] sortedBy, int limit, int skip) {
      return entities.AsQueryable().WhereContentContains(searchExpression).ApplySorting(sortedBy).ApplyPaging(limit, skip).ToArray();
    }

    /// <summary>Returns CLR property values, not JSON-converted approximations.
    /// This is a schema gate around ordinary property access until the shared mapper is public.</summary>
    internal Dictionary<string, object> Project(TEntity entity, string[] includedFields) {
      if (entity == null) { return null; }
      if (includedFields == null) { throw new ArgumentNullException(nameof(includedFields)); }
      Dictionary<string, object> result = new Dictionary<string, object>();
      foreach (string name in includedFields) {
        PropertyInfo property;
        if (!_Properties.TryGetValue(name, out property)) {
          throw new ArgumentException("Unknown active CLR field: " + name, nameof(includedFields));
        }
        result[name] = property.GetValue(entity, null);
      }
      return result;
    }
  }
}
