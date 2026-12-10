$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$publisherPath = Join-Path $root 'build\Publish-Beta.ps1'
$dotnet = Join-Path $root '.dotnet\dotnet.exe'
$manifestPath = Join-Path $root 'config\aether-component-manifest.json'
$expectedHash = '00ddfb0996eb3c1ef616defab1b6b5188dbc7be818f8f868823c8a9962978721'
$expectedLength = 33025L
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('AetherMaintenanceHostRestoreContract-' + [guid]::NewGuid().ToString('N'))
$locationPushed = $false

function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Get-RepoStatus {
    $lines = @(& git -C $root status --porcelain=v1 -uall)
    if ($LASTEXITCODE -ne 0) { throw 'Could not capture the repository worktree status.' }
    return ($lines -join "`n")
}

function Get-RepoBuildFingerprint {
    $directories = @(
        (Join-Path $root 'src\AetherMaintenanceHost'),
        (Join-Path $root 'src\AetherOperations.Shared')
    )
    $entries = @(
        foreach ($directory in $directories) {
            Get-ChildItem -LiteralPath $directory -File -Force -Recurse |
                Sort-Object -Property FullName |
                ForEach-Object {
                    [ordered]@{
                        path = $_.FullName
                        length = [long]$_.Length
                        lastWriteUtcTicks = $_.LastWriteTimeUtc.Ticks
                        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                    }
                }
        }
    )
    return ConvertTo-Json -InputObject $entries -Depth 4 -Compress
}

function Copy-ProjectSources([string]$Source, [string]$Destination) {
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($Source)) {
        $name = [IO.Path]::GetFileName($entry)
        if ($name -in @('bin', 'obj')) { continue }
        $target = Join-Path $Destination $name
        if ([IO.Directory]::Exists($entry)) {
            Copy-ProjectSources $entry $target
        } else {
            Copy-Item -LiteralPath $entry -Destination $target | Out-Null
        }
    }
}

function New-IsolatedProjects([string]$Name) {
    $sourceRoot = Join-Path $testRoot $Name
    $hostSource = Join-Path $root 'src\AetherMaintenanceHost'
    $sharedSource = Join-Path $root 'src\AetherOperations.Shared'
    $hostDestination = Join-Path $sourceRoot 'src\AetherMaintenanceHost'
    $sharedDestination = Join-Path $sourceRoot 'src\AetherOperations.Shared'
    Copy-ProjectSources $hostSource $hostDestination
    Copy-ProjectSources $sharedSource $sharedDestination
    $forbiddenDirectories = @(Get-ChildItem -LiteralPath $sourceRoot -Directory -Force -Recurse |
        Where-Object { $_.Name -in @('bin', 'obj') })
    Assert ($forbiddenDirectories.Count -eq 0) "$Name source copy contains bin or obj directories."
    return [pscustomobject]@{
        Root = $sourceRoot
        HostProject = Join-Path $hostDestination 'AetherMaintenanceHost.csproj'
        Assets = Join-Path $hostDestination 'obj\project.assets.json'
    }
}

function Get-HostProperties([string]$Version) {
    return @(
        '-p:Configuration=Release'
        "-p:Version=$Version"
        "-p:AssemblyVersion=$script:assemblyVersion"
        "-p:FileVersion=$script:fileVersion"
        '-p:DebugType=none'
        '-p:DebugSymbols=false'
    )
}

function Invoke-DotNet([string]$Label, [string[]]$Arguments) {
    Write-Host ("COMMAND [{0}]: {1} {2}" -f $Label, $script:dotnet, ($Arguments -join ' '))
    $output = & $script:dotnet @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    foreach ($line in $output) { Write-Host $line }
    Write-Host ("EXITCODE [{0}]: {1}" -f $Label, $exitCode)
    return [pscustomobject]@{ ExitCode = $exitCode }
}

function Get-SharedVersion([string]$Path) {
    $assets = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -ErrorAction Stop
    $libraries = @($assets.libraries.PSObject.Properties |
        Where-Object { $_.Name -like 'AetherOperations.Shared/*' })
    Assert ($libraries.Count -eq 1) "Expected exactly one Shared library in '$Path'."
    return $libraries[0].Name.Substring('AetherOperations.Shared/'.Length)
}

