param(
    [switch]$NoRestore,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$restoreArguments = @()
if ($NoRestore) { $restoreArguments += '--no-restore' }
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'AetherPackagingContract.ps1')
$profile = [xml](Get-Content -LiteralPath (Join-Path $root 'src\SystemCockpit\Properties\PublishProfiles\PortableBeta.pubxml') -Raw)
$version = [string]$profile.Project.PropertyGroup.Version
$assemblyVersion = [string]$profile.Project.PropertyGroup.AssemblyVersion
$fileVersion = [string]$profile.Project.PropertyGroup.FileVersion
$maintenanceHostProject = Join-Path $root 'src\AetherMaintenanceHost\AetherMaintenanceHost.csproj'
$maintenanceHostProperties = @(
    '-p:Configuration=Release'
    "-p:Version=$version"
    "-p:AssemblyVersion=$assemblyVersion"
    "-p:FileVersion=$fileVersion"
    '-p:DebugType=none'
    '-p:DebugSymbols=false'
)
$destination = if ($OutputDirectory) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    Join-Path $root "dist\AetherCockpit-$version-win-x64"
}
if ($OutputDirectory) {
    $distRoot = [IO.Path]::GetFullPath((Join-Path $root 'dist')).TrimEnd('\') + '\'
    if ($destination.StartsWith($distRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $destination.Equals($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'An isolated test publish must be outside dist and must not target the repository root.'
    }
}
if (Test-Path -LiteralPath $destination) { throw "Release directory already exists: $destination" }
$temporary = Join-Path ([System.IO.Path]::GetTempPath()) ('AetherSaverPublish-' + [guid]::NewGuid().ToString('N'))
try {
    $manifestPath = Join-Path $root 'config\aether-component-manifest.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $verifierSource = Get-Content -LiteralPath (Join-Path $root 'src\SystemCockpit\Services\AetherIntegrityVerifier.cs') -Raw
    if ($verifierSource -notmatch 'TrustedManifestSha256\s*=\s*"([0-9a-f]{64})"') {
        throw 'Pinned component manifest hash is missing from the AETHER verifier.'
    }
    $pinnedManifestHash = $Matches[1]
    if ($manifestHash -ne $pinnedManifestHash -or
        $manifest.trustMode -ne 'HASH_PINNED_DEVELOPMENT_TRUST' -or
        $manifest.releaseChannel -ne 'local-development' -or $manifest.signatureRequired) {
        throw 'Component manifest is not bound to the development trust pin; release trust requires signing.'
    }

    New-Item -ItemType Directory -Path $temporary | Out-Null
    $maintenanceHostOutput = Join-Path $temporary 'MaintenanceHost'
    $maintenanceServiceOutput = Join-Path $temporary 'MaintenanceService'
    New-Item -ItemType Directory -Path $maintenanceHostOutput | Out-Null
    New-Item -ItemType Directory -Path $maintenanceServiceOutput | Out-Null
    if ($NoRestore) {
        & dotnet restore $maintenanceHostProject @maintenanceHostProperties
        $maintenanceHostRestoreExitCode = $LASTEXITCODE
        if ($maintenanceHostRestoreExitCode -ne 0) {
            throw "AETHER Maintenance Host restore failed (exit code $maintenanceHostRestoreExitCode)."
        }
    }
    & dotnet publish $maintenanceHostProject @restoreArguments @maintenanceHostProperties -o $maintenanceHostOutput
    $maintenanceHostPublishExitCode = $LASTEXITCODE
    if ($maintenanceHostPublishExitCode -ne 0) {
        throw "AETHER Maintenance Host publish failed (exit code $maintenanceHostPublishExitCode)."
    }
    & dotnet publish (Join-Path $root 'src\AetherMaintenanceService\AetherMaintenanceService.csproj') @restoreArguments -c Release -r win-x64 --self-contained true `
        "-p:Version=$version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$fileVersion" `
        -p:DebugType=none -p:DebugSymbols=false -o $maintenanceServiceOutput
    if ($LASTEXITCODE -ne 0) { throw 'AETHER Maintenance Service publish failed.' }
    foreach ($requiredServiceFile in @('AetherMaintenanceService.exe', 'AetherMaintenanceService.dll',
        'AetherMaintenanceService.deps.json', 'AetherMaintenanceService.runtimeconfig.json',
        'AetherOperations.Shared.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $maintenanceServiceOutput $requiredServiceFile) -PathType Leaf)) {
            throw "AETHER Maintenance Service publish artifact is missing: $requiredServiceFile"
        }
    }
    if (Get-ChildItem -LiteralPath $maintenanceServiceOutput -File -Recurse |
        Where-Object { $_.Extension -eq '.pdb' -or $_.Name -match '(^|\.)(Tests|TestHost)(\.|$)' }) {
        throw 'AETHER Maintenance Service publish contains a development or test artifact.'
    }
    $serviceComponent = @($manifest.components | Where-Object {
        $_.componentId -eq 'aether-maintenance-service'
    })
    if ($serviceComponent.Count -ne 1 -or
        $serviceComponent[0].source -ne 'AetherMaintenanceService/AetherMaintenanceService.exe' -or
        !$serviceComponent[0].required -or
        $serviceComponent[0].productId -ne '7B0C30A1-7DB4-45B7-A872-F94664465F40' -or
        $serviceComponent[0].serviceName -ne 'AetherMaintenanceService' -or
        [int]$serviceComponent[0].protocolVersion -ne 1 -or
        $serviceComponent[0].byteLength -ne $null -or $serviceComponent[0].sha256 -ne $null) {
        throw 'Maintenance service must have one required program-manifest-bound component.'
    }
    $maintenanceComponentIds = @(
        'aether-maintenance-host',
        'aether-maintenance-host-entry',
        'aether-maintenance-host-deps',
        'aether-maintenance-host-runtime',
        'aether-maintenance-shared-protocol'
    )
    $maintenanceComponents = @($manifest.components | Where-Object {
        $maintenanceComponentIds -contains $_.componentId
    })
    if ($maintenanceComponents.Count -ne $maintenanceComponentIds.Count) {
        throw 'Maintenance host component manifest is incomplete.'
    }
    foreach ($component in $maintenanceComponents) {
        if ($component.sourceType -ne 'AppRelative' -or
            [IO.Path]::GetFileName([string]$component.source) -ne [string]$component.source -or
            !$component.required -or $component.signatureRequired -or
            $component.installRoot -ne 'Application' -or $component.privilegeLevel -ne 'Machine') {
            throw "Maintenance host component contract is invalid: $($component.componentId)"
        }
        $artifact = Join-Path $maintenanceHostOutput ([string]$component.source)
        if (!(Test-Path -LiteralPath $artifact -PathType Leaf)) {
            throw "Maintenance host publish artifact is missing: $($component.source)"
        }
        $file = Get-Item -LiteralPath $artifact
        $actualHash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($file.Length -ne [long]$component.byteLength -or
            $actualHash -ne [string]$component.sha256) {
            throw "Maintenance host artifact differs from its manifest pin: $($component.source)"
        }
        if ($component.versionField -eq 'FileVersion' -and
            [Diagnostics.FileVersionInfo]::GetVersionInfo($artifact).FileVersion -ne [string]$component.version) {
            throw "Maintenance host file version differs from its manifest pin: $($component.source)"
        }
    }

    & dotnet publish (Join-Path $root 'src\SystemCockpit\SystemCockpit.csproj') @restoreArguments -c Release -p:PublishProfile=PortableBeta `
        "-p:Version=$version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$fileVersion" -p:DebugType=none -p:DebugSymbols=false -o $destination
    if ($LASTEXITCODE -ne 0) { throw 'AETHER publish failed.' }
    foreach ($component in $maintenanceComponents) {
        $source = Join-Path $maintenanceHostOutput ([string]$component.source)
        $target = Join-Path $destination ([string]$component.source)
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            $existingHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
            $sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($existingHash -ne $sourceHash) {
                throw "Maintenance host publish would overwrite a different cockpit artifact: $($component.source)"
            }
        } else {
            Copy-Item -LiteralPath $source -Destination $target
        }
    }
    $maintenanceServiceDirectory = Join-Path $destination 'AetherMaintenanceService'
    New-Item -ItemType Directory -Path $maintenanceServiceDirectory | Out-Null
    foreach ($artifact in Get-ChildItem -LiteralPath $maintenanceServiceOutput -File -Recurse) {
        $relative = $artifact.FullName.Substring($maintenanceServiceOutput.Length).TrimStart('\')
        $target = Join-Path $maintenanceServiceDirectory $relative
        $targetParent = Split-Path $target -Parent
        if (!(Test-Path -LiteralPath $targetParent -PathType Container)) {
            New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $artifact.FullName -Destination $target
    }
    $publishedManifest = Join-Path $destination 'Aether\component-manifest.json'
    if (!(Test-Path -LiteralPath $publishedManifest -PathType Leaf) -or
        (Get-FileHash -LiteralPath $publishedManifest -Algorithm SHA256).Hash.ToLowerInvariant() -ne $manifestHash) {
        throw 'Published component manifest does not match the compiled trust pin.'
    }
    $maintenanceExecutable = Join-Path $destination 'AetherMaintenanceHost.exe'
    if (!(Test-Path -LiteralPath $maintenanceExecutable -PathType Leaf) -or
        (Get-Item -LiteralPath $maintenanceExecutable).Length -eq 0) {
        throw 'AETHER Maintenance Host executable is missing or empty.'
    }
    & dotnet publish (Join-Path $root 'src\AetherClient.Service\AetherClient.Service.csproj') @restoreArguments -c Release -r win-x64 --self-contained true `
        "-p:Version=$version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$fileVersion" -p:DebugType=none -p:DebugSymbols=false -o (Join-Path $destination 'ManagedClient')
    if ($LASTEXITCODE -ne 0) { throw 'Managed client publish failed.' }
    & dotnet publish (Join-Path $root 'src\AetherLocalAiSetup\AetherLocalAiSetup.csproj') @restoreArguments -c Release -r win-x64 --self-contained true `
        "-p:Version=$version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$fileVersion" -p:DebugType=none -p:DebugSymbols=false -o (Join-Path $destination 'AetherLocalAiSetup')
    if ($LASTEXITCODE -ne 0) { throw 'Local AI setup helper publish failed.' }
    foreach ($script in @('Configure-ManagedClient.ps1', 'Manage-ClientService.ps1',
        'Assert-ServiceFilesProtected.ps1', 'Aether-InstallationLifecycle.ps1',
        'Uninstall-Aether.ps1', 'Repair-AetherStartMenu.ps1', 'aether-install.id')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $destination
    }
    & dotnet publish (Join-Path $root 'src\AetherScreensaver\AetherScreensaver.csproj') @restoreArguments -c Release -r win-x64 --self-contained true `
        "-p:Version=$version" "-p:AssemblyVersion=$assemblyVersion" "-p:FileVersion=$fileVersion" -p:DebugType=none -p:DebugSymbols=false -o $temporary
    if ($LASTEXITCODE -ne 0) { throw 'Screensaver publish failed.' }
    foreach ($name in @('AetherScreensaver.dll', 'AetherScreensaver.deps.json', 'AetherScreensaver.runtimeconfig.json')) {
        Copy-Item -LiteralPath (Join-Path $temporary $name) -Destination $destination
    }
    Copy-Item -LiteralPath (Join-Path $temporary 'AetherScreensaver.exe') -Destination (Join-Path $destination 'AetherMainboard.scr')
    if ((Get-FileHash -LiteralPath (Join-Path $destination 'SystemCockpit.dll')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $temporary 'SystemCockpit.dll')).Hash) {
        throw 'Screensaver was compiled against a different AETHER binary.'
    }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual C++ Build Tools/vswhere required for the Windows SCR discovery launcher.' }
    $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$visualStudio) { throw 'Visual C++ x64 tools not found for SCR discovery launcher.' }
    $environment = Join-Path $visualStudio 'VC\Auxiliary\Build\vcvars64.bat'
    $source = Join-Path $root 'src\AetherScreensaver'
    & $env:ComSpec /c "call `"$environment`" >nul && cd /d `"$source`" && rc /nologo /fo `"$temporary\Launcher.res`" Launcher.rc && cl /nologo /O1 /MT /W4 /WX /DUNICODE /D_UNICODE /Fo`"$temporary\Launcher.obj`" Launcher.c `"$temporary\Launcher.res`" /link /SUBSYSTEM:WINDOWS /OUT:`"$destination\Aether.scr`" user32.lib advapi32.lib"
    if ($LASTEXITCODE -ne 0) { throw 'Native Windows SCR discovery launcher build failed.' }
    $componentManifestPath = Join-Path $destination 'Aether\component-manifest.json'
    $programManifestPath = New-AetherProgramFilesManifest -PackageDirectory $destination `
        -ComponentManifestPath $componentManifestPath -ProductVersion $version -FileVersion $fileVersion
    Write-Output "Published AETHER, Maintenance Service, and unprivileged SCR sharing the self-contained runtime: $destination"
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Recurse -Force }
}
