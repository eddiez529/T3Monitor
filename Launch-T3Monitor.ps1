[CmdletBinding()]
param(
    [switch]$Rebuild,
    [switch]$PublishOnly,
    [switch]$NoDialog,
    [string]$OutputDirectory = (Join-Path $env:LOCALAPPDATA 'T3-Monitor\app')
)
try {
. (Join-Path $PSScriptRoot 'scripts\Publish-Common.ps1')
$dir = Resolve-MonitorOutput $OutputDirectory
$exe = Join-Path $dir 'T3Monitor.exe'
if ($Rebuild -or $PublishOnly -or !(Test-Path -LiteralPath $exe -PathType Leaf)) {
    Publish-MonitorBuild 'T3Monitor' $dir
}
if ($PublishOnly) { return }
Start-Process -FilePath $exe -WorkingDirectory $dir
} catch {
    if (!$NoDialog) {
        Add-Type -AssemblyName System.Windows.Forms
        [void][System.Windows.Forms.MessageBox]::Show($_.Exception.Message,'T3 Monitor')
    }
    throw
}
