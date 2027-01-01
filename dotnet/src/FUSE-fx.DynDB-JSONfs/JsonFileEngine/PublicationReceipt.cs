using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Portable receipt for verifying a particular immutable publication after a lost response.
  /// Contains no record payload. Persist the receipt in the calling application if restart recovery is required.
  /// </summary>
  public sealed class PublicationReceipt {
    private readonly string _VersionPath;
    private readonly string _Sha256;
    private readonly long _ByteCount;
    public string VersionPath { get { return _VersionPath; } }
    public string Sha256 { get { return _Sha256; } }
    public long ByteCount { get { return _ByteCount; } }

    /// <summary>Reconstructs a receipt from previously persisted values.</summary>
    public PublicationReceipt(string versionPath, string sha256, long byteCount) {
      if (string.IsNullOrWhiteSpace(versionPath)) { throw new ArgumentException("Version path required.", nameof(versionPath)); }
      if (sha256 == null || sha256.Length != 64 || !sha256.All((character) => Uri.IsHexDigit(character))) {
        throw new ArgumentException("SHA256 digest required.", nameof(sha256));
      }
      if (byteCount <= 0) { throw new ArgumentOutOfRangeException(nameof(byteCount)); }
      _VersionPath = versionPath;
      _Sha256 = sha256.ToLowerInvariant();
      _ByteCount = byteCount;
    }

    /// <summary>Creates a receipt before any attempted provider write.</summary>
    internal static PublicationReceipt Create(string path, byte[] bytes) {
      return new PublicationReceipt(path, Digest(bytes), bytes.LongLength);
    }

    /// <summary>Checks exact content length and digest, not only file existence.</summary>
    internal bool Matches(byte[] bytes) {
      return bytes.LongLength == _ByteCount && string.Equals(Digest(bytes), _Sha256, StringComparison.Ordinal);
    }

    /// <summary>Hashes the exact transmitted bytes.</summary>
    private static string Digest(byte[] bytes) {
      using (SHA256 algorithm = SHA256.Create()) {
        return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
      }
    }
  }

  /// <summary>Result of a verification-only recovery attempt. Absence is never proof of failure.</summary>
  public enum PublicationRecoveryStatus {
    Unconfirmed = 0,
    Confirmed = 1,
    DifferentContent = 2
  }
}
