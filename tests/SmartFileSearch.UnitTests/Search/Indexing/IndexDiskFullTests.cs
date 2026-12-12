using System.Runtime.InteropServices;
using SmartFileSearch.Search.Indexing;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Indexing;

public sealed class IndexDiskFullTests
{
    [Fact]
    public void IsDiskFull_WindowsQuotaHResultInIoCause_ReturnsTrue()
    {
        var exception = new InvalidOperationException("Synthetic writer failure.",
            new IOException("Synthetic quota failure.", unchecked((int)0x80070718)));

        Assert.True(LuceneDocumentIndex.IsDiskFull(exception));
    }

    [Theory]
    [InlineData(122, "LINUX")]
    [InlineData(69, "OSX")]
    public void IsDiskFull_RawQuotaErrno_MatchesOriginatingPlatform(int errno, string platform)
    {
        var exception = new IOException("Synthetic quota failure.", errno);

        Assert.Equal(RuntimeInformation.IsOSPlatform(OSPlatform.Create(platform)), LuceneDocumentIndex.IsDiskFull(exception));
    }
}
