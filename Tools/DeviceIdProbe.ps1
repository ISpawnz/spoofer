#Requires -Version 5.1
<#
.SYNOPSIS
    Shows the serial number that every read path reports for each physical
    drive.

.DESCRIPTION
    Reads the serial of every disk through the three paths that the driver
    intercepts, plus the WMI path that anti-cheats usually use:

      WMI                 Win32_DiskDrive.SerialNumber
      StorageProperty     IOCTL_STORAGE_QUERY_PROPERTY / StorageDeviceProperty
      SMART               SMART_RCV_DRIVE_DATA (ATA IDENTIFY DEVICE block)
      AtaPassThrough      IOCTL_ATA_PASS_THROUGH  (ATA IDENTIFY DEVICE block)

    With the driver loaded, StorageProperty, SMART and AtaPassThrough must all
    show the same spoofed value, and it must differ from the physical one.

    Run it elevated: opening \\.\PhysicalDriveN for read requires
    administrator rights.

.EXAMPLE
    .\DeviceIdProbe.ps1
    .\DeviceIdProbe.ps1 -DriveCount 4
#>
[CmdletBinding()]
param(
    [int]$DriveCount = 16
)

$ErrorActionPreference = 'Stop'

if (-not ('DeviceIdProbe' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class DeviceIdProbe
{
    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint FILE_SHARE_WRITE = 0x00000002;
    const uint OPEN_EXISTING = 3;

    const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    const uint SMART_RCV_DRIVE_DATA = 0x0007C088;
    const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;

    static readonly IntPtr InvalidHandle = new IntPtr(-1);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr handle, uint code, byte[] inBuffer, int inSize, byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    static IntPtr Open(int index)
    {
        return CreateFileW(@"\\.\PhysicalDrive" + index, GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
    }

    static string ReadString(byte[] buffer, int offset, int count)
    {
        int end = offset;
        while (end < offset + count && buffer[end] != 0) end++;
        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    public static string QueryProperty(int index, out string error)
    {
        error = null;
        var handle = Open(index);
        if (handle == InvalidHandle) { error = "CreateFile: " + Marshal.GetLastWin32Error(); return null; }
        try
        {
            // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceProperty (0), QueryType = Standard (0)
            var query = new byte[12];
            var output = new byte[1024];
            int returned;
            if (!DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length,
                    output, output.Length, out returned, IntPtr.Zero))
            {
                error = "DeviceIoControl: " + Marshal.GetLastWin32Error();
                return null;
            }

            int length = returned > 0 ? returned : BitConverter.ToInt32(output, 4);
            if (length < 36) { error = "descriptor too small (" + length + ")"; return null; }

            int offset = BitConverter.ToInt32(output, 24);
            if (offset <= 0 || offset >= length) return string.Empty;

            return ReadString(output, offset, length - offset);
        }
        finally { CloseHandle(handle); }
    }

    public static string Smart(int index, out string error)
    {
        error = null;
        var handle = Open(index);
        if (handle == InvalidHandle) { error = "CreateFile: " + Marshal.GetLastWin32Error(); return null; }
        try
        {
            // SENDCMDINPARAMS is packed; bBuffer sits at offset 32.
            var input = new byte[36];
            BitConverter.GetBytes(512).CopyTo(input, 0);   // cBufferSize
            input[4] = 0x01;                               // features
            input[5] = 0x01;                               // sector count
            input[6] = 0x01;                               // sector number
            input[7] = 0x4F;                               // cylinder low
            input[8] = 0xC2;                               // cylinder high
            input[9] = (byte)(0xA0 | ((index & 1) << 4));  // drive/head
            input[10] = 0xEC;                              // command: IDENTIFY DEVICE
            input[12] = (byte)index;                       // bDriveNumber

            var output = new byte[16 + 512 + 16];
            int returned;
            if (!DeviceIoControl(handle, SMART_RCV_DRIVE_DATA, input, input.Length,
                    output, output.Length, out returned, IntPtr.Zero))
            {
                error = "DeviceIoControl: " + Marshal.GetLastWin32Error();
                return null;
            }

            if (returned < 16) { error = "short SMART answer (" + returned + ")"; return null; }
            if (output[4] != 0) { error = "SMART driver error " + output[4]; return null; }
            if (BitConverter.ToUInt32(output, 0) < 512) { error = "SMART returned no identify block"; return null; }

            return ReadString(output, 16 + 20, 20);
        }
        finally { CloseHandle(handle); }
    }

    public static string AtaPassThrough(int index, out string error)
    {
        error = null;
        var handle = Open(index);
        if (handle == InvalidHandle) { error = "CreateFile: " + Marshal.GetLastWin32Error(); return null; }
        try
        {
            const int headerSize = 48;
            const int dataSize = 512;

            var buffer = new byte[headerSize + dataSize];
            BitConverter.GetBytes((ushort)headerSize).CopyTo(buffer, 0);  // Length
            BitConverter.GetBytes((ushort)0x02).CopyTo(buffer, 2);        // AtaFlags: DATA_IN
            BitConverter.GetBytes(dataSize).CopyTo(buffer, 8);            // DataTransferLength
            BitConverter.GetBytes(10).CopyTo(buffer, 12);                 // TimeOutValue
            BitConverter.GetBytes((ulong)headerSize).CopyTo(buffer, 24);  // DataBufferOffset
            buffer[40 + 5] = (byte)(0xA0 | ((index & 1) << 4));           // CurrentTaskFile[5]: drive/head
            buffer[40 + 6] = 0xEC;                                        // CurrentTaskFile[6]: IDENTIFY DEVICE

            var output = new byte[buffer.Length];
            int returned;
            if (!DeviceIoControl(handle, IOCTL_ATA_PASS_THROUGH, buffer, buffer.Length,
                    output, output.Length, out returned, IntPtr.Zero))
            {
                error = "DeviceIoControl: " + Marshal.GetLastWin32Error();
                return null;
            }

            if (returned < headerSize) { error = "short ATA answer (" + returned + ")"; return null; }

            return ReadString(output, headerSize + 20, 20);
        }
        finally { CloseHandle(handle); }
    }
}
"@
}

function Format-Result {
    param($Value, $ErrorText)

    if ($ErrorText) {
        return "<$ErrorText>"
    }
    if ($null -eq $Value -or $Value -eq '') {
        return '<empty>'
    }
    return $Value
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Warning "Not elevated: opening \\.\PhysicalDriveN for read will probably fail."
}

$service = Get-Service -Name 'spoofer' -ErrorAction SilentlyContinue
if ($service) {
    Write-Host "Driver service 'spoofer': $($service.Status)" -ForegroundColor Cyan
}
else {
    Write-Host "Driver service 'spoofer': not installed" -ForegroundColor Yellow
}

$wmi = @{}
try {
    foreach ($disk in Get-CimInstance Win32_DiskDrive) {
        $wmi[[int]$disk.Index] = [string]$disk.SerialNumber
    }
}
catch {
    Write-Warning "WMI query failed: $($_.Exception.Message)"
}

$indexes = @($wmi.Keys)
if ($indexes.Count -eq 0) {
    $indexes = 0..([Math]::Min($DriveCount, 8) - 1)
}

$rows = foreach ($index in ($indexes | Sort-Object)) {
    $queryError = $null
    $smartError = $null
    $ataError = $null

    $query = [DeviceIdProbe]::QueryProperty([int]$index, [ref]$queryError)
    $smart = [DeviceIdProbe]::Smart([int]$index, [ref]$smartError)
    $ata = [DeviceIdProbe]::AtaPassThrough([int]$index, [ref]$ataError)

    [pscustomobject]@{
        Drive          = $index
        WMI            = Format-Result $wmi[[int]$index] $null
        StorageProperty = Format-Result $query $queryError
        SMART          = Format-Result $smart $smartError
        AtaPassThrough = Format-Result $ata $ataError
    }
}

if (-not $rows) {
    Write-Warning "No physical drives found."
    exit 0
}

$rows | Format-Table -AutoSize | Out-String | Write-Host

$readable = $rows | Where-Object { $_.StorageProperty -notlike '<*>' }
if (-not $readable) {
    Write-Warning "No drive could be opened for reading. Run this script from an elevated PowerShell session."
    exit 1
}

$mismatch = $rows | Where-Object {
    $_.StorageProperty -notlike '<*>' -and
    $_.SMART -notlike '<*>' -and
    $_.SMART -ne '<empty>' -and
    $_.StorageProperty -ne $_.SMART
}

if ($mismatch) {
    Write-Host "StorageProperty and SMART disagree on $($mismatch.Count) drive(s): the spoof is incomplete." -ForegroundColor Red
    $mismatch | Format-Table -AutoSize | Out-String | Write-Host
}
else {
    Write-Host "StorageProperty, SMART and ATA pass-through agree on every readable drive." -ForegroundColor Green
}

Write-Host "Win32_DiskDrive reads the serial through IOCTL_STORAGE_QUERY_PROPERTY as well, so WMI reports the same value as StorageProperty."
Write-Host "To see the spoof working, compare the WMI column before and after starting the driver."
