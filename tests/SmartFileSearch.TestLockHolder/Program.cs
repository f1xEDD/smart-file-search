if (args is not [var mode, var path])
{
    Console.Error.WriteLine("Usage: SmartFileSearch.TestLockHolder <lucene-write|database-use> <path>");
    return 1;
}

switch (mode)
{
    case "lucene-write":
        using (File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await SignalAndWaitForEndOfInputAsync();
        }

        break;
    case "database-use":
        using (var database = OpenDatabaseLock(path))
        {
            if (OperatingSystem.IsLinux())
            {
                // A SQLite writer holds this reserved byte. Use the same POSIX lock on the corrupt fixture.
                database.Lock(0x40000001, 1);
            }

            await SignalAndWaitForEndOfInputAsync();
        }

        break;
    default:
        Console.Error.WriteLine($"Unknown lock mode '{mode}'.");
        return 1;
}

return 0;

static FileStream OpenDatabaseLock(string path)
{
    if (OperatingSystem.IsWindows())
    {
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    if (OperatingSystem.IsLinux())
    {
        return File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    return File.Open(path + ".use.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
}

static async Task SignalAndWaitForEndOfInputAsync()
{
    await Console.Out.WriteLineAsync("SmartFileSearch test lock acquired");
    await Console.Out.FlushAsync();
    await Console.In.ReadToEndAsync();
}
