[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Inspect','Backup','Restore','RecoverIncomplete','VerifyUpgrade','CommitUpgrade',
        'StopMaintenanceService','ConfigureMaintenanceService','CleanAether')]
    [string]$Action,
    [string]$InstallDirectory = '',
    [string]$DataDirectory = '',
    [string]$LocalAiDirectory = '',
    [string]$ValidationRoot = '',
    [string]$RollbackDirectory = '',
    [string]$NewProgramManifestPath = '',
    [string]$StartProbeResultPath = '',
    [string]$ProbeNonce = '',
    [string]$ExpectedProductVersion = '',
    [string]$ExpectedFileVersion = '',
    [string]$MaintenanceServiceStatePath = '',
    [Parameter(Mandatory)]
    [string]$LifecycleScriptPath,
    [Parameter(Mandatory)]
    [string]$PowerShellPath,
    [ValidateRange(1,1800)]
    [int]$TimeoutSeconds = 300,
    [string]$ResultDirectory = '',
    [string]$ResultPath = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$utilityModule = Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1'
if (!(Test-Path -LiteralPath $utilityModule -PathType Leaf)) {
    throw "Windows-PowerShell-Utility-Modul fehlt: $utilityModule"
}
Import-Module -Name $utilityModule -ErrorAction Stop
$utf8 = New-Object System.Text.UTF8Encoding($false)
$runId = [guid]::NewGuid().ToString('N')
$startedAtUtc = [DateTimeOffset]::UtcNow

