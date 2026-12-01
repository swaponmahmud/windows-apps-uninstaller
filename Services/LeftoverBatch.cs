using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

internal static class LeftoverBatch
{
    public static IReadOnlyList<LeftoverItem> Combine(IEnumerable<(InstalledApp App, LeftoverItem Item)> matches)
    {
        var targets = new Dictionary<string, LeftoverItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in matches.GroupBy(match => TargetKey(match.Item), StringComparer.OrdinalIgnoreCase))
        {
            var item = group.OrderBy(match => match.Item.CanPreselect).First().Item;
            var apps = group.Select(match => match.App).DistinctBy(app => app.Id).ToArray();
            item.AppName = string.Join(", ", apps.Select(app => app.DisplayName).Distinct(StringComparer.CurrentCultureIgnoreCase));
            if (apps.Length > 1) item.ReviewNote = $"Matched more than one app. {item.ReviewNote}".TrimEnd();
            targets.Add(group.Key, item);
        }

        var parents = new HashSet<LeftoverItem>();
        foreach (var key in targets.Keys)
        {
            for (var separator = key.LastIndexOf('\\'); separator >= 0; separator = key.LastIndexOf('\\', separator - 1))
            {
                if (targets.TryGetValue(key[..separator], out var parent) && parents.Add(parent))
                    parent.ReviewNote = $"Contains another result. Select the parent or its children. {parent.ReviewNote}".TrimEnd();
            }
        }
        foreach (var item in targets.Values) item.IsSelected = item.CanPreselect;

        return targets.Values.OrderBy(item => item.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(item => item.CanPreselect).ThenBy(item => item.Location, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool HasOverlappingTargets(IEnumerable<LeftoverItem> items)
    {
        var keys = items.Select(TargetKey).ToArray();
        var selected = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count != keys.Length) return true;
        foreach (var key in keys)
        {
            for (var separator = key.LastIndexOf('\\'); separator >= 0; separator = key.LastIndexOf('\\', separator - 1))
                if (selected.Contains(key[..separator])) return true;
        }
        return false;
    }

    public static bool IsCoveredBy(LeftoverItem item, IEnumerable<LeftoverItem> removed)
    {
        var target = TargetKey(item);
        return removed.Any(candidate =>
        {
            var parent = TargetKey(candidate);
            return target.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                (candidate.Kind != LeftoverKind.File && target.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        });
    }

    public static bool OverlapsInstallLocation(LeftoverItem item, IReadOnlyList<string> installLocations)
    {
        if (item.Kind == LeftoverKind.RegistryKey) return false;
        var path = Path.TrimEndingDirectorySeparator(item.Location);
        return installLocations.Any(location =>
            path.Equals(location, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(location) ? location : location + "\\", StringComparison.OrdinalIgnoreCase) ||
            (item.Kind == LeftoverKind.Folder && location.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    private static string TargetKey(LeftoverItem item)
    {
        if (item.Kind != LeftoverKind.RegistryKey)
            return $"file|{Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Location))}";

        // Leftover scanning only reads ordinary HKCU Software keys, shared by both registry views.
        var view = item.RegistryHive == "HKCU" ? "shared" : item.RegistryView;
        return $"registry|{item.RegistryHive}|{view}|{item.RegistrySubKey}";
    }
}
