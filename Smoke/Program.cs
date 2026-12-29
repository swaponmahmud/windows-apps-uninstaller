using System.Text.Json;
using WindowsAppsUninstaller.Models;
using WindowsAppsUninstaller.Services;

if (args is ["--theme-preview", var output])
    return ThemePreview.Render(output);

var failures = new List<string>();

static void Check(bool condition, string message, List<string> failures)
{
    if (!condition) failures.Add(message);
}

var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
Check(!PathSafety.IsSafeCleanupTarget(windows, out _), "Windows directory must be blocked.", failures);

var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
Check(!PathSafety.IsSafeCleanupTarget(programFiles, out _), "Program Files root must be blocked.", failures);
Check(!PathSafety.IsSafeCleanupTarget(Path.Combine(programFiles, "WindowsApps", "Example.Package_1.0_x64"), out _),
    "The WindowsApps package store must be blocked.", failures);

var safeExample = Path.Combine(Path.GetTempPath(), "WindowsAppsUninstaller-Smoke", "ExampleApp");
Check(PathSafety.IsSafeCleanupTarget(safeExample, out _), "A sufficiently specific temporary app path should be accepted.", failures);

var inventory = await new AppInventoryService().LoadAsync();
Check(inventory.Count > 0, "Installed application inventory should not be empty.", failures);
Check(inventory.All(a => !string.IsNullOrWhiteSpace(a.DisplayName)), "Every inventory entry needs a display name.", failures);
Check(inventory.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == inventory.Count,
    "Inventory IDs should be unique.", failures);
Check(inventory.All(app => app.Icon?.IsFrozen == true), "Every app needs an icon that can cross to the UI thread.", failures);
Check(inventory.Any(app => app.Kind == AppKind.Desktop && app.Icon != AppIconLoader.FallbackIcon),
    "The inventory should extract at least one registered desktop icon.", failures);
Check(AppInventoryService.ParseInstalledDate("20261201") == new DateOnly(2026, 12, 1) &&
    AppInventoryService.ParseInstalledDate("2026-09-02") == new DateOnly(2026, 9, 2) &&
    AppInventoryService.ParseInstalledDate("1601-01-01") is null &&
    AppInventoryService.ParseInstalledDate("2026-02-30") is null,
    "Install dates should parse both Windows formats and ignore unset or invalid dates.", failures);
Check(inventory.Any(app => app.Kind == AppKind.Desktop && app.InstalledDate is not null),
    "Desktop install dates should load from the registry.", failures);
Check(inventory.Any(app => app.Kind == AppKind.Store && app.InstalledForCurrentUser && app.InstalledDate is not null),
    "The Store inventory should include install dates provided by Windows.", failures);

await CheckBatchUninstallAsync(failures);
await CheckHiddenComponentUninstallAsync(failures);
CheckLeftoverBatch(failures);
CheckBatchWindow(failures);
await CheckStoreInventoryScopeAsync(failures);
await CheckAppxRemovalAsync(inventory, failures);
await CheckDirectRemovalAsync(failures);
await CheckPermanentDeletionAsync(failures);

if (failures.Count > 0)
{
    Console.Error.WriteLine("Smoke checks failed:");
    foreach (var failure in failures) Console.Error.WriteLine($"- {failure}");
    return 1;
}

