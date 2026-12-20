using System.Collections.Immutable;
using SmartFileSearch.Core.Options;
using SmartFileSearch.Core.Thesaurus;

namespace SmartFileSearch.Search.Thesaurus;

/// <summary>Loads local thesaurus layers in precedence order and caches the resulting snapshot.</summary>
public sealed class FileThesaurusProvider(
    string demoPath, IEnumerable<(string Path, bool IsEnabled)> userDictionaries, SearchOptions? options = null,
    bool demoEnabled = true)
    : IThesaurusProvider, IDisposable
{
    private readonly ImmutableArray<(string Path, bool IsEnabled)> _files =
        [(Path.GetFullPath(demoPath), demoEnabled), ..userDictionaries.Select(file => (Path.GetFullPath(file.Path), file.IsEnabled))];
    private readonly ThesaurusLoader _loader = new(options);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ImmutableArray<FileStamp> _stamps = [];
    private ThesaurusSnapshot? _snapshot;

    public async Task<ThesaurusSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stamps = ImmutableArray.CreateBuilder<FileStamp>(_files.Length);
            foreach (var file in _files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stamps.Add(ReadStamp(file.Path));
            }

            ImmutableArray<FileStamp> currentStamps = stamps.MoveToImmutable();
            if (_snapshot is not null && _stamps.AsSpan().SequenceEqual(currentStamps.AsSpan()))
            {
                return _snapshot;
            }

            var sources = ImmutableArray.CreateBuilder<ThesaurusSource>();
            var diagnostics = ImmutableArray.CreateBuilder<ThesaurusDiagnostic>();
            foreach (var file in _files)
            {
                var (source, issues) = await _loader.LoadAsync(file.Path, file.IsEnabled, cancellationToken)
                    .ConfigureAwait(false);
                if (source is not null)
                {
                    sources.Add(source);
                }

                diagnostics.AddRange(issues);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ImmutableArray<ThesaurusSource> loaded = sources.ToImmutable();
            var markers = new NegationMarkers(null, [.. loaded.Where(source => source.IsEnabled)
                .SelectMany(source => source.NegationMarkers)
                .SelectMany(group => group.Markers)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)]);

            _stamps = currentStamps;
            _snapshot = new ThesaurusSnapshot(loaded, diagnostics.ToImmutable(), markers);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static FileStamp ReadStamp(string path)
    {
        var file = new FileInfo(path);
        try
        {
            return file.LinkTarget is { } target
                ? new FileStamp(default, 0, target)
                : new FileStamp(file.LastWriteTimeUtc, file.Length, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The loader reports the read failure. A newly accessible file has a different stamp.
            return default;
        }
    }

    private readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length, string? LinkTarget);
}
