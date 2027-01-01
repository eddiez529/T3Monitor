[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$OutputDirectory)
. (Join-Path $PSScriptRoot 'scripts\Publish-Common.ps1')
Publish-MonitorBuild 'T3Monitor' $OutputDirectory -Portable
