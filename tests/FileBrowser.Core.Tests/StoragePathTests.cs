using FileBrowser.Core.Models;

namespace FileBrowser.Core.Tests;

public class StoragePathTests
{
    [Theory]
    [InlineData("a/b/c.txt", "c.txt")]
    [InlineData("a/b/", "b")]
    [InlineData("c.txt", "c.txt")]
    [InlineData("", "")]
    public void GetName(string key, string expected) => Assert.Equal(expected, StoragePath.GetName(key));

    [Theory]
    [InlineData("a/b/c.txt", "a/b/")]
    [InlineData("a/b/", "a/")]
    [InlineData("a/", "")]
    [InlineData("c.txt", "")]
    public void GetParent(string key, string expected) => Assert.Equal(expected, StoragePath.GetParent(key));

    [Theory]
    [InlineData("", "x.txt", "x.txt")]
    [InlineData("a", "x.txt", "a/x.txt")]
    [InlineData("a/", "/x.txt", "a/x.txt")]
    public void Combine(string folder, string name, string expected) => Assert.Equal(expected, StoragePath.Combine(folder, name));

    [Fact]
    public void GetSegments_monta_o_breadcrumb()
    {
        var segments = StoragePath.GetSegments("a/b/c/");

        Assert.Equal([("a", "a/"), ("b", "a/b/"), ("c", "a/b/c/")], segments);
    }

    [Fact]
    public void EnsureFolder_nao_altera_raiz_nem_pasta()
    {
        Assert.Equal(string.Empty, StoragePath.EnsureFolder(string.Empty));
        Assert.Equal("a/", StoragePath.EnsureFolder("a/"));
        Assert.Equal("a/", StoragePath.EnsureFolder("a"));
    }
}