static async Task CheckAppxRemovalAsync(IReadOnlyList<InstalledApp> inventory, List<string> failures)
{
    var decoded = ProcessRunner.DecodePowerShellError("""
        #< CLIXML
        <Objs xmlns="http://schemas.microsoft.com/powershell/2004/04"><Obj S="progress" /><S S="Error">Remove failed 0x80070002._x000D__x000A_</S></Objs>
        """);
    Check(decoded == "Remove failed 0x80070002.", "PowerShell error decoding should preserve the failure and drop progress markup.", failures);

    var app = inventory.Where(item => item.Kind == AppKind.Store && item.CanForceUninstall && item.InstalledForCurrentUser)
        .OrderByDescending(item => item.PackageName == "Microsoft.MicrosoftStickyNotes").FirstOrDefault();
    if (app is not null)
    {
        var preview = await AppxRemovalService.PreviewAsync(app, allUsers: false);
        Check(preview.Provisioned.Length == 0 && preview.Registrations.Select(target => target.UserSid).Distinct().Count() == 1,
            "A real current-user preview must stay within one account and exclude provisioning.", failures);
    }

    var sample = new InstalledApp
    {
        Kind = AppKind.Store, DisplayName = "Test package", PackageName = "Vendor.Test", PackageFamilyName = "Vendor.Test_publisher"
    };
    const string fakeCommands = """
        $script:users = @('S-1-5-21-1001', 'S-1-5-21-1002')
        $script:provisioned = $true
        function Get-AppxPackage {
            [CmdletBinding()] param([string[]]$PackageTypeFilter, [string]$Name, [switch]$AllUsers)
            if (-not $AllUsers -or 'Bundle' -notin $PackageTypeFilter) { throw 'Unexpected query scope.' }
            foreach ($sid in $script:users) {
                $identity = if ($sid -eq 'S-1-5-21-1001') {
                    [pscustomobject]@{ Sid = $sid; Username = 'EXAMPLE\Fixture' }
                } else { $sid }
                $info = @([pscustomobject]@{ UserSecurityId = $identity; InstallState = 'Installed' })
                [pscustomobject]@{ PackageFamilyName = 'Vendor.Test_publisher'; PackageFullName = "Main-$sid"; IsBundle = $false; PackageUserInformation = $info }
                if ($sid -eq 'S-1-5-21-1001') {
                    [pscustomobject]@{ PackageFamilyName = 'Vendor.Test_publisher'; PackageFullName = 'Bundle'; IsBundle = $true; PackageUserInformation = $info }
                }
            }
        }
        function Get-AppxProvisionedPackage {
            [CmdletBinding()] param([switch]$Online)
            if ($script:provisioned) {
                [pscustomobject]@{ DisplayName = 'Vendor.Test'; PackageName = 'Provisioned_publisher' }
                [pscustomobject]@{ DisplayName = 'Vendor.Test'; PackageName = 'Other_differentpublisher' }
            }
        }
        function Remove-AppxPackage {
            [CmdletBinding()] param([string]$Package, [string]$User, [switch]$AllUsers)
            if ($AllUsers) { throw 'Simulated bulk failure 0x80070002.' }
            if (($User -eq 'S-1-5-21-1001' -and $Package -eq 'Bundle') -or
                ($User -eq 'S-1-5-21-1002' -and $Package -eq "Main-$User")) {
                $script:users = @($script:users | Where-Object { $_ -ne $User })
            } else { throw 'Incorrect package or user.' }
        }
        function Remove-AppxProvisionedPackage {
            [CmdletBinding()] param([switch]$Online, [string]$PackageName)
            if ($PackageName -ne 'Provisioned_publisher') { throw 'Unexpected provisioning identity.' }
            $script:provisioned = $false
        }
        """;
    var mockedPreview = await ProcessRunner.RunPowerShellAsync(fakeCommands + "\n" + AppxRemovalService.BuildScript(sample, true, "Preview"));
    if (!mockedPreview.Succeeded)
    {
        failures.Add($"Package plan generation failed: {mockedPreview.StandardError}");
        return;
    }
    var plan = JsonSerializer.Deserialize<AppxRemovalPlan>(mockedPreview.StandardOutput)!;
    Check(plan.Registrations.Select(target => target.Package).Order().SequenceEqual(new[] { "Bundle", "Main-S-1-5-21-1002" }) &&
        plan.Provisioned.SequenceEqual(new[] { "Provisioned_publisher" }),
        "A package plan should prefer the bundle per user and match the provisioning publisher exactly.", failures);
    var normal = await ProcessRunner.RunPowerShellAsync(fakeCommands + "\n" + AppxRemovalService.BuildScript(sample, true, "Normal"));
    Check(!normal.Succeeded && normal.StandardError.Contains("0x80070002") && !normal.StandardError.Contains("CLIXML"),
        $"Bulk package failures need a readable error rather than raw PowerShell markup. {normal.StandardError}", failures);
    var force = await ProcessRunner.RunPowerShellAsync(fakeCommands + "\n" + AppxRemovalService.BuildScript(sample, true, "Force", plan));
    Check(force.Succeeded, $"Force removal should use the reviewed per-user registrations and verify removal. {force.StandardError}", failures);
    var stale = await ProcessRunner.RunPowerShellAsync(fakeCommands + "\n" +
        AppxRemovalService.BuildScript(sample, true, "Force", plan with { Registrations = [] }));
    Check(!stale.Succeeded && stale.StandardError.Contains("changed after review"),
        "An unreviewed user registration should stop force removal.", failures);
    var missing = await AppxRemovalService.RemoveAsync(new InstalledApp
    {
        Kind = AppKind.Store, PackageName = $"Uninstaller.Test.{Guid.NewGuid():N}", PackageFamilyName = "Uninstaller.Test_nonexistent"
    }, allUsers: false, CancellationToken.None);
    Check(missing.Succeeded && missing.AlreadyAbsent, "An absent package should complete as a no-op in the selected scope.", failures);
}

