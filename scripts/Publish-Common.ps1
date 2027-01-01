# Windows PowerShell 5.1 and PowerShell 7. All paths are literal.
$ErrorActionPreference = 'Stop'
$RepositoryRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

function Resolve-MonitorOutput([string]$OutputDirectory) {
    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { throw 'Missing output directory.' }
    $path = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
    $root = [IO.Path]::GetPathRoot($path)
    $path = $path.TrimEnd('\','/')
    if ($path.Length -le $root.Length -or $path -eq $HOME -or
        ($path + '\').StartsWith($RepositoryRoot + '\',[StringComparison]::OrdinalIgnoreCase) -or
        ($RepositoryRoot + '\').StartsWith($path + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a dedicated external folder.'
    }
    $cursor = [IO.DirectoryInfo]::new($path)
    while ($null -ne $cursor) {
        if ($cursor.Exists -and ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Use a physical directory without junctions.'
        }
        $cursor = $cursor.Parent
    }
    return $path
}

function Publish-MonitorBuild([string]$Name, [string]$Destination, [switch]$Portable) {
    $dir = Resolve-MonitorOutput $Destination
    $existing = Test-Path -LiteralPath $dir
    if ($existing -and ($Portable -or !(Test-Path -LiteralPath (Join-Path $dir "$Name.exe") -PathType Leaf))) {
        throw 'Use a new destination or an existing matching deployment.'
    }
    $id = [Guid]::NewGuid().ToString('N')
    $stage = "$dir.stage-$id"
    $build = Join-Path ([IO.Path]::GetTempPath()) "t3-build-$id"
    $project = Join-Path $RepositoryRoot "src\$Name\$Name.csproj"
    $nativeArgs = @('publish',$project,'--artifacts-path',$build,'-c','Release','-o',$stage,
        '--nologo','-p:DebugType=None','-p:DebugSymbols=false','-p:PublishTrimmed=false')
    $nativeArgs += @('-r','win-x64','--self-contained',($Portable.IsPresent.ToString().ToLowerInvariant()))
    $tool = Get-Command dotnet -CommandType Application -ErrorAction Stop
    & $tool.Path @nativeArgs
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) { throw "Publish failed ($exitCode)." }
    $required = @("$Name.exe","$Name.dll","$Name.runtimeconfig.json","$Name.deps.json",'T3Monitor.Core.dll')
    if ($Portable) { $required += @('PresentationFramework.dll','coreclr.dll','hostfxr.dll','e_sqlite3.dll') }
    foreach ($file in $required) {
        if (!(Test-Path -LiteralPath (Join-Path $stage $file) -PathType Leaf)) { throw "Missing $file." }
    }
    if ($Portable) {
        $proc = Start-Process -FilePath (Join-Path $stage "$Name.exe") -ArgumentList '--write-template' -WindowStyle Hidden -WorkingDirectory $stage -PassThru -Wait
        if ($proc.ExitCode -ne 0) { throw 'Template generation failed.' }
        $template = [IO.File]::ReadAllText((Join-Path $stage 't3-monitor.config.template.json')) | ConvertFrom-Json
        if ($template.ConfigVersion -ne 4 -or $template.SyncEnabled -ne $false -or
            $template.WorkCharterModeEnabled -ne $false -or $template.UiLanguage -ne 'auto' -or
            $template.HubUrl -ne '' -or $template.AllowInsecureHttp -ne $false) { throw 'Invalid defaults.' }
        [void][IO.Directory]::CreateDirectory((Join-Path $stage 'docs'))
        foreach ($doc in @('README.md','README.zh-CN.md','LICENSE','docs\SYNC-PROTOCOL.md','docs\SYNC-PROTOCOL.zh-CN.md')) {
            [IO.File]::Copy((Join-Path $RepositoryRoot $doc),(Join-Path $stage $doc))
        }
        foreach ($file in @('T3Monitor.dll','T3Monitor.Core.dll','T3Monitor.exe')) {
            $bytes = [IO.File]::ReadAllBytes((Join-Path $stage $file))
            foreach ($encoding in @([Text.Encoding]::UTF8,[Text.Encoding]::Unicode)) {
                $body = $encoding.GetString($bytes)
                foreach ($needle in @($RepositoryRoot,$build,$HOME,$stage)) {
                    if ($body.IndexOf($needle,[StringComparison]::OrdinalIgnoreCase) -ge 0) { throw 'Build path found.' }
                }
            }
        }
    }
    $files = @(Get-ChildItem -LiteralPath $stage -Recurse -Force -File)
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($stage.Length+1)
        if ($Portable -and $relative -in @('docs\SYNC-PROTOCOL.md','docs\SYNC-PROTOCOL.zh-CN.md')) { continue }
        if ($file.Name -notmatch '^(T3Monitor(\.Hub)?\.(deps|runtimeconfig)\.json|T3Monitor(\.Hub)?\.exe|createdump\.exe|.+\.(dll|dylib|so)|README(\.zh-CN)?\.md|LICENSE|t3-monitor\.config\.template\.json)$' -or
            ($Portable -and $file.Name -match 'T3Monitor\.(Hub|Tests|SyncTests)|AspNetCore|hub-cache|sync\.token')) {
            throw 'Unexpected file in publish output.'
        }
    }
    if (!$existing) {
        [IO.Directory]::Move($stage,$dir)
    } else {
        # Only files in the fresh binary build may change. Retain the previous binaries.
        $backup = "$dir.backup-$id"
        $changed = [Collections.Generic.List[string]]::new()
        try {
            foreach ($file in $files) {
                $rel = $file.FullName.Substring($stage.Length+1)
                $target = Resolve-MonitorOutput (Join-Path $dir $rel)
                $saved = Join-Path $backup $rel
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                if ([IO.File]::Exists($target)) {
                    if ((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked file.' }
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved))
                    [IO.File]::Replace($file.FullName,$target,$saved)
                } else { [IO.File]::Move($file.FullName,$target) }
                $changed.Add($rel)
            }
        } catch {
            $original = $_
            $errors = @()
            foreach ($rel in $changed) {
                $target = Join-Path $dir $rel
                $saved = Join-Path $backup $rel
                try {
                    if ([IO.File]::Exists($saved)) { [IO.File]::Copy($saved,$target,$true) }
                    else { [IO.File]::Move($target,(Join-Path $stage $rel)) }
                } catch { $errors += $_.Exception.Message }
            }
            if ($errors.Count) { throw "Update failed: $original. Restore from $backup. $errors" }
            throw $original
        }
        Write-Output "Previous binaries: $backup"
    }
    Write-Output "Published $Name ($($files.Count) files)"
}
