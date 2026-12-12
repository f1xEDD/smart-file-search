using SmartFileSearch.Application.Indexing;
using Xunit;

namespace SmartFileSearch.UnitTests.Application.Indexing;

public sealed class DriveIndexVolumeSpaceTests
{
    [Theory]
    [InlineData(@"\\server\share\indexes")]
    [InlineData("invalid\0path")]
    public void GetAvailableBytes_UnavailableVolume_ReturnsUnknown(string path)
    {
        Assert.Null(new DriveIndexVolumeSpace().GetAvailableBytes(path));
    }
}
