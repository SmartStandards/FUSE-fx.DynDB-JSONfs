using System.Threading;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Immutable cumulative counters for one database context.
  /// A snapshot is not an atomic transaction across counters.
  /// Counts represent engine operations, not provider-internal network requests.
  /// </summary>
  public sealed class DatabaseDiagnostics {
    private readonly long _ListingCalls;
    public long ListingCalls { get { return _ListingCalls; } }
    private readonly long _VersionReadAttempts;
    public long VersionReadAttempts { get { return _VersionReadAttempts; } }
    private readonly long _VersionReads;
    public long VersionReads { get { return _VersionReads; } }
    private readonly long _BytesRead;
    public long BytesRead { get { return _BytesRead; } }
    private readonly long _PublicationAttempts;
    public long PublicationAttempts { get { return _PublicationAttempts; } }
    private readonly long _Publications;
    public long Publications { get { return _Publications; } }
    private readonly long _BytesPublished;
    public long BytesPublished { get { return _BytesPublished; } }
    private readonly long _BodyCacheHits;
    public long BodyCacheHits { get { return _BodyCacheHits; } }
    private readonly long _BodyCacheMisses;
    public long BodyCacheMisses { get { return _BodyCacheMisses; } }
    private readonly long _ResolvedCacheHits;
    public long ResolvedCacheHits { get { return _ResolvedCacheHits; } }
    private readonly long _GraphResolutions;
    public long GraphResolutions { get { return _GraphResolutions; } }
    private readonly long _PredicateEvaluations;
    public long PredicateEvaluations { get { return _PredicateEvaluations; } }
    private readonly long _PredicateExclusions;
    public long PredicateExclusions { get { return _PredicateExclusions; } }
    private readonly long _NoOpPublications;
    public long NoOpPublications { get { return _NoOpPublications; } }
    /// <summary>Captures a detached diagnostic snapshot.</summary>
    internal DatabaseDiagnostics(long[] values) {
      _ListingCalls = values[0];
      _VersionReadAttempts = values[1];
      _VersionReads = values[2];
      _BytesRead = values[3];
      _PublicationAttempts = values[4];
      _Publications = values[5];
      _BytesPublished = values[6];
      _BodyCacheHits = values[7];
      _BodyCacheMisses = values[8];
      _ResolvedCacheHits = values[9];
      _GraphResolutions = values[10];
      _PredicateEvaluations = values[11];
      _PredicateExclusions = values[12];
      _NoOpPublications = values[13];
    }
  }

  /// <summary>Thread-safe lightweight counters shared by all adapters in a context.</summary>
  internal sealed class DiagnosticCounters {
    private readonly long[] _Values = new long[14];
    internal enum Counter {
      ListingCalls = 0,
      VersionReadAttempts = 1,
      VersionReads = 2,
      BytesRead = 3,
      PublicationAttempts = 4,
      Publications = 5,
      BytesPublished = 6,
      BodyCacheHits = 7,
      BodyCacheMisses = 8,
      ResolvedCacheHits = 9,
      GraphResolutions = 10,
      PredicateEvaluations = 11,
      PredicateExclusions = 12,
      NoOpPublications = 13
    }

    /// <summary>Records an operation or byte count without retaining record data.</summary>
    internal void Add(Counter counter, long amount = 1) {
      Interlocked.Add(ref _Values[(int)counter], amount);
    }

    /// <summary>Reads all cumulative counters without resetting concurrent operations.</summary>
    internal DatabaseDiagnostics Snapshot() {
      long[] values = new long[_Values.Length];
      for (int i = 0; i < values.Length; i++) {
        values[i] = Interlocked.Read(ref _Values[i]);
      }
      return new DatabaseDiagnostics(values);
    }
  }
}
