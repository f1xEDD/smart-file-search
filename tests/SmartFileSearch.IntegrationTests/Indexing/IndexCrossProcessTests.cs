using System.Diagnostics;
using AwesomeAssertions;
using Lucene.Net.Store;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Infrastructure.Storage;
using Xunit;
using Directory = System.IO.Directory;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class IndexCrossProcessTests
{
    private const string ChildLockPath = "SFS_TEST_CHILD_LOCK_PATH";
    private const string ChildReady = "SmartFileSearch test lock acquired";

    [Fact]
    public async Task BuildAsync_WriteLockHeldBySecondProcess_RejectsWriterUntilReleased()
    {
        var token = TestContext.Current.CancellationToken;
        if (Environment.GetEnvironmentVariable(ChildLockPath) is { } lockPath)
        {
            var factory = new NativeFSLockFactory(Path.GetDirectoryName(lockPath));
            using var held = factory.MakeLock(Path.GetFileName(lockPath));
            held.Obtain().Should().BeTrue();
            await SignalAndWaitAsync(token);
            return;
        }

        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("source", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "old"), token);
        string path = Path.Combine(fixture.Paths.IndexesDirectory, ".locks", $"{record.DocumentId:D}.write.lock");
        await WhileChildHoldsLockAsync(path, nameof(BuildAsync_WriteLockHeldBySecondProcess_RejectsWriterUntilReleased), async () =>
        {
            Func<Task> build = () => fixture.Index.BuildAsync(record,
                IndexTestLibrary.Fragments(record.DocumentId, "new"), null, token);
            (await build.Should().ThrowAsync<DocumentProcessingException>()).Which.Code.Should().Be(DocumentErrorCode.IndexLocked);
            (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("old");
            Directory.Exists(fixture.StagePath(record.DocumentId)).Should().BeFalse();
        }, token);

        await fixture.Index.BuildAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "new"), null, token);
        (await fixture.Index.GetFragmentAsync(record.DocumentId, 0, token))!.Text.Should().Be("new");
    }

    [Fact]
    public async Task ListAsync_CorruptDatabaseHeldBySecondProcess_ReportsInUseWithoutArchiving()
    {
        var token = TestContext.Current.CancellationToken;
        if (Environment.GetEnvironmentVariable(ChildLockPath) is { } databasePath)
        {
            FileMode mode = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? FileMode.Open : FileMode.OpenOrCreate;
            FileAccess access = OperatingSystem.IsWindows() ? FileAccess.Read : FileAccess.ReadWrite;
            using var database = File.Open(databasePath, mode, access, FileShare.ReadWrite);
            if (OperatingSystem.IsLinux())
            {
                // SQLite's reserved locking byte.
                database.Lock(0x40000001, 1);
            }

            await SignalAndWaitAsync(token);
            return;
        }

        using var fixture = new IndexTestLibrary();
        const string broken = "corrupted SQLite contents";
        await File.WriteAllTextAsync(fixture.Paths.DatabasePath, broken, token);
        string lockPath = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
            ? fixture.Paths.DatabasePath
            : fixture.Paths.DatabasePath + ".use.lock";
        await WhileChildHoldsLockAsync(lockPath,
            nameof(ListAsync_CorruptDatabaseHeldBySecondProcess_ReportsInUseWithoutArchiving), async () =>
            {
                Func<Task> list = () => fixture.Registry.ListAsync(token);

                var failure = (await list.Should().ThrowAsync<DocumentDatabaseInUseException>()).Which;
                failure.Message.Should().Contain(fixture.Paths.DatabasePath);
                (await File.ReadAllTextAsync(fixture.Paths.DatabasePath, token)).Should().Be(broken);
                Directory.GetFiles(fixture.Paths.DataDirectory, "app.db.corrupt-*").Should().BeEmpty();
            }, token);

        (await fixture.Registry.ListAsync(token)).Should().BeEmpty();
        var archive = Directory.GetFiles(fixture.Paths.DataDirectory, "app.db.corrupt-*").Should().ContainSingle().Subject;
        (await File.ReadAllTextAsync(archive, token)).Should().Be(broken);
    }

    private static async Task SignalAndWaitAsync(CancellationToken cancellationToken)
    {
        await Console.Out.WriteLineAsync(ChildReady);
        await Console.Out.FlushAsync(cancellationToken);
        await Console.In.ReadLineAsync(cancellationToken);
    }

    private static async Task WhileChildHoldsLockAsync(
        string path, string method, Func<Task> run, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            ArgumentList = { typeof(IndexCrossProcessTests).Assembly.Location, "-method", $"{typeof(IndexCrossProcessTests).FullName}.{method}" }
        };
        start.Environment[ChildLockPath] = path;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The test lock process did not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var output = new List<string>();
            string? line;
            while ((line = await child.StandardOutput.ReadLineAsync(timeout.Token)) is not null && line != ChildReady)
            {
                output.Add(line);
            }

            line.Should().Be(ChildReady, "the test process must acquire the lock; output: {0}", string.Join('\n', output));
            await run();
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            child.StandardInput.Close();
            string remaining = await child.StandardOutput.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            child.ExitCode.Should().Be(0, "the lock process must release its lock and exit successfully; output: {0}", remaining);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.StandardInput.Close();
                try
                {
                    await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
                catch (TimeoutException)
                {
                    child.Kill();
                    await child.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
    }
}
