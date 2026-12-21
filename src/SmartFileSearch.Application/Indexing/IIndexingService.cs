using System.Collections.Immutable;
using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Core.Extraction;

namespace SmartFileSearch.Application.Indexing;

public interface IIndexingService
{
    Task<IndexingOutcome> IndexAsync(string path, IndexingRequest request, IProgress<IndexingProgress>? progress,
        CancellationToken cancellationToken);
}

public sealed record IndexingRequest(bool Force = false)
{
    public bool BuildSemanticIndex { get; init; } = true;

    // The CLI retains its stage-specific byte, page and encoding output.
    internal IProgress<Core.Documents.IndexingProgress>? RawProgress { get; init; }
}

public sealed record IndexingProgress(IndexingStage Stage, double Fraction, string? Message = null)
{
    public TimeSpan? EstimatedRemaining { get; init; }
    public bool IsSemantic { get; init; }
    public long ProcessedUnits { get; init; }
    public long? TotalUnits { get; init; }
    public IndexingUnit? Unit { get; init; }
    public ImmutableArray<ExtractionWarning> Warnings { get; init; } = [];
}

public enum IndexingUnit { Bytes, Pages, Fragments }

public enum IndexingStatus { Indexed, Reused, Failed, Cancelled }

public sealed record IndexingOutcome(IndexingStatus Status, DocumentRecord? Document,
    ImmutableArray<ExtractionWarning> Warnings, DocumentErrorCode? ErrorCode = null, string? FailureMessage = null)
{
    public Task<SemanticIndexOutcome>? SemanticIndex { get; init; }
    public bool AlreadyIndexing => ErrorCode == DocumentErrorCode.IndexLocked;

    public long? RequiredBytes { get; init; }

    internal TimeSpan Total { get; init; }
    internal TimeSpan Extraction { get; init; }
    internal long ExtractedTextBytes { get; init; }
    internal Exception? Failure { get; init; }

    internal DocumentIndexingResult ToResult()
    {
        if (Status == IndexingStatus.Cancelled)
        {
            throw new OperationCanceledException();
        }

        if (Status == IndexingStatus.Failed)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(Failure!);
        }

        return new DocumentIndexingResult(Document!, Status == IndexingStatus.Reused, Total, Extraction,
            ExtractedTextBytes, Warnings);
    }
}

public sealed record SemanticIndexOutcome(bool Ready, TimeSpan BuildTime, long StoredVectorBytes, long InMemoryVectorBytes)
{
    public bool NeedsCpuApproval { get; init; }
    public int EmbeddedFragments { get; init; }
}
