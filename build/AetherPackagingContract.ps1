function Resolve-AetherAppRelativePackagePath {
    param(
        [Parameter(Mandatory=$true)]
        [string]$PackageDirectory,
        [Parameter(Mandatory=$true)]
        [string]$RelativePath
    )

    if ([string]::IsNullOrWhiteSpace($RelativePath) -or
        [IO.Path]::IsPathRooted($RelativePath) -or $RelativePath.Contains(':') -or
        $RelativePath -match '[\x00-\x1f]') {
        throw "Package path is not a valid AppRelative path: $RelativePath"
    }

    $root = [IO.Path]::GetFullPath($PackageDirectory)
    $rootPrefix = $root
    if (!$rootPrefix.EndsWith([string][IO.Path]::DirectorySeparatorChar)) {
        $rootPrefix += [IO.Path]::DirectorySeparatorChar
    }
    $relative = $RelativePath.Replace('/', [IO.Path]::DirectorySeparatorChar)
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $relative))
    if (!$path.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Package path escapes the application root: $RelativePath"
    }
    return $path
}

function Get-AetherRuntimeManifestComponent {
    param(
        [Parameter(Mandatory=$true)]
        [object]$ComponentManifest
    )

    $runtimeComponents = @($ComponentManifest.components | Where-Object {
        $_.componentId -eq 'llama-cpp-runtime-manifest'
    })
    if ($runtimeComponents.Count -ne 1 -or !$runtimeComponents[0].required -or
        $runtimeComponents[0].sourceType -ne 'AppRelative' -or
        $runtimeComponents[0].source -cne 'Nemotron/runtime-manifest.json' -or
        [string]::IsNullOrWhiteSpace([string]$runtimeComponents[0].sha256)) {
        throw 'Required llama-cpp runtime manifest component contract is missing or invalid.'
    }
    return $runtimeComponents[0]
}

function New-AetherProductRuntimeManifest {
    param(
        [Parameter(Mandatory=$true)][string]$SourcePath,
        [Parameter(Mandatory=$true)][string]$DestinationPath
    )

    $qualifiedHash = 'e2a715f83bd1b749f9140aaa946828006ff66db8904147d2afd55f3c1ade5318'
    if ((Get-FileHash -LiteralPath $SourcePath -Algorithm SHA256).Hash -ne $qualifiedHash) {
        throw 'Qualified runtime source manifest does not match its original pin.'
    }
    $entries = Get-Content -LiteralPath $SourcePath -Raw | ConvertFrom-Json
    $excluded = @($entries | Where-Object { $_.name -ceq 'llama-connect.exe' })
    if ($entries.Count -ne 56 -or $excluded.Count -ne 1 -or
        $excluded[0].sha256 -cne '9f2bdd778f96971995a80add8d6b2478c156f799933337a19dbf80cdaad21b1d' -or
        [long]$excluded[0].bytes -ne 11473920) {
        throw 'Qualified runtime connector exclusion does not match the pinned source.'
    }
    $productEntries = @($entries | Where-Object { $_.name -cne 'llama-connect.exe' })
    $json = ConvertTo-Json -InputObject $productEntries -Depth 6 -Compress
    [IO.File]::WriteAllText($DestinationPath, $json, [Text.UTF8Encoding]::new($false))
}

