using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using WindowsAppsUninstaller.Models;
using WindowsAppsUninstaller.Services;

namespace WindowsAppsUninstaller;

public partial class MainWindow : Window
{
    private readonly AppInventoryService _inventoryService = new();
    private readonly UninstallService _uninstallService = new();
    private readonly LeftoverScanner _leftoverScanner = new();
    private readonly CleanupService _cleanupService = new();
    private InstalledApp? _forceTarget;
    private bool _busy;

    public ObservableCollection<InstalledApp> Apps { get; } = [];
    public ObservableCollection<LeftoverItem> Leftovers { get; } = [];
    public ObservableCollection<CleanupRecord> History { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        Loaded += MainWindow_Loaded;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var view = CollectionViewSource.GetDefaultView(Apps);
        view.Filter = FilterApp;
        await Task.WhenAll(LoadAppsAsync(), LoadHistoryAsync());
    }

    private async Task LoadAppsAsync()
    {
        SetBusy(true, "Reading desktop, Store and built-in applications…");
        try
        {
            await RefreshInventoryAsync();
            StatusText.Text = $"Loaded {Apps.Count:N0} installed app entries.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not load the application list.";
            MessageBox.Show(this, ex.Message, "Inventory error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private async Task RefreshInventoryAsync()
    {
        var apps = await _inventoryService.LoadAsync();
        Apps.Clear();
        foreach (var app in apps) Apps.Add(app);
        await AuditLog.WriteAsync($"Inventory loaded: {Apps.Count} entries");
    }

    private bool FilterApp(object item)
    {
        if (item is not InstalledApp app) return false;
        if (ShowSystemCheckBox?.IsChecked != true &&
            (app.IsSystemComponent || app.IsFramework || (app.IsProtected && !app.CanForceUninstall))) return false;
        var query = SearchBox?.Text?.Trim();
        return string.IsNullOrWhiteSpace(query) || app.SearchText.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => CollectionViewSource.GetDefaultView(Apps)?.Refresh();
    private void FilterChanged(object sender, RoutedEventArgs e) => CollectionViewSource.GetDefaultView(Apps)?.Refresh();

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy) await LoadAppsAsync();
    }

    private void AppsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAppActions();

    private void AppMark_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not CheckBox { DataContext: InstalledApp app } checkbox) return;
        app.IsMarked = checkbox.IsChecked == true;
        if (!Apps.Any(entry => entry.IsMarked)) AppsGrid.UnselectAll();
        UpdateAppActions();
    }

    private InstalledApp[] GetBatchSelection()
    {
        var marked = Apps.Where(app => app.IsMarked).ToArray();
        return marked.Length > 0 ? marked : AppsGrid.SelectedItems.Cast<InstalledApp>().ToArray();
    }

