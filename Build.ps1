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

$app = Join-Path $stage 'app'
$msi = Join-Path $stage 'msi'
$setup = Join-Path $stage 'setup'
Invoke-DotNet @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', "-p:RuntimeFrameworkVersion=$runtimeVersion", '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $app)

$properties = @("-p:ReleaseVersion=$version", "-p:DesktopRuntimeVersion=$runtimeVersion")
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\WindowsAppsUninstaller.Installer.wixproj'),
    '-c', 'Release', '-o', $msi, "-p:AppPayloadDirectory=$app") + $properties)
$msiPath = Join-Path $msi "WindowsAppsUninstaller-$version-x64.msi"
Invoke-DotNet (@('build', (Join-Path $PSScriptRoot 'Packaging\Online\WindowsAppsUninstaller.Bundle.wixproj'),
    '-c', 'Release', '-o', $setup, "-p:AppInstaller=$msiPath",
    "-p:RuntimePayloadSize=$runtimeSize", "-p:RuntimePayloadHash=$runtimeHash") + $properties)

Copy-Item -LiteralPath (Join-Path $app 'WindowsAppsUninstaller.exe'), $msiPath,
    (Join-Path $setup "WindowsAppsUninstaller-Setup-$version-x64.exe"),
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.ico'),
    (Join-Path $PSScriptRoot 'Assets\WindowsAppsUninstaller.png') -Destination $output -Force
Get-ChildItem -LiteralPath $output -File | Select-Object Name, Length
