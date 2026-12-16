using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class MainView : UserControl
{
    private MainViewModel? _vm;
    private Window? _window;
    private SessionViewModel? _tabDragSession;
    private Point _tabDragStart;
    private bool _tabDragging;

    public MainView()
    {
        InitializeComponent();
        // Dropping a detached session's drag anywhere on the main window docks
        // it; the tab strip is just the most obvious target.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, SessionDrag_DragOver);
        AddHandler(DragDrop.DropEvent, SessionDrag_Drop);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is { } previous)
        {
            previous.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is { } current)
        {
            current.PropertyChanged += OnViewModelPropertyChanged;
        }
        ApplyWindowChrome();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null)
            _window.PropertyChanged += OnMainWindowPropertyChanged;
        ApplyWindowChrome();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_window is not null)
            _window.PropertyChanged -= OnMainWindowPropertyChanged;
        _window = null;
    }

    private void ApplyWindowChrome() => UpdateWindowChromeVisibility();

    private void OnMainWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
            UpdateWindowChromeVisibility();
    }

    private void UpdateWindowChromeVisibility()
    {
        var desktopWindow = _window is not null && !OperatingSystem.IsAndroid();
        var fullScreen = _window?.WindowState == WindowState.FullScreen;
        var maximized = _window?.WindowState == WindowState.Maximized;
        TitleBarContainer.IsVisible = !desktopWindow || !fullScreen;
        CaptionButtons.IsVisible = desktopWindow && !fullScreen;
        MaximizeIcon.IsVisible = !maximized;
        RestoreIcon.IsVisible = maximized;
        var maximizeText = maximized ? Strings.Restore : Strings.Maximize;
        ToolTip.SetTip(CaptionMaximizeButton, maximizeText);
        AutomationProperties.SetName(CaptionMaximizeButton, maximizeText);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveSession))
        {
            ApplyWindowChrome();
            return;
        }
        if (e.PropertyName != nameof(MainViewModel.SheetVisible) || _vm is not { SheetVisible: true })
            return;
        // Focus the field the sheet asks for, once it has been laid out.
        var sheet = _vm;
        Dispatcher.UIThread.Post(() =>
        {
            if (sheet is not { SheetVisible: true })
                return;
            if (sheet.SheetIsConnect)
                SheetPassword.Focus();
            else if (sheet.SheetIsQuick)
                SheetQuickPassword.Focus();
        }, DispatcherPriority.Input);
    }

    private void CaptionMinimize_Click(object? sender, RoutedEventArgs e)
    {
        if (_window is not null)
            _window.WindowState = WindowState.Minimized;
        e.Handled = true;
    }

    private void CaptionMaximize_Click(object? sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.WindowState = _window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
        e.Handled = true;
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        _window?.Close();
        e.Handled = true;
    }

    private void SessionTab_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: SessionViewModel session } tab || _vm is not { } vm)
            return;
        var kind = e.GetCurrentPoint(tab).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.MiddleButtonPressed)
        {
            vm.ConfirmDisconnect(session);
        }
        else if (kind == PointerUpdateKind.LeftButtonPressed)
        {
            vm.ActivateSession(session);
            // Press-and-drag tears the session off into its own window, like
            // dragging a browser tab out of the strip. Presses on the close
            // button keep their normal click behaviour (no capture).
            if (e.Source is Visual source && source.FindAncestorOfType<Button>() is null)
            {
                _tabDragSession = session;
                _tabDragStart = e.GetPosition(null);
                _tabDragging = false;
                e.Pointer.Capture(tab);
            }
        }
        else if (kind == PointerUpdateKind.RightButtonPressed)
        {
            ShowSessionTabMenu(tab, session);
        }
        e.Handled = true;
    }

    private void SessionTab_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tabDragSession is not { } session)
            return;
        var position = e.GetPosition(null);
        if (_tabDragging ||
            (Math.Abs(position.X - _tabDragStart.X) <= 10 && Math.Abs(position.Y - _tabDragStart.Y) <= 10))
            return;
        _tabDragging = true;
        _tabDragSession = null;
        e.Pointer.Capture(null);
        _vm?.DetachSession(session);
    }

    private void SessionTab_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _tabDragSession = null;
        _tabDragging = false;
        if (e.Pointer.Captured == sender as Control)
            e.Pointer.Capture(null);
    }

    private void ShowSessionTabMenu(Control placement, SessionViewModel session)
    {
        if (_vm is not { } vm)
            return;
        var menu = new ContextMenu();
        var windowItem = new MenuItem
        {
            Header = session.IsDetached ? Strings.DockWindow : Strings.DetachWindow,
        };
        windowItem.Click += (_, _) =>
        {
            if (session.IsDetached)
                vm.DockSession(session);
            else
                vm.DetachSession(session);
        };
        menu.Items.Add(windowItem);
        menu.Items.Add(new Separator());
        var disconnect = new MenuItem { Header = Strings.Disconnect };
        disconnect.Click += (_, _) => vm.ConfirmDisconnect(session);
        menu.Items.Add(disconnect);
        menu.Open(placement);
    }

    private void SessionDrag_DragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(SessionViewModel.DockDragFormat))
            e.DragEffects = DragDropEffects.Move;
    }

    private void SessionDrag_Drop(object? sender, DragEventArgs e)
    {
        if (_vm is null || !e.DataTransfer.Contains(SessionViewModel.DockDragFormat))
            return;
        e.Handled = true;
        if (e.DataTransfer.TryGetValue(SessionViewModel.DockDragFormat) is { } session)
            _vm.DockSession(session);
    }

    private void SessionTabClose_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SessionViewModel session })
            _vm?.ConfirmDisconnect(session);
        e.Handled = true;
    }

    private void SheetInput_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        _vm?.SheetPrimaryCommand.Execute(null);
        e.Handled = true;
    }

    private async void PasteShareLink_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null || _vm is not { } vm)
            return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            vm.SheetError = Strings.NoTextOnTheLocalClipboard;
            return;
        }
        if (!vm.ApplyShareLink(text))
            vm.SheetError = Strings.ClipboardLinkInvalid;
    }

    private async void ScanQrCode_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm)
            return;
        byte[]? image;
        try
        {
            image = await QrCodeScanner.PickImageAsync(TopLevel.GetTopLevel(this));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            vm.SheetError = Strings.QrCodeNoResult;
            return;
        }
        if (image is null)
            return;
        string? text = QrCodeScanner.Decode(image);
        if (string.IsNullOrWhiteSpace(text))
        {
            vm.SheetError = Strings.QrCodeNoResult;
            return;
        }
        if (!vm.ApplyIncomingLink(text))
            vm.SheetError = Strings.QrCodeInvalidLink;
    }
}
