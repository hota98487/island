param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][int]$ParentProcessId,
    [string]$ExpectedSha256 = ''
)

$ErrorActionPreference = 'Stop'
$exeFull = [IO.Path]::GetFullPath($Executable)
$install = [IO.Path]::GetDirectoryName($exeFull)
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$transaction = 'island-update-' + [Guid]::NewGuid().ToString('N')
$work = Join-Path $tempRoot $transaction
$stage = Join-Path $work 'new'
$backup = Join-Path $work 'previous'
$log = Join-Path ([IO.Path]::GetDirectoryName($Package)) 'last-update.log'
$changed = [Collections.Generic.List[string]]::new()
$cleanup = $false
$child = $null
$signal = $null

try {
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $Package).Hash
        if (-not $actualHash.Equals($ExpectedSha256.Trim(), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Update package SHA-256 verification failed.'
        }
    }

    $parent = Get-Process -Id $ParentProcessId -ErrorAction SilentlyContinue
    if ($parent) {
        $sameProcess = $true
        try {
            if ($parent.Path -and -not $parent.Path.Equals($exeFull, [StringComparison]::OrdinalIgnoreCase)) {
                $sameProcess = $false
            }
        } catch { }
        if ($sameProcess) {
            if (-not $parent.WaitForExit(30000)) {
                throw 'Timed out waiting for Island to exit.'
            }
        }
    }

    [IO.Directory]::CreateDirectory($stage) | Out-Null
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $stageFull = [IO.Path]::GetFullPath($stage)
    if (-not $stageFull.EndsWith([IO.Path]::DirectorySeparatorChar)) {
        $stageFull += [IO.Path]::DirectorySeparatorChar
    }

    $maxBytes = [long]500 * 1024 * 1024
    $totalBytes = [long]0
    $buffer = New-Object byte[] 81920
    $zip = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        foreach ($entry in $zip.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) { continue }

            # Reject Unix symlinks (0xA000) and Windows reparse points (0x0400).
            $unixMode = ($entry.ExternalAttributes -shr 16) -band 0xF000
            if ($unixMode -eq 0xA000) { throw "Symlink entry rejected: $($entry.FullName)" }
            if (($entry.ExternalAttributes -band 0x0400) -ne 0) { throw "Reparse point entry rejected: $($entry.FullName)" }

            $destPath = [IO.Path]::GetFullPath((Join-Path $stage $entry.FullName))
            if (-not $destPath.StartsWith($stageFull, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Unsafe archive path rejected: $($entry.FullName)"
            }

            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destPath)) | Out-Null
            $inStream = $entry.Open()
            try {
                $outStream = [IO.File]::Create($destPath)
                try {
                    while (($read = $inStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        $totalBytes += $read
                        if ($totalBytes -gt $maxBytes) {
                            throw 'Update archive exceeds 500 MB extracted size limit.'
                        }
                        $outStream.Write($buffer, 0, $read)
                    }
                } finally {
                    $outStream.Dispose()
                }
            } finally {
                $inStream.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
    }

    foreach ($required in 'Island.exe','Island.dll','Island.Platform.dll','Island.Core.dll','Island.runtimeconfig.json') {
        if (-not [IO.File]::Exists((Join-Path $stage $required))) { throw "Missing $required" }
    }

    # Backup originals in temp work directory, then copy new files into $install (works across volumes and in Program Files).
    foreach ($file in [IO.Directory]::GetFiles($stage, '*', [IO.SearchOption]::AllDirectories)) {
        $relative = $file.Substring($stage.Length + 1)
        $target = Join-Path $install $relative
        $previous = Join-Path $backup $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        # Регистрируем изменение ДО перезаписи: прерывание между копированием и учётом не потеряет файл при откате.
        $changed.Add($relative)
        if ([IO.File]::Exists($target)) {
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($previous)) | Out-Null
            [IO.File]::Copy($target, $previous, $true)
        }
        [IO.File]::Copy($file, $target, $true)
    }

    $signalName = 'Local\Island.Update.' + [Guid]::NewGuid().ToString('N')
    $signal = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, $signalName)
    $start = [Diagnostics.ProcessStartInfo]::new($exeFull)
    $start.WorkingDirectory = $install
    $start.UseShellExecute = $false
    $start.EnvironmentVariables['ISLAND_UPDATE_EVENT'] = $signalName
    $child = [Diagnostics.Process]::Start($start)
    $ready = $false
    for ($i = 0; $i -lt 120 -and -not $child.HasExited; $i++) {
        if ($signal.WaitOne(500)) { $ready = $true; break }
    }
    if (-not $ready) { throw 'Updated application did not finish startup.' }
    $cleanup = $true
} catch {
    $reason = $_.Exception.Message
    if ($child -and -not $child.HasExited) {
        try {
            $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
            & $taskkill /PID $child.Id /T /F 2>$null | Out-Null
        } catch {
            try { $child.Kill() } catch { }
        }
        try { $child.WaitForExit(10000) | Out-Null } catch { }
        Start-Sleep -Milliseconds 300
    }
    try {
        for ($i = $changed.Count - 1; $i -ge 0; $i--) {
            $relative = $changed[$i]
            $target = Join-Path $install $relative
            $previous = Join-Path $backup $relative
            if ([IO.File]::Exists($previous)) {
                [IO.File]::Copy($previous, $target, $true)
            } elseif ([IO.File]::Exists($target)) {
                [IO.File]::Delete($target)
            }
        }
        [IO.File]::WriteAllText($log, "Rolled back: $reason")
        Start-Process -FilePath $exeFull -WorkingDirectory $install
        $cleanup = $true
    } catch {
        [IO.File]::WriteAllText($log, "Update failed: $reason. Recovery files: $backup. $($_.Exception.Message)")
    }
} finally {
    if ($signal) { $signal.Dispose() }
    if ($cleanup -and [IO.Directory]::Exists($work)) {
        $absolute = [IO.Path]::GetFullPath($work)
        if ([IO.Path]::GetDirectoryName($absolute).TrimEnd('\') -eq $tempRoot.TrimEnd('\') -and [IO.Path]::GetFileName($absolute) -eq $transaction) {
            Remove-Item -LiteralPath $absolute -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    # The embedded helper is copied to a new, uniquely named file for each install.
    if ([IO.Path]::GetFileName($PSCommandPath) -match '^apply-[0-9a-f]{32}\.ps1$') {
        Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
    }
}
