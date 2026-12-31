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

    /// <summary>Creates a path-key storage adapter.</summary>
    internal AfsVersionStorage(IAfsRepository repository, int maxBytes, DiagnosticCounters diagnostics, bool useBatchedInventory = false) {
      if (repository == null) { throw new ArgumentNullException(nameof(repository)); }
      if (maxBytes <= 0) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
      _Repository = repository;
      _MaxBytes = maxBytes;
      _Diagnostics = diagnostics;
      _UseBatchedInventory = useBatchedInventory;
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
      return files.Where((key) => key.StartsWith(area + "/", StringComparison.Ordinal) &&
        key.Substring(area.Length + 1).IndexOf('/') < 0 && key.EndsWith(".json", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Lists immediate record areas for table scans.</summary>
    internal string[] ListAreas(string area) {
      bool readOnly;
      _Diagnostics.Add(DiagnosticCounters.Counter.ListingCalls);
      string[] areas = _Repository.GetValueRange(AfsWellknownAttributeNames.Directory, area + "/*", out readOnly);
      if (areas == null) { throw new IOException("AFS area listing failed: " + area); }
      return areas.Where((key) => key.StartsWith(area + "/", StringComparison.Ordinal) &&
        key.Substring(area.Length + 1).IndexOf('/') < 0).Distinct(StringComparer.Ordinal).ToArray();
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

    /// <summary>Reads a complete bounded version; failures never mean a missing entity.</summary>
    internal byte[] Read(string key) {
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
