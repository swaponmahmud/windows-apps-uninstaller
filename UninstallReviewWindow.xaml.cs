using System.Windows;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller;

public partial class UninstallReviewWindow : Window
{
    private readonly IReadOnlyList<InstalledApp> _selected;
    private readonly bool _autoScan;

    public UninstallReviewWindow(IReadOnlyList<InstalledApp> selected, bool allUsers, bool autoScan)
    {
        _selected = selected;
        _autoScan = autoScan;
        InitializeComponent();
        AllAccountsOption.Visibility = selected.Any(app => app.CanUninstall && app.Kind == AppKind.Store)
            ? Visibility.Visible : Visibility.Collapsed;
        AllAccountsOption.IsChecked = allUsers;
        UpdateReview();
    }

    public bool AllUsers => AllAccountsOption.Visibility == Visibility.Visible && AllAccountsOption.IsChecked == true;

    private void ScopeChanged(object sender, RoutedEventArgs e)
    {
        if (ConfirmButton is not null) UpdateReview();
    }

    private void UpdateReview()
    {
        var allUsers = AllUsers;
        var count = _selected.Count(app => app.CanUninstallInScope(allUsers));
        var hasHiddenComponents = _selected.Any(app => app.IsSystemComponent && app.CanUninstallInScope(allUsers));
        var needsBroaderScope = !allUsers && _selected.Any(app => app.CanUninstall && app.RequiresAllUsers);
        SummaryText.Text = count > 0 ? $"Uninstall {count:N0} selected app(s)?" : "Review the selected apps";
        ScopeText.Text = needsBroaderScope
            ? "Some selected apps are available only for other accounts or for new users. Enable all-accounts removal to include them."
            : _autoScan && _selected.Any(app => app.CanScanLeftovers && app.CanUninstallInScope(allUsers))
                ? "After uninstall, you can review leftovers from regular apps together." : "Uninstallers run one at a time.";
        DependencyNotice.Visibility = hasHiddenComponents ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.IsEnabled = count > 0;
        ReviewGrid.ItemsSource = _selected.Select(app => new
        {
            App = app,
            Action = !app.CanUninstall ? (app.CanForceUninstall ? "Skip — requires force uninstall" : "Skip — protected component") :
                app.Kind == AppKind.Desktop ? (app.IsSystemComponent ? "Run hidden component uninstaller" : "Run registered uninstaller") :
                allUsers ? "All accounts and Windows provisioning" :
                app.RequiresAllUsers ? "Skip — requires all-accounts removal" : "Current Windows account"
        }).ToArray();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