function Test-ManifestPin([string]$Path, [long]$Length, [string]$Hash) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $file = Get-Item -LiteralPath $Path
    $actualHash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    return [long]$file.Length -eq $Length -and $actualHash -eq $Hash
}

function Assert-PinMismatch([string]$Path, [string]$Scenario) {
    $file = Get-Item -LiteralPath $Path -ErrorAction Stop
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert ($file.Length -ne $script:expectedLength -or $hash -ne $script:expectedHash) `
        "$Scenario unexpectedly matched the pinned deps.json."
    Write-Host "PASS: $Scenario rejected by the existing deps.json pin (SHA-256=$hash; ByteLength=$($file.Length))."
}

function Assert-PinnedDeps([string]$Path, [string]$Scenario) {
    Assert (Test-ManifestPin $Path $script:expectedLength $script:expectedHash) `
        "$Scenario did not match the existing deps.json hash and ByteLength."
    $sharedVersion = Get-SharedVersion $Path
    Assert ($sharedVersion -eq '0.9.0-beta.1') "$Scenario contains unexpected Shared version $sharedVersion."
    Write-Host "PASS: $Scenario has Shared 0.9.0-beta.1 and the pinned deps.json hash/ByteLength."
}

try {
    if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) {
        throw "Repository-local .NET SDK host is missing: $dotnet"
    }
    $sdk = & $dotnet --version
    $sdkExitCode = $LASTEXITCODE
    Assert ($sdkExitCode -eq 0 -and $sdk.Trim() -eq '10.0.404') `
        "Repository SDK contract failed (exit code $sdkExitCode; version $sdk)."

    $profile = [xml](Get-Content -LiteralPath (
        Join-Path $root 'src\SystemCockpit\Properties\PublishProfiles\PortableBeta.pubxml') -Raw)
    $script:assemblyVersion = [string]$profile.Project.PropertyGroup.AssemblyVersion
    $script:fileVersion = [string]$profile.Project.PropertyGroup.FileVersion
    $version = [string]$profile.Project.PropertyGroup.Version
    Assert ($version -eq '0.9.0-beta.1' -and $script:assemblyVersion -eq '0.9.0.0' -and
        $script:fileVersion -eq '0.9.0.1') 'Portable Beta version properties changed unexpectedly.'

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -ErrorAction Stop
    $depsComponent = @($manifest.components | Where-Object {
        $_.componentId -eq 'aether-maintenance-host-deps'
    })
    Assert ($depsComponent.Count -eq 1 -and $depsComponent[0].sha256 -eq $expectedHash -and
        [long]$depsComponent[0].byteLength -eq $expectedLength) `
        'The existing maintenance-host deps.json pin is missing or changed.'
    $publisherText = Get-Content -LiteralPath $publisherPath -Raw
    $tokens = $null
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseFile(
        $publisherPath, [ref]$tokens, [ref]$parseErrors) | Out-Null
    Assert ($parseErrors.Count -eq 0) 'Publish-Beta.ps1 has PowerShell syntax errors.'

    $propertyBlock = [regex]::Match($publisherText,
        '(?s)\$maintenanceHostProperties\s*=\s*@\((?<properties>.*?)\)')
    Assert ($propertyBlock.Success) 'Shared host restore/publish property vector is missing.'
    foreach ($property in @(
        "'-p:Configuration=Release'",
        '"-p:Version=$version"',
        '"-p:AssemblyVersion=$assemblyVersion"',
        '"-p:FileVersion=$fileVersion"',
        "'-p:DebugType=none'",
        "'-p:DebugSymbols=false'"
    )) {
        Assert ($propertyBlock.Groups['properties'].Value.Contains($property)) `
            "The shared host property vector is missing $property."
    }
    $restoreCommand = '& dotnet restore $maintenanceHostProject @maintenanceHostProperties'
    $publishCommand = '& dotnet publish $maintenanceHostProject @restoreArguments @maintenanceHostProperties'
    $restoreIndex = $publisherText.IndexOf($restoreCommand, [StringComparison]::Ordinal)
    $publishIndex = $publisherText.IndexOf($publishCommand, [StringComparison]::Ordinal)
    Assert ($restoreIndex -ge 0 -and $publishIndex -gt $restoreIndex) `
        'NoRestore must restore the host with the shared property vector before publishing it.'
    $restoreSection = $publisherText.Substring($restoreIndex, $publishIndex - $restoreIndex)
    Assert ($publisherText -match '(?s)if\s*\(\$NoRestore\)\s*\{\s*& dotnet restore \$maintenanceHostProject @maintenanceHostProperties' -and
        $restoreSection -match '\$maintenanceHostRestoreExitCode\s*=\s*\$LASTEXITCODE' -and
        $restoreSection -match '\$maintenanceHostRestoreExitCode\s*-ne\s*0') `
        'The NoRestore-specific host restore does not fail closed with its exact exit code.'
    Assert ($publisherText.Contains('$maintenanceHostPublishExitCode = $LASTEXITCODE') -and
        $publisherText.Contains('$maintenanceHostPublishExitCode -ne 0')) `
        'The host publish exit code is not checked explicitly.'
    Assert ($publisherText.Contains('$file.Length -ne [long]$component.byteLength') -and
        $publisherText.Contains('$actualHash -ne [string]$component.sha256')) `
        'The existing host manifest contract must reject both an incorrect length and hash.'
    Write-Host 'PASS: publisher wiring uses one exact property vector, a NoRestore-only pre-publish restore, checked exit codes, and the unchanged hash/length contract.'

    $beforeStatus = Get-RepoStatus
    $beforeBuildFingerprint = Get-RepoBuildFingerprint
    [IO.Directory]::CreateDirectory($testRoot) | Out-Null
    Push-Location -LiteralPath $root
    $locationPushed = $true
    try {
        $stale = New-IsolatedProjects 'default-restore'
        Assert (!(Test-Path -LiteralPath $stale.Assets)) 'Default-restore fixture unexpectedly has assets before restore.'
        $defaultRestore = Invoke-DotNet 'default restore without Beta properties' @(
            'restore', $stale.HostProject, '--nologo'
        )
        Assert ($defaultRestore.ExitCode -eq 0) `
            "Default restore failed with exit code $($defaultRestore.ExitCode)."
        Assert ((Get-SharedVersion $stale.Assets) -eq '1.0.0') `
            'The negative fixture did not reproduce Shared 1.0.0 in the assets graph.'
        $staleOutput = Join-Path $stale.Root 'publish'
        $stalePublish = Invoke-DotNet 'Beta publish with stale default assets' (
            @('publish', $stale.HostProject, '--no-restore') + (Get-HostProperties $version) +
            @('-o', $staleOutput, '--nologo')
        )
        Assert ($stalePublish.ExitCode -eq 0) `
            "The stale-assets publish did not complete as expected (exit code $($stalePublish.ExitCode))."
        $staleDeps = Join-Path $staleOutput 'AetherMaintenanceHost.deps.json'
        Assert ((Get-SharedVersion $staleDeps) -eq '1.0.0') `
            'Beta publish unexpectedly changed the stale Shared assets graph.'
        Assert-PinMismatch $staleDeps 'default restore followed by Beta --no-restore publish'

        $staleRestoreFixed = Invoke-DotNet 'canonical restore after stale assets' (
            @('restore', $stale.HostProject, '--nologo') + (Get-HostProperties $version)
        )
        Assert ($staleRestoreFixed.ExitCode -eq 0) `
            "Canonical restore failed with exit code $($staleRestoreFixed.ExitCode)."
        Assert ((Get-SharedVersion $stale.Assets) -eq '0.9.0-beta.1') `
            'Canonical restore did not replace the stale Shared 1.0.0 graph.'
        $repairedOutput = Join-Path $stale.Root 'publish-canonical'
        $repairedPublish = Invoke-DotNet 'Beta publish with canonical restored assets' (
            @('publish', $stale.HostProject, '--no-restore') + (Get-HostProperties $version) +
            @('-o', $repairedOutput, '--nologo')
        )
        Assert ($repairedPublish.ExitCode -eq 0) `
            "Canonical no-restore publish failed with exit code $($repairedPublish.ExitCode)."
        Assert-PinnedDeps (Join-Path $repairedOutput 'AetherMaintenanceHost.deps.json') `
            'canonical restore followed by Beta --no-restore publish'

        $wrongVersion = New-IsolatedProjects 'wrong-version'
        $wrongRestore = Invoke-DotNet 'restore with wrong Version property' (
            @('restore', $wrongVersion.HostProject, '--nologo') + (Get-HostProperties '0.9.0-beta.2')
        )
        Assert ($wrongRestore.ExitCode -eq 0) `
            "Wrong-version restore failed with exit code $($wrongRestore.ExitCode)."
        Assert ((Get-SharedVersion $wrongVersion.Assets) -eq '0.9.0-beta.2') `
            'Wrong-version restore did not place the wrong version in the Shared assets graph.'
        $wrongOutput = Join-Path $wrongVersion.Root 'publish'
        $wrongPublish = Invoke-DotNet 'Beta publish with wrong-version assets' (
            @('publish', $wrongVersion.HostProject, '--no-restore') + (Get-HostProperties $version) +
            @('-o', $wrongOutput, '--nologo')
        )
        Assert ($wrongPublish.ExitCode -eq 0) `
            "Wrong-version assets publish failed with exit code $($wrongPublish.ExitCode)."
        Assert-PinMismatch (Join-Path $wrongOutput 'AetherMaintenanceHost.deps.json') `
            'wrong Version property in restored assets'

        $missing = New-IsolatedProjects 'missing-assets'
        Assert (!(Test-Path -LiteralPath $missing.Assets)) 'Missing-assets fixture unexpectedly has a project.assets.json.'
        $missingOutput = Join-Path $missing.Root 'publish-without-assets'
        $missingPublish = Invoke-DotNet 'publish --no-restore with missing assets' (
            @('publish', $missing.HostProject, '--no-restore') + (Get-HostProperties $version) +
            @('-o', $missingOutput, '--nologo')
        )
        Assert ($missingPublish.ExitCode -ne 0) 'Publish --no-restore accepted a missing project.assets.json.'
        Assert (!(Test-Path -LiteralPath (Join-Path $missingOutput 'AetherMaintenanceHost.deps.json'))) `
            'Missing-assets publish unexpectedly produced deps.json.'
        $missingRestore = Invoke-DotNet 'canonical restore with missing assets' (
            @('restore', $missing.HostProject, '--nologo') + (Get-HostProperties $version)
        )
        Assert ($missingRestore.ExitCode -eq 0) `
            "Canonical restore with missing assets failed with exit code $($missingRestore.ExitCode)."
        $missingCorrectOutput = Join-Path $missing.Root 'publish-canonical'
        $missingCorrectPublish = Invoke-DotNet 'no-restore publish after canonical missing-assets restore' (
            @('publish', $missing.HostProject, '--no-restore') + (Get-HostProperties $version) +
            @('-o', $missingCorrectOutput, '--nologo')
        )
        Assert ($missingCorrectPublish.ExitCode -eq 0) `
            "No-restore publish after canonical restore failed with exit code $($missingCorrectPublish.ExitCode)."
        $goodDeps = Join-Path $missingCorrectOutput 'AetherMaintenanceHost.deps.json'
        Assert-PinnedDeps $goodDeps 'missing-assets fail-closed and explicit canonical restore'

        $tamperedDeps = Join-Path $testRoot 'tampered-deps.json'
        $bytes = [IO.File]::ReadAllBytes($goodDeps)
        $bytes[0] = $bytes[0] -bxor 1
        [IO.File]::WriteAllBytes($tamperedDeps, $bytes)
        Assert (!(Test-ManifestPin $tamperedDeps $expectedLength $expectedHash)) `
            'A deps.json with an incorrect hash was accepted.'
        Assert (!(Test-ManifestPin $goodDeps ($expectedLength + 1) $expectedHash)) `
            'A deps.json with an incorrect ByteLength was accepted.'
        Write-Host 'PASS: wrong deps.json hash and wrong ByteLength are rejected independently.'
    } finally {
        Pop-Location
        $locationPushed = $false
    }

    $previousDotnetCalls = Get-Variable -Name dotnetCalls -Scope Global -ErrorAction SilentlyContinue
    $hadPreviousDotnetCalls = $null -ne $previousDotnetCalls
    $previousDotnetCallsValue = if ($hadPreviousDotnetCalls) { $previousDotnetCalls.Value } else { $null }
    $global:dotnetCalls = [Collections.Generic.List[object]]::new()
    function dotnet {
        [void]$global:dotnetCalls.Add([pscustomobject]@{
            Arguments = @($args | ForEach-Object { [string]$_ })
            ProcessId = $PID
        })
        $global:LASTEXITCODE = 73
        Write-Output 'Injected restore failure.'
    }
    $failureOutputDirectory = Join-Path $testRoot 'publisher-failure-output'
    $publisherFailure = $null
    $capturedDotnetCalls = $null
    try {
        & $publisherPath -NoRestore -OutputDirectory $failureOutputDirectory 2>&1 | Out-Null
        throw 'Publisher unexpectedly accepted the injected restore failure.'
    } catch {
        $publisherFailure = $_
    } finally {
        $capturedDotnetCalls = $global:dotnetCalls
        Remove-Item Function:\dotnet -ErrorAction SilentlyContinue
        if ($hadPreviousDotnetCalls) {
            Set-Variable -Name dotnetCalls -Scope Global -Value $previousDotnetCallsValue
        } else {
            Remove-Variable -Name dotnetCalls -Scope Global -ErrorAction SilentlyContinue
        }
    }
    Assert ($publisherFailure.Exception.Message -match 'restore failed \(exit code 73\)') `
        "Publisher did not report the exact injected restore exit code: $($publisherFailure.Exception.Message)"
    Assert ($capturedDotnetCalls.Count -eq 1) `
        'Publisher did not make exactly one captured dotnet invocation before stopping.'
    $capturedRestore = $capturedDotnetCalls[0]
    Assert ($capturedRestore.ProcessId -eq $PID) `
        'The injected dotnet invocation crossed a process boundary.'
    $capturedArguments = [string[]]$capturedRestore.Arguments
    $normalizedArguments = [Collections.Generic.List[string]]::new()
    for ($index = 0; $index -lt $capturedArguments.Length; $index++) {
        if ($capturedArguments[$index] -eq '-p:' -and $index + 1 -lt $capturedArguments.Length) {
            $normalizedArguments.Add('-p:' + $capturedArguments[$index + 1])
            $index++
        } else {
            $normalizedArguments.Add($capturedArguments[$index])
        }
    }
    $expectedHostProject = Join-Path $root 'src\AetherMaintenanceHost\AetherMaintenanceHost.csproj'
    Assert ($normalizedArguments.Count -ge 2 -and
        $normalizedArguments[0] -eq 'restore' -and
        $normalizedArguments[1] -eq $expectedHostProject) `
        'The captured invocation was not the targeted maintenance-host restore.'
    foreach ($property in (Get-HostProperties $version)) {
        Assert ($normalizedArguments.Contains($property)) `
            "The captured restore omitted the expected property $property."
    }
    Write-Host 'PASS: exactly one same-process maintenance-host restore was captured with all Beta properties; no publish followed its failure.'
    Assert (!(Test-Path -LiteralPath $failureOutputDirectory)) `
        'Publisher created a release output after targeted restore failed.'
    Write-Host 'PASS: Publisher preserves restore exit code 73, stops before publish, and creates no success-shaped output.'

    Assert ((Get-RepoStatus) -eq $beforeStatus) 'Targeted tests changed the repository worktree status.'
    Assert ((Get-RepoBuildFingerprint) -eq $beforeBuildFingerprint) `
        'Targeted tests wrote build outputs into the repository host/shared project trees.'
    Write-Host 'PASS: targeted tests produced no repository output outside their isolated TEMP directory.'
    Write-Host 'MAINTENANCE HOST RESTORE CONTRACT TESTS PASSED'
} catch {
    [Console]::Error.WriteLine(
        "MAINTENANCE HOST RESTORE CONTRACT TEST FAILED – STOPPED: $($_.Exception.Message)")
    throw
} finally {
    if ($locationPushed) { Pop-Location }
    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
