using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SmartFileSearch.Core.Documents;

namespace SmartFileSearch.Core.Extraction;

/// <summary>Owns the resources for one streaming pass over a document's extracted blocks.</summary>
public sealed class ExtractedDocument : IAsyncDisposable
{
    private readonly Func<CancellationToken, IAsyncEnumerable<Block>> _readBlocks;
    private readonly Func<ImmutableArray<ExtractionWarning>>? _getWarnings;
    private readonly Func<ValueTask>? _disposeAsync;

    private ImmutableArray<ExtractionWarning> _warnings;
    private bool _isCompleted;
    private int _readRequested;
    private int _enumerationStarted;
    private int _disposed;

    /// <summary>Creates a document from the extractor's streaming and cleanup callbacks.</summary>
    /// <param name="metadata">The metadata available when the document is opened.</param>
    /// <param name="readBlocks">Produces blocks in canonical text order with the enumeration's cancellation token.</param>
    /// <param name="getWarnings">Returns warnings accumulated by the producer after it finishes, if provided.</param>
    /// <param name="disposeAsync">Releases resources owned by the document, including resources opened before enumeration.</param>
    public ExtractedDocument(
        DocumentMetadata metadata,
        Func<CancellationToken, IAsyncEnumerable<Block>> readBlocks,
        Func<ImmutableArray<ExtractionWarning>>? getWarnings = null,
        Func<ValueTask>? disposeAsync = null)
    {
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _readBlocks = readBlocks ?? throw new ArgumentNullException(nameof(readBlocks));
        _getWarnings = getWarnings;
        _disposeAsync = disposeAsync;
    }

    /// <summary>The metadata available when the document is opened.</summary>
    public DocumentMetadata Metadata { get; }

    /// <summary>Whether the block stream was consumed to successful completion.</summary>
    public bool IsCompleted => Volatile.Read(ref _isCompleted);

    /// <summary>The warnings collected by the extractor during the complete pass.</summary>
    /// <exception cref="InvalidOperationException">The block stream has not completed successfully.</exception>
    public ImmutableArray<ExtractionWarning> Warnings => IsCompleted
        ? _warnings
        : throw new InvalidOperationException("Extraction warnings require a completed block stream.");

    /// <summary>Acquires the single-use stream of extracted blocks.</summary>
    /// <exception cref="InvalidOperationException">The stream has already been acquired or is being enumerated again.</exception>
    /// <exception cref="ObjectDisposedException">The document has been disposed.</exception>
    public IAsyncEnumerable<Block> ReadBlocksAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _readRequested, 1) != 0)
        {
            throw new InvalidOperationException("The block stream can only be acquired once.");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return EnumerateBlocksAsync(cancellationToken);
    }

    /// <summary>Releases resources owned by the document even if reading never started.</summary>
    /// <remarks>Dispose any active block enumerator before disposing the document.</remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _disposeAsync is not null)
        {
            await _disposeAsync().ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<Block> EnumerateBlocksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _enumerationStarted, 1) != 0)
        {
            throw new InvalidOperationException("The block stream can only be enumerated once.");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        await foreach (Block block in _readBlocks(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return block;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ImmutableArray<ExtractionWarning> warnings = _getWarnings?.Invoke() ?? [];
        _warnings = warnings.IsDefault ? [] : warnings;
        Volatile.Write(ref _isCompleted, true);
    }
}
