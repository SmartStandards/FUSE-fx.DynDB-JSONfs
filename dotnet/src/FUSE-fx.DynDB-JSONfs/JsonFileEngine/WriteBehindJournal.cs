using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  public enum DatabaseWriteMode {
    WriteThrough = 0,
    VolatileWriteBehind = 1,
    DurableWriteBehind = 2
  }

  /// <summary>Single-owner local spool for immutable publication intents.</summary>
  internal sealed class WriteBehindJournal : IDisposable {
    private readonly string _Directory;
    private readonly FileStream _Lease;
    private long _Sequence;

    /// <summary>Acquires the local journal lease and validates its database binding.</summary>
    internal WriteBehindJournal(string directory, string binding) {
      if (string.IsNullOrWhiteSpace(directory)) { throw new ArgumentException("Local journal directory required.", nameof(directory)); }
      _Directory = Path.GetFullPath(directory);
      Directory.CreateDirectory(_Directory);
      _Lease = new FileStream(Path.Combine(_Directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      try {
        string marker = Path.Combine(_Directory, "binding");
        if (!File.Exists(marker)) {
          if (Directory.GetFiles(_Directory, "*.intent").Length != 0) { throw new InvalidDataException("Unbound journal contains intents."); }
          this.WriteAtomic(marker, System.Text.Encoding.UTF8.GetBytes(binding));
        }
        if (File.ReadAllText(marker) != binding) { throw new InvalidDataException("Journal belongs to a different database or provider."); }
        foreach (string file in Directory.GetFiles(_Directory, "*.intent")) {
          long sequence = long.Parse(Path.GetFileNameWithoutExtension(file), CultureInfo.InvariantCulture);
          _Sequence = Math.Max(_Sequence, sequence);
        }
      } catch {
        _Lease.Dispose();
        throw;
      }
    }

    /// <summary>Reads committed intents in publication order. Invalid entries fail startup.</summary>
    internal KeyValuePair<string, byte[]>[] Load() {
      return Directory.GetFiles(_Directory, "*.intent").OrderBy((file) => file, StringComparer.Ordinal).Select((file) => {
        JObject document = VersionCodec.Decode(File.ReadAllBytes(file));
        return new KeyValuePair<string, byte[]>((string)document["path"], Convert.FromBase64String((string)document["bytes"]));
      }).ToArray();
    }

    /// <summary>Durably records the original path and exact bytes before acknowledging a mutation.</summary>
    internal void Append(string path, byte[] bytes) {
      JObject intent = new JObject();
      intent.Add("path", path);
      intent.Add("bytes", Convert.ToBase64String(bytes));
      long sequence = checked(_Sequence + 1);
      this.WriteAtomic(Path.Combine(_Directory, sequence.ToString("D20", CultureInfo.InvariantCulture) + ".intent"), VersionCodec.Encode(intent));
      _Sequence = sequence;
    }

    /// <summary>Removes the oldest intent only after its provider publication is confirmed.</summary>
    internal void Complete(string path) {
      string file = Directory.GetFiles(_Directory, "*.intent").OrderBy((item) => item, StringComparer.Ordinal).First();
      JObject intent = VersionCodec.Decode(File.ReadAllBytes(file));
      if ((string)intent["path"] != path) { throw new InvalidDataException("Journal completion order mismatch."); }
      File.Delete(file);
    }

    /// <summary>Flushes file contents before atomic publication of a new journal entry.</summary>
    private void WriteAtomic(string target, byte[] bytes) {
      string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
      using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
      }
      File.Move(temporary, target);
    }

    /// <summary>Releases the exclusive local spool lease without discarding committed intents.</summary>
    public void Dispose() {
      _Lease.Dispose();
    }
  }
}