function Resolve-AetherQualifiedRuntimeSourcePath {
    param(
        [Parameter(Mandatory=$true)]
        [string]$RuntimeRoot,
        [Parameter(Mandatory=$true)]
        [object]$Entry
    )

    $nameProperty = $Entry.PSObject.Properties['name']
    if ($null -eq $nameProperty -or $nameProperty.Value -is [System.Array]) {
        throw 'Qualified runtime manifest entry name is missing or is an array.'
    }
    $name = [string]$nameProperty.Value
    if ([string]::IsNullOrWhiteSpace($name) -or
        [IO.Path]::GetFileName($name) -cne $name -or
        $name.Contains(':') -or $name.Contains('/') -or $name.Contains('\') -or
        $name -match '[\s\x00-\x1f]') {
        throw "Qualified runtime manifest entry name is invalid: $name"
    }

    $root = [IO.Path]::GetFullPath([IO.Path]::Combine($RuntimeRoot, 'runtime'))
    $rootPrefix = $root
    if (!$rootPrefix.EndsWith([string][IO.Path]::DirectorySeparatorChar)) {
        $rootPrefix += [IO.Path]::DirectorySeparatorChar
    }
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $name))
    if (!$path.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Qualified runtime source escapes the runtime root: $name"
    }
    return $path
}

function Copy-AetherPinnedAppRelativeComponent {
    param(
        [Parameter(Mandatory=$true)]
        [object]$Component,
        [Parameter(Mandatory=$true)]
        [string]$SourcePath,
        [Parameter(Mandatory=$true)]
        [string]$PackageDirectory
    )

    if ($Component.sourceType -ne 'AppRelative') {
        throw "Component is not AppRelative: $($Component.componentId)"
    }

    $target = Resolve-AetherAppRelativePackagePath -PackageDirectory $PackageDirectory `
        -RelativePath ([string]$Component.source)
    if (!(Test-Path -LiteralPath $SourcePath -PathType Leaf)) {
        throw "Required component source is missing: $($Component.componentId) ($SourcePath)"
    }
    $source = Get-Item -LiteralPath $SourcePath
    if (($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Required component source is a reparse point: $($Component.componentId)"
    }

    $sourceHash = (Get-FileHash -LiteralPath $SourcePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($null -ne $Component.byteLength -and $source.Length -ne [long]$Component.byteLength) {
        throw "Required component source length differs from its manifest pin: $($Component.componentId)"
    }
    if (![string]::IsNullOrWhiteSpace([string]$Component.sha256)) {
        if ([string]$Component.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or
            $sourceHash -ne [string]$Component.sha256) {
            throw "Required component source hash differs from its manifest pin: $($Component.componentId)"
        }
    }

    if (Test-Path -LiteralPath $target) {
        throw "Required component target already exists: $($Component.source)"
    }
    $targetDirectory = Split-Path -Path $target -Parent
    if (!(Test-Path -LiteralPath $targetDirectory -PathType Container)) {
        New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
    }
    Copy-Item -LiteralPath $SourcePath -Destination $target -ErrorAction Stop

    $copied = Get-Item -LiteralPath $target
    $copiedHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($copied.Length -ne $source.Length -or $copiedHash -ne $sourceHash) {
        throw "Copied component differs from its source: $($Component.componentId)"
    }
    return $target
}

function Get-AetherProgramManifestComponentId {
    param(
        [Parameter(Mandatory=$true)][string]$RelativePath,
        [object]$ComponentManifest = $null
    )

    $normalizedPath = $RelativePath.Replace('\', '/')
    if ($null -ne $ComponentManifest) {
        $matches = @($ComponentManifest.components | Where-Object {
            $_.sourceType -eq 'AppRelative' -and
            ([string]$_.source).Replace('\', '/') -ieq $normalizedPath
        })
        if ($matches.Count -eq 1) {
            return [string]$matches[0].componentId
        }
        if ($matches.Count -gt 1) {
            throw "Program-files manifest has duplicate AppRelative component mappings: $RelativePath"
        }
    }

    if ($normalizedPath.StartsWith(
        'AetherMaintenanceService/', [StringComparison]::OrdinalIgnoreCase)) {
        return 'aether-maintenance-service'
    }
    return $null
}

function New-AetherProgramFilesManifest {
    param(
        [Parameter(Mandatory=$true)]
        [string]$PackageDirectory,
        [Parameter(Mandatory=$true)]
        [string]$ComponentManifestPath,
        [Parameter(Mandatory=$true)]
        [string]$ProductVersion,
        [Parameter(Mandatory=$true)]
        [string]$FileVersion
    )

    if (!(Test-Path -LiteralPath $PackageDirectory -PathType Container) -or
        !(Test-Path -LiteralPath $ComponentManifestPath -PathType Leaf)) {
        throw 'Package directory or component manifest is missing.'
    }
    $componentManifest = Get-Content -LiteralPath $ComponentManifestPath -Raw | ConvertFrom-Json
    $manifestHash = (Get-FileHash -LiteralPath $ComponentManifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $programManifestPath = Join-Path $PackageDirectory 'Aether\program-files-manifest.json'
    $programFiles = @(Get-ChildItem -LiteralPath $PackageDirectory -File -Recurse | ForEach-Object {
        $relativePath = $_.FullName.Substring($PackageDirectory.Length).TrimStart('\').Replace('\', '/')
        if ($relativePath -eq 'Aether/program-files-manifest.json') { return }
        [ordered]@{
            path = $relativePath
            length = [long]$_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            required = -not ($relativePath.StartsWith('ManagedClient/', [StringComparison]::OrdinalIgnoreCase) -or
                $relativePath -eq 'Aether.scr' -or $relativePath -eq 'AetherMainboard.scr' -or
                $relativePath.StartsWith('AetherScreensaver.', [StringComparison]::OrdinalIgnoreCase))
            componentId = Get-AetherProgramManifestComponentId -RelativePath $relativePath `
                -ComponentManifest $componentManifest
        }
    })
    if (!$programFiles.Count -or
        !($programFiles | Where-Object { $_.path -eq 'SystemCockpit.exe' }) -or
        !($programFiles | Where-Object { $_.path -eq 'SystemCockpit.dll' })) {
        throw 'AETHER program-file manifest requires the main executable and assembly.'
    }

    $programManifest = [ordered]@{
        schemaVersion = 1
        productId = '7B0C30A1-7DB4-45B7-A872-F94664465F40'
        productVersion = $ProductVersion
        fileVersion = $FileVersion
        architecture = 'win-x64'
        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        componentManifestSha256 = $manifestHash
        files = $programFiles
    }
    $json = $programManifest | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($programManifestPath, $json,
        [Text.UTF8Encoding]::new($false))
    return $programManifestPath
}

