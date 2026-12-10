namespace SmartFileSearch.Search.Indexing;

/// <summary>Serializes reader and publication operations for one path within the process.</summary>
internal static class IndexPathLocks
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, PathLock> Paths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static async ValueTask<IDisposable> EnterAsync(string path, CancellationToken cancellationToken)
    {
        PathLock pathLock;
        lock (Gate)
        {
            if (!Paths.TryGetValue(path, out pathLock!))
            {
                Paths.Add(path, pathLock = new PathLock(path));
            }

            pathLock.Users++;
        }

        try
        {
            await pathLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return pathLock;
        }
        catch
        {
            RemoveUser(pathLock);
            throw;
        }
    }

    private static void RemoveUser(PathLock pathLock)
    {
        lock (Gate)
        {
            if (--pathLock.Users == 0)
            {
                Paths.Remove(pathLock.Path);
                pathLock.Semaphore.Dispose();
            }
        }
    }

    private sealed class PathLock(string path) : IDisposable
    {
        public string Path { get; } = path;
        public SemaphoreSlim Semaphore { get; } = new(1);
        public int Users { get; set; }

        public void Dispose()
        {
            Semaphore.Release();
            RemoveUser(this);
        }
    }
}
