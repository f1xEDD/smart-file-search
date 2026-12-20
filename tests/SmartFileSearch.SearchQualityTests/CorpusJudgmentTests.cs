using System.Text.Json;
using SmartFileSearch.Application.Evaluation;
using Xunit;

namespace SmartFileSearch.SearchQualityTests;

public sealed class CorpusJudgmentTests
{
    private static readonly string FontPath = Path.Combine(AppContext.BaseDirectory, "fixtures", "fonts", "DejaVuSans.ttf");

    [Fact]
    [Trait("AC", "AC-17")]
    public async Task EvaluateAsync_AnswerableAndNoAnswer_SearchesTargetAndChecksAllDocumentsRespectively()
    {
        using var corpus = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await corpus.WriteQueriesAsync([
            new("target-only", "target", [new("target", "The gate opens inward.", 3)]),
            new("must-check-all", "target", [])
        ], token);

        var report = await CorpusEvaluation.EvaluateAsync(corpus.Manifest, FontPath, null, token);

        Assert.Collection(report.Queries, target =>
        {
            Assert.True(target.NoRelevantResults);
            Assert.Null(target.Measurement.FirstRelevantRank);
            Assert.Empty(target.RankedScores);
        }, noAnswer =>
        {
            Assert.False(noAnswer.NoRelevantResults);
            Assert.Equal("other", Assert.Single(noAnswer.UnexpectedDocuments));
        });
    }

    [Fact]
    [Trait("AC", "AC-17")]
    public async Task LoadAsync_JudgmentRefersToAnotherDocument_RejectsQuery()
    {
        using var corpus = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await corpus.WriteQueriesAsync([new("cross-doc", "target", [new("other", "quartz gauge", 3)])], token);

        var error = await Assert.ThrowsAsync<EvaluationDataException>(() => EvaluationFiles.LoadAsync(corpus.Manifest, token));

        Assert.Contains("cross-doc", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("upper hinge", "lower bolts", "contains multiple judgment anchors")]
    [InlineData("only written here", null, "was not found in any indexed fragment")]
    [Trait("AC", "AC-17")]
    public async Task EvaluateAsync_InvalidIndexedAnchors_ReportsQueryIdAndRedactsAnchor(string anchor, string? other, string diagnostic)
    {
        using var corpus = new Fixture();
        var token = TestContext.Current.CancellationToken;
        CorpusJudgment[] judgments = other is null ? [new("target", anchor, 3)] :
            [new("target", anchor, 3), new("target", other, 1)];
        await corpus.WriteQueriesAsync([new("invalid-anchor", "target", judgments)], token);

        var error = await Assert.ThrowsAsync<EvaluationDataException>(() =>
            CorpusEvaluation.EvaluateAsync(corpus.Manifest, FontPath, null, token));

        Assert.Contains("invalid-anchor", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(anchor, error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        if (other is not null)
        {
            Assert.DoesNotContain(other, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0, "Move the distractor")]
    [InlineData(2, "Merge these judgments at their highest grade.")]
    [Trait("AC", "AC-17")]
    public async Task EvaluateAsync_AnchorsInMergeableNeighbors_RejectsJointResultUnit(int secondGrade, string guidance)
    {
        using var corpus = new Fixture();
        var token = TestContext.Current.CancellationToken;
        await corpus.WriteQueriesAsync([new("neighbors", "target",
            [new("target", "reference gauge", 3), new("target", "display dial", secondGrade)])], token);
        var lines = Enumerable.Range(0, 43)
            .Select(i => $"Note {i}: the work area was clear, and the witness signed the record after the inspection.")
            .ToArray();
        lines[4] = "The reference gauge must be replaced before service.";
        lines[33] = "The display dial only records settings from the training exercise.";
        await File.WriteAllLinesAsync(Path.Combine(Path.GetDirectoryName(corpus.Manifest)!, "target.txt"),
            ["# Joint inspection", .. lines], token);

        var error = await Assert.ThrowsAsync<EvaluationDataException>(() =>
            CorpusEvaluation.EvaluateAsync(corpus.Manifest, FontPath, null, token));

        Assert.Contains("neighbors", error.Message, StringComparison.Ordinal);
        Assert.Contains("merged fragments", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("reference gauge", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("display dial", error.Message, StringComparison.Ordinal);
        Assert.Contains(guidance, error.Message, StringComparison.Ordinal);
    }

    private sealed record CorpusJudgment(string Doc, string Anchor, int Grade);
    private sealed record CorpusQuery(string Id, string Doc, CorpusJudgment[] Judgments,
        string Class = "exact", string Text = "quartz gauge", string Mode = "exact", string Sensitivity = "medium");

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sfs-quality-test-");
        public string Manifest => Path.Combine(_directory.FullName, "corpus.json");

        public async Task WriteQueriesAsync(CorpusQuery[] queries, CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(Manifest, """
                {"documents":[
                  {"id":"target","source":"target.txt","layout":"plain","language":"en"},
                  {"id":"other","source":"other.txt","layout":"plain","language":"en"}
                ]}
                """, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "target.txt"),
                "The gate opens inward. Check the upper hinge before tightening the lower bolts.", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "other.txt"),
                "The quartz gauge can be checked against the reference scale.", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "queries.json"),
                JsonSerializer.Serialize(queries, JsonSerializerOptions.Web), cancellationToken);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
