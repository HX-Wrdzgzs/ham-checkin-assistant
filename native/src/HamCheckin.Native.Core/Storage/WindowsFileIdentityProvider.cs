using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HamCheckin.Native.Core.Storage;

internal readonly record struct LegacyFileIdentity(ulong VolumeSerialNumber, string FileId128Hex);

internal static class WindowsFileIdentityProvider
{
    private const int FileIdInfoClass = 18;
    private const int FileIdInfoSize = 24;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidHandle = 6;

    internal static bool TryGetIdentity(
        SafeFileHandle handle,
        out LegacyFileIdentity identity,
        out int errorCode)
    {
        identity = default;
        if (!OperatingSystem.IsWindows())
        {
            errorCode = ErrorNotSupported;
            return false;
        }
        if (handle.IsClosed || handle.IsInvalid)
        {
            errorCode = ErrorInvalidHandle;
            return false;
        }

        if (Marshal.SizeOf<FileIdInfo>() != FileIdInfoSize
            || !GetFileInformationByHandleEx(
                handle, FileIdInfoClass, out var fileIdInfo, FileIdInfoSize))
        {
            errorCode = Marshal.GetLastWin32Error();
            return false;
        }

        Span<byte> fileId = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(fileId, fileIdInfo.FileId.LowPart);
        BinaryPrimitives.WriteUInt64LittleEndian(fileId[sizeof(ulong)..], fileIdInfo.FileId.HighPart);
        identity = new(fileIdInfo.VolumeSerialNumber, Convert.ToHexString(fileId));
        errorCode = 0;
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        out FileIdInfo fileInformation,
        int bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        internal ulong VolumeSerialNumber;
        internal FileId128 FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId128
    {
        internal ulong LowPart;
        internal ulong HighPart;
    }
}