static async Task CheckStoreInventoryScopeAsync(List<string> failures)
{
    const string commands = """
        function New-TestPackage($name, $variant, $isBundle, $state) {
            [pscustomobject]@{
                Name = $name
                PackageFullName = "$($name)_$variant"
                PackageFamilyName = "$($name)_vendor"
                IsBundle = $isBundle
                NonRemovable = $false
                IsFramework = $false
                PackageUserInformation = @([pscustomobject]@{
                    InstallState = $state
                    UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-9-9-9-9000'; Username = 'EXAMPLE\Fixture' }
                })
            }
        }
        function Get-AppxPackage {
            [CmdletBinding()] param([string[]]$PackageTypeFilter, [switch]$AllUsers)
            if ($AllUsers) {
                New-TestPackage 'Vendor.OtherUser' 'main' $false 'Installed'
                New-TestPackage 'Vendor.Provisioned' 'main' $false 'Staged'
                New-TestPackage 'Vendor.StagedOnly' 'main' $false 'Staged'
            } else {
                New-TestPackage 'Vendor.Current' 'bundle' $true 'Staged'
                New-TestPackage 'Vendor.Current' 'main' $false 'Staged'
            }
        }
        function Get-AppxProvisionedPackage {
            [CmdletBinding()] param([switch]$Online)
            [pscustomobject]@{ DisplayName = 'Vendor.Provisioned'; PackageName = 'Vendor.Provisioned_version_vendor' }
            [pscustomobject]@{ DisplayName = 'Vendor.StagedOnly'; PackageName = 'Vendor.StagedOnly_version_otherpublisher' }
        }
        """;
    var result = await ProcessRunner.RunPowerShellAsync(commands + "\n" + AppInventoryService.StoreInventoryScript);
    if (!result.Succeeded)
    {
        failures.Add(result.StandardError);
        return;
    }
    var apps = AppInventoryService.ParseStoreInventory(result.StandardOutput);
    var current = apps.SingleOrDefault(app => app.PackageName == "Vendor.Current");
    var other = apps.SingleOrDefault(app => app.PackageName == "Vendor.OtherUser");
    var provisioned = apps.SingleOrDefault(app => app.PackageName == "Vendor.Provisioned");
    Check(apps.Count == 3 && current?.PackageFullName == "Vendor.Current_main" && current.InstalledForCurrentUser,
        "The app inventory must merge bundle duplicates and omit staged-only packages.", failures);
    Check(other?.RequiresAllUsers == true && !other.CanUninstallInScope(false) && other.CanUninstallInScope(true)
        && provisioned?.IsProvisioned == true && provisioned.RequiresAllUsers,
        "Other-account and provisioning-only packages must require all-accounts scope.", failures);
}

