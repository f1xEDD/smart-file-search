using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartFileSearch.Infrastructure.Storage;

namespace SmartFileSearch.Application.Settings;

internal sealed class JsonSettingsStore(StoragePaths paths,
    Func<CancellationToken, Task>? beforeReplace = null) : ISettingsStore
{
    private const int SchemaVersion = 1;
    private static readonly AppSettings Defaults = new();
    private static readonly SemaphoreSlim FileAccessGate = new(1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public event EventHandler<AppSettings>? Changed;

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
    {
        await FileAccessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return ReadSettings(await ReadObjectAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not read settings at '{0}': {1}", paths.SettingsPath, exception.GetType().Name);
            return Defaults;
        }
        finally
        {
            FileAccessGate.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await FileAccessGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        AppSettings saved;
        try
        {
            JsonObject root = await ReadObjectAsync(cancellationToken).ConfigureAwait(false);
            root["schemaVersion"] = ReadSchemaVersion(root);
            root["language"] = EnumText(settings.Language);
            root["theme"] = EnumText(settings.Theme);
            root["defaultMode"] = EnumText(settings.DefaultMode);
            root["defaultSensitivity"] = EnumText(settings.DefaultSensitivity);
            root["maxResults"] = settings.MaxResults;
            root["historyEnabled"] = settings.HistoryEnabled;
            root["answersEnabled"] = settings.AnswersEnabled;
            root["cpuIndexing"] = EnumText(settings.CpuIndexing);
            root["answerLength"] = EnumText(settings.AnswerLength);
            root["answerMaxThreads"] = settings.AnswerMaxThreads;
            root["answerHeight"] = settings.AnswerHeight;
            saved = ReadSettings(root);
            root["answerHeight"] = saved.AnswerHeight;
            root["language"] = EnumText(saved.Language);
            root["theme"] = EnumText(saved.Theme);
            root["defaultMode"] = EnumText(saved.DefaultMode);
            root["defaultSensitivity"] = EnumText(saved.DefaultSensitivity);
            root["maxResults"] = saved.MaxResults;
            root["cpuIndexing"] = EnumText(saved.CpuIndexing);
            root["answerLength"] = EnumText(saved.AnswerLength);
            root["answerMaxThreads"] = saved.AnswerMaxThreads;

            Directory.CreateDirectory(paths.DataDirectory);
            string temp = paths.SettingsPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                 bufferSize: 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, root, JsonOptions, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (beforeReplace is not null)
                {
                    await beforeReplace(cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temp, paths.SettingsPath, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }

            Changed?.Invoke(this, saved);
        }
        finally
        {
            FileAccessGate.Release();
        }
    }

    private async Task<JsonObject> ReadObjectAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(paths.SettingsPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var root = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var settings = root as JsonObject ?? throw new JsonException("Settings must be a JSON object.");
            try
            {
                _ = settings.Count; // Materialize the top-level properties while malformed input can be archived.
            }
            catch (ArgumentException exception)
            {
                throw new JsonException("Settings contain duplicate field names.", exception);
            }

            return settings;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException exception)
        {
            string archive = paths.SettingsPath + FormattableString.Invariant($".corrupt-{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}");
            try
            {
                File.Move(paths.SettingsPath, archive);
                Trace.TraceWarning("Archived malformed settings as '{0}': {1}", archive, exception.GetType().Name);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not archive malformed settings at '{0}': {1}", paths.SettingsPath, moveError.GetType().Name);
            }
            return [];
        }
    }

    private static AppSettings ReadSettings(JsonObject root)
    {
        _ = ReadSchemaVersion(root);
        return new AppSettings(
            ReadEnum(root, "language", Defaults.Language),
            ReadEnum(root, "theme", Defaults.Theme),
            ReadEnum(root, "defaultMode", Defaults.DefaultMode),
            ReadEnum(root, "defaultSensitivity", Defaults.DefaultSensitivity),
            ReadValue(root, "maxResults", Defaults.MaxResults, value => value is >= 1 and <= 100),
            ReadValue(root, "historyEnabled", Defaults.HistoryEnabled, static _ => true),
            ReadValue(root, "answersEnabled", Defaults.AnswersEnabled, static _ => true),
            ReadValue(root, "answerMaxThreads", Defaults.AnswerMaxThreads, value => value is >= 0 and <= 256),
            ReadEnum(root, "answerLength", Defaults.AnswerLength),
            ReadEnum(root, "cpuIndexing", Defaults.CpuIndexing),
            ReadValue(root, "answerHeight", Defaults.AnswerHeight, value => value >= 80));
    }

    private static int ReadSchemaVersion(JsonObject root) =>
        ReadValue(root, "schemaVersion", SchemaVersion, version => version >= SchemaVersion);

    private static T ReadEnum<T>(JsonObject root, string name, T fallback) where T : struct, Enum
    {
        string text = ReadValue(root, name, EnumText(fallback),
            value => Enum.GetNames<T>().Any(candidate => EnumText(candidate).Equals(value, StringComparison.Ordinal)));
        return Enum.Parse<T>(text, ignoreCase: true);
    }

    private static T ReadValue<T>(JsonObject root, string name, T fallback, Func<T, bool> isValid)
    {
        if (!root.TryGetPropertyValue(name, out JsonNode? node))
        {
            return fallback;
        }

        if (node is JsonValue value && value.TryGetValue(out T? result) && result is not null && isValid(result))
        {
            return result;
        }

        Trace.TraceWarning("Invalid settings field '{0}'. Using its default value.", name);
        return fallback;
    }

    private static string EnumText<T>(T value) => value?.ToString()?.ToLowerInvariant() ?? "";
}
