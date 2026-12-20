using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SmartFileSearch.Desktop;

public interface ISourceLauncher
{
    Task<bool> OpenAsync(TopLevel owner, string path, CancellationToken cancellationToken);
}

internal sealed class SourceLauncher : ISourceLauncher
{
    public async Task<bool> OpenAsync(TopLevel owner, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = await owner.StorageProvider.TryGetFileFromPathAsync(path);
        cancellationToken.ThrowIfCancellationRequested();
        return file is not null && await owner.Launcher.LaunchFileAsync(file);
    }
}
