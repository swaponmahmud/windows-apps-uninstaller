$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Get-RemovalPlan {
    $filter = @{ PackageTypeFilter = @('Main', 'Bundle'); Name = $request.Name }
    if ($request.AllUsers) { $filter.AllUsers = $true }
    $packages = @(Get-AppxPackage @filter | Where-Object PackageFamilyName -eq $request.Family)
    if ($packages | Where-Object { $_.NonRemovable -or $_.IsFramework -or $_.IsResourcePackage }) {
        throw 'Windows marks this package as protected or shared.'
    }
    $registrations = @(foreach ($package in $packages) {
        $users = if ($request.AllUsers) {
            foreach ($info in $package.PackageUserInformation) {
                if ($info.InstallState -ne 'Installed') { continue }
                $sid = Get-PackageUserSid $info.UserSecurityId
                if (-not $sid) {
                    throw 'Windows returned an invalid SID for an installed package registration.'
                }
                $sid
            }
        } else {
            [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        }
        foreach ($sid in $users) {
            [pscustomobject]@{ Package = $package.PackageFullName; UserSid = $sid; IsBundle = [bool]$package.IsBundle }
        }
    })
    $targets = @(foreach ($group in ($registrations | Group-Object UserSid)) {
        $bundles = @($group.Group | Where-Object IsBundle)
        if ($bundles.Count -gt 0) { $bundles } else { $group.Group }
    })

    $provisioned = @()
    if ($request.AllUsers) {
        $publisherId = $request.Family.Split('_')[-1]
        $provisioned = @(Get-AppxProvisionedPackage -Online | Where-Object {
            $_.DisplayName -eq $request.Name -and
            $_.PackageName.EndsWith("_$publisherId", [StringComparison]::OrdinalIgnoreCase)
        } | Select-Object -ExpandProperty PackageName -Unique)
    }
    [pscustomobject]@{ Registrations = $targets; Provisioned = $provisioned }
}

function Assert-ReviewedPlan($plan) {
    $reviewed = @($request.Expected.Registrations | ForEach-Object { "$($_.UserSid)|$($_.Package)" })
    foreach ($target in $plan.Registrations) {
        if ("$($target.UserSid)|$($target.Package)" -notin $reviewed) {
            throw 'Package registrations changed after review. Open Force uninstall again.'
        }
    }
    foreach ($package in $plan.Provisioned) {
        if ($package -notin $request.Expected.Provisioned) {
            throw 'Windows provisioning changed after review. Open Force uninstall again.'
        }
    }
}

function Get-DeploymentMessage($failure) {
    $message = $failure.Exception.Message.Trim()
    $code = '0x{0:X8}' -f $failure.Exception.HResult
    if ($message -notmatch '0x[0-9a-f]{8}' -and $code -notmatch '^0x8013150[01]$') {
        $message += " ($code)"
    }
    $message
}

try {
    $plan = Get-RemovalPlan
    if ($request.Mode -eq 'Preview') {
        $plan | ConvertTo-Json -Depth 5 -Compress
        exit 0
    }
    if ($plan.Registrations.Count -eq 0 -and $plan.Provisioned.Count -eq 0) {
        Write-Output 'AlreadyAbsent'
        exit 0
    }

    $errorsFound = [System.Collections.Generic.List[string]]::new()
    if ($request.Mode -eq 'Force') {
        Assert-ReviewedPlan $plan
        foreach ($target in $plan.Registrations) {
            try { Remove-AppxPackage -Package $target.Package -User $target.UserSid -ErrorAction Stop }
            catch { $errorsFound.Add((Get-DeploymentMessage $_)) }
        }
    } else {
        foreach ($package in ($plan.Registrations | Sort-Object IsBundle -Descending | Select-Object -ExpandProperty Package -Unique)) {
            try {
                if ($request.AllUsers) { Remove-AppxPackage -Package $package -AllUsers -ErrorAction Stop }
                else { Remove-AppxPackage -Package $package -ErrorAction Stop }
            }
            catch { $errorsFound.Add((Get-DeploymentMessage $_)) }
        }
    }
    foreach ($package in $plan.Provisioned) {
        try { Remove-AppxProvisionedPackage -Online -PackageName $package -ErrorAction Stop | Out-Null }
        catch { $errorsFound.Add((Get-DeploymentMessage $_)) }
    }

    $remaining = Get-RemovalPlan
    if ($remaining.Registrations.Count -gt 0 -or $remaining.Provisioned.Count -gt 0) {
        $details = @($errorsFound | Select-Object -Unique -First 3) -join ([Environment]::NewLine * 2)
        $summary = "Windows still reports $($remaining.Registrations.Count) registration(s) and $($remaining.Provisioned.Count) provisioned package(s) in this scope."
        [Console]::Error.WriteLine(("$details" + [Environment]::NewLine * 2 + $summary).Trim())
        exit 1
    }
    exit 0
}
catch {
    [Console]::Error.WriteLine((Get-DeploymentMessage $_))
    exit 1
}
