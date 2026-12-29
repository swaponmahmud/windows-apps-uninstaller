using System.Globalization;
using System.Windows.Media;

namespace WindowsAppsUninstaller.Models;

public enum AppKind
{
    Desktop,
    Store
}

public sealed class InstalledApp
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public DateOnly? InstalledDate { get; init; }
    public string Publisher { get; init; } = string.Empty;
    public string InstallLocation { get; init; } = string.Empty;
    public string DisplayIcon { get; init; } = string.Empty;
    public ImageSource? Icon { get; internal set; }
    public bool IsMarked { get; internal set; }
    public string UninstallCommand { get; init; } = string.Empty;
    public string QuietUninstallCommand { get; init; } = string.Empty;
    public string RegistryKeyPath { get; init; } = string.Empty;
    public string RegistryHive { get; init; } = string.Empty;
    public string RegistryView { get; init; } = string.Empty;
    public string PackageFullName { get; init; } = string.Empty;
    public string PackageFamilyName { get; init; } = string.Empty;
    public string PackageName { get; init; } = string.Empty;
    public bool InstalledForCurrentUser { get; init; }
    public bool InstalledForOtherUsers { get; init; }
    public bool IsProvisioned { get; init; }
    public AppKind Kind { get; init; }
    public bool IsProtected { get; init; }
    public bool NoRemove { get; init; }
    public bool IsFramework { get; init; }
    public bool IsSystemComponent { get; init; }
    public long EstimatedSizeBytes { get; init; }

    private bool HasRegisteredUninstaller =>
        !string.IsNullOrWhiteSpace(UninstallCommand) || !string.IsNullOrWhiteSpace(QuietUninstallCommand);

    public bool CanUninstall => !IsProtected && !NoRemove && !IsFramework &&
        (!IsSystemComponent || (Kind == AppKind.Desktop && HasRegisteredUninstaller));
    public bool CanScanLeftovers => CanUninstall && !IsSystemComponent;
    public bool RequiresAllUsers => Kind == AppKind.Store && !InstalledForCurrentUser && (InstalledForOtherUsers || IsProvisioned);
    public bool CanUninstallInScope(bool allUsers) => CanUninstall && (allUsers || !RequiresAllUsers);
    public bool CanForceUninstall => Kind == AppKind.Store
        ? CanUninstall && !string.IsNullOrWhiteSpace(PackageFamilyName) && !string.IsNullOrWhiteSpace(PackageName)
        : !NoRemove && !IsSystemComponent && !IsFramework && !string.IsNullOrWhiteSpace(RegistryKeyPath);
    public bool CanStartRemoval => CanUninstall || CanForceUninstall;
    public string KindLabel => Kind == AppKind.Store ? "Store / built-in" : "Desktop";
    public string ProtectionLabel => IsFramework ? "Shared framework"
        : NoRemove ? "Vendor blocked"
        : IsProtected ? CanForceUninstall ? "Force only" : "Protected"
        : IsSystemComponent ? "Hidden component"
        : InstalledForCurrentUser ? "This account"
        : InstalledForOtherUsers ? "Other accounts"
        : IsProvisioned ? "Provisioned" : string.Empty;
    public string SizeLabel => EstimatedSizeBytes <= 0 ? "—" : FormatSize(EstimatedSizeBytes);
    public string InstalledDateLabel => InstalledDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
    public string InstalledDateHint => InstalledDate is null ? "Windows did not report a date for this app."
        : Kind == AppKind.Store ? "Package install or last update date reported by Windows."
        : "Date recorded by the installer. A repair or update can replace the original installation date.";
    public string SearchText => $"{DisplayName} {Publisher} {Version} {KindLabel} {PackageName}";

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}
