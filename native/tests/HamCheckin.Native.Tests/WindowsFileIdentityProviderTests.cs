using Microsoft.Win32.SafeHandles;
using HamCheckin.Native.Core.Storage;
using Xunit;

namespace HamCheckin.Native.Tests;

public sealed class WindowsFileIdentityProviderTests
{
    [Fact]
    public void FileIdInfoMatchesIndependentHandlesAndDistinguishesFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ham-native-file-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var firstPath = Path.Combine(root, "first.db");
            var secondPath = Path.Combine(root, "second.db");
            File.WriteAllText(firstPath, "first");
            File.WriteAllText(secondPath, "second");
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            using var first = File.OpenHandle(
                firstPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var second = File.OpenHandle(
                firstPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var different = File.OpenHandle(
                secondPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            Assert.True(WindowsFileIdentityProvider.TryGetIdentity(first, out var firstIdentity, out var firstError), $"Win32 error {firstError}");
            Assert.True(WindowsFileIdentityProvider.TryGetIdentity(second, out var secondIdentity, out var secondError), $"Win32 error {secondError}");
            Assert.True(WindowsFileIdentityProvider.TryGetIdentity(different, out var differentIdentity, out var differentError), $"Win32 error {differentError}");
            Assert.Equal(firstIdentity, secondIdentity);
            Assert.NotEqual(firstIdentity, differentIdentity);
            Assert.Equal(16, Convert.FromHexString(firstIdentity.FileId128Hex).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void InvalidHandleAndUnsupportedPlatformFailClosed()
    {
        using var invalid = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);

        Assert.False(WindowsFileIdentityProvider.TryGetIdentity(invalid, out var identity, out var errorCode));
        Assert.Equal(default, identity);
        Assert.NotEqual(0, errorCode);
    }
}