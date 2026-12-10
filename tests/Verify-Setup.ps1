param(
    [string]$Compiler = (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    [switch]$RegisterIsolatedTask,
    [string]$HardwareAssessmentPublishDirectory
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path (Join-Path $PSScriptRoot '..\build\AetherCockpit.iss')).Path
$setupText = Get-Content -LiteralPath $source -Raw
if ($setupText -notmatch 'Source: "\{#PublishDir\}\\Aether\.scr"; DestDir: "\{sys\}"; Tasks: screensaver; Flags: ignoreversion' -or
    $setupText -notmatch 'Root: HKLM64; Subkey: "Software\\AetherCockpit"; ValueType: string; ValueName: "InstallPath"; ValueData: "\{app\}"; Tasks: screensaver; Flags: uninsdeletevalue uninsdeletekeyifempty') {
    throw 'Discoverable Windows SCR must be opt-in, installation-bound and removed on uninstall.'
}
if ($setupText -notmatch '\[Languages\]\r?\nName: "german"; MessagesFile: "compiler:Languages\\German\.isl"') {
    throw 'Installer standard pages must use the bundled German Inno Setup language resource.'
}
foreach ($label in @('AETHER aktualisieren (empfohlen',
    'AETHER sauber neu installieren (nur AETHER-eigene Konfiguration')) {
    if (!$setupText.Contains($label)) { throw "Installer lifecycle choice is missing: $label" }
}
if ($setupText.Contains('DeepCleanupConsent') -or $setupText.Contains('DeepOllamaCleanup') -or
    $setupText.Contains('LifecyclePreview()')) {
    throw 'Installer cleanup must not remove independent Ollama runtimes or user model stores.'
}
if ($setupText -notmatch 'AETHER Bildschirmschoner - Datei anzeigen"; Filename: "\{win\}\\explorer\.exe"') {
    throw 'The screensaver file shortcut must use the existing Windows Explorer executable.'
}
Write-Output 'PASS: production SCR discovery file and matching uninstallable HKLM64 path are both gated by screensaver consent.'
Write-Output 'PASS: all standard Inno Setup pages are configured to use German messages.'
Write-Output 'PASS: the screensaver file shortcut targets the installed Windows Explorer executable.'
$launch = Get-Content -LiteralPath $source |
    Where-Object { $_ -match '^Filename: "\{app\}\\SystemCockpit\.exe"; Description:' }
if (@($launch).Count -ne 1 -or $launch -notmatch '\brunascurrentuser\b') {
    throw 'The post-install application launch must retain the elevated setup token.'
}
$directory = Join-Path ([System.IO.Path]::GetTempPath()) ('AetherSetupTest-' + [guid]::NewGuid().ToString('N'))
[System.IO.Directory]::CreateDirectory($directory) | Out-Null
try {
    $defines = @('/DSetupValidation')
    if ($RegisterIsolatedTask) { $defines += '/DSetupTaskRegistrationValidation' }
    if ($HardwareAssessmentPublishDirectory) {
        $assessmentPath = (Resolve-Path -LiteralPath $HardwareAssessmentPublishDirectory).Path
        $defines += '/DSetupHardwareAssessmentValidation', "/DAssessmentPublishDir=$assessmentPath"
    }
    $output = & $Compiler @defines "/O$directory" $source 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
    $mutexCreated = $false
    $lifecycleMutex = [Threading.Mutex]::new($true, 'Local\AETHER-Setup-Validation', [ref]$mutexCreated)
    try {
        $mutexLog = Join-Path $directory 'concurrent-setup.log'
        $mutexProcess = Start-Process -FilePath (Join-Path $directory 'AetherSetupValidation.exe') -ArgumentList @(
            '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=!autostart', "/LOG=`"$mutexLog`""
        ) -PassThru
        if (!$mutexProcess.WaitForExit(10000)) {
            Stop-Process -Id $mutexProcess.Id -Force
            throw 'Concurrent Setup validation did not stop at the lifecycle mutex.'
        }
        if ($mutexProcess.ExitCode -eq 0) {
            throw 'A second Setup process proceeded while the AETHER lifecycle mutex was held.'
        }
        Write-Output 'PASS: concurrent Setup rejected while the lifecycle mutex is held.'
    } finally {
        if ($lifecycleMutex.WaitOne(0)) { $lifecycleMutex.ReleaseMutex() }
        $lifecycleMutex.Dispose()
    }
    $scenarios = @(
        @{Name='enabled'; Tasks='autostart,screensaver'; Upgrade=0; Reconfigure=0; Ast='-AST'; Expected='TASK_XML_VALIDATION passed'},
        @{Name='disabled'; Tasks='!autostart'; Upgrade=0; Reconfigure=0; Expected='task deletion skipped'},
        @{Name='silent-noconsent'; Tasks='autostart'; Upgrade=0; Reconfigure=0; PageConsent=0; Expected='task deletion skipped'; Also='AETHER SILENT AUTOSTART SKIPPED'},
        @{Name='silent-param-consent'; Tasks='autostart'; Upgrade=0; Reconfigure=0; PageConsent=0; AutostartConsent=1; Expected='TASK_XML_VALIDATION passed'},
        @{Name='update-preserve'; Tasks='autostart'; Upgrade=1; Reconfigure=0; Ast='/AST'; Expected='AETHER UPDATE PRESERVATION PASS'},
        @{Name='update-reconfigure'; Tasks='autostart'; Upgrade=1; Reconfigure=1; Expected='TASK_XML_VALIDATION passed'}
    )
    if ($RegisterIsolatedTask) {
        $scenarios = @(@{Name='isolated-registration'; Tasks='autostart'; Upgrade=0; Reconfigure=0; Expected='AETHER TASK CLEANUP PASS'})
    }
    foreach ($scenario in $scenarios) {
        $name = $scenario.Name
        $log = Join-Path $directory "$name.log"
        $captureDirectory = Join-Path $directory "progress-$name"
        [IO.Directory]::CreateDirectory($captureDirectory) | Out-Null
        $testTaskName = 'AETHER Setup Regression ' + [guid]::NewGuid().ToString('N')
        $pageConsent = if ($scenario.ContainsKey('PageConsent')) { $scenario.PageConsent } else { 1 }
        $arguments = @(
            '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/TASKS=$($scenario.Tasks)",
            "/TestUpgrade=$($scenario.Upgrade)", "/TestReconfigure=$($scenario.Reconfigure)",
            "/TestPageConsent=$pageConsent",
            "/TestTaskName=`"$testTaskName`"", "/LOG=`"$log`""
        )
        $arguments += "/TestProgressCapture=`"$captureDirectory`""
        $astExpected = if ($scenario.ContainsKey('Ast')) { 'true' } else { 'false' }
        $arguments += "/TestAstExpected=$astExpected"
        if ($scenario.ContainsKey('Ast')) { $arguments += $scenario.Ast }
        if ($scenario.ContainsKey('AutostartConsent')) { $arguments += "/AutostartConsent=$($scenario.AutostartConsent)" }
        $process = Start-Process -FilePath (Join-Path $directory 'AetherSetupValidation.exe') -ArgumentList $arguments -PassThru
        if (!$process.WaitForExit(60000)) {
            Stop-Process -Id $process.Id -Force
            throw "Setup validation timed out: $name"
        }
        $process.Refresh()
        $text = Get-Content -LiteralPath $log -Raw
        if ($process.ExitCode -ne 0 -or $text -notmatch 'AETHER SETUP VALIDATION PASS' -or
            $text -notmatch 'AETHER FILE REPLACEMENT PASS' -or $text -notmatch 'AETHER OPTIONAL SCREENSAVER PASS' -or
            $text -notmatch 'AETHER AST MODE VALIDATION PASS' -or
            $text -match 'Runtime error|raised an exception') {
            throw "Setup validation failed ($name):`n$text"
        }
        $expected = $scenario.Expected
        if (!$text.Contains($expected)) {
            throw "Setup validation did not execute the expected autostart branch: $name"
        }
        if ($HardwareAssessmentPublishDirectory) {
            $assessmentPosition = $text.IndexOf('AETHER HARDWARE ASSESSMENT PASS')
            $replacementPosition = $text.IndexOf('AETHER FILE REPLACEMENT PASS')
            if ($assessmentPosition -lt 0 -or $replacementPosition -lt 0 -or
                $assessmentPosition -ge $replacementPosition) {
                throw "Setup did not complete its hardware assessment before file replacement: $name"
            }
        }
        if ($scenario.ContainsKey('Also') -and !$text.Contains($scenario.Also)) {
            throw "Setup validation did not log the expected silent-consent marker: $name"
        }
        if ($text -notmatch 'AETHER INSTALLER PROGRESS visible=true left=\d+ top=\d+ width=(?<width>\d+) height=(?<height>\d+) nativeVisible=false') {
            throw "Installer progress gauge was not visibly bound to wpInstalling: $name"
        }
        $progressMatch = [regex]::Match($text,
            'AETHER INSTALLER PROGRESS visible=true left=\d+ top=\d+ width=(?<width>\d+) height=(?<height>\d+) nativeVisible=false')
        if ([int]$progressMatch.Groups['width'].Value -lt 200 -or
            [int]$progressMatch.Groups['height'].Value -lt 10) {
            throw "Installer progress gauge geometry is not useful: $name"
        }
        $samples = [regex]::Matches($text,
            'AETHER INSTALLER PROGRESS sample current=(?<current>\d+) max=(?<max>\d+) fill=(?<fill>\d+) track=(?<track>\d+)')
        if ($samples.Count -lt 1) {
            throw "Installer did not report real progress: $name"
        }
        $fillValues = @($samples | ForEach-Object { [int]$_.Groups['fill'].Value } | Select-Object -Unique)
        if ($name -eq 'enabled' -and $fillValues.Count -lt 2) {
            throw "Installer progress fill did not change with real CurProgress/MaxProgress: $name"
        }
        foreach ($sample in $samples) {
            if ([int]$sample.Groups['fill'].Value -lt 0 -or
                [int]$sample.Groups['fill'].Value -gt [int]$sample.Groups['track'].Value) {
                throw "Installer progress fill escaped its track: $name"
            }
        }
        if ($text -notmatch 'AETHER INSTALLER PROGRESS visible=false page=') {
            throw "Installer progress remained visible outside the processing page: $name"
        }
        $captures = @(Get-ChildItem -LiteralPath $captureDirectory -File -Filter 'progress-*.bmp' |
            Sort-Object Name)
        if ($captures.Count -lt 1) {
            throw "Installer produced no rendered progress bitmap: $name"
        }
        function Read-ProgressBitmap([IO.FileInfo]$File) {
            Add-Type -AssemblyName System.Drawing
            $bitmap = [Drawing.Bitmap]::FromFile($File.FullName)
            try {
                $dark = 0
                $cyan = 0
                $magenta = 0
                $filledColumns = New-Object 'System.Collections.Generic.HashSet[int]'
                for ($x = 0; $x -lt $bitmap.Width; $x++) {
                    for ($y = 0; $y -lt $bitmap.Height; $y++) {
                        $pixel = $bitmap.GetPixel($x, $y)
                        if ($pixel.R -lt 50 -and $pixel.G -lt 40 -and $pixel.B -lt 50) { $dark++ }
                        if ($pixel.G -gt 200 -and $pixel.B -gt 150 -and $pixel.R -lt 100) { $cyan++ }
                        if ($pixel.R -gt 150 -and $pixel.B -gt 150 -and $pixel.G -lt 120) { $magenta++ }
                        if ($x -lt ($bitmap.Width - 2) -and $y -ge 4 -and $y -lt ($bitmap.Height - 2) -and
                            $pixel.G -gt 200 -and $pixel.B -gt 150 -and $pixel.R -lt 100) {
                            [void]$filledColumns.Add($x)
                        }
                    }
                }
                return [pscustomobject]@{
                    Width = $bitmap.Width
                    Height = $bitmap.Height
                    DarkPixels = $dark
                    CyanPixels = $cyan
                    MagentaPixels = $magenta
                    FilledWidth = if ($filledColumns.Count) { @($filledColumns | Sort-Object)[-1] } else { 0 }
                }
            }
            finally { $bitmap.Dispose() }
        }
        $pixelFacts = @($captures | ForEach-Object { Read-ProgressBitmap $_ })
        foreach ($facts in $pixelFacts) {
            if ($facts.Width -lt 200 -or $facts.Height -lt 10 -or
                $facts.DarkPixels -eq 0 -or $facts.CyanPixels -eq 0 -or $facts.MagentaPixels -eq 0) {
                throw "Rendered installer progress bitmap lacks AETHER pixel contract: $name"
            }
        }
        if ($name -eq 'enabled' -and
            (@($pixelFacts | ForEach-Object { $_.FilledWidth } | Select-Object -Unique).Count -lt 2)) {
            throw 'Rendered progress bitmap did not change filled width for real progress.'
        }
        Write-Output "PASS: rendered AETHER installer progress pixels, file '$($captures[0].Name)': $($pixelFacts[0].Width)x$($pixelFacts[0].Height)."
        if ($RegisterIsolatedTask) {
            if ($text -notmatch 'AETHER TASK REGISTRATION PASS') { throw 'Isolated registration was not verified.' }
            $scheduler = New-Object -ComObject 'Schedule.Service'
            $scheduler.Connect()
            $remaining = @($scheduler.GetFolder('\').GetTasks(1)) |
                Where-Object { $_.Name -eq $testTaskName }
            if ($remaining) { throw "Isolated task cleanup failed: $testTaskName" }
            Write-Output 'PASS: isolated disabled task registered and removed; no logon trigger, production task unchanged.'
        }
        else {
            Write-Output "PASS: production post-install profile, upgrade and consent checks: $name (no task registered/deleted)."
        }
    }
    if ($HardwareAssessmentPublishDirectory) {
        $failureHelper = Join-Path $directory 'assessment-failure-helper'
        $failureOutput = Join-Path $directory 'assessment-failure-setup'
        New-Item -ItemType Directory -Path $failureHelper,$failureOutput | Out-Null
        Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\where.exe') `
            -Destination (Join-Path $failureHelper 'AetherLocalAiSetup.exe')
        $output = & $Compiler '/DSetupValidation' '/DSetupHardwareAssessmentValidation' `
            "/DAssessmentPublishDir=$failureHelper" "/O$failureOutput" $source 2>&1
        if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
        $failureLog = Join-Path $directory 'assessment-failure.log'
        $failure = Start-Process -FilePath (Join-Path $failureOutput 'AetherSetupValidation.exe') `
            -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
                '/TASKS=!autostart', "/LOG=`"$failureLog`"") -PassThru
        if (!$failure.WaitForExit(60000)) {
            Stop-Process -Id $failure.Id -Force
            throw 'Hardware assessment failure scenario timed out.'
        }
        $failureText = Get-Content -LiteralPath $failureLog -Raw
        if ($failure.ExitCode -eq 0 -or
            !$failureText.Contains('AETHER HARDWARE ASSESSMENT: helper did not complete') -or
            $failureText.Contains('AETHER FILE REPLACEMENT PASS')) {
            throw 'A failed hardware assessment did not stop Setup before file replacement.'
        }
        Write-Output 'PASS: hardware assessment failure stops silent Setup before file replacement.'
    }
    Write-Output 'PASS: elevated post-install launch flag is present (application was not launched).'
}
finally {
    Remove-Item -LiteralPath $directory -Recurse -Force
}

& (Join-Path $PSScriptRoot 'Verify-StartMenu.ps1') -Compiler $Compiler
if ($LASTEXITCODE -ne 0) { throw 'Start Menu regression checks failed.' }
