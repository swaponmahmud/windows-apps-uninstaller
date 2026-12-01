using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed record BackupDeletionPreview(CleanupRecord Record, long? SizeBytes, bool Exists)
{
    public string SizeLabel => !Exists ? "Already missing" : SizeBytes is long bytes ? FormatSize(bytes) : "Unknown";

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }
}

public sealed record BackupDeletionResult(CleanupRecord Record, bool Succeeded, string Message);

public sealed partial class CleanupService
{
    public Task<IReadOnlyList<BackupDeletionPreview>> PreviewBackupDeletionAsync(IEnumerable<string> recordIds) =>
        Task.Run<IReadOnlyList<BackupDeletionPreview>>(async () =>
        {
            var records = await ReadHistoryAsync(CancellationToken.None);
            var previews = new List<BackupDeletionPreview>();
            foreach (var id in recordIds.Distinct())
            {
                var record = records.FirstOrDefault(r => r.Id == id);
                if (record is null || !record.CanDeleteBackup)
                    throw new InvalidOperationException("A selected backup is no longer available. Refresh history and try again.");
                var path = GetValidatedBackupPath(record, out var exists);
                previews.Add(new BackupDeletionPreview(record, exists ? GetBackupSize(record, path) : 0, exists));
            }
            return previews;
        });

    public Task<IReadOnlyList<BackupDeletionResult>> DeleteBackupsAsync(IReadOnlyList<BackupDeletionPreview> reviewed) =>
        Task.Run<IReadOnlyList<BackupDeletionResult>>(async () =>
        {
            using var historyLock = AcquireHistoryLock();
            var records = await ReadHistoryAsync(CancellationToken.None);
            var results = new List<BackupDeletionResult>();
            foreach (var preview in reviewed)
            {
                var record = records.FirstOrDefault(r => r.Id == preview.Record.Id);
                try
                {
                    if (record is null || !record.CanDeleteBackup || record.Kind != preview.Record.Kind ||
                        record.Restored != preview.Record.Restored || record.DeletionStarted != preview.Record.DeletionStarted ||
                        record.OriginalLocation != preview.Record.OriginalLocation || record.BackupLocation != preview.Record.BackupLocation)
                        throw new InvalidOperationException("The history entry changed. Review it again before deleting.");

                    var path = GetValidatedBackupPath(record, out var exists);
                    if (exists && !preview.Exists)
                        throw new InvalidOperationException("A backup appeared after review. Review it again before deleting.");

                    if (!record.DeletionStarted)
                    {
                        record.DeletionStarted = true;
                        try { await SaveHistoryAsync(records, CancellationToken.None); }
                        catch { record.DeletionStarted = false; throw; }
                    }

                    // Recheck the path just before deletion. .NET removes nested reparse points
                    // without traversing their targets when deleting a directory recursively.
                    path = GetValidatedBackupPath(record, out exists);
                    if (exists && !preview.Exists)
                        throw new InvalidOperationException("A backup appeared after review. Review it again before deleting.");
                    if (exists)
                    {
                        if (record.Kind == LeftoverKind.Folder) Directory.Delete(path, recursive: true);
                        else File.Delete(path);
                    }

                    record.PermanentlyDeleted = true;
                    try { await SaveHistoryAsync(records, CancellationToken.None); }
                    catch { record.PermanentlyDeleted = false; throw; }
                    results.Add(new BackupDeletionResult(record, true, exists ? "Backup permanently deleted." : "Backup was already missing."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    results.Add(new BackupDeletionResult(preview.Record, false, ex.Message));
                }
            }
            return results;
        });

    private string GetValidatedBackupPath(CleanupRecord record, out bool exists)
    {
        if (!Guid.TryParseExact(record.Id, "N", out _))
            throw new InvalidOperationException("The backup record ID is invalid.");

        var leaf = record.Kind switch
        {
            LeftoverKind.RegistryKey => "registry-backup.reg",
            LeftoverKind.Folder => "folder",
            LeftoverKind.File => "file" + Path.GetExtension(record.OriginalLocation),
            _ => throw new InvalidOperationException("The backup type is invalid.")
        };
        if (leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || leaf.EndsWith('.') || leaf.EndsWith(' '))
            throw new InvalidOperationException("The backup file name is invalid.");
        var expectedPath = Path.Combine(QuarantineRoot, record.Id, leaf);
        if (!expectedPath.Equals(record.BackupLocation, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The backup path does not match its quarantine record.");

        exists = false;
        var root = Path.GetPathRoot(expectedPath)!;
        var current = root;
        foreach (var segment in expectedPath[root.Length..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return expectedPath; }
            catch (DirectoryNotFoundException) { return expectedPath; }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"A link or mount point blocks safe deletion: {current}");
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            var isBackup = current.Equals(expectedPath, StringComparison.Ordinal);
            if (isDirectory != (!isBackup || record.Kind == LeftoverKind.Folder))
                throw new InvalidOperationException($"Unexpected file or folder at {current}.");
        }
        exists = true;
        return expectedPath;
    }

    private static long? GetBackupSize(CleanupRecord record, string path)
    {
        try
        {
            if (record.Kind != LeftoverKind.Folder) return new FileInfo(path).Length;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            return Directory.EnumerateFiles(path, "*", options).Sum(file => new FileInfo(file).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }
}
