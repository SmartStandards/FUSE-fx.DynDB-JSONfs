using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstraction;
using System.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Immutable document transport through the existing AFS contract.</summary>
  internal sealed class AfsVersionStorage {
    private readonly IAfsRepository _Repository;
    private readonly int _MaxBytes;
    private readonly DiagnosticCounters _Diagnostics;
    private readonly bool _UseBatchedInventory;
    private readonly object _PublicationGate = new object();
    private readonly Dictionary<string, byte[]> _PendingVisibility = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    private readonly long _MaxPendingBytes;
    private long _PendingBytes;

    /// <summary>Creates a path-key storage adapter.</summary>
    internal AfsVersionStorage(IAfsRepository repository, int maxBytes, DiagnosticCounters diagnostics, bool useBatchedInventory = false, long maxPendingBytes = 67108864) {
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
    }

    /// <summary>Returns the provider origin identifier.</summary>
    internal string GetOriginIdentity() {
      return _Repository.GetOriginIdentity();
    }

    /// <summary>Lists direct version files in the exact area.</summary>
    internal string[] List(string area) {
      Dictionary<string, string> filter = new Dictionary<string, string>();
      filter.Add(AfsWellknownAttributeNames.Directory, area);
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] files = _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0);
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
          if (_PendingVisibility.TryGetValue(file, out bytes)) {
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
      bool readOnly;
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] areas = _Repository.GetValueRange(AfsWellknownAttributeNames.Directory, area + "/*", out readOnly);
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
      if (!_UseBatchedInventory) {
        return this.ListAreas(area).Select((recordArea) =>
          new KeyValuePair<string, string[]>(recordArea, this.List(recordArea))).ToArray();
      }
      Dictionary<string, string> filter = new Dictionary<string, string>();
      filter.Add(AfsWellknownAttributeNames.Directory, area + "/*");
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] files = _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0);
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
      string[] files = _Repository.SearchFilesByAttribute(filter, AfsWellknownAttributeNames.FileFullName, int.MaxValue, 0);
      if (files == null) { throw new IOException("AFS listing failed: " + area); }
      return files.Where((file) => file != null && file.StartsWith(area + "/", StringComparison.Ordinal) &&
        file.Substring(area.Length + 1).IndexOf('/') < 0 && file.EndsWith(".json", StringComparison.Ordinal))
        .Distinct(StringComparer.Ordinal).OrderBy((file) => file, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Deletes an individually verified redundant physical version during offline maintenance only.</summary>
    internal bool DeleteArchivedFile(string file) {
      lock (_PublicationGate) {
        if (!_Repository.TryDeleteFile(file)) { return false; }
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
      string otp;
      string mime;
      long size;
      _Diagnostics.Add(DiagnosticCounters.Counter.VersionReadAttempts);
      if (!_Repository.TryBeginPullFileContent(key, out mime, out size, out otp)) {
        throw new IOException("Version unavailable: " + key);
      }
      try {
        if (size <= 0 || size > _MaxBytes) { throw new InvalidDataException("Invalid version size: " + key); }
        byte[] bytes;
        if (!_Repository.TryPullFileContent(ref otp, out bytes, false, 0, size) || bytes == null || bytes.LongLength != size) {
          throw new IOException("Incomplete version read: " + key);
        }
        _Diagnostics.Add(DiagnosticCounters.Counter.VersionReads);
        _Diagnostics.Add(DiagnosticCounters.Counter.BytesRead, bytes.LongLength);
        return bytes;
      } finally {
        if (!string.IsNullOrEmpty(otp)) { _Repository.ContentOperationComplete(otp); }
      }
    }

    /// <summary>Publishes a new file without overwriting any previous version.</summary>
    internal void Publish(string key, byte[] bytes) {
      if (bytes.Length == 0 || bytes.Length > _MaxBytes) { throw new InvalidDataException("Version exceeds configured size."); }
      lock (_PublicationGate) {
        if (_PendingBytes > _MaxPendingBytes - bytes.LongLength) {
          throw new IOException("Local publication visibility budget exhausted; refresh provider listings before writing again.");
        }
        try {
          this.PublishProvider(key, bytes);
        } catch (IOException publicationError) {
          // A lost response is not evidence that the file was never committed.
          // Accept only the exact attempted immutable bytes, never a partial file.
          try {
            if (!this.ReadProvider(key).SequenceEqual(bytes)) {
              throw new IOException("Attempted publication differs from provider content.");
            }
          } catch (IOException verificationError) {
            throw new PublicationUncertainException(PublicationReceipt.Create(key, bytes), publicationError, verificationError);
          } catch (InvalidDataException verificationError) {
            throw new PublicationUncertainException(PublicationReceipt.Create(key, bytes), publicationError, verificationError);
          }
        }
        _PendingVisibility.Add(key, (byte[])bytes.Clone());
        _PendingBytes += bytes.LongLength;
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
      string otp;
      string intendedKey;
      _Diagnostics.Add(DiagnosticCounters.Counter.PublicationAttempts);
      if (!_Repository.TryBeginCreateNewFile(attributes, "application/json", out otp, out intendedKey)) {
        throw new IOException("Version creation rejected: " + key);
      }
      try {
        if (!string.Equals(key, intendedKey, StringComparison.Ordinal)) {
          throw new IOException("Unexpected AFS version key: " + intendedKey);
        }
        if (!_Repository.TryPushFileContent(ref otp, bytes, false)) {
          throw new IOException("Publication outcome uncertain: " + key);
        }
      } finally {
        if (!string.IsNullOrEmpty(otp)) { _Repository.ContentOperationComplete(otp); }
      }
      _Diagnostics.Add(DiagnosticCounters.Counter.Publications);
      _Diagnostics.Add(DiagnosticCounters.Counter.BytesPublished, bytes.LongLength);
    }
  }
}