var appIcons = inventory.Count(app => app.Icon != AppIconLoader.FallbackIcon);
var storeApps = inventory.Where(app => app.Kind == AppKind.Store).ToArray();
Console.WriteLine($"Smoke checks passed. Inventory entries: {inventory.Count:N0}, source icons: {appIcons:N0},"
    + $" Store icons: {storeApps.Count(app => app.Icon != AppIconLoader.FallbackIcon):N0}/{storeApps.Length:N0}.");
return 0;

static async Task CheckBatchUninstallAsync(List<string> failures)
{
    InstalledApp[] apps =
    [
        new() { Id = "cancel", DisplayName = "Cancelled app" },
        new() { Id = "protected", DisplayName = "Protected app", Kind = AppKind.Store, IsProtected = true },
        new() { Id = "store", DisplayName = "Store app", Kind = AppKind.Store },
        new() { Id = "restart", DisplayName = "MSI with restart" }
    ];
    var calls = new List<(string Id, bool AllUsers)>();
    var progress = new List<int>();
    var active = 0;
    var outcomes = await UninstallService.RunBatchAsync(apps, allUsers: true, (index, _) => progress.Add(index),
        async (app, allUsers) =>
        {
            Check(Interlocked.Increment(ref active) == 1, "Uninstallers should run sequentially.", failures);
            await Task.Yield();
            calls.Add((app.Id, allUsers));
            Interlocked.Decrement(ref active);
            if (app.Id == "cancel") throw new InvalidOperationException("Simulated cancellation");
            return new ProcessResult(app.Id == "restart" ? 3010 : 0, "", "");
        });
    Check(calls.SequenceEqual(new[] { ("cancel", false), ("store", true), ("restart", false) }),
        "The batch should skip protected entries and scope all-users removal to Store apps.", failures);
    Check(progress.SequenceEqual(new[] { 1, 2, 3, 4 }) && outcomes.Select(result => result.Succeeded)
        .SequenceEqual(new[] { false, false, true, true }) && outcomes[3].RequiresRestart,
        "The batch should continue after errors and record Windows Installer restart codes.", failures);
}

static async Task CheckHiddenComponentUninstallAsync(List<string> failures)
{
    const string registration = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ExampleComponent";
    var hidden = new InstalledApp
    {
        Id = "hidden", IsSystemComponent = true, RegistryKeyPath = registration, UninstallCommand = "ExampleSetup.exe /uninstall"
    };
    var noRemove = new InstalledApp
    {
        Id = "vendor-blocked", IsSystemComponent = true, NoRemove = true, RegistryKeyPath = registration,
        QuietUninstallCommand = "ExampleSetup.exe /uninstall /quiet"
    };
    var protectedPackage = new InstalledApp { Id = "protected", Kind = AppKind.Store, IsProtected = true };
    var targets = new List<string>();
    var outcomes = await UninstallService.RunBatchAsync([hidden, noRemove, protectedPackage], false, (_, _) => { },
        (app, _) =>
        {
            targets.Add(app.Id);
            return Task.FromResult(new ProcessResult(0, "", ""));
        });
    Check(targets.SequenceEqual(new[] { hidden.Id }) && outcomes[0].Succeeded && !outcomes[1].Succeeded && !outcomes[2].Succeeded,
        "A hidden desktop component should use its registered uninstaller while protected entries stay blocked.", failures);
    Check(hidden.ProtectionLabel == "Hidden component" && !hidden.CanForceUninstall && !hidden.CanScanLeftovers,
        "Hidden components should be labelled separately and excluded from manual cleanup.", failures);
}

