using System.Runtime.CompilerServices;
using AwesomeAssertions;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Extraction;
using Xunit;

namespace SmartFileSearch.UnitTests.Core;

public sealed class ExtractedDocumentTests
{
    private static readonly DocumentMetadata Metadata = new(Title: "Manual", PageCount: 2);
    private static readonly Block FirstBlock = new(BlockKind.Paragraph, "A😀", new SourceLocation(0, 3), new SectionPath([]));
    private static readonly Block SecondBlock = new(BlockKind.Paragraph, "BC", new SourceLocation(4, 6), new SectionPath([]));

    [Fact]
    public async Task ReadBlocksAsync_WhenCalledTwice_RejectsSecondCall()
    {
        await using var document = new ExtractedDocument(Metadata, ReadBlocks);

        _ = document.ReadBlocksAsync(TestContext.Current.CancellationToken);
        Action readAgain = () => _ = document.ReadBlocksAsync(TestContext.Current.CancellationToken);

        readAgain.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task ReadBlocksAsync_WhenStreamIsEnumeratedTwice_RejectsSecondEnumeration()
    {
        await using var document = new ExtractedDocument(Metadata, ReadBlocks, getWarnings: () => default);
        IAsyncEnumerable<Block> stream = document.ReadBlocksAsync(TestContext.Current.CancellationToken);

        await foreach (Block _ in stream)
        {
        }

        await using IAsyncEnumerator<Block> secondPass = stream.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Func<Task> readAgain = async () => _ = await secondPass.MoveNextAsync();

        await readAgain.Should().ThrowAsync<InvalidOperationException>();
        document.IsCompleted.Should().BeTrue();
        document.Warnings.IsDefault.Should().BeFalse();
        document.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Warnings_BeforeAndDuringEnumeration_ThrowsUntilTheFinalMove()
    {
        var warning = new ExtractionWarning(ExtractionWarningCode.PartiallyScanned, [2], null);
        int warningReads = 0;
        await using var document = new ExtractedDocument(
            Metadata, ReadBlocks, getWarnings: () =>
            {
                warningReads++;
                return [warning];
            });
        Action readWarnings = () => _ = document.Warnings;

        document.Metadata.Should().BeSameAs(Metadata);
        readWarnings.Should().Throw<InvalidOperationException>();
        IAsyncEnumerable<Block> stream = document.ReadBlocksAsync(TestContext.Current.CancellationToken);
        await using IAsyncEnumerator<Block> enumerator = stream.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var blocks = new List<Block>();
        for (int index = 0; index < 2; index++)
        {
            (await enumerator.MoveNextAsync()).Should().BeTrue();
            blocks.Add(enumerator.Current);
            document.IsCompleted.Should().BeFalse();
            readWarnings.Should().Throw<InvalidOperationException>();
        }

        warningReads.Should().Be(0);
        (await enumerator.MoveNextAsync()).Should().BeFalse();

        document.IsCompleted.Should().BeTrue();
        blocks.Should().Equal(FirstBlock, SecondBlock);
        document.Warnings.Should().Equal(warning);
        warningReads.Should().Be(1);
    }

    [Fact]
    public async Task Warnings_WhenConsumerStopsEarly_RemainsUnavailable()
    {
        await using var document = new ExtractedDocument(Metadata, ReadBlocks);

        await foreach (Block _ in document.ReadBlocksAsync(TestContext.Current.CancellationToken))
        {
            break;
        }

        document.IsCompleted.Should().BeFalse();
        Action readWarnings = () => _ = document.Warnings;
        readWarnings.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task ReadBlocksAsync_WhenProducerFails_PreservesFailureAndLeavesWarningsUnavailable()
    {
        var failure = new IOException("The source became unreadable.");
        await using var document = new ExtractedDocument(Metadata, _ => throw failure);
        await using IAsyncEnumerator<Block> enumerator = document
            .ReadBlocksAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        Func<Task> read = async () => _ = await enumerator.MoveNextAsync();

        (await read.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        document.IsCompleted.Should().BeFalse();
        Action readWarnings = () => _ = document.Warnings;
        readWarnings.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task DisposeAsync_WithoutEnumeration_ReleasesResourcesOnce()
    {
        int reads = 0;
        int cleanups = 0;
        var document = new ExtractedDocument(
            Metadata,
            token =>
            {
                reads++;
                return ReadBlocks(token);
            },
            disposeAsync: async () =>
            {
                await Task.Yield();
                cleanups++;
            });

        await document.DisposeAsync();
        await document.DisposeAsync();

        cleanups.Should().Be(1);
        reads.Should().Be(0);
        document.IsCompleted.Should().BeFalse();
        Action read = () => _ = document.ReadBlocksAsync(TestContext.Current.CancellationToken);
        read.Should().Throw<ObjectDisposedException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadBlocksAsync_WhenCanceled_PropagatesTheTokenAndNeverCompletes(bool cancelAtCall)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        CancellationToken producerToken = default;
        await using var document = new ExtractedDocument(
            Metadata, token =>
            {
                producerToken = token;
                return ReadBlocks(token);
            });
        CancellationToken token = cancellation.Token;
        IAsyncEnumerable<Block> stream = document.ReadBlocksAsync(cancelAtCall ? token : CancellationToken.None);
        await using IAsyncEnumerator<Block> enumerator = stream.GetAsyncEnumerator(
            cancelAtCall ? CancellationToken.None : token);
        (await enumerator.MoveNextAsync()).Should().BeTrue();

        await cancellation.CancelAsync();
        Func<Task> read = async () => _ = await enumerator.MoveNextAsync();

        producerToken.Should().Be(token);
        (await read.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(token);
        document.IsCompleted.Should().BeFalse();
        Action readWarnings = () => _ = document.Warnings;
        readWarnings.Should().Throw<InvalidOperationException>();
    }

    private static async IAsyncEnumerable<Block> ReadBlocks([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return FirstBlock;
        cancellationToken.ThrowIfCancellationRequested();
        yield return SecondBlock;
    }
}
