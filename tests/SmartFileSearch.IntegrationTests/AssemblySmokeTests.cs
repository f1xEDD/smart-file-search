using AwesomeAssertions;
using Xunit;

namespace SmartFileSearch.IntegrationTests;

public sealed class AssemblySmokeTests
{
    [Fact]
    public void LoadAssembly_BootstrapMarker_UsesExpectedAssemblyName()
    {
        typeof(Application.AssemblyMarker).Assembly.GetName().Name.Should().Be("SmartFileSearch.Application");
    }
}
