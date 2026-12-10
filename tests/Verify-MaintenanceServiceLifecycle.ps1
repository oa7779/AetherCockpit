$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherLifecycleTest-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'Program Files\AETHER System Control'
$data = Join-Path $root 'User Data'
$serviceData = Join-Path $root 'programdata\AetherCockpit\MaintenanceService'
$serviceDirectory = Join-Path $install 'AetherMaintenanceService'
$statePath = Join-Path $root 'maintenance-service.json'
$lifecycle = Join-Path $PSScriptRoot '..\build\Aether-InstallationLifecycle.ps1'
$uninstall = Join-Path $PSScriptRoot '..\build\Uninstall-Aether.ps1'

function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

$lifecycleSource = Get-Content -LiteralPath $lifecycle -Raw
Assert $lifecycleSource.Contains('for ($verificationAttempt = 0; $verificationAttempt -lt 10; $verificationAttempt++)') `
    'Post-start service verification does not retry the real SCM snapshot.'
Assert ($lifecycleSource.Contains('ActualState=$actualState') -and
    $lifecycleSource.Contains('ActualAccount=$actualAccount') -and
    $lifecycleSource.Contains('ActualPath=$actualPath')) `
    'Post-start service verification does not report exact field mismatches.'
Assert $lifecycleSource.Contains('maintenanceServiceConfigurationDiagnostic') `
    'Lifecycle result does not persist the maintenance-service configuration diagnostic.'
Assert ($lifecycleSource.Contains('verificationAttemptCount') -and
    $lifecycleSource.Contains('expectedRecoveryPolicy') -and
    $lifecycleSource.Contains('actualRecoveryPolicy') -and
    $lifecycleSource.Contains('servicePid')) `
    'Maintenance-service diagnostic omits required technical fields.'
Assert ($lifecycleSource.Contains('Normalize-AetherMaintenanceServiceImagePath') -and
    $lifecycleSource.Contains('normalizedActualImagePath') -and
    $lifecycleSource.Contains('normalizedExpectedImagePath')) `
    'Maintenance-service verification does not use canonical ImagePath normalization.'

function Invoke-Lifecycle([string]$Action) {
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $lifecycle `
            -Action $Action -InstallDirectory $install -DataDirectory $data -ValidationRoot $root `
            -MaintenanceServiceStatePath $statePath 2>&1
        $exitCode = $LASTEXITCODE
    } finally { $ErrorActionPreference = $previousErrorAction }
    if ($exitCode -ne 0) { throw "$Action failed: $($output -join "`n")" }
    return $output
}

function Read-ServiceState {
    return Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -ErrorAction Stop
}

