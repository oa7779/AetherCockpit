param(
    [string]$Compiler = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    [string]$PreviousRelease = (Join-Path $PSScriptRoot '..\dist\AetherCockpit-0.8.0-beta.1-win-x64')
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherRecoveryTest-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'AETHER System Control'
$link = Join-Path $app 'linked-files'
$fixturePackage = Join-Path $root 'previous-release'
$fixtureContract = [ordered]@{
    schemaVersion = 1
    fixtureId = 'aether-existing-install-beta1'
    sourceCommit = '8d0b2a69090e1f372514857bb0b9e98cfd0500fe'
    productName = 'AETHER System Control'
    companyName = 'Olaf Weins'
    productVersion = '0.8.0-beta.1+8d0b2a69090e1f372514857bb0b9e98cfd0500fe'
    fileVersion = '0.8.0.1'
    architecture = 'win-x64'
    files = @(
        [ordered]@{
            path = 'SystemCockpit.exe'
            length = 174592
            sha256 = 'a59a38a357ca112d5ab5c9e87fa8f1cbc20c9c8530faa49c5eb70c081a0086c9'
            required = $true
            componentId = $null
        },
        [ordered]@{
            path = 'SystemCockpit.dll'
            length = 12493824
            sha256 = 'b4adb27510064d775ff0e0ea1936cb67145eabecca7d3b9414b1e02fd61eafda'
            required = $true
            componentId = $null
        }
    )
}
New-Item -ItemType Directory -Path $app | Out-Null

function Assert-PreviousReleaseFixture([string]$Path, [object]$Contract) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) {
        throw [IO.InvalidDataException]::new("Recovery fixture directory is missing: $Path")
    }
    $expectedNames = @('SystemCockpit.exe', 'SystemCockpit.dll')
    $fixtureNames = @($Contract.files | ForEach-Object { [string]$_.path } | Sort-Object -Unique)
    if ([int]$Contract.schemaVersion -ne 1 -or
        [string]$Contract.fixtureId -ne 'aether-existing-install-beta1' -or
        [string]$Contract.sourceCommit -ne '8d0b2a69090e1f372514857bb0b9e98cfd0500fe' -or
        [string]$Contract.productName -ne 'AETHER System Control' -or
        [string]$Contract.companyName -ne 'Olaf Weins' -or
        [string]$Contract.productVersion -ne '0.8.0-beta.1+8d0b2a69090e1f372514857bb0b9e98cfd0500fe' -or
        [string]$Contract.fileVersion -ne '0.8.0.1' -or
        [string]$Contract.architecture -ne 'win-x64' -or
        $fixtureNames.Count -ne $expectedNames.Count -or
        @($fixtureNames | Where-Object { $_ -notin $expectedNames }).Count -ne 0) {
        throw [IO.InvalidDataException]::new('Recovery fixture manifest is incomplete or has an unapproved identity.')
    }
    foreach ($entry in $Contract.files) {
        if (!$entry.required -or $null -ne $entry.componentId) {
            throw [IO.InvalidDataException]::new("Recovery fixture entry is not an allowed required core file: $($entry.path)")
        }
        $file = Join-Path $Path ([string]$entry.path)
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
            throw [IO.InvalidDataException]::new("Required recovery fixture file is missing: $($entry.path)")
        }
        $item = Get-Item -LiteralPath $file
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
        if ([long]$item.Length -ne [long]$entry.length -or
            $hash -ne [string]$entry.sha256 -or
            $version.ProductName -ne [string]$Contract.productName -or
            $version.CompanyName -ne [string]$Contract.companyName -or
            $version.ProductVersion -ne [string]$Contract.productVersion -or
            $version.FileVersion -ne [string]$Contract.fileVersion) {
            throw [IO.InvalidDataException]::new("Recovery fixture identity or hash mismatch: $($entry.path)")
        }
    }
}

function Assert-RecoveryFixtureRejected([string]$Scenario, [string]$Path, [object]$Contract) {
    $rejected = $false
    try { Assert-PreviousReleaseFixture $Path $Contract }
    catch [IO.InvalidDataException] { $rejected = $true }
    if (!$rejected) { throw "Recovery fixture accepted invalid case: $Scenario" }
    Write-Output "PASS: recovery fixture rejects $Scenario."
}

