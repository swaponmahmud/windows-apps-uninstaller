using Microsoft.Win32;
using System.Globalization;
using System.Text.Json;
using WindowsAppsUninstaller.Models;

namespace WindowsAppsUninstaller.Services;

public sealed class AppInventoryService
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly string[] InstallDateFormats = ["yyyyMMdd", "yyyy-MM-dd"];

    public async Task<IReadOnlyList<InstalledApp>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var desktopTask = Task.Run(LoadDesktopApps, cancellationToken);
        var storeTask = LoadStoreAppsAsync(cancellationToken);
        await Task.WhenAll(desktopTask, storeTask);

        var apps = desktopTask.Result
            .Concat(storeTask.Result)
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.Kind)
            .ToArray();

        return await Task.Run(() =>
        {
            foreach (var app in apps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                app.Icon = AppIconLoader.Load(app);
            }
            return apps;
        }, cancellationToken);
    }

    private static IReadOnlyList<InstalledApp> LoadDesktopApps()
    {
        var results = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        var locations = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.CurrentUser, RegistryView.Registry32)
        };

        foreach (var (hive, view) in locations)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(UninstallPath);
                if (uninstall is null) continue;

                foreach (var subKeyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var key = uninstall.OpenSubKey(subKeyName);
                        if (key is null) continue;
                        var name = ReadString(key, "DisplayName");
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var uninstallCommand = ReadString(key, "UninstallString");
                        var quietCommand = ReadString(key, "QuietUninstallString");
                        var systemComponent = ReadInt(key, "SystemComponent") == 1;
                        var noRemove = ReadInt(key, "NoRemove") == 1;
                        var sizeKb = ReadLong(key, "EstimatedSize");
                        var hiveLabel = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        var viewLabel = view == RegistryView.Registry64 ? "64-bit" : "32-bit";
                        var identity = $"{hiveLabel}|{viewLabel}|{subKeyName}";
                        var dedupe = $"{name}|{ReadString(key, "DisplayVersion")}|{uninstallCommand}|{subKeyName}";

                        results.TryAdd(dedupe, new InstalledApp
                        {
                            Id = identity,
                            DisplayName = name.Trim(),
                            Version = ReadString(key, "DisplayVersion"),
                            InstalledDate = ParseInstalledDate(ReadString(key, "InstallDate")),
                            Publisher = ReadString(key, "Publisher"),
                            InstallLocation = ExpandPath(ReadString(key, "InstallLocation")),
                            DisplayIcon = ReadString(key, "DisplayIcon"),
                            UninstallCommand = uninstallCommand,
                            QuietUninstallCommand = quietCommand,
                            RegistryKeyPath = $@"{UninstallPath}\{subKeyName}",
                            RegistryHive = hiveLabel,
                            RegistryView = viewLabel,
                            Kind = AppKind.Desktop,
                            IsProtected = noRemove || (string.IsNullOrWhiteSpace(uninstallCommand) && string.IsNullOrWhiteSpace(quietCommand)),
                            NoRemove = noRemove,
                            IsSystemComponent = systemComponent,
                            EstimatedSizeBytes = sizeKb > 0 && sizeKb <= long.MaxValue / 1024 ? sizeKb * 1024 : 0
                        });
                    }
                    catch
                    {
                        // A damaged or access-restricted uninstall entry should not block the rest of the inventory.
                    }
                }
            }
            catch
            {
                // Continue with registry locations available to the current user.
            }
        }

        return results.Values.ToArray();
    }

    internal const string StoreInventoryScript = AppxRemovalService.UserSidScript + "\n" + """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $types = @('Main', 'Bundle', 'Framework')
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $current = @()
        $all = @()
        try { $current = @(Get-AppxPackage -PackageTypeFilter $types) } catch { }
        try { $all = @(Get-AppxPackage -PackageTypeFilter $types -AllUsers) } catch { }

        $installedDates = @{}
        function Add-PackageInstallDates($packages, $dates) {
            foreach ($package in $packages) {
                try {
                    $date = $package.InstalledDate
                    if ($date -is [DateTimeOffset] -and $date.Year -ge 1980) {
                        $dates[$package.Id.FullName] = $date.ToLocalTime().ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
                    }
                } catch { }
            }
        }
        if ($current.Count -gt 0 -or $all.Count -gt 0) {
            try {
                $manager = [Windows.Management.Deployment.PackageManager,Windows.Management.Deployment,ContentType=WindowsRuntime]::new()
                if ($all.Count -gt 0) {
                    try { Add-PackageInstallDates ($manager.FindPackages()) $installedDates } catch { }
                }
                Add-PackageInstallDates ($manager.FindPackagesForUser('')) $installedDates
            } catch { }
        }

        $provisioned = @{}
        if ($all.Count -gt 0) {
            try {
                foreach ($package in Get-AppxProvisionedPackage -Online) {
                    $publisherId = $package.PackageName.Split('_')[-1]
                    $provisioned["$($package.DisplayName)_$publisherId"] = $true
                }
            }
            catch { }
        }
        $currentByFamily = @{}
        foreach ($group in ($current | Group-Object PackageFamilyName)) { $currentByFamily[$group.Name] = $group.Group }
        $rows = @(foreach ($group in (($current + $all) | Group-Object PackageFamilyName)) {
            $family = $group.Name
            if ([string]::IsNullOrWhiteSpace($family)) { continue }
            $installedHere = $currentByFamily.ContainsKey($family)
            $installedElsewhere = $false
            foreach ($account in ($group.Group | ForEach-Object { $_.PackageUserInformation })) {
                if ($account.InstallState -ne 'Installed') { continue }
                $accountSid = Get-PackageUserSid $account.UserSecurityId
                if ($accountSid -eq $sid) { $installedHere = $true }
                elseif ($accountSid) { $installedElsewhere = $true }
            }
            $isProvisioned = $provisioned.ContainsKey($family)
            if (-not ($installedHere -or $installedElsewhere -or $isProvisioned)) { continue }
            $candidates = if ($currentByFamily.ContainsKey($family)) { $currentByFamily[$family] } else { $group.Group }
            $app = $candidates | Sort-Object IsBundle | Select-Object -First 1
            [pscustomobject]@{
                Name = $app.Name
                PackageFullName = $app.PackageFullName
                PackageFamilyName = $app.PackageFamilyName
                InstallLocation = $app.InstallLocation
                Publisher = $app.Publisher
                Version = $app.Version
                InstalledDate = if ($installedHere -or $installedElsewhere) { $installedDates[$app.PackageFullName] } else { $null }
                IsFramework = [bool]($group.Group | Where-Object IsFramework | Select-Object -First 1)
                NonRemovable = [bool]($group.Group | Where-Object NonRemovable | Select-Object -First 1)
                InstalledForCurrentUser = $installedHere
                InstalledForOtherUsers = $installedElsewhere
                IsProvisioned = $isProvisioned
            }
        })
        ConvertTo-Json -InputObject $rows -Depth 3 -Compress
        """;

    private static async Task<IReadOnlyList<InstalledApp>> LoadStoreAppsAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunPowerShellAsync(StoreInventoryScript, cancellationToken: cancellationToken);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
            return Array.Empty<InstalledApp>();

        return ParseStoreInventory(result.StandardOutput);
    }

    internal static IReadOnlyList<InstalledApp> ParseStoreInventory(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.Trim());
            var elements = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToArray()
                : new[] { document.RootElement };

            return elements
                .Select(ParseStoreApp)
                .Where(a => a is not null)
                .Cast<InstalledApp>()
                .GroupBy(a => a.PackageFamilyName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();
        }
        catch
        {
            return Array.Empty<InstalledApp>();
        }
    }

    private static InstalledApp? ParseStoreApp(JsonElement item)
    {
        var fullName = GetJsonString(item, "PackageFullName");
        var name = GetJsonString(item, "Name");
        var family = GetJsonString(item, "PackageFamilyName");
        if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(family)) return null;

        var framework = GetJsonBool(item, "IsFramework");
        var nonRemovable = GetJsonBool(item, "NonRemovable");
        return new InstalledApp
        {
            Id = $"appx|{family}",
            DisplayName = name,
            PackageName = name,
            PackageFullName = fullName,
            PackageFamilyName = family,
            InstalledForCurrentUser = GetJsonBool(item, "InstalledForCurrentUser"),
            InstalledForOtherUsers = GetJsonBool(item, "InstalledForOtherUsers"),
            IsProvisioned = GetJsonBool(item, "IsProvisioned"),
            InstallLocation = GetJsonString(item, "InstallLocation"),
            Publisher = GetJsonString(item, "Publisher"),
            Version = GetJsonString(item, "Version"),
            InstalledDate = ParseInstalledDate(GetJsonString(item, "InstalledDate")),
            Kind = AppKind.Store,
            IsFramework = framework,
            IsSystemComponent = framework,
            IsProtected = nonRemovable || framework
        };
    }

    internal static DateOnly? ParseInstalledDate(string value) =>
        DateOnly.TryParseExact(value.Trim(), InstallDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date.Year >= 1980 ? date : null;

    private static string ReadString(RegistryKey key, string name) =>
        Convert.ToString(key.GetValue(name, string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? string.Empty;

    private static int ReadInt(RegistryKey key, string name)
    {
        var value = key.GetValue(name);
        return value is int number ? number : int.TryParse(Convert.ToString(value), out var parsed) ? parsed : 0;
    }

    private static long ReadLong(RegistryKey key, string name)
    {
        var value = key.GetValue(name);
        return value is int number ? number : value is long longNumber ? longNumber : long.TryParse(Convert.ToString(value), out var parsed) ? parsed : 0;
    }

    private static string ExpandPath(string value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));

    private static string GetJsonString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : string.Empty;

    private static bool GetJsonBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
