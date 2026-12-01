using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WindowsAppsUninstaller.Models;

public enum LeftoverKind
{
    Folder,
    File,
    RegistryKey
}

public enum MatchConfidence
{
    High,
    Medium
}

public sealed class LeftoverItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public LeftoverKind Kind { get; init; }
    public string Location { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public MatchConfidence Confidence { get; init; }
    public long SizeBytes { get; init; }
    public string RegistryHive { get; init; } = string.Empty;
    public string RegistrySubKey { get; init; } = string.Empty;
    public string RegistryView { get; init; } = string.Empty;
    public string AppName { get; internal set; } = string.Empty;
    internal string ReviewNote { get; set; } = string.Empty;
    internal bool IsUninstallRegistration { get; init; }
    internal bool IsRegisteredLocation { get; init; }
    internal string BlockReason { get; set; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public string KindLabel => Kind switch
    {
        LeftoverKind.RegistryKey => "Registry",
        LeftoverKind.Folder => "Folder",
        _ => "File"
    };
    public bool CanSelect => BlockReason.Length == 0;
    public bool CanPreselect => CanSelect && Confidence == MatchConfidence.High && ReviewNote.Length == 0;
    public string ConfidenceLabel => !CanSelect ? "Blocked" : CanPreselect ? "High" : "Review";
    public string MatchDetail => string.Join(" ", new[] { BlockReason, ReviewNote, Reason }.Where(text => text.Length > 0));
    public string SizeLabel => SizeBytes <= 0 ? "—" : FormatSize(SizeBytes);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}
