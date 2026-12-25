using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Windows.Input;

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
        viewModel.AttachWindow(this);
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, modifier), Command = viewModel.OpenSettingsCommand });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.O, modifier), Command = viewModel.ChooseFileCommand });
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Escape), Command = viewModel.EscapeCommand });
        var searchToolbar = this.FindControl<SearchToolbar>("DocumentSearchToolbar")!;
        var results = this.FindControl<DocumentView>("DocumentPage")!.ResultsView;
        AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => viewModel.IsDraggingFiles = false);
        AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            viewModel.IsDraggingFiles = false;
            if (viewModel.CanChooseFiles && !viewModel.HasDocumentConfirmation && args.DataTransfer.TryGetFiles() is { } items)
            {
                var dropped = items.ToArray();
                var paths = dropped.Select(item => item is IStorageFile || dropped.Length > 1 ? item.TryGetLocalPath() : null).ToArray();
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

            if (args.PropertyName == nameof(viewModel.SelectedResult) && viewModel.SelectedResult is { } result)
            {
                results.KeepResultVisible(result);
            }

            if (args.PropertyName == nameof(viewModel.PreviewLocation))
            {
                results.AlignPreviewToTop();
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

        void OnSearchKeyDown(object? sender, KeyEventArgs args)
        {
            if (!viewModel.ShowDocument || viewModel.HasDocumentConfirmation)
            {
                return;
            }

            if (args.Key == Key.F3 && args.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift &&
                viewModel.SourcePreview is not null)
            {
                results.MoveMatch(args.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
                args.Handled = true;
            }
            else if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None &&
                viewModel.EscapeCommand.CanExecute(null))
            {
                viewModel.EscapeCommand.Execute(null);
                args.Handled = true;
            }
            else if (args.KeyModifiers == KeyModifiers.Alt && FocusManager?.GetFocusedElement() is not TextBox)
            {
                args.Handled = ExecuteShortcut(args.Key switch
                {
                    Key.Left => viewModel.StepPreviousCommand,
                    Key.Right => viewModel.StepNextCommand,
                    _ => null
                });
            }
            else if (args.KeyModifiers == (modifier | KeyModifiers.Shift))
            {
                args.Handled = ExecuteShortcut(args.Key switch
                {
                    Key.C => viewModel.CopyPreviewCommand,
                    Key.O => viewModel.OpenSourceCommand,
                    _ => null
                });
            }
            else if (args.KeyModifiers == modifier)
            {
                switch (args.Key)
                {
                    case Key.F when viewModel.CanSearch:
                        args.Handled = searchToolbar.FocusSearch();
                        break;
                    case Key.M when viewModel.CanSearch:
                        viewModel.ToggleSearchMode();
                        args.Handled = true;
                        break;
                    case Key.E when viewModel.SelectedResult is { } result:
                        viewModel.ToggleExplanationCommand.Execute(result);
                        results.KeepResultVisible(result);
                        args.Handled = true;
                        break;
                }
            }
            else if (args.KeyModifiers == KeyModifiers.None && searchToolbar.HasSearchFocus && args.Key == Key.Enter)
            {
                viewModel.SubmitQuery();
                args.Handled = true;
            }
            else if (args.KeyModifiers == KeyModifiers.None && args.Key is Key.Down or Key.Up && viewModel.HasResults &&
                     (searchToolbar.HasSearchFocus || results.ResultsList.IsKeyboardFocusWithin))
            {
                viewModel.MoveResult(args.Key == Key.Down ? 1 : -1);
                args.Handled = true;
            }
        }

        static bool ExecuteShortcut(ICommand? command)
        {
            if (command?.CanExecute(null) != true)
            {
                return false;
            }

            command.Execute(null);
            return true;
        }

        void OnDragOver(object? sender, DragEventArgs args)
        {
            bool valid = viewModel.CanChooseFiles && !viewModel.HasDocumentConfirmation &&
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
