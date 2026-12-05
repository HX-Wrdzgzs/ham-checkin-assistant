using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HamCheckin.Native.Core.Storage;

internal static class WindowsAnchoredFileSystem
{
    private const uint FileReadData = 0x0001;
    private const uint FileWriteData = 0x0002;
    private const uint FileDirectoryFile = 0x0001;
    private const uint FileTraverse = 0x0020;
    private const uint FileNonDirectoryFile = 0x0040;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileAttributeNormal = 0x0080;
    private const uint DeleteAccess = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint ShareAll = 0x00000007;
    private const uint ShareNone = 0x00000000;
    private const uint FileOpen = 1;
    private const uint FileCreate = 2;
    private const uint ObjCaseInsensitive = 0x40;
    private const uint ErrorInsufficientBuffer = 122;
    private const int FileDispositionInfoClass = 4;
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);

    private const uint DirectoryAccess = FileTraverse | FileReadAttributes | Synchronize;
    private const uint BackupFileAccess =
        FileReadData | FileWriteData | FileReadAttributes | DeleteAccess | Synchronize;

    internal static SafeFileHandle OpenDirectoryAnchored(string directoryPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("锚定文件操作仅实现了 Windows 句柄语义。");
        }

        var fullPath = Path.GetFullPath(directoryPath);
        var volumeRoot = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (volumeRoot.Length != 3
            || volumeRoot[1] != ':'
            || (volumeRoot[2] != '\\' && volumeRoot[2] != '/'))
        {
            throw new NotSupportedException("锚定文件操作仅支持本地盘符卷路径。");
        }

        var current = OpenVolumeRoot(volumeRoot);
        try
        {
            var remainder = fullPath[volumeRoot.Length..];
            foreach (var component in remainder.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (component is "." or "..")
                {
                    throw new NotSupportedException("锚定文件操作不支持相对路径组件。");
                }

                var next = OpenOrCreateDirectory(current, component);
                current.Dispose();
                current = next;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle CreateFileAnchored(SafeFileHandle directory, string fileName)
    {
        if (string.IsNullOrEmpty(fileName)
            || fileName is "." or ".."
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Contains(Path.DirectorySeparatorChar)
            || fileName.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new InvalidOperationException("迁移备份目标必须是隔离备份目录下的单个文件名。");
        }

        var status = TryOpenAt(
            directory, fileName, BackupFileAccess, ShareNone, FileCreate,
            FileNonDirectoryFile | FileOpenReparsePoint, FileAttributeNormal, out var handle);
        if (status < 0)
        {
            throw CreateIoException($"无法创建迁移备份文件 {fileName}。", status);
        }

        return handle!;
    }

    internal static string GetFinalPathUnderRoot(
        SafeFileHandle handle, string requiredRoot, string message)
    {
        var finalPath = GetFinalPathName(handle, message);
        if (!IsPathUnderRoot(requiredRoot, finalPath))
        {
            throw new IOException($"{message}；最终路径不在隔离根目录内。" );
        }

        return Path.GetFullPath(finalPath);
    }

    internal static void DeleteByHandle(SafeFileHandle handle, string message)
    {
        EnsureAbi();
        if (handle.IsClosed || handle.IsInvalid)
        {
            throw new IOException($"{message}；文件句柄已关闭。" );
        }

        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        var addedRef = false;
        handle.DangerousAddRef(ref addedRef);
        try
        {
            if (!SetFileInformationByHandle(
                    handle, FileDispositionInfoClass, ref disposition,
                    (uint)Marshal.SizeOf<FileDispositionInfo>()))
            {
                throw new IOException(
                    $"{message}；SetFileInformationByHandle(FileDispositionInfo) 错误 {Marshal.GetLastWin32Error()}。" );
            }
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    internal static bool IsPathUnderRoot(string root, string path)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var normalizedPath = Path.GetFullPath(path);
        if (string.Equals(normalizedRoot, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 卷根 "C:\" 已完成尾部修剪，不能再次拼接分隔符；8.3 短名 TEMP 不会被展开，
        // 此时 fail-closed 是本设计有意的安全默认，不引入额外路径规范化依赖。
        var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static SafeFileHandle OpenVolumeRoot(string volumeRoot)
    {
        var status = TryOpenAt(
            null, @"\??\" + volumeRoot, DirectoryAccess, ShareAll, FileOpen,
            FileDirectoryFile, 0, out var handle);
        if (status < 0)
        {
            throw CreateIoException("无法打开本地卷根目录。", status);
        }

        return handle!;
    }

    private static SafeFileHandle OpenOrCreateDirectory(SafeFileHandle parent, string component)
    {
        var status = TryOpenAt(
            parent, component, DirectoryAccess, ShareAll, FileOpen,
            FileOpenReparsePoint, 0, out var noFollow);
        if (status == StatusObjectNameNotFound || status == StatusObjectPathNotFound)
        {
            var createStatus = TryOpenAt(
                parent, component, DirectoryAccess, ShareAll, FileCreate,
                FileDirectoryFile, 0, out var created);
            if (createStatus < 0)
            {
                throw CreateIoException($"无法创建迁移备份目录组件 {component}。", createStatus);
            }

            return created!;
        }

        if (status < 0)
        {
            throw CreateIoException($"无法打开迁移备份目录组件 {component}。", status);
        }

        try
        {
            var followStatus = TryOpenAt(
                parent, component, DirectoryAccess, ShareAll, FileOpen,
                FileDirectoryFile, 0, out var followed);
            if (followStatus < 0)
            {
                throw CreateIoException($"迁移备份目录组件 {component} 无法按目录解析。", followStatus);
            }

            using (followed)
            {
                var noFollowIdentityRead = WindowsFileIdentityProvider.TryGetIdentity(
                    noFollow!, out var noFollowIdentity, out var noFollowError);
                var followedIdentityRead = WindowsFileIdentityProvider.TryGetIdentity(
                    followed!, out var followedIdentity, out var followedError);
                if (!noFollowIdentityRead || !followedIdentityRead)
                {
                    throw new IOException(
                        $"迁移备份目录组件 {component} 身份读取失败（{noFollowError}/{followedError}）。" );
                }

                if (noFollowIdentity != followedIdentity)
                {
                    throw new IOException($"迁移备份目录组件 {component} 是 reparse point 或身份不一致。");
                }
            }

            return noFollow!;
        }
        catch
        {
            noFollow?.Dispose();
            throw;
        }
    }

    private static string GetFinalPathName(SafeFileHandle handle, string message)
    {
        var addedRef = false;
        handle.DangerousAddRef(ref addedRef);
        try
        {
            var capacity = 512;
            while (true)
            {
                var buffer = new char[capacity];
                var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
                if (length == 0)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorInsufficientBuffer)
                    {
                        capacity *= 2;
                        continue;
                    }

                    throw new IOException(
                        $"{message}；GetFinalPathNameByHandleW 错误 {error}。" );
                }

                if (length < buffer.Length)
                {
                    var path = new string(buffer, 0, (int)length);
                    if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException("锚定文件操作仅支持本地卷路径。");
                    }

                    return path.StartsWith(@"\\?\", StringComparison.Ordinal)
                        ? path[4..]
                        : path;
                }

                capacity = checked((int)length + 1);
            }
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static int TryOpenAt(
        SafeFileHandle? parent,
        string name,
        uint desiredAccess,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        uint fileAttributes,
        out SafeFileHandle? handle)
    {
        handle = null;
        if (name.Length == 0 || name.Contains('\0'))
        {
            throw new InvalidOperationException("锚定文件操作要求非空且不含 NUL 的名称。");
        }

        EnsureAbi();
        var nameCharacters = new char[name.Length + 1];
        name.CopyTo(nameCharacters);
        var namePin = GCHandle.Alloc(nameCharacters, GCHandleType.Pinned);
        var unicodeStringPin = default(GCHandle);
        var parentAddedRef = false;
        try
        {
            var unicodeString = new UnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)(nameCharacters.Length * sizeof(char))),
                Buffer = namePin.AddrOfPinnedObject()
            };
            unicodeStringPin = GCHandle.Alloc(unicodeString, GCHandleType.Pinned);
            if (parent is not null)
            {
                parent.DangerousAddRef(ref parentAddedRef);
            }

            var objectAttributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent?.DangerousGetHandle() ?? IntPtr.Zero,
                ObjectName = unicodeStringPin.AddrOfPinnedObject(),
                Attributes = ObjCaseInsensitive,
                SecurityDescriptor = IntPtr.Zero,
                SecurityQualityOfService = IntPtr.Zero
            };
            var status = NtCreateFile(
                out var rawHandle, desiredAccess, ref objectAttributes, out _,
                IntPtr.Zero, fileAttributes, shareAccess, createDisposition, createOptions,
                IntPtr.Zero, 0);
            if (status >= 0)
            {
                handle = new SafeFileHandle(rawHandle, ownsHandle: true);
            }

            return status;
        }
        finally
        {
            if (parentAddedRef)
            {
                parent!.DangerousRelease();
            }

            if (unicodeStringPin.IsAllocated)
            {
                unicodeStringPin.Free();
            }

            namePin.Free();
        }
    }

    private static IOException CreateIoException(string message, int status)
    {
        var win32Error = unchecked((int)(uint)RtlNtStatusToDosError(status));
        return new IOException(
            $"{message}；NTSTATUS 0x{status:X8}，Win32 错误 {win32Error}。" ,
            unchecked((int)(0x80070000u | (uint)win32Error)));
    }

    private static void EnsureAbi()
    {
        var pointerSize = IntPtr.Size;
        if (Marshal.SizeOf<ObjectAttributes>() != (pointerSize == 8 ? 48 : 24)
            || Marshal.SizeOf<UnicodeString>() != (pointerSize == 8 ? 16 : 8)
            || Marshal.SizeOf<IoStatusBlock>() != (pointerSize == 8 ? 16 : 8)
            || Marshal.SizeOf<FileDispositionInfo>() != 1)
        {
            throw new NotSupportedException("Windows 句柄 ABI 布局与本机不匹配。");
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out IntPtr fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        IntPtr allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        [Out] char[] filePath,
        uint filePathLength,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        ref FileDispositionInfo fileInformation,
        uint bufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Length;
        internal IntPtr RootDirectory;
        internal IntPtr ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor;
        internal IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal IntPtr StatusOrPointer;
        internal UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        internal byte DeleteFile;
    }
}
