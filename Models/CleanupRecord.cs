namespace WindowsAppsUninstaller.Models;

public sealed class CleanupRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AppName { get; set; } = string.Empty;
    public LeftoverKind Kind { get; set; }
    public string OriginalLocation { get; set; } = string.Empty;
    public string BackupLocation { get; set; } = string.Empty;
    public string RegistryHive { get; set; } = string.Empty;
    public string RegistrySubKey { get; set; } = string.Empty;
    public string RegistryView { get; set; } = string.Empty;
    public DateTimeOffset RemovedAt { get; set; } = DateTimeOffset.Now;
    public bool Restored { get; set; }
    public bool DeletionStarted { get; set; }
    public bool PermanentlyDeleted { get; set; }
    public bool CanRestore => !Restored && !DeletionStarted && !PermanentlyDeleted;
    public bool CanDeleteBackup => !PermanentlyDeleted && (!Restored || Kind == LeftoverKind.RegistryKey);
    public string StateLabel => PermanentlyDeleted ? "Permanently deleted"
        : DeletionStarted ? "Deletion incomplete"
        : Restored ? "Restored" : "Quarantined";
    public string RemovedAtLabel => RemovedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    public string KindLabel => Kind == LeftoverKind.RegistryKey ? "Registry" : Kind == LeftoverKind.Folder ? "Folder" : "File";
}
