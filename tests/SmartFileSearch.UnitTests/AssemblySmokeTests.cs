using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using Xunit;

namespace SmartFileSearch.UnitTests;

public sealed class AssemblySmokeTests
{
    [Fact]
    public void LoadAssembly_CoreModel_UsesExpectedAssemblyName()
    {
        typeof(DocumentRecord).Assembly.GetName().Name.Should().Be("SmartFileSearch.Core");
    }
}
