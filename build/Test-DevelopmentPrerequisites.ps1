$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
$failures = [System.Collections.Generic.List[string]]::new()

function Report([bool]$Passed, [string]$Name, [string]$Detail) {
    $state = if ($Passed) { 'PASS' } else { 'BLOCKED' }
    Write-Output ("{0}: {1}: {2}" -f $state, $Name, $Detail)
    if (!$Passed) { $failures.Add($Name) }
}

Push-Location $repositoryRoot
try {
    $globalJsonPath = Join-Path $repositoryRoot 'global.json'
    if (!(Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) {
        throw 'global.json is required to resolve the repository SDK.'
    }
    $sdkVersion = [string](Get-Content -LiteralPath $globalJsonPath -Raw |
        ConvertFrom-Json -ErrorAction Stop).sdk.version
    $sdkLines = @(& dotnet --list-sdks 2>&1)
    $sdkInstalled = $sdkLines | Where-Object { $_ -match ('^' + [regex]::Escape($sdkVersion) + '\s') }
    Report ($null -ne $sdkInstalled) '.NET SDK' ("required=$sdkVersion; " + ($sdkInstalled -join '; '))

    $runtimeLines = @(& dotnet --list-runtimes 2>&1)
    foreach ($runtime in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App',
            'Microsoft.AspNetCore.App')) {
        $matchingRuntimes = @($runtimeLines | Where-Object {
            $_ -match ('^' + [regex]::Escape($runtime) + '\s+10\.')
        })
        $runtimeDetail = if ($matchingRuntimes.Count) {
            $matchingRuntimes -join '; '
        } else { 'required major version 10 is not installed' }
        Report ($matchingRuntimes.Count -gt 0) $runtime $runtimeDetail
    }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        $command = Get-Command vswhere.exe -ErrorAction SilentlyContinue
        if ($command) { $vswhere = $command.Source }
    }
    if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        Report $false 'Visual Studio locator' 'vswhere.exe not found'
    } else {
        $instancePath = (& $vswhere -latest -products '*' `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath |
            Select-Object -First 1)
        if (!$instancePath) {
            Report $false 'MSVC x64/x86 tools' 'no Visual Studio instance has the x64/x86 C++ tool component'
        } else {
            $version = (& $vswhere -latest -products '*' `
                -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationVersion |
                Select-Object -First 1)
            $devCommand = Join-Path $instancePath 'Common7\Tools\VsDevCmd.bat'
            $msbuild = Join-Path $instancePath 'MSBuild\Current\Bin\MSBuild.exe'
            $compilerRoot = Join-Path $instancePath 'VC\Tools\MSVC'
            $compiler = Get-ChildItem -LiteralPath $compilerRoot -Directory -ErrorAction SilentlyContinue |
                Sort-Object { [version]$_.Name } -Descending | ForEach-Object {
                    Join-Path $_.FullName 'bin\Hostx64\x64\cl.exe'
                } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            $linker = if ($compiler) {
                Join-Path (Split-Path $compiler -Parent) 'link.exe'
            } else { $null }
            Report (Test-Path -LiteralPath $devCommand -PathType Leaf) 'Developer command environment' $devCommand
            $msbuildDetail = if (Test-Path -LiteralPath $msbuild) {
                "$version; $([Diagnostics.FileVersionInfo]::GetVersionInfo($msbuild).FileVersion)"
            } else { 'MSBuild.exe not found in the selected instance' }
            Report (Test-Path -LiteralPath $msbuild -PathType Leaf) 'MSBuild' $msbuildDetail
            Report ($compiler -and (Test-Path -LiteralPath $linker -PathType Leaf)) `
                'MSVC compiler/linker' ("instance=$version; cl=$compiler; link=$linker")
        }
    }

    $sdkBinRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $resourceCompiler = if (Test-Path -LiteralPath $sdkBinRoot) {
        Get-ChildItem -LiteralPath $sdkBinRoot -Directory |
            Where-Object Name -Match '^10\.' | Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64\rc.exe' } |
            Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    } else { $null }
    Report ($resourceCompiler -and (Test-Path -LiteralPath `
            (Join-Path (Split-Path $resourceCompiler -Parent) 'mt.exe') -PathType Leaf)) `
        'Windows SDK x64 tools' $(if ($resourceCompiler) { $resourceCompiler } else {
            'x64 rc.exe/mt.exe not found'
        })

    $innoCompiler = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    Report (Test-Path -LiteralPath $innoCompiler -PathType Leaf) 'Inno Setup compiler' `
        ($innoCompiler + ' (required only for installer packaging/fixtures)')

    if ($failures.Count) {
        Write-Error ("Development prerequisites missing: " + ($failures -join ', '))
        exit 1
    }
    Write-Output 'PASS: all required development prerequisites are available.'
}
finally {
    Pop-Location
}
