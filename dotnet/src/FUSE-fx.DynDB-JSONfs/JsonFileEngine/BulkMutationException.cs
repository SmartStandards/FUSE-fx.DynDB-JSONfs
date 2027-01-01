using System;
using System.IO;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>A non-atomic bulk mutation stopped after a provider or data failure.</summary>
  public sealed class BulkMutationException<TKey> : IOException {
    private readonly TKey[] _CompletedKeys;
    private readonly TKey _FailedKey;
    public TKey[] CompletedKeys { get { return (TKey[])_CompletedKeys.Clone(); } }
    public TKey FailedKey { get { return _FailedKey; } }

    /// <summary>Preserves the successfully processed keys and the original failure.</summary>
    internal BulkMutationException(TKey[] completedKeys, TKey failedKey, Exception inner)
      : base("Bulk mutation stopped; earlier successful mutations are not rolled back.", inner) {
      _CompletedKeys = (TKey[])completedKeys.Clone();
      _FailedKey = failedKey;
    }
  }
}
