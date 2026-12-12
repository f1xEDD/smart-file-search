using System.Diagnostics;
using AwesomeAssertions;
using SmartFileSearch.Application.Indexing;
using SmartFileSearch.Core.Errors;
using SmartFileSearch.Infrastructure.Storage;
using SmartFileSearch.IntegrationTests.ApplicationServices;
using Xunit;

namespace SmartFileSearch.IntegrationTests.Indexing;

public sealed class IndexCrossProcessTests
{
    private const string ChildReady = "SmartFileSearch test lock acquired";

    [Fact]
    public async Task BuildAsync_WriteLockHeldBySecondProcess_RejectsWriterUntilReleased()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        var record = await fixture.OpenTextAsync("source", token);
        await fixture.PublishAsync(record, IndexTestLibrary.Fragments(record.DocumentId, "old"), token);
        string path = Path.Combine(fixture.Paths.IndexesDirectory, ".locks", $"{record.DocumentId:D}.write.lock");
        await WhileChildHoldsLockAsync("lucene-write", path, async () =>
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
    public async Task IndexAsync_WriteLockHeldBySecondProcess_ReturnsAlreadyIndexing()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ApplicationTestLibrary();
        string source = await fixture.WriteTextAsync("source.txt", "Synthetic copper spectrometer.", token);
        var ready = await fixture.Indexing.IndexAsync(source, new(), null, token);
        var document = ready.Document!;
        string path = Path.Combine(fixture.Paths.IndexesDirectory, ".locks", $"{document.DocumentId:D}.write.lock");

        await WhileChildHoldsLockAsync("lucene-write", path, async () =>
        {
            var outcome = await fixture.Indexing.IndexAsync(source, new(Force: true), null, token);
            Assert.Equal(IndexingStatus.Failed, outcome.Status);
            Assert.True(outcome.AlreadyIndexing);
            Assert.Equal(DocumentErrorCode.IndexLocked, outcome.ErrorCode);
            Assert.Equal(document, await fixture.Documents.GetAsync(document.DocumentId, token));
        }, token);
    }

    [Fact]
    public async Task ListAsync_CorruptDatabaseHeldBySecondProcess_ReportsInUseWithoutArchiving()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new IndexTestLibrary();
        const string broken = "corrupted SQLite contents";
        await File.WriteAllTextAsync(fixture.Paths.DatabasePath, broken, token);
        await WhileChildHoldsLockAsync("database-use", fixture.Paths.DatabasePath, async () =>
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

    private static async Task WhileChildHoldsLockAsync(
        string mode, string path, Func<Task> run, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "SmartFileSearch.TestLockHolder.dll"),
                mode,
                path,
            },
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The test lock process did not start.");
        var ready = child.StandardOutput.ReadLineAsync(CancellationToken.None).AsTask();
        var stdout = ReadChildOutputAsync(child.StandardOutput, ready, CancellationToken.None);
        var stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await WaitForChildAsync(ready, TimeSpan.FromSeconds(30), "acquire the lock", cancellationToken);
            if (await ready != ChildReady)
            {
                Assert.Fail(await ChildFailureAsync("The lock holder did not report readiness."));
            }

            await run();
            child.StandardInput.Close();
            await WaitForChildAsync(child.WaitForExitAsync(cancellationToken), TimeSpan.FromSeconds(10),
                "exit after stdin closed", cancellationToken);
            if (child.ExitCode != 0)
            {
                Assert.Fail(await ChildFailureAsync($"The lock holder exited with code {child.ExitCode}."));
            }
        }
        finally
        {
            await StopChildAsync(child);
        }

        async Task WaitForChildAsync(Task task, TimeSpan timeout, string action, CancellationToken waitToken)
        {
            try
            {
                await task.WaitAsync(timeout, waitToken);
            }
            catch (TimeoutException)
            {
                Assert.Fail(await ChildFailureAsync($"Timed out waiting for the lock holder to {action}."));
            }
        }

        async Task<string> ChildFailureAsync(string message)
        {
            await StopChildAsync(child);
            return $"{message}\nstdout:\n{await stdout}\nstderr:\n{await stderr}";
        }
    }

    private static async Task<string> ReadChildOutputAsync(
        StreamReader reader, Task<string?> firstLine, CancellationToken cancellationToken)
    {
        string? line = await firstLine;
        string remaining = await reader.ReadToEndAsync(cancellationToken);
        return line is null ? remaining : line + Environment.NewLine + remaining;
    }

    private static async Task StopChildAsync(Process child)
    {
        if (child.HasExited)
        {
            return;
        }

        child.StandardInput.Close();
        Task exit = child.WaitForExitAsync(CancellationToken.None);
        try
        {
            await exit.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (TimeoutException)
        {
            child.Kill();
            await exit;
        }
    }
}
