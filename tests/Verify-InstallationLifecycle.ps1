$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('AetherLifecycleTest-' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'app'
$data = Join-Path $root 'data'
$localAi = Join-Path $root 'local-ai'
$script = Resolve-Path (Join-Path $PSScriptRoot '..\build\Aether-InstallationLifecycle.ps1')
New-Item -ItemType Directory -Path $app,(Join-Path $data 'Guardian'),$localAi -Force | Out-Null
Copy-Item (Join-Path $PSScriptRoot '..\build\aether-install.id') (Join-Path $app 'aether-install.id')
Set-Content -LiteralPath (Join-Path $data 'settings.json') -Value '{"ConfigurationSchemaVersion":1}'
Set-Content -LiteralPath (Join-Path $data 'Guardian\cases.json') -Value '{"cases":[]}'
Set-Content -LiteralPath (Join-Path $localAi 'foreign.bin') -Value 'protected'
try {
    $inspection = & $script -Action Inspect -InstallDirectory $app -DataDirectory $data -LocalAiDirectory $localAi |
        ConvertFrom-Json
    if ($inspection.install.path -ne $app -or !$inspection.data.settingsPresent -or
        !$inspection.data.guardianPresent -or $inspection.unknownDeletionAllowed) {
        throw 'Lifecycle inventory did not expose the expected safe state.'
    }
    if ($inspection.install.ownership -ne 'unknown') {
        throw 'A marker alone was incorrectly treated as a complete installation identity.'
    }

    $rollback = (& $script -Action Backup -InstallDirectory $app -DataDirectory $data).Trim()
    Remove-Item -LiteralPath $data -Recurse -Force
    & $script -Action Restore -DataDirectory $data -RollbackDirectory $rollback | Out-Null
    if ((Get-Content -LiteralPath (Join-Path $data 'settings.json') -Raw) -notmatch 'ConfigurationSchemaVersion' -or
        !(Test-Path -LiteralPath (Join-Path $data 'Guardian\cases.json'))) {
        throw 'Configuration and Guardian rollback did not restore atomically.'
    }

    $rollbackStore = Join-Path (Split-Path $data -Parent) '.AetherUpdateRollback'
    $rollbackVerified = Join-Path $rollbackStore ('b' * 32)
    New-Item -ItemType Directory -Path $rollbackVerified -Force | Out-Null
    [ordered]@{
        schemaVersion = 1
        rollbackId = ('b' * 32)
        status = 'RollbackVerified'
        error = ''
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $rollbackVerified 'state.json') -Encoding UTF8

    $alreadyFirst = (& $script -Action RecoverIncomplete -InstallDirectory $app -DataDirectory $data | Out-String).Trim()
    $alreadySecond = (& $script -Action RecoverIncomplete -InstallDirectory $app -DataDirectory $data | Out-String).Trim()
    if ($alreadyFirst -notmatch 'ALREADY RESTORED' -or
        $alreadySecond -notmatch 'ALREADY RESTORED') {
        throw 'Verified RollbackVerified recovery did not remain idempotently AlreadyRestored.'
    }
    if ($alreadyFirst -match 'INCOMPLETE UPGRADE RESTORED; RESTART SETUP' -or
        $alreadySecond -match 'INCOMPLETE UPGRADE RESTORED; RESTART SETUP') {
        throw 'AlreadyRestored recovery was classified as a fresh Restored recovery.'
    }

    $denied = $false
    try {
        & $script -Action DeepOllamaCleanup
    } catch { $denied = $true }
    if (!$denied -or !(Test-Path -LiteralPath (Join-Path $localAi 'foreign.bin'))) {
        throw 'Unsupported broad Ollama cleanup modified a foreign local AI file.'
    }

    & $script -Action CleanAether -InstallDirectory $app -DataDirectory $data `
        -LocalAiDirectory $localAi -ValidationRoot $root | Out-Null
    if ((Test-Path -LiteralPath $app) -or (Test-Path -LiteralPath $data) -or
        !(Test-Path -LiteralPath (Join-Path $localAi 'foreign.bin'))) {
        throw 'Clean AETHER preparation removed foreign/unknown data or retained AETHER installation data.'
    }
    'PASS: lifecycle inspection, update rollback, rejected broad Ollama cleanup, and ownership-safe clean reinstall preflight.'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
