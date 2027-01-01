using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstraction;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Immutable document transport through the existing AFS contract.</summary>
  internal sealed class AfsVersionStorage : IDisposable {
    private readonly IAfsRepository _Repository;
    private readonly int _MaxBytes;
    private readonly DiagnosticCounters _Diagnostics;
    private readonly bool _UseBatchedInventory;
    private readonly object _PublicationGate = new object();
    private readonly Dictionary<string, byte[]> _PendingVisibility = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    private readonly long _MaxPendingBytes;
    private long _PendingBytes;
    private readonly Queue<string> _Queued = new Queue<string>();
    private readonly HashSet<string> _QueuedKeys = new HashSet<string>(StringComparer.Ordinal);
    private readonly DatabaseWriteMode _WriteMode;
    private readonly WriteBehindJournal _Journal;
    private bool _Disposed;
    private readonly int _FlushBatchSize;
    private readonly long _RetryDelayTicks;
    private Task _FlushTask;
    private Exception _LastFlushError;
    private long _NextAttempt;
    private bool _Closing;
    private Action _PublicationGuard;

    /// <summary>Creates a path-key storage adapter.</summary>
    internal AfsVersionStorage(IAfsRepository repository, int maxBytes, DiagnosticCounters diagnostics, bool useBatchedInventory = false, long maxPendingBytes = 67108864, DatabaseWriteMode writeMode = DatabaseWriteMode.WriteThrough, string journalDirectory = null, string databaseRoot = null, int flushBatchSize = 32, int flushRetryDelayMilliseconds = 5000) {
      if (repository == null) { throw new ArgumentNullException(nameof(repository)); }
      if (maxBytes <= 0) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
      _Repository = repository;
      _MaxBytes = maxBytes;
      _Diagnostics = diagnostics;
      _UseBatchedInventory = useBatchedInventory;
      if (maxPendingBytes <= 0) { throw new ArgumentOutOfRangeException(nameof(maxPendingBytes)); }
      _MaxPendingBytes = maxPendingBytes;
      AfsAttributeDescriptor[] attributes = repository.GetAvailableAttributes();
      if (attributes.Length == 0 || attributes[0].AttributeName != AfsWellknownAttributeNames.FileFullName) {
        throw new NotSupportedException("JSONfs requires an AFS path-key provider.");
      }
      if (!Enum.IsDefined(typeof(DatabaseWriteMode), writeMode)) { throw new ArgumentOutOfRangeException(nameof(writeMode)); }
      _WriteMode = writeMode;
      if (flushBatchSize < 0 || flushRetryDelayMilliseconds < 0) { throw new ArgumentOutOfRangeException(); }
      _FlushBatchSize = flushBatchSize;
      _RetryDelayTicks = (long)(flushRetryDelayMilliseconds * (Stopwatch.Frequency / 1000.0));
      if (writeMode == DatabaseWriteMode.DurableWriteBehind) {
        _Journal = new WriteBehindJournal(journalDirectory, VersionCodec.Hash(repository.GetOriginIdentity() + "\\n" + databaseRoot));
        try {
          foreach (KeyValuePair<string, byte[]> intent in _Journal.Load()) {
            if (!intent.Key.StartsWith(databaseRoot + "/", StringComparison.Ordinal) ||
                intent.Key.IndexOf('\\') >= 0 || intent.Key.Split('/').Any((segment) => segment == "." || segment == "..") ||
                !intent.Key.EndsWith(".json", StringComparison.Ordinal)) {
              throw new InvalidDataException("Invalid journal path.");
            }
            VersionCodec.Decode(intent.Value);
            this.EnsureCapacity(intent.Value);
            this.RememberQueued(intent.Key, intent.Value);
          }
        } catch {
          _Journal.Dispose();
          throw;
        }
      }
    }

    /// <summary>Recognizes transport and access failures, not programming errors or fatal runtime failures.</summary>
    private static bool IsProviderFailure(Exception error) {
      return error is IOException || error is InvalidDataException ||
        error is UnauthorizedAccessException || error is SecurityException ||
        error is TimeoutException || error is WebException || error is HttpRequestException ||
        error is OperationCanceledException;
    }

    /// <summary>Executes a provider call with a consistent database I/O exception boundary.</summary>
    private T InvokeProvider<T>(string operation, string path, Func<T> invoke) {
      try {
        return invoke();
      } catch (Exception ex) when (IsProviderFailure(ex)) {
        throw new IOException("AFS " + operation + " failed: " + path, ex);
      }
    }

    /// <summary>Returns the provider origin identifier.</summary>
    internal string GetOriginIdentity() {
      return _Repository.GetOriginIdentity();
    }

    /// <summary>Lists direct version files in the exact area.</summary>
    internal string[] List(string area) {
      this.TryTriggerFlush();
      Dictionary<string, string> filter = new Dictionary<string, string>();
      filter.Add(AfsWellknownAttributeNames.Directory, area);
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] files = this.InvokeProvider("listing", area, () => _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0));
      if (files == null) { throw new IOException("AFS listing failed: " + area); }
      return this.MergeVisibleFiles(area, files, false);
    }

    /// <summary>Combines provider discovery with acknowledged local publications not yet observed in listings.</summary>
    private string[] MergeVisibleFiles(string area, string[] files, bool childAreas) {
      string prefix = area + "/";
      HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
      foreach (string file in files) {
        if (file == null || !file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(".json", StringComparison.Ordinal)) { continue; }
        string relative = file.Substring(prefix.Length);
        int separator = relative.IndexOf('/');
        if ((!childAreas && separator < 0) ||
            (childAreas && separator > 0 && relative.IndexOf('/', separator + 1) < 0)) { result.Add(file); }
      }
      lock (_PublicationGate) {
        foreach (string file in result) {
          byte[] bytes;
          if (!_QueuedKeys.Contains(file) && _PendingVisibility.TryGetValue(file, out bytes)) {
            _PendingVisibility.Remove(file);
            _PendingBytes -= bytes.LongLength;
          }
        }
        foreach (string file in _PendingVisibility.Keys) {
          if (!file.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
          string relative = file.Substring(prefix.Length);
          int separator = relative.IndexOf('/');
          if ((!childAreas && separator < 0) ||
              (childAreas && separator > 0 && relative.IndexOf('/', separator + 1) < 0)) { result.Add(file); }
        }
      }
      return result.OrderBy((file) => file, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Lists immediate record areas for table scans.</summary>
    internal string[] ListAreas(string area) {
      this.TryTriggerFlush();
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] areas = this.InvokeProvider("area listing", area, () => {
        bool readOnly;
        return _Repository.GetValueRange(AfsWellknownAttributeNames.Directory, area + "/*", out readOnly);
      });
      if (areas == null) { throw new IOException("AFS area listing failed: " + area); }
      HashSet<string> result = new HashSet<string>(areas.Where((key) => key.StartsWith(area + "/", StringComparison.Ordinal) &&
        key.Substring(area.Length + 1).IndexOf('/') < 0), StringComparer.Ordinal);
      lock (_PublicationGate) {
        foreach (string file in _PendingVisibility.Keys) {
          if (!file.StartsWith(area + "/", StringComparison.Ordinal)) { continue; }
          int separator = file.IndexOf('/', area.Length + 1);
          if (separator > 0 && file.IndexOf('/', separator + 1) < 0) { result.Add(file.Substring(0, separator)); }
        }
      }
      return result.OrderBy((key) => key, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Lists all immediate record inventories for a table scan.
    /// Batch mode is opt-in until the AFS provider's wildcard listing is qualified.
    /// No public AFS contract extensions or provider-specific shortcuts are required.
    /// </summary>
    internal KeyValuePair<string, string[]>[] ListRecordInventories(string area) {
      this.TryTriggerFlush();
      if (!_UseBatchedInventory) {
        return this.ListAreas(area).Select((recordArea) =>
          new KeyValuePair<string, string[]>(recordArea, this.List(recordArea))).ToArray();
      }
      Dictionary<string, string> filter = new Dictionary<string, string>();
      filter.Add(AfsWellknownAttributeNames.Directory, area + "/*");
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] files = this.InvokeProvider("listing", area, () => _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0));
      if (files == null) { throw new IOException("AFS batch inventory failed: " + area); }
      files = this.MergeVisibleFiles(area, files, true);
      Dictionary<string, List<string>> groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
      string prefix = area + "/";
      foreach (string file in files) {
        if (file == null || !file.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
        int separator = file.IndexOf('/', prefix.Length);
        if (separator <= prefix.Length || file.IndexOf('/', separator + 1) >= 0 ||
            !file.EndsWith(".json", StringComparison.Ordinal)) { continue; }
        string recordArea = file.Substring(0, separator);
        List<string> group;
        if (!groups.TryGetValue(recordArea, out group)) {
          group = new List<string>();
          groups.Add(recordArea, group);
        }
        group.Add(file);
      }
      return groups.OrderBy((group) => group.Key, StringComparer.Ordinal).Select((group) =>
        new KeyValuePair<string, string[]>(group.Key, group.Value.Distinct(StringComparer.Ordinal).ToArray())).ToArray();
    }

    /// <summary>Obtains an exact provider inventory without the local visibility overlay.
    /// Used only during externally quiesced maintenance.
    /// </summary>
    internal string[] ListProviderFiles(string area) {
      Dictionary<string, string> filter = new Dictionary<string, string>();
      filter.Add(AfsWellknownAttributeNames.Directory, area);
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] files = this.InvokeProvider("listing", area, () => _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0));
      if (files == null) { throw new IOException("AFS listing failed: " + area); }
      return files.Where((file) => file != null && file.StartsWith(area + "/", StringComparison.Ordinal) &&
        file.Substring(area.Length + 1).IndexOf('/') < 0 && file.EndsWith(".json", StringComparison.Ordinal))
        .Distinct(StringComparer.Ordinal).OrderBy((file) => file, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Deletes an individually verified redundant physical version during offline maintenance only.</summary>
    internal bool DeleteArchivedFile(string file) {
      lock (_PublicationGate) {
        if (_WriteMode != DatabaseWriteMode.WriteThrough) { throw new InvalidOperationException("Compaction requires write-through mode."); }
        if (!this.InvokeProvider("delete", file, () => _Repository.TryDeleteFile(file))) { return false; }
        byte[] pending;
        if (_PendingVisibility.TryGetValue(file, out pending)) {
          _PendingVisibility.Remove(file);
          _PendingBytes -= pending.LongLength;
        }
        return true;
      }
    }

    /// <summary>Reads a complete bounded version; failures never mean a missing entity.</summary>
    internal byte[] Read(string key) {
      lock (_PublicationGate) {
        byte[] pending;
        if (_PendingVisibility.TryGetValue(key, out pending)) { return (byte[])pending.Clone(); }
      }
      return this.ReadProvider(key);
    }

    /// <summary>Reads provider bytes directly, bypassing local visibility state during recovery.</summary>
    internal byte[] ReadProvider(string key) {
      string otp = null;
      string mime;
      long size;
      Exception failure = null;
      _Diagnostics.Add(DiagnosticCounters.Counter.VersionReadAttempts);
      try {
        if (!_Repository.TryBeginPullFileContent(key, out mime, out size, out otp)) {
          throw new IOException("Version unavailable: " + key);
        }
        if (size <= 0 || size > _MaxBytes) { throw new InvalidDataException("Invalid version size: " + key); }
        byte[] bytes;
        if (!_Repository.TryPullFileContent(ref otp, out bytes, false, 0, size) || bytes == null || bytes.LongLength != size) {
          throw new IOException("Incomplete version read: " + key);
        }
        _Diagnostics.Add(DiagnosticCounters.Counter.VersionReads);
        _Diagnostics.Add(DiagnosticCounters.Counter.BytesRead, bytes.LongLength);
        return bytes;
      } catch (Exception ex) when (IsProviderFailure(ex)) {
        failure = ex;
        throw new IOException("AFS read failed: " + key, ex);
      } finally {
        this.ReleaseContentOperation(otp, key, failure);
      }
    }

    /// <summary>Releases provider handles without hiding an original transport failure.</summary>
    private void ReleaseContentOperation(string otp, string key, Exception originalFailure) {
      if (string.IsNullOrEmpty(otp)) { return; }
      try {
        _Repository.ContentOperationComplete(otp);
      } catch (Exception ex) when (IsProviderFailure(ex)) {
        if (originalFailure != null) {
          throw new IOException("AFS content operation and cleanup failed: " + key,
            new AggregateException(originalFailure, ex));
        }
        throw new IOException("AFS content cleanup failed: " + key, ex);
      }
    }

    /// <summary>Installs the optional admission check before deferred work is triggered.</summary>
    internal void SetPublicationGuard(Action guard) {
      _PublicationGuard = guard;
    }

    /// <summary>Schema registration is always write-through, independent of record write mode.</summary>
    internal void PublishSchema(string key, byte[] bytes) {
      lock (_PublicationGate) {
        this.EnsureOpen();
        this.EnsureCapacity(bytes);
        this.PublishVerified(key, bytes);
        _PendingVisibility.Add(key, (byte[])bytes.Clone());
        _PendingBytes += bytes.LongLength;
      }
    }

    /// <summary>Publishes a new file without overwriting any previous version.</summary>
    internal void Publish(string key, byte[] bytes) {
      if (_PublicationGuard != null) { _PublicationGuard(); }
      lock (_PublicationGate) {
        this.EnsureOpen();
        if (_Closing) { throw new ObjectDisposedException(nameof(AfsVersionStorage)); }
        this.EnsureCapacity(bytes);
        if (_WriteMode != DatabaseWriteMode.WriteThrough) {
          if (_Journal != null) { _Journal.Append(key, bytes); }
          this.RememberQueued(key, bytes);
          this.TryTriggerFlush();
          return;
        }
        this.PublishVerified(key, bytes);
        _PendingVisibility.Add(key, (byte[])bytes.Clone());
        _PendingBytes += bytes.LongLength;
      }
    }

    /// <summary>Checks bounded admission before any journal or provider write.</summary>
    private void EnsureCapacity(byte[] bytes) {
      if (bytes.Length == 0 || bytes.Length > _MaxBytes) { throw new InvalidDataException("Version exceeds configured size."); }
      if (_PendingBytes > _MaxPendingBytes - bytes.LongLength) {
        throw new IOException("Local publication budget exhausted; flush queued writes and refresh provider listings.");
      }
    }

    /// <summary>Shares the existing visibility overlay with queued mutations.</summary>
    private void RememberQueued(string key, byte[] bytes) {
      _PendingVisibility.Add(key, (byte[])bytes.Clone());
      _PendingBytes += bytes.LongLength;
      _Queued.Enqueue(key);
      _QueuedKeys.Add(key);
    }

    /// <summary>Performs an immutable publication and verifies an uncertain response.</summary>
    private void PublishVerified(string key, byte[] bytes) {
      try {
        this.PublishProvider(key, bytes);
      } catch (Exception publicationError) when (IsProviderFailure(publicationError)) {
        try {
          if (!this.ReadProvider(key).SequenceEqual(bytes)) {
            throw new IOException("Attempted publication differs from provider content.");
          }
        } catch (Exception verificationError) when (IsProviderFailure(verificationError)) {
          throw new PublicationUncertainException(PublicationReceipt.Create(key, bytes), publicationError, verificationError);
        }
      }
    }

    /// <summary>Starts at most one finite task per external trigger. No timer or retry loop is installed.</summary>
    internal bool TryTriggerFlush() {
      if (_FlushBatchSize == 0 || _WriteMode == DatabaseWriteMode.WriteThrough) { return false; }
      // Never wait behind a running provider publication merely to schedule maintenance.
      if (!System.Threading.Monitor.TryEnter(_PublicationGate)) { return false; }
      try {
        if (_Disposed || _Closing || _Queued.Count == 0 ||
            (_FlushTask != null && !_FlushTask.IsCompleted) || Stopwatch.GetTimestamp() < _NextAttempt) { return false; }
        _FlushTask = Task.Run(() => this.RunTriggeredFlush());
        return true;
      } finally {
        System.Threading.Monitor.Exit(_PublicationGate);
      }
    }

    /// <summary>Runs a finite batch, retaining any failure for host diagnostics.</summary>
    private void RunTriggeredFlush() {
      try {
        this.FlushPendingWrites(_FlushBatchSize);
      } catch (IOException ex) {
        this.RememberFlushFailure(ex);
      } catch (InvalidDataException ex) {
        this.RememberFlushFailure(ex);
      } catch (UnauthorizedAccessException ex) {
        this.RememberFlushFailure(ex);
      } catch (SchemaCompatibilityException ex) {
        this.RememberFlushFailure(ex);
      } catch (ObjectDisposedException) {
        // Closing the context may cancel a scheduled but not yet started batch.
      }
    }

    /// <summary>Records a failed attempt and prevents immediate retries on subsequent access.</summary>
    private void RememberFlushFailure(Exception error) {
      lock (_PublicationGate) {
        _LastFlushError = error;
        _NextAttempt = Stopwatch.GetTimestamp() + _RetryDelayTicks;
      }
    }

    /// <summary>Returns the last deferred publication failure, including unexpected task faults.</summary>
    internal Exception GetLastFlushError() {
      lock (_PublicationGate) {
        if (_FlushTask != null && _FlushTask.IsFaulted) { return _FlushTask.Exception; }
        return _LastFlushError;
      }
    }

    /// <summary>Returns the current number of locally accepted but not confirmed mutations.</summary>
    internal int PendingWrites() {
      lock (_PublicationGate) { return _Queued.Count; }
    }

    /// <summary>Publishes queued intents in FIFO order. Failure leaves the head intact for retry.
    /// The original immutable path and bytes never change across attempts.
    /// </summary>
    internal int FlushPendingWrites(int maximum) {
      if (maximum <= 0) { throw new ArgumentOutOfRangeException(nameof(maximum)); }
      if (_PublicationGuard != null) { _PublicationGuard(); }
      lock (_PublicationGate) {
        this.EnsureOpen();
        int completed = 0;
        while (_Queued.Count > 0 && completed < maximum) {
          string key = _Queued.Peek();
          byte[] bytes = _PendingVisibility[key];
          // A previous attempt may already have succeeded. Never overwrite existing content.
          if (this.InvokeProvider("existence check", key, () => _Repository.CheckFileExists(key))) {
            if (!this.ReadProvider(key).SequenceEqual(bytes)) {
              throw new IOException("Queued publication conflicts with existing immutable content: " + key);
            }
          } else {
            this.PublishVerified(key, bytes);
          }
          if (_Journal != null) { _Journal.Complete(key); }
          _Queued.Dequeue();
          _QueuedKeys.Remove(key);
          completed++;
        }
        _LastFlushError = null;
        _NextAttempt = 0;
        return completed;
      }
    }

    /// <summary>Repairs the oldest queued publication under external exclusive maintenance.
    /// The original intent remains in the queue until exact provider confirmation.
    /// A valid but different immutable document is never overwritten or deleted.
    /// </summary>
    internal bool RepairPendingPublication(bool offlineMaintenanceConfirmed) {
      if (!offlineMaintenanceConfirmed) {
        throw new InvalidOperationException("Repair requires all other clients stopped and a verified backup.");
      }
      if (_PublicationGuard != null) { _PublicationGuard(); }
      lock (_PublicationGate) {
        this.EnsureOpen();
        if (_FlushTask != null && !_FlushTask.IsCompleted) {
          throw new InvalidOperationException("A deferred flush is active; retry repair after it finishes.");
        }
        if (_Queued.Count == 0) { return false; }
        string key = _Queued.Peek();
        byte[] expected = _PendingVisibility[key];
        if (this.InvokeProvider("existence check", key, () => _Repository.CheckFileExists(key))) {
          byte[] observed = this.ReadRepairCandidate(key);
          if (!observed.SequenceEqual(expected)) {
            bool damaged = false;
            if (observed.Length == 0) {
              damaged = true;
            } else {
              try {
                VersionCodec.Decode(observed);
              } catch (InvalidDataException) {
                damaged = true;
              } catch (Newtonsoft.Json.JsonException) {
                damaged = true;
              } catch (System.Text.DecoderFallbackException) {
                damaged = true;
              }
            }
            if (!damaged) { throw new InvalidDataException("A valid different publication cannot be repaired automatically: " + key); }
            // Only a byte-identical prefix is evidence of this intent's interrupted push.
            if (observed.Length >= expected.Length || !observed.SequenceEqual(expected.Take(observed.Length))) {
              throw new InvalidDataException("Damaged content is not a prefix of the queued intent: " + key);
            }
            if (!this.InvokeProvider("repair deletion", key, () => _Repository.TryDeleteFile(key))) {
              throw new IOException("Cannot remove interrupted publication: " + key);
            }
            this.PublishVerified(key, expected);
          }
        } else {
          this.PublishVerified(key, expected);
        }
        if (!this.ReadProvider(key).SequenceEqual(expected)) {
          throw new IOException("Repair verification failed: " + key);
        }
        if (_Journal != null) { _Journal.Complete(key); }
        _Queued.Dequeue();
        _QueuedKeys.Remove(key);
        _LastFlushError = null;
        _NextAttempt = 0;
        return true;
      }
    }

    /// <summary>Reads a possibly empty interrupted file without treating an I/O failure as damage.</summary>
    private byte[] ReadRepairCandidate(string key) {
      string otp = null;
      string mime;
      long size;
      Exception failure = null;
      try {
        if (!_Repository.TryBeginPullFileContent(key, out mime, out size, out otp)) {
          throw new IOException("Repair candidate cannot be read: " + key);
        }
        if (size == 0) { return new byte[0]; }
        if (size < 0 || size > _MaxBytes) { throw new InvalidDataException("Repair candidate exceeds version budget."); }
        byte[] bytes;
        if (!_Repository.TryPullFileContent(ref otp, out bytes, false, 0, size) || bytes == null || bytes.LongLength != size) {
          throw new IOException("Incomplete repair candidate read: " + key);
        }
        return bytes;
      } catch (Exception ex) when (IsProviderFailure(ex)) {
        failure = ex;
        throw;
      } finally {
        this.ReleaseContentOperation(otp, key, failure);
      }
    }

    /// <summary>Refuses offline compaction in deferred modes before any checkpoint is written.</summary>
    internal void RequireWriteThrough() {
      if (_WriteMode != DatabaseWriteMode.WriteThrough) { throw new InvalidOperationException("Compaction requires write-through mode."); }
    }

    /// <summary>Prevents further writes after closing the context.</summary>
    private void EnsureOpen() {
      if (_Disposed) { throw new ObjectDisposedException(nameof(AfsVersionStorage)); }
    }

    /// <summary>Closes local journal ownership. Durable pending entries remain recoverable.
    /// Volatile pending entries must be flushed explicitly before disposal.
    /// </summary>
    public void Dispose() {
      Task active;
      lock (_PublicationGate) {
        if (_Disposed) { return; }
        _Closing = true;
        active = _FlushTask;
      }
      // Wait outside the gate; never deadlock a scheduled finite flush.
      if (active != null) {
        try {
          active.GetAwaiter().GetResult();
        } catch (Exception ex) when (active.IsFaulted) {
          this.RememberFlushFailure(ex);
        }
      }
      lock (_PublicationGate) {
        if (_WriteMode == DatabaseWriteMode.VolatileWriteBehind && _Queued.Count > 0) {
          _Closing = false;
          throw new InvalidOperationException("Flush volatile pending writes before disposing.");
        }
        _Disposed = true;
        if (_Journal != null) { _Journal.Dispose(); }
      }
    }

    /// <summary>Verifies a receipt directly against provider storage without issuing any write.</summary>
    internal PublicationRecoveryStatus VerifyPublication(PublicationReceipt receipt) {
      byte[] bytes;
      try {
        bytes = this.ReadProvider(receipt.VersionPath);
      } catch (IOException) {
        return PublicationRecoveryStatus.Unconfirmed;
      } catch (InvalidDataException) {
        return PublicationRecoveryStatus.Unconfirmed;
      }
      if (!receipt.Matches(bytes)) { return PublicationRecoveryStatus.DifferentContent; }
      // Preserve visibility if possible, without allowing verification to exhaust the write budget.
      lock (_PublicationGate) {
        if (!_PendingVisibility.ContainsKey(receipt.VersionPath) && _PendingBytes <= _MaxPendingBytes - bytes.LongLength) {
          _PendingVisibility.Add(receipt.VersionPath, bytes);
          _PendingBytes += bytes.LongLength;
        }
      }
      return PublicationRecoveryStatus.Confirmed;
    }

    /// <summary>Performs one immutable provider publication without retrying or overwriting.</summary>
    private void PublishProvider(string key, byte[] bytes) {
      if (bytes.Length == 0 || bytes.Length > _MaxBytes) { throw new InvalidDataException("Version exceeds configured size."); }
      int separator = key.LastIndexOf('/');
      Dictionary<string, string> attributes = new Dictionary<string, string>();
      attributes.Add(AfsWellknownAttributeNames.FileFullName, key);
      attributes.Add(AfsWellknownAttributeNames.Directory, key.Substring(0, separator));
      attributes.Add(AfsWellknownAttributeNames.FileName, key.Substring(separator + 1));
      string otp = null;
      string intendedKey;
      Exception failure = null;
      _Diagnostics.Add(DiagnosticCounters.Counter.PublicationAttempts);
      try {
        if (!_Repository.TryBeginCreateNewFile(attributes, "application/json", out otp, out intendedKey)) {
          throw new IOException("Version creation rejected: " + key);
        }
        if (!string.Equals(key, intendedKey, StringComparison.Ordinal)) {
          throw new IOException("Unexpected AFS version key: " + intendedKey);
        }
        if (!_Repository.TryPushFileContent(ref otp, bytes, false)) {
          throw new IOException("Publication outcome uncertain: " + key);
        }
      } catch (Exception ex) when (IsProviderFailure(ex)) {
        failure = ex;
        throw;
      } finally {
        this.ReleaseContentOperation(otp, key, failure);
      }
      _Diagnostics.Add(DiagnosticCounters.Counter.Publications);
      _Diagnostics.Add(DiagnosticCounters.Counter.BytesPublished, bytes.LongLength);
    }
  }
}
