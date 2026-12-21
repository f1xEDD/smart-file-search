using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SmartFileSearch.Application;
using SmartFileSearch.Application.Settings;
using SmartFileSearch.Core.Documents;
using SmartFileSearch.Core.History;
using SmartFileSearch.Core.Search;
using Xunit;

namespace SmartFileSearch.IntegrationTests.ApplicationServices;

public sealed class HistorySettingsTests
{
    [Fact]
    public async Task AddAsync_ConsecutiveNormalizedQueries_RefreshesTimeWithinModeAndDocument()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();
        var time = DateTimeOffset.UnixEpoch;
        var id = Guid.NewGuid();
        await history.AddAsync(new("Copper   measurements", SearchMode.Smart, id, time), token);
        await history.AddAsync(new(" copper measurements ", SearchMode.Smart, id, time.AddSeconds(1)), token);
        await history.AddAsync(new("copper measurements", SearchMode.Exact, id, time.AddSeconds(2)), token);
        await history.AddAsync(new("copper measurements", SearchMode.Exact, null, time.AddSeconds(3)), token);
        await history.AddAsync(new("copper measurements", SearchMode.Smart, id, time.AddSeconds(4)), token);

        var items = await history.ListAsync(token);

        Assert.Equal(new[] { time.AddSeconds(4), time.AddSeconds(3), time.AddSeconds(2), time.AddSeconds(1) },
            items.Select(item => item.TimestampUtc));
        Assert.Equal("Copper   measurements", items[^1].Query);
        Assert.Null(items[1].DocumentId);
        Assert.Equal(SearchMode.Exact, items[2].Mode);
    }

    [Fact]
    public async Task AddAsync_OutOfOrderTimestamps_DeduplicatesNewestByTimestampThenId()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();
        var time = DateTimeOffset.UnixEpoch;
        await history.AddAsync(new("copper", SearchMode.Smart, null, time.AddSeconds(1)), token);
        await history.AddAsync(new("tides", SearchMode.Smart, null, time.AddSeconds(1)), token);
        await history.AddAsync(new("calibration", SearchMode.Smart, null, time), token);

        await history.AddAsync(new("TIDES", SearchMode.Smart, null, time.AddSeconds(2)), token);

        var items = await history.ListAsync(token);
        Assert.Collection(items, newest =>
        {
            Assert.Equal("tides", newest.Query);
            Assert.Equal(time.AddSeconds(2), newest.TimestampUtc);
        }, tied => Assert.Equal("copper", tied.Query), oldest => Assert.Equal("calibration", oldest.Query));
    }

    [Fact]
    public async Task ClearAsync_CappedHistory_RemovesTextFromDatabaseAndTruncatesWal()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();
        const string canary = "synthetic-query-canary-4a06";
        for (int i = 0; i < 503; i++)
        {
            await history.AddAsync(new(FormattableString.Invariant($"{canary}-{i}"), SearchMode.Smart,
                null, DateTimeOffset.UnixEpoch.AddSeconds(i)), token);
        }

        var previous = await history.ListAsync(token);
        Assert.Equal(500, previous.Length);
        Assert.Equal(Enumerable.Range(3, 500).Reverse().Select(i => FormattableString.Invariant($"{canary}-{i}")),
            previous.Select(item => item.Query));
        Assert.Contains(canary, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(fixture.Paths.DatabasePath, token)),
            StringComparison.Ordinal);
        long databaseBytes = new FileInfo(fixture.Paths.DatabasePath).Length;

        await history.ClearAsync(token);

        Assert.Empty(await history.ListAsync(token));
        Assert.True(new FileInfo(fixture.Paths.DatabasePath).Length < databaseBytes);
        Assert.DoesNotContain(canary, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(fixture.Paths.DatabasePath, token)),
            StringComparison.OrdinalIgnoreCase);
        string wal = fixture.Paths.DatabasePath + "-wal";
        Assert.True(!File.Exists(wal) || new FileInfo(wal).Length == 0);
    }

    [Fact]
    public async Task ClearAsync_CheckpointBlockedByReader_StillDeletesHistory()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var history = fixture.Services.GetRequiredService<IQueryHistory>();
        await history.AddAsync(new("synthetic history pinned by reader", SearchMode.Smart, null, DateTimeOffset.UnixEpoch),
            token);
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.DatabasePath};Pooling=False");
        await connection.OpenAsync(token);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT query FROM query_history;";
        await using var reader = await read.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));

        await history.ClearAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);

        Assert.Empty(await history.ListAsync(token));
        Assert.Equal("synthetic history pinned by reader", reader.GetString(0));
        Assert.True(new FileInfo(fixture.Paths.DatabasePath + "-wal").Length > 0);
    }

    [Fact]
    public async Task ListAsync_VersionOneDatabase_UpgradesInPlaceAndKeepsDocuments()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var document = await fixture.Services.GetRequiredService<IDocumentLibrary>().OpenAsync(
            await fixture.WriteTextAsync("t10.txt", "Synthetic T10 registry content", token), null, token);
        // The T10 schema has these same document tables and no query_history table.
        await using (var connection = new SqliteConnection($"Data Source={fixture.Paths.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE query_history; PRAGMA user_version = 1;";
            await command.ExecuteNonQueryAsync(token);
        }

        using (var migrated = new LocalProvider(fixture.Paths.DataDirectory))
        {
            Assert.Empty(await migrated.History.ListAsync(token));
            await migrated.History.AddAsync(new("synthetic migrated query", SearchMode.Exact, document.DocumentId,
                DateTimeOffset.UnixEpoch), token);
            Assert.Equal(document.DocumentId, Assert.Single(await migrated.History.ListAsync(token)).DocumentId);
            Assert.Equal(document, await migrated.Documents.GetAsync(document.DocumentId, token));
        }

        using var reopened = new LocalProvider(fixture.Paths.DataDirectory);
        Assert.Equal("synthetic migrated query", Assert.Single(await reopened.History.ListAsync(token)).Query);
        Assert.Equal(document, await reopened.Documents.GetAsync(document.DocumentId, token));
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "app.db.corrupt-*"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SaveAsync_DefaultsAndRoundTrip_PreservesSchemaUnknownFieldsAndNotifiesAfterSave(int schemaVersion)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var store = fixture.Services.GetRequiredService<ISettingsStore>();
        Assert.Equal(new AppSettings(), await store.LoadAsync(token));
        await File.WriteAllTextAsync(fixture.Paths.SettingsPath, FormattableString.Invariant(
            $$$"""{"schemaVersion":{{{schemaVersion}}},"theme":"dark","future":{"value":[1,true]}}"""), token);
        Assert.Equal(new AppSettings(Theme: AppTheme.Dark), await store.LoadAsync(token));
        var expected = new AppSettings(AppLanguage.Ru, AppTheme.Dark, SearchMode.Exact, SearchSensitivity.High, 100, false,
            CpuIndexing: CpuIndexing.Never);
        AppSettings? notified = null;
        string? persistedAtNotification = null;
        store.Changed += (_, value) =>
        {
            notified = value;
            persistedAtNotification = File.ReadAllText(fixture.Paths.SettingsPath);
        };

        await store.SaveAsync(expected, token);

        Assert.Equal(expected, notified);
        Assert.Equal(expected, await store.LoadAsync(token));
        using var json = JsonDocument.Parse(persistedAtNotification!);
        Assert.Equal(schemaVersion, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("ru", json.RootElement.GetProperty("language").GetString());
        Assert.Equal("dark", json.RootElement.GetProperty("theme").GetString());
        Assert.Equal("exact", json.RootElement.GetProperty("defaultMode").GetString());
        Assert.Equal("high", json.RootElement.GetProperty("defaultSensitivity").GetString());
        Assert.True(json.RootElement.GetProperty("future").GetProperty("value")[1].GetBoolean());
    }

    [Fact]
    public async Task LoadAsync_ExclusivelyLockedSettings_ReturnsDefaultsAndPreservesFile()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var store = fixture.Services.GetRequiredService<ISettingsStore>();
        string path = fixture.Paths.SettingsPath;
        const string settings = """{"theme":"dark","maxResults":42}""";
        await File.WriteAllTextAsync(path, settings, token);

        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(new AppSettings(), await store.LoadAsync(token));
        }

        Assert.Equal(settings, await File.ReadAllTextAsync(path, token));
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.corrupt-*"));
        Assert.Equal(new AppSettings(Theme: AppTheme.Dark, MaxResults: 42), await store.LoadAsync(token));
    }

    [Fact]
    public async Task LoadAsync_MalformedSettingsCannotBeRenamed_ReturnsDefaults()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file handles can deny rename access.");
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        const string malformed = """{"theme":""";
        await File.WriteAllTextAsync(fixture.Paths.SettingsPath, malformed, token);
        using var denyRename = File.Open(fixture.Paths.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var store = fixture.Services.GetRequiredService<ISettingsStore>();

        Assert.Equal(new AppSettings(), await store.LoadAsync(token));

        Assert.Equal(malformed, await File.ReadAllTextAsync(fixture.Paths.SettingsPath, token));
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.corrupt-*"));
    }

    [Fact]
    public async Task InitializeAsync_CancelledFirstCaller_OtherCallerSharesInitialization()
    {
        var token = TestContext.Current.CancellationToken;
        var settings = new PausedSettings();
        using var fixture = new ApplicationTestLibrary(services => services.AddSingleton<ISettingsStore>(settings));
        var initializer = fixture.Services.GetRequiredService<IAppInitializer>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = initializer.InitializeAsync(cancellation.Token);
        await settings.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var second = initializer.InitializeAsync(token);
        try
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.False(second.IsCompleted);
            Assert.False(settings.InitializationToken.CanBeCanceled);
        }
        finally
        {
            settings.Release.TrySetResult();
            await second.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        await initializer.InitializeAsync(token);
        Assert.Equal(1, settings.Loads);
    }

    [Fact]
    public async Task LoadAsync_InvalidFields_FallsBackPerFieldWithDiagnostics()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        await File.WriteAllTextAsync(fixture.Paths.SettingsPath, """
            {"schemaVersion":1,"language":"en","theme":"blue","defaultMode":null,
            "defaultSensitivity":"low","maxResults":101,"historyEnabled":"disabled"}
            """, token);
        using var capture = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var listener = new TextWriterTraceListener(capture);
        Trace.Listeners.Add(listener);
        try
        {
            var store = fixture.Services.GetRequiredService<ISettingsStore>();
            var value = await store.LoadAsync(token);
            Assert.Equal(new AppSettings(Language: AppLanguage.En, DefaultSensitivity: SearchSensitivity.Low), value);
            foreach (string field in new[] { "theme", "defaultMode", "maxResults", "historyEnabled" })
            {
                Assert.Contains($"'{field}'", capture.ToString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [Fact]
    public async Task LoadAsync_MalformedSettings_ArchivesOriginalAndReturnsDefaults()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var store = fixture.Services.GetRequiredService<ISettingsStore>();
        const string malformed = """{"theme":""";
        await File.WriteAllTextAsync(fixture.Paths.SettingsPath, malformed, token);

        Assert.Equal(new AppSettings(), await store.LoadAsync(token));

        Assert.False(File.Exists(fixture.Paths.SettingsPath));
        string archive = Assert.Single(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.corrupt-*"));
        Assert.Equal(malformed, await File.ReadAllTextAsync(archive, token));
    }

    [Fact]
    public async Task SaveAsync_FailureBeforeReplace_KeepsOldBytesAndDoesNotNotify()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var oldSettings = new AppSettings(Theme: AppTheme.Dark, MaxResults: 1);
        var store = fixture.Services.GetRequiredService<ISettingsStore>();
        await store.SaveAsync(oldSettings, token);
        byte[] oldBytes = await File.ReadAllBytesAsync(fixture.Paths.SettingsPath, token);
        var failing = new JsonSettingsStore(fixture.Paths, _ =>
        {
            Assert.Single(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.*.tmp"));
            Assert.Equal(oldBytes, File.ReadAllBytes(fixture.Paths.SettingsPath));
            throw new IOException("synthetic interruption before replace");
        });
        bool notified = false;
        failing.Changed += (_, _) => notified = true;

        await Assert.ThrowsAsync<IOException>(() => failing.SaveAsync(new AppSettings(), token));

        Assert.False(notified);
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.*.tmp"));
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(fixture.Paths.SettingsPath, token));
        Assert.Equal(oldSettings, await store.LoadAsync(token));
    }

    [Fact]
    public async Task SaveAsync_ConcurrentStores_SerializesReplacements()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new JsonSettingsStore(fixture.Paths, async ct =>
        {
            staged.SetResult();
            await release.Task.WaitAsync(ct);
        });
        var second = new JsonSettingsStore(fixture.Paths);
        var one = first.SaveAsync(new AppSettings(Theme: AppTheme.Dark), token);
        await staged.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var two = second.SaveAsync(new AppSettings(Theme: AppTheme.Light), token);
        Assert.False(two.IsCompleted);
        release.SetResult();
        await Task.WhenAll(one, two);
        Assert.Equal(AppTheme.Light, (await second.LoadAsync(token)).Theme);
        Assert.Empty(Directory.EnumerateFiles(fixture.Paths.DataDirectory, "settings.json.*.tmp"));
    }

    private sealed class LocalProvider(string dataDirectory) : IDisposable
    {
        private readonly ServiceProvider _provider = new ServiceCollection()
            .AddSmartFileSearch(new SmartFileSearchOptions(dataDirectory)).BuildServiceProvider();
        public IQueryHistory History => _provider.GetRequiredService<IQueryHistory>();
        public SmartFileSearch.Application.Library.IDocumentService Documents =>
            _provider.GetRequiredService<SmartFileSearch.Application.Library.IDocumentService>();
        public void Dispose() => _provider.Dispose();
    }

    private sealed class PausedSettings : ISettingsStore
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken InitializationToken { get; private set; }
        public int Loads { get; private set; }
        public event EventHandler<AppSettings>? Changed;

        public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
        {
            InitializationToken = cancellationToken;
            Loads++;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new AppSettings();
        }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            Changed?.Invoke(this, settings);
            return Task.CompletedTask;
        }
    }
}
