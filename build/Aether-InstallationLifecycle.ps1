[CmdletBinding()]
param(
    [ValidateSet('Inspect','Backup','Restore','RecoverIncomplete','VerifyUpgrade','CommitUpgrade',
        'StopMaintenanceService','ConfigureMaintenanceService','CleanAether')]
    [string]$Action = 'Inspect',
    [string]$InstallDirectory = '',
    [string]$DataDirectory = '',
    [string]$LocalAiDirectory = '',
    [string]$ValidationRoot = '',
    [string]$RollbackDirectory = '',
    [string]$NewProgramManifestPath = '',
    [string]$StartProbeResultPath = '',
    [string]$ResultDirectory = '',
    [string]$ResultPath = '',
    [string]$ProbeNonce = '',
    [string]$ExpectedProductVersion = '',
    [string]$ExpectedFileVersion = '',
    [string]$MaintenanceServiceStatePath = ''
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$utilityModule = Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1'
if (!(Test-Path -LiteralPath $utilityModule -PathType Leaf)) {
    throw "Windows-PowerShell-Utility-Modul fehlt: $utilityModule"
}
Import-Module -Name $utilityModule -ErrorAction Stop
$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
$script:LifecycleStartedAtUtc = [DateTimeOffset]::UtcNow
$script:LifecycleRunId = [guid]::NewGuid().ToString('N')
$script:LifecycleRollbackDirectory = ''
$script:LifecycleRecoveryOutcome = ''
$script:MaintenanceServiceConfigurationDiagnostic = $null

function FullPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Pfad fehlt.' }
    return [IO.Path]::GetFullPath($Path).TrimEnd('\')
}

function Assert-Dedicated([string]$Path, [string]$Marker = '') {
    $resolved = FullPath $Path
    if (![IO.Path]::IsPathRooted($resolved) -or
        $resolved -eq [IO.Path]::GetPathRoot($resolved).TrimEnd('\')) {
        throw "Unsicheres Verzeichnis: $resolved"
    }
    foreach ($protected in @($env:USERPROFILE, $env:LOCALAPPDATA, $env:APPDATA, $env:ProgramFiles,
        ${env:ProgramFiles(x86)}, $env:windir, [IO.Path]::GetTempPath())) {
        if ($protected -and ($resolved.Equals((FullPath $protected), [StringComparison]::OrdinalIgnoreCase) -or
            $protected.StartsWith($resolved + '\', [StringComparison]::OrdinalIgnoreCase))) {
            throw "Geschütztes oder freigegebenes Verzeichnis: $resolved"
        }
    }
    if (Test-Path -LiteralPath $resolved) {
        $item = Get-Item -LiteralPath $resolved -Force
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Verzeichnis ist kein regulärer Ordner: $resolved"
        }
        if ($Marker) {
            $markerPath = Join-Path $resolved $Marker
            if (!(Test-Path -LiteralPath $markerPath -PathType Leaf) -or
                (Get-Content -LiteralPath $markerPath -Raw).Trim() -ne
                    'AETHER-7B0C30A1-7DB4-45B7-A872-F94664465F40') {
                throw "Ungültiger AETHER-Herkunftsnachweis in: $resolved"
            }
        }
    }
    return $resolved
}

function Assert-NoLinks([string]$Directory) {
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Verknüpfte Bereinigungsziele werden nicht verfolgt: $($item.FullName)"
        }
        if ($item.PSIsContainer) { Assert-NoLinks $item.FullName }
    }
}

function Assert-NoPathAncestorLinks([string]$Path) {
    $current = FullPath $Path
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "AETHER-Pfad enthält einen Reparse-Point: $current"
            }
        }
        $parent = Split-Path $current -Parent
        if (!$parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Replace-FileAtomically([string]$Temporary, [string]$Target) {
    $backup = $Target + '.aether-replaced-' + [guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::Replace($Temporary, $Target, $backup)
    Remove-Item -LiteralPath $backup -Force
}

function Write-AtomicText([string]$Path, [string]$Text) {
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary, $Text, $utf8)
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        Replace-FileAtomically $temporary $Path
    } else {
        [IO.File]::Move($temporary, $Path)
    }
}

function Write-State([string]$Directory, [string]$Status, [string]$ErrorText = '') {
    $path = Join-Path $Directory 'state.json'
    $state = [ordered]@{
        schemaVersion = 1
        rollbackId = [IO.Path]::GetFileName($Directory)
        status = $Status
        updatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        lastError = $ErrorText
    }
    $auditPath = Join-Path (Split-Path $Directory -Parent) 'audit.jsonl'
    $auditLine = $state | ConvertTo-Json -Compress -Depth 6
    if ((Test-Path -LiteralPath $auditPath -PathType Leaf) -and (Get-Item -LiteralPath $auditPath).Length -gt 1MB) {
        $tail = @(Get-Content -LiteralPath $auditPath -Tail 199)
        Write-AtomicText $auditPath (($tail + $auditLine) -join [Environment]::NewLine)
    } else {
        Add-Content -LiteralPath $auditPath -Value $auditLine -Encoding UTF8
    }
    Write-AtomicText $path ($state | ConvertTo-Json -Depth 6)
}

