using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace SmartFileSearch.Desktop;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        TransparencyLevelHint =
        [
            WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None
        ];
        ExtendClientAreaToDecorationsHint = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        ExtendClientAreaTitleBarHeightHint = 36;
        UpdateChrome();
    }

    internal void ConfigureShortcuts(ICommand settings, ICommand back)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, modifier), Command = settings });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Escape), Command = back });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty || change.Property == IsExtendedIntoWindowDecorationsProperty)
        {
            UpdateChrome();
        }
    }

    private void UpdateChrome()
    {
        Classes.Set("glass", ActualTransparencyLevel != WindowTransparencyLevel.None);
        Classes.Set("extended", IsExtendedIntoWindowDecorations);
    }
}
