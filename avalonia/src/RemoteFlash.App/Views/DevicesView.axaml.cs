using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RemoteFlash.App.ViewModels;
using System.ComponentModel;
using System.Collections.Specialized;

namespace RemoteFlash.App.Views;

public partial class DevicesView : UserControl
{
    public DevicesView()
    {
        InitializeComponent();
        Classes.Set("phone", OperatingSystem.IsAndroid());
        DataContextChanged += (_, _) => ObserveSelection();
        AttachedToVisualTree += (_, _) => ObserveSelection();
        DetachedFromVisualTree += (_, _) => StopObserving();
        SizeChanged += (_, _) => SearchBoxHost.Width = Math.Min(320, Math.Max(180, Bounds.Width - 32));
    }

    private DevicesViewModel? _observed;
    private readonly HashSet<DeviceEntry> _observedEntries = [];

    private void StopObserving()
    {
        if (_observed != null)
        {
            _observed.DeviceEntries.CollectionChanged -= EntriesChanged;
            _observed.PropertyChanged -= ModelChanged;
        }
        foreach (var entry in _observedEntries) entry.PropertyChanged -= MarkChanged;
        _observedEntries.Clear();
        _observed = null;
    }

    private void ObserveSelection()
    {
        StopObserving();
        _observed = Vm;
        if (_observed == null) return;
        _observed.DeviceEntries.CollectionChanged += EntriesChanged;
        _observed.PropertyChanged += ModelChanged;
        SyncSelection();
    }

    private void EntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncSelection();
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DevicesViewModel.Groups)) UpdateBatchBar();
    }
    private void MarkChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceEntry.Marked)) UpdateBatchBar();
    }

    private void SyncSelection()
    {
        foreach (var entry in _observedEntries) entry.PropertyChanged -= MarkChanged;
        _observedEntries.Clear();
        if (_observed != null)
            foreach (var entry in _observed.DeviceEntries)
            {
                _observedEntries.Add(entry);
                entry.PropertyChanged += MarkChanged;
            }
        UpdateBatchBar();
    }

    private void UpdateBatchBar() => BatchBar.IsVisible = Vm?.Groups
        .Where(g => g.Expanded).SelectMany(g => g.Entries).Any(e => e.Marked) == true;

    private void List_Click(object? sender, RoutedEventArgs e) { if (Vm != null) Vm.Cards = false; }
    private void Cards_Click(object? sender, RoutedEventArgs e) { if (Vm != null) Vm.Cards = true; }

    private void CardsPanel_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is UniformGrid panel)
            panel.Columns = OperatingSystem.IsAndroid() || e.NewSize.Width < 600 ? 1 : e.NewSize.Width < 860 ? 2 : 3;
    }

    private static Button MenuAction(string label, Action action)
    {
        var button = new Button { Content = label, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left, MinHeight = OperatingSystem.IsAndroid() ? 44 : 36 };
        button.Classes.Add("ghost");
        button.Click += (_, _) => action();
        return button;
    }

    private static void ShowMenu(Button anchor, IEnumerable<(string Label, Action Action)> actions)
    {
        var flyout = new Flyout();
        var panel = new StackPanel { MinWidth = 170, Spacing = 2 };
        foreach (var (label, action) in actions)
            panel.Children.Add(MenuAction(label, () => { flyout.Hide(); action(); }));
        flyout.Content = panel;
        flyout.ShowAt(anchor);
    }

    private void ManageGroups_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || Vm is not { } vm) return;
        var actions = new List<(string, Action)>
        {
            (Strings.DeviceNewGroup, () => { vm.EditGroup(null); DeviceScroll.Offset = default; }),
            (Strings.DeviceSelectVisible, () => vm.SelectVisibleCommand.Execute(null)),
            (Strings.QuickConnect, () => vm.Main.OpenQuickConnectCommand.Execute(null))
        };
        if (vm.Main.Preferences.ShowAccountDevices)
            actions.Add((Strings.RefreshAccountDevices, () => vm.Main.Preferences.RefreshAccountDevicesCommand.Execute(null)));
        ShowMenu(button, actions);
    }

    private void GroupMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceGroup group } button || Vm is not { } vm) return;
        ShowMenu(button, new (string, Action)[]
        {
            (Strings.DeviceRenameGroup, () => { vm.EditGroup(group); DeviceScroll.Offset = default; }),
            (Strings.DeviceRemoveGroup, () => { vm.EditGroup(group, true); DeviceScroll.Offset = default; })
        });
    }

    private void DeviceMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceEntry entry } button || Vm is not { } vm) return;
        ShowMenu(button, new (string, Action)[]
        {
            (Strings.Details, () => vm.OpenDeviceDetail(entry)),
            (Strings.DeviceEdit, () => { vm.EditDevice(entry); DeviceScroll.Offset = default; }),
            (Strings.ViewOnly, () => StartMode(button, DeviceConnectMode.Watch)),
            (Strings.DeviceFilesAction, () => StartMode(button, DeviceConnectMode.Files))
        });
    }

    private DevicesViewModel? Vm => DataContext as DevicesViewModel;

    private void ToggleAddPanel_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            if (vm.AddPanelOpen) vm.AddPanelOpen = false;
            else vm.EditDevice(null);
            DeviceScroll.Offset = new Vector(0, 0);
        }
    }

    private void EditDevice_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedDevice: { } entry } vm) vm.EditDevice(entry);
        DeviceScroll.Offset = new Vector(0, 0);
    }

    private void Group_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeviceGroup group }) Vm?.ToggleGroup(group);
    }

    private void EditGroup_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        Vm?.EditGroup(button.DataContext as DeviceGroup, button.Tag is "delete");
        DeviceScroll.Offset = new Vector(0, 0);
    }

    private void CancelGroup_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.GroupEditorOpen = false;
    }

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.Main.ConnectDeviceCommand.Execute(entry);
    }

    private void Detail_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.OpenDeviceDetail(entry);
    }

    private void Watch_Click(object? sender, RoutedEventArgs e) => StartMode(sender, DeviceConnectMode.Watch);
    private void Files_Click(object? sender, RoutedEventArgs e) => StartMode(sender, DeviceConnectMode.Files);

    private void StartMode(object? sender, DeviceConnectMode mode)
    {
        if (Vm is not { } vm || Entry(sender) is not { } entry || !vm.IsCurrent(entry)) return;
        vm.SelectedDevice = entry;
        vm.Main.StartDeviceMode(mode);
    }

    private void Row_Tapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control row)
            return;
        // The row also hosts connect/share/remove buttons; only a tap on the
        // row itself opens the detail sheet.
        if (e.Source is Button || e.Source is ToggleButton || e.Source is Visual source &&
            (source.FindAncestorOfType<Button>() is not null || source.FindAncestorOfType<ToggleButton>() is not null))
            return;
        if (row.DataContext is DeviceEntry entry)
            vm.OpenDeviceDetail(entry);
    }

    private void CloseDetail_Click(object? sender, RoutedEventArgs e) => Vm?.CloseDeviceDetail();

    private void DetailConnect_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Control);

    private void DetailWatch_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Watch);

    private void DetailFiles_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Files);

    private void DetailForgetPassword_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedDevice: { } entry } vm)
            vm.ForgetEntryPasswordCommand.Execute(entry);
    }

    private void DetailDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedDevice: { } entry } vm)
            vm.DeleteEntryCommand.Execute(entry);
    }

    private static DeviceEntry? Entry(object? sender) =>
        sender is Button { DataContext: DeviceEntry entry } ? entry : null;
}