static void CheckLeftoverBatch(List<string> failures)
{
    var firstApp = new InstalledApp { Id = "first", DisplayName = "First App" };
    var secondApp = new InstalledApp { Id = "second", DisplayName = "Second App" };
    var shared = Path.Combine(Path.GetTempPath(), "Shared Folder");
    var child = Path.Combine(shared, "Nested");
    const string registryPath = @"SOFTWARE\Example App";
    var combined = LeftoverBatch.Combine(
    [
        (firstApp, new LeftoverItem { Kind = LeftoverKind.Folder, Location = shared }),
        (secondApp, new LeftoverItem { Kind = LeftoverKind.Folder, Location = shared.ToLowerInvariant() }),
        (secondApp, new LeftoverItem { Kind = LeftoverKind.Folder, Location = child }),
        (firstApp, new LeftoverItem { Kind = LeftoverKind.RegistryKey, RegistryHive = "HKCU", RegistrySubKey = registryPath, RegistryView = "64-bit" }),
        (firstApp, new LeftoverItem { Kind = LeftoverKind.RegistryKey, RegistryHive = "HKCU", RegistrySubKey = registryPath, RegistryView = "32-bit" })
    ]);
    Check(combined.Count == 3, "Shared filesystem paths and shared HKCU views should each merge into one row.", failures);
    var parent = combined.Single(item => item.Location.Equals(shared, StringComparison.OrdinalIgnoreCase));
    var nested = combined.Single(item => item.Location == child);
    Check(parent.AppName == "First App, Second App" && !parent.IsSelected && nested.IsSelected,
        "Review should show both app names and leave a shared parent unchecked.", failures);
    Check(LeftoverBatch.HasOverlappingTargets([parent, nested]) && LeftoverBatch.IsCoveredBy(nested, [parent]),
        "A nested item should be covered by its parent and cannot be quarantined twice.", failures);
    Check(LeftoverBatch.OverlapsInstallLocation(parent, [child]) && !LeftoverBatch.OverlapsInstallLocation(parent, [shared + "2"]),
        "A parent of a remaining install folder needs review without matching unrelated folder names.", failures);
}

