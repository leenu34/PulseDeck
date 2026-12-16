using System.Windows;
using System.Windows.Controls;
using PulseDeck.Session;

namespace PulseDeck;

// Presentation event only: no SDK information or output permission is passed.
internal sealed class ProfileDevicePickerRequest(FrameworkElement origin,bool setupConfirmed)
    : RoutedEventArgs(OpenEvent,origin)
{
    internal static readonly RoutedEvent OpenEvent=EventManager.RegisterRoutedEvent("OpenProfileDevicePicker",
        RoutingStrategy.Bubble,typeof(RoutedEventHandler),typeof(ProfileDevicePickerRequest));
    internal bool SetupConfirmed {get;}=setupConfirmed;
}

public partial class MainWindow
{
    const string ScanNeedsEmbedded="Общий поиск недоступен: в этой сборке не настроен встроенный Intiface. С Intiface Central можно подключиться внутри игрового профиля.";
    readonly IDevicePanelController? devicePanel;
    IReadOnlyList<DeviceBackend.DeviceCatalogItem> deviceRows=Array.Empty<DeviceBackend.DeviceCatalogItem>();
    CancellationTokenSource? deviceScanCancellation;
    bool deviceScanBusy,devicePanelClosePending,deviceWindowClosePending,deviceCatalogTouched;
    bool profileCatalogOpening,preserveCatalogProfile;
    readonly record struct DeviceCatalogRoute(string GameId,bool SetupConfirmed);
    DeviceCatalogRoute? deviceCatalogRoute;

    static bool IsCentralOpen()=>Find("intiface_central",0).Open||Find("IntifaceCentral",0).Open;

    void ShowDevices(bool show,DeviceCatalogRoute? route=null)
    {
        if(show)
        {
            if(busy||closed||updateRunning||session.Active!=null||session.View!=null||
                Overlay.Visibility==Visibility.Visible||UpdateOverlay.Visibility==Visibility.Visible||
                LiveShell.Visibility==Visibility.Visible)return;
            if(DevicesOverlay.Visibility==Visibility.Visible)return;
            deviceCatalogRoute=route;
            DevicesOverlay.Visibility=Visibility.Visible;
            OpenProfileWithoutDevice.Visibility=route.HasValue?Visibility.Visible:Visibility.Collapsed;
            Home.IsEnabled=false;
            DevicePanelStatus.Text=devicePanel?.ScanEnabled==true?
                (deviceRows.Count==0?"Нажми «Сканировать», чтобы найти устройства.":"Результат последнего поиска. Можно сканировать заново."):
                ScanNeedsEmbedded;
            RefreshDevicePanel();
            if(!preview)DismissDevices.Focus();
            return;
        }
        if(DevicesOverlay.Visibility!=Visibility.Visible)return;
        // Clear the destination before cancellation/await. Escape never reopens a game.
        deviceCatalogRoute=null;
        if(deviceScanBusy)
        {
            devicePanelClosePending=true;
            DevicePanelStatus.Text="Отменяю поиск и жду остановки…";
            deviceScanCancellation?.Cancel();
            return;
        }
        DevicesOverlay.Visibility=Visibility.Collapsed;
        OpenProfileWithoutDevice.Visibility=Visibility.Collapsed;
        Home.IsEnabled=true;
        if(!preview)DeviceButton.Focus();
    }

    async void OpenDevicePickerFromProfile(object sender,RoutedEventArgs e)
    {
        if(e is not ProfileDevicePickerRequest request||session.Active is not { } active||
            !ReferenceEquals(request.OriginalSource,session.View)||devicePanel?.ScanEnabled!=true)return;
        // Consume an invalid request; it must not fall through to a scan in a closing profile.
        e.Handled=true;
        if(preview||busy||closed||profileCatalogOpening||updateRunning||deviceScanBusy||blockedUntilRestart||
            LiveShell.Visibility!=Visibility.Visible)return;
        // The global catalog uses the embedded engine only. Preserve the existing
        // Central-capable route through this same button if Central is already open.
        try
        {
            if(IsCentralOpen()){e.Handled=false;return;}
        }
        catch {return;}
        var route=new DeviceCatalogRoute(active.GameId,request.SetupConfirmed);
        profileCatalogOpening=true;
        try
        {
            await GoBack(); // Drains and retires the old profile's exact session.
            if(!profileCatalogOpening||closed||busy||blockedUntilRestart||session.Fault!=null||
                session.Active!=null||session.View!=null||ProfileView.Content!=null||
                LiveShell.Visibility==Visibility.Visible)return;
            if(RefreshPinnedCatalogProfile(route.GameId))ShowDevices(true,route);
        }
        finally{profileCatalogOpening=false;}
    }

    bool RefreshPinnedCatalogProfile(string gameId)
    {
        if(!cards.TryGetValue(gameId,out var card)||ProfileRegistry.Find(gameId) is not { } game)return false;
        preserveCatalogProfile=true;
        try
        {
            selected=game;
            card.Card.IsChecked=true;
            Refresh();
            return string.Equals(selected?.GameId,gameId,StringComparison.Ordinal);
        }
        finally{preserveCatalogProfile=false;}
    }

    void OpenDevices(object sender,RoutedEventArgs e)=>ShowDevices(true);
    void CloseDevices(object sender,RoutedEventArgs e)=>ShowDevices(false);

    void SetDeviceRows(IReadOnlyList<DeviceBackend.DeviceCatalogItem> rows)
    {
        deviceRows=rows;
        DeviceList.ItemsSource=rows;
        DeviceList.SelectedIndex=-1;
        RefreshDevicePanel();
    }

