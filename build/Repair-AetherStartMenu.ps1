param(
    [Parameter(Mandatory=$true)][string]$ProgramsDirectory,
    [string]$InstallDirectory,
    [string]$PreviousInstallDirectory
)

$ErrorActionPreference = 'Stop'
$programs = [IO.Path]::GetFullPath($ProgramsDirectory).TrimEnd('\')
if (!(Test-Path -LiteralPath $programs -PathType Container)) {
    throw "Start Menu Programs directory is missing: $programs"
}
$programsItem = Get-Item -LiteralPath $programs -Force
if ($programsItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Start Menu Programs directory must not be a link: $programs"
}

$installDirectories = @($InstallDirectory, $PreviousInstallDirectory) |
    Where-Object { $_ } |
    ForEach-Object { [IO.Path]::GetFullPath($_).TrimEnd('\') } |
    Select-Object -Unique
if (!$installDirectories.Count) { exit 0 }

$shell = New-Object -ComObject WScript.Shell
$legacyLinks = @(
    @{Name='AETHER System Control.lnk'; Target='SystemCockpit.exe'; Arguments=''},
    @{Name='AETHER Lokale KI einrichten.lnk'; Target='AetherLocalAiSetup\AetherLocalAiSetup.exe'; Arguments=''},
    @{Name='AETHER Zentralverwaltung - Clientdienst einrichten.lnk';
        Target='WindowsPowerShell\v1.0\powershell.exe'; Arguments='-NoLogo -NoProfile -ExecutionPolicy Bypass -File "{install}\Configure-ManagedClient.ps1"'; SystemRoot='System32'},
    @{Name='AETHER Bildschirmschoner - Einstellungen.lnk'; Target='AetherMainboard.scr'; Arguments='/c'},
    @{Name='AETHER Bildschirmschoner - Datei anzeigen.lnk';
        Target='explorer.exe'; Arguments='/select,"{install}\AetherMainboard.scr"'; SystemRoot='System32'}
)
$obsoleteGroups = @('AETHER System Control')

foreach ($directory in @($programs) + @($obsoleteGroups | ForEach-Object { Join-Path $programs $_ })) {
    if (!(Test-Path -LiteralPath $directory -PathType Container)) { continue }
    $directoryItem = Get-Item -LiteralPath $directory -Force
    if ($directoryItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to inspect a redirected AETHER Start Menu group: $directory"
    }

    foreach ($link in $legacyLinks) {
        $shortcutPath = Join-Path $directory $link.Name
        if (!(Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { continue }
        $shortcutItem = Get-Item -LiteralPath $shortcutPath -Force
        if ($shortcutItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to remove a redirected shortcut: $shortcutPath"
        }
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $targetMatches = $false
        foreach ($install in $installDirectories) {
            if ($link.ContainsKey('SystemRoot')) {
                if ($link.SystemRoot) {
                    $expectedTarget = Join-Path $env:windir (Join-Path $link.SystemRoot $link.Target)
                }
                else {
                    $expectedTarget = Join-Path $env:windir $link.Target
                }
                $expectedArguments = $link.Arguments.Replace('{install}', $install)
            }
            else {
                $expectedTarget = Join-Path $install $link.Target
                $expectedArguments = $link.Arguments
            }
            if ([IO.Path]::GetFullPath($shortcut.TargetPath).Equals(
                    [IO.Path]::GetFullPath($expectedTarget), [StringComparison]::OrdinalIgnoreCase) -and
                [string]::Equals([string]$shortcut.Arguments, $expectedArguments,
                    [StringComparison]::OrdinalIgnoreCase)) {
                $targetMatches = $true
                break
            }
        }
        if ($targetMatches) {
            Remove-Item -LiteralPath $shortcutPath -Force
            Write-Output "Removed obsolete AETHER shortcut: $shortcutPath"
        }
    }
}

foreach ($groupName in $obsoleteGroups) {
    $group = Join-Path $programs $groupName
    if (!(Test-Path -LiteralPath $group -PathType Container)) { continue }
    if (!(Get-ChildItem -LiteralPath $group -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $group -Force
        Write-Output "Removed empty obsolete AETHER group: $group"
    }
}