New-Item -ItemType Directory -Path $serviceDirectory,$data -Force | Out-Null
try {
    . $lifecycle -Action Inspect -InstallDirectory $install -DataDirectory $data | Out-Null
    $currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $diagnosticBase = Join-Path $root 'protected-programdata'
    New-Item -ItemType Directory -Path $diagnosticBase | Out-Null
    Initialize-MaintenanceDataDirectory $diagnosticBase $currentSid $currentSid
    $diagnosticParent = Join-Path $diagnosticBase 'AetherCockpit'
    $diagnosticDirectory = Join-Path $diagnosticParent 'MaintenanceService'
    Assert (Test-Path -LiteralPath $diagnosticDirectory -PathType Container) `
        'Protected maintenance diagnostics directory was not provisioned.'
    $privateAcl = Get-Acl -LiteralPath $diagnosticDirectory
    $trusted = @($currentSid, 'S-1-5-18', 'S-1-5-32-544')
    $untrusted = @($privateAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
        Where-Object { $_.AccessControlType -eq 'Allow' -and
            !($_.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            $_.IdentityReference.Value -notin $trusted })
    Assert ($privateAcl.AreAccessRulesProtected -and $untrusted.Count -eq 0) `
        'Maintenance diagnostics directory permits an untrusted principal.'
    Set-Content -LiteralPath (Join-Path $diagnosticParent 'existing.txt') -Value 'preserve'
    Initialize-MaintenanceDataDirectory $diagnosticBase $currentSid $currentSid
    Assert ((Get-Content -LiteralPath (Join-Path $diagnosticParent 'existing.txt') -Raw).Trim() -eq 'preserve') `
        'Existing shared data was altered by diagnostic provisioning.'
    $untrustedBase = Join-Path $root 'untrusted-programdata'
    $untrustedParent = Join-Path $untrustedBase 'AetherCockpit'
    New-Item -ItemType Directory -Path $untrustedParent -Force | Out-Null
    $unsafeAcl = New-Object Security.AccessControl.DirectorySecurity
    $unsafeAcl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @($currentSid, 'S-1-5-32-545')) {
        $unsafeAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
            (New-Object Security.Principal.SecurityIdentifier($sid)), 'FullControl',
            'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    }
    Set-Acl -LiteralPath $untrustedParent -AclObject $unsafeAcl
    $unsafeRejected = $false
    try { Initialize-MaintenanceDataDirectory $untrustedBase $currentSid $currentSid }
    catch { $unsafeRejected = $true }
    Assert ($unsafeRejected -and !(Test-Path -LiteralPath (Join-Path $untrustedParent 'MaintenanceService'))) `
        'Untrusted shared parent was modified or accepted.'
    $diagnosticExe = 'C:\Program Files\AETHER System Control\AetherMaintenanceService\AetherMaintenanceService.exe'
    $quotedDiagnosticExe = '"' + $diagnosticExe + '"'
    Assert ((Normalize-AetherMaintenanceServiceImagePath $quotedDiagnosticExe) -ieq
        (Normalize-AetherMaintenanceServiceImagePath $diagnosticExe)) `
        'Quoted and unquoted real diagnostic ImagePath variants are not semantically identical.'
    Assert ((Normalize-AetherMaintenanceServiceImagePath $diagnosticExe) -ieq
        (Normalize-AetherMaintenanceServiceImagePath $quotedDiagnosticExe)) `
        'Reverse quoted/unquoted ImagePath variants are not semantically identical.'
    Assert ((Normalize-AetherMaintenanceServiceImagePath $diagnosticExe) -ieq
        (Normalize-AetherMaintenanceServiceImagePath $diagnosticExe)) `
        'Identical unquoted ImagePaths did not normalize identically.'
    Assert ((Normalize-AetherMaintenanceServiceImagePath $quotedDiagnosticExe) -ieq
        (Normalize-AetherMaintenanceServiceImagePath $quotedDiagnosticExe)) `
        'Identical quoted ImagePaths did not normalize identically.'
    $argumentRejected = $false
    try { $null = Normalize-AetherMaintenanceServiceImagePath ($diagnosticExe + ' --unexpected-argument') } catch { $argumentRejected = $true }
    Assert $argumentRejected 'Maintenance Service accepted an unexpected ImagePath argument.'
    $emptyRejected = $false
    try { $null = Normalize-AetherMaintenanceServiceImagePath '' } catch { $emptyRejected = $true }
    Assert $emptyRejected 'Maintenance Service accepted an empty ImagePath.'
    $quoteRejected = $false
    try { $null = Normalize-AetherMaintenanceServiceImagePath ('"' + $diagnosticExe) } catch { $quoteRejected = $true }
    Assert $quoteRejected 'Maintenance Service accepted an unclosed quote in ImagePath.'
    Assert ((Normalize-AetherMaintenanceServiceImagePath 'C:\foreign\AetherMaintenanceService.exe') -ine
        (Normalize-AetherMaintenanceServiceImagePath $diagnosticExe)) `
        'Foreign executable path compared equal to the expected service executable.'

    Set-Content -LiteralPath (Join-Path $install 'aether-install.id') `
        -Value 'AETHER-7B0C30A1-7DB4-45B7-A872-F94664465F40' -Encoding ASCII
    $systemExe = Join-Path $install 'SystemCockpit.exe'
    $systemDll = Join-Path $install 'SystemCockpit.dll'
    $serviceExe = Join-Path $serviceDirectory 'AetherMaintenanceService.exe'
    $serviceDll = Join-Path $serviceDirectory 'AetherMaintenanceService.dll'
    [IO.File]::WriteAllBytes($systemExe, [byte[]](1,2,3))
    [IO.File]::WriteAllBytes($systemDll, [byte[]](4,5,6))
    [IO.File]::WriteAllBytes($serviceExe, [byte[]](7,8,9))
    [IO.File]::WriteAllBytes($serviceDll, [byte[]](10,11,12))
    New-Item -ItemType Directory -Path (Join-Path $install 'Aether') -Force | Out-Null
    $fileItems = @(
        @{ path = 'SystemCockpit.exe'; file = $systemExe; componentId = $null },
        @{ path = 'SystemCockpit.dll'; file = $systemDll; componentId = $null },
        @{ path = 'AetherMaintenanceService/AetherMaintenanceService.exe'; file = $serviceExe; componentId = 'aether-maintenance-service' },
        @{ path = 'AetherMaintenanceService/AetherMaintenanceService.dll'; file = $serviceDll; componentId = 'aether-maintenance-service' }
    ) | ForEach-Object {
        $item = Get-Item -LiteralPath $_.file
        [ordered]@{
            path = $_.path
            length = [long]$item.Length
            sha256 = (Get-FileHash -LiteralPath $_.file -Algorithm SHA256).Hash.ToLowerInvariant()
            required = $true
            componentId = $_.componentId
        }
    }
    [ordered]@{
        schemaVersion = 1
        components = @([ordered]@{
            componentId = 'aether-maintenance-service'
            source = 'AetherMaintenanceService/AetherMaintenanceService.exe'
            required = $true
            serviceName = 'AetherMaintenanceService'
            protocolVersion = 1
        })
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (
        Join-Path $install 'Aether\component-manifest.json') -Encoding UTF8
    $componentManifestHash = (Get-FileHash -LiteralPath (
        Join-Path $install 'Aether\component-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    [ordered]@{
        schemaVersion = 1
        productId = '7B0C30A1-7DB4-45B7-A872-F94664465F40'
        productVersion = '0.8.0-beta.1'
        fileVersion = '0.8.0.1'
        componentManifestSha256 = $componentManifestHash
        files = @($fileItems)
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (
        Join-Path $install 'Aether\program-files-manifest.json') -Encoding UTF8

    $expectedCommand = '"' + $serviceExe + '"'
    Invoke-Lifecycle 'StopMaintenanceService' | Out-Null
    Assert (!(Test-Path -LiteralPath $statePath)) 'Stop action created a service registration on first install.'
    Invoke-Lifecycle 'ConfigureMaintenanceService' | Out-Null
    $configured = Read-ServiceState
    Assert ($configured.State -eq 'Running' -and
        $configured.StartName -eq 'NT SERVICE\AetherMaintenanceService' -and
        $configured.ServiceSidType -eq 'Unrestricted' -and
        $configured.RecoveryPolicy -eq 'restart-once-60s-reset-24h') `
        'Lifecycle did not create and configure the expected account, SID, startup, and recovery policy.'
    $configured.PathName = $expectedCommand
    $configured | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8
    $componentManifestFile = Join-Path $install 'Aether\component-manifest.json'
    $componentManifestBytes = [IO.File]::ReadAllBytes($componentManifestFile)
    [IO.File]::WriteAllText($componentManifestFile, '{"components":[]}')
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $lifecycle `
            -Action ConfigureMaintenanceService -InstallDirectory $install -DataDirectory $data `
            -ValidationRoot $root -MaintenanceServiceStatePath $statePath `
            -ResultDirectory $root -ResultPath (Join-Path $root 'configure-failure.json') 2>&1
        $tamperRejected = $LASTEXITCODE -ne 0
    } finally { $ErrorActionPreference = $previousErrorAction }
    [IO.File]::WriteAllBytes($componentManifestFile, $componentManifestBytes)
    Assert $tamperRejected 'Lifecycle accepted a component manifest that disagrees with the program manifest.'
    Assert ((Read-ServiceState).State -eq 'Running') `
        'Rejected component-manifest tampering changed the installed service state.'
    Invoke-Lifecycle 'StopMaintenanceService' | Out-Null
    Assert ((Read-ServiceState).State -eq 'Stopped') 'Lifecycle did not stop the fixture service before update.'
    Invoke-Lifecycle 'ConfigureMaintenanceService' | Out-Null
    $configured = Read-ServiceState
    Assert ($configured.State -eq 'Running') 'Lifecycle did not restart the configured fixture service after update.'

    $configured.PathName = '"C:\foreign\AetherMaintenanceService.exe"'
    $configured | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $lifecycle `
            -Action ConfigureMaintenanceService -InstallDirectory $install -DataDirectory $data `
            -ValidationRoot $root -MaintenanceServiceStatePath $statePath `
            -ResultDirectory $root -ResultPath (Join-Path $root 'configure-failure.json') 2>&1
        $rejected = $LASTEXITCODE -ne 0
    } finally { $ErrorActionPreference = $previousErrorAction }
    Assert $rejected 'Lifecycle accepted a service registered to a foreign installation path.'
    Assert ((Read-ServiceState).PathName -eq '"C:\foreign\AetherMaintenanceService.exe"') `
        'Rejected foreign service state was modified.'
    $configureFailure = Get-Content -LiteralPath (Join-Path $root 'configure-failure.json') -Raw |
        ConvertFrom-Json -ErrorAction Stop
    Assert ($configureFailure.status -eq 'Failed' -and $configureFailure.exitCode -eq 20) `
        'ConfigureMaintenanceService failure was not persistently recorded.'
    Assert ($null -ne $configureFailure.maintenanceServiceConfigurationDiagnostic -and
        $configureFailure.maintenanceServiceConfigurationDiagnostic.result -eq 'Failed' -and
        $configureFailure.maintenanceServiceConfigurationDiagnostic.exitCode -eq 20) `
        'ConfigureMaintenanceService diagnostic did not survive as a separate result field.'

    $configured.PathName = $expectedCommand
    $configured | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8
    New-Item -ItemType Directory -Path $serviceData -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $serviceData 'maintenance-ledger.json') -Value 'ledger'
    Set-Content -LiteralPath (Join-Path $serviceData 'maintenance-ledger.json.lock') -Value 'lock'
    Set-Content -LiteralPath (Join-Path $serviceData ('maintenance-ledger.json.' + ('b' * 32) + '.tmp')) `
        -Value 'temporary'
    Set-Content -LiteralPath (Join-Path $serviceData 'maintenance-ipc-diagnostics.json') -Value 'diagnostic'
    Set-Content -LiteralPath (Join-Path $serviceData ('maintenance-ipc-diagnostics.json.' + ('c' * 32) + '.tmp')) `
        -Value 'temporary diagnostic'
    Set-Content -LiteralPath (Join-Path $serviceData 'unrelated.txt') -Value 'preserve'
    $output = & powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $uninstall `
        -InstallDirectory $install -DataDirectory $data -ValidationRoot $root `
        -MaintenanceServiceStatePath $statePath -MaintenanceServiceDataDirectory $serviceData `
        -MaintenanceServiceOnly 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Uninstall fake failed: $($output -join "`n")" }
    $removed = Read-ServiceState
    Assert (!$removed.Installed -and $removed.State -eq 'Stopped') `
        'Uninstall did not stop and remove only the owned fixture service.'
    Assert (!(Test-Path -LiteralPath (Join-Path $serviceData 'maintenance-ledger.json')) -and
        !(Test-Path -LiteralPath (Join-Path $serviceData 'maintenance-ledger.json.lock')) -and
        !(Test-Path -LiteralPath (Join-Path $serviceData ('maintenance-ledger.json.' + ('b' * 32) + '.tmp'))) -and
        !(Test-Path -LiteralPath (Join-Path $serviceData 'maintenance-ipc-diagnostics.json')) -and
        !(Test-Path -LiteralPath (Join-Path $serviceData ('maintenance-ipc-diagnostics.json.' + ('c' * 32) + '.tmp'))) -and
        (Test-Path -LiteralPath (Join-Path $serviceData 'unrelated.txt'))) `
        'Uninstall did not remove only known ledger state and retain unrelated files.'
    'PASS: isolated install, stop, reconfigure, foreign-path rejection, ledger cleanup, and uninstall service lifecycle.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