try {
    $resolvedPreviousRelease = [IO.Path]::GetFullPath($PreviousRelease)
    Assert-PreviousReleaseFixture $resolvedPreviousRelease $fixtureContract
    $fixtureManifestPath = Join-Path $root 'recovery-fixture-manifest.json'
    [ordered]@{
        sourcePackage = $resolvedPreviousRelease
        contract = $fixtureContract
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $fixtureManifestPath -Encoding UTF8
    $fixtureContract = (Get-Content -LiteralPath $fixtureManifestPath -Raw |
        ConvertFrom-Json -ErrorAction Stop).contract
    New-Item -ItemType Directory -Path $fixturePackage | Out-Null
    foreach ($entry in $fixtureContract.files) {
        Copy-Item -LiteralPath (Join-Path $resolvedPreviousRelease ([string]$entry.path)) `
            -Destination (Join-Path $fixturePackage ([string]$entry.path))
    }
    Assert-PreviousReleaseFixture $fixturePackage $fixtureContract

    $wrongVersionContract = $fixtureContract | ConvertTo-Json -Depth 8 | ConvertFrom-Json -ErrorAction Stop
    $wrongVersionContract.productVersion = '0.7.0-beta.17'
    Assert-RecoveryFixtureRejected 'wrong previous version' $fixturePackage $wrongVersionContract

    $missingArtifactPackage = Join-Path $root 'fixture-missing-artifact'
    New-Item -ItemType Directory -Path $missingArtifactPackage | Out-Null
    Copy-Item -LiteralPath (Join-Path $fixturePackage 'SystemCockpit.dll') `
        -Destination $missingArtifactPackage
    Assert-RecoveryFixtureRejected 'missing previous executable' $missingArtifactPackage $fixtureContract

    $hashMismatchPackage = Join-Path $root 'fixture-hash-mismatch'
    New-Item -ItemType Directory -Path $hashMismatchPackage | Out-Null
    foreach ($entry in $fixtureContract.files) {
        Copy-Item -LiteralPath (Join-Path $fixturePackage ([string]$entry.path)) `
            -Destination (Join-Path $hashMismatchPackage ([string]$entry.path))
    }
    $tamperedExecutable = Join-Path $hashMismatchPackage 'SystemCockpit.exe'
    $tamperedBytes = [IO.File]::ReadAllBytes($tamperedExecutable)
    $tamperedBytes[$tamperedBytes.Length - 1] = $tamperedBytes[$tamperedBytes.Length - 1] -bxor 1
    [IO.File]::WriteAllBytes($tamperedExecutable, $tamperedBytes)
    Assert-RecoveryFixtureRejected 'file hash mismatch' $hashMismatchPackage $fixtureContract

    $incompleteContract = $fixtureContract | ConvertTo-Json -Depth 8 | ConvertFrom-Json -ErrorAction Stop
    $incompleteContract.files = @($incompleteContract.files | Where-Object {
        $_.path -eq 'SystemCockpit.exe'
    })
    Assert-RecoveryFixtureRejected 'incomplete fixture manifest' $fixturePackage $incompleteContract
    Write-Output "PASS: verified $($fixtureContract.fixtureId) from source commit $($fixtureContract.sourceCommit)."

    $source = (Resolve-Path (Join-Path $PSScriptRoot '..\build\AetherCockpit.iss')).Path
    $output = & $Compiler '/DSetupValidation' "/O$root" $source 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($output -join "`n") }
    foreach ($name in @('SystemCockpit.exe', 'SystemCockpit.dll')) {
        Copy-Item -LiteralPath (Join-Path $fixturePackage $name) -Destination $app
    }
    Set-Content -LiteralPath (Join-Path $app 'unrelated-must-survive.txt') -Value 'Preserve during recovery'
    $original = @{}
    foreach ($file in Get-ChildItem -LiteralPath $app -File) {
        $original[$file.Name] = (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    foreach ($scenario in @('declined', 'foreign', 'junction', 'accepted')) {
        if ($scenario -eq 'foreign') {
            Move-Item -LiteralPath (Join-Path $app 'SystemCockpit.exe') -Destination (Join-Path $root 'saved.exe')
            Copy-Item -LiteralPath (Join-Path $env:windir 'System32\notepad.exe') -Destination (Join-Path $app 'SystemCockpit.exe')
        }
        if ($scenario -eq 'junction') {
            $null = New-Item -ItemType Junction -Path $link -Target $root
        }
        $consent = if ($scenario -eq 'declined') { '0' } else { '1' }
        $log = Join-Path $root "$scenario.log"
        $process = Start-Process -FilePath (Join-Path $root 'AetherSetupValidation.exe') -ArgumentList @(
            '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=!autostart',
            '/TestRecovery=1', "/TestRecoveryConsent=$consent", "/DIR=`"$app`"", "/LOG=`"$log`""
        ) -PassThru
        if (!$process.WaitForExit(60000)) {
            Stop-Process -Id $process.Id -Force
            throw "Recovery scenario timed out: $scenario"
        }
        $text = Get-Content -LiteralPath $log -Raw
        if ($scenario -eq 'accepted') {
            if ($process.ExitCode -ne 0 -or $text -notmatch 'AETHER RECOVERY INSPECTION PASS' -or
                $text -notmatch 'AETHER RECOVERY CONSENT PASS' -or $text -notmatch 'AETHER SETUP VALIDATION PASS') {
                throw "Confirmed recovery did not complete: $text"
            }
        }
        else {
            if ($process.ExitCode -eq 0 -or (Test-Path -LiteralPath (Join-Path $app 'update-probe.txt')) -or
                (Test-Path -LiteralPath (Join-Path $app 'desktop-defaults.json'))) {
                throw "Rejected recovery changed setup payload: $scenario"
            }
            if ($text -match 'AETHER RECOVERY CONSENT PASS') { throw "Invalid recovery was approved: $scenario" }
        }
        if ($scenario -eq 'foreign') {
            Remove-Item -LiteralPath (Join-Path $app 'SystemCockpit.exe') -Force
            Move-Item -LiteralPath (Join-Path $root 'saved.exe') -Destination (Join-Path $app 'SystemCockpit.exe')
        }
        if ($scenario -eq 'junction') { [IO.Directory]::Delete($link) }
        foreach ($name in $original.Keys) {
            if ((Get-FileHash -LiteralPath (Join-Path $app $name)).Hash -ne $original[$name]) {
                throw "Recovery changed existing fixture file: $name"
            }
        }
        Write-Output "PASS: recovery $scenario; existing files preserved, no production process/task/data changes."
    }
}
finally {
    if (Test-Path -LiteralPath $link) { [IO.Directory]::Delete($link) }
    Remove-Item -LiteralPath $root -Recurse -Force
}
