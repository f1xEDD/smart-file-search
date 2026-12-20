using System.Runtime.InteropServices;

namespace SmartFileSearch.Answers;

internal static partial class PhysicalCores
{
    private static readonly Lazy<int> Defaults = new(() =>
        Math.Max(1, Math.Min(ReadCount(), Environment.ProcessorCount) / 2));

    public static int DefaultThreads => Defaults.Value;

    private static int ReadCount()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ReadWindowsCount();
            }

            if (OperatingSystem.IsMacOS())
            {
                nuint size = sizeof(int);
                if (Sysctl("hw.physicalcpu", out int count, ref size, IntPtr.Zero, 0) == 0 && count > 0)
                {
                    return count;
                }
            }

            if (OperatingSystem.IsLinux())
            {
                const string cpus = "/sys/devices/system/cpu";
                int count = Directory.EnumerateDirectories(cpus, "cpu*")
                    .Where(path => int.TryParse(Path.GetFileName(path).AsSpan(3), out _))
                    .Select(path => Path.Combine(path, "topology", "thread_siblings_list"))
                    .Where(File.Exists)
                    .Select(File.ReadAllText)
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                if (count > 0)
                {
                    return count;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            // Some environments do not expose physical topology.
        }

        return Environment.ProcessorCount;
    }

    private static int ReadWindowsCount()
    {
        const int relationProcessorCore = 0;
        uint bytes = 0;
        _ = GetLogicalProcessorInformationEx(relationProcessorCore, IntPtr.Zero, ref bytes);
        if (bytes == 0)
        {
            return Environment.ProcessorCount;
        }

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref bytes) == 0)
            {
                return Environment.ProcessorCount;
            }

            int count = 0;
            for (int offset = 0; offset + 8 <= bytes;)
            {
                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX starts with Relationship and Size.
                int size = Marshal.ReadInt32(buffer, offset + 4);
                if (size < 8 || size > bytes - offset)
                {
                    return Environment.ProcessorCount;
                }

                count++;
                offset += size;
            }

            return Math.Max(1, count);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint bytes);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Sysctl(string name, out int value, ref nuint size, IntPtr newValue, nuint newSize);
}
