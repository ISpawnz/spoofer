using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SpooferGui;

internal sealed class DiskSnapshot
{
    public int Index { get; init; }
    public bool Exists { get; set; }
    public int OpenError { get; set; }
    public string? Model { get; set; }
    public ulong SizeBytes { get; set; }
    public string? QuerySerial { get; set; }
    public string? QueryError { get; set; }
    public string? SmartSerial { get; set; }
    public string? SmartError { get; set; }
    public string? AtaSerial { get; set; }
    public string? AtaError { get; set; }
}

/// <summary>
/// Reads the disk serial through the same three paths that the driver
/// intercepts, using the same IOCTLs as Tools\DeviceIdProbe.ps1.
/// </summary>
internal static class DeviceProbe
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint SmartRcvDriveData = 0x0007C088;
    private const uint IoctlAtaPassThrough = 0x0004D02C;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;

    private const int AtaHeaderSize = 48;
    private const int IdentifySize = 512;
    private const int IdentifySerialOffset = 20;

    public static List<DiskSnapshot> ReadAll(int count)
    {
        var disks = new List<DiskSnapshot>(count);
        for (var index = 0; index < count; index++)
        {
            var snapshot = Read(index);
            if (!snapshot.Exists && (snapshot.OpenError == 2 || snapshot.OpenError == 3))
                continue;   // no such disk
            disks.Add(snapshot);
        }
        return disks;
    }

    public static DiskSnapshot Read(int index)
    {
        var snapshot = new DiskSnapshot { Index = index };

        using var handle = Native.CreateFileW(
            $@"\\.\PhysicalDrive{index}",
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            snapshot.OpenError = Marshal.GetLastWin32Error();
            snapshot.QueryError = Native.Describe(snapshot.OpenError);
            return snapshot;
        }

        snapshot.Exists = true;
        ReadDescriptor(handle, snapshot);
        ReadSize(handle, snapshot);
        ReadSmart(handle, index, snapshot);
        ReadAta(handle, index, snapshot);
        return snapshot;
    }

    private static void ReadDescriptor(SafeHandle handle, DiskSnapshot snapshot)
    {
        // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceProperty (0), QueryType = Standard (0)
        var query = new byte[12];
        var output = new byte[1024];

        if (!Native.DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length,
                output, output.Length, out var returned, IntPtr.Zero))
        {
            snapshot.QueryError = Native.DescribeLastError();
            return;
        }

        var length = returned > 0 ? returned : BitConverter.ToInt32(output, 4);
        if (length <= 0 || length > output.Length)
            length = output.Length;

        var descriptorSize = BitConverter.ToInt32(output, 4);
        if (descriptorSize < 36 || descriptorSize > length)
            descriptorSize = length;

        var vendor = ReadAt(output, BitConverter.ToInt32(output, 12), descriptorSize);
        var product = ReadAt(output, BitConverter.ToInt32(output, 16), descriptorSize);
        snapshot.Model = string.Join(' ', new[] { vendor, product }
            .Where(part => !string.IsNullOrWhiteSpace(part)));

        snapshot.QuerySerial = ReadAt(output, BitConverter.ToInt32(output, 24), descriptorSize);
    }

    private static void ReadSize(SafeHandle handle, DiskSnapshot snapshot)
    {
        var output = new byte[8];
        if (Native.DeviceIoControl(handle, IoctlDiskGetLengthInfo, Array.Empty<byte>(), 0,
                output, output.Length, out _, IntPtr.Zero))
        {
            snapshot.SizeBytes = BitConverter.ToUInt64(output, 0);
        }
    }

    private static void ReadSmart(SafeHandle handle, int index, DiskSnapshot snapshot)
    {
        // SENDCMDINPARAMS is packed; bBuffer starts at offset 32.
        var input = new byte[36];
        BitConverter.GetBytes(IdentifySize).CopyTo(input, 0);       // cBufferSize
        input[4] = 0x01;                                            // features
        input[5] = 0x01;                                            // sector count
        input[6] = 0x01;                                            // sector number
        input[7] = 0x4F;                                            // cylinder low
        input[8] = 0xC2;                                            // cylinder high
        input[9] = (byte)(0xA0 | ((index & 1) << 4));               // drive / head
        input[10] = 0xEC;                                           // command: IDENTIFY DEVICE
        input[12] = (byte)index;                                    // bDriveNumber

        var output = new byte[16 + IdentifySize + 16];
        if (!Native.DeviceIoControl(handle, SmartRcvDriveData, input, input.Length,
                output, output.Length, out var returned, IntPtr.Zero))
        {
            snapshot.SmartError = Native.DescribeLastError();
            return;
        }

        if (returned < 16)
        {
            snapshot.SmartError = "resposta curta";
            return;
        }

        if (output[4] != 0)
        {
            snapshot.SmartError = "erro do driver: " + output[4];
            return;
        }

        if (BitConverter.ToUInt32(output, 0) < IdentifySize)
        {
            snapshot.SmartError = "sem bloco IDENTIFY";
            return;
        }

        // SENDCMDOUTPARAMS: bBuffer starts at offset 16.
        snapshot.SmartSerial = ReadFixed(output, 16 + IdentifySerialOffset, 20);
    }

    private static void ReadAta(SafeHandle handle, int index, DiskSnapshot snapshot)
    {
        var buffer = new byte[AtaHeaderSize + IdentifySize];
        BitConverter.GetBytes((ushort)AtaHeaderSize).CopyTo(buffer, 0);   // Length
        BitConverter.GetBytes((ushort)0x02).CopyTo(buffer, 2);            // AtaFlags: DATA_IN
        BitConverter.GetBytes(IdentifySize).CopyTo(buffer, 8);            // DataTransferLength
        BitConverter.GetBytes(10).CopyTo(buffer, 12);                     // TimeOutValue
        BitConverter.GetBytes((ulong)AtaHeaderSize).CopyTo(buffer, 24);   // DataBufferOffset
        buffer[40 + 5] = (byte)(0xA0 | ((index & 1) << 4));               // CurrentTaskFile[5]: drive / head
        buffer[40 + 6] = 0xEC;                                            // CurrentTaskFile[6]: IDENTIFY DEVICE

        var output = new byte[buffer.Length];
        if (!Native.DeviceIoControl(handle, IoctlAtaPassThrough, buffer, buffer.Length,
                output, output.Length, out var returned, IntPtr.Zero))
        {
            snapshot.AtaError = Native.DescribeLastError();
            return;
        }

        if (returned < AtaHeaderSize)
        {
            snapshot.AtaError = "resposta curta";
            return;
        }

        var hasData = returned >= AtaHeaderSize + IdentifySize;
        if (!hasData)
        {
            for (var i = 0; i < IdentifySize; i++)
            {
                if (output[AtaHeaderSize + i] == 0)
                    continue;

                hasData = true;
                break;
            }
        }

        if (!hasData)
        {
            snapshot.AtaError = "sem bloco IDENTIFY";
            return;
        }

        snapshot.AtaSerial = ReadFixed(output, AtaHeaderSize + IdentifySerialOffset, 20);
    }

    private static string? ReadAt(byte[] buffer, int offset, int limit)
    {
        if (offset <= 0 || offset >= limit)
            return null;

        var end = offset;
        while (end < limit && buffer[end] != 0)
            end++;

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    private static string? ReadFixed(byte[] buffer, int offset, int count)
    {
        if (offset < 0 || offset + count > buffer.Length)
            return null;

        var end = offset;
        while (end < offset + count && buffer[end] != 0)
            end++;

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }
}

internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern SafeFileHandle CreateFileW(
        string name,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool DeviceIoControl(
        SafeHandle handle,
        uint code,
        byte[] inBuffer,
        int inSize,
        byte[] outBuffer,
        int outSize,
        out int returned,
        IntPtr overlapped);

    internal static string DescribeLastError()
    {
        return Describe(Marshal.GetLastWin32Error());
    }

    internal static string Describe(int code)
    {
        return $"{code}: {new Win32Exception(code).Message}";
    }
}
