using System.Diagnostics;
using OpenMoca.Reader.Diagnostics;
using OpenMoca.Reader.Sources;
using Xunit;

namespace OpenMoca.Reader.Tests;

/// <summary>
/// Contract §3: a directory source reads regular files only. A named pipe is never opened (opening one waits for a
/// writer): it is listed as an entry that is not a file (P001), and the read finishes.
/// </summary>
public sealed class DirectorySourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("moca-reader-dir-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void WritePackage()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "content"));
        File.WriteAllText(Path.Combine(_dir, "moca.json"), """{ "id": "https://example.com/tests/dir", "version": "1.0.0", "title": "Dir" }""");
        File.WriteAllText(Path.Combine(_dir, "content", "a.md"), "---\ntype: Note\ntitle: A\n---\n\nA.\n");
    }

    private static void MakeFifo(string path)
    {
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [path]) { UseShellExecute = false })!;
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
    }

    [Fact]
    public void IsSpecial_ForARegularFileOrDirectory_IsFalse()
    {
        WritePackage();

        Assert.False(UnixFileType.IsSpecial(Path.Combine(_dir, "moca.json")));
        Assert.False(UnixFileType.IsSpecial(Path.Combine(_dir, "content")));
    }

    [Fact]
    public async Task ReadPackage_WhenAContentEntryIsANamedPipe_ReportsP001AndFinishes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "named pipes in a directory are a Unix case");
        WritePackage();
        var pipe = Path.Combine(_dir, "content", "pipe.md");
        MakeFifo(pipe);

        Assert.True(UnixFileType.IsSpecial(pipe));
        var result = await MocaReader.ReadPackageAsync(_dir, cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Contains(result.Diagnostics, d => d.Code == DiagnosticCodes.P001UnsupportedEntry);
    }

    private const string Secret = "a file outside the package\n";

    /// <summary>Whether this account can create a symbolic link (Windows needs a privilege or developer mode).</summary>
    private bool CanSymlink()
    {
        var probe = Path.Combine(_dir, "probe-link");
        try
        {
            File.CreateSymbolicLink(probe, Path.Combine(_dir, "moca.json"));
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A file swapped for a symbolic link after its last check and before it is opened must not be followed (the same
    /// race as CodeQL's file-system-race). Refusing the read is correct; returning the link target's bytes is not.
    /// </summary>
    [Fact]
    public void Read_WhenTheFileIsSwappedForALinkAfterItsLastCheck_DoesNotFollowIt()
    {
        WritePackage();
        Assert.SkipUnless(CanSymlink(), "this account cannot create symbolic links");
        var outside = Directory.CreateTempSubdirectory("moca-reader-outside-").FullName;
        try
        {
            var secret = Path.Combine(outside, "secret.txt");
            File.WriteAllText(secret, Secret);
            var source = new DirectorySource(_dir);
            Assert.Contains(source.List(), e => e.Path == "content/a.md" && e.Kind == PackageEntryKind.File);
            var swapped = false;
            source.BeforeOpen = full =>
            {
                swapped = true;
                File.Delete(full);
                File.CreateSymbolicLink(full, secret);
            };

            byte[]? bytes = null;
            try
            {
                bytes = source.Read("content/a.md");
            }
            catch (IOException)
            {
                // Refused: correct.
            }

            Assert.True(swapped, "the test did not reach the window it is about");
            if (bytes is not null)
            {
                Assert.NotEqual(Secret, System.Text.Encoding.UTF8.GetString(bytes));
            }
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>
    /// Identities are by device and inode, not "is it a link": a path replaced by another regular file after the open
    /// is not the open file.
    /// </summary>
    [Fact]
    public void IsListedFile_ComparesTheOpenFileWithThePath()
    {
        WritePackage();
        Assert.True(FileIdentity.Available);
        var path = Path.Combine(_dir, "content", "a.md");
        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Assert.True(FileIdentity.IsListedFile(path, handle, null));
            Assert.True(FileIdentity.IsListedFile(path, handle, FileIdentity.OfPath(path)));
            Assert.False(FileIdentity.IsListedFile(Path.Combine(_dir, "moca.json"), handle, null));
            Assert.False(FileIdentity.IsListedFile(path, handle, FileIdentity.OfPath(Path.Combine(_dir, "moca.json"))));
            Assert.Null(FileIdentity.OfPath(Path.Combine(_dir, "content")));
            if (!OperatingSystem.IsWindows())
            {
                // Windows does not let a file with an open handle be replaced.
                File.Move(path, Path.Combine(_dir, "moved.md"));
                File.WriteAllText(path, "---\ntype: Note\n---\n");
                Assert.False(FileIdentity.IsListedFile(path, handle, null));
            }
        }
    }

    /// <summary>
    /// A folder on the file's path swapped for a link to a folder outside the package after listing: the link is at a
    /// folder, not at the file, so only the listed identity tells the outside file apart.
    /// </summary>
    [Fact]
    public void Read_WhenAFolderIsSwappedForALinkAfterListing_DoesNotFollowIt()
    {
        WritePackage();
        Assert.SkipUnless(CanSymlink(), "this account cannot create symbolic links");
        var outside = Directory.CreateTempSubdirectory("moca-reader-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "a.md"), Secret);
            var source = new DirectorySource(_dir);
            Assert.Contains(source.List(), e => e.Path == "content/a.md" && e.Kind == PackageEntryKind.File);
            Directory.Delete(Path.Combine(_dir, "content"), recursive: true);
            Directory.CreateSymbolicLink(Path.Combine(_dir, "content"), outside);

            byte[]? bytes = null;
            try
            {
                bytes = source.Read("content/a.md");
            }
            catch (IOException)
            {
                // Refused: correct.
            }

            if (bytes is not null)
            {
                Assert.NotEqual(Secret, System.Text.Encoding.UTF8.GetString(bytes));
            }
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Read_ARegularFile_IsStillRead()
    {
        WritePackage();
        var source = new DirectorySource(_dir);
        source.List();

        Assert.Equal("---\ntype: Note\ntitle: A\n---\n\nA.\n", System.Text.Encoding.UTF8.GetString(source.Read("content/a.md")));
    }

    [Fact]
    public async Task ReadPackage_WhenAnEntryIsEmpty_ReadsItWithoutOpeningIt()
    {
        WritePackage();
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "");

        var result = await MocaReader.ReadPackageAsync(_dir, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Valid, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Empty(result.FileBytes["notes.txt"]);
    }
}
