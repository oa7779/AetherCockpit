param(
    [string]$Compiler = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '..\dist\AetherCockpit-0.8.0-beta.1-internal-rollback-20261207-win-x64')
)

$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherInstallationContractTest-' + [guid]::NewGuid().ToString('N'))
$powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
$lifecycleScript = (Resolve-Path (Join-Path $PSScriptRoot '..\build\Aether-InstallationLifecycle.ps1')).Path
$launcherScript = (Resolve-Path (Join-Path $PSScriptRoot '..\build\Invoke-AetherInstallationLifecycle.ps1')).Path
$setupSource = (Resolve-Path (Join-Path $PSScriptRoot '..\build\AetherCockpit.iss')).Path
$setupContractText = Get-Content -LiteralPath $setupSource -Raw
if ($setupContractText -notmatch 'LifecycleRecoveryAlreadyRestored' -or
    $setupContractText -notmatch 'LifecycleRecoveryRestored := True' -or
    $setupContractText -notmatch 'LifecycleRecoveryAlreadyRestored := True') {
    throw 'Inno contract no longer distinguishes Restored from AlreadyRestored.'
}
$healthSmokeSource = Get-Content -LiteralPath (
    Join-Path $PSScriptRoot '..\src\SystemCockpit\Services\AetherMaintenanceHealthSmoke.cs') -Raw
$appSource = Get-Content -LiteralPath (
    Join-Path $PSScriptRoot '..\src\SystemCockpit\App.xaml.cs') -Raw
if ($healthSmokeSource -notmatch 'AetherMaintenanceServiceClient' -or
    $healthSmokeSource -notmatch 'ReadHealthAsync' -or
    $healthSmokeSource -notmatch '--maintenance-health-smoke' -or
    $appSource -notmatch 'AetherMaintenanceHealthSmoke.IsRequested') {
    throw 'Maintenance health smoke entrypoint no longer uses the existing ReadHealthAsync client.'
}
$binaryRoot = Join-Path $PSScriptRoot '..\src\SystemCockpit\bin\Release\net10.0-windows'
$fixtureExe = Join-Path $binaryRoot 'SystemCockpit.exe'
$fixtureDll = Join-Path $binaryRoot 'SystemCockpit.dll'
$markerSource = Join-Path $PSScriptRoot '..\build\aether-install.id'
$manifestPath = Join-Path $PublishDirectory 'Aether\program-files-manifest.json'
$windowsModuleRoot = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\Modules'
$utilityModule = Get-Module -ListAvailable -Name Microsoft.PowerShell.Utility |
    Where-Object { $_.Version.Major -ge 7 } | Select-Object -First 1
$modulePath = $env:PSModulePath
if ($utilityModule) {
    $shadowModuleRoot = Split-Path (Split-Path $utilityModule.Path -Parent) -Parent
    $modulePath = $shadowModuleRoot + ';' + $windowsModuleRoot
}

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

function Start-CapturedProcess(
    [string]$FilePath,
    [string[]]$Arguments,
    [int]$TimeoutSeconds = 60,
    [string]$WorkingDirectory = ''
) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new(
        $FilePath, (($Arguments | ForEach-Object { Quote-ProcessArgument $_ }) -join ' '))
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.EnvironmentVariables['PSModulePath'] = $modulePath
    if ($WorkingDirectory) { $startInfo.WorkingDirectory = $WorkingDirectory }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    [void]$process.Start()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
        try { $process.Kill() } catch [InvalidOperationException] {}
        [void]$process.WaitForExit(10000)
        throw "Timed out waiting for '$FilePath' after $TimeoutSeconds seconds."
    }
    [void]$process.WaitForExit()
    return [pscustomobject]@{
        ExitCode = $process.ExitCode
        StdOut = $stdoutTask.GetAwaiter().GetResult()
        StdErr = $stderrTask.GetAwaiter().GetResult()
        ProcessId = $process.Id
    }
}

