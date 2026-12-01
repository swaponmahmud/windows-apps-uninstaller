using System.Windows;
using WindowsAppsUninstaller.Services;

namespace WindowsAppsUninstaller;

public partial class DeleteBackupsWindow : Window
{
    public DeleteBackupsWindow(IReadOnlyList<BackupDeletionPreview> backups)
    {
        InitializeComponent();
        BackupGrid.ItemsSource = backups;
        var knownBytes = backups.Sum(backup => (decimal)(backup.SizeBytes ?? 0));
        var size = BackupDeletionPreview.FormatSize((long)Math.Min(knownBytes, long.MaxValue));
        var unknown = backups.Count(backup => backup.SizeBytes is null);
        SummaryText.Text = $"{backups.Count:N0} selected backup(s) · {size} estimated file size"
            + (unknown > 0 ? $" · {unknown:N0} unknown" : "");
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
