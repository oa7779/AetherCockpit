$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$contractPath = Join-Path $root 'build\AetherPackagingContract.ps1'
$publisherPath = Join-Path $root 'build\Publish-LocalReleaseCandidate.ps1'
$betaPublisherPath = Join-Path $root 'build\Publish-Beta.ps1'
. $contractPath
. (Join-Path $root 'build\AetherReleaseHygiene.ps1')

function Assert-Throws {
    param(
        [Parameter(Mandatory = $true)][scriptblock]$Action,
        [Parameter(Mandatory = $true)][string]$Message
    )

    $threw = $false
    try { & $Action }
    catch { $threw = $true }
    if (!$threw) { throw $Message }
}

function New-TestPackage {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string]$ComponentManifestPath
    )

    New-Item -ItemType Directory -Path (Join-Path $Directory 'Aether') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $Directory 'AetherMaintenanceService') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $Directory 'Nemotron') -Force | Out-Null
    $sourceComponentManifest = Get-Content -LiteralPath $ComponentManifestPath -Raw | ConvertFrom-Json
    $fixtureComponents = @($sourceComponentManifest.components | Where-Object {
        $_.componentId -eq 'llama-cpp-runtime-manifest' -or
        $_.componentId -eq 'aether-maintenance-service'
    })
    $fixtureComponentManifest = [ordered]@{
        schemaVersion = 1
        productVersion = $sourceComponentManifest.productVersion
        architecture = 'x64'
        trustMode = $sourceComponentManifest.trustMode
        releaseChannel = $sourceComponentManifest.releaseChannel
        signatureRequired = $sourceComponentManifest.signatureRequired
        components = $fixtureComponents
    }
    $fixtureComponentManifest | ConvertTo-Json -Depth 8 |
        Set-Content -LiteralPath (Join-Path $Directory 'Aether\component-manifest.json') -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $Directory 'SystemCockpit.exe') -Value 'test exe' -NoNewline
    Set-Content -LiteralPath (Join-Path $Directory 'SystemCockpit.dll') -Value 'test dll' -NoNewline
    Set-Content -LiteralPath (Join-Path $Directory 'AetherMaintenanceService\AetherMaintenanceService.exe') `
        -Value 'test service exe' -NoNewline
    Set-Content -LiteralPath (Join-Path $Directory 'AetherMaintenanceService\AetherMaintenanceService.dll') `
        -Value 'test service dll' -NoNewline
    Copy-Item -LiteralPath (Join-Path $root 'build\Uninstall-Aether.ps1') `
        -Destination (Join-Path $Directory 'Uninstall-Aether.ps1')
}

$publisherText = Get-Content -LiteralPath $publisherPath -Raw
$betaPublisherText = Get-Content -LiteralPath $betaPublisherPath -Raw
$contractSource = Get-Content -LiteralPath $contractPath -Raw
$healthProbeSource = Get-Content -LiteralPath (
    Join-Path $root 'src\SystemCockpit\Services\AetherProgramStartupHealthProbe.cs') -Raw
if (!$contractSource.Contains('[Text.UTF8Encoding]::new($false)') -or
    !$contractSource.Contains('New-AetherProgramFilesManifest') -or
    !$healthProbeSource.Contains('NormalizeUtf8JsonBytes(manifestBytes)') -or
    !$healthProbeSource.Contains('0xEF') -or !$healthProbeSource.Contains('0xBB') -or
    !$healthProbeSource.Contains('0xBF')) {
    throw 'Canonical manifest writer or startup health BOM reader contract changed unexpectedly.'
}
if (!$publisherText.Contains('function Copy-QualifiedNemotronRuntime') -or
    !$publisherText.Contains('Copy-AetherPinnedAppRelativeComponent') -or
    !$publisherText.Contains('New-AetherProgramFilesManifest -PackageDirectory $portablePublish') -or
    !$publisherText.Contains('Assert-AetherRequiredAppRelativeComponents -PackageDirectory $portablePublish') -or
    !$publisherText.Contains('Assert-AetherProgramFilesManifest -PackageDirectory $portablePublish') -or
    !$publisherText.Contains('ISCC.exe') -or
    !$betaPublisherText.Contains('New-AetherProgramFilesManifest -PackageDirectory $destination') -or
    $betaPublisherText.Contains('$programFiles = @(Get-ChildItem')) {
    throw 'Packaging scripts do not satisfy the shared fail-closed packaging contract.'
}
$ifBetaAssertIndex = $betaPublisherText.IndexOf(
    'Assert-AetherProgramFilesManifest -PackageDirectory $destination', [StringComparison]::Ordinal)
if ($ifBetaAssertIndex -ge 0) {
    throw 'Publish-Beta performs final required-component validation before the wrapper runtime copy.'
}
$copyIndex = $publisherText.IndexOf('Copy-QualifiedNemotronRuntime $portablePublish', [StringComparison]::Ordinal)
$finalManifestIndex = $publisherText.IndexOf(
    'New-AetherProgramFilesManifest -PackageDirectory $portablePublish', [StringComparison]::Ordinal)
$requiredComponentsIndex = $publisherText.IndexOf(
    'Assert-AetherRequiredAppRelativeComponents -PackageDirectory $portablePublish', [StringComparison]::Ordinal)
$finalValidationIndex = $publisherText.IndexOf(
    'Assert-AetherProgramFilesManifest -PackageDirectory $portablePublish', [StringComparison]::Ordinal)
if ($copyIndex -lt 0 -or $finalManifestIndex -le $copyIndex -or
    $requiredComponentsIndex -le $finalManifestIndex -or $finalValidationIndex -le $requiredComponentsIndex) {
    throw 'Final package validation does not follow runtime copying and manifest regeneration.'
}

$repoUninstall = Join-Path $root 'build\Uninstall-Aether.ps1'
$portableUninstallInBeta = $betaPublisherText
if (!(Test-Path -LiteralPath $repoUninstall -PathType Leaf) -or
    !$portableUninstallInBeta.Contains("'Uninstall-Aether.ps1'")) {
    throw 'Packaging source does not copy the repository Uninstall-Aether payload.'
}
$issText = Get-Content -LiteralPath (Join-Path $root 'build\AetherCockpit.iss') -Raw
if (!$issText.Contains('Source: "Uninstall-Aether.ps1"; Flags: dontcopy')) {
    throw 'Inno source or production product-uninstall parameter mapping changed unexpectedly.'
}
$dataParameterIndex = $issText.IndexOf('Parameters := Parameters + '' -DataDirectory ""', [StringComparison]::Ordinal)
if ($dataParameterIndex -lt 0) {
    $dataParameterIndex = $issText.IndexOf('Parameters := Parameters + '' -DataDirectory "', [StringComparison]::Ordinal)
}
if ($dataParameterIndex -lt 0 -or
    !$issText.Substring($dataParameterIndex, [Math]::Min(1000, $issText.Length - $dataParameterIndex)).
        Contains('{localappdata}\AetherCockpit')) {
    throw 'Inno production uninstall is missing the current product data-directory contract.'
}
$repoUninstallHash = (Get-FileHash -LiteralPath $repoUninstall -Algorithm SHA256).Hash.ToLowerInvariant()
$repoUninstallLength = (Get-Item -LiteralPath $repoUninstall).Length
Write-Output ('PASS: uninstall payload source hash ' + $repoUninstallHash)
Write-Output ('PASS: uninstall payload source length ' + $repoUninstallLength)

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('AetherPackagingTest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot | Out-Null
try {
    $safeText = Join-Path $testRoot 'safe.md'
    [IO.File]::WriteAllText($safeText, 'Use C:\Users\<username>\AppData or C:\Temp\dism.log as examples.')
    Assert-AetherHygienicFile -Path $safeText -Name 'safe.md' -RepositoryRoot $root
    Assert-Throws {
        Assert-AetherHygienicName 'docs/NEXT-SESSION-CHECKPOINT.md'
    } 'An internal checkpoint filename was accepted.'
    Assert-AetherHygienicName 'Microsoft.AspNetCore.Session.dll'
    Assert-Throws {
        Assert-AetherHygienicName 'Nemotron/model.gguf'
    } 'A model file was accepted in the release payload.'
    $unsafeText = Join-Path $testRoot 'unsafe.txt'
    [IO.File]::WriteAllText($unsafeText, ('C:\Users\' + 'ActualUser\private.txt'), [Text.Encoding]::Unicode)
    Assert-Throws {
        Assert-AetherHygienicFile -Path $unsafeText -Name 'unsafe.txt' -RepositoryRoot $root
    } 'A UTF-16 profile path was accepted.'
    [IO.File]::WriteAllText($unsafeText, ('-----BEGIN ' + 'PRIVATE KEY-----'))
    Assert-Throws {
        Assert-AetherHygienicFile -Path $unsafeText -Name 'unsafe.txt' -RepositoryRoot $root
    } 'A private key marker was accepted.'
    [IO.File]::WriteAllText($unsafeText, ('{"password":"' + 'n0t-a-real-credential-123' + '"}'))
    Assert-Throws {
        Assert-AetherHygienicFile -Path $unsafeText -Name 'unsafe.txt' -RepositoryRoot $root
    } 'A credential assignment was accepted.'
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipPath = Join-Path $testRoot 'unsafe.zip'
    $zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry = $zip.CreateEntry('notes.log')
        $stream = $entry.Open()
        try { $stream.WriteByte(65) } finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
    Assert-Throws {
        Assert-AetherHygienicZip -Path $zipPath -RepositoryRoot $root
    } 'A ZIP containing a log was accepted.'
    $qualifiedSourceManifest = Join-Path $env:LOCALAPPDATA `
        'AETHER\LocalAI.Acceptance\llama-cpp-b12631-cuda13.5-f7a6ce42\runtime-manifest.json'
    $historicalCandidate = Get-Content -LiteralPath (Join-Path $root `
        'artifacts\aether-nemotron-3-nano-30b-a3b-v2-candidate-lock.json') -Raw | ConvertFrom-Json
    $productCandidate = Get-Content -LiteralPath (Join-Path $root `
        'config\nemotron-product-candidate-lock.json') -Raw | ConvertFrom-Json
    if ($productCandidate.model.PSObject.Properties['path'] -or
        $productCandidate.candidateId -cne $historicalCandidate.candidateId -or
        $productCandidate.qualificationStatus -cne $historicalCandidate.qualificationStatus -or
        $productCandidate.model.name -cne $historicalCandidate.model.name -or
        $productCandidate.model.file -cne $historicalCandidate.model.file -or
        [long]$productCandidate.model.bytes -ne [long]$historicalCandidate.model.bytes -or
        $productCandidate.model.sha256 -cne $historicalCandidate.model.sha256 -or
        $productCandidate.runtime.build -cne $historicalCandidate.runtime.build -or
        $productCandidate.runtime.commit -cne $historicalCandidate.runtime.commit) {
        throw 'Path-free product candidate differs from the qualified identity.'
    }
    $sourceManifest = Join-Path $testRoot 'product-runtime-manifest.json'
    New-AetherProductRuntimeManifest -SourcePath $qualifiedSourceManifest -DestinationPath $sourceManifest
    $qualifiedEntries = Get-Content -LiteralPath $qualifiedSourceManifest -Raw | ConvertFrom-Json
    $productEntries = Get-Content -LiteralPath $sourceManifest -Raw | ConvertFrom-Json
    if ($productEntries.Count -ne ($qualifiedEntries.Count - 1) -or
        @($productEntries | Where-Object { $_.name -eq 'llama-connect.exe' }).Count -ne 0) {
        throw 'Product runtime must omit only the optional connector.'
    }
    foreach ($entry in $productEntries) {
        $original = @($qualifiedEntries | Where-Object { $_.name -ceq $entry.name })
        if ($original.Count -ne 1 -or $entry.sha256 -cne $original[0].sha256 -or
            [long]$entry.bytes -ne [long]$original[0].bytes) {
            throw 'Product runtime entry differs from the qualified runtime.'
        }
    }
    Assert-Throws {
        New-AetherProductRuntimeManifest -SourcePath $sourceManifest -DestinationPath (Join-Path $testRoot 'invalid.json')
    } 'An unqualified source runtime manifest was accepted.'
    $componentManifestPath = Join-Path $root 'config\aether-component-manifest.json'
    $componentManifest = Get-Content -LiteralPath $componentManifestPath -Raw | ConvertFrom-Json
    $runtimeComponent = Get-AetherRuntimeManifestComponent -ComponentManifest $componentManifest

    $positivePackage = Join-Path $testRoot 'positive'
    New-TestPackage -Directory $positivePackage -ComponentManifestPath $componentManifestPath
    $manifestTarget = Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
        -SourcePath $sourceManifest -PackageDirectory $positivePackage
    $expectedManifestTarget = Join-Path $positivePackage 'Nemotron\runtime-manifest.json'
    if ([IO.Path]::GetFullPath($manifestTarget) -ne [IO.Path]::GetFullPath($expectedManifestTarget)) {
        throw 'Pinned runtime manifest was copied to an unexpected package path.'
    }
    $packagedUninstall = Join-Path $positivePackage 'Uninstall-Aether.ps1'
    $packagedUninstallHash = (Get-FileHash -LiteralPath $packagedUninstall -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($packagedUninstallHash -ne $repoUninstallHash -or
        (Get-Item -LiteralPath $packagedUninstall).Length -ne $repoUninstallLength) {
        throw 'Packaging fixture Uninstall-Aether payload differs from the repository source.'
    }
    Write-Output 'PASS: packaging Uninstall-Aether payload matches repository source'

    $fixtureDirectory = Join-Path $positivePackage 'Fixtures'
    New-Item -ItemType Directory -Path $fixtureDirectory | Out-Null
    $fixtureFile = Join-Path $fixtureDirectory 'pinned.bin'
    Set-Content -LiteralPath $fixtureFile -Value 'pin!' -NoNewline
    $fixtureComponent = [pscustomobject]@{
        componentId = 'fixture-pinned-component'
        required = $true
        sourceType = 'AppRelative'
        source = 'Fixtures/pinned.bin'
        byteLength = 4
        sha256 = (Get-FileHash -LiteralPath $fixtureFile -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    Assert-AetherRequiredAppRelativeComponents -PackageDirectory $positivePackage `
        -Components @($fixtureComponent)
    $wrongLengthComponent = [pscustomobject]@{
        componentId = $fixtureComponent.componentId
        required = $fixtureComponent.required
        sourceType = $fixtureComponent.sourceType
        source = $fixtureComponent.source
        byteLength = 5
        sha256 = $fixtureComponent.sha256
    }
    Assert-Throws {
        Assert-AetherRequiredAppRelativeComponents -PackageDirectory $positivePackage `
            -Components @($wrongLengthComponent)
    } 'Required AppRelative component with a mismatched length was accepted.'
    $wrongHashComponent = [pscustomobject]@{
        componentId = $fixtureComponent.componentId
        required = $fixtureComponent.required
        sourceType = $fixtureComponent.sourceType
        source = $fixtureComponent.source
        byteLength = $fixtureComponent.byteLength
        sha256 = '0000000000000000000000000000000000000000000000000000000000000000'
    }
    Assert-Throws {
        Assert-AetherRequiredAppRelativeComponents -PackageDirectory $positivePackage `
            -Components @($wrongHashComponent)
    } 'Required AppRelative component with a mismatched hash was accepted.'
    Assert-Throws {
        Resolve-AetherAppRelativePackagePath -PackageDirectory $positivePackage `
            -RelativePath '..\outside.bin'
    } 'Unsafe AppRelative path was accepted.'
    $runtimeRoot = Join-Path $env:LOCALAPPDATA `
        'AETHER\LocalAI.Acceptance\llama-cpp-b12631-cuda13.5-f7a6ce42'
    $runtimeManifest = Join-Path $runtimeRoot 'runtime-manifest.json'
    $runtimeManifestJson = [IO.File]::ReadAllText($runtimeManifest, [Text.UTF8Encoding]::new($true))
    $runtimeEntries = $runtimeManifestJson | ConvertFrom-Json
    if ($runtimeEntries.Count -lt 2 -or
        [string]$runtimeEntries[0].name -ne 'cublas64_13.dll' -or
        [string]$runtimeEntries[1].name -ne 'cublasLt64_13.dll') {
        throw 'Runtime manifest JSON array was not enumerated as individual entries.'
    }
    $runtimeFile = Resolve-AetherQualifiedRuntimeSourcePath `
        -RuntimeRoot $runtimeRoot -Entry ([pscustomobject]@{ name = 'llama-server.exe' })
    $expectedRuntimeFile = [IO.Path]::GetFullPath(
        (Join-Path (Join-Path $runtimeRoot 'runtime') 'llama-server.exe'))
    if ([IO.Path]::GetFullPath($runtimeFile) -ne $expectedRuntimeFile) {
        throw 'Qualified runtime source was resolved to the wrong individual file.'
    }
    Assert-Throws {
        Resolve-AetherQualifiedRuntimeSourcePath `
            -RuntimeRoot $runtimeRoot -Entry ([pscustomobject]@{
                name = @('llama-server.exe', 'llama.dll')
            })
    } 'An array as a qualified runtime source name was accepted.'
    Assert-Throws {
        Resolve-AetherQualifiedRuntimeSourcePath `
            -RuntimeRoot $runtimeRoot -Entry ([pscustomobject]@{
                name = 'llama-server.exe llama.dll'
            })
    } 'A combined runtime filename string was accepted.'
    Assert-Throws {
        Resolve-AetherQualifiedRuntimeSourcePath `
            -RuntimeRoot $runtimeRoot -Entry ([pscustomobject]@{
                name = '..\llama-server.exe'
            })
    } 'A traversal runtime source name was accepted.'
    Write-Output 'PASS: runtime source names resolve as individual bounded paths'
    Assert-Throws {
        Assert-AetherRequiredAppRelativeComponents -PackageDirectory $positivePackage `
            -Components @($fixtureComponent, $fixtureComponent)
    } 'Duplicate required AppRelative targets were accepted.'
    Write-Output 'PASS: unsafe paths and duplicate targets rejected'

    $runtimeFiles = @($componentManifest.components | Where-Object {
        $_.required -and $_.sourceType -eq 'AppRelative' -and $_.componentId -eq $runtimeComponent.componentId
    })
    Assert-AetherRequiredAppRelativeComponents -PackageDirectory $positivePackage -Components $runtimeFiles
    New-AetherProgramFilesManifest -PackageDirectory $positivePackage `
        -ComponentManifestPath (Join-Path $positivePackage 'Aether\component-manifest.json') `
        -ProductVersion '0.9.0-beta.1' -FileVersion '0.9.0.1' | Out-Null
    $positiveProgramManifest = Join-Path $positivePackage 'Aether\program-files-manifest.json'
    $positiveManifestBytes = [IO.File]::ReadAllBytes($positiveProgramManifest)
    if ($positiveManifestBytes.Length -lt 1 -or $positiveManifestBytes[0] -ne 0x7B -or
        ($positiveManifestBytes.Length -ge 3 -and
         $positiveManifestBytes[0] -eq 0xEF -and
         $positiveManifestBytes[1] -eq 0xBB -and
         $positiveManifestBytes[2] -eq 0xBF)) {
        throw 'Canonical program-files manifest is not UTF-8 JSON without BOM.'
    }
    $positiveManifestText = [Text.Encoding]::UTF8.GetString($positiveManifestBytes)
    $null = $positiveManifestText | ConvertFrom-Json -ErrorAction Stop
    Assert-AetherProgramFilesManifest -PackageDirectory $positivePackage
    Write-Output 'PASS: pinned runtime copy, required component, and final file manifest'

    $missingSourcePackage = Join-Path $testRoot 'missing-source'
    New-TestPackage -Directory $missingSourcePackage -ComponentManifestPath $componentManifestPath
    Assert-Throws {
        Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
            -SourcePath (Join-Path $testRoot 'not-present.json') -PackageDirectory $missingSourcePackage
    } 'Missing pinned runtime source was accepted.'
    Write-Output 'PASS: missing pinned source rejected'

    $wrongHashSource = Join-Path $testRoot 'wrong-hash.json'
    Copy-Item -LiteralPath $sourceManifest -Destination $wrongHashSource
    Add-Content -LiteralPath $wrongHashSource -Value 'tampered'
    $wrongHashPackage = Join-Path $testRoot 'wrong-hash'
    New-TestPackage -Directory $wrongHashPackage -ComponentManifestPath $componentManifestPath
    Assert-Throws {
        Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
            -SourcePath $wrongHashSource -PackageDirectory $wrongHashPackage
    } 'Runtime source with a mismatched pin was accepted.'
    Write-Output 'PASS: mismatched pinned source rejected'

    $missingRequiredPackage = Join-Path $testRoot 'missing-required'
    New-TestPackage -Directory $missingRequiredPackage -ComponentManifestPath $componentManifestPath
    Assert-Throws {
        Assert-AetherRequiredAppRelativeComponents -PackageDirectory $missingRequiredPackage `
            -Components $runtimeFiles
    } 'Missing required AppRelative component was accepted.'
    Write-Output 'PASS: missing required package component rejected'

    $tamperedRuntimePackage = Join-Path $testRoot 'tampered-runtime'
    New-TestPackage -Directory $tamperedRuntimePackage -ComponentManifestPath $componentManifestPath
    Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
        -SourcePath $sourceManifest -PackageDirectory $tamperedRuntimePackage | Out-Null
    $tamperedRuntimeManifest = Join-Path $tamperedRuntimePackage 'Nemotron\runtime-manifest.json'
    Add-Content -LiteralPath $tamperedRuntimeManifest -Value 'tampered'
    $tamperedRuntimeProgramManifest = New-AetherProgramFilesManifest -PackageDirectory $tamperedRuntimePackage `
        -ComponentManifestPath (Join-Path $tamperedRuntimePackage 'Aether\component-manifest.json') `
        -ProductVersion '0.9.0-beta.1' -FileVersion '0.9.0.1'
    Assert-Throws {
        Assert-AetherRequiredAppRelativeComponents -PackageDirectory $tamperedRuntimePackage `
            -Components $runtimeFiles
    } 'Tampered runtime manifest was accepted.'
    Assert-Throws {
        Assert-AetherProgramFilesManifest -PackageDirectory $tamperedRuntimePackage
    } 'Final package validation accepted an unpinned runtime-manifest entry.'
    Write-Output 'PASS: tampered runtime final file rejected'

    $missingManifestEntryPackage = Join-Path $testRoot 'missing-manifest-entry'
    New-TestPackage -Directory $missingManifestEntryPackage -ComponentManifestPath $componentManifestPath
    Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
        -SourcePath $sourceManifest -PackageDirectory $missingManifestEntryPackage | Out-Null
    $missingEntryManifest = New-AetherProgramFilesManifest -PackageDirectory $missingManifestEntryPackage `
        -ComponentManifestPath (Join-Path $missingManifestEntryPackage 'Aether\component-manifest.json') `
        -ProductVersion '0.9.0-beta.1' -FileVersion '0.9.0.1'
    $missingEntryObject = Get-Content -LiteralPath $missingEntryManifest -Raw | ConvertFrom-Json
    $missingEntryObject.files = @($missingEntryObject.files | Where-Object {
        $_.path -ne 'Nemotron/runtime-manifest.json'
    })
    $missingEntryObject | ConvertTo-Json -Depth 8 |
        Set-Content -LiteralPath $missingEntryManifest -Encoding UTF8
    Assert-Throws {
        Assert-AetherProgramFilesManifest -PackageDirectory $missingManifestEntryPackage
    } 'Program-files manifest omitting a packaged file was accepted.'
    Write-Output 'PASS: incomplete final file manifest rejected'

    $tamperedManifestPackage = Join-Path $testRoot 'tampered-manifest'
    New-TestPackage -Directory $tamperedManifestPackage -ComponentManifestPath $componentManifestPath
    Copy-AetherPinnedAppRelativeComponent -Component $runtimeComponent `
        -SourcePath $sourceManifest -PackageDirectory $tamperedManifestPackage | Out-Null
    $tamperedProgramManifest = New-AetherProgramFilesManifest -PackageDirectory $tamperedManifestPackage `
        -ComponentManifestPath (Join-Path $tamperedManifestPackage 'Aether\component-manifest.json') `
        -ProductVersion '0.9.0-beta.1' -FileVersion '0.9.0.1'
    $tamperedObject = Get-Content -LiteralPath $tamperedProgramManifest -Raw | ConvertFrom-Json
    $tamperedEntry = $tamperedObject.files | Where-Object { $_.path -eq 'SystemCockpit.exe' }
    $tamperedEntry.sha256 = '0000000000000000000000000000000000000000000000000000000000000000'
    $tamperedObject | ConvertTo-Json -Depth 8 |
        Set-Content -LiteralPath $tamperedProgramManifest -Encoding UTF8
    Assert-Throws {
        Assert-AetherProgramFilesManifest -PackageDirectory $tamperedManifestPackage
    } 'Program-files manifest with a mismatched file hash was accepted.'
    Write-Output 'PASS: incorrect final file hash rejected'

    $unlistedFilePackage = Join-Path $testRoot 'unlisted-file'
    New-TestPackage -Directory $unlistedFilePackage -ComponentManifestPath $componentManifestPath
    New-AetherProgramFilesManifest -PackageDirectory $unlistedFilePackage `
        -ComponentManifestPath (Join-Path $unlistedFilePackage 'Aether\component-manifest.json') `
        -ProductVersion '0.9.0-beta.1' -FileVersion '0.9.0.1' | Out-Null
    Set-Content -LiteralPath (Join-Path $unlistedFilePackage 'late-added.bin') -Value 'unlisted' -NoNewline
    Assert-Throws {
        Assert-AetherProgramFilesManifest -PackageDirectory $unlistedFilePackage
    } 'Program-files manifest omitting a late-added package file was accepted.'
    Write-Output 'PASS: unlisted final package file rejected'

    $existingTarget = Join-Path $testRoot 'existing-target'
    New-Item -ItemType Directory -Path $existingTarget | Out-Null
    $sentinel = Join-Path $existingTarget 'sentinel.txt'
    Set-Content -LiteralPath $sentinel -Value 'must remain untouched'
    $publisher = Join-Path $root 'build\Publish-LocalReleaseCandidate.ps1'
    $existingOutput = Join-Path $testRoot 'existing-target.stdout'
    $existingError = Join-Path $testRoot 'existing-target.stderr'
    $process = Start-Process -FilePath 'powershell.exe' -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $publisher,
        '-OutputDirectory', $existingTarget, '-SkipGateA'
    ) -Wait -PassThru -NoNewWindow -RedirectStandardOutput $existingOutput `
        -RedirectStandardError $existingError
    $existingOutputText = (Get-Content -LiteralPath $existingOutput -Raw) +
        (Get-Content -LiteralPath $existingError -Raw)
    if ($process.ExitCode -eq 0 -or
        !$existingOutputText.Contains('Der Zielordner existiert bereits') -or
        !(Test-Path -LiteralPath $sentinel -PathType Leaf)) {
        throw 'Existing-target guard did not fail before modifying the target.'
    }
    Write-Output 'PASS: existing-target precondition fails without modifying target'

    $missingCompilerOutput = Join-Path $testRoot 'missing-compiler-output'
    $compilerOutput = Join-Path $testRoot 'missing-compiler.stdout'
    $compilerError = Join-Path $testRoot 'missing-compiler.stderr'
    $process = Start-Process -FilePath 'powershell.exe' -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $publisher,
        '-OutputDirectory', $missingCompilerOutput, '-InnoSetupCompiler',
        (Join-Path $testRoot 'missing-ISCC.exe'), '-SkipGateA'
    ) -Wait -PassThru -NoNewWindow -RedirectStandardOutput $compilerOutput `
        -RedirectStandardError $compilerError
    $compilerOutputText = (Get-Content -LiteralPath $compilerOutput -Raw) +
        (Get-Content -LiteralPath $compilerError -Raw)
    if ($process.ExitCode -eq 0 -or
        !$compilerOutputText.Contains('Inno Setup compiler ISCC.exe was not found')) {
        throw 'Missing Inno Setup compiler did not fail closed.'
    }
    Write-Output 'PASS: missing Inno Setup compiler fails closed before publish'
}
finally {
    Remove-Item -LiteralPath $testRoot -Recurse -Force
}
