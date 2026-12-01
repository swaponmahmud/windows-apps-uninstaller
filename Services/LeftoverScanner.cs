using Microsoft.Win32;
using System.Text;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed class LeftoverScanner
{
    private static readonly HashSet<string> SharedRegistryParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "RegisteredApplications", "Clients", "ODBC", "WOW6432Node"
    };

    public Task<IReadOnlyList<LeftoverItem>> ScanAsync(InstalledApp app, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(app, force: false, cancellationToken), cancellationToken);

    internal Task<IReadOnlyList<LeftoverItem>> ScanForceUninstallAsync(InstalledApp app) =>
        Task.Run(() => Scan(app, force: true, CancellationToken.None));

    private static IReadOnlyList<LeftoverItem> Scan(InstalledApp app, bool force, CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, LeftoverItem>(StringComparer.OrdinalIgnoreCase);
        var names = BuildIdentityNames(app);
        var publisherNames = BuildPublisherNames(app.Publisher);

        AddKnownPaths(app, results, cancellationToken);
        if (force && results.Count == 0 &&
            AppIconLoader.GetRegisteredIconPath(app.DisplayIcon, out _) is string executable &&
            Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(executable) && PathSafety.IsSafeCleanupTarget(executable, out _))
        {
            AddFileSystemResult(executable, "Executable referenced by the app's registered icon", MatchConfidence.Medium,
                results, cancellationToken);
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScanDirectoryRoot(root, names, publisherNames, results, cancellationToken);
        }

        ScanRegistry(app, names, publisherNames, results, cancellationToken);
        return results.Values
            .OrderByDescending(x => x.Confidence)
            .ThenBy(x => x.Kind)
            .ThenBy(x => x.Location, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static void AddKnownPaths(InstalledApp app, Dictionary<string, LeftoverItem> results, CancellationToken cancellationToken)
    {
        if (app.Kind == AppKind.Desktop && !string.IsNullOrWhiteSpace(app.InstallLocation) &&
            (Directory.Exists(app.InstallLocation) || File.Exists(app.InstallLocation)))
        {
            var path = Path.GetFullPath(app.InstallLocation);
            if (PathSafety.IsSafeCleanupTarget(path, out _))
                AddFileSystemResult(path, "Registered install location still exists", MatchConfidence.High, results, cancellationToken,
                    isRegisteredLocation: true);
        }

        if (!string.IsNullOrWhiteSpace(app.PackageFamilyName))
        {
            var packageData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", app.PackageFamilyName);
            if (Directory.Exists(packageData))
                AddFileSystemResult(packageData, "Exact Store package data folder", MatchConfidence.High, results, cancellationToken);
        }
    }

    private static void ScanDirectoryRoot(
        string root,
        IReadOnlyList<string> names,
        IReadOnlyList<string> publisherNames,
        Dictionary<string, LeftoverItem> results,
        CancellationToken cancellationToken)
    {
        IEnumerable<string> children;
        try { children = Directory.EnumerateFileSystemEntries(root).ToArray(); }
        catch { return; }

        foreach (var path in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var leaf = Path.GetFileName(path);
            var confidence = MatchName(leaf, names);
            if (confidence is not null && PathSafety.IsSafeCleanupTarget(path, out _))
            {
                AddFileSystemResult(path, $"Name matches the selected app under {root}", confidence.Value, results, cancellationToken);
                continue;
            }

            if (!Directory.Exists(path) || MatchName(leaf, publisherNames) is null) continue;
            IEnumerable<string> vendorChildren;
            try { vendorChildren = Directory.EnumerateFileSystemEntries(path).ToArray(); }
            catch { continue; }

            foreach (var nested in vendorChildren)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nestedConfidence = MatchName(Path.GetFileName(nested), names);
                if (nestedConfidence is not null && PathSafety.IsSafeCleanupTarget(nested, out _))
                    AddFileSystemResult(nested, $"App folder inside publisher folder {leaf}", nestedConfidence.Value, results, cancellationToken);
            }
        }
    }

    private static void ScanRegistry(
        InstalledApp app,
        IReadOnlyList<string> names,
        IReadOnlyList<string> publisherNames,
        Dictionary<string, LeftoverItem> results,
        CancellationToken cancellationToken)
    {
        var roots = new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64, "HKCU"),
            (RegistryHive.CurrentUser, RegistryView.Registry32, "HKCU"),
            (RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM")
        };

        foreach (var (hive, view, hiveLabel) in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var software = baseKey.OpenSubKey("SOFTWARE");
                if (software is null) continue;

                foreach (var childName in software.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (SharedRegistryParents.Contains(childName))
                    {
                        if (MatchName(childName, publisherNames) is not null)
                            ScanPublisherChildren(software, childName, names, publisherNames, hiveLabel, view, results);
                        continue;
                    }
                    var confidence = MatchName(childName, names);
                    if (confidence is not null)
                    {
                        AddRegistryResult(hiveLabel, $@"SOFTWARE\{childName}", view, "Registry key name matches the selected app", confidence.Value, results);
                        continue;
                    }

                    ScanPublisherChildren(software, childName, names, publisherNames, hiveLabel, view, results);
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(app.RegistryKeyPath))
        {
            var hive = app.RegistryHive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var view = app.RegistryView == "32-bit" ? RegistryView.Registry32 : RegistryView.Registry64;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(app.RegistryKeyPath);
                if (key is not null)
                    AddRegistryResult(app.RegistryHive, app.RegistryKeyPath, view, "Uninstaller registration remains", MatchConfidence.High,
                        results, isUninstallRegistration: true);
            }
            catch { }
        }
    }

    private static void ScanPublisherChildren(
        RegistryKey software,
        string childName,
        IReadOnlyList<string> names,
        IReadOnlyList<string> publisherNames,
        string hiveLabel,
        RegistryView view,
        Dictionary<string, LeftoverItem> results)
    {
        if (MatchName(childName, publisherNames) is null && !SharedRegistryParents.Contains(childName)) return;
        try
        {
            using var publisher = software.OpenSubKey(childName);
            if (publisher is null) return;
            foreach (var appChild in publisher.GetSubKeyNames())
            {
                var nestedConfidence = MatchName(appChild, names);
                if (nestedConfidence is not null)
                    AddRegistryResult(hiveLabel, $@"SOFTWARE\{childName}\{appChild}", view, "App key inside its publisher key", nestedConfidence.Value, results);
            }
        }
        catch { }
    }

    private static void AddFileSystemResult(
        string path,
        string reason,
        MatchConfidence confidence,
        Dictionary<string, LeftoverItem> results,
        CancellationToken cancellationToken,
        bool isRegisteredLocation = false)
    {
        string fullPath;
        try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return; }
        if (results.ContainsKey($"fs|{fullPath}")) return;

        var isDirectory = Directory.Exists(fullPath);
        var isFile = File.Exists(fullPath);
        if (!isDirectory && !isFile) return;

        results[$"fs|{fullPath}"] = new LeftoverItem
        {
            Kind = isDirectory ? LeftoverKind.Folder : LeftoverKind.File,
            Location = fullPath,
            Reason = reason,
            Confidence = confidence,
            IsRegisteredLocation = isRegisteredLocation,
            SizeBytes = GetSize(fullPath, isDirectory, cancellationToken),
            IsSelected = confidence == MatchConfidence.High
        };
    }

    private static void AddRegistryResult(
        string hive,
        string subKey,
        RegistryView view,
        string reason,
        MatchConfidence confidence,
        Dictionary<string, LeftoverItem> results,
        bool isUninstallRegistration = false)
    {
        var viewLabel = view == RegistryView.Registry64 ? "64-bit" : "32-bit";
        var id = $"reg|{hive}|{viewLabel}|{subKey}";
        results.TryAdd(id, new LeftoverItem
        {
            Kind = LeftoverKind.RegistryKey,
            Location = $@"{hive}\{subKey} ({viewLabel})",
            RegistryHive = hive,
            RegistrySubKey = subKey,
            RegistryView = viewLabel,
            Reason = reason,
            Confidence = confidence,
            IsUninstallRegistration = isUninstallRegistration,
            IsSelected = confidence == MatchConfidence.High
        });
    }

    private static MatchConfidence? MatchName(string candidate, IReadOnlyList<string> identities)
    {
        var normalized = Normalize(candidate);
        if (normalized.Length < 4) return null;

        foreach (var identity in identities)
        {
            if (normalized.Equals(identity, StringComparison.OrdinalIgnoreCase)) return MatchConfidence.High;
            if (identity.Length >= 7 && normalized.Contains(identity, StringComparison.OrdinalIgnoreCase)) return MatchConfidence.Medium;
        }
        return null;
    }

    private static IReadOnlyList<string> BuildIdentityNames(InstalledApp app)
    {
        var values = new List<string> { app.DisplayName, app.PackageName };
        if (!string.IsNullOrWhiteSpace(app.DisplayName))
        {
            var beforeParen = app.DisplayName.Split('(', '[', StringSplitOptions.TrimEntries)[0];
            values.Add(beforeParen);
        }

        return values.Select(Normalize).Where(v => v.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IReadOnlyList<string> BuildPublisherNames(string publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return Array.Empty<string>();
        var cleaned = publisher.Replace("CN=", string.Empty, StringComparison.OrdinalIgnoreCase).Split(',')[0];
        var firstWord = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return new[] { Normalize(cleaned), Normalize(publisher), Normalize(firstWord) }
            .Where(v => v.Length >= 5)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        return builder.ToString();
    }

    private static long GetSize(string path, bool isDirectory, CancellationToken cancellationToken)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return 0;
            if (!isDirectory) return new FileInfo(path).Length;
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
            }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var length = new FileInfo(file).Length;
                    total = length > long.MaxValue - total ? long.MaxValue : total + length;
                }
                catch { }
            }
            return total;
        }
        catch { return 0; }
    }
}
