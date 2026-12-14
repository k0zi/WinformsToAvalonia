using WinFormsToAvalonia.Core.Parsing;
using Xunit;

namespace WinFormsToAvalonia.Core.Tests.Parsing;

public class SourceCacheTests
{
    [Fact]
    public void AFile_IsReadAndParsedOnce_PerCache()
    {
        var path = Path.Combine(Path.GetTempPath(), "w2a-source-cache-" + Guid.NewGuid() + ".cs");
        try
        {
            File.WriteAllText(path, "class A { }");
            var cache = new SourceCache();
            var tree = cache.Tree(path);

            // A later edit on disk is not seen by the same run - every stage reads one version.
            File.WriteAllText(path, "class B { }");

            Assert.Same(tree, cache.Tree(path));
            Assert.Equal("class A { }", cache.Text(path));
            Assert.Equal(path, tree.FilePath);

            // ...and a new run does see it: the cache is per run, never static.
            Assert.Equal("class B { }", new SourceCache().Text(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AMissingFile_Throws_AndIsNotCached()
    {
        var path = Path.Combine(Path.GetTempPath(), "w2a-source-cache-" + Guid.NewGuid() + ".cs");
        var cache = new SourceCache();
        Assert.ThrowsAny<IOException>(() => cache.Text(path));

        try
        {
            File.WriteAllText(path, "class C { }");
            Assert.Equal("class C { }", cache.Text(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