function Assert-AetherRequiredAppRelativeComponents {
    param(
        [Parameter(Mandatory=$true)]
        [string]$PackageDirectory,
        [Parameter(Mandatory=$true)]
        [object[]]$Components
    )

    $seenSources = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($component in $Components) {
        if (!$component.required -or $component.sourceType -ne 'AppRelative') {
            continue
        }

        $normalizedSource = ([string]$component.source).Replace('\', '/')
        if (!$seenSources.Add($normalizedSource)) {
            throw "Required AppRelative components resolve to a duplicate target: $normalizedSource"
        }
        $path = Resolve-AetherAppRelativePackagePath -PackageDirectory $PackageDirectory `
            -RelativePath ([string]$component.source)
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Required AppRelative component is missing: $($component.componentId) ($($component.source))"
        }
        $file = Get-Item -LiteralPath $path
        if ($null -ne $component.byteLength -and $file.Length -ne [long]$component.byteLength) {
            throw "Required AppRelative component length mismatch: $($component.componentId)"
        }
        if (![string]::IsNullOrWhiteSpace([string]$component.sha256)) {
            if ([string]$component.sha256 -notmatch '^[0-9a-fA-F]{64}$') {
                throw "Required AppRelative component has an invalid SHA-256 pin: $($component.componentId)"
            }
            $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -ne [string]$component.sha256) {
                throw "Required AppRelative component hash mismatch: $($component.componentId)"
            }
        }
    }
}

function Assert-AetherProgramFilesManifest {
    param([Parameter(Mandatory=$true)][string]$PackageDirectory)

    $componentManifestPath = Join-Path $PackageDirectory 'Aether\component-manifest.json'
    $programManifestPath = Join-Path $PackageDirectory 'Aether\program-files-manifest.json'
    if (!(Test-Path -LiteralPath $componentManifestPath -PathType Leaf) -or
        !(Test-Path -LiteralPath $programManifestPath -PathType Leaf)) {
        throw 'Package component or program-files manifest is missing.'
    }
    $componentManifest = Get-Content -LiteralPath $componentManifestPath -Raw | ConvertFrom-Json
    $programManifest = Get-Content -LiteralPath $programManifestPath -Raw | ConvertFrom-Json
    $componentHash = (Get-FileHash -LiteralPath $componentManifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($programManifest.schemaVersion -ne 1 -or
        $programManifest.productId -ne '7B0C30A1-7DB4-45B7-A872-F94664465F40' -or
        $programManifest.productVersion -ne $componentManifest.productVersion -or
        [string]$programManifest.fileVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or
        $programManifest.architecture -ne 'win-x64' -or
        [string]$programManifest.componentManifestSha256 -ne $componentHash) {
        throw 'Program-files manifest is not bound to the packaged component manifest.'
    }
    Assert-AetherRequiredAppRelativeComponents -PackageDirectory $PackageDirectory `
        -Components @($componentManifest.components)

    $entries = @($programManifest.files)
    if (!$entries.Count -or $entries.Count -gt 15000) {
        throw 'Program-files manifest contains an invalid file list.'
    }
    foreach ($requiredServicePath in @(
        'AetherMaintenanceService/AetherMaintenanceService.exe',
        'AetherMaintenanceService/AetherMaintenanceService.dll'
    )) {
        if (!($entries | Where-Object {
            $_.path -eq $requiredServicePath -and $_.required -and
            $_.componentId -eq 'aether-maintenance-service'
        })) {
            throw "AETHER Maintenance Service file is not bound in the program-files manifest: $requiredServicePath"
        }
    }

    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $entries) {
        $relativePath = [string]$entry.path
        if ([string]::IsNullOrWhiteSpace($relativePath)) {
            throw 'Program-files manifest contains an empty path.'
        }
        $normalizedPath = $relativePath.Replace('\', '/')
        if (!$seen.Add($normalizedPath)) {
            throw "Program-files manifest contains a duplicate path: $relativePath"
        }
        $path = Resolve-AetherAppRelativePackagePath -PackageDirectory $PackageDirectory `
            -RelativePath $relativePath
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Program-files manifest entry is missing from package: $relativePath"
        }
        $file = Get-Item -LiteralPath $path
        if ($file.Length -ne [long]$entry.length) {
            throw "Program-files manifest length mismatch: $relativePath"
        }
        if ([string]$entry.sha256 -notmatch '^[0-9a-fA-F]{64}$' -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne [string]$entry.sha256) {
            throw "Program-files manifest hash mismatch: $relativePath"
        }
        $expectedComponentId = Get-AetherProgramManifestComponentId -RelativePath $relativePath `
            -ComponentManifest $componentManifest
        if ([string]$entry.componentId -ne [string]$expectedComponentId) {
            throw "Program-files manifest ComponentId mapping mismatch: $relativePath"
        }
    }

    $actualFiles = @(Get-ChildItem -LiteralPath $PackageDirectory -File -Recurse |
        Where-Object { $_.FullName -ne $programManifestPath })
    if ($actualFiles.Count -ne $entries.Count) {
        throw 'Program-files manifest file set does not match the final package.'
    }
    foreach ($file in $actualFiles) {
        $relativePath = $file.FullName.Substring($PackageDirectory.Length).TrimStart('\').Replace('\', '/')
        if (!$seen.Contains($relativePath)) {
            throw "Final package file is not listed in program-files manifest: $relativePath"
        }
    }
}
