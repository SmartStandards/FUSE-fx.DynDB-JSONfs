using System;
using System.IO;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>The attempted immutable publication could not be verified.
  /// The caller must not assume that the mutation failed or blindly repeat it.
  /// </summary>
  public sealed class PublicationUncertainException : IOException {
    private readonly string _VersionPath;
    public string VersionPath { get { return _VersionPath; } }

    /// <summary>Preserves the attempted path and both provider failures for recovery.</summary>
    internal PublicationUncertainException(string versionPath, Exception publicationError, Exception verificationError)
      : base("Publication outcome remains uncertain: " + versionPath, new AggregateException(publicationError, verificationError)) {
      _VersionPath = versionPath;
    }
  }
}
