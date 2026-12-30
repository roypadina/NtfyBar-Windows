#Requires -Version 7.2
$ErrorActionPreference = 'Stop'

function Assert-TestHome {
    if (-not $IsWindows) { throw 'REFUSED: this check runs only on Windows.' }
    if ($env:CI -ne 'true') { throw 'REFUSED: this check runs in CI.' }
    $failure = 'REFUSED: NTFYBAR_HOME must be a made-up folder of this check.'
    if (-not $env:NTFYBAR_HOME -or -not [IO.Path]::IsPathFullyQualified($env:NTFYBAR_HOME)) { throw $failure }
    $fixtureHome = Get-Item -LiteralPath $env:NTFYBAR_HOME -ErrorAction SilentlyContinue
    $root = Get-Item -LiteralPath ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) -ErrorAction SilentlyContinue
    if (-not $fixtureHome -or -not $root -or -not $fixtureHome.PSIsContainer -or $fixtureHome.Name -ne 'home' -or
        $fixtureHome.Parent.Name -notmatch '^ntfybar-agents-[0-9a-f]{32}$' -or $fixtureHome.Parent.Parent.FullName -ne $root.FullName -or
        $fixtureHome.FullName -ne $env:NTFYBAR_HOME) { throw $failure }
    foreach ($item in $fixtureHome, $fixtureHome.Parent, $root) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw $failure }
    }
    $fixtureHome.Parent.FullName
}

function Start-Native([string]$program, [string[]]$arguments, [switch]$keepInput, [string]$workingDirectory) {
    $work = Assert-TestHome
    if (-not [IO.Path]::IsPathFullyQualified($program)) { throw 'REFUSED: use a full program path.' }
    $info = [Diagnostics.ProcessStartInfo]::new($program)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $workingDirectory ? $workingDirectory : $work
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($argument in $arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    if (-not $keepInput) { $process.StandardInput.Close() }
    $process
}

function Invoke-Native([string]$program, [string[]]$arguments, [string]$workingDirectory, [int]$seconds = 60) {
    $process = Start-Native $program $arguments -workingDirectory $workingDirectory
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($seconds * 1000)) { $process.Kill($true); throw 'The process timed out.' }
        if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out, $err), 5000)) { throw 'The output streams stayed open.' }
        @{ Exit = $process.ExitCode; Out = $out.Result; Err = $err.Result }
    } finally { $process.Dispose() }
}

function Expect-Exit($result, [int]$code) {
    if ($result.Exit -ne $code) {
        $report = $result.Out + $result.Err
        throw "Expected exit $code, got $($result.Exit). $($report.Substring(0, [Math]::Min(2500, $report.Length)))"
    }
}

function Test-Shell([string]$label, [string]$program, [string[]]$arguments) {
    $result = Invoke-Native $program $arguments
    Expect-Exit $result 0
    $sections = $result.Out -split '(?m)^STDIN\r?$', 2
    if ($sections.Count -ne 2) { throw "$label did not produce both results." }
    if (($sections[0] | ConvertFrom-Json).'publish.title' -cne $fileText -or
        ($sections[1] | ConvertFrom-Json).'publish.title' -cne $stdinText) { throw "$label changed the fixture text." }
    Write-Host "ok: $label round-trips file and standard input and returns exit codes 0 through 3"
}

$scratch = Assert-TestHome
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$programFolder = Join-Path $scratch 'published program'
$env:NTFYBAR_CLI = Join-Path $programFolder 'bin/ntfybar.exe'
$env:NTFYBAR_CLOSED = Join-Path $scratch 'closed'
$env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $scratch 'bundles'
[void][IO.Directory]::CreateDirectory($env:NTFYBAR_CLOSED)
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
$gitFolder = Split-Path (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$bash = @('bash.exe', '../bin/bash.exe', '../../bin/bash.exe') | ForEach-Object { Join-Path $gitFolder $_ } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $bash) { throw 'Git Bash was not found next to Git.' }
$bash = [IO.Path]::GetFullPath($bash)
$cmd = Join-Path $env:SystemRoot 'System32/cmd.exe'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'

