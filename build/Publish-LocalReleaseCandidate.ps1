param(
    [Parameter(Mandatory=$true)]
    [string]$OutputDirectory,
    [switch]$NoRestore,
    [switch]$SkipGateA,
    [string]$InnoSetupCompiler = '',
    [string]$PortablePublishScript = '',
    [string]$ServerPublishScript = '',
    [string]$BuildArtifactsPath = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'AetherPackagingContract.ps1')
. (Join-Path $PSScriptRoot 'AetherReleaseHygiene.ps1')
$profile = [xml](Get-Content -LiteralPath (Join-Path $root 'src\SystemCockpit\Properties\PublishProfiles\PortableBeta.pubxml') -Raw)
$version = [string]$profile.Project.PropertyGroup.Version
$fileVersion = [string]$profile.Project.PropertyGroup.FileVersion
if ($version -ne '0.9.0-beta.1') { throw "Unexpected Beta release version: $version" }

function Find-InnoCompiler {
    param([string]$Requested)
    if ($Requested) {
        if (Test-Path -LiteralPath $Requested -PathType Leaf) { return (Resolve-Path $Requested).Path }
        return $null
    }
    foreach ($candidate in @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    )) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return (Resolve-Path $candidate).Path
        }
    }
    return $null
}

function Write-PackagingLog {
    param([string]$LogPath, [string]$Text)
    $stamp = [DateTimeOffset]::UtcNow.ToString('O')
    Add-Content -LiteralPath $LogPath -Encoding utf8 -Value "[$stamp] $Text"
}

function Assert-DirectoryContains {
    param([string]$Directory, [string[]]$RequiredFiles, [string]$Label)
    if (!(Test-Path -LiteralPath $Directory -PathType Container)) {
        throw "$Label publish directory is missing: $Directory"
    }
    foreach ($relative in $RequiredFiles) {
        $file = Join-Path $Directory $relative
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "$Label publish is missing or empty: $relative"
        }
    }
}

