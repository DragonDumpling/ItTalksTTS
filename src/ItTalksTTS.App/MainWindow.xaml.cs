using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using ItTalksTTS.App.Services;
using ItTalksTTS.App.ViewModels;
using ItTalksTTS.Core.Models;

namespace ItTalksTTS.App;

public partial class MainWindow : Window
{
    private bool _tabSoundReady;
    private bool _engineComboReady;
    private bool _preprocessUiReady;

    static MainWindow()
    {
        EventManager.RegisterClassHandler(
            typeof(MainWindow),
            ButtonBase.ClickEvent,
            new RoutedEventHandler(OnRegisteredButtonClick),
            handledEventsToo: true);
    }

    private static void OnRegisteredButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is MainWindow w)
            w.HandleGlobalButtonClick(e);
    }

    public MainWindow()
    {
        InitializeComponent();
        var vm = new MainViewModel(this, App.Services);
        DataContext = vm;
        vm.RequestPasteTab += () => SelectTab(2);
        vm.RequestQueueTab += () => SelectTab(1);
        BindingOperations.EnableCollectionSynchronization(App.Services.Queue.Items, App.Services.Queue.SyncRoot);
        BindingOperations.EnableCollectionSynchronization(App.Services.Log.Lines, App.Services.Log.SyncRoot);
    }

    public MainViewModel Vm => (MainViewModel)DataContext;

    /// <summary>
    /// Switch tabs after the current click finishes. Selecting a tab while the
    /// clicked control inside the old tab still holds focus is undone by WPF
    /// as soon as mouse capture is released.
    /// </summary>
    private void SelectTab(int index)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded || index < 0 || index >= RootTabs.Items.Count)
                return;
            RootTabs.SelectedIndex = index;
            if (RootTabs.ItemContainerGenerator.ContainerFromIndex(index) is TabItem tab)
            {
                tab.IsSelected = true;
                tab.Focus();
            }
        }, DispatcherPriority.Background);
    }

    private void HandleGlobalButtonClick(RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button btn)
            return;
        if (btn.Name == "AddToQButton")
            return;
        if (btn.Name == "UpdateAvailableButton")
            return;
        if (btn.Name == "SaveFiltersButton")
            SfxService.PlaySuccess();
        else
            SfxService.PlayButton();
    }

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        var p = App.Services.Api.Port;
        var tok = App.Services.Settings.ApiToken;
        var preview = tok.Length > 10 ? tok[..10] + "…" : tok;
        Vm.ApiListenInfo = $"POST http://127.0.0.1:{p}/v1/queue  —  Authorization: Bearer {preview}";
        _tabSoundReady = true;
        _engineComboReady = true;
        _preprocessUiReady = true;
        await Vm.RunFirstLaunchSetupIfNeededAsync().ConfigureAwait(true);
        Vm.EnsureCursorHooksInstalled();
        _ = Vm.CheckForUpdatesAsync();
        // The preprocess worker auto-starts (if enabled+installed) during Initialize,
        // which races the VM construction. Re-check once it's had a moment to come up.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (App.Services.IsShuttingDown)
                return;
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!App.Services.IsShuttingDown)
                        Vm.RefreshPreprocessStatus();
                });
            }
            catch
            {
                /* dispatcher is already down */
            }
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        App.Services.RequestShutdown();
        base.OnClosing(e);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source is not TabControl)
            return;
        if (!_tabSoundReady)
            return;
        if (e.AddedItems.Count == 0)
            return;
        SfxService.PlayTap();
    }

    private async void PlaySelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = QueueGrid.SelectedItems.Cast<QueueItemModel>().ToList();
        await Vm.PlaySelectedAsync(sel).ConfigureAwait(true);
    }

    private void QueueGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid)
            return;
        var sel = QueueGrid.SelectedItems.Cast<QueueItemModel>();
        Vm.UpdateSelectedQueueText(sel);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is QueueItemModel q)
            Vm.MoveUpCommand.Execute(q);
    }

    private void RemoveFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is FilterRuleModel r)
            Vm.RemoveFilterRuleCommand.Execute(r);
    }

    private void Autoplay_Changed(object sender, RoutedEventArgs e)
    {
        SfxService.PlayButton();
        Vm.SaveAutoplay();
    }

    private void F5Field_LostFocus(object sender, RoutedEventArgs e) => Vm.SaveSettings();

    private void VoiceVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DataContext is not MainViewModel)
            return;
        Vm.SaveSettings();
    }

    private async void Model_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_engineComboReady || DataContext is not MainViewModel vm)
            return;
        if (ModelCombo.SelectedValue is string key)
            vm.Settings.SelectedModel = key;
        await vm.OnEngineChangedAsync().ConfigureAwait(true);
    }

    private async void PreprocessToggle_Changed(object sender, RoutedEventArgs e)
    {
        // Binding the checkbox during startup raises Checked. Initialize already
        // starts the worker; handling it here spawned a second one.
        if (!_preprocessUiReady || DataContext is not MainViewModel vm)
            return;
        SfxService.PlayButton();
        await vm.OnPreprocessEnabledToggledAsync().ConfigureAwait(true);
    }

    private async void PreprocessModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_preprocessUiReady || DataContext is not MainViewModel vm)
            return;
        if (PreprocessModelCombo.SelectedValue is string id)
            vm.Settings.PreprocessModelId = id;
        await vm.OnPreprocessModelChangedAsync().ConfigureAwait(true);
    }
}