function Quote-ProcessArgument([string]$Value) {
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $builder = [Text.StringBuilder]::new()
    [void]$builder.Append('"')
    $slashes = 0
    foreach ($character in $Value.ToCharArray()) {
        if ($character -eq '\') {
            $slashes++
        } elseif ($character -eq '"') {
            [void]$builder.Append(('\' * (($slashes * 2) + 1)))
            [void]$builder.Append('"')
            $slashes = 0
        } else {
            if ($slashes -gt 0) { [void]$builder.Append(('\' * $slashes)) }
            [void]$builder.Append($character)
            $slashes = 0
        }
    }
    if ($slashes -gt 0) { [void]$builder.Append(('\' * ($slashes * 2))) }
    [void]$builder.Append('"')
    return $builder.ToString()
}

function Write-InvocationResult([string]$Status, [int]$ExitCode, [string]$ErrorText) {
    $result = [ordered]@{
        schemaVersion = 1
        runId = $runId
        action = $Action
        status = $Status
        exitCode = $ExitCode
        startedAtUtc = $startedAtUtc.ToString('o')
        completedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        installDirectory = $InstallDirectory
        dataDirectory = $DataDirectory
        rollbackDirectory = $RollbackDirectory
        activationState = 'Unknown'
        rollbackState = 'Unknown'
        error = $ErrorText
    }
    $json = $result | ConvertTo-Json -Depth 6
    $paths = @()
    if ($ResultPath) { $paths += $ResultPath }
    if ($ResultDirectory) {
        $directory = [IO.Path]::GetFullPath($ResultDirectory)
        if (!(Test-Path -LiteralPath $directory -PathType Container)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
        $paths += Join-Path $directory ('aether-lifecycle-' + $runId + '.json')
    }
    foreach ($path in $paths | Select-Object -Unique) {
        $temporary = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
        [IO.File]::WriteAllText($temporary, $json, $utf8)
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            Remove-Item -LiteralPath $path -Force
        }
        [IO.File]::Move($temporary, $path)
    }
    if ($ResultDirectory) {
        $directory = [IO.Path]::GetFullPath($ResultDirectory)
        $oldResults = @(Get-ChildItem -LiteralPath $directory -File -Filter 'aether-lifecycle-*.json' |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 40)
        foreach ($oldResult in $oldResults) {
            Remove-Item -LiteralPath $oldResult.FullName -Force
        }
    }
}

if ($ResultPath -and (Test-Path -LiteralPath $ResultPath -PathType Leaf)) {
    Remove-Item -LiteralPath $ResultPath -Force
}

$parameters = [ordered]@{
    Action = $Action
    InstallDirectory = $InstallDirectory
    DataDirectory = $DataDirectory
    LocalAiDirectory = $LocalAiDirectory
    ValidationRoot = $ValidationRoot
    RollbackDirectory = $RollbackDirectory
    NewProgramManifestPath = $NewProgramManifestPath
    StartProbeResultPath = $StartProbeResultPath
    ProbeNonce = $ProbeNonce
    ExpectedProductVersion = $ExpectedProductVersion
    ExpectedFileVersion = $ExpectedFileVersion
    MaintenanceServiceStatePath = $MaintenanceServiceStatePath
    ResultDirectory = $ResultDirectory
    ResultPath = $ResultPath
}
$arguments = @(
    '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',
    [IO.Path]::GetFullPath($LifecycleScriptPath)
)
foreach ($entry in $parameters.GetEnumerator()) {
    if ([string]::IsNullOrEmpty([string]$entry.Value)) { continue }
    $arguments += @(('-' + $entry.Key),[string]$entry.Value)
}
$argumentLine = ($arguments | ForEach-Object { Quote-ProcessArgument ([string]$_) }) -join ' '
$startInfo = [Diagnostics.ProcessStartInfo]::new([IO.Path]::GetFullPath($PowerShellPath),$argumentLine)
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.WorkingDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($LifecycleScriptPath))
$process = [Diagnostics.Process]::new()
$process.StartInfo = $startInfo
try {
    [void]$process.Start()
} catch {
    $message = ($_.Exception.Message -replace '[\r\n]+', ' ').Trim()
    try { Write-InvocationResult 'FailedToStart' 23 $message }
    catch {
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$($_.Exception.Message)")
    }
    [Console]::Error.WriteLine(
        "AETHER_LIFECYCLE_START_FAILED action=$Action;exitCode=23;message=$message")
    exit 23
}
$stdoutTask = $process.StandardOutput.ReadToEndAsync()
$stderrTask = $process.StandardError.ReadToEndAsync()
if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
    try { $process.Kill() } catch [InvalidOperationException] {}
    [void]$process.WaitForExit(10000)
    $message = "Lifecycle-Aktion überschritt das Zeitlimit von $TimeoutSeconds Sekunden."
    try { Write-InvocationResult 'TimedOut' 22 $message }
    catch {
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$($_.Exception.Message)")
    }
    [Console]::Error.WriteLine(
        "AETHER_LIFECYCLE_TIMEOUT action=$Action;exitCode=22;message=$message")
    exit 22
}
[void]$process.WaitForExit()
$stdout = $stdoutTask.GetAwaiter().GetResult()
$stderr = $stderrTask.GetAwaiter().GetResult()
if ($stdout) { [Console]::Out.Write($stdout) }
if ($stderr) { [Console]::Error.Write($stderr) }
if ($process.ExitCode -ne 0) {
    if ($ResultPath -and !(Test-Path -LiteralPath $ResultPath -PathType Leaf)) {
        $message = "Lifecycle-Prozess endete mit Exitcode $($process.ExitCode), ohne ein Ergebnis zu schreiben."
        try { Write-InvocationResult 'ChildFailedWithoutResult' $process.ExitCode $message }
        catch {
            [Console]::Error.WriteLine(
                "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$($_.Exception.Message)")
        }
    }
    [Console]::Error.WriteLine(
        "AETHER_LIFECYCLE_CHILD_EXIT action=$Action;exitCode=$($process.ExitCode)")
    exit $process.ExitCode
}
if ($ResultPath -and !(Test-Path -LiteralPath $ResultPath -PathType Leaf)) {
    $message = 'Lifecycle-Prozess meldete Erfolg, aber das strukturierte Ergebnis fehlt.'
    try { Write-InvocationResult 'MissingResult' 21 $message }
    catch {
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$($_.Exception.Message)")
    }
    [Console]::Error.WriteLine(
        "AETHER_LIFECYCLE_RESULT_MISSING action=$Action;exitCode=21;message=$message")
    exit 21
}
exit 0
