using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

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

    internal void Connect(MainWindowViewModel viewModel)
    {
        viewModel.AttachPickerOwner(this);
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, modifier), Command = viewModel.OpenSettingsCommand });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.O, modifier), Command = viewModel.ChooseFileCommand });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Escape), Command = viewModel.EscapeCommand });

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => viewModel.IsDraggingFiles = false);
        AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            viewModel.IsDraggingFiles = false;
            if (viewModel.IsReady && !viewModel.HasDocumentConfirmation && args.DataTransfer.TryGetFiles() is { } items)
            {
                var paths = items.Select(item => item is IStorageFile file ? file.TryGetLocalPath() : null).ToArray();
                viewModel.OpenDroppedFilesCommand.Execute(paths);
                args.Handled = true;
            }
        });

        IInputElement? previousFocus = null;
        var documentList = this.FindControl<ListBox>("DocumentList")!;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.SelectedDocument))
            {
                // The selection model resets when the indexing row is replaced by its registry row.
                Dispatcher.UIThread.Post(() => documentList.SetCurrentValue(ListBox.SelectedItemProperty, viewModel.SelectedDocument));
            }

            if (args.PropertyName == nameof(viewModel.HasDocumentConfirmation))
            {
                if (viewModel.HasDocumentConfirmation)
                {
                    previousFocus ??= FocusManager?.GetFocusedElement();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (viewModel.HasDocumentConfirmation)
                        {
                            this.FindControl<Button>("RejectDocumentConfirmation")?.Focus(NavigationMethod.Tab);
                        }
                    });
                }
                else
                {
                    var restore = previousFocus;
                    previousFocus = null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!viewModel.HasDocumentConfirmation)
                        {
                            restore?.Focus(NavigationMethod.Tab);
                        }
                    });
                }
            }
        };

        void OnDragOver(object? sender, DragEventArgs args)
        {
            bool valid = viewModel.IsReady && !viewModel.HasDocumentConfirmation &&
                args.DataTransfer.Formats.Contains(DataFormat.File);
            viewModel.IsDraggingFiles = valid;
            args.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        }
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