    private void UpdateAppActions()
    {
        if (SelectedAppText is null || ForceUninstallButton is null) return;
        var selected = GetBatchSelection();
        var removable = selected.Count(app => app.CanUninstall);
        SelectedAppText.Text = selected.Any(app => app.IsMarked) ? $"{selected.Length:N0} marked · {removable:N0} removable" : selected.Length switch
        {
            0 => "Select one or more apps",
            1 => selected[0].DisplayName,
            _ => $"{selected.Length:N0} selected · {removable:N0} removable"
        };
        ScanButton.IsEnabled = !_busy && selected.Any(app => app.CanScanLeftovers);
        UninstallButton.IsEnabled = !_busy && removable > 0;
        ForceUninstallButton.IsEnabled = !_busy && selected.Length == 1 && selected[0].CanForceUninstall;
        UninstallButton.Content = removable > 1 ? $"Uninstall {removable:N0} apps" : "Uninstall selected";
        var hasStoreApps = selected.Any(app => app.CanUninstall && app.Kind == AppKind.Store);
        AllUsersCheckBox.IsEnabled = !_busy && hasStoreApps;
        if (!hasStoreApps) AllUsersCheckBox.IsChecked = false;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var apps = GetBatchSelection().Where(app => app.CanScanLeftovers).ToArray();
        if (apps.Length == 0) return;
        SetBusy(true);
        try
        {
            await ScanAppsAsync(apps);
            StatusText.Text = LeftoverSummaryText.Text;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not complete the leftover review.";
            MessageBox.Show(this, ex.Message, "Scan error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private async void ForceUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || GetBatchSelection() is not [{ CanForceUninstall: true } app]) return;
        await StartForceUninstallAsync(app);
    }

    private async Task StartForceUninstallAsync(InstalledApp app)
    {
        if (app.Kind == AppKind.Store)
        {
            // This only broadens the read-only preview. The removal dialog must still be confirmed.
            await ForcePackageAsync(app, app.RequiresAllUsers || AllUsersCheckBox.IsChecked == true, AutoScanCheckBox.IsChecked == true);
            return;
        }
        SetBusy(true, $"Preparing force uninstall for {app.DisplayName}…");
        try
        {
            await ScanAppsAsync([app], retainedInstallLocations: GetRetainedInstallLocations([app.Id]), forceTarget: app);
            StatusText.Text = Leftovers.Any(item => item.CanSelect)
                ? "Choose which items to remove, then review the selection."
                : "No eligible removal targets were found.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not prepare force uninstall.";
            MessageBox.Show(this, ex.Message, "Force uninstall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private async Task ForcePackageAsync(InstalledApp app, bool allUsers, bool autoScan)
    {
        SetBusy(true, $"Reading Windows package registrations for {app.DisplayName}…");
        try
        {
            var plan = await AppxRemovalService.PreviewAsync(app, allUsers);
            if (!plan.HasTargets)
            {
                var scope = allUsers ? "for any user or Windows provisioning" : "for the current user";
                await RefreshInventoryAsync();
                StatusText.Text = $"Windows reports no package registration {scope}.";
                MessageBox.Show(this, StatusText.Text, "Force uninstall", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var review = new AppxRemovalWindow(app, plan, allUsers) { Owner = this };
            if (review.ShowDialog() != true)
            {
                StatusText.Text = "Force uninstall cancelled.";
                return;
            }
            StatusText.Text = $"Removing registered packages for {app.DisplayName}…";
            var result = await AppxRemovalService.ForceAsync(app, allUsers, plan);
            await AuditLog.WriteAsync($"Force package uninstall '{app.DisplayName}', allUsers={allUsers}, exit={result.ExitCode}: {result.StandardError}");
            var errors = new List<string>();
            if (!result.Succeeded) errors.Add(result.StandardError);
            try { await RefreshInventoryAsync(); }
            catch (Exception ex) { errors.Add($"Inventory refresh: {ex.Message}"); }
            if (result.Succeeded && !result.AlreadyAbsent && autoScan)
                await ScanAppsAsync([app], retainedInstallLocations: GetRetainedInstallLocations([app.Id]));
            StatusText.Text = result.AlreadyAbsent ? $"{app.DisplayName} was already absent in the reviewed scope."
                : result.Succeeded ? $"Windows confirmed removal in the selected scope for {app.DisplayName}."
                : $"Windows reported that Force uninstall did not complete for {app.DisplayName}.";
            ShowOperationErrors(errors, "Force uninstall results");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not complete package force uninstall.";
            MessageBox.Show(this, ex.Message, "Force uninstall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private IReadOnlyList<string> GetRetainedInstallLocations(IEnumerable<string> excludedIds, IEnumerable<InstalledApp>? additional = null)
    {
        var excluded = excludedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Apps.Concat(additional ?? []).Where(app => !excluded.Contains(app.Id) && Path.IsPathFullyQualified(app.InstallLocation))
            .Select(app => Path.TrimEndingDirectorySeparator(app.InstallLocation)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task ScanAppsAsync(IReadOnlyList<InstalledApp> apps, IReadOnlySet<string>? restartPending = null,
        IReadOnlyList<string>? retainedInstallLocations = null, InstalledApp? forceTarget = null)
    {
        var matches = new List<(InstalledApp App, LeftoverItem Item)>();
        var errors = new List<string>();
        for (var index = 0; index < apps.Count; index++)
        {
            var app = apps[index];
            StatusText.Text = $"Scanning ({index + 1}/{apps.Count}) · {app.DisplayName}";
            try
            {
                var items = forceTarget is null ? await _leftoverScanner.ScanAsync(app) : await _leftoverScanner.ScanForceUninstallAsync(app);
                foreach (var item in items)
                {
                    item.AppName = app.DisplayName;
                    item.BlockReason = DirectRemovalService.GetBlockReason(item);
                    if (restartPending?.Contains(app.Id) == true)
                        item.ReviewNote = "The app reported that a restart is required.";
                    if (retainedInstallLocations is not null && LeftoverBatch.OverlapsInstallLocation(item, retainedInstallLocations))
                        item.BlockReason = $"Overlaps another installed app's registered folder. {item.BlockReason}".TrimEnd();
                    matches.Add((app, item));
                }
                await AuditLog.WriteAsync($"Scanned leftovers for '{app.DisplayName}': {items.Count} matches");
            }
            catch (Exception ex)
            {
                errors.Add($"{app.DisplayName}: {ex.Message}");
                await AuditLog.WriteAsync($"Leftover scan failed for '{app.DisplayName}': {ex.Message}");
            }
        }

        var combined = LeftoverBatch.Combine(matches);
        _forceTarget = forceTarget;
        Leftovers.Clear();
        foreach (var item in combined)
        {
            if (forceTarget is not null) item.IsSelected = false;
            Leftovers.Add(item);
        }
        ScanTargetText.Text = forceTarget is not null ? $"Force uninstall · {forceTarget.DisplayName}"
            : apps.Count == 1 ? apps[0].DisplayName : $"{apps.Count:N0} apps";
        ReviewHintText.Text = forceTarget is not null
            ? "Choose app-owned files, folders and registry keys. Select the uninstall registration if you want to remove the app entry."
            : "Review the paths and app names before choosing how to clean the selected items.";
        LeftoverSummaryText.Text = $"{combined.Count:N0} item(s) · {combined.Count(item => !item.CanSelect):N0} blocked"
            + (errors.Count > 0 ? $" · {errors.Count:N0} scan(s) failed" : "");
        MainTabs.SelectedIndex = 1;
        ShowOperationErrors(errors, "Some apps could not be scanned");
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await StartUninstallAsync(GetBatchSelection());
    }

    private async void RowUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: InstalledApp app }) return;
        if (app.CanUninstall) await StartUninstallAsync([app]);
        else if (app.CanForceUninstall) await StartForceUninstallAsync(app);
    }

    private async Task StartUninstallAsync(IReadOnlyList<InstalledApp> selected)
    {
        if (!selected.Any(app => app.CanUninstall)) return;
        var autoScan = AutoScanCheckBox.IsChecked == true;
        var review = new UninstallReviewWindow(selected, AllUsersCheckBox.IsChecked == true, autoScan) { Owner = this };
        if (review.ShowDialog() != true) return;
        var allUsers = review.AllUsers;
        var apps = selected.Where(app => app.CanUninstallInScope(allUsers)).ToArray();

        SetBusy(true);
        try
        {
            await AuditLog.WriteAsync($"Uninstall started: {apps.Length} app(s), allUsers={allUsers}");
            var outcomes = await _uninstallService.UninstallBatchAsync(apps, allUsers,
                (index, app) => StatusText.Text = $"Uninstalling ({index}/{apps.Length}) · {app.DisplayName}");
            var successful = outcomes.Where(outcome => outcome.Succeeded && !outcome.Result.AlreadyAbsent).Select(outcome => outcome.App).ToArray();
            var alreadyAbsent = outcomes.Count(outcome => outcome.Result.AlreadyAbsent);
            var restartPending = outcomes.Where(outcome => outcome.RequiresRestart).Select(outcome => outcome.App.Id).ToHashSet();
            var errors = outcomes.Where(outcome => !outcome.Succeeded)
                .Select(outcome => $"{outcome.App.DisplayName}: {outcome.Error}").ToList();
            foreach (var outcome in outcomes)
                await AuditLog.WriteAsync($"Uninstall '{outcome.App.DisplayName}': exit={outcome.Result.ExitCode}"
                    + (outcome.Result.AlreadyAbsent ? ", already absent in selected scope" : outcome.Succeeded ? "" : $", error={outcome.Error}"));

            StatusText.Text = "Refreshing the installed app list…";
            try { await RefreshInventoryAsync(); }
            catch (Exception ex)
            {
                errors.Add($"Inventory refresh: {ex.Message}");
                await AuditLog.WriteAsync($"Inventory refresh failed after uninstall: {ex.Message}");
            }

            var scanTargets = successful.Where(app => app.CanScanLeftovers).ToArray();
            if (autoScan && scanTargets.Length > 0)
            {
                var retainedLocations = GetRetainedInstallLocations(successful.Select(app => app.Id),
                    outcomes.Where(outcome => !outcome.Succeeded).Select(outcome => outcome.App));
                await ScanAppsAsync(scanTargets, restartPending, retainedLocations);
            }
            StatusText.Text = $"Uninstall finished · {successful.Length:N0} removed · {outcomes.Count(outcome => !outcome.Succeeded):N0} failed"
                + (alreadyAbsent > 0 ? $" · {alreadyAbsent:N0} already absent" : "")
                + (restartPending.Count > 0 ? $" · {restartPending.Count:N0} require a restart" : "")
                + (selected.Count > apps.Length ? $" · {selected.Count - apps.Length:N0} skipped" : "");
            ShowOperationErrors(errors, "Uninstall results");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not finish the uninstall workflow.";
            MessageBox.Show(this, ex.Message, "Uninstall error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private void ShowOperationErrors(IReadOnlyList<string> errors, string title)
    {
        if (errors.Count == 0) return;
        var details = string.Join("\n\n", errors.Take(6));
        if (errors.Count > 6) details += $"\n\nSee the activity log for all {errors.Count:N0} errors.";
        MessageBox.Show(this, details, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SelectSafe_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Leftovers) item.IsSelected = item.CanPreselect;
        StatusText.Text = "High-confidence matches selected; review every location before cleanup.";
    }

    private async void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _forceTarget is not null) return;
        var selected = GetSelectedCleanupItems();
        if (selected.Length == 0) return;

        var answer = MessageBox.Show(this,
            $"Move {selected.Length:N0} selected item(s) to quarantine?\n\nOriginal files/folders and registry keys will be removed from their current locations. They can be restored from the Quarantine tab.",
            "Confirm cleanup", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        SetBusy(true, $"Quarantining {selected.Length:N0} selected leftover(s)…");
        try
        {
            var results = await Task.Run(() => _cleanupService.QuarantineAsync(selected));
            RemoveCompletedRows(results);
            await LoadHistoryAsync();
            LeftoverSummaryText.Text = $"Quarantined {results.Count(r => r.Succeeded):N0}; failed {results.Count(r => !r.Succeeded):N0}.";
            StatusText.Text = LeftoverSummaryText.Text;
            foreach (var result in results)
                await AuditLog.WriteAsync($"Cleanup '{result.Item.AppName}', '{result.Item.Location}': {result.Message}");
            var failures = results.Where(r => !r.Succeeded).Select(r => $"{r.Item.Location}: {r.Message}").ToArray();
            ShowOperationErrors(failures, "Some items could not be cleaned");
            if (failures.Length == 0) MainTabs.SelectedIndex = 2;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Cleanup error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private LeftoverItem[] GetSelectedCleanupItems()
    {
        var selected = Leftovers.Where(item => item.IsSelected && item.CanSelect).ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select at least one leftover item.", "Nothing selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return [];
        }
        if (LeftoverBatch.HasOverlappingTargets(selected))
        {
            MessageBox.Show(this, "Some selected paths contain other selected items. Choose the parent or its children before continuing.",
                "Overlapping leftovers", MessageBoxButton.OK, MessageBoxImage.Warning);
            return [];
        }
        return selected;
    }

    private async void DeleteLeftovers_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var selected = GetSelectedCleanupItems();
        if (selected.Length == 0) return;
        var forceTarget = _forceTarget;
        var review = new DirectRemovalWindow(selected, forceTarget) { Owner = this };
        if (review.ShowDialog() != true) return;
        SetBusy(true, $"Deleting {selected.Length:N0} selected item(s)…");
        try
        {
            var results = await DirectRemovalService.DeleteAsync(selected, forceTarget);
            RemoveCompletedRows(results);
            var failures = results.Where(result => !result.Succeeded).Select(result => $"{result.Item.Location}: {result.Message}").ToList();
            LeftoverSummaryText.Text = $"Deleted or already missing: {results.Count - failures.Count:N0} · Failed: {failures.Count:N0}";
            StatusText.Text = LeftoverSummaryText.Text;
            foreach (var result in results)
                await AuditLog.WriteAsync($"{(forceTarget is null ? "Direct deletion" : "Force uninstall")} '{result.Item.AppName}', '{result.Item.Location}': {result.Message}");
            if (results.Any(result => result.Succeeded && result.Item.IsUninstallRegistration))
            {
                // Remaining unchecked candidates may be reviewed independently of the removed app entry.
                _forceTarget = null;
                ReviewHintText.Text = "Review any remaining paths before cleanup.";
                try { await RefreshInventoryAsync(); }
                catch (Exception ex)
                {
                    failures.Add($"Inventory refresh: {ex.Message}");
                    await AuditLog.WriteAsync($"Inventory refresh failed: {ex.Message}");
                }
            }
            ShowOperationErrors(failures, "Some steps could not be completed");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not complete permanent deletion.";
            MessageBox.Show(this, ex.Message, "Permanent deletion", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private void RemoveCompletedRows(IReadOnlyList<CleanupResult> results)
    {
        var succeeded = results.Where(result => result.Succeeded).Select(result => result.Item).ToArray();
        foreach (var item in Leftovers.Where(item => LeftoverBatch.IsCoveredBy(item, succeeded)).ToArray())
            Leftovers.Remove(item);
    }

    private async Task LoadHistoryAsync()
    {
        var records = await _cleanupService.LoadHistoryAsync();
        History.Clear();
        foreach (var record in records.OrderByDescending(r => r.RemovedAt)) History.Add(record);
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e) => await LoadHistoryAsync();

    private void HistoryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateHistoryActions();

    private void UpdateHistoryActions()
    {
        if (RestoreButton is null || DeleteBackupsButton is null) return;
        var selected = HistoryGrid.SelectedItems;
        RestoreButton.IsEnabled = !_busy && selected.Count == 1 && selected[0] is CleanupRecord { CanRestore: true };
        DeleteBackupsButton.IsEnabled = !_busy && selected.Count > 0 && selected.Cast<CleanupRecord>().All(r => r.CanDeleteBackup);
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || HistoryGrid.SelectedItems.Count != 1 || HistoryGrid.SelectedItem is not CleanupRecord { CanRestore: true } record) return;
        var answer = MessageBox.Show(this, $"Restore this item to its original location?\n\n{record.OriginalLocation}",
            "Confirm restore", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        SetBusy(true, "Restoring quarantined item…");
        try
        {
            var result = await _cleanupService.RestoreAsync(record);
            MessageBox.Show(this, result.Message, "Restore", MessageBoxButton.OK,
                result.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Error);
            await LoadHistoryAsync();
            await AuditLog.WriteAsync($"Restore '{record.OriginalLocation}': success={result.Succeeded}");
        }
        finally { SetBusy(false); }
    }

    private async void DeleteBackups_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var selected = HistoryGrid.SelectedItems.Cast<CleanupRecord>().ToArray();
        if (selected.Length == 0 || selected.Any(record => !record.CanDeleteBackup)) return;

        SetBusy(true, "Preparing selected backups for review…");
        try
        {
            var previews = await _cleanupService.PreviewBackupDeletionAsync(selected.Select(record => record.Id));
            var review = new DeleteBackupsWindow(previews) { Owner = this };
            if (review.ShowDialog() != true)
            {
                StatusText.Text = "Permanent deletion cancelled.";
                return;
            }

            StatusText.Text = "Permanently deleting selected backups…";
            var results = await _cleanupService.DeleteBackupsAsync(previews);
            var failures = results.Where(result => !result.Succeeded).ToArray();
            await LoadHistoryAsync();
            StatusText.Text = $"Permanent deletion completed for {results.Count - failures.Length:N0} backup(s). Failed: {failures.Length:N0}.";
            foreach (var result in results)
                await AuditLog.WriteAsync($"Permanent deletion '{result.Record.BackupLocation}': {result.Message}");

            if (failures.Length > 0)
            {
                var details = string.Join("\n\n", failures.Take(5)
                    .Select(result => $"{result.Record.OriginalLocation}\n{result.Message}"));
                if (failures.Length > 5) details += $"\n\nSee the activity log for all {failures.Length:N0} failures.";
                MessageBox.Show(this, details, "Some backups could not be deleted", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not complete permanent deletion.";
            MessageBox.Show(this, ex.Message, "Permanent deletion", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(message)) StatusText.Text = message;
        SearchBox.IsEnabled = !busy;
        ShowSystemCheckBox.IsEnabled = !busy;
        AppsGrid.IsEnabled = !busy;
        AutoScanCheckBox.IsEnabled = !busy;
        UpdateAppActions();
        var canClean = !busy && Leftovers.Any(item => item.CanSelect);
        CleanupButton.Visibility = _forceTarget is null ? Visibility.Visible : Visibility.Collapsed;
        CleanupButton.IsEnabled = canClean && _forceTarget is null;
        DeleteLeftoversButton.IsEnabled = canClean;
        DeleteLeftoversButton.Content = _forceTarget is null ? "Delete permanently…" : "Review force removal…";
        LeftoversGrid.IsEnabled = !busy;
        SelectHighButton.IsEnabled = canClean && _forceTarget is null;
        RefreshHistoryButton.IsEnabled = !busy;
        UpdateHistoryActions();
    }
}
