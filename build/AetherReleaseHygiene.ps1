$ErrorActionPreference = 'Stop'

if (-not ('AetherReleaseHygieneScanner' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

public static class AetherReleaseHygieneScanner
{
    private static readonly Regex[] Rules = {
        new Regex(@"(?i)[a-z]:[\\/]{1,2}users[\\/]{1,2}(?!(?:<[^>]+>|%[^%]+%|\{[^}]+\}|username|user|alice|bob|example|public)(?:[\\/\x00\s""']|$))[^\\/\x00\s""'<>|]+", RegexOptions.Compiled),
        new Regex(@"(?i)[a-z]:[\\/]{1,2}(?:temp|tmp)[\\/]{1,2}[^\\/\x00\s""'<>|]+", RegexOptions.Compiled),
        new Regex(@"(?i)(?:\.copilot[\\/]{1,2}session-state|agentSessionData[\\/]{1,2}|\.AetherRC-[0-9a-f]{32}\.tmp)", RegexOptions.Compiled),
        new Regex(@"-----BEGIN (?:RSA |EC |OPENSSH |DSA |ENCRYPTED )?PRIVATE KEY-----", RegexOptions.Compiled),
        new Regex(@"\bgh[pousr]_[A-Za-z0-9]{36,}\b", RegexOptions.Compiled),
        new Regex(@"\bgithub_pat_[A-Za-z0-9_]{40,}\b", RegexOptions.Compiled),
        new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled),
        new Regex(@"(?i)[""'](?:password|passwd|secret|access[_-]?token|api[_-]?key)[""']\s*[:=]\s*[""'](?!(?:example|sample|dummy|placeholder|changeme|your|test|redacted|replace|\$|%|<|\{))[^""'\s]{12,}[""']", RegexOptions.Compiled)
    };

    public static bool ContainsForbiddenData(Stream input, string repository)
    {
        byte[] buffer = new byte[1024 * 1024 + 4096];
        int kept = 0;
        int read;
        while ((read = input.Read(buffer, kept, buffer.Length - kept)) > 0) {
            int count = kept + read;
            string ascii = Encoding.GetEncoding(28591).GetString(buffer, 0, count);
            string wide = Encoding.Unicode.GetString(buffer, 0, count - (count % 2));
            string wideOdd = count > 1 ? Encoding.Unicode.GetString(buffer, 1, (count - 1) - ((count - 1) % 2)) : "";
            if (Matches(ascii, repository) || Matches(wide, repository) || Matches(wideOdd, repository)) return true;
            kept = Math.Min(4096, count);
            if ((kept % 2) != (count % 2)) kept--;
            Buffer.BlockCopy(buffer, count - kept, buffer, 0, kept);
        }
        return false;
    }

    private static bool Matches(string text, string repository)
    {
        if (Has(text, "users") && Rules[0].IsMatch(text)) return true;
        if (Has(text, "temp") || Has(text, "tmp")) {
            foreach (Match match in Rules[1].Matches(text)) {
                if (!String.Equals(match.Value.Replace('/', '\\'), @"C:\Temp\dism.log",
                    StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        if ((Has(text, ".copilot") || Has(text, "agentSessionData") || Has(text, ".AetherRC-")) &&
            Rules[2].IsMatch(text)) return true;
        if (Has(text, "BEGIN") && Rules[3].IsMatch(text)) return true;
        if ((Has(text, "ghp_") || Has(text, "gho_") || Has(text, "ghu_") ||
             Has(text, "ghs_") || Has(text, "ghr_")) && Rules[4].IsMatch(text)) return true;
        if (Has(text, "github_pat_") && Rules[5].IsMatch(text)) return true;
        if (Has(text, "AKIA") && Rules[6].IsMatch(text)) return true;
        if ((Has(text, "password") || Has(text, "passwd") || Has(text, "secret") ||
             Has(text, "token") || Has(text, "key")) && Rules[7].IsMatch(text)) return true;
        return ContainsPath(text, repository) ||
            ContainsPath(text, Environment.GetEnvironmentVariable("USERPROFILE"));
    }

    private static bool Has(string text, string value)
    {
        return text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool ContainsPath(string text, string path)
    {
        if (String.IsNullOrEmpty(path)) return false;
        string normalized = path.Replace('/', '\\');
        return text.IndexOf(normalized, StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf(normalized.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf(normalized.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
'@
}

function Assert-AetherHygienicName {
    param([Parameter(Mandatory=$true)][string]$Name)
    $normalized = $Name.Replace('\', '/')
    if ($normalized -match '(?i)(^|/)(?:[^/]*checkpoint[^/]*|session-state|session-files|agentsessiondata|[^/]*rollbackstore[^/]*|\.aetherupdaterollback|fixtures?|logs?)(?:/|$)' -or
        $normalized -match '(?i)(^|/)[^/]*session[^/]*\.(?:json|md|txt|log)$' -or
        $normalized -match '(?i)\.(?:log|pdb|dmp|bak|tmp|key|pfx|p12|gguf|safetensors)$' -or
        $normalized -match '(^/|(^|/)\.\.(/|$)|^[a-zA-Z]:)' -or $normalized.Contains([char]0)) {
        throw 'Release hygiene rejected an unsafe payload filename.'
    }
}

function Assert-AetherHygienicStream {
    param([Parameter(Mandatory=$true)][IO.Stream]$Stream,
          [Parameter(Mandatory=$true)][string]$RepositoryRoot)
    if ([AetherReleaseHygieneScanner]::ContainsForbiddenData($Stream, $RepositoryRoot)) {
        throw 'Release hygiene rejected sensitive path or credential data in a payload.'
    }
}

function Assert-AetherHygienicFile {
    param([Parameter(Mandatory=$true)][string]$Path,
          [Parameter(Mandatory=$true)][string]$Name,
          [Parameter(Mandatory=$true)][string]$RepositoryRoot)
    Assert-AetherHygienicName $Name
    $file = Get-Item -LiteralPath $Path
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Release hygiene rejected a reparse point.'
    }
    $stream = [IO.File]::OpenRead($file.FullName)
    try { Assert-AetherHygienicStream $stream $RepositoryRoot }
    finally { $stream.Dispose() }
    if ($Name -match '(?i)\.gz$') {
        $stream = [IO.File]::OpenRead($file.FullName)
        try {
            $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress)
            try { Assert-AetherHygienicStream $gzip $RepositoryRoot }
            finally { $gzip.Dispose() }
        } finally { $stream.Dispose() }
    }
}

function Assert-AetherHygienicDirectory {
    param([Parameter(Mandatory=$true)][string]$Directory,
          [Parameter(Mandatory=$true)][string]$RepositoryRoot)
    $base = [IO.Path]::GetFullPath($Directory).TrimEnd('\') + '\'
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Recurse -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Release hygiene rejected a reparse point.'
        }
        $name = $item.FullName.Substring($base.Length)
        Assert-AetherHygienicName $name
        if (!$item.PSIsContainer) {
            Assert-AetherHygienicFile -Path $item.FullName -Name $name -RepositoryRoot $RepositoryRoot
        }
    }
}

function Assert-AetherHygienicZip {
    param([Parameter(Mandatory=$true)][string]$Path,
          [Parameter(Mandatory=$true)][string]$RepositoryRoot)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($zip.Entries.Count -eq 0) { throw 'Release hygiene rejected an empty archive.' }
        foreach ($entry in $zip.Entries) {
            Assert-AetherHygienicName $entry.FullName
            if ($entry.Name -eq '') { continue }
            $stream = $entry.Open()
            try {
                if ($entry.FullName -match '(?i)\.gz$') {
                    $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress)
                    try { Assert-AetherHygienicStream $gzip $RepositoryRoot }
                    finally { $gzip.Dispose() }
                } else {
                    Assert-AetherHygienicStream $stream $RepositoryRoot
                }
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
}
