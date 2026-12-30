#Requires -Version 7.2
# agents.ps1 must refuse before it starts anything: outside Windows, outside CI and without a made-up home for the app.
# Runs on every system and is safe anywhere: PATH holds only a stand-in that leaves a mark, and no real program.
$ErrorActionPreference = 'Stop'
$command = 'ntfybar'
$homes = @('NTFYBAR_HOME')
$starters = 'Start-Native', 'Invoke-Native'  # the functions of agents.ps1 that start programs

$check = Join-Path $PSScriptRoot 'agents.ps1'
$syntaxErrors = $null
[void][Management.Automation.Language.Parser]::ParseFile($check, [ref]$null, [ref]$syntaxErrors)
if ($syntaxErrors) { throw ($syntaxErrors -join "`n") }
$work = Join-Path ($env:RUNNER_TEMP ?? [IO.Path]::GetTempPath()) "refusal $([guid]::NewGuid().ToString('N'))"
$bin = Join-Path $work 'bin'
$mark = Join-Path $work 'started'
$standIn = Join-Path $bin ($IsWindows ? "$command.cmd" : $command)
$pwsh = Join-Path $PSHOME ($IsWindows ? 'pwsh.exe' : 'pwsh')

function Run([string]$script, [hashtable]$variables) {
    $start = [Diagnostics.ProcessStartInfo]::new($pwsh)
    foreach ($argument in '-NoProfile', '-NonInteractive', '-Command', $script) { $start.ArgumentList.Add($argument) }
    $start.WorkingDirectory = $work
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    foreach ($name in @('CI') + $homes) { [void]$start.Environment.Remove($name) }
    $start.Environment['PATH'] = $bin
    if ($IsWindows) {
        $start.Environment['TMP'] = $work
        $start.Environment['TEMP'] = $work
    }
    $start.Environment['NO_COLOR'] = '1'
    foreach ($name in $variables.Keys) { $start.Environment[$name] = $variables[$name] }
    $process = [Diagnostics.Process]::Start($start)
    $out = $process.StandardOutput.ReadToEndAsync()
    $err = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(60000)) { $process.Kill($true); throw 'Timed out.' }
    @{ Code = $process.ExitCode; Text = $out.Result + $err.Result }
}

function Expect-Refusal([string]$what, [string]$script, [hashtable]$variables, [string]$reason) {
    $checked = "try { $script } catch { [Console]::Error.WriteLine(`$_.Exception.Message); exit 1 }"
    $result = Run $checked $variables
    if (Test-Path -LiteralPath $mark) { throw "${what}: a program was started. $($result.Text)" }
    if ($result.Code -eq 0 -or $result.Text.Trim() -cne $reason) { throw "${what}: expected a refusal about '$reason', got exit $($result.Code): $($result.Text)" }
    Write-Host "ok: refuses $what"
}

try {
    [void][IO.Directory]::CreateDirectory($bin)
    if ($IsWindows) { [IO.File]::WriteAllText($standIn, "@echo off`r`necho x> `"$mark`"`r`n") }
    else {
        [IO.File]::WriteAllText($standIn, "#!/bin/sh`necho x > '$mark'`n")
        [IO.File]::SetUnixFileMode($standIn, [IO.UnixFileMode]'UserRead, UserWrite, UserExecute')
    }
    # The mark works: without it every line below would pass for nothing.
    $null = Run "& '$standIn'" @{}
    if (-not (Test-Path -LiteralPath $mark)) { throw 'The stand-in left no mark.' }
    Remove-Item -LiteralPath $mark

    $made = @{ CI = 'true' }
    $made[$homes[0]] = [IO.Path]::GetFullPath((Join-Path $work "ntfybar-agents-$([guid]::NewGuid().ToString('N'))/home"))
    [void][IO.Directory]::CreateDirectory($made[$homes[0]])
    $real = $made.Clone()
    $real[$homes[0]] = Join-Path ([IO.Path]::GetTempPath()) 'someone else'
    $system = $IsWindows ? $null : 'REFUSED: this check runs only on Windows.'
    $noCi = 'REFUSED: this check runs in CI.'
    $noHome = 'REFUSED: NTFYBAR_HOME must be a made-up folder of this check.'

    Expect-Refusal 'the whole check outside CI' "& '$check'" @{} ($system ?? $noCi)
    Expect-Refusal 'the whole check without a home' "& '$check'" @{ CI = 'true' } ($system ?? $noHome)
    if ($system) { Expect-Refusal 'the whole check outside Windows' "& '$check'" $made $system }

    # Only the functions, without the lines at the top of the check: this is how a real app was reached.
    $load = @"
`$ErrorActionPreference = 'Stop'
`$ast = [Management.Automation.Language.Parser]::ParseFile('$check', [ref]`$null, [ref]`$null)
foreach (`$function in `$ast.FindAll({ param(`$n) `$n -is [Management.Automation.Language.FunctionDefinitionAst] }, `$false)) { . ([scriptblock]::Create(`$function.Extent.Text)) }
"@
    if ($IsWindows) {
        $result = Run "$load`nAssert-TestHome" $made
        $expected = Split-Path $made[$homes[0]]
        if ($result.Code -ne 0 -or $result.Text.Trim() -ne $expected -or (Test-Path -LiteralPath $mark)) {
            throw "The made-up home should have been accepted. $($result.Text)"
        }
        Write-Host 'ok: accepts the made-up home'
    }
    foreach ($starter in $starters) {
        $script = "$load`n$starter '$standIn' @('write')"
        Expect-Refusal "$starter outside CI" $script @{} ($system ?? $noCi)
        Expect-Refusal "$starter without a home" $script @{ CI = 'true' } ($system ?? $noHome)
        Expect-Refusal "$starter with another home" $script $real ($system ?? $noHome)
    }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
