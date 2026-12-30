#Requires -Version 7.2
[CmdletBinding()]
param(
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?\z')][string]$Version,
    [Parameter(Mandatory)][string]$Out,
    [string[]]$Properties = @()
)

$ErrorActionPreference = 'Stop'
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
# Setup would pick up files left by an earlier build.
if ([IO.Directory]::Exists($Out) -and (Get-ChildItem -LiteralPath $Out -Force | Select-Object -First 1)) {
    throw "The output folder must be empty: $Out"
}

$work = Join-Path $Out ".publish-$([Guid]::NewGuid().ToString('N'))"
$build = @('-c', 'Release', '-r', 'win-x64', '--self-contained', '-p:DebugType=None', '-p:DebugSymbols=false',
    '--artifacts-path', $work)
if ($Version) { $build += "-p:Version=$Version" }

Push-Location $PSScriptRoot
try {
    dotnet publish src/NtfyBar.App/NtfyBar.App.csproj @build @Properties -p:PublishSingleFile=false -o $Out
    if ($LASTEXITCODE -ne 0) { throw 'App publish failed.' }
    dotnet publish src/NtfyBar.Cli/NtfyBar.Cli.csproj @build @Properties -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o (Join-Path $Out 'bin')
    if ($LASTEXITCODE -ne 0) { throw 'Command publish failed.' }
} finally {
    Pop-Location
    if ([IO.Directory]::Exists($work)) { [IO.Directory]::Delete($work, $true) }
}

Get-ChildItem -LiteralPath $Out -Filter '*.pdb' -File -Recurse | Remove-Item -Force
