using FastVRecorder.Core.Files;
using Xunit;

namespace FastVRecorder.Integration.Tests;

public sealed class OwnedFileTests : TempDirectoryTest
{
    private string PathFor(string name) => Path.Combine(Root, name);

    [Fact]
    public void AbandoningDispositionPreservesThePath()
    {
        var path = PathFor("owned.wav");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        var owned = OwnedFile.TryOpen(path);
        Assert.True(owned is not null, "OwnedFile.TryOpen failed: " + OwnedFile.LastAttemptError);
        var replacement = PathFor("replacement.wav");
        File.WriteAllBytes(replacement, new byte[] { 9, 8, 7, 6 });

        owned!.Dispose();
        ReplacePath(path, replacement);
        File.Delete(replacement);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void IncompatibleHandleRefusesDisposalAndPreservesTheFile()
    {
        var path = PathFor("locked.wav");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        using var incompatible = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

        Assert.Null(OwnedFile.TryOpen(path));
        incompatible.Dispose();
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void AdditionalHardLinkIsPreservedByDefault()
    {
        var path = PathFor("linked.wav");
        var link = PathFor("linked-copy.wav");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        Assert.True(CreateHardLink(link, path, IntPtr.Zero));

        Assert.True(OwnedFile.TryOpen(path) is null, "A multiply-linked file was accepted: " + OwnedFile.LastAttemptError);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(link));
    }

    [Fact]
    public void ReparsePointIsRefusedAndTargetSurvives()
    {
        var path = PathFor("junction");
        var target = PathFor("target");
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, "user.wav"), new byte[] { 1, 2, 3, 4 });
        using var junction = new Junction(path, target);

        Assert.Null(OwnedFile.TryOpen(path));
        Assert.True(File.Exists(Path.Combine(target, "user.wav")));
    }


    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string linkPath, string sourcePath, IntPtr securityAttributes);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool ReplaceFile(string replacedPath, string replacementPath, string? backupPath, uint replaceFlags, IntPtr exclude, IntPtr reserved);

    private static void ReplacePath(string path, string replacement)
    {
        Assert.True(ReplaceFile(path, replacement, null, 0, IntPtr.Zero, IntPtr.Zero),
            "ReplaceFile failed: " + new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error()).Message);
    }

    private sealed class Junction : IDisposable
    {
        private readonly string _path;

        public Junction(string path, string target)
        {
            _path = path;
            Directory.CreateSymbolicLink(path, target);
        }

        public void Dispose()
        {
            if (Directory.Exists(_path)) Directory.Delete(_path);
        }
    }
}
