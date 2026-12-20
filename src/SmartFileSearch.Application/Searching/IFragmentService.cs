using SmartFileSearch.Application.Library;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.Fragments;
using SmartFileSearch.Core.Search;
using SmartFileSearch.Infrastructure.Storage;

namespace SmartFileSearch.Application.Searching;

public interface IFragmentService
{
    /// <summary>Reads one fragment from a ready index without accessing the source file.</summary>
    /// <exception cref="OperationCanceledException">
    /// The operation was cancelled. <see cref="ISearchService"/> returns a cancelled outcome instead.
    /// </exception>
    Task<FragmentReadOutcome> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken);
}

public enum FragmentReadStatus { Found, DocumentNotFound, IndexNotReady, IndexUnavailable, FragmentNotFound }

public sealed record FragmentReadOutcome(FragmentReadStatus Status, Fragment? Fragment = null);

internal sealed class FragmentService(IDocumentLibrary library, IDocumentIndexReader reader, SqliteDocumentRegistry registry)
    : IFragmentService
{
    public Task<FragmentReadOutcome> GetFragmentAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken) =>
        Task.Run(() => ReadAsync(documentId, fragmentId, cancellationToken), cancellationToken);

    private async Task<FragmentReadOutcome> ReadAsync(Guid documentId, int fragmentId, CancellationToken cancellationToken)
    {
        DocumentRecord? document = null;
        try
        {
            document = await library.GetAsync(documentId, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return new(FragmentReadStatus.DocumentNotFound);
            }

            if (document.IndexState != IndexState.Ready)
            {
                return new(FragmentReadStatus.IndexNotReady);
            }

            var fragment = await reader.GetFragmentAsync(documentId, fragmentId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return fragment is null ? new(FragmentReadStatus.FragmentNotFound) : new(FragmentReadStatus.Found, fragment);
        }
        catch (Exception exception) when (document is not null && DocumentLibrary.IsCorruptIndex(exception))
        {
            await registry.TrySaveAsync(document with { IndexState = IndexState.Stale }, document, CancellationToken.None)
                .ConfigureAwait(false);
            return new(FragmentReadStatus.IndexNotReady);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(FragmentReadStatus.IndexUnavailable);
        }
    }
}