function Write-LifecycleResult(
    [string]$Status,
    [int]$ExitCode,
    [string]$ErrorText = '',
    [System.Management.Automation.ErrorRecord]$FailureRecord = $null
) {
    $rollback = if ($script:LifecycleRollbackDirectory) {
        $script:LifecycleRollbackDirectory
    } elseif ($RollbackDirectory) {
        FullPath $RollbackDirectory
    } else {
        ''
    }
    $rollbackState = 'None'
    $rollbackId = ''
    if ($rollback -and (Test-Path -LiteralPath $rollback -PathType Container)) {
        $rollbackId = Split-Path $rollback -Leaf
        $statePath = Join-Path $rollback 'state.json'
        if (Test-Path -LiteralPath $statePath -PathType Leaf) {
            $rollbackState = [string](Get-Content -LiteralPath $statePath -Raw |
                ConvertFrom-Json -ErrorAction Stop).status
        }
    }
    $activationState = switch ($Action) {
        'Backup' { 'NotActivated' }
        'RecoverIncomplete' {
            if ($script:LifecycleRecoveryOutcome -eq 'Restored') { 'RolledBack' }
            elseif ($script:LifecycleRecoveryOutcome -eq 'AlreadyRestored') { 'AlreadyRolledBack' }
            else { 'NoPendingUpgrade' }
        }
        'VerifyUpgrade' {
            if ($Status -eq 'Succeeded') { 'Verified' }
            elseif ($rollbackState -eq 'RollbackVerified') { 'RolledBack' }
            else { 'ActivatedUnverified' }
        }
        'CommitUpgrade' {
            if ($Status -eq 'Succeeded') { 'Committed' } else { 'ActivatedUncommitted' }
        }
        'Restore' {
            if ($Status -eq 'Succeeded') { 'RolledBack' } else { 'RollbackRequired' }
        }
        default { 'NotApplicable' }
    }
    $result = [ordered]@{
        schemaVersion = 1
        runId = $script:LifecycleRunId
        action = $Action
        status = $Status
        exitCode = $ExitCode
        startedAtUtc = $script:LifecycleStartedAtUtc.ToString('o')
        completedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        installDirectory = if ($InstallDirectory) { $InstallDirectory } else { '' }
        dataDirectory = if ($DataDirectory) { $DataDirectory } else { '' }
        rollbackDirectory = $rollback
        rollbackId = $rollbackId
        rollbackState = $rollbackState
        activationState = $activationState
        recoveryOutcome = $script:LifecycleRecoveryOutcome
        maintenanceServiceConfigurationDiagnostic =
            $script:MaintenanceServiceConfigurationDiagnostic
        error = $ErrorText
        errorType = if ($FailureRecord) { $FailureRecord.Exception.GetType().FullName } else { '' }
        errorId = if ($FailureRecord) { $FailureRecord.FullyQualifiedErrorId } else { '' }
        scriptStackTrace = if ($FailureRecord) { $FailureRecord.ScriptStackTrace } else { '' }
    }
    $json = $result | ConvertTo-Json -Depth 6
    $persistentPath = ''
    if ($ResultDirectory) {
        $directory = FullPath $ResultDirectory
        Assert-NoPathAncestorLinks $directory
        if (!(Test-Path -LiteralPath $directory -PathType Container)) {
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
        }
        $directoryItem = Get-Item -LiteralPath $directory -Force
        if (($directoryItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            !$directoryItem.PSIsContainer) {
            throw 'Lifecycle-Ergebnisordner ist kein sicherer regulärer Ordner.'
        }
        $persistentPath = Join-Path $directory ('aether-lifecycle-' + $script:LifecycleRunId + '.json')
        Write-AtomicText $persistentPath $json
        $oldResults = @(Get-ChildItem -LiteralPath $directory -File -Filter 'aether-lifecycle-*.json' |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 40)
        foreach ($oldResult in $oldResults) {
            Remove-Item -LiteralPath $oldResult.FullName -Force
        }
    }
    if ($ResultPath) {
        Write-AtomicText (FullPath $ResultPath) $json
    }
    return $persistentPath
}

function Enter-LifecycleLock([string]$Store) {
    New-Item -ItemType Directory -Path $Store -Force | Out-Null
    $Store = Assert-Dedicated $Store
    Assert-NoLinks $Store
    $marker = Join-Path $Store '.aether-rollback-store.id'
    if (Test-Path -LiteralPath $marker -PathType Leaf) {
        if ((Get-Content -LiteralPath $marker -Raw).Trim() -ne 'AETHER-ROLLBACK-STORE-1') {
            throw 'Der AETHER-Rollback-Speicher besitzt keinen gültigen Herkunftsnachweis.'
        }
    } else {
        Set-Content -LiteralPath $marker -Value 'AETHER-ROLLBACK-STORE-1' -Encoding ASCII
    }
    try {
        return [IO.File]::Open((Join-Path $Store '.lifecycle.lock'),
            [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        throw 'Ein anderer AETHER-Setup- oder Rollbackvorgang ist aktiv.'
    }
}

function Get-RollbackStore([string]$DataPath) {
    return Join-Path (Split-Path (FullPath $DataPath) -Parent) '.AetherUpdateRollback'
}

function Assert-InstallIdentity([string]$Path, [switch]$AllowPartial) {
    if ($Path.StartsWith('\\') -or $Path.StartsWith('//') -or
        $Path -match '(^|[\\/])\.\.?([\\/]|$)') {
        throw 'UNC-Pfade und Installationspfade mit Traversal werden nicht akzeptiert.'
    }
    $install = Assert-Dedicated $Path
    Assert-NoPathAncestorLinks $install
    Assert-NoLinks $install
    $driveRoot = [IO.Path]::GetPathRoot($install)
    if ([IO.DriveInfo]::new($driveRoot).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'AETHER-Programmdateien müssen auf einem lokalen festen Datenträger liegen.'
    }
    $markerPath = Join-Path $install 'aether-install.id'
    if (Test-Path -LiteralPath $markerPath -PathType Leaf) {
        if ((Get-Content -LiteralPath $markerPath -Raw).Trim() -ne
            'AETHER-7B0C30A1-7DB4-45B7-A872-F94664465F40') {
            throw 'Der Installationsordner besitzt einen fremden AETHER-Herkunftsnachweis.'
        }
    } elseif (!$AllowPartial) {
        throw 'Der AETHER-Installationsnachweis fehlt.'
    }
    $exe = Join-Path $install 'SystemCockpit.exe'
    $dll = Join-Path $install 'SystemCockpit.dll'
    if ((Test-Path -LiteralPath $exe -PathType Leaf) -and (Test-Path -LiteralPath $dll -PathType Leaf)) {
        $exeInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
        $dllInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll)
        if (($exeInfo.ProductName -and $exeInfo.ProductName -ne 'AETHER System Control') -or
            ($dllInfo.ProductName -and $dllInfo.ProductName -ne 'AETHER System Control') -or
            ($exeInfo.CompanyName -and $exeInfo.CompanyName -ne 'Olaf Weins') -or
            ($dllInfo.CompanyName -and $dllInfo.CompanyName -ne 'Olaf Weins')) {
            throw 'Die vorhandenen Programmdateien gehören nicht zur AETHER-Installation.'
        }
        if (!$AllowPartial -and
            ($exeInfo.ProductName -ne 'AETHER System Control' -or
             $dllInfo.ProductName -ne 'AETHER System Control' -or
             $exeInfo.CompanyName -ne 'Olaf Weins' -or $dllInfo.CompanyName -ne 'Olaf Weins')) {
            throw 'Die AETHER-Produktidentität der ausführbaren Dateien konnte nicht bestätigt werden.'
        }
        return [ordered]@{
            path = $install
            productVersion = [string]$exeInfo.ProductVersion
            fileVersion = [string]$exeInfo.FileVersion
        }
    }
    if (!$AllowPartial) { throw 'AETHER-SystemCockpit.exe oder SystemCockpit.dll fehlt.' }
    return [ordered]@{ path = $install; productVersion = ''; fileVersion = '' }
}

function Read-ProgramManifest([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Paketmanifest fehlt: $Path" }
    if ((Get-Item -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Das AETHER-Programmdatei-Manifest darf kein Reparse-Point sein.'
    }
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -gt 8MB) { throw 'Das Programmdatei-Manifest überschreitet das Größenlimit.' }
    $manifest = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -ErrorAction Stop
    if ([int]$manifest.schemaVersion -ne 1 -or
        [string]$manifest.productId -ne '7B0C30A1-7DB4-45B7-A872-F94664465F40' -or
        !$manifest.productVersion -or !$manifest.fileVersion -or
        [string]$manifest.componentManifestSha256 -notmatch '^[0-9a-f]{64}$' -or
        @($manifest.files).Count -lt 2 -or @($manifest.files).Count -gt 15000) {
        throw 'Das AETHER-Programmdatei-Manifest ist ungültig.'
    }
    $seen = @{}
    foreach ($entry in @($manifest.files)) {
        $relative = [string]$entry.path
        if (!$relative -or $relative.Contains(':') -or $relative.Contains('\') -or
            $relative.StartsWith('/') -or $relative -match '(^|/)\.\.?(/|$)' -or
            $relative -match '//|/$|[<>:"|?*]' -or
            [long]$entry.length -lt 0 -or [string]$entry.sha256 -notmatch '^[0-9a-f]{64}$') {
            throw "Ungültiger AETHER-Programmdatei-Eintrag: $relative"
        }
        $key = $relative.Replace('/', '\').ToLowerInvariant()
        if ($seen.ContainsKey($key)) { throw "Doppelter Pfad im Programmdatei-Manifest: $relative" }
        $seen[$key] = $true
    }
    if (!($manifest.files | Where-Object { $_.path -eq 'SystemCockpit.exe' }) -or
        !($manifest.files | Where-Object { $_.path -eq 'SystemCockpit.dll' })) {
        throw 'Das AETHER-Programmdatei-Manifest enthält die Startdateien nicht.'
    }
    return $manifest
}

function Resolve-ProgramPath([string]$Install, [string]$Relative) {
    $normalized = $Relative.Replace('/', '\')
    if (!$normalized -or [IO.Path]::IsPathRooted($normalized) -or
        $normalized -match '(^|\\)\.\.?($|\\)' -or $normalized.Contains(':')) {
        throw "Unsicherer relativer Programmdateipfad: $Relative"
    }
    $root = (FullPath $Install) + '\'
    $resolved = FullPath (Join-Path $Install $normalized)
    if (!$resolved.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Programmdatei liegt außerhalb des AETHER-Ordners: $Relative"
    }
    return $resolved
}

function Get-MaintenanceServiceRegistration {
    if ($ValidationRoot) {
        if (!$MaintenanceServiceStatePath) { return $null }
        $root = FullPath $ValidationRoot
        $statePath = FullPath $MaintenanceServiceStatePath
        if (!$statePath.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Isolierter Maintenance-Service-Zustand muss innerhalb des Lifecycle-Fixtures liegen.'
        }
        if (!(Test-Path -LiteralPath $statePath -PathType Leaf)) { return $null }
        return Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
    }
    return Get-CimInstance Win32_Service -Filter "Name='AetherMaintenanceService'" -ErrorAction Stop
}

function Write-MaintenanceServiceRegistration($Registration) {
    $statePath = FullPath $MaintenanceServiceStatePath
    $root = FullPath $ValidationRoot
    if (!$statePath.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Isolierter Maintenance-Service-Zustand muss innerhalb des Lifecycle-Fixtures liegen.'
    }
    Write-AtomicText $statePath ($Registration | ConvertTo-Json -Depth 6)
}

function Get-MaintenanceServiceExecutable {
    return Join-Path (FullPath $InstallDirectory) `
        'AetherMaintenanceService\AetherMaintenanceService.exe'
}

function Normalize-AetherMaintenanceServiceImagePath([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) {
        throw 'Maintenance-Service-ImagePath ist leer.'
    }
    $text = $Value.Trim()
    if ($text -match '[\x00-\x1f]') {
        throw 'Maintenance-Service-ImagePath enthält ein Steuerzeichen.'
    }

    if ($text.StartsWith('"')) {
        if ($text.Length -lt 3 -or !$text.EndsWith('"')) {
            throw 'Maintenance-Service-ImagePath enthält unvollständige Anführungszeichen.'
        }
        $executable = $text.Substring(1, $text.Length - 2).Trim()
        if ([string]::IsNullOrWhiteSpace($executable) -or $executable.Contains('"')) {
            throw 'Maintenance-Service-ImagePath enthält eine ungültige Commandline.'
        }
    } else {
        if ($text.Contains('"')) {
            throw 'Maintenance-Service-ImagePath enthält ungültige Anführungszeichen.'
        }
        $executable = $text
    }

    if (![IO.Path]::IsPathRooted($executable)) {
        throw 'Maintenance-Service-ImagePath ist kein absoluter ausführbarer Pfad.'
    }
    if (![string]::Equals([IO.Path]::GetExtension($executable), '.exe',
        [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Maintenance-Service-ImagePath enthält keine reine .exe-Datei.'
    }
    $canonical = [IO.Path]::GetFullPath($executable)
    if (![string]::Equals([IO.Path]::GetExtension($canonical), '.exe',
        [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Maintenance-Service-ImagePath wurde nicht kanonisch auf eine .exe-Datei aufgelöst.'
    }
    return $canonical
}

function Assert-MaintenanceServiceOwnership($Registration) {
    $expectedExecutable = FullPath (Get-MaintenanceServiceExecutable)
    $expectedCommand = '"' + $expectedExecutable + '"'
    $normalizedExpected = Normalize-AetherMaintenanceServiceImagePath $expectedCommand
    $normalizedActual = Normalize-AetherMaintenanceServiceImagePath ([string]$Registration.PathName)
    if (![string]::Equals($normalizedActual, $normalizedExpected,
        [StringComparison]::OrdinalIgnoreCase)) {
        throw "Der registrierte AETHER Maintenance Service gehört nicht exakt zu diesem Installationspfad. " +
            "Expected=$normalizedExpected; Actual=$normalizedActual"
    }
}

function Assert-MaintenanceServicePayload {
    $install = Assert-Dedicated $InstallDirectory 'aether-install.id'
    $programManifestPath = Join-Path $install 'Aether\program-files-manifest.json'
    $programManifest = Read-ProgramManifest $programManifestPath
    $componentManifestPath = Join-Path $install 'Aether\component-manifest.json'
    if (!(Test-Path -LiteralPath $componentManifestPath -PathType Leaf)) {
        throw 'AETHER-Komponentenmanifest fehlt vor dem Maintenance-Service-Start.'
    }
    if ((Get-Sha256 $componentManifestPath) -ne [string]$programManifest.componentManifestSha256) {
        throw 'AETHER-Komponentenmanifest stimmt nicht mit dem Programmdateimanifest überein.'
    }
    $componentManifest = Get-Content -LiteralPath $componentManifestPath -Raw |
        ConvertFrom-Json -ErrorAction Stop
    $serviceComponent = @($componentManifest.components | Where-Object {
        $_.componentId -eq 'aether-maintenance-service'
    })
    if ($serviceComponent.Count -ne 1 -or
        $serviceComponent[0].source -ne 'AetherMaintenanceService/AetherMaintenanceService.exe' -or
        !$serviceComponent[0].required -or
        [string]$serviceComponent[0].serviceName -ne 'AetherMaintenanceService' -or
        [int]$serviceComponent[0].protocolVersion -ne 1) {
        throw 'Maintenance-Service-Komponentenvertrag fehlt oder ist mehrdeutig.'
    }
    $entries = @($programManifest.files | Where-Object {
        $_.componentId -eq 'aether-maintenance-service'
    })
    if (!$entries.Count -or !($entries | Where-Object {
        $_.path -eq 'AetherMaintenanceService/AetherMaintenanceService.exe' -and $_.required
    }) -or !($entries | Where-Object {
        $_.path -eq 'AetherMaintenanceService/AetherMaintenanceService.dll' -and $_.required
    })) {
        throw 'Maintenance-Service-Dateien fehlen im gehashten Programmdateimanifest.'
    }
    $expectedPaths = @{}
    foreach ($entry in $entries) {
        $path = Resolve-ProgramPath $install ([string]$entry.path)
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-Item -LiteralPath $path).Length -ne [long]$entry.length -or
            (Get-Sha256 $path) -ne [string]$entry.sha256) {
            throw "Maintenance-Service-Datei stimmt nicht mit dem Programmdateimanifest überein: $($entry.path)"
        }
        $expectedPaths[[string]$entry.path.Replace('/', '\').ToLowerInvariant()] = $true
    }
    $serviceRoot = Join-Path $install 'AetherMaintenanceService'
    $actualPaths = @(Get-ChildItem -LiteralPath $serviceRoot -File -Recurse -Force | ForEach-Object {
        $_.FullName.Substring($install.Length).TrimStart('\').ToLowerInvariant()
    })
    if ($actualPaths.Count -ne $expectedPaths.Count -or
        @($actualPaths | Where-Object { !$expectedPaths.ContainsKey($_) }).Count) {
        throw 'Maintenance-Service-Verzeichnis enthält unmanifestierte oder fehlende Dateien.'
    }
    $executable = Get-MaintenanceServiceExecutable
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
    if (!$ValidationRoot -and ($version.ProductName -ne 'AETHER Maintenance Service' -or
        $version.CompanyName -ne 'Olaf Weins')) {
        throw 'Maintenance-Service-Programmidentität stimmt nicht mit dem AETHER-Vertrag überein.'
    }
    return $executable
}

function Test-HistoricalPreServiceRecovery($RollbackManifest, $RestoredIdentity) {
    $componentPath = Join-Path $RestoredIdentity.path 'Aether\component-manifest.json'
    if ([string]$RollbackManifest.previousProductVersion -cne
            '0.8.0-beta.1+ce4b2fca5283d3288c65ccb9d032166983cf9030' -or
        [string]$RollbackManifest.previousFileVersion -cne '0.8.0.1' -or
        [string]$RestoredIdentity.productVersion -cne [string]$RollbackManifest.previousProductVersion -or
        [string]$RestoredIdentity.fileVersion -cne [string]$RollbackManifest.previousFileVersion -or
        !(Test-Path -LiteralPath $componentPath -PathType Leaf) -or
        (Get-Sha256 $componentPath) -cne 'bdc520328777d99663ad36365ddfc94fd4d1766258f323e98a06a194692635aa') {
        return $false
    }

    $programPath = Join-Path $RestoredIdentity.path 'Aether\program-files-manifest.json'
    if ((Get-Sha256 $programPath) -cne [string]$RollbackManifest.previousProgramManifestSha256) {
        throw 'Historisches Programmdateimanifest stimmt nicht mit dem Rollback überein.'
    }
    $program = Read-ProgramManifest $programPath
    $component = Get-Content -LiteralPath $componentPath -Raw | ConvertFrom-Json -ErrorAction Stop
    if ([string]$program.productVersion -cne '0.8.0-beta.1' -or
        [string]$program.fileVersion -cne '0.8.0.1' -or
        [string]$program.architecture -cne 'win-x64' -or
        [string]$program.componentManifestSha256 -cne (Get-Sha256 $componentPath) -or
        [int]$component.schemaVersion -ne 1 -or
        [string]$component.productVersion -cne '0.8.0-beta.1' -or
        @($component.components | Where-Object { $_.componentId -eq 'aether-maintenance-service' }).Count -ne 0 -or
        @($program.files | Where-Object { $_.componentId -eq 'aether-maintenance-service' }).Count -ne 0) {
        throw 'Historischer Vor-Service-Komponentenvertrag ist inkonsistent.'
    }
    if ((Get-Sha256 (Join-Path $RestoredIdentity.path 'SystemCockpit.exe')) -cne
            '39350fd50ab8548cd0903721da5b1a9b02d96dd7301a70cd03440bf5c794d1cf' -or
        (Get-Sha256 (Join-Path $RestoredIdentity.path 'SystemCockpit.dll')) -cne
            '7ebb8e4353344681dc5c8a1a2e2184ca7c89302f21b91f6b4e4b97e5065d4329') {
        throw 'Historische AETHER-Programmidentität stimmt nicht mit dem bekannten Vor-Service-Stand überein.'
    }
    foreach ($entry in @($program.files | Where-Object { $_.required })) {
        $path = Resolve-ProgramPath $RestoredIdentity.path ([string]$entry.path)
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-Item -LiteralPath $path).Length -ne [long]$entry.length -or
            (Get-Sha256 $path) -ne [string]$entry.sha256) {
            throw "Historische AETHER-Programmdatei ist beschädigt: $($entry.path)"
        }
    }
    foreach ($entry in @($component.components | Where-Object {
        $_.required -and $_.sourceType -eq 'AppRelative'
    })) {
        $path = Resolve-ProgramPath $RestoredIdentity.path ([string]$entry.source)
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            ($null -ne $entry.byteLength -and (Get-Item -LiteralPath $path).Length -ne [long]$entry.byteLength) -or
            (Get-Sha256 $path) -ne [string]$entry.sha256) {
            throw "Historische AETHER-Komponente ist beschädigt: $($entry.componentId)"
        }
    }
    return $true
}

function Invoke-MaintenanceSc([string[]]$Arguments, [string]$Failure) {
    & (Join-Path $env:WINDIR 'System32\sc.exe') @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw $Failure }
}

function Stop-MaintenanceService {
    $registration = Get-MaintenanceServiceRegistration
    if (!$registration) { return }
    Assert-MaintenanceServiceOwnership $registration
    if ($ValidationRoot) {
        if ([string]$registration.State -ne 'Stopped') {
            $registration.State = 'Stopped'
            Write-MaintenanceServiceRegistration $registration
        }
        return
    }
    $service = Get-Service -Name 'AetherMaintenanceService' -ErrorAction Stop
    if ($service.Status.ToString() -ne 'Stopped') {
        Stop-Service -InputObject $service -ErrorAction Stop
        $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped,
            [TimeSpan]::FromSeconds(30))
    }
    $expectedExecutable = [IO.Path]::GetFullPath((Get-MaintenanceServiceExecutable))
    $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $stopDeadline) {
        $remaining = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
            $_.Path -and [IO.Path]::GetFullPath([string]$_.Path) -ieq $expectedExecutable
        })
        if (!$remaining.Count) { break }
        Start-Sleep -Milliseconds 250
    }
    $remaining = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and [IO.Path]::GetFullPath([string]$_.Path) -ieq $expectedExecutable
    })
    if ($remaining.Count) {
        throw "AETHER Maintenance Service-Prozess bleibt nach dem erwarteten Stopp aktiv: PID $($remaining.Id -join ',')"
    }
}

function Initialize-MaintenanceDataDirectory([string]$ProgramDataRoot, [string]$ServiceSid,
    [string]$OwnerSid = 'S-1-5-32-544') {
    $base = FullPath $ProgramDataRoot
    Assert-NoPathAncestorLinks $base
    $parent = Join-Path $base 'AetherCockpit'
    $directory = Join-Path $parent 'MaintenanceService'
    $trusted = @('S-1-5-18', 'S-1-5-32-544', $ServiceSid, $OwnerSid)
    $write = [Security.AccessControl.FileSystemRights]::Write -bor
        [Security.AccessControl.FileSystemRights]::Delete -bor
        [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
        [Security.AccessControl.FileSystemRights]::TakeOwnership
    $replaceChild = [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
        [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
        [Security.AccessControl.FileSystemRights]::TakeOwnership
    function Assert-MaintenanceDirectoryAcl([string]$Path, [int]$ForbiddenRights, [bool]$Private) {
        Assert-NoPathAncestorLinks $Path
        $acl = Get-Acl -LiteralPath $Path
        if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
            throw "Maintenance-Datenpfad hat einen nicht vertrauenswürdigen Eigentümer: $Path"
        }
        foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and
                !($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
                $rule.IdentityReference.Value -notin $trusted -and
                ($Private -or ($rule.FileSystemRights -band $ForbiddenRights))) {
                throw "Maintenance-Datenpfad hat unzulässigen Zugriff: $Path"
            }
        }
    }
    Assert-MaintenanceDirectoryAcl $base $replaceChild $false
    foreach ($path in @($parent, $directory)) {
        if (!(Test-Path -LiteralPath $path)) {
            $security = New-Object Security.AccessControl.DirectorySecurity
            $security.SetAccessRuleProtection($true, $false)
            $security.SetOwner((New-Object Security.Principal.SecurityIdentifier($OwnerSid)))
            foreach ($sid in @('S-1-5-18', 'S-1-5-32-544', $ServiceSid) | Select-Object -Unique) {
                $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
                    (New-Object Security.Principal.SecurityIdentifier($sid)), 'FullControl',
                    'ContainerInherit,ObjectInherit', 'None', 'Allow')))
            }
            if ($path -eq $parent) {
                $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
                    (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')),
                    'ReadAndExecute', 'None', 'None', 'Allow')))
            }
            $null = [IO.Directory]::CreateDirectory($path, $security)
        }
        Assert-MaintenanceDirectoryAcl $path $write ($path -eq $directory)
    }
}

function Configure-MaintenanceService {
    $executable = Assert-MaintenanceServicePayload
    $expectedCommand = '"' + (FullPath $executable) + '"'
    $registration = Get-MaintenanceServiceRegistration
    if ($registration) { Assert-MaintenanceServiceOwnership $registration }
    if ($ValidationRoot) {
        if (!$MaintenanceServiceStatePath) {
            throw 'Isolierte Service-Konfiguration benötigt einen expliziten Fixture-Zustandspfad.'
        }
        Write-MaintenanceServiceRegistration ([ordered]@{
            Name = 'AetherMaintenanceService'
            PathName = $expectedCommand
            StartName = 'NT SERVICE\AetherMaintenanceService'
            StartMode = 'Auto'
            Description = 'AETHER-owned, locally authenticated maintenance worker.'
            State = 'Running'
            ServiceSidType = 'Unrestricted'
            RecoveryPolicy = 'restart-once-60s-reset-24h'
        })
        return
    }

    $created = $false
    $verificationAttemptCount = 0
    $startServiceResult = 'notStarted'
    $waitForStatusResult = 'notStarted'
    $scmQueryError = ''
    $actualPid = $null
    $processPresent = $false
    try {
        if ($registration) {
            $service = Get-Service -Name 'AetherMaintenanceService' -ErrorAction Stop
            if ($service.Status.ToString() -ne 'Stopped') {
                Stop-Service -InputObject $service -ErrorAction Stop
                $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped,
                    [TimeSpan]::FromSeconds(30))
            }
        } else {
            Invoke-MaintenanceSc @('create','AetherMaintenanceService','binPath=',$expectedCommand,
                'start=','auto','obj=','NT SERVICE\AetherMaintenanceService','DisplayName=',
                'AETHER Maintenance Service') 'Maintenance-Service-Registrierung konnte nicht erstellt werden.'
            $created = $true
        }
        Invoke-MaintenanceSc @('config','AetherMaintenanceService','binPath=',$expectedCommand,
            'start=','auto','obj=','NT SERVICE\AetherMaintenanceService','DisplayName=',
            'AETHER Maintenance Service') 'Maintenance-Service-Konfiguration konnte nicht aktualisiert werden.'
        Invoke-MaintenanceSc @('sidtype','AetherMaintenanceService','unrestricted') `
            'Maintenance-Service-SID konnte nicht aktiviert werden.'
        $serviceSid = ([Security.Principal.NTAccount]'NT SERVICE\AetherMaintenanceService').
            Translate([Security.Principal.SecurityIdentifier]).Value
        Initialize-MaintenanceDataDirectory `
            ([Environment]::GetFolderPath('CommonApplicationData')) $serviceSid
        Invoke-MaintenanceSc @('description','AetherMaintenanceService',
            'AETHER-owned, locally authenticated maintenance worker.') `
            'Maintenance-Service-Beschreibung konnte nicht aktualisiert werden.'
        Invoke-MaintenanceSc @('failure','AetherMaintenanceService','reset=','86400',
            'actions=','restart/60000') 'Maintenance-Service-Recovery-Policy konnte nicht gesetzt werden.'
        Invoke-MaintenanceSc @('failureflag','AetherMaintenanceService','1') `
            'Maintenance-Service-Recovery-Flag konnte nicht aktiviert werden.'
        try {
            Start-Service -Name 'AetherMaintenanceService' -ErrorAction Stop
            $startServiceResult = 'succeeded'
        } catch {
            $startServiceResult = 'failed'
            throw
        }
        $service = Get-Service -Name 'AetherMaintenanceService' -ErrorAction Stop
        try {
            $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running,
                [TimeSpan]::FromSeconds(30))
            $waitForStatusResult = 'running'
        } catch {
            $waitForStatusResult = 'failedOrTimeout'
            throw
        }
        $verified = $null
        for ($verificationAttempt = 0; $verificationAttempt -lt 10; $verificationAttempt++) {
            $verificationAttemptCount = $verificationAttempt + 1
            $verified = Get-MaintenanceServiceRegistration
            if ($verified -and [string]$verified.State -eq 'Running') { break }
            Start-Sleep -Milliseconds 250
        }
        $imagePathMatches = $false
        if ($verified -and [string]$verified.PathName) {
            try {
                $normalizedExpectedImagePath = Normalize-AetherMaintenanceServiceImagePath $expectedCommand
                $normalizedActualImagePath = Normalize-AetherMaintenanceServiceImagePath ([string]$verified.PathName)
                $imagePathMatches = [string]::Equals($normalizedActualImagePath,
                    $normalizedExpectedImagePath, [StringComparison]::OrdinalIgnoreCase)
            } catch {
                $imagePathMatches = $false
                $scmQueryError = $_.Exception.Message
            }
        }
        if (!$verified -or !$imagePathMatches -or
            $verified.StartName -ne 'NT SERVICE\AetherMaintenanceService' -or
            $verified.StartMode -ne 'Auto' -or $verified.Description -ne
                'AETHER-owned, locally authenticated maintenance worker.' -or
            $verified.State -ne 'Running') {
            $actualPath = if ($verified) { [string]$verified.PathName } else { '<missing>' }
            $actualAccount = if ($verified) { [string]$verified.StartName } else { '<missing>' }
            $actualStartMode = if ($verified) { [string]$verified.StartMode } else { '<missing>' }
            $actualDescription = if ($verified) { [string]$verified.Description } else { '<missing>' }
            $actualState = if ($verified) { [string]$verified.State } else { '<missing>' }
            $actualPid = $null
            $processPresent = $false
            if ($verified) {
                try {
                    $matchingProcess = Get-CimInstance Win32_Process -Filter "Name='AetherMaintenanceService.exe'" -ErrorAction Stop |
                        Where-Object { $_.ExecutablePath -and [IO.Path]::GetFullPath([string]$_.ExecutablePath) -ieq
                            [IO.Path]::GetFullPath((Get-MaintenanceServiceExecutable)) } |
                        Select-Object -First 1
                    if ($matchingProcess) {
                        $actualPid = [int]$matchingProcess.ProcessId
                        $processPresent = $true
                    }
                } catch { $scmQueryError = $_.Exception.Message }
            }
            $actualRecoveryPolicy = '<notAvailable>'
            try {
                $qFailure = & (Join-Path $env:WINDIR 'System32\sc.exe') qfailure AetherMaintenanceService 2>&1
                if ($LASTEXITCODE -eq 0) {
                    $actualRecoveryPolicy = ($qFailure -join [Environment]::NewLine)
                } else {
                    $scmQueryError = ($qFailure -join [Environment]::NewLine)
                }
            } catch { $scmQueryError = $_.Exception.Message }
            $script:MaintenanceServiceConfigurationDiagnostic = [ordered]@{
                timestampUtc = [DateTimeOffset]::UtcNow.ToString('o')
                operation = 'ConfigureMaintenanceService'
                serviceName = 'AetherMaintenanceService'
                verificationAttemptCount = $verificationAttemptCount
                expectedState = 'Running'
                actualState = $actualState
                expectedAccount = 'NT SERVICE\AetherMaintenanceService'
                actualAccount = $actualAccount
                expectedImagePath = $expectedCommand
                actualImagePath = $actualPath
                expectedStartType = 'Automatic'
                actualStartType = $actualStartMode
                expectedRecoveryPolicy = 'restart-once-60s-reset-24h'
                actualRecoveryPolicy = $actualRecoveryPolicy
                startServiceResult = $startServiceResult
                waitForStatusResult = $waitForStatusResult
                scmQueryError = $scmQueryError
                servicePid = $actualPid
                processPresent = $processPresent
                result = 'Failed'
                exitCode = 20
            }
            throw ("Maintenance-Service-Konfiguration wurde nach dem Start nicht vollständig bestätigt. " +
                "ExpectedPath=$expectedCommand; ActualPath=$actualPath; " +
                "ExpectedAccount=NT SERVICE\AetherMaintenanceService; ActualAccount=$actualAccount; " +
                "ExpectedStartMode=Auto; ActualStartMode=$actualStartMode; " +
                "ExpectedDescription=AETHER-owned, locally authenticated maintenance worker.; " +
                "ActualDescription=$actualDescription; ExpectedState=Running; ActualState=$actualState")
        }
    } catch {
        $failure = $_.Exception.Message
        if ($null -eq $script:MaintenanceServiceConfigurationDiagnostic) {
            $script:MaintenanceServiceConfigurationDiagnostic = [ordered]@{
                timestampUtc = [DateTimeOffset]::UtcNow.ToString('o')
                operation = 'ConfigureMaintenanceService'
                serviceName = 'AetherMaintenanceService'
                verificationAttemptCount = $verificationAttemptCount
                expectedState = 'Running'
                actualState = '<unknown>'
                expectedAccount = 'NT SERVICE\AetherMaintenanceService'
                actualAccount = '<unknown>'
                expectedImagePath = $expectedCommand
                actualImagePath = '<unknown>'
                expectedStartType = 'Automatic'
                actualStartType = '<unknown>'
                expectedRecoveryPolicy = 'restart-once-60s-reset-24h'
                actualRecoveryPolicy = '<notAvailable>'
                startServiceResult = $startServiceResult
                waitForStatusResult = $waitForStatusResult
                scmQueryError = $failure
                servicePid = $null
                processPresent = $false
                result = 'Failed'
                exitCode = 20
            }
        }
        if ($created) {
            try {
                Stop-Service -Name 'AetherMaintenanceService' -ErrorAction SilentlyContinue
                Invoke-MaintenanceSc @('delete','AetherMaintenanceService') `
                    'Fehlerhafte neue Maintenance-Service-Registrierung konnte nicht entfernt werden.'
            } catch {
                throw "Maintenance-Service-Start fehlgeschlagen: $failure; " +
                    "Cleanup der neu angelegten Registrierung fehlgeschlagen: $($_.Exception.Message)"
            }
        }
        throw
    }
}

function Get-SettingsInventory([string]$Directory) {
    $files = @(Get-ChildItem -LiteralPath $Directory -File -Recurse -Force | ForEach-Object {
        $relative = $_.FullName.Substring($Directory.Length).TrimStart('\').Replace('\', '/')
        [ordered]@{ path = $relative; length = [long]$_.Length; sha256 = Get-Sha256 $_.FullName }
    })
    return $files
}

function Backup-ProgramFiles([string]$Store) {
    $identity = Assert-InstallIdentity $InstallDirectory
    $data = Assert-Dedicated $DataDirectory
    if (!(Test-Path -LiteralPath $data -PathType Container)) { throw 'AETHER-Einstellungen zum Sichern fehlen.' }
    Assert-NoLinks $data
    $newManifestPath = FullPath $NewProgramManifestPath
    $newManifest = Read-ProgramManifest $newManifestPath
    $packageFiles = @($newManifest.files)
    $oldPaths = @{}
    foreach ($entry in $packageFiles) { $oldPaths[$entry.path.Replace('/', '\').ToLowerInvariant()] = $entry.path }
    foreach ($special in @('aether-install.id','Aether\program-files-manifest.json',
        'desktop-defaults.json','desktop-design-selection.json')) {
        $oldPaths[$special.ToLowerInvariant()] = $special
    }
    foreach ($item in Get-ChildItem -LiteralPath $InstallDirectory -File -Force |
        Where-Object { $_.Name -match '^unins\d+\.(exe|dat|msg)$' }) {
        $relative = $item.FullName.Substring($InstallDirectory.Length).TrimStart('\')
        $oldPaths[$relative.ToLowerInvariant()] = $relative
    }
    $oldFiles = @()
    foreach ($relative in $oldPaths.Values) {
        $source = Resolve-ProgramPath $InstallDirectory $relative
        if (Test-Path -LiteralPath $source -PathType Leaf) {
            $item = Get-Item -LiteralPath $source
            $oldFiles += [ordered]@{
                path = $relative.Replace('\', '/')
                length = [long]$item.Length
                sha256 = Get-Sha256 $source
            }
        }
    }
    $settingsFiles = Get-SettingsInventory $data
    $payloadBytes = [long](($oldFiles | ForEach-Object { [long]$_['length'] } | Measure-Object -Sum).Sum) +
        [long](($settingsFiles | ForEach-Object { [long]$_['length'] } | Measure-Object -Sum).Sum) +
        [long](Get-Item -LiteralPath $newManifestPath).Length
    $requiredSpace = $payloadBytes + [Math]::Max(64MB, [long]($payloadBytes * 0.1))
    $driveRoot = [IO.Path]::GetPathRoot((FullPath $Store))
    $drive = [IO.DriveInfo]::new($driveRoot)
    if ($drive.AvailableFreeSpace -lt $requiredSpace) {
        throw "Nicht genügend freier Speicherplatz für den AETHER-Rollback (benötigt: $requiredSpace Bytes)."
    }

    $rollbackId = [guid]::NewGuid().ToString('N')
    $target = Join-Path $Store $rollbackId
    New-Item -ItemType Directory -Path $target | Out-Null
    $script:LifecycleRollbackDirectory = $target
    Set-Content -LiteralPath (Join-Path $target '.aether-rollback.id') -Value $rollbackId -Encoding ASCII
    $programStage = Join-Path $target 'program'
    New-Item -ItemType Directory -Path $programStage | Out-Null
    $dataStage = Join-Path $target (Split-Path $data -Leaf)
    Copy-Item -LiteralPath $data -Destination $dataStage -Recurse -Force
    Copy-Item -LiteralPath $newManifestPath -Destination (Join-Path $target 'new-program-files-manifest.json')
    if ((Get-Sha256 (Join-Path $target 'new-program-files-manifest.json')) -ne (Get-Sha256 $newManifestPath)) {
        throw 'Das neue Paketmanifest konnte nicht verifiziert gestaged werden.'
    }
    foreach ($entry in $oldFiles) {
        $source = Resolve-ProgramPath $InstallDirectory ([string]$entry.path)
        $destination = Join-Path $programStage ([string]$entry.path.Replace('/', '\'))
        New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination -Force
        if ((Get-Item -LiteralPath $destination).Length -ne [long]$entry.length -or
            (Get-Sha256 $destination) -ne [string]$entry.sha256) {
            throw "Programmdatei konnte nicht verifiziert gestaged werden: $($entry.path)"
        }
    }
    foreach ($entry in $settingsFiles) {
        $stagedSettings = Join-Path $dataStage ([string]$entry.path.Replace('/', '\'))
        if (!(Test-Path -LiteralPath $stagedSettings -PathType Leaf) -or
            (Get-Item -LiteralPath $stagedSettings).Length -ne [long]$entry.length -or
            (Get-Sha256 $stagedSettings) -ne [string]$entry.sha256) {
            throw "AETHER-Einstellung konnte nicht verifiziert gestaged werden: $($entry.path)"
        }
    }
    $trackedPaths = @{}
    foreach ($relative in $oldPaths.Values) {
        $trackedPaths[$relative.Replace('\', '/').ToLowerInvariant()] = $true
    }
    $unclassified = @(Get-ChildItem -LiteralPath $InstallDirectory -File -Recurse -Force | ForEach-Object {
        $relative = $_.FullName.Substring($InstallDirectory.Length).TrimStart('\').Replace('\', '/')
        if (!$trackedPaths.ContainsKey($relative.ToLowerInvariant())) {
            [ordered]@{ path = $relative; length = [long]$_.Length; disposition = 'preserved-unmodified' }
        }
    })
    $manifest = [ordered]@{
        schemaVersion = 1
        rollbackId = $rollbackId
        installDirectory = $identity.path
        dataDirectory = $data
        createdAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        previousProductVersion = $identity.productVersion
        previousFileVersion = $identity.fileVersion
        previousProgramManifestSha256 = if (Test-Path -LiteralPath (Join-Path $InstallDirectory 'Aether\program-files-manifest.json')) {
            Get-Sha256 (Join-Path $InstallDirectory 'Aether\program-files-manifest.json')
        } else { '' }
        newProgramManifestSha256 = Get-Sha256 $newManifestPath
        newProgramVersion = [string]$newManifest.productVersion
        newFileVersion = [string]$newManifest.fileVersion
        probeNonce = [guid]::NewGuid().ToString('N')
        programFiles = $oldFiles
        settingsFiles = $settingsFiles
        unclassifiedFilesPreserved = $unclassified
    }
    Write-AtomicText (Join-Path $target 'rollback-manifest.json') ($manifest | ConvertTo-Json -Depth 12)
    Write-State $target 'UpgradeStarted'
    Write-Output "AETHER_PROGRAM_ROLLBACK_PATH=$target"
    Write-Output "AETHER_PROGRAM_ROLLBACK_ID=$rollbackId"
    Write-Output "AETHER_PROGRAM_ROLLBACK_NONCE=$($manifest.probeNonce)"
}

function Get-ValidatedRollback([string]$Rollback) {
    $rollback = FullPath $Rollback
    $store = Get-RollbackStore $DataDirectory
    if (!$rollback.StartsWith((FullPath $store) + '\', [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path $rollback -Parent) -ne (FullPath $store)) {
        throw 'Rollback liegt nicht als direktes Unterverzeichnis im erwarteten AETHER-Rollbackspeicher.'
    }
    Assert-NoLinks $rollback
    $manifestPath = Join-Path $rollback 'rollback-manifest.json'
    $statePath = Join-Path $rollback 'state.json'
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf) -or
        !(Test-Path -LiteralPath $statePath -PathType Leaf)) {
        throw 'AETHER-Rollbackmanifest oder Statusdatei fehlt.'
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -ErrorAction Stop
    if ([int]$manifest.schemaVersion -ne 1 -or
        [string]$manifest.rollbackId -ne (Split-Path $rollback -Leaf) -or
        (FullPath ([string]$manifest.dataDirectory)) -ne (FullPath $DataDirectory) -or
        (FullPath ([string]$manifest.installDirectory)) -ne (FullPath $InstallDirectory)) {
        throw 'AETHER-Rollbackmanifest stimmt nicht mit Installations- und Datenpfad überein.'
    }
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
    return [ordered]@{ path = $rollback; manifest = $manifest; state = $state }
}

function Restore-ProgramFiles([string]$Rollback) {
    if ($ValidationRoot) {
        $validation = FullPath $ValidationRoot
        if ([IO.Path]::GetFileName($validation) -notlike 'AetherLifecycleTest-*' -or
            !(FullPath $InstallDirectory).StartsWith($validation + '\', [StringComparison]::OrdinalIgnoreCase) -or
            !(FullPath $DataDirectory).StartsWith($validation + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Isolierter Rollback ist außerhalb des AetherLifecycleTest-Fixtures gesperrt.'
        }
    }
    $validated = Get-ValidatedRollback $Rollback
    $directory = [string]$validated.path
    $manifest = $validated.manifest
    if ([string]$validated.state.status -eq 'RollbackVerified') {
        'AETHER PROGRAM AND SETTINGS ROLLBACK ALREADY VERIFIED'
        return
    }
    if ([string]$validated.state.status -eq 'Committed') {
        throw 'Ein abgeschlossenes AETHER-Upgrade darf nicht automatisch zurückgerollt werden.'
    }
    Write-State $directory 'RollbackRunning'
    try {
        $install = Assert-InstallIdentity $InstallDirectory -AllowPartial
        $productInstallRoot = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'AETHER System Control'
        if (!$ValidationRoot -and [IO.Path]::GetFullPath($install.path).Equals(
            [IO.Path]::GetFullPath($productInstallRoot), [StringComparison]::OrdinalIgnoreCase)) {
            Stop-MaintenanceService
        }
        $newManifestPath = Join-Path $directory 'new-program-files-manifest.json'
        if (!(Test-Path -LiteralPath $newManifestPath -PathType Leaf) -or
            (Get-Sha256 $newManifestPath) -ne [string]$manifest.newProgramManifestSha256) {
            throw 'Gestagtes neues AETHER-Manifest fehlt oder ist beschädigt.'
        }
        $newManifest = Read-ProgramManifest $newManifestPath
        if (($ExpectedProductVersion -and [string]$newManifest.productVersion -ne $ExpectedProductVersion) -or
            ($ExpectedFileVersion -and [string]$newManifest.fileVersion -ne $ExpectedFileVersion)) {
            throw 'Die erwartete Setup-Version passt nicht zum gestagten Programmpaket.'
        }
        $oldByPath = @{}
        foreach ($entry in @($manifest.programFiles)) {
            $oldByPath[[string]$entry.path.Replace('/', '\').ToLowerInvariant()] = $entry
        }
        foreach ($entry in @($newManifest.files)) {
            $key = ([string]$entry.path).Replace('/', '\').ToLowerInvariant()
            if (!$oldByPath.ContainsKey($key)) {
                $current = Resolve-ProgramPath $install.path ([string]$entry.path)
                if (Test-Path -LiteralPath $current -PathType Leaf) {
                    if ((Get-Sha256 $current) -ne [string]$entry.sha256) {
                        throw "Neue Programmdatei wurde verändert und wird zum Schutz nicht entfernt: $($entry.path)"
                    }
                    Remove-Item -LiteralPath $current -Force
                }
            }
        }
        $manifestRelative = 'Aether/program-files-manifest.json'
        if (!$oldByPath.ContainsKey($manifestRelative.Replace('/', '\').ToLowerInvariant())) {
            $installedManifest = Join-Path $install.path 'Aether\program-files-manifest.json'
            if (Test-Path -LiteralPath $installedManifest -PathType Leaf) {
                if ((Get-Sha256 $installedManifest) -ne [string]$manifest.newProgramManifestSha256) {
                    throw 'Das installierte AETHER-Programmmanifest wurde verändert und wird nicht entfernt.'
                }
                Remove-Item -LiteralPath $installedManifest -Force
            }
        }
        foreach ($relative in @('desktop-defaults.json','desktop-design-selection.json')) {
            $key = $relative.ToLowerInvariant()
            if ($oldByPath.ContainsKey($key)) { continue }
            $generated = Resolve-ProgramPath $install.path $relative
            if (Test-Path -LiteralPath $generated -PathType Leaf) {
                try {
                    $generatedJson = Get-Content -LiteralPath $generated -Raw | ConvertFrom-Json -ErrorAction Stop
                    $isAetherGenerated = if ($relative -eq 'desktop-defaults.json') {
                        [bool]$generatedJson.Id -and $null -ne $generatedJson.Gadgets
                    } else {
                        [int]$generatedJson.Schema -eq 1 -and $generatedJson.Approved4KWallpapers -eq 3
                    }
                    if (!$isAetherGenerated) { throw 'Dateiinhalt ist kein bekanntes AETHER-Setupformat.' }
                    Remove-Item -LiteralPath $generated -Force
                } catch {
                    throw "Neue Setup-Metadatei wird wegen eines Konflikts nicht entfernt: $relative"
                }
            }
        }
        foreach ($entry in @($manifest.programFiles)) {
            $relative = [string]$entry.path
            $source = Join-Path (Join-Path $directory 'program') ($relative.Replace('/', '\'))
            if (!(Test-Path -LiteralPath $source -PathType Leaf) -or
                (Get-Item -LiteralPath $source).Length -ne [long]$entry.length -or
                (Get-Sha256 $source) -ne [string]$entry.sha256) {
                throw "Gestagte AETHER-Programmdatei ist beschädigt: $relative"
            }
            $target = Resolve-ProgramPath $install.path $relative
            New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
            $temporary = $target + '.aether-restore-' + [guid]::NewGuid().ToString('N') + '.tmp'
            Copy-Item -LiteralPath $source -Destination $temporary
            if ((Get-Sha256 $temporary) -ne [string]$entry.sha256) {
                throw "Wiederhergestellte Programmdatei stimmt nicht mit dem Rollbackmanifest überein: $relative"
            }
            if (Test-Path -LiteralPath $target -PathType Leaf) {
                Replace-FileAtomically $temporary $target
            } else {
                [IO.File]::Move($temporary, $target)
            }
        }
        $dataPath = Assert-Dedicated $DataDirectory
        $dataSource = Join-Path $directory (Split-Path $dataPath -Leaf)
        $failedData = Join-Path $directory 'failed-settings'
        if (Test-Path -LiteralPath $dataSource -PathType Container) {
            Assert-NoPathAncestorLinks $dataSource
            Assert-NoLinks $dataSource
            if (Test-Path -LiteralPath $dataPath -PathType Container) {
                $failedDataTarget = $failedData
                if (Test-Path -LiteralPath $failedDataTarget) {
                    $failedDataTarget = Join-Path $directory ('failed-settings-' + [guid]::NewGuid().ToString('N'))
                }
                [IO.Directory]::Move($dataPath, $failedDataTarget)
            }
            [IO.Directory]::Move($dataSource, $dataPath)
        } elseif (!(Test-Path -LiteralPath $dataPath -PathType Container)) {
            throw 'AETHER-Einstellungsbackup fehlt oder wurde bereits verschoben.'
        }
        Assert-NoPathAncestorLinks $dataPath
        Assert-NoLinks $dataPath
        foreach ($entry in @($manifest.settingsFiles)) {
            $restored = Join-Path $dataPath ([string]$entry.path.Replace('/', '\'))
            if (!(Test-Path -LiteralPath $restored -PathType Leaf) -or
                (Get-Item -LiteralPath $restored).Length -ne [long]$entry.length -or
                (Get-Sha256 $restored) -ne [string]$entry.sha256) {
                throw "AETHER-Einstellungen stimmen nach dem Restore nicht mit dem Rollbackmanifest überein: $($entry.path)"
            }
        }
        $restoredIdentity = Assert-InstallIdentity $install.path
        if ($manifest.previousProductVersion -and
            [string]$restoredIdentity.productVersion -ne [string]$manifest.previousProductVersion) {
            throw 'Die vorherige AETHER-Programmversion konnte nach dem Restore nicht bestätigt werden.'
        }
        if ($manifest.previousFileVersion -and
            [string]$restoredIdentity.fileVersion -ne [string]$manifest.previousFileVersion) {
            throw 'Die vorherige AETHER-Dateiversion konnte nach dem Restore nicht bestätigt werden.'
        }
        $productInstallRoot = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'AETHER System Control'
        $isProductInstall = [IO.Path]::GetFullPath($install.path).Equals(
            [IO.Path]::GetFullPath($productInstallRoot), [StringComparison]::OrdinalIgnoreCase)
        if (($isProductInstall -or ($ValidationRoot -and $MaintenanceServiceStatePath)) -and
            ($registration = Get-MaintenanceServiceRegistration)) {
            if (Test-HistoricalPreServiceRecovery $manifest $restoredIdentity) {
                Assert-MaintenanceServiceOwnership $registration
                if ([string]$registration.State -ne 'Stopped') {
                    throw 'Der vorhandene Maintenance Service muss für den historischen Rollback gestoppt sein.'
                }
                'AETHER HISTORICAL PRE-SERVICE RESTORED; MAINTENANCE SERVICE LEFT STOPPED'
            } else {
                Configure-MaintenanceService
            }
        }
        Write-State $directory 'RollbackVerified'
        try { Cleanup-RollbackStore (Split-Path $directory -Parent) }
        catch { Write-Warning "AETHER rollback retention cleanup deferred: $($_.Exception.Message)" }
        'AETHER PROGRAM AND SETTINGS ROLLBACK RESTORED AND VERIFIED'
    } catch {
        Write-State $directory 'RollbackRequired' $_.Exception.Message
        throw
    }
}

function Verify-Upgrade {
    $validated = Get-ValidatedRollback $RollbackDirectory
    $directory = [string]$validated.path
    try {
        $manifest = $validated.manifest
        if ([string]$validated.state.status -notin @('UpgradeStarted','UpgradeVerified')) {
            throw 'Der AETHER-Upgradezustand erlaubt keinen Healthcheck.'
        }
        if ((Get-Sha256 (Join-Path $directory 'new-program-files-manifest.json')) -ne
            [string]$manifest.newProgramManifestSha256) {
            throw 'Das gestagte Programmdatei-Manifest ist beschädigt.'
        }
        $stagedManifestPath = Join-Path $directory 'new-program-files-manifest.json'
        $newManifest = Read-ProgramManifest $stagedManifestPath
        if ([string]$newManifest.productVersion -ne $ExpectedProductVersion -or
            [string]$newManifest.fileVersion -ne $ExpectedFileVersion) {
            throw 'Die erwartete Setup-Version stimmt nicht mit dem neuen Paketmanifest überein.'
        }
        $installedManifestPath = Join-Path $InstallDirectory 'Aether\program-files-manifest.json'
        if (!(Test-Path -LiteralPath $installedManifestPath -PathType Leaf) -or
            (Get-Sha256 $installedManifestPath) -ne [string]$manifest.newProgramManifestSha256) {
            throw 'Das installierte AETHER-Programmdatei-Manifest stimmt nicht mit dem gestagten Paket überein.'
        }
        $installedIdentity = Assert-InstallIdentity $InstallDirectory
        if ([string]$installedIdentity.fileVersion -ne $ExpectedFileVersion -or
            !([string]$installedIdentity.productVersion -eq $ExpectedProductVersion -or
              [string]$installedIdentity.productVersion.StartsWith($ExpectedProductVersion + '+',
                  [StringComparison]::Ordinal))) {
            throw 'Die installierte AETHER-Produktidentität oder Dateiversion stimmt nicht mit dem Setup überein.'
        }
        foreach ($entry in @($newManifest.files)) {
            if (![bool]$entry.required) { continue }
            $path = Resolve-ProgramPath $InstallDirectory ([string]$entry.path)
            if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
                if ([bool]$entry.required) { throw "Erforderliche neue AETHER-Datei fehlt: $($entry.path)" }
                continue
            }
            if ((Get-Item -LiteralPath $path).Length -ne [long]$entry.length -or
                (Get-Sha256 $path) -ne [string]$entry.sha256) {
                throw "Installierte AETHER-Datei stimmt nicht mit dem Paketmanifest überein: $($entry.path)"
            }
        }
        $expectedProbePath = Join-Path $directory 'startup-health.json'
        if ((FullPath $StartProbeResultPath) -ne (FullPath $expectedProbePath) -or
            !(Test-Path -LiteralPath $StartProbeResultPath -PathType Leaf) -or
            ((Get-Item -LiteralPath $StartProbeResultPath).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Der AETHER-Start-Healthcheck hat kein Ergebnis geliefert.'
        }
        $probe = Get-Content -LiteralPath $StartProbeResultPath -Raw | ConvertFrom-Json -ErrorAction Stop
        $probeCompletedAt = [DateTimeOffset]::Parse([string]$probe.completedAtUtc)
        if ($probe.success -ne $true -or [string]$probe.rollbackId -ne [string]$manifest.rollbackId -or
            [int]$probe.schemaVersion -ne 1 -or
            [string]$probe.nonce -ne [string]$manifest.probeNonce -or
            [string]$probe.productVersion -ne [string]$newManifest.productVersion -or
            [string]$probe.fileVersion -ne [string]$newManifest.fileVersion -or
            $probeCompletedAt -lt [DateTimeOffset]::Parse([string]$manifest.createdAtUtc) -or
            $probeCompletedAt -gt [DateTimeOffset]::UtcNow.AddMinutes(5)) {
            throw 'Der AETHER-Start-Healthcheck meldet eine ungültige oder nicht passende Anwendungsversion.'
        }
        Write-State $directory 'UpgradeVerified'
        'AETHER UPGRADE HEALTHCHECK PASS'
    } catch {
        $upgradeFailure = $_.Exception.Message
        try {
            Restore-ProgramFiles $directory
        } catch {
            throw "AETHER-Upgrade-Healthcheck fehlgeschlagen: $upgradeFailure Rollback fehlgeschlagen: $($_.Exception.Message)"
        }
        throw "AETHER-Upgrade-Healthcheck fehlgeschlagen; vorherige Programmdateien und Einstellungen wurden wiederhergestellt: $upgradeFailure"
    }
}

function Cleanup-RollbackStore([string]$Store) {
    $terminal = @(Get-ChildItem -LiteralPath $Store -Directory -Force | ForEach-Object {
        $statePath = Join-Path $_.FullName 'state.json'
        if (Test-Path -LiteralPath $statePath -PathType Leaf) {
            $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
            if ($state.status -in @('Committed','RollbackVerified')) { $_ }
        }
    } | Sort-Object LastWriteTimeUtc -Descending)
    foreach ($entry in @($terminal | Select-Object -Skip 3)) {
        Assert-NoLinks $entry.FullName
        Remove-Item -LiteralPath $entry.FullName -Recurse -Force
    }
}

function InstallationOwnership([string]$Install) {
    if (!(Test-Path -LiteralPath $Install)) { return 'absent' }
    try {
        $install = Assert-Dedicated $Install 'aether-install.id'
        $exe = Join-Path $install 'SystemCockpit.exe'
        $dll = Join-Path $install 'SystemCockpit.dll'
        if ((Test-Path -LiteralPath $exe -PathType Leaf) -and
            (Test-Path -LiteralPath $dll -PathType Leaf)) {
            $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($dll)
            if ($info.ProductName -ne 'AETHER System Control' -or
                $info.CompanyName -ne 'Olaf Weins') { return 'foreign' }
            return 'aether-owned'
        }
        return 'unknown'
    } catch { return 'unknown' }
}

function LocalAiOwnership([string]$Root) {
    if (!(Test-Path -LiteralPath $Root)) { return 'absent' }
    $ownerPath = Join-Path $Root 'aether-store.json'
    if (!(Test-Path -LiteralPath $ownerPath -PathType Leaf)) { return 'unknown' }
    try {
        $owner = Get-Content -LiteralPath $ownerPath -Raw | ConvertFrom-Json -ErrorAction Stop
        if ([int]$owner.schema -ne 1 -or ![string]$owner.modelStorePath -or !@($owner.models).Count) {
            return 'unknown'
        }
        return 'aether-owned'
    } catch { return 'unknown' }
}

function InspectState {
    $install = if ($InstallDirectory) { FullPath $InstallDirectory } else { '' }
    $data = if ($DataDirectory) { FullPath $DataDirectory } else { '' }
    $ai = if ($LocalAiDirectory) { FullPath $LocalAiDirectory } else {
        FullPath (Join-Path $env:LOCALAPPDATA 'AETHER\LocalAI') }
    $installOwned = if ($install) { InstallationOwnership $install } else { 'absent' }
    $processes = @()
    if ($install -and $installOwned -eq 'aether-owned') {
        $processes = @(Get-CimInstance Win32_Process | Where-Object {
            $_.ExecutablePath -and (FullPath (Split-Path $_.ExecutablePath -Parent)) -eq $install
        } | ForEach-Object { [ordered]@{ processId = $_.ProcessId; executable = $_.ExecutablePath } })
    }
    $ollama = @(Get-CimInstance Win32_Process | Where-Object {
        $_.Name -ieq 'ollama.exe' -or ([IO.Path]::GetFileName([string]$_.ExecutablePath) -ieq 'ollama.exe')
    } | ForEach-Object { [ordered]@{
        processId = $_.ProcessId
        executable = $_.ExecutablePath
        ownership = if ($ai -and $_.ExecutablePath -and
            (FullPath (Split-Path $_.ExecutablePath -Parent)).StartsWith($ai + '\',
                [StringComparison]::OrdinalIgnoreCase)) { 'aether-owned' } else { 'unverified' }
    } })
    $store = Join-Path $ai 'models'
    $userStore = [Environment]::GetEnvironmentVariable('OLLAMA_MODELS', 'User')
    $managerService = Get-CimInstance Win32_Service -Filter "Name='AetherManagerServer'" -ErrorAction SilentlyContinue
    $managerDataRoot = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'AetherCockpit\Manager'
    $stores = @($userStore, (Join-Path $env:USERPROFILE '.ollama')) |
        Where-Object { $_ } | Select-Object -Unique
    $storePreviews = @($stores | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object {
        $files = @(Get-ChildItem -LiteralPath $_ -File -Recurse -Force -ErrorAction SilentlyContinue)
        $manifestRoot = Join-Path $_ 'manifests'
        $models = if (Test-Path -LiteralPath $manifestRoot) {
            @(Get-ChildItem -LiteralPath $manifestRoot -File -Recurse -Force -ErrorAction SilentlyContinue |
                ForEach-Object {
                    $relative = $_.FullName.Substring($manifestRoot.Length).TrimStart('\')
                    $parts = $relative.Split('\')
                    if ($parts.Count -ge 2) {
                        $parts[-2] + ':' + $parts[-1]
                    }
                } | Where-Object { $_ })
        } else { @() }
        [ordered]@{
            path = $_
            fileCount = $files.Count
            bytes = [long](($files | Measure-Object Length -Sum).Sum)
            models = @($models | Select-Object -Unique)
        }
    })
    $programPaths = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Ollama'),
        (Join-Path $env:ProgramFiles 'Ollama')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }
    $ollamaListeners = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object { $_.OwningProcess -in @($ollama.processId) } |
        ForEach-Object { [ordered]@{ localAddress = $_.LocalAddress; localPort = $_.LocalPort; processId = $_.OwningProcess } })
    $preview = [ordered]@{
        install = [ordered]@{
            path = $install
            ownership = $installOwned
            fileCount = if ($install -and (Test-Path -LiteralPath $install)) {
                @(Get-ChildItem -LiteralPath $install -File -Recurse -Force).Count } else { 0 }
        }
        data = [ordered]@{
            path = $data
            settingsPresent = ($data -and (Test-Path -LiteralPath (Join-Path $data 'settings.json')))
            guardianPresent = ($data -and (Test-Path -LiteralPath (Join-Path $data 'Guardian')))
        }
        localAi = [ordered]@{
            path = $ai
            ownership = LocalAiOwnership $ai
            storePath = $store
            runtimeLeasePresent = Test-Path -LiteralPath (Join-Path $ai 'aether-ollama-runtime.json')
            catalogPresent = Test-Path -LiteralPath (Join-Path $ai 'model-catalog.json')
            installedProgramOwnershipPresent = Test-Path -LiteralPath (Join-Path $ai 'aether-ollama-install.json')
        }
        aetherProcesses = @($processes)
        ollamaProcesses = @($ollama)
        userOllamaStore = $userStore
        ollamaEnvironment = [ordered]@{
            models = $userStore
            host = [Environment]::GetEnvironmentVariable('OLLAMA_HOST','User')
        }
        ollamaStorePreview = @($storePreviews)
        ollamaProgramPaths = @($programPaths)
        ollamaListeners = @($ollamaListeners)
        manager = [ordered]@{
            installed = [bool]$managerService
            path = [string]$managerService.PathName
            configPresent = Test-Path -LiteralPath $managerDataRoot
        }
        unknownDeletionAllowed = $false
    }
    return $preview
}

try {
switch ($Action) {
    'Inspect' {
        InspectState | ConvertTo-Json -Depth 8 -Compress
    }
    'Backup' {
        if ($NewProgramManifestPath) {
            $store = Get-RollbackStore $DataDirectory
            $lock = Enter-LifecycleLock $store
            try { Backup-ProgramFiles $store }
            finally { $lock.Dispose() }
            break
        }
        $install = Assert-Dedicated $InstallDirectory 'aether-install.id'
        $data = Assert-Dedicated $DataDirectory
        if (!(Test-Path -LiteralPath $data)) { throw 'Kein vorhandener AETHER-Datenstand zum Sichern.' }
        Assert-NoLinks $data
        $parent = Join-Path (Split-Path $data -Parent) '.AetherUpdateRollback'
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
        $target = Join-Path $parent (Get-Date -Format 'yyyyMMddHHmmss')
        New-Item -ItemType Directory -Path $target | Out-Null
        Copy-Item -LiteralPath $data -Destination $target -Recurse -Force
        [ordered]@{ installDirectory = $install; dataDirectory = $data; createdAt = [DateTimeOffset]::UtcNow } |
            ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $target 'rollback.json') -Encoding UTF8
        Write-Output $target
    }
    'Restore' {
        if ($RollbackDirectory -and
            (Test-Path -LiteralPath (Join-Path $RollbackDirectory 'rollback-manifest.json') -PathType Leaf)) {
            $store = Get-RollbackStore $DataDirectory
            $lock = Enter-LifecycleLock $store
            try { Restore-ProgramFiles $RollbackDirectory }
            finally { $lock.Dispose() }
            break
        }
        $rollback = FullPath $RollbackDirectory
        $dataPath = FullPath $DataDirectory
        $expectedRollback = Join-Path (Split-Path $dataPath -Parent) '.AetherUpdateRollback'
        if (!$rollback.StartsWith($expectedRollback + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Rollback liegt außerhalb des erwarteten AETHER-Rollbackverzeichnisses.'
        }
        $sourceData = Join-Path $rollback (Split-Path $dataPath -Leaf)
        if (!(Test-Path -LiteralPath $sourceData -PathType Container)) { throw 'Rollbackdaten fehlen.' }
        Assert-NoLinks $rollback
        $target = Assert-Dedicated $DataDirectory
        if (Test-Path -LiteralPath $target) {
            Assert-NoLinks $target
            Remove-Item -LiteralPath $target -Recurse -Force
        }
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $sourceData -Destination $target -Recurse -Force
        'AETHER CONFIGURATION ROLLBACK RESTORED'
    }
    'RecoverIncomplete' {
        $store = Get-RollbackStore $DataDirectory
        if (!(Test-Path -LiteralPath $store -PathType Container)) {
            $script:LifecycleRecoveryOutcome = 'None'
            'AETHER NO INCOMPLETE UPGRADE'
            break
        }
        $lock = Enter-LifecycleLock $store
        try {
            foreach ($entry in Get-ChildItem -LiteralPath $store -Directory -Force) {
                if ($entry.Name -notmatch '^[a-f0-9]{32}$') { continue }
                $statePath = Join-Path $entry.FullName 'state.json'
                $stagingMarker = Join-Path $entry.FullName '.aether-rollback.id'
                if (!(Test-Path -LiteralPath $statePath -PathType Leaf)) {
                    if ((Test-Path -LiteralPath $stagingMarker -PathType Leaf) -and
                        (Get-Content -LiteralPath $stagingMarker -Raw).Trim() -eq $entry.Name) {
                        Assert-NoLinks $entry.FullName
                        Remove-Item -LiteralPath $entry.FullName -Recurse -Force
                        continue
                    }
                    throw "Unvollständiger unbekannter Rollbackstand muss geprüft werden: $($entry.FullName)"
                }
                $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
                if ([string]$state.status -in @('UpgradeStarted','UpgradeVerified','RollbackRequired','RollbackRunning')) {
                    Restore-ProgramFiles $entry.FullName
                    $script:LifecycleRecoveryOutcome = 'Restored'
                    'AETHER INCOMPLETE UPGRADE RESTORED; RESTART SETUP'
                    break
                }
                if ([string]$state.status -eq 'RollbackVerified') {
                    $script:LifecycleRecoveryOutcome = 'AlreadyRestored'
                    'AETHER INCOMPLETE UPGRADE ALREADY RESTORED; RESTART SETUP'
                    break
                }
            }
        } finally { $lock.Dispose() }
        if (!$script:LifecycleRecoveryOutcome) {
            $script:LifecycleRecoveryOutcome = 'None'
            'AETHER NO INCOMPLETE UPGRADE'
        }
    }
    'VerifyUpgrade' {
        $store = Get-RollbackStore $DataDirectory
        $lock = Enter-LifecycleLock $store
        try { Verify-Upgrade }
        finally { $lock.Dispose() }
    }
    'CommitUpgrade' {
        $store = Get-RollbackStore $DataDirectory
        $lock = Enter-LifecycleLock $store
        try {
            $validated = Get-ValidatedRollback $RollbackDirectory
            if ([string]$validated.state.status -ne 'UpgradeVerified') {
                throw 'AETHER-Upgrade kann ohne erfolgreichen Healthcheck nicht festgeschrieben werden.'
            }
            Write-State $validated.path 'Committed'
            try { Cleanup-RollbackStore $store }
            catch { Write-Warning "AETHER rollback retention cleanup deferred: $($_.Exception.Message)" }
            'AETHER UPGRADE COMMITTED'
        } finally { $lock.Dispose() }
    }
    'StopMaintenanceService' {
        Stop-MaintenanceService
        'AETHER MAINTENANCE SERVICE STOPPED FOR PROGRAM UPDATE'
    }
    'ConfigureMaintenanceService' {
        Configure-MaintenanceService
        'AETHER MAINTENANCE SERVICE CONFIGURED AND VERIFIED'
    }
    'CleanAether' {
        $install = Assert-Dedicated $InstallDirectory 'aether-install.id'
        $data = FullPath $DataDirectory
        $helper = Join-Path $PSScriptRoot 'Uninstall-Aether.ps1'
        $arguments = @('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',
            $helper,'-InstallDirectory',$install,'-DataDirectory',$data,
            '-RemoveLocalAiConfiguration','-RemoveLocalAiWeights')
        if ($LocalAiDirectory -or $ValidationRoot) {
            $validation = FullPath $ValidationRoot
            if ([IO.Path]::GetFileName($validation) -notlike 'AetherLifecycleTest-*' -or
                !(FullPath $install).StartsWith($validation + '\', [StringComparison]::OrdinalIgnoreCase) -or
                !(FullPath $data).StartsWith($validation + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Isolierte Bereinigung ist außerhalb des AetherLifecycleTest-Fixtures gesperrt.'
            }
            $arguments += @('-ValidationRoot',$validation)
            $arguments += @('-MaintenanceDirectory',
                (Join-Path $validation 'programdata\AetherCockpit\Maintenance'))
            if ($LocalAiDirectory) { $arguments += @('-LocalAiDirectory',(FullPath $LocalAiDirectory)) }
        }
        & powershell @arguments
        if ($LASTEXITCODE -ne 0) { throw 'AETHER-Bereinigung fehlgeschlagen.' }
        $manager = Get-CimInstance Win32_Service -Filter "Name='AetherManagerServer'" -ErrorAction SilentlyContinue
        if ($manager -and $manager.PathName -match '^"([^"]+AetherManager\.Server\.exe)"') {
            $managerExe = $Matches[1]
            $managerInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($managerExe)
            if ($managerInfo.ProductName -eq 'AETHER Management Server' -and
                $managerInfo.CompanyName -eq 'Olaf Weins') {
                Stop-Service -Name AetherManagerServer -Force -ErrorAction Stop
                & "$env:WINDIR\System32\sc.exe" delete AetherManagerServer | Out-Null
                if ($LASTEXITCODE -ne 0) { throw 'AETHER-Managerdienst konnte nicht entfernt werden.' }
                $managerData = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'AetherCockpit\Manager'
                if (Test-Path -LiteralPath $managerData) {
                    Assert-NoLinks $managerData
                    Remove-Item -LiteralPath $managerData -Recurse -Force
                }
            }
        }
        Assert-NoLinks $install
        Get-ChildItem -LiteralPath $install -Force | Remove-Item -Recurse -Force
        Remove-Item -LiteralPath $install -Force
        'AETHER CLEAN REINSTALL PREPARATION PASSED'
    }
}
} catch {
    if (!$ResultPath -and !$ResultDirectory) { throw }
    $failure = $_
    $message = ($failure.Exception.Message -replace '[\r\n]+', ' ').Trim()
    if ($Action -eq 'ConfigureMaintenanceService' -and $null -eq $script:MaintenanceServiceConfigurationDiagnostic) {
        $script:MaintenanceServiceConfigurationDiagnostic = [ordered]@{
            timestampUtc = [DateTimeOffset]::UtcNow.ToString('o')
            operation = 'ConfigureMaintenanceService'
            serviceName = 'AetherMaintenanceService'
            verificationAttemptCount = 0
            expectedState = 'Running'
            actualState = '<unknown>'
            expectedAccount = 'NT SERVICE\AetherMaintenanceService'
            actualAccount = '<unknown>'
            expectedImagePath = if ($InstallDirectory) { '"' + (FullPath (Join-Path $InstallDirectory 'AetherMaintenanceService\AetherMaintenanceService.exe')) + '"' } else { '<unknown>' }
            actualImagePath = '<unknown>'
            expectedStartType = 'Automatic'
            actualStartType = '<unknown>'
            expectedRecoveryPolicy = 'restart-once-60s-reset-24h'
            actualRecoveryPolicy = '<notAvailable>'
            startServiceResult = 'notStarted'
            waitForStatusResult = 'notStarted'
            scmQueryError = $message
            servicePid = $null
            processPresent = $false
            result = 'Failed'
            exitCode = 20
        }
    }
    try {
        $persistentPath = Write-LifecycleResult 'Failed' 20 $message $failure
        $detail = "AETHER_LIFECYCLE_FAILURE action=$Action;exitCode=20;message=$message"
        if ($persistentPath) { $detail += ";result=$persistentPath" }
        if ($ResultPath) { $detail += ";resultFile=$ResultPath" }
        [Console]::Error.WriteLine($detail)
    } catch {
        $writeMessage = ($_.Exception.Message -replace '[\r\n]+', ' ').Trim()
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_FAILURE action=$Action;exitCode=20;message=$message")
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$writeMessage")
        exit 21
    }
    exit 20
}

if ($ResultPath -or $ResultDirectory) {
    try {
        $persistentPath = Write-LifecycleResult 'Succeeded' 0
        if ($persistentPath) { Write-Output "AETHER_LIFECYCLE_RESULT_PATH=$persistentPath" }
        if ($ResultPath) { Write-Output "AETHER_LIFECYCLE_RESULT_FILE=$ResultPath" }
    } catch {
        $message = ($_.Exception.Message -replace '[\r\n]+', ' ').Trim()
        [Console]::Error.WriteLine(
            "AETHER_LIFECYCLE_RESULT_WRITE_FAILURE action=$Action;exitCode=21;message=$message")
        exit 21
    }
}