function Copy-QualifiedNemotronRuntime {
    param([string]$PublishDirectory)

    $runtimeRoot = Join-Path $env:LOCALAPPDATA 'AETHER\LocalAI.Acceptance\llama-cpp-b12631-cuda13.5-f7a6ce42'
    $sourceManifestPath = Join-Path $runtimeRoot 'runtime-manifest.json'
    $manifestPath = Join-Path $workRoot 'product-runtime-manifest.json'
    $componentManifestPath = Join-Path $PublishDirectory 'Aether\component-manifest.json'
    if (!(Test-Path -LiteralPath $componentManifestPath -PathType Leaf)) {
        throw 'Published component manifest is missing before qualified runtime packaging.'
    }

    $componentManifest = Get-Content -LiteralPath $componentManifestPath -Raw | ConvertFrom-Json
    $runtimeComponent = Get-AetherRuntimeManifestComponent -ComponentManifest $componentManifest
    New-AetherProductRuntimeManifest -SourcePath $sourceManifestPath -DestinationPath $manifestPath
    $manifestTarget = Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
        -SourcePath $manifestPath -PackageDirectory $PublishDirectory

    $manifestJson = [IO.File]::ReadAllText($manifestPath, [Text.UTF8Encoding]::new($true))
    $entries = $manifestJson | ConvertFrom-Json
    if (!$entries.Count) { throw 'Qualified Nemotron runtime manifest contains no files.' }

    $targetRoot = Split-Path -Path $manifestTarget -Parent
    $targetRuntime = Join-Path $targetRoot 'runtime'
    [IO.Directory]::CreateDirectory($targetRuntime) | Out-Null
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $entries) {
        $nameProperty = $entry.PSObject.Properties['name']
        if ($null -eq $nameProperty -or $nameProperty.Value -is [System.Array]) {
            throw 'Qualified runtime manifest entry name is missing or is an array.'
        }
        $name = [string]$nameProperty.Value
        if ([string]::IsNullOrWhiteSpace($name) -or
            [IO.Path]::GetFileName($name) -cne $name -or
            $name -match '[\s\x00-\x1f]' -or !$seen.Add($name)) {
            throw 'Invalid or duplicate Nemotron runtime filename.'
        }
        $source = Resolve-AetherQualifiedRuntimeSourcePath `
            -RuntimeRoot $runtimeRoot -Entry $entry
        if (((Get-Item -LiteralPath $source).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Runtime source is a reparse point: $name"
        }
        $inputStream = [IO.File]::Open($source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            if ($inputStream.Length -ne [long]$entry.bytes -or
                (Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash -ne [string]$entry.sha256) {
                throw "Qualified Nemotron runtime digest mismatch: $name"
            }
            $inputStream.Position = 0
            $targetPath = Join-Path $targetRuntime $name
            $outputStream = [IO.File]::Open($targetPath,
                [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $inputStream.CopyTo($outputStream) }
            finally { $outputStream.Dispose() }
            $targetFile = Get-Item -LiteralPath $targetPath
            if ($targetFile.Length -ne [long]$entry.bytes -or
                (Get-FileHash -LiteralPath $targetPath -Algorithm SHA256).Hash -ne [string]$entry.sha256) {
                throw "Qualified Nemotron runtime copy differs from its manifest: $name"
            }
        }
        finally { $inputStream.Dispose() }
    }
    if (!$seen.Contains('llama-server.exe')) { throw 'Qualified Nemotron runtime executable is missing.' }
    return $true
}

$rc = [IO.Path]::GetFullPath($OutputDirectory)
$parent = Split-Path $rc -Parent
if (Test-Path -LiteralPath $rc) {
    throw "Der Zielordner existiert bereits. Es wurden keine Dateien verändert: $rc"
}
if (!$parent) { throw 'OutputDirectory has no parent directory.' }

$workRoot = ''
$logPath = ''
$staging = ''
$previousArtifactsPath = [Environment]::GetEnvironmentVariable('ArtifactsPath', 'Process')
try {
    if (!(Test-Path -LiteralPath $parent -PathType Container)) {
        [IO.Directory]::CreateDirectory($parent) | Out-Null
    }
    $workRoot = Join-Path $parent ('.AetherRC-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.Directory]::CreateDirectory($workRoot) | Out-Null
    $staging = Join-Path $workRoot 'rc'
    [IO.Directory]::CreateDirectory($staging) | Out-Null
    $logPath = Join-Path $workRoot 'packaging.log'
    [IO.File]::WriteAllText($logPath, '', [Text.UTF8Encoding]::new($false))

    Write-PackagingLog $logPath "START output=$rc version=$version"

    if (!(Test-Path -LiteralPath (Join-Path $root 'SystemCockpit.slnx') -PathType Leaf)) {
        throw "Repository or solution is missing: $root"
    }

    $iscc = Find-InnoCompiler $InnoSetupCompiler
    if (!$iscc) {
        throw 'Inno Setup compiler ISCC.exe was not found. Packaging stopped before publish or setup work.'
    }
    Write-PackagingLog $logPath "ISCC=$iscc"

    $buildArtifacts = if ($BuildArtifactsPath) {
        [IO.Path]::GetFullPath($BuildArtifactsPath)
    } else {
        Join-Path $workRoot 'build-artifacts'
    }
    $repositoryPrefix = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
    if ($buildArtifacts.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or
        $buildArtifacts.StartsWith($repositoryPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Release build artifacts must be isolated outside the repository.'
    }
    if (Test-Path -LiteralPath (Join-Path $buildArtifacts 'bin')) {
        throw 'Release build artifacts contain previous binaries; use a fresh isolated output.'
    }
    if ($NoRestore -and !(Test-Path -LiteralPath (Join-Path $buildArtifacts 'obj') -PathType Container)) {
        throw 'NoRestore requires pre-restored assets in the isolated build artifacts path.'
    }
    $env:ArtifactsPath = $buildArtifacts

    $drive = Get-PSDrive -Name ((Split-Path -Qualifier $rc).TrimEnd(':')) -ErrorAction SilentlyContinue
    if ($drive -and $drive.Free -lt 2GB) {
        throw "Insufficient free disk space for packaging; available=$($drive.Free) bytes."
    }

    if (!$SkipGateA) {
        Write-PackagingLog $logPath 'GateA start'
        & dotnet build (Join-Path $root 'SystemCockpit.slnx') -c Release $(if($NoRestore){'--no-restore'})
        if ($LASTEXITCODE -ne 0) { throw 'Gate A solution build failed.' }
        & dotnet (Join-Path $root 'tests\SystemCockpit.Tests\bin\Release\net10.0-windows\SystemCockpit.Tests.dll')
        if ($LASTEXITCODE -ne 0) { throw 'Gate A Cockpit tests failed.' }
        & dotnet (Join-Path $root 'tests\AetherManager.Tests\bin\Release\net10.0-windows\AetherManager.Tests.dll')
        if ($LASTEXITCODE -ne 0) { throw 'Gate A manager tests failed.' }
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tests\Verify-Setup.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'Gate A setup tests failed.' }
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tests\Verify-Uninstall.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'Gate A uninstall tests failed.' }
        Write-PackagingLog $logPath 'GateA passed'
    }

    $portablePublish = Join-Path $workRoot 'portable'
    $serverPublish = Join-Path $workRoot 'server'
    $setupOutput = Join-Path $workRoot 'setup'
    [IO.Directory]::CreateDirectory($setupOutput) | Out-Null

    $portableScript = if ($PortablePublishScript) { (Resolve-Path $PortablePublishScript).Path } else {
        Join-Path $PSScriptRoot 'Publish-Beta.ps1'
    }
    $serverScript = if ($ServerPublishScript) { (Resolve-Path $ServerPublishScript).Path } else {
        Join-Path $PSScriptRoot 'Publish-Manager.ps1'
    }

    Write-PackagingLog $logPath "Portable publish start=$portablePublish"
    & $portableScript -NoRestore:$NoRestore -OutputDirectory $portablePublish
    if ($LASTEXITCODE -ne 0) { throw 'Portable publish failed.' }
    Copy-QualifiedNemotronRuntime $portablePublish | Out-Null
    Write-PackagingLog $logPath 'Qualified Nemotron runtime included after component-pin verification'
    $portableComponentManifest = Join-Path $portablePublish 'Aether\component-manifest.json'
    New-AetherProgramFilesManifest -PackageDirectory $portablePublish `
        -ComponentManifestPath $portableComponentManifest -ProductVersion $version -FileVersion $fileVersion |
        Out-Null
    $componentManifest = Get-Content -LiteralPath $portableComponentManifest -Raw | ConvertFrom-Json
    Assert-AetherRequiredAppRelativeComponents -PackageDirectory $portablePublish `
        -Components @($componentManifest.components)
    Assert-AetherProgramFilesManifest -PackageDirectory $portablePublish
    Write-PackagingLog $logPath 'Final program-files manifest and required AppRelative components passed'
    Assert-DirectoryContains $portablePublish @(
        'SystemCockpit.exe',
        'SystemCockpit.dll',
        'Aether.scr',
        'AetherMainboard.scr'
    ) 'Portable'
    Write-PackagingLog $logPath 'Portable publish passed'

    Write-PackagingLog $logPath "Server publish start=$serverPublish"
    & $serverScript -NoRestore:$NoRestore -OutputDirectory $serverPublish
    if ($LASTEXITCODE -ne 0) { throw 'Server publish failed.' }
    Assert-DirectoryContains $serverPublish @(
        'AetherManager.Server.dll',
        'AetherManager.Server.exe',
        'appsettings.json'
    ) 'Server'
    Write-PackagingLog $logPath 'Server publish passed'

    Assert-AetherHygienicDirectory -Directory $portablePublish -RepositoryRoot $root
    Assert-AetherHygienicDirectory -Directory $serverPublish -RepositoryRoot $root
    if ((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'AetherCockpit.iss') -Algorithm SHA256).Hash -ne
        '8d07627e5b923d2aea6775221f9b2b0518f78be43825cb310d28e852bd4ddb52') {
        throw 'Installer inputs changed; review and update the release hygiene input contract.'
    }
    foreach ($input in @(
        'build\AetherCockpit.iss', 'build\aether-installer-welcome.bmp',
        'build\aether-installer-small.bmp', 'build\Manage-ClientService.ps1',
        'build\Invoke-AetherInstallationLifecycle.ps1', 'build\Uninstall-Aether.ps1',
        'build\Aether-InstallationLifecycle.ps1', 'src\SystemCockpit\Assets\aether.ico'
    )) {
        Assert-AetherHygienicFile -Path (Join-Path $root $input) -Name $input -RepositoryRoot $root
    }
    Write-PackagingLog $logPath 'Setup inputs and release staging hygiene passed'

    $setupName = "AETHER-$version-Setup-win-x64.exe"
    $setupSource = Join-Path $setupOutput $setupName
    $iss = Join-Path $PSScriptRoot 'AetherCockpit.iss'
    Write-PackagingLog $logPath "Setup publish start=$setupSource"
    $isccArguments = @(
        "/DPublishDir=$portablePublish",
        "/DOutputDir=$setupOutput",
        "/DSetupOutputBaseFilename=$([IO.Path]::GetFileNameWithoutExtension($setupName))",
        "/O$setupOutput",
        $iss
    )
    $isccOutput = & $iscc @isccArguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Setup build failed:`n$($isccOutput -join [Environment]::NewLine)"
    }
    if (!(Test-Path -LiteralPath $setupSource -PathType Leaf) -or (Get-Item -LiteralPath $setupSource).Length -eq 0) {
        throw "Setup output is missing or empty: $setupName"
    }
    Write-PackagingLog $logPath 'Setup publish passed'

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $portableName = "AETHER-$version-Portable-win-x64.zip"
    $serverName = "AETHER-$version-Server-win-x64.zip"
    $portableZip = Join-Path $staging $portableName
    $serverZip = Join-Path $staging $serverName
    [IO.Compression.ZipFile]::CreateFromDirectory($portablePublish, $portableZip)
    [IO.Compression.ZipFile]::CreateFromDirectory($serverPublish, $serverZip)
    Assert-AetherHygienicZip -Path $portableZip -RepositoryRoot $root
    Assert-AetherHygienicZip -Path $serverZip -RepositoryRoot $root

    Copy-Item -LiteralPath $setupSource -Destination (Join-Path $staging $setupName) -Force
    foreach ($file in @(
        (Join-Path $staging $setupName),
        $portableZip,
        $serverZip
    )) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "Final artifact is missing or empty: $file"
        }
    }

    foreach ($zipPath in @($portableZip, $serverZip)) {
        try {
            $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
            if ($zip.Entries.Count -eq 0) { throw 'ZIP contains no entries.' }
            $zip.Dispose()
        }
        catch {
            throw "ZIP validation failed for $zipPath : $($_.Exception.Message)"
        }
    }

    $branch = (& git -C $root branch --show-current).Trim()
    $head = (& git -C $root rev-parse HEAD).Trim()
    $originMain = try { (& git -C $root rev-parse --verify refs/remotes/origin/main).Trim() } catch { '' }
    $trackedStatus = @(& git -C $root diff --name-only)
    $untrackedStatus = @(& git -C $root ls-files --others --exclude-standard)
    $isDirty = (& git -C $root status --porcelain).Length -gt 0
    $setupInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $staging $setupName))
    $artifactHashes = @{}
    foreach ($file in Get-ChildItem -LiteralPath $staging -File |
        Where-Object { $_.Extension -in '.exe','.zip' } | Sort-Object Name) {
        $artifactHashes[$file.Name] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $sourcePaths = @(& git -C $root -c core.quotepath=false ls-files --cached --others --exclude-standard)
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate the Beta source fingerprint.' }
    $sourceFiles = @(
        foreach ($relative in $sourcePaths | Sort-Object -Unique) {
            $source = Join-Path $root $relative
            if (!(Test-Path -LiteralPath $source -PathType Leaf)) {
                throw "Beta source file is missing: $relative"
            }
            [ordered]@{
                path = $relative
                length = (Get-Item -LiteralPath $source).Length
                sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
    )
    $fingerprintPath = Join-Path $workRoot 'source-fingerprint.json'
    [IO.File]::WriteAllText($fingerprintPath,
        (ConvertTo-Json -InputObject $sourceFiles -Depth 6 -Compress), [Text.UTF8Encoding]::new($false))
    $fingerprintHash = (Get-FileHash -LiteralPath $fingerprintPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $manifest = [ordered]@{
        version = $version
        createdAt = [DateTimeOffset]::UtcNow
        scope = 'public unsigned beta'
        releaseChannel = 'beta'
        prerelease = $true
        codeSigned = $false
        codeSigningStatus = 'CODE SIGNING NOT CURRENTLY AVAILABLE'
        gitBranch = $branch
        gitCommit = $head
        originMain = $originMain
        workingTreeClean = (!$isDirty)
        sourceState = if ($isDirty) { 'dirty-beta-validation' } else { 'clean' }
        sourceFingerprintSha256 = $fingerprintHash
        sourceFileCount = $sourceFiles.Count
        changedTrackedFileCount = $trackedStatus.Count
        untrackedFileCount = $untrackedStatus.Count
        buildConfiguration = 'Release'
        platform = 'win-x64'
        dotnetVersion = (& dotnet --version).Trim()
        setupFileName = $setupName
        portableFileName = $portableName
        serverFileName = $serverName
        setupFileVersion = $setupInfo.FileVersion
        setupProductVersion = $setupInfo.ProductVersion
        artifacts = $artifactHashes
        githubUpload = $false
        openGates = @(
            'real Beta setup, startup health and upgrade commit',
            'installed authenticated health smoke',
            'controlled service stop',
            'verified release commit and GitHub prerelease publication'
        )
    }
    [IO.File]::WriteAllText((Join-Path $staging 'BETA-RELEASE-MANIFEST.json'),
        ($manifest | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))

    $manifestObject = Get-Content -LiteralPath (Join-Path $staging 'BETA-RELEASE-MANIFEST.json') -Raw | ConvertFrom-Json
    if ($manifestObject.gitCommit -ne $head -or $manifestObject.setupFileName -ne $setupName) {
        throw 'Manifest validation failed.'
    }
    $sumFile = Join-Path $staging 'SHA256SUMS.txt'
    $lines = foreach ($file in Get-ChildItem -LiteralPath $staging -File | Sort-Object Name) {
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $file.Name
    }
    [IO.File]::WriteAllLines($sumFile, [string[]]$lines, [Text.UTF8Encoding]::new($false))
    foreach ($line in Get-Content -LiteralPath $sumFile) {
        if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw "Invalid SHA256SUMS line: $line" }
        $hash = $Matches[1]
        $name = $Matches[2]
        $actual = (Get-FileHash -LiteralPath (Join-Path $staging $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($hash -ne $actual) { throw "SHA256 mismatch: $name" }
    }
    Assert-AetherHygienicFile -Path (Join-Path $staging 'BETA-RELEASE-MANIFEST.json') `
        -Name 'BETA-RELEASE-MANIFEST.json' -RepositoryRoot $root
    Assert-AetherHygienicFile -Path $sumFile -Name 'SHA256SUMS.txt' -RepositoryRoot $root

    if (Test-Path -LiteralPath $rc) {
        throw "Der Zielordner wurde während des Builds erstellt und bleibt unverändert: $rc"
    }
    Move-Item -LiteralPath $staging -Destination $rc
    Write-PackagingLog $logPath "SUCCESS output=$rc"
    Write-Output "AETHER $version BETA PACKAGING GATE PASSED: $rc"
}
catch {
    if ($logPath) {
        $line = $_.InvocationInfo.ScriptLineNumber
        $position = $_.InvocationInfo.PositionMessage
        Write-PackagingLog $logPath ("FAIL line=$line message=$($_.Exception.Message)")
        if ($position) { Write-PackagingLog $logPath ("POSITION " + ($position -replace '[\r\n]+', ' ')) }
    }
    Write-Error $_
    exit 1
}
finally {
    [Environment]::SetEnvironmentVariable('ArtifactsPath', $previousArtifactsPath, 'Process')
}
