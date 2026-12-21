using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace SmartFileSearch.ModelSetup;

internal sealed record Model(string Name, long Size, string Hash, Uri Url)
{
    internal static Model[] ReadManifest()
    {
        using var stream = typeof(Model).Assembly.GetManifestResourceStream("SmartFileSearch.ModelSetup.models.json");
        return JsonSerializer.Deserialize<Model[]>(stream!)!;
    }
}

internal sealed class Installer(Func<Uri, bool> allowed, Func<string, long> freeSpace) : IDisposable
{
    private readonly HttpClient _client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    });

    internal static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost == "huggingface.co" || uri.IdnHost.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase));

    public void Dispose() => _client.Dispose();

    internal async Task RunAsync(Model[] models, string folder, bool verify, IProgress<double> progress,
        CancellationToken token)
    {
        long total = models.Sum(m => m.Size);
        long complete = 0;
        List<Model> pending = [];
        foreach (var model in models)
        {
            token.ThrowIfCancellationRequested();
            if (await ValidAsync(model, Path.Combine(folder, model.Name), token))
            {
                complete += model.Size;
                progress.Report(100d * complete / total);
            }
            else
            {
                pending.Add(model);
            }
        }

        if (pending.Count == 0) return;
        if (verify) throw new InvalidDataException();
        Directory.CreateDirectory(folder);
        long needed = pending.Sum(m => m.Size - Offset(Path.Combine(folder, m.Name + ".partial"), m.Size));
        if (freeSpace(folder) < needed + 256L * 1024 * 1024) throw new DiskSpaceException();

        foreach (var model in pending)
        {
            string file = Path.Combine(folder, model.Name);
            string part = file + ".partial";
            bool restarted = false;
            for (int attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    long start = Offset(part, model.Size);
                    if (start < model.Size)
                    {
                        await DownloadAsync(model, part, start, n => progress.Report(100d * (complete + n) / total), token);
                    }
                    if (!await ValidAsync(model, part, token))
                    {
                        File.Delete(part);
                        throw new InvalidDataException();
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(part, file, overwrite: true);
                    complete += model.Size;
                    progress.Report(100d * complete / total);
                    break;
                }
                catch (RejectedRangeException) when (!restarted && attempt < 3)
                {
                    File.Delete(part);
                    restarted = true;
                }
                catch (Exception ex) when (attempt < 3 && !token.IsCancellationRequested &&
                    ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), token);
                }
            }
        }
    }

    private static long Offset(string path, long size)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null) throw new UnauthorizedAccessException();
        return info.Exists && info.Length <= size ? info.Length : 0;
    }

    private static async Task<bool> ValidAsync(Model model, string path, CancellationToken token)
    {
        if (Offset(path, model.Size) != model.Size) return false;
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, token);
        return Convert.ToHexStringLower(hash) == model.Hash;
    }

    private async Task DownloadAsync(Model model, string part, long start, Action<long> report, CancellationToken token)
    {
        Uri url = model.Url;
        for (int redirects = 0; redirects <= 5 && allowed(url); redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("SmartFileSearch-ModelSetup/1.0");
            if (start > 0) request.Headers.Range = new RangeHeaderValue(start, null);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                url = new Uri(url, location);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                throw new RejectedRangeException();
            response.EnsureSuccessStatusCode();
            if (response.StatusCode == HttpStatusCode.OK) start = 0;
            else if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                range.From != start || range.Length != model.Size || range.To != model.Size - 1)
            {
                throw new RejectedRangeException();
            }

            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(part, start == 0 ? FileMode.Create : FileMode.Append,
                FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            byte[] buffer = new byte[131072];
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                int count = await input.ReadAsync(buffer, timeout.Token);
                if (count == 0) break;
                if (count > model.Size - start) throw new InvalidDataException();
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                start += count;
                report(start);
            }
            if (start != model.Size) throw new EndOfStreamException();
            return;
        }
        throw new RedirectDeniedException();
    }
}

internal sealed class RejectedRangeException : Exception;
internal sealed class RedirectDeniedException : Exception;
internal sealed class DiskSpaceException : IOException;