function New-ContractFixture([string]$Name) {
    $fixtureRoot = Join-Path $root $Name
    $install = Join-Path $fixtureRoot 'Program Files\AETHER System Control'
    $data = Join-Path $fixtureRoot 'User Data\AetherCockpit'
    $results = Join-Path $fixtureRoot 'Persistent Lifecycle Results'
    New-Item -ItemType Directory -Path $install,$data,$results -Force | Out-Null
    Copy-Item -LiteralPath $fixtureExe -Destination (Join-Path $install 'SystemCockpit.exe')
    Copy-Item -LiteralPath $fixtureDll -Destination (Join-Path $install 'SystemCockpit.dll')
    Copy-Item -LiteralPath $markerSource -Destination (Join-Path $install 'aether-install.id')
    $aetherDirectory = Join-Path $install 'Aether'
    New-Item -ItemType Directory -Path $aetherDirectory -Force | Out-Null
    $fixtureServiceDirectory = Join-Path $install 'AetherMaintenanceService'
    New-Item -ItemType Directory -Path $fixtureServiceDirectory -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.exe') -Value 'fixture-service-exe' -NoNewline -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.dll') -Value 'fixture-service-dll' -NoNewline -Encoding UTF8
    $fixtureFiles = @(
        [ordered]@{
            path = 'SystemCockpit.exe'
            length = [long](Get-Item -LiteralPath (Join-Path $install 'SystemCockpit.exe')).Length
            sha256 = (Get-FileHash -LiteralPath (Join-Path $install 'SystemCockpit.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'SystemCockpit.dll'
            length = [long](Get-Item -LiteralPath (Join-Path $install 'SystemCockpit.dll')).Length
            sha256 = (Get-FileHash -LiteralPath (Join-Path $install 'SystemCockpit.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'AetherMaintenanceService/AetherMaintenanceService.exe'
            length = [long](Get-Item -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.exe')).Length
            sha256 = (Get-FileHash -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
            required = $true
            componentId = 'aether-maintenance-service'
        },
        [ordered]@{
            path = 'AetherMaintenanceService/AetherMaintenanceService.dll'
            length = [long](Get-Item -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.dll')).Length
            sha256 = (Get-FileHash -LiteralPath (Join-Path $fixtureServiceDirectory 'AetherMaintenanceService.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
            required = $true
            componentId = 'aether-maintenance-service'
        }
    )
    [ordered]@{
        schemaVersion = 1
        productVersion = '0.8.0-beta.1'
        components = @([ordered]@{
            componentId = 'aether-maintenance-service'
            source = 'AetherMaintenanceService/AetherMaintenanceService.exe'
            required = $true
            serviceName = 'AetherMaintenanceService'
            protocolVersion = 1
        })
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (
        Join-Path $aetherDirectory 'component-manifest.json') -Encoding UTF8
    $componentManifestHash = (Get-FileHash -LiteralPath (
        Join-Path $aetherDirectory 'component-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    [ordered]@{
        schemaVersion = 1
        productId = '7B0C30A1-7DB4-45B7-A872-F94664465F40'
        productVersion = '0.8.0-beta.1'
        fileVersion = '0.8.0.1'
        architecture = 'win-x64'
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        componentManifestSha256 = $componentManifestHash
        files = $fixtureFiles
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (
        Join-Path $aetherDirectory 'program-files-manifest.json') -Encoding UTF8
    [IO.File]::WriteAllText((Join-Path $install 'foreign-file.txt'), 'preserve')
    [IO.File]::WriteAllText((Join-Path $data 'settings.json'),
        '{"ConfigurationSchemaVersion":1,"Language":"de"}')
    return [pscustomobject]@{
        Root = $fixtureRoot
        Install = $install
        Data = $data
        Results = $results
    }
}

function Invoke-LifecycleDirect([object]$Fixture, [string]$Action, [string[]]$ExtraArguments = @()) {
    $resultFile = Join-Path $Fixture.Root ($Action + '-direct-result.json')
    $arguments = @(
        '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$lifecycleScript,
        '-Action',$Action,'-InstallDirectory',$Fixture.Install,'-DataDirectory',$Fixture.Data,
        '-ResultDirectory',$Fixture.Results,'-ResultPath',$resultFile
    ) + $ExtraArguments
    $process = Start-CapturedProcess $powershell $arguments 90
    return [pscustomobject]@{
        ExitCode = $process.ExitCode
        StdOut = $process.StdOut
        StdErr = $process.StdErr
        ResultFile = $resultFile
        ProcessId = $process.ProcessId
    }
}

function Invoke-LifecycleLauncher([object]$Fixture, [string]$Action, [string[]]$ExtraArguments = @(),
    [int]$TimeoutSeconds = 90, [string]$ScriptPath = $lifecycleScript) {
    $resultFile = Join-Path $Fixture.Root ($Action + '-launcher-result.json')
    $arguments = @(
        '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$launcherScript,
        '-Action',$Action,'-InstallDirectory',$Fixture.Install,'-DataDirectory',$Fixture.Data,
        '-LifecycleScriptPath',$ScriptPath,'-PowerShellPath',$powershell,'-TimeoutSeconds',[string]$TimeoutSeconds,
        '-ResultDirectory',$Fixture.Results,'-ResultPath',$resultFile
    ) + $ExtraArguments
    $process = Start-CapturedProcess $powershell $arguments 120
    return [pscustomobject]@{
        ExitCode = $process.ExitCode
        StdOut = $process.StdOut
        StdErr = $process.StdErr
        ResultFile = $resultFile
        ProcessId = $process.ProcessId
    }
}

function Read-Result([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Lifecycle result file is missing: $Path"
    }
    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -ErrorAction Stop
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    if (!(Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw "Inno compiler not found: $Compiler" }
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw "Final package manifest not found: $manifestPath" }
    if (!(Test-Path -LiteralPath $fixtureExe -PathType Leaf) -or
        !(Test-Path -LiteralPath $fixtureDll -PathType Leaf)) {
        throw 'Build SystemCockpit in Release before running the isolated installation-contract fixture.'
    }

    $moduleProbe = Join-Path $root 'module-shadow-probe.ps1'
    [IO.File]::WriteAllText($moduleProbe, @'
if (Get-Command Get-FileHash -ErrorAction SilentlyContinue) {
    'GET_FILE_HASH=available'
} else {
    'GET_FILE_HASH=missing'
}
'@)
    if ($utilityModule) {
        $probe = Start-CapturedProcess $powershell @(
            '-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$moduleProbe
        ) 30
        if ($probe.ExitCode -ne 0 -or $probe.StdOut -notmatch 'GET_FILE_HASH=missing') {
            throw 'The PowerShell 7 module-shadow regression fixture did not reproduce the original failure condition.'
        }
        Write-Output 'PASS: inherited PowerShell 7 module path reproduces missing Get-FileHash in Windows PowerShell 5.1.'
    } else {
        Write-Output 'NOTE: PowerShell 7 Utility module is unavailable; module-shadow precondition not exercised.'
    }

    $directFixture = New-ContractFixture 'Direct PowerShell Fixture'
    $recovery = Invoke-LifecycleDirect $directFixture 'RecoverIncomplete'
    if ($recovery.ExitCode -ne 0 -or $recovery.StdErr -match 'AETHER_LIFECYCLE_FAILURE' -or
        $recovery.StdOut -notmatch 'AETHER NO INCOMPLETE UPGRADE') {
        throw "Direct PowerShell recovery failed: exit=$($recovery.ExitCode) $($recovery.StdErr)"
    }
    $backup = Invoke-LifecycleDirect $directFixture 'Backup' @(
        '-NewProgramManifestPath',$manifestPath
    )
    if ($backup.ExitCode -ne 0 -or $backup.StdErr -match 'AETHER_LIFECYCLE_FAILURE' -or
        $backup.StdOut -notmatch 'AETHER_PROGRAM_ROLLBACK_PATH=') {
        throw "Direct PowerShell Backup failed: exit=$($backup.ExitCode) $($backup.StdErr)"
    }
    $backupResult = Read-Result $backup.ResultFile
    if ($backupResult.status -ne 'Succeeded' -or $backupResult.exitCode -ne 0 -or
        $backupResult.activationState -ne 'NotActivated' -or $backupResult.rollbackState -ne 'UpgradeStarted') {
        throw 'Direct PowerShell Backup emitted an invalid activation or rollback result.'
    }
    $rollbackPath = [regex]::Match($backup.StdOut, 'AETHER_PROGRAM_ROLLBACK_PATH=(.+)').Groups[1].Value.Trim()
    if (!$rollbackPath) { throw 'Direct PowerShell Backup did not return its rollback path.' }
    $backupDirectory = Get-Item -LiteralPath $rollbackPath -ErrorAction Stop
    if (!$backupDirectory.PSIsContainer) { throw 'Rollback path is not a directory.' }
    [IO.File]::WriteAllText((Join-Path $directFixture.Install 'SystemCockpit.exe'), 'simulated activated payload')
    [IO.File]::WriteAllText((Join-Path $directFixture.Data 'settings.json'),
        '{"ConfigurationSchemaVersion":0,"Language":"en"}')
    $restore = Invoke-LifecycleDirect $directFixture 'Restore' @('-RollbackDirectory',$rollbackPath)
    if ($restore.ExitCode -ne 0 -or $restore.StdErr -match 'AETHER_LIFECYCLE_FAILURE') {
        throw "Direct PowerShell rollback failed: exit=$($restore.ExitCode) $($restore.StdErr)"
    }
    $restoreResult = Read-Result $restore.ResultFile
    $restoredIdentity = [Diagnostics.FileVersionInfo]::GetVersionInfo(
        (Join-Path $directFixture.Install 'SystemCockpit.exe'))
    $restoredSettings = Get-Content -LiteralPath (Join-Path $directFixture.Data 'settings.json') -Raw
    if ($restoreResult.status -ne 'Succeeded' -or $restoreResult.activationState -ne 'RolledBack' -or
        $restoreResult.rollbackState -ne 'RollbackVerified' -or
        $restoredIdentity.ProductName -ne 'AETHER System Control' -or
        $restoredSettings -notmatch '"Language":"de"' -or
        (Get-Content -LiteralPath (Join-Path $directFixture.Install 'foreign-file.txt') -Raw) -ne 'preserve') {
        throw 'Direct PowerShell rollback failed to restore the prior program/settings or preserve unrelated files.'
    }
    Write-Output 'PASS: direct Windows PowerShell RecoverIncomplete, Backup, and verified Restore using the final package manifest.'

    $launcherFixture = New-ContractFixture 'Process Start Fixture'
    $launcherBackup = Invoke-LifecycleLauncher $launcherFixture 'Backup' @(
        '-NewProgramManifestPath',$manifestPath
    )
    if ($launcherBackup.ExitCode -ne 0 -or $launcherBackup.StdErr -match 'AETHER_LIFECYCLE_FAILURE' -or
        $launcherBackup.StdOut -notmatch 'AETHER_PROGRAM_ROLLBACK_PATH=') {
        throw "Process-start lifecycle call failed: exit=$($launcherBackup.ExitCode) $($launcherBackup.StdErr)"
    }
    $launcherResult = Read-Result $launcherBackup.ResultFile
    if ($launcherResult.status -ne 'Succeeded' -or $launcherResult.rollbackState -ne 'UpgradeStarted') {
        throw 'Process-start lifecycle result did not record its staged rollback state.'
    }
    Write-Output 'PASS: ProcessStartInfo lifecycle launcher preserves spaced paths and records the child result.'

    $negativeFixture = New-ContractFixture 'Invalid Manifest Fixture'
    $invalidManifest = Join-Path $negativeFixture.Root 'invalid package manifest.json'
    [IO.File]::WriteAllText($invalidManifest, '{')
    $beforeExeHash = (Get-FileHash -LiteralPath (Join-Path $negativeFixture.Install 'SystemCockpit.exe')).Hash
    $negative = Invoke-LifecycleLauncher $negativeFixture 'Backup' @(
        '-NewProgramManifestPath',$invalidManifest
    )
    $negativeResult = Read-Result $negative.ResultFile
    $guidDirectories = @(Get-ChildItem -LiteralPath (Join-Path (Split-Path $negativeFixture.Data -Parent) '.AetherUpdateRollback') `
        -Directory -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^[a-f0-9]{32}$' })
    if ($negative.ExitCode -ne 20 -or
        $negative.StdErr -notmatch 'AETHER_LIFECYCLE_FAILURE action=Backup;exitCode=20' -or
        $negativeResult.status -ne 'Failed' -or $negativeResult.exitCode -ne 20 -or
        $negativeResult.activationState -ne 'NotActivated' -or $negativeResult.rollbackState -ne 'None' -or
        $guidDirectories.Count -ne 0 -or
        (Get-FileHash -LiteralPath (Join-Path $negativeFixture.Install 'SystemCockpit.exe')).Hash -ne $beforeExeHash) {
        throw ("Invalid-manifest failure was not explicit, persisted, and side-effect-free: " +
            "processExit=$($negative.ExitCode); stderr=$($negative.StdErr); " +
            "status=$($negativeResult.status); resultExit=$($negativeResult.exitCode); " +
            "activation=$($negativeResult.activationState); rollback=$($negativeResult.rollbackState); " +
            "transactions=$($guidDirectories.Count); executableUnchanged=$((Get-FileHash -LiteralPath (Join-Path $negativeFixture.Install 'SystemCockpit.exe')).Hash -eq $beforeExeHash)")
    }
    Write-Output 'PASS: invalid package manifest returns stable exit code 20, persists details, and creates no rollback transaction.'

    $timeoutFixture = New-ContractFixture 'Timeout Fixture'
    $slowScript = Join-Path $timeoutFixture.Root 'slow-lifecycle.ps1'
    [IO.File]::WriteAllText($slowScript, @'
param(
    [string]$Action,
    [string]$InstallDirectory,
    [string]$DataDirectory,
    [string]$LocalAiDirectory,
    [string]$ValidationRoot,
    [string]$RollbackDirectory,
    [string]$NewProgramManifestPath,
    [string]$StartProbeResultPath,
    [string]$ProbeNonce,
    [string]$ExpectedProductVersion,
    [string]$ExpectedFileVersion,
    [string]$ResultDirectory,
    [string]$ResultPath
)
Start-Sleep -Seconds 30
'@)
    $timeout = Invoke-LifecycleLauncher $timeoutFixture 'Backup' @(
        '-NewProgramManifestPath',$manifestPath
    ) 1 $slowScript
    $timeoutResult = Read-Result $timeout.ResultFile
    if ($timeout.ExitCode -ne 22 -or
        $timeout.StdErr -notmatch 'AETHER_LIFECYCLE_TIMEOUT action=Backup;exitCode=22' -or
        $timeoutResult.status -ne 'TimedOut' -or $timeoutResult.exitCode -ne 22) {
        throw 'Lifecycle timeout did not terminate with stable exit code 22 and a persistent result.'
    }
    Write-Output 'PASS: lifecycle timeout kills the child and records the timed-out action.'

    $retentionFixture = New-ContractFixture 'Retention Fixture'
    1..45 | ForEach-Object {
        $oldResult = Join-Path $retentionFixture.Results ('aether-lifecycle-old-' + $_ + '.json')
        [IO.File]::WriteAllText($oldResult, '{}')
        [IO.File]::SetLastWriteTimeUtc($oldResult, [DateTime]::UtcNow.AddDays(-$_))
    }
    $retention = Invoke-LifecycleLauncher $retentionFixture 'RecoverIncomplete'
    $retainedResults = @(Get-ChildItem -LiteralPath $retentionFixture.Results -File -Filter 'aether-lifecycle-*.json')
    if ($retention.ExitCode -ne 0 -or $retainedResults.Count -ne 40) {
        throw "Lifecycle result retention left $($retainedResults.Count) files instead of 40."
    }
    Write-Output 'PASS: persistent lifecycle results retain at most 40 records.'

    $setupOutput = & $Compiler '/DSetupValidation' '/DSetupLifecycleValidation' `
        ("/DPublishDir=" + $PublishDirectory) ("/O" + $root) $setupSource 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup validation compile failed:`n$($setupOutput -join "`n")" }
    $innoFixture = New-ContractFixture 'Inno Validation Fixture'
    $progressDirectory = Join-Path $innoFixture.Root 'progress'
    New-Item -ItemType Directory -Path $progressDirectory -Force | Out-Null
    $setupLog = Join-Path $innoFixture.Root 'setup-validation.log'
    $validationSetup = Join-Path $root 'AetherSetupValidation.exe'
    $setupArguments = @(
        '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TASKS=!autostart',
        '/TestLifecycle=1',('/TestInstallDirectory=' + $innoFixture.Install),
        ('/TestDataDirectory=' + $innoFixture.Data),
        ('/TestLifecycleResultDirectory=' + $innoFixture.Results),
        '/TestUpgrade=0','/TestReconfigure=0','/TestPageConsent=1',
        ('/TestProgressCapture=' + $progressDirectory),('/LOG=' + $setupLog)
    )
    $setupProcess = Start-CapturedProcess $validationSetup $setupArguments 120 $root
    if ($setupProcess.ExitCode -ne 0) {
        throw "Inno Setup lifecycle validation failed (exit $($setupProcess.ExitCode)):`n$($setupProcess.StdOut)`n$($setupProcess.StdErr)`n$(Get-Content -LiteralPath $setupLog -Raw -ErrorAction SilentlyContinue)"
    }
    $innoResults = @(Get-ChildItem -LiteralPath $innoFixture.Results -File -Filter 'aether-lifecycle-*.json' |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json -ErrorAction Stop })
    if ($innoResults.Count -lt 2 -or
        !($innoResults | Where-Object { $_.action -eq 'RecoverIncomplete' -and $_.status -eq 'Succeeded' }) -or
        !($innoResults | Where-Object { $_.action -eq 'Backup' -and $_.status -eq 'Succeeded' -and $_.activationState -eq 'NotActivated' })) {
        throw 'Inno Setup validation did not execute and persist both lifecycle actions.'
    }
    $setupLogText = Get-Content -LiteralPath $setupLog -Raw
    if (!$setupLogText.Contains('AETHER_PROGRAM_ROLLBACK_PATH=')) {
        throw 'Inno Setup did not log the rollback path returned by the isolated Backup action.'
    }
    Write-Output 'PASS: isolated Inno Setup executes RecoverIncomplete and Backup without elevation or touching the installed product.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
