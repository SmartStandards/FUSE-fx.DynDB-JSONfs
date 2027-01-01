using System;
using System.IO;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>The attempted immutable publication could not be verified.
  /// The caller must not assume that the mutation failed or blindly repeat it.
  /// </summary>
  public sealed class PublicationUncertainException : IOException {
    private readonly string _VersionPath;
    private readonly PublicationReceipt _Receipt;
    public PublicationReceipt Receipt { get { return _Receipt; } }
    public string VersionPath { get { return _VersionPath; } }

    /// <summary>Preserves the attempted path and both provider failures for recovery.</summary>
    internal PublicationUncertainException(PublicationReceipt receipt, Exception publicationError, Exception verificationError)
      : base("Publication outcome remains uncertain: " + receipt.VersionPath, new AggregateException(publicationError, verificationError)) {
      _VersionPath = receipt.VersionPath;
      _Receipt = receipt;
    }
  }
}