static void CheckBatchWindow(List<string> failures)
{
    var thread = new Thread(() =>
    {
        try
        {
            var application = new WindowsAppsUninstaller.App();
            application.InitializeComponent();
            var window = new WindowsAppsUninstaller.MainWindow();
            var appsGrid = (System.Windows.Controls.DataGrid)window.FindName("AppsGrid");
            var uninstall = (System.Windows.Controls.Button)window.FindName("UninstallButton");
            window.ApplyTemplate();
            appsGrid.ApplyTemplate();
            Check(Equals(appsGrid.Columns[^2].Header, "Status") && Equals(appsGrid.Columns[^1].Header, "Action"),
                "The per-row uninstall action should be placed immediately after Status.", failures);
            Check(appsGrid.Columns.Any(column => Equals(column.Header, "Installed / updated") && column.SortMemberPath == "InstalledDate"),
                "The installed date column should sort by actual dates.", failures);
            var first = new InstalledApp { Id = "first", DisplayName = "Example desktop app", RegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Example" };
            var second = new InstalledApp { Id = "second", DisplayName = "Example Store app", Kind = AppKind.Store };
            window.Apps.Add(first);
            window.Apps.Add(second);
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            appsGrid.SelectedItems.Add(first);
            appsGrid.SelectedItems.Add(second);
            Check(appsGrid.SelectedItems.Count == 2 && uninstall.IsEnabled && Equals(uninstall.Content, "Uninstall 2 apps"),
                $"The app grid should enable a two-app batch (rows={appsGrid.Items.Count}, selected={appsGrid.SelectedItems.Count}, enabled={uninstall.IsEnabled}, label={uninstall.Content}).",
                failures);
            var review = new WindowsAppsUninstaller.UninstallReviewWindow([first, second], allUsers: false, autoScan: true);
            var reviewGrid = (System.Windows.Controls.DataGrid)review.FindName("ReviewGrid");
            Check(reviewGrid.Items.Count == 2, "The confirmation dialog should list both selected apps.", failures);
            review.Close();
            var otherAccountReview = new WindowsAppsUninstaller.UninstallReviewWindow(
                [new InstalledApp { Kind = AppKind.Store, DisplayName = "Weather", InstalledForOtherUsers = true }], false, true);
            var confirm = (System.Windows.Controls.Button)otherAccountReview.FindName("ConfirmButton");
            var allAccounts = (System.Windows.Controls.CheckBox)otherAccountReview.FindName("AllAccountsOption");
            Check(!confirm.IsEnabled, "An app installed only for another account must require an explicit scope choice.", failures);
            allAccounts.IsChecked = true;
            Check(confirm.IsEnabled && otherAccountReview.AllUsers, "Review should allow removal once all-accounts scope is enabled.", failures);
            otherAccountReview.Close();
            var force = (System.Windows.Controls.Button)window.FindName("ForceUninstallButton");
            Check(!force.IsEnabled, "Force uninstall should require exactly one app.", failures);
            appsGrid.SelectedItems.Remove(second);
            Check(force.IsEnabled, "Force uninstall should be available for one eligible desktop app.", failures);
            var pickColumn = (System.Windows.Controls.DataGridTemplateColumn)appsGrid.Columns[0];
            Check(Equals(pickColumn.Header, "Pick") && Equals(appsGrid.Columns[1].Header, "Application"),
                "Batch checkboxes must be to the left of Application.", failures);
            System.Windows.Controls.CheckBox Mark(InstalledApp app)
            {
                var box = (System.Windows.Controls.CheckBox)pickColumn.CellTemplate.LoadContent();
                box.DataContext = app;
                box.SetCurrentValue(System.Windows.Controls.CheckBox.IsCheckedProperty, true);
                box.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, box));
                return box;
            }
            var firstMark = Mark(first);
            var secondMark = Mark(second);
            appsGrid.SelectedItem = second;
            Check(first.IsMarked && second.IsMarked && Equals(uninstall.Content, "Uninstall 2 apps") && !force.IsEnabled,
                "Marking two apps should form a two-app batch independently of the focused row.", failures);
            foreach (var box in new[] { firstMark, secondMark })
            {
                box.SetCurrentValue(System.Windows.Controls.CheckBox.IsCheckedProperty, false);
                box.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, box));
            }
            Check(!first.IsMarked && !second.IsMarked && !uninstall.IsEnabled,
                "Clearing the last checkbox should clear the batch.", failures);

            var about = new WindowsAppsUninstaller.AboutWindow();
            var publisher = (System.Windows.Controls.TextBlock)about.FindName("PublisherText");
            var signature = (System.Windows.Controls.TextBlock)about.FindName("SignatureText");
            var website = (System.Windows.Documents.Hyperlink)about.FindName("PublisherLink");
            Check(window.Title == "Cloudcore Uninstaller" && about.Title == "About Cloudcore Uninstaller" &&
                publisher.Visibility == System.Windows.Visibility.Visible && publisher.Text == "Publisher: CloudCoreSoft" &&
                signature.Text == "CloudCoreSoft" && website.NavigateUri.AbsoluteUri == "https://cloudcoresoft.com/" && about.Icon is not null,
                "The app should show its product name, exact publisher label, publisher link and icon.", failures);
            about.Close();
            var removal = new WindowsAppsUninstaller.DirectRemovalWindow(
                [new LeftoverItem { Kind = LeftoverKind.RegistryKey, IsUninstallRegistration = true }], first);
            Check(((System.Windows.Controls.DataGrid)removal.FindName("ReviewGrid")).Items.Count == 1,
                "The direct removal confirmation should list the exact selected targets.", failures);
            removal.Close();
            window.Close();
            application.Shutdown();
        }
        catch (Exception ex) { failures.Add($"The batch window did not initialize: {ex.Message}"); }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
}

