<#
.SYNOPSIS
    Packs the uiamcp CLI from this checkout and installs it as a global .NET tool,
    without publishing anything.

.DESCRIPTION
    By default the package is precompiled (ReadyToRun) for this machine's
    architecture, which shortens every process start because less code has to be
    JIT-compiled. The package still runs on other architectures; it then falls back
    to the JIT. Use -NoReadyToRun for the plain, portable package.

    Also builds a machine-specific NativeAOT client called uiamcp-fast. It forwards
    eligible calls to the background service without starting the .NET runtime.

    A running background service (`uiamcp service`) keeps the installed files open,
    so the script stops it first.

.EXAMPLE
    .\scripts\install-local.ps1 -Version 1.0.1-local.9
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version,

    [switch] $NoReadyToRun
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src\UIAutomationMcp.CLI\UIAutomationMcp.CLI.csproj'
$nativeProjectDirectory = Join-Path $repoRoot 'src\UIAutomationMcp.CLI.Native'
$nativeProject = Join-Path $nativeProjectDirectory 'UIAutomationMcp.CLI.Native.csproj'
$solution = Join-Path $repoRoot 'UIAutomationMcp.sln'
$packDirectory = Join-Path ([IO.Path]::GetTempPath()) 'uiamcp-local-pack'
$nativePublishDirectory = Join-Path ([IO.Path]::GetTempPath()) 'uiamcp-fast-publish'

if (Get-Command uiamcp -ErrorAction SilentlyContinue) {
    # Versions without the background service reject the command; there is nothing to stop then.
    $null = & uiamcp service stop --compact 2>&1
}

if (Test-Path $packDirectory) {
    Remove-Item $packDirectory -Recurse -Force
}

$packArguments = @('pack', $project, '-c', 'Release', '-o', $packDirectory, "-p:Version=$Version", '-nologo')
if (-not $NoReadyToRun) {
    $runtime = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
    $packArguments += @("-p:RuntimeIdentifier=$runtime", '-p:PublishReadyToRun=true', '-p:SelfContained=false')
}

try {
    & dotnet @packArguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed with exit code $LASTEXITCODE."
    }
}
finally {
    if (-not $NoReadyToRun) {
        # The runtime-specific pack restored the projects for one runtime; restore them for regular builds again.
        & dotnet restore $solution -nologo -v q
    }
}

$nativeRuntime = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
Push-Location $nativeProjectDirectory
try {
    & dotnet publish $nativeProject -c Release -r $nativeRuntime -o $nativePublishDirectory -v q
    if ($LASTEXITCODE -ne 0) {
        throw "Native AOT publish failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

$installed = & dotnet tool list --global | Select-String -Pattern '^uiautomationmcp\.cli\s' -Quiet
$verb = if ($installed) { 'update' } else { 'install' }
& dotnet tool $verb --global UIAutomationMcp.CLI --add-source $packDirectory --version $Version
if ($LASTEXITCODE -ne 0) {
    throw "dotnet tool $verb failed with exit code $LASTEXITCODE."
}

$managedCliPath = (Get-Command uiamcp -ErrorAction Stop).Source
$toolsDirectory = Split-Path -Parent $managedCliPath
$managedBaseDirectory = Join-Path $toolsDirectory ".store\uiautomationmcp.cli\$Version\uiautomationmcp.cli\$Version\tools\net9.0\any"
if (-not (Test-Path (Join-Path $managedBaseDirectory 'uiamcp.dll'))) {
    throw "Could not locate the installed CLI files at '$managedBaseDirectory'."
}

Copy-Item (Join-Path $nativePublishDirectory 'uiamcp-fast.exe') (Join-Path $toolsDirectory 'uiamcp-fast.exe') -Force
$configurationDirectory = Join-Path $env:LOCALAPPDATA 'uiamcp'
New-Item -ItemType Directory -Path $configurationDirectory -Force | Out-Null
Set-Content -Path (Join-Path $configurationDirectory 'native-client.txt') -Encoding utf8 -Value $managedCliPath, $managedBaseDirectory

Remove-Item $packDirectory -Recurse -Force
Remove-Item $nativePublishDirectory -Recurse -Force
Write-Host "Installed UIAutomationMcp.CLI $Version and the uiamcp-fast native client from this checkout."