Expect-Exit (Invoke-Native $pwsh @('-NoProfile', '-File', (Join-Path $repo 'publish.ps1'), '-Out', $programFolder) -seconds 600) 0
$exe = Get-Item -LiteralPath $env:NTFYBAR_CLI
Write-Host "bin/ntfybar.exe: $($exe.Length) bytes"
foreach ($attempt in 'First', 'Second') {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $version = Invoke-Native $exe.FullName @('--version')
    $clock.Stop()
    Expect-Exit $version 0
    Write-Host "$attempt --version: $($clock.ElapsedMilliseconds) ms"
}

$hostFolder = Join-Path $scratch 'fixture'
Expect-Exit (Invoke-Native $dotnet @('build', (Join-Path $PSScriptRoot 'Host.csproj'), '-c', 'Release',
    '--artifacts-path', (Join-Path $scratch 'build'), '-o', $hostFolder) -seconds 180) 0

$fileText = 'Through a file: "double" and ''single'' & % $ שלום 中文'
$stdinText = 'Through standard input: "double" and ''single'' & % $ שלום 中文'
foreach ($fixture in @{ 'file.json' = $fileText; 'stdin.json' = $stdinText }.GetEnumerator()) {
    $payload = @{ format = 'ntfybar-settings'; version = 1; settings = @{ 'publish.title' = $fixture.Value }; topics = @() }
    [IO.File]::WriteAllText((Join-Path $scratch $fixture.Key), ($payload | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
}

$powerShell = @'
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
$cli = $env:NTFYBAR_CLI
$null = & $cli settings import file.json --yes
if ($LASTEXITCODE -ne 0) { exit 90 }
& $cli settings get publish.title --json
if ($LASTEXITCODE -ne 0) { exit 91 }
Write-Output STDIN
Get-Content -LiteralPath stdin.json -Encoding UTF8 -Raw | & $cli settings import - --yes | Out-Null
if ($LASTEXITCODE -ne 0) { exit 92 }
& $cli settings get publish.title --json
if ($LASTEXITCODE -ne 0) { exit 93 }
$ErrorActionPreference = 'Continue'
& $cli settings get missingSetting --json 2>$null
if ($LASTEXITCODE -ne 1) { exit 94 }
& $cli settings get --json 2>$null
if ($LASTEXITCODE -ne 2) { exit 95 }
$env:NTFYBAR_HOME = $env:NTFYBAR_CLOSED
& $cli messages count --json 2>$null
if ($LASTEXITCODE -ne 3) { exit 96 }
exit 0
'@
$batch = @'
@echo off
"%NTFYBAR_CLI%" settings import file.json --yes >nul
if not "%errorlevel%"=="0" exit /b 90
"%NTFYBAR_CLI%" settings get publish.title --json
if not "%errorlevel%"=="0" exit /b 91
echo STDIN
"%NTFYBAR_CLI%" settings import - --yes <stdin.json >nul
if not "%errorlevel%"=="0" exit /b 92
"%NTFYBAR_CLI%" settings get publish.title --json
if not "%errorlevel%"=="0" exit /b 93
"%NTFYBAR_CLI%" settings get missingSetting --json 2>nul
if not "%errorlevel%"=="1" exit /b 94
"%NTFYBAR_CLI%" settings get --json 2>nul
if not "%errorlevel%"=="2" exit /b 95
set "NTFYBAR_HOME=%NTFYBAR_CLOSED%"
"%NTFYBAR_CLI%" messages count --json 2>nul
if not "%errorlevel%"=="3" exit /b 96
exit /b 0
'@
$sh = @'
set -e
cli=$(cygpath -u "$NTFYBAR_CLI")
export MSYS2_ENV_CONV_EXCL=NTFYBAR_HOME
"$cli" settings import file.json --yes >/dev/null
"$cli" settings get publish.title --json
echo STDIN
"$cli" settings import - --yes <stdin.json >/dev/null
"$cli" settings get publish.title --json
status=0; "$cli" settings get missingSetting --json 2>/dev/null || status=$?
test "$status" = 1
status=0; "$cli" settings get --json 2>/dev/null || status=$?
test "$status" = 2
status=0; NTFYBAR_HOME="$NTFYBAR_CLOSED" "$cli" messages count --json 2>/dev/null || status=$?
test "$status" = 3
'@
[IO.File]::WriteAllText((Join-Path $scratch 'shell.ps1'), $powerShell)
[IO.File]::WriteAllText((Join-Path $scratch 'shell.cmd'), $batch.ReplaceLineEndings("`r`n"))
[IO.File]::WriteAllText((Join-Path $scratch 'shell.sh'), $sh.ReplaceLineEndings("`n"))

$hostProcess = $null
$markerDir = $null
try {
    # Only a GitHub-hosted VM gets a marker in the Windows known folder.
    if ($env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
        $candidate = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'NtfyBar'
        if (Test-Path -LiteralPath $candidate) { throw 'A normal NtfyBar home already exists. Refusing to touch it.' }
        [void][IO.Directory]::CreateDirectory($candidate)
        $markerDir = $candidate
    } else {
        $env:APPDATA = Join-Path $scratch 'normal appdata'
        $markerDir = Join-Path $env:APPDATA 'NtfyBar'
        [void][IO.Directory]::CreateDirectory($markerDir)
    }
    $marker = '{"servers":[],"topics":[],"publish":{"title":"NORMAL_HOME_MARKER"}}'
    $markedConfig = Join-Path $markerDir 'config.json'
    $markedRules = Join-Path $markerDir 'rules.json'
    [IO.File]::WriteAllText($markedConfig, $marker)
    [IO.File]::WriteAllText($markedRules, '{"marker":"NORMAL_RULES_MARKER"}')

    $hostProcess = Start-Native (Join-Path $hostFolder 'Host.exe') @() -keepInput
    $ready = $hostProcess.StandardOutput.ReadLineAsync()
    if (-not $ready.Wait(10000) -or $ready.Result -ne 'ready') { throw 'The test host did not start.' }

    Test-Shell 'Windows PowerShell 5.1' $windowsPowerShell @('-NoProfile', '-NonInteractive', '-File', 'shell.ps1')
    Test-Shell 'PowerShell 7' $pwsh @('-NoProfile', '-NonInteractive', '-File', 'shell.ps1')
    Test-Shell 'cmd' $cmd @('/d', '/s', '/c', 'shell.cmd')
    Test-Shell 'Git Bash' $bash @('--noprofile', '--norc', 'shell.sh')

    $failure = Invoke-Native $env:NTFYBAR_CLI @('settings', 'get', 'missingSetting', '--json')
    Expect-Exit $failure 1
    if ($failure.Out -or ($failure.Err | ConvertFrom-Json).error.code -ne 'unknown') { throw 'Expected JSON on stderr only.' }
    $export = Join-Path $scratch 'export.json'
    Expect-Exit (Invoke-Native $env:NTFYBAR_CLI @('settings', 'export', $export)) 0
    Expect-Exit (Invoke-Native $env:NTFYBAR_CLI @('settings', 'export', $export)) 1
    $data = [IO.File]::ReadAllBytes($export)
    if ($data[0] -ne [byte][char]'{' -or 13 -in $data -or $data[-1] -ne 10) { throw 'Expected UTF-8 without BOM and LF line endings.' }

    $hostProcess.StandardInput.Close()
    if (-not $hostProcess.WaitForExit(10000) -or $hostProcess.ExitCode -ne 0) { throw 'The test host did not shut down.' }
    $saved = Invoke-Native $env:NTFYBAR_CLI @('settings', 'get', 'publish.title', '--json')
    Expect-Exit $saved 0
    if (($saved.Out | ConvertFrom-Json).'publish.title' -cne $stdinText -or
        [IO.File]::ReadAllText($markedConfig) -cne $marker -or
        [IO.File]::ReadAllText($markedRules) -cne '{"marker":"NORMAL_RULES_MARKER"}' -or
        @(Get-ChildItem -LiteralPath $markerDir -Force).Count -ne 2) { throw 'The isolated home check failed.' }
    Write-Host 'ok: JSON errors, create-new export, and isolated saved reads'
} finally {
    if ($hostProcess) {
        if (-not $hostProcess.HasExited) { $hostProcess.Kill($true); $hostProcess.WaitForExit() }
        $hostProcess.Dispose()
    }
    if ($markerDir) { Remove-Item -LiteralPath $markerDir -Recurse -Force }
}