static async Task CheckDirectRemovalAsync(List<string> failures)
{
    var name = $"WindowsAppsUninstaller-Smoke-{Guid.NewGuid():N}";
    var folder = Directory.CreateTempSubdirectory(name).FullName;
    try
    {
        var file = Path.Combine(folder, "selected.txt");
        var retained = Path.Combine(folder, "unselected.txt");
        await File.WriteAllTextAsync(file, "delete");
        await File.WriteAllTextAsync(retained, "keep");
        var selected = new LeftoverItem { Kind = LeftoverKind.File, Location = file, AppName = name };
        var windows = new LeftoverItem
        {
            Kind = LeftoverKind.Folder, Location = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        };
        var sharedRegistry = new LeftoverItem
        {
            Kind = LeftoverKind.RegistryKey, RegistryHive = "HKCU", RegistryView = "64-bit",
            RegistrySubKey = @"SOFTWARE\Microsoft\Windows"
        };
        Check(DirectRemovalService.GetBlockReason(windows).Length > 0 &&
            DirectRemovalService.GetBlockReason(sharedRegistry).Length > 0,
            "Direct removal must block Windows folders and shared Registry locations.", failures);
        using var verified = RegistryLinkSafety.OpenVerifiedPath("HKCU", "SOFTWARE", "64-bit");
        Check(verified is not null, "The Registry safety check should open an ordinary key for read-only validation.", failures);

        IReadOnlyList<CleanupResult> lockedResults;
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            lockedResults = await DirectRemovalService.DeleteAsync([selected]);
        Check(!lockedResults.Single().Succeeded && File.Exists(file),
            "Direct removal should report a locked file and leave it available to retry.", failures);
        var results = await DirectRemovalService.DeleteAsync([selected]);
        Check(results.Single().Succeeded && results.Single().Record is null && !File.Exists(file) && File.Exists(retained),
            $"Direct removal should delete only the selected file without a backup. {results.Single().Message}", failures);

        var missingUninstaller = new InstalledApp
        {
            DisplayName = "Example", IsProtected = true,
            RegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Example"
        };
        Check(missingUninstaller.CanForceUninstall && !missingUninstaller.CanUninstall &&
            !new InstalledApp { NoRemove = true, RegistryKeyPath = missingUninstaller.RegistryKeyPath }.CanForceUninstall,
            "An app without an uninstaller should be force-removable while NoRemove entries remain blocked.", failures);
    }
    finally { Directory.Delete(folder, recursive: true); }
}

