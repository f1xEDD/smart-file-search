using SmartFileSearch.Application;
using Xunit;

namespace SmartFileSearch.UnitTests;

public sealed class ModelLocationTests
{
    [Fact]
    [Trait("AC", "AC-A3")]
    [Trait("AC", "AC-S3")]
    public void ResolveModel_UserAndApplicationDirectories_PrefersUserFilePerModel()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string user = Directory.CreateDirectory(Path.Combine(root.FullName, "SmartFileSearch", "models")).FullName;
            string bundled = root.CreateSubdirectory("models").FullName;
            File.WriteAllText(Path.Combine(bundled, "test.gguf"), "bundled");
            Assert.Equal(Path.Combine(bundled, "test.gguf"), Resolve());
            File.WriteAllText(Path.Combine(user, "test.gguf.partial"), "partial");
            Assert.Equal(Path.Combine(bundled, "test.gguf"), Resolve());
            File.WriteAllText(Path.Combine(user, "test.gguf"), "verified");
            Assert.Equal(Path.Combine(user, "test.gguf"), Resolve());
            string Resolve() => SmartFileSearchServices.ResolveModel("test.gguf", root.FullName, root.FullName);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
