using System.Diagnostics;
using AwesomeAssertions;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Search.Analysis;
using SmartFileSearch.Search.Thesaurus;
using Xunit;

namespace SmartFileSearch.UnitTests.Search.Thesaurus;

public sealed class FileThesaurusProviderTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("AC", "AC-06")]
    public async Task GetSnapshotAsync_BundledDemo_LoadsAcceptanceRelationsAndNegationMarkers()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var provider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath, []);
        var timer = Stopwatch.StartNew();
        ThesaurusSnapshot snapshot = await provider.GetSnapshotAsync(token);
        TimeSpan cold = timer.Elapsed;
        using var warmProvider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath, []);
        timer.Restart();
        _ = await warmProvider.GetSnapshotAsync(token);
        TimeSpan warm = timer.Elapsed;
        timer.Restart();
        ThesaurusSnapshot cached = await provider.GetSnapshotAsync(token);
        TimeSpan cacheHit = timer.Elapsed;
        output.WriteLine($"Demo load: cold {cold.TotalMilliseconds:F3} ms, warm {warm.TotalMilliseconds:F3} ms, " +
            $"cache hit {cacheHit.TotalMilliseconds:F3} ms.");

        cached.Should().BeSameAs(snapshot);
        snapshot.Diagnostics.Should().BeEmpty();
        ThesaurusSource demo = snapshot.Sources.Should().ContainSingle().Subject;
        demo.Name.Should().Be("demo-payments");
        demo.Relations.Should().HaveCount(24);
        demo.NegationMarkers.Single(group => group.Language == "ru").Markers.Should().BeEquivalentTo(
            ["не", "нет", "без", "отсутствие", "отсутствует", "невыдача", "не был",
             "отсутствии", "отсутствия", "невыдачи"]);
        demo.NegationMarkers.Single(group => group.Language == "en").Markers.Should().BeEquivalentTo(
            ["not", "no", "without", "absence", "failed", "missing"]);

        var index = new ThesaurusIndex(snapshot);
        index.Lookup("оплата").Should().ContainSingle(match =>
            match.TargetTerm == "платёж" && match.Type == ThesaurusRelationType.Synonym);
        index.Lookup("оплата прошла").Where(match => match.Type == ThesaurusRelationType.Synonym)
            .Select(match => match.TargetTerm).Should()
            .BeEquivalentTo("успешная оплата", "платёж проведён", "успешное проведение платежа");
        index.Lookup("платежа").Should().ContainSingle(match => match.TargetTerm == "оплата");
        index.Lookup("payments").Should().ContainSingle(match =>
            match.TargetTerm == "платёж" && match.Type == ThesaurusRelationType.Translation && match.Weight == 0.75);
        index.Lookup("Платёж").Should().Equal(index.Lookup("платеж"));
        index.Lookup("товар").Should().ContainSingle(match => match.TargetTerm == "продукция");
        index.Lookup("продукция").Should().ContainSingle(match => match.TargetTerm == "товар");
        index.Lookup("выдан").Select(match => match.TargetTerm).Should().BeEquivalentTo("выдача", "выдать", "невыдача");
        index.Lookup("выдан").Should().ContainSingle(match =>
            match.TargetTerm == "невыдача" && match.Type == ThesaurusRelationType.Related);
        index.Lookup("выдача").Should().ContainSingle(match => match.TargetTerm == "выдан");
        index.Lookup("пройти").Select(match => match.TargetTerm).Should()
            .Equal("проведение", "провести", "успешный");
        foreach (string form in new[] { "прошла", "прошел", "прошло", "прошли", "пройдет" })
        {
            index.Lookup(form).Select(match => match.TargetTerm).Should()
                .Equal(["проведение", "провести", "успешный"], "the analyzer should match {0}", form);
        }

        foreach (string phrase in new[] { "не был выдан", "не выдан" })
        {
            index.Lookup(phrase).Should().BeEmpty();
        }

        foreach (var (query, target, fragment) in new[]
        {
            ("оплата", "платёж", "платежа"),
            ("прошла", "проведение", "проведении"),
            ("товар", "продукция", "продукции"),
            ("выдан", "выдача", "выдачи")
        })
        {
            string match = index.Lookup(query).Should().ContainSingle(result => result.TargetTerm == target)
                .Which.TargetTerm;
            var fragmentLemmas = TextAnalyzer.Analyze(fragment, SearchFields.Lemma).Select(token => token.Term);
            TextAnalyzer.Analyze(match, SearchFields.Lemma).Select(token => token.Term)
                .Intersect(fragmentLemmas).Should().NotBeEmpty();
        }

        index.Lookup("ВА").Select(match => match.TargetTerm).Should().Equal("вендинговый автомат", "торговый автомат");
        index.Lookup("торговых автоматов").Should().ContainSingle(match => match.TargetTerm == "vending machine");
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public async Task GetSnapshotAsync_InflectedForwardOverride_PreservesReverseDirectionAndExcludesDisabledEntries()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var files = new ThesaurusTestFiles();
        string first = await files.WriteAsync("first.json", """
            {
              "schemaVersion": 1,
              "relations": [{ "from": "оплата", "to": ["платеж"], "type": "synonym", "weight": 0.95 }],
              "negationMarkers": { "ru": ["НЕ", "невозможно"] }
            }
            """, token);
        string last = await files.WriteAsync("last.json", """
            {
              "schemaVersion": 1,
              "relations": [{ "from": "ОПЛАТА", "to": ["платежа"], "type": "synonym", "weight": 0.2, "direction": "forward" }],
              "negationMarkers": { "ru": ["не", "НИКОГДА"], "en": ["Never", "not"] }
            }
            """, token);
        string disabled = await files.WriteAsync("disabled.json", """
            {
              "schemaVersion": 1,
              "relations": [
                { "from": "оплата", "to": ["платеж"], "type": "synonym", "weight": 1 },
                { "from": "оплата", "to": ["перечисление"], "type": "related", "weight": 1 }
              ],
              "negationMarkers": { "en": ["neither"] }
            }
            """, token);
        using var provider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath,
            [(first, true), (last, true), (disabled, false)]);

        ThesaurusSnapshot snapshot = await provider.GetSnapshotAsync(token);

        snapshot.Diagnostics.Should().BeEmpty();
        snapshot.Sources.Select(source => (source.FilePath, source.IsEnabled)).Should()
            .Equal((ThesaurusTestFiles.DemoPath, true), (first, true), (last, true), (disabled, false));
        var index = new ThesaurusIndex(snapshot);
        index.Lookup("оплата").Should().ContainSingle(match => match.TargetTerm == "платежа")
            .Which.Should().Be(("платежа", ThesaurusRelationType.Synonym, 0.2, snapshot.Sources[2]));
        index.Lookup("оплата").Should().NotContain(match =>
            match.TargetTerm == "платёж" || match.TargetTerm == "перечисление");
        index.Lookup("платеж").Should().ContainSingle(match => match.TargetTerm == "оплата")
            .Which.Should().Be(("оплата", ThesaurusRelationType.Synonym, 0.95, snapshot.Sources[1]));
        snapshot.NegationMarkers.Language.Should().BeNull();
        snapshot.NegationMarkers.Markers.Should().OnlyHaveUniqueItems()
            .And.Contain(["не", "невозможно", "никогда", "never", "not"]).And.NotContain("neither");
        snapshot.Sources[2].NegationMarkers.Single(group => group.Language == "ru").Markers.Should()
            .Equal("не", "никогда");
        snapshot.Sources[2].NegationMarkers.Single(group => group.Language == "en").Markers.Should()
            .Equal("never", "not");
        snapshot.Sources[3].NegationMarkers.Single().Markers.Should().Equal("neither");
    }

    [Fact]
    [Trait("AC", "AC-06")]
    public async Task GetSnapshotAsync_DisabledDemo_RetainsSourceButContributesNoMatchesOrMarkers()
    {
        using var provider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath, [], demoEnabled: false);

        ThesaurusSnapshot snapshot = await provider.GetSnapshotAsync(TestContext.Current.CancellationToken);

        var demo = snapshot.Sources.Should().ContainSingle().Which;
        demo.IsEnabled.Should().BeFalse();
        demo.Relations.Should().NotBeEmpty();
        demo.NegationMarkers.Should().NotBeEmpty();
        snapshot.NegationMarkers.Markers.Should().BeEmpty();
        new ThesaurusIndex(snapshot).Lookup("оплата").Should().BeEmpty();
    }

    [Theory]
    [InlineData("bb", false)]
    [InlineData("cccc", true)]
    [Trait("AC", "AC-30")]
    public async Task GetSnapshotAsync_FileStampChanges_RefreshesSnapshot(string target, bool preserveMtime)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var files = new ThesaurusTestFiles();
        string path = await files.WriteAsync("demo.json", """{"term":["aa"]}""", token);
        DateTime initialMtime = File.GetLastWriteTimeUtc(path);
        using var provider = new FileThesaurusProvider(path, []);

        ThesaurusSnapshot before = await provider.GetSnapshotAsync(token);
        (await provider.GetSnapshotAsync(token)).Should().BeSameAs(before);
        await File.WriteAllTextAsync(path, $$"""{"term":["{{target}}"]}""", token);
        File.SetLastWriteTimeUtc(path, preserveMtime ? initialMtime : initialMtime.AddSeconds(10));
        ThesaurusSnapshot after = await provider.GetSnapshotAsync(token);

        after.Should().NotBeSameAs(before);
        (await provider.GetSnapshotAsync(token)).Should().BeSameAs(after);
        new ThesaurusIndex(before).Lookup("term").Select(match => match.TargetTerm).Should().Equal("aa");
        new ThesaurusIndex(after).Lookup("term").Select(match => match.TargetTerm).Should().Equal(target);
    }

    [Fact]
    [Trait("AC", "AC-30")]
    public async Task GetSnapshotAsync_MissingUserDictionary_ReportsPathAndLoadsWhenCreated()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var files = new ThesaurusTestFiles();
        string path = files.PathFor("missing.json");
        using var provider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath, [(path, true)]);

        ThesaurusSnapshot before = await provider.GetSnapshotAsync(token);
        before.Diagnostics.Should().Equal(
            new ThesaurusDiagnostic(path, null, ThesaurusDiagnosticCode.ParseError, null));
        before.Sources.Should().ContainSingle();

        await File.WriteAllTextAsync(path, """{"term":["alias"]}""", token);
        ThesaurusSnapshot after = await provider.GetSnapshotAsync(token);
        after.Diagnostics.Should().BeEmpty();
        after.Sources.Should().HaveCount(2);
        new ThesaurusIndex(after).Lookup("term").Should().ContainSingle(match => match.TargetTerm == "alias");
    }

    [Fact]
    [Trait("AC", "AC-30")]
    public async Task GetSnapshotAsync_ConcurrentRequests_ShareOneSnapshot()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var provider = new FileThesaurusProvider(ThesaurusTestFiles.DemoPath, []);

        Task<ThesaurusSnapshot>[] requests = [.. Enumerable.Range(0, 8)
            .Select(_ => provider.GetSnapshotAsync(token))];
        ThesaurusSnapshot[] snapshots = await Task.WhenAll(requests);

        snapshots[0].Diagnostics.Should().BeEmpty();
        snapshots.Should().OnlyContain(snapshot => ReferenceEquals(snapshot, snapshots[0]));
    }
}
