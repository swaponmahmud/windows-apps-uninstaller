using Microsoft.Win32;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

internal static class DirectRemovalService
{
    private const string UninstallRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> SharedSoftwareKeys = new(PathComparer)
    {
        "Microsoft", "Classes", "Policies", "RegisteredApplications", "Clients", "ODBC", "WOW6432Node"
    };
    private static readonly HashSet<string> SharedFolders = new(PathComparer)
    {
        "Microsoft", "Windows", "Common Files", "Packages", "Programs", "Package Cache", "WindowsApps",
        "ModifiableWindowsApps", "Windows Defender", "Windows Defender Advanced Threat Protection",
        "Application Data", "Temp", "ConnectedDevicesPlatform"
    };

    public static Task<IReadOnlyList<CleanupResult>> DeleteAsync(IReadOnlyList<LeftoverItem> items, InstalledApp? forceTarget = null) =>
        Task.Run<IReadOnlyList<CleanupResult>>(() =>
        {
            if (LeftoverBatch.HasOverlappingTargets(items))
                throw new InvalidOperationException("The selected targets overlap.");
            if (forceTarget is not null) VerifyForceTarget(forceTarget);

            var results = new List<CleanupResult>();
            foreach (var item in items.OrderBy(item => item.IsUninstallRegistration))
            {
                try
                {
                    if (!item.CanSelect) throw new InvalidOperationException(item.BlockReason);
                    var reason = GetBlockReason(item);
                    if (reason.Length > 0) throw new InvalidOperationException(reason);
                    if (item.IsUninstallRegistration)
                    {
                        if (forceTarget is not null && !MatchesRegistration(item, forceTarget))
                            throw new InvalidOperationException("This is a different app's uninstall entry.");
                        if (results.Any(result => !result.Succeeded &&
                            (forceTarget is not null || result.Item.AppName == item.AppName)))
                            throw new InvalidOperationException("Uninstall entry kept so you can retry the failed cleanup items.");
                    }

                    var removed = item.Kind == LeftoverKind.RegistryKey ? DeleteRegistryKey(item) : DeletePath(item);
                    results.Add(new CleanupResult(item, true, removed ? "Permanently deleted." : "Already missing.", null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                    or InvalidOperationException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
                {
                    results.Add(new CleanupResult(item, false, ex.Message, null));
                }
            }
            return results;
        });

    public static string GetBlockReason(LeftoverItem item)
    {
        if (item.Kind == LeftoverKind.RegistryKey)
        {
            if (item.RegistryHive is not ("HKCU" or "HKLM") || item.RegistryView is not ("32-bit" or "64-bit"))
                return "Unsupported registry location.";
            var segments = item.RegistrySubKey.Split('\\');
            if (segments.Any(segment => segment.Length == 0 || segment.Contains('\0')))
                return "Invalid registry path.";
            if (item.IsUninstallRegistration)
                return IsUninstallEntry(item.RegistrySubKey) ? "" : "Not an individual uninstall entry.";
            return segments.Length is 2 or 3 && PathComparer.Equals(segments[0], "SOFTWARE") &&
                !SharedSoftwareKeys.Contains(segments[1]) ? "" : "Shared Windows registry locations are protected.";
        }
        if (item.Kind is not (LeftoverKind.File or LeftoverKind.Folder))
            return "Unsupported cleanup item.";
        var blockReason = GetPathBlockReason(item);
        if (blockReason.Length > 0) return blockReason;
        try { CheckPath(item); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return ex.Message; }
        return "";
    }

    private static string GetPathBlockReason(LeftoverItem item)
    {
        var path = item.Location;
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.Contains('/') || path.Contains('\0') || path.AsSpan(2).Contains(':'))
            return "Only full paths on local drives are supported.";
        var segments = path[3..].Split('\\');
        if (segments.Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')))
            return "The file path contains ambiguous segments.";
        if (!PathSafety.IsSafeCleanupTarget(path, out var reason)) return reason;
        if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return "Only fixed local drives are supported.";

        var profile = Folder(Environment.SpecialFolder.UserProfile);
        var users = Path.GetDirectoryName(profile);
        var programFiles = Folder(Environment.SpecialFolder.ProgramFiles);
        var x86 = Folder(Environment.SpecialFolder.ProgramFilesX86);
        var programData = Folder(Environment.SpecialFolder.CommonApplicationData);
        var localData = Folder(Environment.SpecialFolder.LocalApplicationData);
        var roamingData = Folder(Environment.SpecialFolder.ApplicationData);
        var protectedLocations = new[]
        {
            Folder(Environment.SpecialFolder.Windows), Folder(Environment.SpecialFolder.DesktopDirectory),
            Folder(Environment.SpecialFolder.MyDocuments), Folder(Environment.SpecialFolder.MyPictures),
            Folder(Environment.SpecialFolder.MyMusic), Folder(Environment.SpecialFolder.MyVideos),
            Path.Combine(profile, "Downloads"), Path.Combine(profile, "OneDrive"),
            Path.Combine(localData, "CloudCoreSoft", "Windows Apps Uninstaller"), AppContext.BaseDirectory
        };
        if (protectedLocations.Any(location => location.Length > 0 && (Within(path, location) || Within(location, path))))
            return "This path overlaps a protected system, user data, or uninstaller folder.";

        string[] roots = [programFiles, x86, programData, localData, roamingData];
        var root = roots.FirstOrDefault(location => location.Length > 0 && Within(path, location));
        if (root is not null)
        {
            var relative = Path.GetRelativePath(root, path).Split('\\');
            if (relative.Length == 1 && SharedFolders.Contains(relative[0]))
                return "Shared application folders are protected.";
            if (relative[0].Equals("Packages", StringComparison.OrdinalIgnoreCase) &&
                (relative.Length != 2 || !path.StartsWith(localData + "\\Packages\\", StringComparison.OrdinalIgnoreCase)))
                return "Only individual current-user package data folders can be cleaned.";
            if (relative[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                relative[0].Equals("Common Files", StringComparison.OrdinalIgnoreCase) ||
                relative[0].Equals("ModifiableWindowsApps", StringComparison.OrdinalIgnoreCase) ||
                relative[0].StartsWith("Windows", StringComparison.OrdinalIgnoreCase))
                return "Shared Windows application locations are protected.";
        }
        else if (!item.IsRegisteredLocation || (users is not null && Within(path, users)) ||
            roots.Any(location => location.Length > 0 && Within(location, path)) ||
            !MatchesAppFolder(path, item.AppName))
        {
            return "Outside standard app folders, the registered location must match the app's name.";
        }
        return "";
    }

    private static bool MatchesAppFolder(string path, string appName)
    {
        static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var name = Normalize(appName.Split('(', '[', StringSplitOptions.TrimEntries)[0]);
        return name.Length >= 4 && PathComparer.Equals(name, Normalize(Path.GetFileNameWithoutExtension(path)));
    }

    private static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);

    private static bool Within(string path, string root)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(root);
        return PathComparer.Equals(Path.TrimEndingDirectorySeparator(path), trimmed) ||
            path.StartsWith(Path.EndsInDirectorySeparator(trimmed) ? trimmed : trimmed + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DeletePath(LeftoverItem item)
    {
        if (!CheckPath(item)) return false;
        if (item.Kind == LeftoverKind.Folder) Directory.Delete(item.Location, recursive: true);
        else File.Delete(item.Location);
        return true;
    }

    private static bool CheckPath(LeftoverItem item)
    {
        var location = item.Location;
        var current = location[..3];
        foreach (var segment in location[3..].Split('\\'))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"A link or mount point blocks deletion: {current}");
            if (attributes.HasFlag(FileAttributes.Directory) != (current != location || item.Kind == LeftoverKind.Folder))
                throw new InvalidOperationException("The type of the reviewed path has changed. Scan again.");
        }
        return true;
    }

    private static bool IsUninstallEntry(string subKey) =>
        subKey.StartsWith(UninstallRoot, StringComparison.OrdinalIgnoreCase) &&
        subKey.Length > UninstallRoot.Length && !subKey.AsSpan(UninstallRoot.Length).Contains('\\');

    private static bool MatchesRegistration(LeftoverItem item, InstalledApp app) =>
        item.RegistryHive == app.RegistryHive && item.RegistryView == app.RegistryView &&
        PathComparer.Equals(item.RegistrySubKey, app.RegistryKeyPath);

    private static void VerifyForceTarget(InstalledApp app)
    {
        if (!app.CanForceUninstall || app.RegistryHive is not ("HKCU" or "HKLM") ||
            app.RegistryView is not ("32-bit" or "64-bit") || !IsUninstallEntry(app.RegistryKeyPath))
            throw new InvalidOperationException("Force uninstall requires an eligible desktop app.");
        using var entry = RegistryLinkSafety.OpenVerifiedPath(app.RegistryHive, app.RegistryKeyPath, app.RegistryView);
        if (entry is null || ReadString(entry, "DisplayName").Trim() != app.DisplayName ||
            ReadString(entry, "Publisher") != app.Publisher || ReadString(entry, "DisplayVersion") != app.Version ||
            IsMarked(entry, "NoRemove") || IsMarked(entry, "SystemComponent"))
            throw new InvalidOperationException("The app registration has changed. Refresh the app list before trying again.");
    }

    private static bool IsMarked(RegistryKey key, string name) => Convert.ToString(key.GetValue(name)) == "1";

    private static string ReadString(RegistryKey key, string name) =>
        Convert.ToString(key.GetValue(name, string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";

    private static RegistryKey OpenRoot(string hive, string view) => RegistryKey.OpenBaseKey(
        hive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
        view == "32-bit" ? RegistryView.Registry32 : RegistryView.Registry64);

    private static bool DeleteRegistryKey(LeftoverItem item)
    {
        using var root = OpenRoot(item.RegistryHive, item.RegistryView);
        using var key = RegistryLinkSafety.OpenVerifiedPath(item.RegistryHive, item.RegistrySubKey, item.RegistryView);
        if (key is null) return false;
        if (item.IsUninstallRegistration && (IsMarked(key, "NoRemove") || IsMarked(key, "SystemComponent")))
            throw new InvalidOperationException("Windows marks this uninstall entry as protected.");
        RegistryLinkSafety.VerifyDescendants(key, item.RegistryView);
        root.DeleteSubKeyTree(item.RegistrySubKey, throwOnMissingSubKey: false);
        return true;
    }
}
