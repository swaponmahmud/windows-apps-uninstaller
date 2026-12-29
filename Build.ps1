[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$DotNet
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'WindowsAppsUninstaller.csproj'
[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = $projectXml.Project.PropertyGroup.Version
$productName = $projectXml.Project.PropertyGroup.Product
$publisher = $projectXml.Project.PropertyGroup.Company
if (-not $version -or -not $productName -or $publisher -cne 'CloudCoreSoft') {
    throw 'The application project must specify its release version, product name and CloudCoreSoft publisher.'
}

if (-not $DotNet) {
    $localSdk = @(
        (Join-Path $PSScriptRoot '.sdk\dotnet.exe'),
        (Join-Path (Split-Path -Parent $PSScriptRoot) '.sdk\dotnet.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    $DotNet = if ($localSdk) { $localSdk } else { 'dotnet' }
}
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "artifacts\release-$version-x64" }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$stage = Join-Path $output ("build\" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null

# Immutable Microsoft .NET Desktop Runtime 10.0.15 x64 package and published SHA-512.
$runtimeVersion = '10.0.15'
$runtimeSize = 60066584
$runtimeHash = 'f838960962172f1a769c49fa600e6f60f56f8d08a28e3cb878890ffc2e3a7a2e1b65697588e23efa767b8b8e8523ec01f55e875120507dde16d9a0869102dab3'

function Invoke-DotNet([string[]]$Arguments) {
    & $DotNet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Get-BuiltFile([string]$Directory, [string]$Name) {
    # WiX may place localized outputs in a culture subdirectory.
    $files = @(Get-ChildItem -LiteralPath $Directory -Filter $Name -File -Recurse)
    if ($files.Count -ne 1) { throw "Expected exactly one $Name in $Directory." }
    return $files[0].FullName
}

function Read-MsiValue($Database, [string]$Query) {
    $view = $Database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $Database, @($Query))
    try {
        $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if (-not $record) { throw "Missing record in the MSI: $Query" }
        return $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    }
    finally { $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) }
}

function Assert-ExecutableBranding([string]$Path) {
    $metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($metadata.CompanyName -cne $publisher -or $metadata.ProductName -cne $productName) {
        throw "Unexpected product name or publisher in $Path."
    }
}

$app = Join-Path $stage 'app'
$msi = Join-Path $stage 'msi'
$setup = Join-Path $stage 'setup'
$msiObjects = (Join-Path $stage 'msi-obj') + '/'
$setupObjects = (Join-Path $stage 'setup-obj') + '/'
Invoke-DotNet @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', "-p:RuntimeFrameworkVersion=$runtimeVersion", '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $app)
$appPath = Join-Path $app 'WindowsAppsUninstaller.exe'
Assert-ExecutableBranding $appPath

$properties = @("-p:ReleaseVersion=$version", "-p:DesktopRuntimeVersion=$runtimeVersion",
    "-p:ProductName=$productName", "-p:ProductPublisher=$publisher")
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\WindowsAppsUninstaller.Installer.wixproj'),
    '-c', 'Release', '-o', $msi, "-p:AppPayloadDirectory=$app", "-p:IntermediateOutputPath=$msiObjects") + $properties)
$msiPath = Get-BuiltFile $msi "CloudcoreUninstaller-$version-x64.msi"
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msiPath, 0))
$fileName = (Read-MsiValue $database "SELECT FileName FROM File WHERE File = 'UninstallerExe'").Split('|')[-1]
$shortcut = (Read-MsiValue $database "SELECT Name FROM Shortcut WHERE Shortcut = 'StartMenuApp'").Split('|')[-1]
if ($fileName -cne 'WindowsAppsUninstaller.exe' -or $shortcut -cne $productName -or
    (Read-MsiValue $database "SELECT Value FROM Property WHERE Property = 'ProductName'") -cne $productName -or
    (Read-MsiValue $database "SELECT Value FROM Property WHERE Property = 'Manufacturer'") -cne $publisher) {
    throw 'The MSI executable name, Start menu shortcut, or publisher metadata does not match the app.'
}
Write-Host 'Verified MSI executable, shortcut, product and publisher.'
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\Online\WindowsAppsUninstaller.Bundle.wixproj'),
    '-c', 'Release', '-o', $setup, "-p:AppInstaller=$msiPath", "-p:IntermediateOutputPath=$setupObjects",
    "-p:RuntimePayloadSize=$runtimeSize", "-p:RuntimePayloadHash=$runtimeHash") + $properties)

$setupPath = Get-BuiltFile $setup "CloudcoreUninstaller-Setup-$version-x64.exe"
Assert-ExecutableBranding $setupPath
Copy-Item -LiteralPath $appPath -Destination (Join-Path $output 'CloudcoreUninstaller.exe') -Force
Copy-Item -LiteralPath $msiPath, $setupPath,
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.ico'),
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.png') -Destination $output -Force
Get-ChildItem -LiteralPath $output -File | Select-Object Name, Length
