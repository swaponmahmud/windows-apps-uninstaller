using Microsoft.Win32;
using System.Text.Json;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed record CleanupResult(LeftoverItem Item, bool Succeeded, string Message, CleanupRecord? Record);

public sealed partial class CleanupService
{
    public CleanupService() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudCoreSoft",
        "Windows Apps Uninstaller")) { }

    internal CleanupService(string dataRoot)
    {
        DataRoot = Path.GetFullPath(dataRoot);
        QuarantineRoot = Path.Combine(DataRoot, "Quarantine");
        HistoryFile = Path.Combine(DataRoot, "cleanup-history.json");
    }

    private string DataRoot { get; }
    private string QuarantineRoot { get; }
    private string HistoryFile { get; }
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public Task<IReadOnlyList<CleanupResult>> QuarantineAsync(
        string appName,
        IEnumerable<LeftoverItem> items,
        CancellationToken cancellationToken = default) =>
        QuarantineAsync(items.Select(item => (appName, item)), cancellationToken);

    public Task<IReadOnlyList<CleanupResult>> QuarantineAsync(
        IEnumerable<LeftoverItem> items,
        CancellationToken cancellationToken = default) =>
        QuarantineAsync(items.Select(item => (item.AppName, item)), cancellationToken);

    private async Task<IReadOnlyList<CleanupResult>> QuarantineAsync(
        IEnumerable<(string AppName, LeftoverItem Item)> items,
        CancellationToken cancellationToken)
    {
        using var historyLock = AcquireHistoryLock();
        var records = await ReadHistoryAsync(cancellationToken);
        Directory.CreateDirectory(QuarantineRoot);
        var results = new List<CleanupResult>();

        foreach (var (appName, item) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var record = item.Kind == LeftoverKind.RegistryKey
                    ? await QuarantineRegistryAsync(appName, item, cancellationToken)
                    : await QuarantineFileSystemAsync(appName, item, cancellationToken);
                records.Add(record);
                results.Add(new CleanupResult(item, true, "Moved to quarantine", record));
            }
            catch (Exception ex)
            {
                results.Add(new CleanupResult(item, false, ex.Message, null));
            }
        }

        await SaveHistoryAsync(records, CancellationToken.None);
        return results;
    }

    public async Task<(bool Succeeded, string Message)> RestoreAsync(CleanupRecord record, CancellationToken cancellationToken = default)
    {
        try
        {
            using var historyLock = AcquireHistoryLock();
            var records = await ReadHistoryAsync(cancellationToken);
            var stored = records.FirstOrDefault(r => r.Id == record.Id);
            if (stored is null || !stored.CanRestore)
                return (false, "This item is no longer available to restore.");
            record = stored;
            if (record.Kind == LeftoverKind.RegistryKey)
            {
                if (!File.Exists(record.BackupLocation)) return (false, "The registry backup file no longer exists.");
                var viewArgument = record.RegistryView == "32-bit" ? "/reg:32" : "/reg:64";
                var result = await ProcessRunner.RunAsync("reg.exe", $"import \"{record.BackupLocation}\" {viewArgument}", cancellationToken: cancellationToken);
                if (!result.Succeeded) return (false, string.IsNullOrWhiteSpace(result.StandardError) ? "Registry import failed." : result.StandardError.Trim());
            }
            else
            {
                if (!Directory.Exists(record.BackupLocation) && !File.Exists(record.BackupLocation))
                    return (false, "The quarantined item no longer exists.");
                if (Directory.Exists(record.OriginalLocation) || File.Exists(record.OriginalLocation))
                    return (false, "The original location already exists. It was not overwritten.");

                Directory.CreateDirectory(Path.GetDirectoryName(record.OriginalLocation) ?? throw new InvalidOperationException("Invalid restore path."));
                if (record.Kind == LeftoverKind.Folder)
                    MoveDirectoryWithFallback(record.BackupLocation, record.OriginalLocation);
                else
                    MoveFileWithFallback(record.BackupLocation, record.OriginalLocation);
            }

            record.Restored = true;
            await SaveHistoryAsync(records, CancellationToken.None);
            return (true, "Restored successfully.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<CleanupRecord>> LoadHistoryAsync(CancellationToken cancellationToken = default)
    {
        try { return await ReadHistoryAsync(cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return Array.Empty<CleanupRecord>(); }
    }

    private async Task<List<CleanupRecord>> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        FileStream stream;
        try { stream = new FileStream(HistoryFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        await using (stream)
            return await JsonSerializer.DeserializeAsync<List<CleanupRecord>>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException("Cleanup history is invalid.");
    }

    private FileStream AcquireHistoryLock()
    {
        Directory.CreateDirectory(DataRoot);
        try
        {
            return new FileStream(Path.Combine(DataRoot, "cleanup-history.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
        {
            throw new IOException("Another window is updating quarantine. Try again once it finishes.", ex);
        }
    }

    private async Task<CleanupRecord> QuarantineRegistryAsync(string appName, LeftoverItem item, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.RegistryHive) || string.IsNullOrWhiteSpace(item.RegistrySubKey))
            throw new InvalidOperationException("Registry identity is incomplete.");

        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(QuarantineRoot, id);
        Directory.CreateDirectory(directory);
        var backup = Path.Combine(directory, "registry-backup.reg");
        var fullKey = $@"{item.RegistryHive}\{item.RegistrySubKey}";
        var viewArgument = item.RegistryView == "32-bit" ? "/reg:32" : "/reg:64";
        var export = await ProcessRunner.RunAsync("reg.exe", $"export \"{fullKey}\" \"{backup}\" /y {viewArgument}", cancellationToken: cancellationToken);
        if (!export.Succeeded || !File.Exists(backup))
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(export.StandardError) ? "The registry key could not be backed up." : export.StandardError.Trim());

        var hive = item.RegistryHive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var view = item.RegistryView == "32-bit" ? RegistryView.Registry32 : RegistryView.Registry64;
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        baseKey.DeleteSubKeyTree(item.RegistrySubKey, throwOnMissingSubKey: false);

        return new CleanupRecord
        {
            Id = id,
            AppName = appName,
            Kind = LeftoverKind.RegistryKey,
            OriginalLocation = fullKey,
            BackupLocation = backup,
            RegistryHive = item.RegistryHive,
            RegistrySubKey = item.RegistrySubKey,
            RegistryView = item.RegistryView
        };
    }

    private Task<CleanupRecord> QuarantineFileSystemAsync(string appName, LeftoverItem item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!PathSafety.IsSafeCleanupTarget(item.Location, out var reason))
            throw new InvalidOperationException(reason);

        var isDirectory = Directory.Exists(item.Location);
        var isFile = File.Exists(item.Location);
        if (!isDirectory && !isFile) throw new FileNotFoundException("The item no longer exists.", item.Location);

        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(QuarantineRoot, id);
        Directory.CreateDirectory(directory);
        var backup = Path.Combine(directory, isDirectory ? "folder" : "file" + Path.GetExtension(item.Location));

        if (isDirectory) MoveDirectoryWithFallback(item.Location, backup);
        else MoveFileWithFallback(item.Location, backup);

        return Task.FromResult(new CleanupRecord
        {
            Id = id,
            AppName = appName,
            Kind = isDirectory ? LeftoverKind.Folder : LeftoverKind.File,
            OriginalLocation = item.Location,
            BackupLocation = backup
        });
    }

    private async Task SaveHistoryAsync(IReadOnlyList<CleanupRecord> records, CancellationToken cancellationToken)
    {
        var temporary = HistoryFile + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, records, JsonOptions, cancellationToken);
            File.Move(temporary, HistoryFile, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void MoveFileWithFallback(string source, string destination)
    {
        try { File.Move(source, destination); }
        catch (IOException)
        {
            File.Copy(source, destination, overwrite: false);
            File.Delete(source);
        }
    }

    private static void MoveDirectoryWithFallback(string source, string destination)
    {
        try { Directory.Move(source, destination); }
        catch (IOException)
        {
            CopyDirectory(source, destination);
            Directory.Delete(source, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        foreach (var child in Directory.EnumerateDirectories(source))
            CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }
}
