using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace SmartFileSearch.ModelSetup.Tests;

[Trait("AC", "AC-13'")]
public sealed class InstallerTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private static readonly byte[] Data = "synthetic"u8.ToArray();
    private readonly Model model;
    private readonly Installer installer;
    private string FileName => Path.Combine(folder, model.Name);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public InstallerTests()
    {
        listener.Start();
        var url = new Uri($"http://{listener.LocalEndpoint}/model");
        model = new("test.gguf", Data.Length, Convert.ToHexStringLower(SHA256.HashData(Data)), url);
        installer = new(uri => uri == url, _ => long.MaxValue);
    }

    public void Dispose()
    {
        installer.Dispose();
        listener.Dispose();
        Directory.Delete(folder, true);
    }

    private Task InstallAsync() => installer.RunAsync([model], folder, false, new Progress<double>(), Token);

    private async Task<string> ReplyAsync(string headers, string body = "")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream);
        var request = new StringBuilder();
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line) request.AppendLine(line);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {headers}\r\nConnection: close\r\n\r\n{body}"), timeout.Token);
        return request.ToString();
    }

    [Theory]
    [InlineData("416 Range Not Satisfiable")]
    [InlineData("206 Partial Content\r\nContent-Range: bytes 2-8/9")]
    public async Task Install_RejectedResume_RestartsWithoutRange(string response)
    {
        await File.WriteAllTextAsync(FileName + ".partial", "bad", Token);
        var task = InstallAsync();
        Assert.Contains("Range: bytes=3-", await ReplyAsync(response), StringComparison.Ordinal);
        string retry = await ReplyAsync("200 OK\r\nContent-Length: 9", "synthetic");
        Assert.DoesNotContain("Range:", retry, StringComparison.OrdinalIgnoreCase);
        await task;
        Assert.Equal(Data, await File.ReadAllBytesAsync(FileName, Token));
        Assert.False(File.Exists(FileName + ".partial"));
    }

    [Fact]
    public async Task Install_RepeatedRejectedRange_StopsAfterOneRestart()
    {
        await File.WriteAllTextAsync(FileName + ".partial", "bad", Token);
        var task = InstallAsync();
        await ReplyAsync("416 Range Not Satisfiable");
        await ReplyAsync("416 Range Not Satisfiable");
        await Assert.ThrowsAsync<RejectedRangeException>(() => task);
        Assert.False(File.Exists(FileName + ".partial"));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Main_SecondProcess_ReportsRunningAndReturnsThree()
    {
        using var instance = Program.OpenInstance(out bool created);
        Assert.True(created);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Installer).Assembly.Location, "--verify", "--target", folder },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        })!;
        await process.WaitForExitAsync(Token);
        Assert.Equal(3, process.ExitCode);
        Assert.Equal(Program.Text("Установка моделей уже выполняется", "Model installation is already running"),
            (await process.StandardOutput.ReadToEndAsync(Token)).Trim());
    }

    [Fact]
    public async Task Install_InterruptedTransfer_ResumesAndSkipsVerifiedFile()
    {
        var task = InstallAsync();
        string first = await ReplyAsync("200 OK\r\nContent-Length: 9", "syn");
        Assert.Contains("User-Agent: SmartFileSearch-ModelSetup/1.0", first, StringComparison.Ordinal);
        string second = await ReplyAsync("206 Partial Content\r\nContent-Range: bytes 3-8/9\r\nContent-Length: 6", "thetic");
        Assert.Contains("Range: bytes=3-", second, StringComparison.Ordinal);
        await task;
        Assert.Equal(Data, await File.ReadAllBytesAsync(FileName, Token));
        Assert.False(File.Exists(FileName + ".partial"));
        listener.Stop();
        await InstallAsync();
        await installer.RunAsync([model], folder, true, new Progress<double>(), Token);
    }

    [Fact]
    public async Task Install_ServerIgnoresRange_ReplacesPartial()
    {
        await File.WriteAllTextAsync(FileName + ".partial", "bad", Token);
        var task = InstallAsync();
        await ReplyAsync("200 OK\r\nContent-Length: 9", "synthetic");
        await task;
        Assert.Equal(Data, await File.ReadAllBytesAsync(FileName, Token));
    }

    [Fact]
    public async Task Install_WrongHash_RetriesThreeTimesAndPreservesOriginal()
    {
        await File.WriteAllTextAsync(FileName, "old", Token);
        var task = InstallAsync();
        for (int i = 0; i < 3; i++) await ReplyAsync("200 OK\r\nContent-Length: 9", "incorrect");
        await Assert.ThrowsAsync<InvalidDataException>(() => task);
        Assert.Equal("old", await File.ReadAllTextAsync(FileName, Token));
        Assert.False(File.Exists(FileName + ".partial"));
    }

    [Theory]
    [InlineData("https://forbidden.invalid/", 1)]
    [InlineData("/model", 6)]
    public async Task Install_ForbiddenRedirectOrLoop_StopsBeforeNextRequest(string location, int count)
    {
        var task = InstallAsync();
        for (int i = 0; i < count; i++) await ReplyAsync($"302 Found\r\nLocation: {location}");
        await Assert.ThrowsAsync<RedirectDeniedException>(() => task);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Install_HttpOrLowSpaceOrVerifyMissing_DoesNotRequest()
    {
        using var strict = new Installer(Installer.Allowed, _ => long.MaxValue);
        using var full = new Installer(_ => true, _ => 0);
        await Assert.ThrowsAsync<RedirectDeniedException>(() => strict.RunAsync([model], folder, false, new Progress<double>(), Token));
        await Assert.ThrowsAsync<DiskSpaceException>(() => full.RunAsync([model], folder, false, new Progress<double>(), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => installer.RunAsync([model], folder, true, new Progress<double>(), Token));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Install_CancelWhileWaiting_DoesNotPublish()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var task = installer.RunAsync([model], folder, false, new Progress<double>(), source.Token);
        using var socket = await listener.AcceptTcpClientAsync(Token);
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(File.Exists(FileName));
    }

    [Fact]
    public void Manifest_PinnedModels_OnlyApprovedHttpsHosts()
    {
        var models = Model.ReadManifest();
        Assert.Equal(["Qwen3.5-4B-Q4_K_M.gguf", "Qwen3-Embedding-0.6B-Q8_0.gguf"], models.Select(m => m.Name));
        Assert.Equal([3032091584L, 639150592L], models.Select(m => m.Size));
        Assert.All(models, m =>
        {
            Assert.True(Installer.Allowed(m.Url));
            Assert.Matches("/resolve/[a-f0-9]{40}/", m.Url.AbsolutePath);
            Assert.Equal(32, Convert.FromHexString(m.Hash).Length);
        });
        Assert.True(Installer.Allowed(new Uri("https://cdn.hf.co/")));
        Assert.False(Installer.Allowed(new Uri("http://huggingface.co/")));
        Assert.False(Installer.Allowed(new Uri("https://evilhf.co/")));
        Assert.False(Installer.Allowed(new Uri("https://huggingface.co.invalid/")));
    }
}
