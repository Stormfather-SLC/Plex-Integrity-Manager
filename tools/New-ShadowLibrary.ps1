<#
.SYNOPSIS
    Makes a "shadow" copy of a movie folder for testing PIM: the same folder
    and file names, with fake files that report the real sizes but take up
    almost no disk space.

.DESCRIPTION
    PIM never reads the video inside a file. It looks only at folder names,
    file names and file sizes. This script copies those three things from a
    real folder (Source) into a test folder (Destination), so PIM can scan,
    dry-run and move the shadow copy with no risk to real media.

    Each fake file is an NTFS "sparse" file: Windows reports its real size
    (for example 4.2 GB), but it holds no data and uses almost no space.
    A 14 TB library makes a shadow copy of a few megabytes.

    The script only READS the Source folder. It never changes, moves or
    deletes anything there.

    Keep these rules while you use a shadow copy:
      - Keep PIM's destination folder on the SAME drive as the shadow copy.
        A move to another drive copies the file, and the copy is full size.
      - Never copy the shadow folder (Explorer, robocopy, backup software).
        Copies are full size. To start again, run this script with -Replace.
      - Do not put the shadow copy in Dropbox, OneDrive or Google Drive.
        The script refuses those folders.
      - A fake file has no picture or sound. Do not let Plex scan the
        shadow folder.

.PARAMETER Source
    The real folder to mirror, for example G:\[PLEX]\Movies. Read only.

.PARAMETER Destination
    The test folder to create, for example C:\PIM-Shadow\Movies. It must
    not exist yet or must be empty, unless you use -Replace.

.PARAMETER Replace
    Delete and rebuild Destination, but only if this script made it
    (it contains the file PIM-SHADOW-LIBRARY.txt).

.EXAMPLE
    .\tools\New-ShadowLibrary.ps1 -Source "G:\[PLEX]\Movies" -Destination "C:\PIM-Shadow\Movies"

.EXAMPLE
    .\tools\New-ShadowLibrary.ps1 -Source "G:\Intake" -Destination "C:\PIM-Shadow\Intake" -Replace
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Source,

    [Parameter(Mandatory = $true)]
    [string] $Destination,

    [switch] $Replace
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$MarkerName = 'PIM-SHADOW-LIBRARY.txt'
$SkippedFolderNames = @('$RECYCLE.BIN', 'System Volume Information')

if (-not ('PimShadow.SparseFile' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PimShadow
{
    public static class SparseFile
    {
        private const uint FsctlSetSparse = 0x000900C4;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device, uint controlCode,
            IntPtr inBuffer, uint inBufferSize,
            IntPtr outBuffer, uint outBufferSize,
            out uint bytesReturned, IntPtr overlapped);

        // Creates a new file, marks it sparse, then sets its length.
        // The length is set only after the file is sparse, so a failure
        // can never allocate real disk space.
        public static void Create(string path, long length)
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                uint returned;
                if (!DeviceIoControl(stream.SafeFileHandle, FsctlSetSparse,
                        IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                stream.SetLength(length);
            }
        }
    }
}
'@
}

