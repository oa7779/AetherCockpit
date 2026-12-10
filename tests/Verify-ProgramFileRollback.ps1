param(
    [string]$HistoricalRelease = (Join-Path $PSScriptRoot '..\dist\AetherCockpit-0.8.0-beta.1-internal-rollback-20261207-win-x64')
)
$ErrorActionPreference = 'Stop'
$healthProbeSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\SystemCockpit\Services\AetherProgramStartupHealthProbe.cs') -Raw
if ($healthProbeSource -notmatch 'record ProgramFile\(string Path, long Length, string Sha256, bool Required, string\? ComponentId\)' -or
    $healthProbeSource -notmatch 'JsonSerializerOptions' ) {
    throw 'Startup health probe does not preserve componentId as a bounded manifest field.'
}
$lifecycleSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\build\Aether-InstallationLifecycle.ps1') -Raw
if (!$lifecycleSource.Contains('Stop-MaintenanceService') -or
    !$lifecycleSource.Contains('$productInstallRoot') -or
    !$lifecycleSource.Contains('$stopDeadline')) {
    throw 'Restore-ProgramFiles does not stop the Maintenance Service before replacing loaded files.'
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherLifecycleTest-' + [guid]::NewGuid().ToString('N'))
$script = Resolve-Path (Join-Path $PSScriptRoot '..\build\Aether-InstallationLifecycle.ps1')
$binaryRoot = Join-Path $PSScriptRoot '..\src\SystemCockpit\bin\Release\net10.0-windows'
$exe = Join-Path $binaryRoot 'SystemCockpit.exe'
$dll = Join-Path $binaryRoot 'SystemCockpit.dll'
if (!(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath $dll -PathType Leaf)) {
    throw 'Build SystemCockpit in Release before running the isolated rollback fixture.'
}
$buildInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
$productVersion = ([string]$buildInfo.ProductVersion).Split('+')[0]
$fileVersion = [string]$buildInfo.FileVersion

function Get-Hash([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-Fixture([string]$Name) {
    $fixture = Join-Path $root $Name
    $app = Join-Path $fixture 'app'
    $data = Join-Path $fixture 'data'
    $newPackage = Join-Path $fixture 'new-package'
    New-Item -ItemType Directory -Path $app,$data,$newPackage -Force | Out-Null
    Copy-Item -LiteralPath $exe -Destination (Join-Path $app 'SystemCockpit.exe')
    Copy-Item -LiteralPath $dll -Destination (Join-Path $app 'SystemCockpit.dll')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\build\aether-install.id') `
        -Destination (Join-Path $app 'aether-install.id')
    Set-Content -LiteralPath (Join-Path $app 'rollback-probe.txt') -Value 'previous-payload' -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $app 'foreign-document.bin') -Value 'preserve-me' -Encoding UTF8
    New-Item -ItemType Directory -Path (Join-Path $app 'Aether') -Force | Out-Null
    $serviceDirectory = Join-Path $app 'AetherMaintenanceService'
    New-Item -ItemType Directory -Path $serviceDirectory -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $serviceDirectory 'AetherMaintenanceService.exe') -Value 'fixture-service-exe' -NoNewline -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $serviceDirectory 'AetherMaintenanceService.dll') -Value 'fixture-service-dll' -NoNewline -Encoding UTF8
    $initialFiles = @(
        [ordered]@{
            path = 'SystemCockpit.exe'
            length = [long](Get-Item -LiteralPath (Join-Path $app 'SystemCockpit.exe')).Length
            sha256 = Get-Hash (Join-Path $app 'SystemCockpit.exe')
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'SystemCockpit.dll'
            length = [long](Get-Item -LiteralPath (Join-Path $app 'SystemCockpit.dll')).Length
            sha256 = Get-Hash (Join-Path $app 'SystemCockpit.dll')
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'rollback-probe.txt'
            length = [long](Get-Item -LiteralPath (Join-Path $app 'rollback-probe.txt')).Length
            sha256 = Get-Hash (Join-Path $app 'rollback-probe.txt')
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'AetherMaintenanceService/AetherMaintenanceService.exe'
            length = [long](Get-Item -LiteralPath (Join-Path $serviceDirectory 'AetherMaintenanceService.exe')).Length
            sha256 = Get-Hash (Join-Path $serviceDirectory 'AetherMaintenanceService.exe')
            required = $true
            componentId = 'aether-maintenance-service'
        },
        [ordered]@{
            path = 'AetherMaintenanceService/AetherMaintenanceService.dll'
            length = [long](Get-Item -LiteralPath (Join-Path $serviceDirectory 'AetherMaintenanceService.dll')).Length
            sha256 = Get-Hash (Join-Path $serviceDirectory 'AetherMaintenanceService.dll')
            required = $true
            componentId = 'aether-maintenance-service'
        }
    )
    [ordered]@{
        schemaVersion = 1
        productVersion = $productVersion
        components = @([ordered]@{
            componentId = 'aether-maintenance-service'
            source = 'AetherMaintenanceService/AetherMaintenanceService.exe'
            required = $true
            serviceName = 'AetherMaintenanceService'
            protocolVersion = 1
        })
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (
        Join-Path $app 'Aether\component-manifest.json') -Encoding UTF8
    $componentManifestHash = (Get-FileHash -LiteralPath (
        Join-Path $app 'Aether\component-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    [ordered]@{
        schemaVersion = 1
        productId = '7B0C30A1-7DB4-45B7-A872-F94664465F40'
        productVersion = $productVersion
        fileVersion = $fileVersion
        architecture = 'win-x64'
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        componentManifestSha256 = $componentManifestHash
        files = $initialFiles
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (
        Join-Path $app 'Aether\program-files-manifest.json') -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $data 'settings.json') -Value '{"ConfigurationSchemaVersion":1,"Language":"de"}' -Encoding UTF8
    New-Item -ItemType Directory -Path (Join-Path $data 'Guardian') | Out-Null
    Set-Content -LiteralPath (Join-Path $data 'Guardian\cases.json') -Value '{"cases":[]}' -Encoding UTF8

    Copy-Item -LiteralPath $exe -Destination (Join-Path $newPackage 'SystemCockpit.exe')
    Copy-Item -LiteralPath $dll -Destination (Join-Path $newPackage 'SystemCockpit.dll')
    Set-Content -LiteralPath (Join-Path $newPackage 'rollback-probe.txt') -Value 'new-payload' -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $newPackage 'new-only.txt') -Value 'new-only' -Encoding UTF8
    New-Item -ItemType Directory -Path (Join-Path $newPackage 'AetherMaintenanceService') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $newPackage 'AetherMaintenanceService\AetherMaintenanceService.exe') -Value 'fixture-service-exe' -NoNewline -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $newPackage 'AetherMaintenanceService\AetherMaintenanceService.dll') -Value 'fixture-service-dll' -NoNewline -Encoding UTF8
    $files = @(
        'SystemCockpit.exe','SystemCockpit.dll','rollback-probe.txt','new-only.txt',
        'AetherMaintenanceService/AetherMaintenanceService.exe',
        'AetherMaintenanceService/AetherMaintenanceService.dll'
    ) | ForEach-Object {
        $path = Join-Path $newPackage $_
        [ordered]@{
            path = $_
            length = [long](Get-Item -LiteralPath $path).Length
            sha256 = Get-Hash $path
            required = $true
            componentId = if ($_ -like 'AetherMaintenanceService/*') { 'aether-maintenance-service' } else { $null }
        }
    }
    $newComponentManifest = Join-Path $newPackage 'Aether\component-manifest.json'
    New-Item -ItemType Directory -Path (Split-Path $newComponentManifest -Parent) -Force | Out-Null
    [ordered]@{
        schemaVersion = 1
        productVersion = $productVersion
        components = @()
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $newComponentManifest -Encoding UTF8
    $newComponentManifestHash = (Get-FileHash -LiteralPath $newComponentManifest -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifestPath = Join-Path $newPackage 'Aether\program-files-manifest.json'
    [ordered]@{
        schemaVersion = 1
        productId = '7B0C30A1-7DB4-45B7-A872-F94664465F40'
        productVersion = $productVersion
        fileVersion = $fileVersion
        architecture = 'win-x64'
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        componentManifestSha256 = $newComponentManifestHash
        files = $files
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    return [pscustomobject]@{
        root = $fixture; app = $app; data = $data; package = $newPackage; manifest = $manifestPath
        productVersion = $productVersion; fileVersion = $fileVersion
    }
}

function Start-Upgrade([object]$Fixture) {
    $output = @(& $script -Action Backup -InstallDirectory $Fixture.app -DataDirectory $Fixture.data `
        -NewProgramManifestPath $Fixture.manifest)
    $values = @{}
    foreach ($line in $output) {
        if ([string]$line -match '^AETHER_PROGRAM_ROLLBACK_(PATH|ID|NONCE)=(.*)$') {
            $values[$Matches[1]] = $Matches[2]
        }
    }
    if (!$values.PATH -or !$values.ID -or !$values.NONCE) { throw 'Rollback backup did not expose its opaque transaction identity.' }
    New-Item -ItemType Directory -Path (Join-Path $Fixture.app 'Aether') -Force | Out-Null
    Copy-Item -LiteralPath $Fixture.manifest -Destination (Join-Path $Fixture.app 'Aether\program-files-manifest.json') -Force
    Copy-Item -LiteralPath (Join-Path $Fixture.package 'rollback-probe.txt') -Destination (Join-Path $Fixture.app 'rollback-probe.txt') -Force
    Copy-Item -LiteralPath (Join-Path $Fixture.package 'new-only.txt') -Destination (Join-Path $Fixture.app 'new-only.txt') -Force
    Set-Content -LiteralPath (Join-Path $Fixture.data 'settings.json') -Value '{"ConfigurationSchemaVersion":0,"Language":"en"}' -Encoding UTF8
    return [pscustomobject]@{ path = $values.PATH; id = $values.ID; nonce = $values.NONCE }
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $failedFixture = New-Fixture 'failed-upgrade'
    $failed = Start-Upgrade $failedFixture
    $preserved = Get-Content -LiteralPath (Join-Path $failed.path 'rollback-manifest.json') -Raw | ConvertFrom-Json
    if (!($preserved.unclassifiedFilesPreserved | Where-Object { $_.path -eq 'foreign-document.bin' })) {
        throw 'Rollback inventory did not report the unknown file as preserved.'
    }
    $resultPath = Join-Path $failed.path 'startup-health.json'
    [ordered]@{
        schemaVersion = 1
        rollbackId = $failed.id
        nonce = $failed.nonce
        success = $false
        reason = 'Injected deterministic fixture failure.'
        productVersion = $failedFixture.productVersion
        fileVersion = $failedFixture.fileVersion
        completedAtUtc = [DateTimeOffset]::UtcNow.AddSeconds(2).ToString('o')
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $resultPath -Encoding UTF8
    $failedAsExpected = $false
    $failureMessage = ''
    try {
        & $script -Action VerifyUpgrade -InstallDirectory $failedFixture.app -DataDirectory $failedFixture.data `
            -RollbackDirectory $failed.path -StartProbeResultPath $resultPath `
            -ExpectedProductVersion $failedFixture.productVersion -ExpectedFileVersion $failedFixture.fileVersion | Out-Null
    } catch {
        $failureMessage = $_.Exception.Message
        $failedAsExpected = $failureMessage -like '*Programmdateien und Einstellungen wurden wiederhergestellt*'
    }
    if (!$failedAsExpected) { throw "Injected health failure did not trigger expected rollback: $failureMessage" }
    if ((Get-Content -LiteralPath (Join-Path $failedFixture.app 'rollback-probe.txt') -Raw).Trim() -ne 'previous-payload' -or
        (Test-Path -LiteralPath (Join-Path $failedFixture.app 'new-only.txt')) -or
        !(Test-Path -LiteralPath (Join-Path $failedFixture.app 'Aether\program-files-manifest.json')) -or
        (Get-Content -LiteralPath (Join-Path $failedFixture.data 'settings.json') -Raw) -notmatch '"Language":"de"' -or
        !(Test-Path -LiteralPath (Join-Path $failedFixture.data 'Guardian\cases.json')) -or
        !(Test-Path -LiteralPath (Join-Path $failedFixture.app 'foreign-document.bin'))) {
        throw 'Failed-upgrade rollback did not restore old program/settings or preserve unrelated files.'
    }
    & $script -Action Restore -InstallDirectory $failedFixture.app -DataDirectory $failedFixture.data `
        -RollbackDirectory $failed.path | Out-Null

    $conflictFixture = New-Fixture 'conflict-upgrade'
    $conflict = Start-Upgrade $conflictFixture
    Set-Content -LiteralPath (Join-Path $conflictFixture.app 'new-only.txt') -Value 'changed-after-install' -Encoding UTF8
    $conflictRejected = $false
    try {
        & $script -Action Restore -InstallDirectory $conflictFixture.app -DataDirectory $conflictFixture.data `
            -RollbackDirectory $conflict.path | Out-Null
    } catch { $conflictRejected = $_.Exception.Message -like '*wird zum Schutz nicht entfernt*' }
    if (!$conflictRejected -or
        (Get-Content -LiteralPath (Join-Path $conflictFixture.app 'new-only.txt') -Raw).Trim() -ne 'changed-after-install' -or
        (Get-Content -LiteralPath (Join-Path $conflictFixture.app 'rollback-probe.txt') -Raw).Trim() -ne 'new-payload') {
        throw 'Rollback did not fail closed when a new-only product file had changed.'
    }

    $concurrentFixture = New-Fixture 'concurrent-upgrade'
    $concurrentStore = Join-Path (Split-Path $concurrentFixture.data -Parent) '.AetherUpdateRollback'
    New-Item -ItemType Directory -Path $concurrentStore -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $concurrentStore '.aether-rollback-store.id') `
        -Value 'AETHER-ROLLBACK-STORE-1' -Encoding ASCII
    $heldLock = [IO.File]::Open((Join-Path $concurrentStore '.lifecycle.lock'),
        [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $concurrentRejected = $false
    try {
        try {
            & $script -Action Backup -InstallDirectory $concurrentFixture.app -DataDirectory $concurrentFixture.data `
                -NewProgramManifestPath $concurrentFixture.manifest | Out-Null
        } catch { $concurrentRejected = $_.Exception.Message -like '*anderer AETHER-Setup- oder Rollbackvorgang*' }
    } finally { $heldLock.Dispose() }
    if (!$concurrentRejected -or (Get-ChildItem -LiteralPath $concurrentStore -Directory).Count -ne 0) {
        throw 'Lifecycle lock did not reject a concurrent setup before staging.'
    }

    $recoveryFixture = New-Fixture 'interrupted-upgrade'
    $recovery = Start-Upgrade $recoveryFixture
    $recoveryArguments = @(
        '-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-File', $script.Path, '-Action', 'RecoverIncomplete',
        '-InstallDirectory', $recoveryFixture.app, '-DataDirectory', $recoveryFixture.data
    )
    $recoveryOutput = @(& powershell @recoveryArguments 2>&1)
    $recoveryExitCode = $LASTEXITCODE
    if ($recoveryExitCode -ne 0 -or
        !($recoveryOutput -contains 'AETHER INCOMPLETE UPGRADE RESTORED; RESTART SETUP') -or
        (Get-Content -LiteralPath (Join-Path $recoveryFixture.app 'rollback-probe.txt') -Raw).Trim() -ne 'previous-payload') {
        throw 'Interrupted-upgrade recovery did not restore the previous program payload.'
    }
    $alreadyOutput = @(& powershell @recoveryArguments 2>&1)
    $alreadyExitCode = $LASTEXITCODE
    if ($alreadyExitCode -ne 0 -or
        !($alreadyOutput -contains 'AETHER INCOMPLETE UPGRADE ALREADY RESTORED; RESTART SETUP') -or
        ($alreadyOutput -contains 'AETHER INCOMPLETE UPGRADE RESTORED; RESTART SETUP')) {
        throw 'RollbackVerified recovery did not remain an idempotent AlreadyRestored state.'
    }

    $historicalSource = $HistoricalRelease
    $historicalProgramManifest = Join-Path $historicalSource 'Aether\program-files-manifest.json'
    $historicalComponentManifest = Join-Path $historicalSource 'Aether\component-manifest.json'
    if (!(Test-Path -LiteralPath $historicalProgramManifest -PathType Leaf) -or
        !(Test-Path -LiteralPath $historicalComponentManifest -PathType Leaf) -or
        (Get-Hash $historicalComponentManifest) -cne 'bdc520328777d99663ad36365ddfc94fd4d1766258f323e98a06a194692635aa') {
        throw 'The verified pre-service 0.8 historical release fixture is missing or has changed.'
    }
    $historicalApp = Join-Path $root 'historical\app'
    $historicalData = Join-Path $root 'historical\data'
    $historicalServiceState = Join-Path $root 'historical\service.json'
    New-Item -ItemType Directory -Path $historicalApp,$historicalData -Force | Out-Null
    $historicalProgram = Get-Content -LiteralPath $historicalProgramManifest -Raw | ConvertFrom-Json
    foreach ($entry in @($historicalProgram.files | Where-Object { $_.required })) {
        $relative = ([string]$entry.path).Replace('/', '\')
        $target = Join-Path $historicalApp $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $historicalSource $relative) -Destination $target
    }
    $historicalComponents = Get-Content -LiteralPath $historicalComponentManifest -Raw | ConvertFrom-Json
    foreach ($entry in @($historicalComponents.components | Where-Object {
        $_.required -and $_.sourceType -eq 'AppRelative'
    })) {
        $relative = ([string]$entry.source).Replace('/', '\')
        $target = Join-Path $historicalApp $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        $source = Join-Path $historicalSource $relative
        if (!(Test-Path -LiteralPath $source -PathType Leaf) -and
            $entry.componentId -eq 'llama-cpp-runtime-manifest') {
            $source = Join-Path $env:LOCALAPPDATA 'AETHER\LocalAI.Acceptance\llama-cpp-b12631-cuda13.5-f7a6ce42\runtime-manifest.json'
        }
        if (!(Test-Path -LiteralPath $source -PathType Leaf) -or
            (Get-Hash $source) -ne [string]$entry.sha256) {
            throw "Historical fixture component is missing or does not match its pin: $($entry.componentId)"
        }
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
    Copy-Item -LiteralPath $historicalProgramManifest -Destination (Join-Path $historicalApp 'Aether\program-files-manifest.json') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\build\aether-install.id') -Destination (Join-Path $historicalApp 'aether-install.id') -Force
    Set-Content -LiteralPath (Join-Path $historicalData 'settings.json') -Value '{"ConfigurationSchemaVersion":1}' -Encoding UTF8
    [ordered]@{
        Name = 'AetherMaintenanceService'
        PathName = '"' + (Join-Path $historicalApp 'AetherMaintenanceService\AetherMaintenanceService.exe') + '"'
        State = 'Stopped'
    } | ConvertTo-Json | Set-Content -LiteralPath $historicalServiceState -Encoding UTF8
    $newHistoricalManifest = Join-Path $root 'historical\new-program-files-manifest.json'
    $runtimeManifest = Join-Path $historicalApp 'Nemotron\runtime-manifest.json'
    $historicalProgram.files += [pscustomobject]@{
        path = 'Nemotron/runtime-manifest.json'
        length = (Get-Item -LiteralPath $runtimeManifest).Length
        sha256 = Get-Hash $runtimeManifest
        required = $true
        componentId = 'llama-cpp-runtime-manifest'
    }
    $historicalProgram | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $newHistoricalManifest -Encoding UTF8
    $historicalOutput = @(& $script -Action Backup -InstallDirectory $historicalApp -DataDirectory $historicalData `
        -NewProgramManifestPath $newHistoricalManifest)
    $historicalPathLine = @($historicalOutput | Where-Object { $_ -like 'AETHER_PROGRAM_ROLLBACK_PATH=*' })
    if ($historicalPathLine.Count -ne 1) { throw 'Historical rollback fixture did not produce exactly one transaction.' }
    $historicalRollback = $historicalPathLine[0].Substring('AETHER_PROGRAM_ROLLBACK_PATH='.Length)
    $historicalRollbackManifestPath = Join-Path $historicalRollback 'rollback-manifest.json'
    $originalRollbackManifest = [IO.File]::ReadAllBytes($historicalRollbackManifestPath)
    $historicalRollbackManifest = Get-Content -LiteralPath $historicalRollbackManifestPath -Raw | ConvertFrom-Json
    $historicalArguments = @{
        Action = 'RecoverIncomplete'
        InstallDirectory = $historicalApp
        DataDirectory = $historicalData
        ValidationRoot = $root
        MaintenanceServiceStatePath = $historicalServiceState
    }

    $stagedFile = Join-Path $historicalRollback 'program\Nemotron\candidate-lock.json'
    $stagedFileBytes = [IO.File]::ReadAllBytes($stagedFile)
    [IO.File]::WriteAllText($stagedFile, 'corrupt')
    $rejected = $false
    try { & $script @historicalArguments | Out-Null } catch { $rejected = $_.Exception.Message -like '*Programmdatei ist beschädigt*' }
    if (!$rejected) { throw 'Historical rollback accepted a changed staged file hash.' }
    [IO.File]::WriteAllBytes($stagedFile, $stagedFileBytes)

    $historicalRollbackManifest.previousProductVersion = '0.8.0-beta.1+wrong'
    $historicalRollbackManifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $historicalRollbackManifestPath -Encoding UTF8
    $rejected = $false
    try { & $script @historicalArguments | Out-Null } catch { $rejected = $_.Exception.Message -like '*Programmversion*' }
    if (!$rejected) { throw 'Historical rollback accepted an inconsistent product version.' }
    [IO.File]::WriteAllBytes($historicalRollbackManifestPath, $originalRollbackManifest)

    $restoredSettings = Join-Path $historicalData 'settings.json'
    $restoredSettingsBytes = [IO.File]::ReadAllBytes($restoredSettings)
    [IO.File]::WriteAllText($restoredSettings, '{"changed":true}')
    $rejected = $false
    try { & $script @historicalArguments | Out-Null } catch { $rejected = $_.Exception.Message -like '*Einstellungen stimmen nach dem Restore nicht*' }
    if (!$rejected) { throw 'Resumed recovery accepted changed already-restored settings.' }
    [IO.File]::WriteAllBytes($restoredSettings, $restoredSettingsBytes)

    $stagedComponent = Join-Path $historicalRollback 'program\Aether\component-manifest.json'
    $stagedComponentBytes = [IO.File]::ReadAllBytes($stagedComponent)
    [IO.File]::WriteAllText($stagedComponent, '{"schemaVersion":1,"components":[]}')
    $historicalRollbackManifest = Get-Content -LiteralPath $historicalRollbackManifestPath -Raw | ConvertFrom-Json
    $componentEntry = @($historicalRollbackManifest.programFiles | Where-Object path -eq 'Aether/component-manifest.json')
    if ($componentEntry.Count -ne 1) { throw 'Historical component fixture entry is missing.' }
    $componentEntry[0].length = (Get-Item -LiteralPath $stagedComponent).Length
    $componentEntry[0].sha256 = Get-Hash $stagedComponent
    $historicalRollbackManifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $historicalRollbackManifestPath -Encoding UTF8
    $rejected = $false
    $failure = ''
    try { & $script @historicalArguments | Out-Null } catch {
        $failure = $_.Exception.Message
        $rejected = $failure -like '*Komponentenmanifest*'
    }
    if (!$rejected) { throw "Historical damaged-component rejection was not established: $failure" }
    [IO.File]::WriteAllBytes($stagedComponent, $stagedComponentBytes)
    [IO.File]::WriteAllBytes($historicalRollbackManifestPath, $originalRollbackManifest)

    $historicalRecovery = @(& $script @historicalArguments)
    $historicalState = Get-Content -LiteralPath (Join-Path $historicalRollback 'state.json') -Raw | ConvertFrom-Json
    $serviceState = Get-Content -LiteralPath $historicalServiceState -Raw | ConvertFrom-Json
    if ($historicalState.status -ne 'RollbackVerified' -or $serviceState.State -ne 'Stopped' -or
        !($historicalRecovery -contains 'AETHER HISTORICAL PRE-SERVICE RESTORED; MAINTENANCE SERVICE LEFT STOPPED')) {
        throw 'Verified historical recovery did not leave the registered service stopped.'
    }

    $missingServiceFixture = New-Fixture 'current-missing-service'
    $missingComponentPath = Join-Path $missingServiceFixture.app 'Aether\component-manifest.json'
    $missingProgramPath = Join-Path $missingServiceFixture.app 'Aether\program-files-manifest.json'
    $missingComponent = Get-Content -LiteralPath $missingComponentPath -Raw | ConvertFrom-Json
    $missingComponent.components = @()
    $missingComponent | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $missingComponentPath -Encoding UTF8
    $missingProgram = Get-Content -LiteralPath $missingProgramPath -Raw | ConvertFrom-Json
    $missingProgram.componentManifestSha256 = Get-Hash $missingComponentPath
    $missingProgram | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $missingProgramPath -Encoding UTF8
    $missingRollback = Start-Upgrade $missingServiceFixture
    $missingServiceState = Join-Path $root 'current-missing-service\service.json'
    [ordered]@{
        Name = 'AetherMaintenanceService'
        PathName = '"' + (Join-Path $missingServiceFixture.app 'AetherMaintenanceService\AetherMaintenanceService.exe') + '"'
        State = 'Stopped'
    } | ConvertTo-Json | Set-Content -LiteralPath $missingServiceState -Encoding UTF8
    $rejected = $false
    try {
        & $script -Action Restore -RollbackDirectory $missingRollback.path -InstallDirectory $missingServiceFixture.app `
            -DataDirectory $missingServiceFixture.data -ValidationRoot $root `
            -MaintenanceServiceStatePath $missingServiceState | Out-Null
    } catch { $rejected = $_.Exception.Message -like '*Komponentenvertrag fehlt oder ist mehrdeutig*' }
    if (!$rejected) { throw 'Current rollback without its maintenance-service component was accepted.' }

    $currentFixture = New-Fixture 'current-service-recovery'
    $currentRollback = Start-Upgrade $currentFixture
    $currentServiceState = Join-Path $root 'current-service-recovery\service.json'
    [ordered]@{
        Name = 'AetherMaintenanceService'
        PathName = '"' + (Join-Path $currentFixture.app 'AetherMaintenanceService\AetherMaintenanceService.exe') + '"'
        State = 'Stopped'
    } | ConvertTo-Json | Set-Content -LiteralPath $currentServiceState -Encoding UTF8
    & $script -Action Restore -RollbackDirectory $currentRollback.path -InstallDirectory $currentFixture.app `
        -DataDirectory $currentFixture.data -ValidationRoot $root -MaintenanceServiceStatePath $currentServiceState | Out-Null
    if ((Get-Content -LiteralPath $currentServiceState -Raw | ConvertFrom-Json).State -ne 'Running') {
        throw 'Current rollback failed to configure its valid maintenance-service payload.'
    }
    'PASS: historical pre-service recovery, staged hash/version/component rejection, and current missing-service rejection.'

    $successFixture = New-Fixture 'successful-upgrade'
    $success = Start-Upgrade $successFixture
    $successResult = Join-Path $success.path 'startup-health.json'
    [ordered]@{
        schemaVersion = 1
        rollbackId = $success.id
        nonce = $success.nonce
        success = $true
        reason = 'Injected deterministic fixture success.'
        productVersion = $successFixture.productVersion
        fileVersion = $successFixture.fileVersion
        completedAtUtc = [DateTimeOffset]::UtcNow.AddSeconds(2).ToString('o')
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $successResult -Encoding UTF8
    & $script -Action VerifyUpgrade -InstallDirectory $successFixture.app -DataDirectory $successFixture.data `
        -RollbackDirectory $success.path -StartProbeResultPath $successResult `
        -ExpectedProductVersion $successFixture.productVersion -ExpectedFileVersion $successFixture.fileVersion | Out-Null
    & $script -Action CommitUpgrade -InstallDirectory $successFixture.app -DataDirectory $successFixture.data `
        -RollbackDirectory $success.path | Out-Null
    $committed = Get-Content -LiteralPath (Join-Path $success.path 'state.json') -Raw | ConvertFrom-Json
    if ($committed.status -ne 'Committed' -or
        (Get-Content -LiteralPath (Join-Path $successFixture.app 'rollback-probe.txt') -Raw).Trim() -ne 'new-payload') {
        throw 'Successful upgrade was not committed after its health gate.'
    }
    for ($index = 0; $index -lt 3; $index++) {
        $next = Start-Upgrade $successFixture
        $nextResult = Join-Path $next.path 'startup-health.json'
        [ordered]@{
            schemaVersion = 1
            rollbackId = $next.id
            nonce = $next.nonce
            success = $true
            reason = 'Injected deterministic fixture success.'
            productVersion = $successFixture.productVersion
            fileVersion = $successFixture.fileVersion
            completedAtUtc = [DateTimeOffset]::UtcNow.AddSeconds(2).ToString('o')
        } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $nextResult -Encoding UTF8
        & $script -Action VerifyUpgrade -InstallDirectory $successFixture.app -DataDirectory $successFixture.data `
            -RollbackDirectory $next.path -StartProbeResultPath $nextResult `
            -ExpectedProductVersion $successFixture.productVersion -ExpectedFileVersion $successFixture.fileVersion | Out-Null
        & $script -Action CommitUpgrade -InstallDirectory $successFixture.app -DataDirectory $successFixture.data `
            -RollbackDirectory $next.path | Out-Null
    }
    $store = Join-Path (Split-Path $successFixture.data -Parent) '.AetherUpdateRollback'
    $retained = @(Get-ChildItem -LiteralPath $store -Directory | Where-Object {
        $state = Get-Content -LiteralPath (Join-Path $_.FullName 'state.json') -Raw | ConvertFrom-Json
        $state.status -in @('Committed','RollbackVerified')
    })
    if ($retained.Count -ne 3) { throw "Rollback retention retained $($retained.Count) terminal records instead of three." }
    'PASS: staged hashes, failed-health rollback, modified-file conflict, unknown-file preservation, concurrency exclusion, interrupted recovery, idempotent restore, successful commit, and bounded retention.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