    void RefreshDevicePanel()
    {
        var item=DeviceList.SelectedItem as DeviceBackend.DeviceCatalogItem;
        bool current=item!=null&&deviceRows.Any(x=>ReferenceEquals(x,item));
        ScanDevicesButton.IsEnabled=!deviceScanBusy&&!busy&&!closed&&devicePanel?.ScanEnabled==true;
        ScanDevicesButton.Content=deviceScanBusy?"Сканирую…":"Сканировать";
        string scanHelp=devicePanel?.ScanEnabled!=true?ScanNeedsEmbedded:
            closed?"PulseDeck закрывается.":deviceScanBusy?"Поиск уже выполняется.":
            busy?"Подожди завершения текущего действия PulseDeck.":
            "Найти устройства через Intiface Central, если он открыт, или встроенный Bluetooth. Вибрация не включается.";
        ScanDevicesButton.ToolTip=scanHelp;
        System.Windows.Automation.AutomationProperties.SetHelpText(ScanDevicesButton,scanHelp);
        OpenProfileWithoutDevice.IsEnabled=deviceCatalogRoute.HasValue&&!deviceScanBusy&&!busy&&!closed;
        SelectDeviceButton.IsEnabled=!deviceScanBusy&&!busy&&!closed&&devicePanel?.SupportsSelection==true&&
            current&&item!.CanVibrate;
        DismissDevices.Content=deviceScanBusy?"Отменить":"К профилям";
        DeviceListEmpty.Visibility=deviceRows.Count==0?Visibility.Visible:Visibility.Collapsed;
        DeviceListEmpty.Text=deviceScanBusy?"Ищу устройства…":"Список пока пуст";
        string? selectedName=deviceScanBusy?null:devicePanel?.SelectedDeviceName;
        SelectedDeviceText.Text=string.IsNullOrWhiteSpace(selectedName)?"Устройство не выбрано":"Выбрано: "+selectedName;
    }

    void DeviceSelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(started)RefreshDevicePanel();
    }

    async void ScanDevicesClicked(object sender,RoutedEventArgs e)
    {
        if(devicePanel?.ScanEnabled!=true||!ScanDevicesButton.IsEnabled||deviceScanBusy||busy||closed||
            updateRunning||session.Active!=null||session.View!=null||DevicesOverlay.Visibility!=Visibility.Visible)return;
        deviceScanBusy=true;
        deviceCatalogTouched=true;
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(26));
        deviceScanCancellation=cancel;
        SetDeviceRows(Array.Empty<DeviceBackend.DeviceCatalogItem>());
        DevicePanelStatus.Text="Ищу устройства Intiface…";
        try
        {
            var result=await devicePanel.ScanAsync(cancel.Token);
            if(cancel.IsCancellationRequested)
                DevicePanelStatus.Text="Поиск отменён.";
            else
            {
                SetDeviceRows(result.Devices);
                DevicePanelStatus.Text=string.IsNullOrWhiteSpace(result.Status)?
                    (result.Devices.Count==0?"Не найдено ни одного устройства.":"Найдено: "+result.Devices.Count):
                    result.Status;
            }
        }
        catch(OperationCanceledException){DevicePanelStatus.Text="Поиск отменён.";}
        catch{DevicePanelStatus.Text="Не удалось безопасно завершить поиск. Проверь Bluetooth и устройство.";}
        finally
        {
            deviceScanCancellation=null;deviceScanBusy=false;
            RefreshDevicePanel();
            if(deviceWindowClosePending)
            {
                deviceWindowClosePending=false;
                devicePanelClosePending=false;
                _=Dispatcher.BeginInvoke(new Action(Close));
            }
            else if(devicePanelClosePending){devicePanelClosePending=false;ShowDevices(false);}
        }
    }

    async void SelectDeviceClicked(object sender,RoutedEventArgs e)
    {
        var item=DeviceList.SelectedItem as DeviceBackend.DeviceCatalogItem;
        if(devicePanel?.SupportsSelection!=true||!SelectDeviceButton.IsEnabled||deviceScanBusy||busy||closed||
            session.Active!=null||session.View!=null||DevicesOverlay.Visibility!=Visibility.Visible||item?.CanVibrate!=true||
            !deviceRows.Any(x=>ReferenceEquals(x,item)))return;
        bool confirmed=false;
        try
        {
            confirmed=devicePanel.TrySelect(item);
            DevicePanelStatus.Text=confirmed?"Устройство выбрано. Реакция пока выключена.":
                "Устройство уже недоступно. Просканируй список заново.";
        }
        catch{DevicePanelStatus.Text="Не удалось подтвердить выбор. Просканируй список заново.";}
        RefreshDevicePanel();
        if(confirmed&&deviceCatalogRoute is { } route)
        {
            ShowDevices(false);
            // ActivateAsync claims the exact retained selection; no second scan
            // and no reaction start are triggered by navigation.
            await OpenSelectedProfileAsync(route:route);
        }
    }

    async Task<bool> ReleaseDeviceCatalogAsync()
    {
        if(devicePanel==null||!deviceCatalogTouched)return true;
        if(deviceScanBusy)return false;
        if(!await devicePanel.ReleaseAsync())return false;
        deviceCatalogTouched=false;
        SetDeviceRows(Array.Empty<DeviceBackend.DeviceCatalogItem>());
        return true;
    }

    void ReportCloseFailure(string message)
    {
        if(DevicesOverlay.Visibility==Visibility.Visible)DevicePanelStatus.Text=message;
        else if(LiveShell.Visibility==Visibility.Visible)ProfileNote.Text=message;
        else Notify(message);
    }
}