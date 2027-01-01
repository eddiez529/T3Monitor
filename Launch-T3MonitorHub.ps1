[CmdletBinding()]
param(
    [switch]$Rebuild,
    [switch]$PublishOnly,
    [switch]$NoDialog,
    [string]$OutputDirectory = (Join-Path $env:LOCALAPPDATA 'T3-Monitor\hub')
)
. (Join-Path $PSScriptRoot 'scripts\Publish-Common.ps1')
$dir = Resolve-MonitorOutput $OutputDirectory
$exe = Join-Path $dir 'T3Monitor.Hub.exe'
if ($Rebuild -or $PublishOnly -or !(Test-Path -LiteralPath $exe -PathType Leaf)) {
    Publish-MonitorBuild 'T3Monitor.Hub' $dir
}
if ($PublishOnly) { return }

foreach ($file in @('hub.config.json','sync.token')) {
    if (!(Test-Path -LiteralPath (Join-Path $dir $file) -PathType Leaf)) { throw "Missing $file." }
}
$process = Start-Process -FilePath $exe -WorkingDirectory $dir -WindowStyle Hidden -PassThru
if ($process.WaitForExit(1500)) { throw "Hub exited at startup ($($process.ExitCode))." }
Write-Output "Hub process started (PID $($process.Id)). Verify authenticated health separately."
