[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$DotNet
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'WindowsAppsUninstaller.csproj'
[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = $projectXml.Project.PropertyGroup.Version
if (-not $version) { throw 'The application project must specify its release version.' }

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

function Assert-MsiExecutableName([string]$Path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    $query = "SELECT FileName FROM File WHERE File = 'UninstallerExe'"
    $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($query))
    try {
        $null = $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if (-not $record) { throw 'The MSI is missing its application executable.' }
        $encodedName = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
        $name = $encodedName.Split('|')[-1]
        if ($name -cne 'WindowsAppsUninstaller.exe') {
            throw "The MSI would install the wrong executable name: $name"
        }
        Write-Host "Verified MSI launch target filename: $name"
    }
    finally { $null = $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) }
}

$app = Join-Path $stage 'app'
$msi = Join-Path $stage 'msi'
$setup = Join-Path $stage 'setup'
$msiObjects = (Join-Path $stage 'msi-obj') + '/'
$setupObjects = (Join-Path $stage 'setup-obj') + '/'
Invoke-DotNet @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', "-p:RuntimeFrameworkVersion=$runtimeVersion", '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $app)

$properties = @("-p:ReleaseVersion=$version", "-p:DesktopRuntimeVersion=$runtimeVersion")
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\WindowsAppsUninstaller.Installer.wixproj'),
    '-c', 'Release', '-o', $msi, "-p:AppPayloadDirectory=$app", "-p:IntermediateOutputPath=$msiObjects") + $properties)
$msiPath = Get-BuiltFile $msi "WindowsAppsUninstaller-$version-x64.msi"
Assert-MsiExecutableName $msiPath
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\Online\WindowsAppsUninstaller.Bundle.wixproj'),
    '-c', 'Release', '-o', $setup, "-p:AppInstaller=$msiPath", "-p:IntermediateOutputPath=$setupObjects",
    "-p:RuntimePayloadSize=$runtimeSize", "-p:RuntimePayloadHash=$runtimeHash") + $properties)

$setupPath = Get-BuiltFile $setup "WindowsAppsUninstaller-Setup-$version-x64.exe"
Copy-Item -LiteralPath (Join-Path $app 'WindowsAppsUninstaller.exe'), $msiPath, $setupPath,
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.ico'),
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.png') -Destination $output -Force
Get-ChildItem -LiteralPath $output -File | Select-Object Name, Length
