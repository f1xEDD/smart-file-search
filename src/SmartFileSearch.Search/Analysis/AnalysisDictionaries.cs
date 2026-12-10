using Lucene.Net.Analysis.Hunspell;

namespace SmartFileSearch.Search.Analysis;

public static class AnalysisDictionaries
{
    private static readonly object RussianLock = new();
    private static readonly object EnglishLock = new();
    private static Dictionary? _russian;
    private static Dictionary? _english;

    /// <summary>Loads morphology dictionaries and stop words on the calling thread.</summary>
    public static void Preload()
    {
        GetHunspell(TokenLanguage.Russian);
        GetHunspell(TokenLanguage.English);
        StopWords.Preload();
    }

    internal static Dictionary GetHunspell(TokenLanguage language)
    {
        if (language == TokenLanguage.Russian)
        {
            lock (RussianLock)
            {
                return _russian ??= Load("ru_RU");
            }
        }

        lock (EnglishLock)
        {
            return _english ??= Load("en_US");
        }
    }

    internal static FileStream OpenDictionaryFile(string path)
    {
        try
        {
            return File.OpenRead(path);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException($"Analysis dictionary file not found: '{path}'.", path, exception);
        }
    }

    private static Dictionary Load(string locale)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "dictionaries", "hunspell", locale);
        using FileStream affixes = OpenDictionaryFile(Path.Combine(directory, locale + ".aff"));
        using FileStream words = OpenDictionaryFile(Path.Combine(directory, locale + ".dic"));
        // Lucene.NET beta00018 uses its default temp directory and deletes dictionary scratch files on close.
        return new Dictionary(affixes, [words], ignoreCase: true);
    }
}