function Get-FullFolderPath([string] $path) {
    $full = [System.IO.Path]::GetFullPath($path)
    $root = [System.IO.Path]::GetPathRoot($full)
    if ($full.Length -gt $root.Length) {
        $full = $full.TrimEnd('\', '/')
    }
    return $full
}

function Test-SameOrInside([string] $path, [string] $folder) {
    if ($path.Equals($folder, [StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    $prefix = $folder.TrimEnd('\') + '\'
    return $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Format-Size([long] $bytes) {
    if ($bytes -ge 1TB) { return '{0:N2} TB' -f ($bytes / 1TB) }
    if ($bytes -ge 1GB) { return '{0:N1} GB' -f ($bytes / 1GB) }
    if ($bytes -ge 1MB) { return '{0:N1} MB' -f ($bytes / 1MB) }
    return '{0:N0} bytes' -f $bytes
}

# --- Check the folders before touching anything -------------------------

$sourcePath = Get-FullFolderPath $Source
$destinationPath = Get-FullFolderPath $Destination

if (-not [System.IO.Directory]::Exists($sourcePath)) {
    throw "Source folder not found: $sourcePath"
}

if ((Test-SameOrInside $destinationPath $sourcePath) -or (Test-SameOrInside $sourcePath $destinationPath)) {
    throw "Source and Destination must be separate folders, neither one inside the other."
}

$destinationRoot = [System.IO.Path]::GetPathRoot($destinationPath)
if ($destinationPath.Length -le $destinationRoot.Length) {
    throw "Destination cannot be a whole drive. Use a folder such as ${destinationRoot}PIM-Shadow\Movies."
}

if ($destinationPath -match '\\(Dropbox|OneDrive[^\\]*|Google Drive|My Drive|iCloudDrive)(\\|$)') {
    throw "Destination is inside a cloud-synced folder ($($Matches[1])). Sync would try to upload the full-size files. Use a folder such as C:\PIM-Shadow instead."
}

$drive = New-Object System.IO.DriveInfo($destinationRoot)
if ($drive.DriveFormat -notin @('NTFS', 'ReFS')) {
    throw "Destination drive $destinationRoot is $($drive.DriveFormat). Sparse files need an NTFS or ReFS drive."
}

if ([System.IO.Directory]::Exists($destinationPath) -and
    [System.IO.Directory]::EnumerateFileSystemEntries($destinationPath).GetEnumerator().MoveNext()) {
    $markerPath = Join-Path $destinationPath $MarkerName
    if (-not $Replace) {
        throw "Destination is not empty: $destinationPath. Choose an empty folder, or add -Replace to rebuild a shadow copy this script made."
    }
    if (-not [System.IO.File]::Exists($markerPath)) {
        throw "Refusing to replace $destinationPath because it has no $MarkerName, so this script did not make it."
    }
    Write-Host "Removing the old shadow copy at $destinationPath ..."
    [System.IO.Directory]::Delete($destinationPath, $true)
}

# --- Build the shadow copy ----------------------------------------------

[void][System.IO.Directory]::CreateDirectory($destinationPath)
$markerText = @"
This folder is a PIM shadow library made by tools\New-ShadowLibrary.ps1.
Its files are fake: they report real sizes but hold no video.

Mirrored from: $sourcePath
Made on:       $(Get-Date -Format 'yyyy-MM-dd HH:mm')

Do not copy this folder; copies are full size. Rebuild it with -Replace.
Keep PIM's destination on this same drive.
"@
[System.IO.File]::WriteAllText((Join-Path $destinationPath $MarkerName), $markerText)

$folderCount = 0
$fileCount = 0
$totalBytes = [long]0
$skipped = New-Object System.Collections.Generic.List[string]

$pending = New-Object System.Collections.Generic.Stack[System.IO.DirectoryInfo]
$pending.Push((New-Object System.IO.DirectoryInfo($sourcePath)))

while ($pending.Count -gt 0) {
    $folder = $pending.Pop()
    $relativeFolder = $folder.FullName.Substring($sourcePath.Length).TrimStart('\')
    $targetFolder = if ($relativeFolder) { Join-Path $destinationPath $relativeFolder } else { $destinationPath }

    try {
        $entries = @($folder.EnumerateFileSystemInfos())
    }
    catch {
        $skipped.Add("$($folder.FullName) (could not read: $($_.Exception.Message))")
        continue
    }

    foreach ($entry in $entries) {
        $isFolder = ($entry.Attributes -band [System.IO.FileAttributes]::Directory) -ne 0
        $isLink = ($entry.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
        $targetPath = Join-Path $targetFolder $entry.Name

        if ($isFolder) {
            if ($isLink) {
                $skipped.Add("$($entry.FullName) (link or junction)")
                continue
            }
            if ($SkippedFolderNames -contains $entry.Name) {
                continue
            }
            [void][System.IO.Directory]::CreateDirectory($targetPath)
            $folderCount++
            $pending.Push([System.IO.DirectoryInfo]$entry)
            continue
        }

        if ($isLink) {
            $skipped.Add("$($entry.FullName) (link)")
            continue
        }

        try {
            $file = [System.IO.FileInfo]$entry
            [PimShadow.SparseFile]::Create($targetPath, $file.Length)
            [System.IO.File]::SetLastWriteTimeUtc($targetPath, $file.LastWriteTimeUtc)
            $fileCount++
            $totalBytes += $file.Length
            if ($fileCount % 500 -eq 0) {
                Write-Host "  $fileCount files so far ..."
            }
        }
        catch {
            $skipped.Add("$($entry.FullName) ($($_.Exception.Message))")
        }
    }
}

# --- Report ---------------------------------------------------------------

Write-Host ''
Write-Host "Shadow library ready: $destinationPath"
Write-Host "  Folders: $folderCount"
Write-Host "  Files:   $fileCount, reporting $(Format-Size $totalBytes) in total but using almost no disk space"
if ($skipped.Count -gt 0) {
    Write-Host "  Skipped: $($skipped.Count)" -ForegroundColor Yellow
    foreach ($item in $skipped | Select-Object -First 20) {
        Write-Host "    $item" -ForegroundColor Yellow
    }
    if ($skipped.Count -gt 20) {
        Write-Host "    ... and $($skipped.Count - 20) more" -ForegroundColor Yellow
    }
}
Write-Host ''
Write-Host "Keep PIM's destination folder on drive $destinationRoot so moves stay tiny." -ForegroundColor Cyan
Write-Host "Never copy this folder; rebuild it with -Replace instead." -ForegroundColor Cyan
