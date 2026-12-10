param([string]$Compiler = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'))

$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherUninstallTest-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'app'
$programs = Join-Path $root 'programs'
$source = (Resolve-Path (Join-Path $PSScriptRoot '..\build\AetherCockpit.iss')).Path
$setupSource = (Resolve-Path (Join-Path $PSScriptRoot '..\build\Repair-AetherStartMenu.ps1')).Path
$setupText = Get-Content -LiteralPath $source -Raw

if ($setupText -notmatch 'Name: "\{commonprograms\}\\AETHER\\AETHER System Control"; Filename: "\{app\}\\SystemCockpit\.exe"; WorkingDir: "\{app\}"' -or
    $setupText -match 'Name: "\{autoprograms\}\\AETHER System Control"') {
    throw 'The production main shortcut must use the per-machine AETHER Start Menu group.'
}
if (!(Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw "Inno Setup compiler not found: $Compiler" }

New-Item -ItemType Directory -Path $root,$programs | Out-Null
try {
    $compileOutput = & $Compiler '/DSetupValidation' '/DSetupUninstallValidation' `
        '/DSetupStartMenuValidation' "/O$root" $source 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($compileOutput -join [Environment]::NewLine) }
    $setup = Join-Path $root 'AetherSetupValidation.exe'
    $log = Join-Path $root 'setup.log'
    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TASKS=!autostart',
        "/DIR=`"$app`"","/TestProgramsDirectory=`"$programs`"","/LOG=`"$log`"")

    function Invoke-Setup {
        $process = Start-Process -FilePath $setup -ArgumentList $arguments -PassThru
        if (!$process.WaitForExit(60000)) {
            Stop-Process -Id $process.Id -Force
            throw 'Isolated Start Menu installer timed out.'
        }
        if ($process.ExitCode -ne 0) {
            throw "Isolated Start Menu installer failed:`n$(Get-Content -LiteralPath $log -Raw)"
        }
    }

    function New-Link([string]$Path, [string]$Target) {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($Path)
        $shortcut.TargetPath = $Target
        $shortcut.WorkingDirectory = [IO.Path]::GetDirectoryName($Target)
        $shortcut.Save()
    }

    function Assert-MainLink([switch]$AllowForeignRootLink) {
        $group = Join-Path $programs 'AETHER'
        $linkPath = Join-Path $group 'AETHER System Control.lnk'
        if (!(Test-Path -LiteralPath $linkPath -PathType Leaf)) {
            throw 'The AETHER group is missing its main shortcut.'
        }
        $links = @(Get-ChildItem -LiteralPath $group -Filter '*.lnk' -File)
        if ($links.Count -ne 1) { throw "Expected one managed shortcut, found $($links.Count)." }
        $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($linkPath)
        if (![IO.Path]::GetFullPath($shortcut.TargetPath).Equals(
                [IO.Path]::GetFullPath((Join-Path $app 'SystemCockpit.exe')),
                [StringComparison]::OrdinalIgnoreCase) -or
            ![IO.Path]::GetFullPath($shortcut.WorkingDirectory).Equals(
                [IO.Path]::GetFullPath($app), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The main shortcut target or working directory is incorrect.'
        }
        $rootLink = Join-Path $programs 'AETHER System Control.lnk'
        if (Test-Path -LiteralPath $rootLink) {
            $rootShortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($rootLink)
            if (!$AllowForeignRootLink -or
                [IO.Path]::GetFullPath($rootShortcut.TargetPath).Equals(
                    [IO.Path]::GetFullPath((Join-Path $app 'SystemCockpit.exe')),
                    [StringComparison]::OrdinalIgnoreCase)) {
                throw 'An obsolete or duplicate main shortcut remains in the Start Menu root.'
            }
        }
    }

    Invoke-Setup
    Assert-MainLink

    $legacyGroup = Join-Path $programs 'AETHER System Control'
    New-Item -ItemType Directory -Path $legacyGroup | Out-Null
    New-Link (Join-Path $programs 'AETHER System Control.lnk') (Join-Path $app 'SystemCockpit.exe')
    New-Link (Join-Path $legacyGroup 'AETHER System Control.lnk') (Join-Path $app 'SystemCockpit.exe')
    Invoke-Setup
    Assert-MainLink
    if (Test-Path -LiteralPath $legacyGroup) { throw 'An empty obsolete AETHER group was not removed.' }
    'PASS: update migrated verified root and obsolete-group links without duplicates.'

    $foreignTarget = Join-Path $root 'foreign.exe'
    Set-Content -LiteralPath $foreignTarget -Value 'foreign target'
    $legacyLink = Join-Path $programs 'AETHER System Control.lnk'
    New-Link $legacyLink $foreignTarget
    $group = Join-Path $programs 'AETHER'
    $mainLink = Join-Path $group 'AETHER System Control.lnk'
    Remove-Item -LiteralPath $mainLink
    Invoke-Setup
    Assert-MainLink -AllowForeignRootLink
    if (!(Test-Path -LiteralPath $legacyLink)) {
        throw 'A same-named shortcut with a foreign target was incorrectly removed.'
    }
    Set-Content -LiteralPath (Join-Path $group 'user-custom.txt') -Value 'must survive'
    'PASS: repair restored a missing shortcut and preserved same-named foreign links.'

    $uninstaller = Join-Path $app 'unins000.exe'
    if (!(Test-Path -LiteralPath $uninstaller)) { throw 'Isolated uninstaller was not registered.' }
    $process = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES',
        '/NORESTART',"/LOG=`"$(Join-Path $root 'uninstall.log')`"") -PassThru
    if (!$process.WaitForExit(60000)) {
        Stop-Process -Id $process.Id -Force
        throw 'Isolated Start Menu uninstall timed out.'
    }
    if ($process.ExitCode -ne 0) {
        throw "Isolated Start Menu uninstall failed:`n$(Get-Content -LiteralPath (Join-Path $root 'uninstall.log') -Raw)"
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Test-Path -LiteralPath $app) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    $appRemains = Test-Path -LiteralPath $app
    $mainLinkRemains = Test-Path -LiteralPath (Join-Path $group 'AETHER System Control.lnk')
    $customFileRemains = Test-Path -LiteralPath (Join-Path $group 'user-custom.txt')
    $foreignLinkRemains = Test-Path -LiteralPath $legacyLink
    if ($appRemains -or $mainLinkRemains -or !$customFileRemains -or !$foreignLinkRemains) {
        throw "Uninstall shortcut contract failed: app=$appRemains main=$mainLinkRemains custom=$customFileRemains foreign=$foreignLinkRemains"
    }
    'PASS: uninstall removed the managed shortcut and retained custom group content and foreign links.'

    $app = Join-Path $root 'empty-app'
    $programs = Join-Path $root 'empty-programs'
    New-Item -ItemType Directory -Path $programs | Out-Null
    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/TASKS=!autostart',
        "/DIR=`"$app`"","/TestProgramsDirectory=`"$programs`"","/LOG=`"$(Join-Path $root 'empty-setup.log')`"")
    Invoke-Setup
    $emptyUninstaller = Join-Path $app 'unins000.exe'
    $process = Start-Process -FilePath $emptyUninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES',
        '/NORESTART',"/LOG=`"$(Join-Path $root 'empty-uninstall.log')`"") -PassThru
    if (!$process.WaitForExit(60000)) {
        Stop-Process -Id $process.Id -Force
        throw 'Empty-group uninstall timed out.'
    }
    if ($process.ExitCode -ne 0) { throw 'Empty-group uninstall failed.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Test-Path -LiteralPath $app) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    if ((Test-Path -LiteralPath $app) -or (Test-Path -LiteralPath (Join-Path $programs 'AETHER'))) {
        throw 'Uninstall left the installation or an empty managed AETHER group.'
    }
    'PASS: uninstall removed the empty managed AETHER group.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
