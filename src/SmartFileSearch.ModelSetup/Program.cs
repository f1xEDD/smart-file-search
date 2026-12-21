using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Themes.Fluent;

namespace SmartFileSearch.ModelSetup;

internal static class Program
{
    internal static string Folder { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartFileSearch", "models");
    internal static bool Verify { get; private set; }

    internal static string Text(string ru, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool AttachConsole(uint processId);

    internal static Mutex OpenInstance(out bool created) =>
        new(false, "SmartFileSearch.ModelSetup", new NamedWaitHandleOptions
        {
            CurrentUserOnly = true, CurrentSessionOnly = false
        }, out created);

    private static bool AlreadyRunning { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && (args.Contains("--console") || args.Contains("--verify")))
            AttachConsole(uint.MaxValue); // ATTACH_PARENT_PROCESS
        bool console = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--console": console = true; break;
                case "--verify": Verify = true; break;
                case "--target" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) &&
                    !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    Folder = args[++i];
                    break;
                default:
                    Console.Error.WriteLine("SmartFileSearch.ModelSetup [--console] [--verify] [--target <dir>]");
                    return 2;
            }
        }
        using var instance = OpenInstance(out bool created);
        AlreadyRunning = !created;
        if (!created) instance.Dispose();
        if (!console && !Verify)
            return AppBuilder.Configure<SetupApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);

        using var source = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; source.Cancel(); };
        return RunAsync(new ConsoleProgress(), Console.WriteLine, source.Token).GetAwaiter().GetResult();
    }

    private sealed class ConsoleProgress : IProgress<double>
    {
        private int last = -1;
        public void Report(double value)
        {
            if (last == (int)value) return;
            last = (int)value;
            Console.WriteLine($"{last}%");
        }
    }

    internal static async Task<int> RunAsync(IProgress<double> progress, Action<string> status, CancellationToken token)
    {
        try
        {
            if (AlreadyRunning)
            {
                status(Text("Установка моделей уже выполняется", "Model installation is already running"));
                return 3;
            }
            string target = Path.GetFullPath(Folder);
            if (OperatingSystem.IsWindows() && target.StartsWith(@"\\", StringComparison.Ordinal))
            {
                status(Text("Укажите локальную папку. UNC-пути не поддерживаются.",
                    "Choose a local folder. UNC paths are unsupported."));
                return 2;
            }
            status(Text("Проверка моделей…", "Checking models…"));
            using var installer = new Installer(Installer.Allowed, path => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
            await installer.RunAsync(Model.ReadManifest(), target, Verify, progress, token);
            status(Text("Модели готовы. Перезапустите приложение.", "Models ready. Restart the application."));
            return 0;
        }
        catch (Exception ex)
        {
            status(ex switch
            {
                OperationCanceledException when token.IsCancellationRequested => Text("Отменено.", "Cancelled."),
                DiskSpaceException => Text("Недостаточно места на диске.", "Not enough disk space."),
                InvalidDataException => Text("Модель отсутствует или не прошла проверку.", "Model missing or failed verification."),
                RejectedRangeException => Text("Сервер отклонил диапазон.", "Server rejected the byte range."),
                RedirectDeniedException => Text("Переход запрещён.", "Redirect denied."),
                _ => Text("Проверьте подключение и доступ к папке.", "Check the connection and folder permissions.")
            });
            return 1;
        }
    }
}

internal sealed class SetupApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var label = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            var bar = new ProgressBar { Height = 12, IsIndeterminate = true };
            var button = new Button { Content = Program.Text("Отмена", "Cancel"), HorizontalAlignment = HorizontalAlignment.Right };
            var window = new Window
            {
                Title = Program.Text("Установка моделей", "Install models"),
                Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
                Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = { label, bar, button } }
            };
            desktop.MainWindow = window;
            var source = new CancellationTokenSource();
            bool done = false;
            button.Click += (_, _) => window.Close();
            window.Closing += (_, e) =>
            {
                if (done) return;
                e.Cancel = true;
                button.IsEnabled = false;
                source.Cancel();
            };
            window.Opened += async (_, _) =>
            {
                var progress = new Progress<double>(value =>
                {
                    if (done) return;
                    bar.IsIndeterminate = false;
                    bar.Value = value;
                    label.Text = Program.Text("Установка моделей", "Installing models") + $" — {value:F1}%";
                });
                label.Text = Program.Text("Проверка моделей…", "Checking models…");
                string finalStatus = string.Empty;
                int code = await Task.Run(() => Program.RunAsync(progress,
                    message => finalStatus = message, source.Token));
                label.Text = finalStatus;
                done = true;
                bar.IsIndeterminate = false;
                bar.Value = code == 0 ? 100 : bar.Value;
                button.Content = Program.Text("Закрыть", "Close");
                desktop.Exit += (_, e) => e.ApplicationExitCode = code;
                if (source.IsCancellationRequested) window.Close();
                source.Dispose();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
