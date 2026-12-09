using System;
using System.IO;
using Xunit;

namespace OpenVulScan.Tests;

public class RepoPathsTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void FindRootReturnsDirectoryContainingGitDirectory()
    {
        var root = NewTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            var nested = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;

            Assert.Equal(root, RepoPaths.FindRoot(nested), RepoPaths.PathComparer);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindRootAcceptsGitFile()
    {
        var root = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere");
            var nested = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;

            Assert.Equal(root, RepoPaths.FindRoot(nested), RepoPaths.PathComparer);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FindRootReturnsNullOutsideRepo()
    {
        var dir = NewTempDir();
        try
        {
            // Only assert when no ancestor of the temp directory is itself inside a repository.
            var ancestorHasGit = false;
            for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
            {
                if (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git")))
                {
                    ancestorHasGit = true;
                }
            }

            if (!ancestorHasGit)
            {
                Assert.Null(RepoPaths.FindRoot(dir));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ToRepoRelativeUsesForwardSlashes()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("src/a.cs", RepoPaths.ToRepoRelative("E:/r", @"E:\r\src\a.cs"));
        }
        else
        {
            Assert.Equal("src/a.cs", RepoPaths.ToRepoRelative("/r", "/r/src/a.cs"));
        }
    }

    [Fact]
    public void ToRepoRelativeReturnsNullOutsideRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(RepoPaths.ToRepoRelative("E:/r", @"E:\other\a.cs"));
            Assert.Null(RepoPaths.ToRepoRelative("E:/r", @"E:\rx\a.cs"));
        }
        else
        {
            Assert.Null(RepoPaths.ToRepoRelative("/r", "/other/a.cs"));
            Assert.Null(RepoPaths.ToRepoRelative("/r", "/rx/a.cs"));
        }
    }

    [Fact]
    public void ToFullPathRoundTrips()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "r"));
        var full = RepoPaths.ToFullPath(root, "src/a.cs");

        Assert.Equal(Path.GetFullPath(Path.Combine(root, "src", "a.cs")), full);
        Assert.Equal("src/a.cs", RepoPaths.ToRepoRelative(root, full));
    }
}
