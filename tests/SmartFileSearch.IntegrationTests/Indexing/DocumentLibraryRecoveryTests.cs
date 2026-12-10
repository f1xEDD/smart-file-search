using System.Diagnostics;
using AwesomeAssertions;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.DocumentProcessing.FormatDetection;
using SmartFileSearch.Infrastructure.Storage;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class DocumentLibraryRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-11")]
    public async Task RecoverInterruptedBuildsAsync_EmptyOrMissingDatabase_RestoresRowsFromCommitMetadata(bool deleteDatabase)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "payment"), token);
        if (deleteDatabase)
        {
            File.Delete(fixture.Paths.DatabasePath);
        }
        else
        {
            await File.WriteAllBytesAsync(fixture.Paths.DatabasePath, [], token);
        }

        using var registry = new SqliteDocumentRegistry(fixture.Paths);
        var library = new DocumentLibrary(registry, new DocumentFormatDetector(), fixture.Versions, fixture.Index);
        await library.RecoverInterruptedBuildsAsync(token);

        Directory.Exists(fixture.Paths.GetIndexDirectory(source.DocumentId)).Should().BeTrue();
        var recovered = (await library.ListAsync(token)).Should().ContainSingle().Subject;
        recovered.DocumentId.Should().Be(ready.DocumentId);
        recovered.FilePath.Should().Be(ready.FilePath);
        recovered.ContentSha256.Should().Be(ready.ContentSha256);
        recovered.IndexState.Should().Be(IndexState.Ready);
        recovered.Stats!.IndexSizeBytes.Should().Be(ready.Stats!.IndexSizeBytes);
        (await registry.NeedsIndexRecoveryAsync(token)).Should().BeFalse();
        (await fixture.Index.GetFragmentAsync(source.DocumentId, 0, token))!.Text.Should().Be("payment");
    }

    [Fact]
    [Trait("AC", "AC-19")]
    public async Task OpenAsync_CopiedFileWithOriginalPresent_CreatesSeparateRecord()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "payment"), token);
        string copyPath = Path.Combine(fixture.Paths.DataDirectory, "copy.txt");
        File.Copy(fixture.SourcePath, copyPath);

        var copy = await fixture.Library.OpenAsync(copyPath, null, token);

        copy.DocumentId.Should().NotBe(ready.DocumentId);
        copy.FilePath.Should().Be(copyPath);
        copy.ContentSha256.Should().Be(ready.ContentSha256);
        copy.IndexState.Should().Be(IndexState.None);
        copy.Stats.Should().BeNull();
        (await fixture.Library.OpenAsync(fixture.SourcePath, null, token)).Should().Be(ready);
        (await fixture.Library.ListAsync(token)).Should().BeEquivalentTo([ready, copy]);
    }

    [Fact]
    [Trait("AC", "AC-19")]
    public async Task OpenAsync_MovedFileWithDifferentContentAtOldPath_ReusesIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "payment"), token);
        string destination = Path.Combine(fixture.Paths.DataDirectory, "destination.txt");
        File.Move(fixture.SourcePath, destination);
        await File.WriteAllTextAsync(fixture.SourcePath, "different document", token);

        var moved = await fixture.Library.OpenAsync(destination, null, token);

        moved.Should().Be(ready with { FileName = "destination.txt", FilePath = destination });
        var newOwner = await fixture.Library.OpenAsync(fixture.SourcePath, null, token);
        newOwner.DocumentId.Should().NotBe(ready.DocumentId);
        newOwner.IndexState.Should().Be(IndexState.None);
    }

    [Fact]
    public async Task GetAsync_GenerationFileTemporarilyLocked_RetainsReadyAndRetriesReader()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "payment"), token);
        string indexPath = fixture.Paths.GetIndexDirectory(source.DocumentId);

        using (File.Open(Path.Combine(indexPath, "generation"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Func<Task> read = () => fixture.Index.GetFragmentAsync(source.DocumentId, 0, token);
            await read.Should().ThrowAsync<IOException>();
            (await fixture.Library.GetAsync(source.DocumentId, token)).Should().Be(ready);
            (await fixture.Library.ListAsync(token)).Should().ContainSingle().Which.Should().Be(ready);
            (await fixture.Registry.GetAsync(source.DocumentId, token)).Should().Be(ready);
        }

        (await fixture.Index.GetFragmentAsync(source.DocumentId, 0, token))!.Text.Should().Be("payment");
        (await fixture.Library.GetAsync(source.DocumentId, token)).Should().Be(ready);
    }

    [Fact]
    public async Task RecoverInterruptedBuildsAsync_CommitPathsCollide_KeepsBothIndexesAndMarksOneStale()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var other = source with { DocumentId = Guid.NewGuid() };
        await fixture.Index.BuildAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "first"), null, token);
        await fixture.Index.BuildAsync(other, IndexTestLibrary.Fragments(other.DocumentId, "second"), null, token);
        File.Delete(fixture.Paths.DatabasePath);
        using var registry = new SqliteDocumentRegistry(fixture.Paths);
        var library = new DocumentLibrary(registry, new DocumentFormatDetector(), fixture.Versions, fixture.Index);
        using var log = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var listener = new TextWriterTraceListener(log);
        Trace.Listeners.Add(listener);
        try
        {
            await library.RecoverInterruptedBuildsAsync(token);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        var recovered = await library.ListAsync(token);
        recovered.Select(record => record.DocumentId).Should().BeEquivalentTo([source.DocumentId, other.DocumentId]);
        recovered.Select(record => record.FilePath).Should().OnlyContain(path => path == source.FilePath);
        var owner = recovered.Should().ContainSingle(record => record.IndexState == IndexState.Ready).Subject;
        var collision = recovered.Should().ContainSingle(record => record.IndexState == IndexState.Stale).Subject;
        (await registry.FindByPathAsync(source.FilePath, token)).Should().Be(owner);
        log.ToString().Should().Contain($"Recovered index {collision.DocumentId:D} as stale")
            .And.Contain($"owned by document {owner.DocumentId:D}");
        (await fixture.Index.GetFragmentAsync(source.DocumentId, 0, token))!.Text.Should().Be("first");
        (await fixture.Index.GetFragmentAsync(other.DocumentId, 0, token))!.Text.Should().Be("second");
    }

    [Theory]
    [InlineData(IndexState.None)]
    [InlineData(IndexState.Building)]
    [InlineData(IndexState.Failed)]
    [InlineData(IndexState.Cancelled)]
    [InlineData(IndexState.Stale)]
    [Trait("AC", "AC-26")]
    public async Task OpenAsync_ChangedSourceWithoutReadyIndex_PreservesState(IndexState state)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        await fixture.Library.UpdateAsync(source with { IndexState = state }, token);
        await File.AppendAllTextAsync(fixture.SourcePath, " revised", token);

        var changed = await fixture.Library.OpenAsync(fixture.SourcePath, null, token);

        changed.DocumentId.Should().Be(source.DocumentId);
        changed.ContentSha256.Should().NotBe(source.ContentSha256);
        changed.IndexState.Should().Be(state);
        (await fixture.Registry.GetAsync(source.DocumentId, token)).Should().Be(changed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("AC", "AC-26")]
    public async Task ValidateBuildSourceAsync_SourceChangedAfterBuild_MarksStaleBeforeOrAfterSavingReady(
        bool saveReady, bool passReady)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var building = source with { IndexState = IndexState.Building };
        await fixture.Library.UpdateAsync(building, token);
        await fixture.Index.BuildAsync(building, IndexTestLibrary.Fragments(source.DocumentId, "payment"), null, token);
        var ready = await fixture.Index.GetPublishedDocumentAsync(source.DocumentId, token);
        if (saveReady)
        {
            await fixture.Library.UpdateAsync(ready, token);
        }

        var buildInput = passReady ? ready : building;
        (await fixture.Library.ValidateBuildSourceAsync(buildInput, token)).Should().BeTrue();
        var expectedBeforeChange = saveReady ? ready : building;
        (await fixture.Registry.GetAsync(source.DocumentId, token)).Should().Be(expectedBeforeChange);
        await File.AppendAllTextAsync(fixture.SourcePath, " updated", token);

        (await fixture.Library.ValidateBuildSourceAsync(buildInput, token)).Should().BeFalse();
        (await fixture.Registry.GetAsync(source.DocumentId, token)).Should().Be(expectedBeforeChange with { IndexState = IndexState.Stale });
        (await fixture.Index.GetFragmentAsync(source.DocumentId, 0, token))!.Text.Should().Be("payment");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-27")]
    public async Task RecoverInterruptedBuildsAsync_InterruptedDirectorySwaps_KeepsLastPublishedCommit(bool stagedWasPromoted)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var source = await fixture.OpenTextAsync("payment", token);
        var ready = await fixture.PublishAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "old"), token);
        string finalPath = fixture.Paths.GetIndexDirectory(source.DocumentId);
        string holdingPath = finalPath + ".fixture-old";
        string previousPath = finalPath + ".previous";
        string stagingPath = fixture.StagePath(source.DocumentId);
        Directory.Move(finalPath, holdingPath);
        await fixture.Index.BuildAsync(source, IndexTestLibrary.Fragments(source.DocumentId, "new"), null, token);
        Directory.Move(finalPath, stagingPath);
        Directory.Move(holdingPath, previousPath);
        if (stagedWasPromoted)
        {
            Directory.Move(stagingPath, finalPath);
        }

        await fixture.Library.UpdateAsync(ready with { IndexState = IndexState.Building }, token);
        await fixture.Library.RecoverInterruptedBuildsAsync(token);

        (await fixture.Library.GetAsync(source.DocumentId, token))!.IndexState.Should().Be(IndexState.Failed);
        (await fixture.Index.GetFragmentAsync(source.DocumentId, 0, token))!.Text.Should().Be(stagedWasPromoted ? "new" : "old");
        Directory.Exists(finalPath).Should().BeTrue();
        Directory.Exists(stagingPath).Should().BeFalse();
        Directory.Exists(previousPath).Should().BeFalse();
    }
}
