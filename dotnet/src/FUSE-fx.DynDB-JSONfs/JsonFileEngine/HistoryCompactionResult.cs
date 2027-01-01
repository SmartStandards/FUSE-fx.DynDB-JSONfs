namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Reports the exact physical files removed by explicit offline compaction.
  /// Logical history remains intact in the checkpoint.
  /// </summary>
  public sealed class HistoryCompactionResult {
    private readonly string _CheckpointPath;
    private readonly string[] _DeletedFiles;
    private readonly string[] _RemainingFiles;
    public string CheckpointPath { get { return _CheckpointPath; } }
    public string[] DeletedFiles { get { return (string[])_DeletedFiles.Clone(); } }
    public string[] RemainingFiles { get { return (string[])_RemainingFiles.Clone(); } }

    /// <summary>Creates a detached maintenance result.</summary>
    internal HistoryCompactionResult(string checkpointPath, string[] deletedFiles, string[] remainingFiles) {
      _CheckpointPath = checkpointPath;
      _DeletedFiles = (string[])deletedFiles.Clone();
      _RemainingFiles = (string[])remainingFiles.Clone();
    }
  }
}
