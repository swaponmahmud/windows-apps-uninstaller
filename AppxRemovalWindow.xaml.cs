using System.Windows;
using WindowsAppsUninstaller.Models;
using WindowsAppsUninstaller.Services;

namespace WindowsAppsUninstaller;

public partial class AppxRemovalWindow : Window
{
    public AppxRemovalWindow(InstalledApp app, AppxRemovalPlan plan, bool allUsers)
    {
        InitializeComponent();
        SummaryText.Text = $"Force uninstall · {app.DisplayName}";
        ScopeText.Text = allUsers
            ? "Windows will process each listed user separately. Provisioning entries apply to future Windows accounts."
            : "Only the current Windows account is in scope.";
        ReviewGrid.ItemsSource = plan.Registrations.Select(target => new
        {
            target.Package,
            Scope = allUsers ? target.UserSid : "Current Windows account"
        }).Concat(plan.Provisioned.Select(package => new { Package = package, Scope = "Windows provisioning for new accounts" }))
            .ToArray();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
