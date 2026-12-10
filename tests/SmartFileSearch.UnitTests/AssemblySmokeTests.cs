using AwesomeAssertions;
using Xunit;

namespace SmartFileSearch.UnitTests;

public sealed class AssemblySmokeTests
{
    [Fact]
    public void LoadAssembly_BootstrapMarker_UsesExpectedAssemblyName()
    {
        typeof(Core.AssemblyMarker).Assembly.GetName().Name.Should().Be("SmartFileSearch.Core");
    }
}
