using OpenParrot.Shared.Filesystem;
using System.Runtime.InteropServices;
using Xunit;

namespace OpenParrot.Tests;

public sealed class RootedFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openparrot-rooted-fs-{Guid.NewGuid():N}");
    private readonly string _outside = Path.Combine(Path.GetTempPath(), $"openparrot-rooted-fs-outside-{Guid.NewGuid():N}");

    public RootedFileSystemTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    [Fact]
    public void ReadWriteEnumerateMoveAndDelete_StayRelativeToRoot()
    {
        if (OperatingSystem.IsWindows()) return;
        using var session = new RootedFileSystem().OpenRoot(_root);

        session.CreateDirectory("notes/nested");
        session.WriteAllText("notes/nested/a.md", "alpha", overwrite: false);
        session.AppendAllText("notes/nested/a.md", " beta");
        session.Move("notes/nested/a.md", "notes/b.md");

        Assert.Equal("alpha beta", session.ReadAllText("notes/b.md"));
        Assert.Contains(session.Enumerate("notes", recursive: true), entry => entry.RelativePath == "notes/b.md");
        session.Delete("notes", recursive: true);
        Assert.False(session.TryGetEntry("notes", out _));
    }

    [Fact]
    public void IntermediateAndFinalSymlinks_CannotReadOrWriteOutside()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_outside, "sentinel.md"), "outside");
        Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), _outside);
        File.CreateSymbolicLink(Path.Combine(_root, "leaf.md"), Path.Combine(_outside, "sentinel.md"));
        using var session = new RootedFileSystem().OpenRoot(_root);

        Assert.Throws<RootedFileSystemException>(() => session.ReadAllText("linked/sentinel.md"));
        Assert.Throws<RootedFileSystemException>(() => session.ReadAllText("leaf.md"));
        Assert.Throws<RootedFileSystemException>(() => session.WriteAllText("linked/sentinel.md", "changed", overwrite: true));
        session.WriteAllText("leaf.md", "inside", overwrite: true);

        Assert.Equal("outside", File.ReadAllText(Path.Combine(_outside, "sentinel.md")));
        Assert.Equal("inside", File.ReadAllText(Path.Combine(_root, "leaf.md")));
    }

    [Fact]
    public void HardLinkedFile_IsRejectedAndAtomicOverwriteDoesNotChangeExternalAlias()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Path.Combine(_outside, "sentinel.md");
        var inside = Path.Combine(_root, "linked.md");
        File.WriteAllText(outside, "outside");
        Assert.Equal(0, link(outside, inside));
        using var session = new RootedFileSystem().OpenRoot(_root);

        Assert.Throws<RootedFileSystemException>(() => session.ReadAllText("linked.md"));
        session.WriteAllText("linked.md", "inside", overwrite: true);

        Assert.Equal("outside", File.ReadAllText(outside));
        Assert.Equal("inside", File.ReadAllText(inside));
    }

    [Fact]
    public void RecursiveDelete_UnlinksSymlinkWithoutFollowingIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var sentinel = Path.Combine(_outside, "sentinel.md");
        File.WriteAllText(sentinel, "outside");
        Directory.CreateDirectory(Path.Combine(_root, "tree"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "tree", "linked"), _outside);
        using var session = new RootedFileSystem().OpenRoot(_root);

        session.Delete("tree", recursive: true);

        Assert.Equal("outside", File.ReadAllText(sentinel));
        Assert.False(Directory.Exists(Path.Combine(_root, "tree")));
    }

    [Fact]
    public void AtomicWrite_UsesAnchoredParentWhenPathIsReplacedDuringWrite()
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root, "parent");
        var anchored = Path.Combine(_root, "anchored-parent");
        Directory.CreateDirectory(parent);
        File.WriteAllText(Path.Combine(_outside, "file.md"), "outside");
        using var session = new RootedFileSystem().OpenRoot(_root);

        session.WriteFile("parent/file.md", overwrite: true, stream =>
        {
            Directory.Move(parent, anchored);
            Directory.CreateSymbolicLink(parent, _outside);
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write("inside");
            writer.Flush();
        });

        Assert.Equal("outside", File.ReadAllText(Path.Combine(_outside, "file.md")));
        Assert.Equal("inside", File.ReadAllText(Path.Combine(anchored, "file.md")));
    }

    [Fact]
    public void OpenRead_RemainsAnchoredWhenParentIsReplacedAfterOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root, "parent");
        var anchored = Path.Combine(_root, "anchored-parent");
        Directory.CreateDirectory(parent);
        File.WriteAllText(Path.Combine(parent, "file.md"), "inside");
        File.WriteAllText(Path.Combine(_outside, "file.md"), "outside");
        using var session = new RootedFileSystem().OpenRoot(_root);
        using var stream = session.OpenRead("parent/file.md");

        Directory.Move(parent, anchored);
        Directory.CreateSymbolicLink(parent, _outside);
        using var reader = new StreamReader(stream);

        Assert.Equal("inside", reader.ReadToEnd());
        Assert.Equal("outside", File.ReadAllText(Path.Combine(_outside, "file.md")));
    }

    [Fact]
    public void Move_IsNoReplaceByDefault()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_root, "source.md"), "source");
        File.WriteAllText(Path.Combine(_root, "destination.md"), "destination");
        using var session = new RootedFileSystem().OpenRoot(_root);

        var error = Assert.Throws<RootedFileSystemException>(() => session.Move("source.md", "destination.md"));

        Assert.Equal(RootedFileSystemFailure.Conflict, error.Failure);
        Assert.Equal("source", File.ReadAllText(Path.Combine(_root, "source.md")));
        Assert.Equal("destination", File.ReadAllText(Path.Combine(_root, "destination.md")));
    }

    [Fact]
    public void Move_WithinSameDirectory_RenamesEntry()
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = Path.Combine(_root, "parent");
        Directory.CreateDirectory(parent);
        File.WriteAllText(Path.Combine(parent, "source.md"), "source");
        using var session = new RootedFileSystem().OpenRoot(_root);

        session.Move("parent/source.md", "parent/destination.md");

        Assert.False(File.Exists(Path.Combine(parent, "source.md")));
        Assert.Equal("source", File.ReadAllText(Path.Combine(parent, "destination.md")));
    }

    [Fact]
    public void AtomicOverwrite_PreservesOrdinaryUnixPermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "mode.md");
        File.WriteAllText(path, "old");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        using var session = new RootedFileSystem().OpenRoot(_root);

        for (var index = 0; index < 5; index++)
        {
            session.WriteAllText("mode.md", $"new-{index}", overwrite: true);
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            File.GetUnixFileMode(path) & (UnixFileMode)Convert.ToInt32("777", 8));
    }

    [Fact]
    public void WindowsBackend_FailsClosedWithoutLexicalFallback()
    {
        if (!OperatingSystem.IsWindows()) return;

        var error = Assert.Throws<RootedFileSystemException>(() => new RootedFileSystem().OpenRoot(_root));

        Assert.Equal(RootedFileSystemFailure.UnsupportedPlatform, error.Failure);
    }

    [Fact]
    public void RootSymlink_IsRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        var rootLink = Path.Combine(Path.GetTempPath(), $"openparrot-rooted-fs-link-{Guid.NewGuid():N}");
        Directory.CreateSymbolicLink(rootLink, _root);
        try
        {
            Assert.Throws<RootedFileSystemException>(() => new RootedFileSystem().OpenRoot(rootLink));
        }
        finally
        {
            Directory.Delete(rootLink);
        }
    }

    [Fact]
    public void SpecialFile_IsRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        var fifo = Path.Combine(_root, "named-pipe");
        Assert.Equal(0, mkfifo(fifo, Convert.ToUInt32("600", 8)));
        using var session = new RootedFileSystem().OpenRoot(_root);

        Assert.Throws<RootedFileSystemException>(() => session.GetEntry("named-pipe"));
        Assert.Throws<RootedFileSystemException>(() => session.OpenRead("named-pipe"));
    }

    [Fact]
    public void LinuxFixture_NestedMountIsRejected()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixtureRoot = Environment.GetEnvironmentVariable("OPENPARROT_ROOTED_FS_MOUNT_FIXTURE");
        if (string.IsNullOrWhiteSpace(fixtureRoot)) return;
        using var session = new RootedFileSystem().OpenRoot(fixtureRoot);

        var error = Assert.Throws<RootedFileSystemException>(() => session.GetEntry("nested"));

        Assert.Equal(RootedFileSystemFailure.PolicyDenied, error.Failure);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../outside")]
    [InlineData("/absolute")]
    [InlineData("a//b")]
    public void InvalidRelativePaths_AreRejected(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        using var session = new RootedFileSystem().OpenRoot(_root);
        Assert.Throws<RootedFileSystemException>(() => session.GetEntry(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_outside)) Directory.Delete(_outside, recursive: true);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string existingPath, string newPath);

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(string path, uint mode);

}
