using System;
using System.IO;
using Weft.Core;
using Xunit;

namespace Weft.Core.Tests;

public sealed class UserFoldersTests
{
    [Fact]
    public void OnlyAFullPathIsAFolderToBuildOn()
    {
        Assert.False(UserFolders.IsUsable(""));
        Assert.False(UserFolders.IsUsable("."));
        Assert.False(UserFolders.IsUsable(Path.Combine("share", "data")));
        Assert.True(UserFolders.IsUsable(Path.GetFullPath("data")));
    }

    [Fact]
    public void TheLocalApplicationDataFolderIsAFullPath()
    {
        Assert.True(UserFolders.TryGetLocalApplicationData(out string folder));
        Assert.Equal(folder, UserFolders.LocalApplicationData);
        Assert.True(Path.IsPathFullyQualified(folder));
    }
}
