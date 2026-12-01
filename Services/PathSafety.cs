namespace WindowsAppsUninstaller.Services;

public static class PathSafety
{
    public static bool IsSafeCleanupTarget(string path, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "The path is empty.";
            return false;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)).TrimEnd(Path.DirectorySeparatorChar); }
        catch
        {
            reason = "The path is invalid.";
            return false;
        }

        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar) ?? string.Empty,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd(Path.DirectorySeparatorChar),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).TrimEnd(Path.DirectorySeparatorChar)
        };

        if (protectedPaths.Contains(fullPath))
        {
            reason = "Windows or a shared root folder cannot be removed.";
            return false;
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullPath.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Items inside the Windows directory are never removed by the leftover cleaner.";
            return false;
        }

        var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps").TrimEnd(Path.DirectorySeparatorChar);
        if (fullPath.Equals(windowsApps, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(windowsApps + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            reason = "The protected WindowsApps package store is managed only by Windows package removal APIs.";
            return false;
        }

        if (fullPath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length < 2)
        {
            reason = "The path is too broad to remove safely.";
            return false;
        }

        return true;
    }
}
