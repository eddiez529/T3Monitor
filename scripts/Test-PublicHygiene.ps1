[CmdletBinding()]
param(
    [string]$Root,
    [string]$ExtraForbiddenTermsFile
)
$ErrorActionPreference = 'Stop'
if (!$Root) { $Root = Split-Path -Parent $PSScriptRoot }
$base = (Resolve-Path -LiteralPath $Root).ProviderPath
$terms = @()
if ($ExtraForbiddenTermsFile) {
    $terms = @([IO.File]::ReadAllLines((Resolve-Path -LiteralPath $ExtraForbiddenTermsFile).ProviderPath) |
        Where-Object { ![string]::IsNullOrWhiteSpace($_) })
    if (!$terms.Count) { throw 'Empty supplemental checks.' }
}
if (Test-Path -LiteralPath (Join-Path $base '.git')) {
    $files = @(& git -C $base -c core.quotepath=false ls-files --cached --others --exclude-standard)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate repository.' }
} else {
    $files = @(Get-ChildItem -LiteralPath $base -File -Force -Recurse |
        ForEach-Object { $_.FullName.Substring($base.Length+1) })
}
if (!$files.Count) { throw 'No files checked.' }
$invalid = 0
foreach ($relative in $files) {
    $file = Get-Item -LiteralPath (Join-Path $base $relative) -Force
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $relative -match '(^|[\\/])(app|hub|bin|obj|\.vs|\.codegraph|dist|publish|out)([\\/]|$)' -or
        $file.Name -match '^(sync\.token|hub-cache\.json|hub\.config\.json|t3-monitor\.config\.json|\.env|SYNC-V1\.md)(\.|$)|\.(sqlite3?(-wal|-shm)?|db|log|zip|pdb|dll|exe|pem|key)$') {
        throw 'Unexpected runtime file or link.'
    }
    $body = [IO.File]::ReadAllText($file.FullName,[Text.UTF8Encoding]::new($false,$true))
    $bad = $body -match '(?i)([a-z]:[\\/]+Users[\\/]+[^\\/\s]+[\\/]|/(home|Users)/[^/\s]+/[^/\s]+/|Bearer\s+[a-f0-9]{64}|-----BEGIN [A-Z ]*PRIVATE KEY-----)'
    foreach ($match in [regex]::Matches($body,'(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.]|/\d{1,2}\b)')) {
        $ip = $null
        if (![Net.IPAddress]::TryParse($match.Value,[ref]$ip)) { continue }
        $b = $ip.GetAddressBytes()
        if ($b[0] -eq 10 -or ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31) -or
            ($b[0] -eq 192 -and $b[1] -eq 168) -or ($b[0] -eq 100 -and $b[1] -ge 64 -and $b[1] -le 127)) {
            $bad = $true
        }
    }
    foreach ($term in $terms) {
        if ($body.IndexOf($term,[StringComparison]::OrdinalIgnoreCase) -ge 0 -or
            $relative.IndexOf($term,[StringComparison]::OrdinalIgnoreCase) -ge 0) { $bad = $true }
    }
    if ($bad) {
        $invalid++
        Write-Output "Rejected file number $([array]::IndexOf($files,$relative)+1)"
    }
}
if ($invalid) { throw "Public hygiene check rejected $invalid files." }
Write-Output "Public hygiene passed: $($files.Count) files."
