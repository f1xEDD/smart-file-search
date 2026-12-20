using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Thesaurus;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class DictionaryServiceTests
{
    [Fact]
    [Trait("AC", "AC-12")]
    public async Task GetDictionariesAsync_SymlinkedUserDictionary_WarnsWithoutLoadingTarget()
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new ApplicationTestLibrary();
        string target = await root.WriteTextAsync("outside-dictionary.json", """{"calibration":["measurement"]}""", token);
        string userDirectory = Directory.CreateDirectory(root.Paths.UserDictionariesDirectory).FullName;
        string link = Path.Combine(userDirectory, "linked.json");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException exception) when (OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip("Windows symbolic link creation requires Developer Mode or the create-link privilege.");
        }

        var report = await root.Services.GetRequiredService<IDictionaryService>().GetDictionariesAsync(token);

        Assert.True(Assert.Single(report.Dictionaries).IsBuiltIn);
        Assert.Equal(new DictionaryWarning("linked.json", null, ThesaurusDiagnosticCode.ParseError, null),
            Assert.Single(report.Warnings));
    }

    [Fact]
    public async Task GetDictionariesAsync_BuiltInAndUserFiles_ReturnsEntryCountsAndWarningsWithoutFilePaths()
    {
        var token = TestContext.Current.CancellationToken;
        string root = Path.Combine(AppContext.BaseDirectory, "dictionary-tests", Guid.NewGuid().ToString("N"));
        string userDirectory = Path.Combine(root, "dictionaries", "user");
        Directory.CreateDirectory(userDirectory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(userDirectory, "custom.json"),
                """{"calibration":["measurement"],"inspection":[]}""", token);
            await File.WriteAllTextAsync(Path.Combine(userDirectory, "broken.json"), "{", token);
            using var services = new ServiceCollection().AddSmartFileSearch(new(root)).BuildServiceProvider();

            var report = await services.GetRequiredService<IDictionaryService>().GetDictionariesAsync(token);

            Assert.Equal(userDirectory, report.UserDirectory);
            var builtIn = Assert.Single(report.Dictionaries, item => item.IsBuiltIn);
            Assert.Equal("demo-payments.json", builtIn.FileName);
            Assert.True(builtIn.EntryCount > 0);
            Assert.Equal(new DictionaryInfo("custom.json", IsBuiltIn: false, EntryCount: 1),
                Assert.Single(report.Dictionaries, item => !item.IsBuiltIn));
            Assert.Contains(new DictionaryWarning("broken.json", null, ThesaurusDiagnosticCode.ParseError, null),
                report.Warnings);
            var entryWarning = Assert.Single(report.Warnings, issue => issue.FileName == "custom.json");
            Assert.NotNull(entryWarning.EntryIndex);
            Assert.Equal(ThesaurusDiagnosticCode.EmptyTerm, entryWarning.Code);
            Assert.Equal("inspection", entryWarning.Term);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