static async Task CheckPermanentDeletionAsync(List<string> failures)
{
    var root = Directory.CreateTempSubdirectory("WindowsAppsUninstaller-Smoke-").FullName;
    try
    {
        var dataRoot = Path.Combine(root, "data");
        var service = new CleanupService(dataRoot);
        var originalFile = Path.Combine(root, "example.txt");
        var originalFolder = Path.Combine(root, "example-folder");
        Directory.CreateDirectory(originalFolder);
        await File.WriteAllTextAsync(originalFile, "file");
        await File.WriteAllTextAsync(Path.Combine(originalFolder, "nested.txt"), "nested");

        var quarantined = await service.QuarantineAsync(
        [
            new LeftoverItem { Kind = LeftoverKind.File, Location = originalFile, AppName = "Example app" },
            new LeftoverItem { Kind = LeftoverKind.Folder, Location = originalFolder, AppName = "Another app" }
        ]);
        var fileRecord = quarantined[0].Record ?? throw new InvalidOperationException(quarantined[0].Message);
        var folderRecord = quarantined[1].Record ?? throw new InvalidOperationException(quarantined[1].Message);
        Check(fileRecord.AppName == "Example app" && folderRecord.AppName == "Another app",
            "One cleanup pass should preserve each app name in quarantine history.", failures);

        // Use an inert registry backup. The smoke check never writes to the Windows registry.
        var registryRecord = new CleanupRecord
        {
            AppName = "Example app", Kind = LeftoverKind.RegistryKey, Restored = true,
            OriginalLocation = @"HKCU\Software\ExampleApp"
        };
        var registryDirectory = Path.Combine(dataRoot, "Quarantine", registryRecord.Id);
        Directory.CreateDirectory(registryDirectory);
        registryRecord.BackupLocation = Path.Combine(registryDirectory, "registry-backup.reg");
        await File.WriteAllTextAsync(registryRecord.BackupLocation, "test backup");

        // Recreating the original proves permanent deletion acts only on the quarantine copies.
        await File.WriteAllTextAsync(originalFile, "recreated original");
        var foreignRecord = new CleanupRecord
        {
            Kind = LeftoverKind.File, OriginalLocation = originalFile, BackupLocation = originalFile
        };
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "cleanup-history.json"),
            JsonSerializer.Serialize(new[] { fileRecord, folderRecord, registryRecord, foreignRecord }));

        try
        {
            await service.PreviewBackupDeletionAsync([foreignRecord.Id]);
            failures.Add("The preview must reject a backup outside its own quarantine entry.");
        }
        catch (InvalidOperationException) { }
        Check(!(await service.DeleteBackupsAsync([new BackupDeletionPreview(foreignRecord, 18, true)])).Single().Succeeded,
            "Deletion itself must reject a backup outside its own quarantine entry.", failures);

        var reviewed = await service.PreviewBackupDeletionAsync([fileRecord.Id, folderRecord.Id, registryRecord.Id]);
        Check(reviewed.Select(item => item.SizeBytes).SequenceEqual(new long?[] { 4, 6, 11 }),
            "The preview should include the file, nested folder and restored registry backup sizes.", failures);
        Check(reviewed.All(item => item.Exists &&
            (File.Exists(item.Record.BackupLocation) || Directory.Exists(item.Record.BackupLocation))),
            "Preview must leave the backups in place.", failures);

        IReadOnlyList<BackupDeletionResult> results;
        using (File.Open(Path.Combine(folderRecord.BackupLocation, "nested.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            results = await service.DeleteBackupsAsync(reviewed);
        Check(results.Select(result => result.Succeeded).SequenceEqual(new[] { true, false, true }),
            "A locked file should fail its own deletion only.", failures);
        Check(File.Exists(originalFile) && !File.Exists(fileRecord.BackupLocation) && !File.Exists(registryRecord.BackupLocation),
            "Permanent deletion should remove only the selected quarantine copies.", failures);

        var reopened = new CleanupService(dataRoot);
        var history = await reopened.LoadHistoryAsync();
        var incomplete = history.Single(record => record.Id == folderRecord.Id);
        Check(incomplete.DeletionStarted && !incomplete.CanRestore && incomplete.CanDeleteBackup,
            "The failed deletion should be marked incomplete and remain retryable.", failures);
        Check(!(await reopened.RestoreAsync(fileRecord)).Succeeded,
            "A stale record must not be restorable after permanent deletion.", failures);
        var retry = await reopened.PreviewBackupDeletionAsync([folderRecord.Id]);
        Check((await reopened.DeleteBackupsAsync(retry)).Single().Succeeded && !Directory.Exists(folderRecord.BackupLocation),
            "Retrying an incomplete folder deletion should remove its backup.", failures);
        history = await reopened.LoadHistoryAsync();
        Check(history.Count(record => record.PermanentlyDeleted) == 3 && File.Exists(originalFile),
            "History should retain all three permanent deletions and leave the original in place.", failures);
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}
