param(
    [string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent)
)

$ErrorActionPreference = 'Stop'
$xamlFiles = Get-ChildItem (Join-Path $RepositoryRoot 'src\SystemCockpit') -Recurse -File -Filter '*.xaml'
$buttons = 0
$bound = 0
$missing = @()

foreach ($file in $xamlFiles) {
    [xml]$xml = Get-Content -LiteralPath $file.FullName -Raw
    $namespaceManager = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $namespaceManager.AddNamespace('p', 'http://schemas.microsoft.com/winfx/2006/xaml/presentation')
    foreach ($button in $xml.SelectNodes('//p:Button', $namespaceManager)) {
        $buttons++
        $click = $button.GetAttribute('Click')
        $command = $button.GetAttribute('Command')
        if ($click -or $command) {
            $bound++
        } else {
            $missing += "$($file.FullName): $($button.OuterXml)"
        }
    }
}

if ($missing.Count -gt 0) {
    throw "Button contract audit failed for $($missing.Count) unbound XAML button(s):`n" + ($missing -join "`n")
}

$csharpButtons = Get-ChildItem (Join-Path $RepositoryRoot 'src\SystemCockpit') -Recurse -File -Filter '*.cs' |
    Select-String -Pattern '\bnew\s+Button\b' -AllMatches |
    ForEach-Object { $_.Matches.Count } |
    Measure-Object -Sum

Write-Output "AETHER button audit: $buttons XAML buttons, $bound bound actions, $([int]$csharpButtons.Sum) code-created buttons."
