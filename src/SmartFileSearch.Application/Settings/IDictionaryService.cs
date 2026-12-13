using System.Collections.Immutable;
using SmartFileSearch.Core.Thesaurus;
using SmartFileSearch.Infrastructure.Storage;

namespace SmartFileSearch.Application.Settings;

public sealed record DictionaryInfo(string FileName, bool IsBuiltIn, int EntryCount);

public sealed record DictionaryWarning(string FileName, int? EntryIndex, ThesaurusDiagnosticCode Code, string? Term);

public sealed record DictionaryReport(string UserDirectory, ImmutableArray<DictionaryInfo> Dictionaries,
    ImmutableArray<DictionaryWarning> Warnings);

public interface IDictionaryService
{
    Task<DictionaryReport> GetDictionariesAsync(CancellationToken cancellationToken);
}

internal sealed class DictionaryService(IThesaurusProvider provider, StoragePaths paths) : IDictionaryService
{
    public async Task<DictionaryReport> GetDictionariesAsync(CancellationToken cancellationToken)
    {
        var snapshot = await provider.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var dictionaries = ImmutableArray.CreateBuilder<DictionaryInfo>();
        foreach (var source in snapshot.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.FilePath is not { } path)
            {
                continue;
            }

            bool isBuiltIn = !string.Equals(Path.GetDirectoryName(path), paths.UserDictionariesDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            dictionaries.Add(new DictionaryInfo(Path.GetFileName(path), isBuiltIn, source.Relations.Length));
        }

        var warnings = ImmutableArray.CreateBuilder<DictionaryWarning>(snapshot.Diagnostics.Length);
        foreach (var issue in snapshot.Diagnostics)
        {
            cancellationToken.ThrowIfCancellationRequested();
            warnings.Add(new DictionaryWarning(Path.GetFileName(issue.FilePath), issue.EntryIndex, issue.Code, issue.Term));
        }

        return new DictionaryReport(paths.UserDictionariesDirectory, dictionaries.ToImmutable(), warnings.MoveToImmutable());
    }
}
