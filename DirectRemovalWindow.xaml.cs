using System.Windows;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller;

public partial class DirectRemovalWindow : Window
{
    public DirectRemovalWindow(IReadOnlyList<LeftoverItem> selected, InstalledApp? forceTarget)
    {
        InitializeComponent();
        SummaryText.Text = forceTarget is null ? $"Delete {selected.Count:N0} selected item(s)?"
            : $"Force uninstall · {forceTarget.DisplayName} ({selected.Count:N0} selected)";
        if (forceTarget is null) RegistrationText.Visibility = Visibility.Collapsed;
        else RegistrationText.Text = selected.Any(item => item.IsUninstallRegistration)
            ? "The uninstall entry will be removed after the other selected items are cleaned."
            : "The uninstall entry will stay in Installed apps.";
        ReviewGrid.ItemsSource = selected;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
