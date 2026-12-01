namespace WindowsAppsUninstaller.Services;

public static class AuditLog
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudCoreSoft",
        "Windows Apps Uninstaller",
        "activity.log");

    public static async Task WriteAsync(string message)
    {
        await Gate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            await File.AppendAllTextAsync(LogPath, $"{DateTimeOffset.Now:O}\t{message}{Environment.NewLine}");
        }
        catch { }
        finally { Gate.Release(); }
    }
}
