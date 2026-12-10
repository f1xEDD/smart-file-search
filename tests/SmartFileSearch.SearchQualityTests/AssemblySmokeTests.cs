using AwesomeAssertions;
using Xunit;

namespace SmartFileSearch.SearchQualityTests;

public sealed class AssemblySmokeTests
{
    [Fact]
    public void LoadAssembly_BootstrapMarker_UsesExpectedAssemblyName()
    {
        typeof(Search.AssemblyMarker).Assembly.GetName().Name.Should().Be("SmartFileSearch.Search");
    }
}
