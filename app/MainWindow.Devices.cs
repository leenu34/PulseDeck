using System.Windows;
using System.Windows.Controls;
using PulseDeck.Session;

namespace PulseDeck;

public partial class MainWindow
{
    readonly IDevicePanelController? devicePanel;
    IReadOnlyList<DeviceBackend.DeviceCatalogItem> deviceRows=Array.Empty<DeviceBackend.DeviceCatalogItem>();
    CancellationTokenSource? deviceScanCancellation;
    bool deviceScanBusy,devicePanelClosePending,deviceWindowClosePending,deviceCatalogTouched;

    void ShowDevices(bool show)
    {
        if(show)
        {
            if(busy||closed||updateRunning||session.Active!=null||session.View!=null||
                Overlay.Visibility==Visibility.Visible||UpdateOverlay.Visibility==Visibility.Visible||
                LiveShell.Visibility==Visibility.Visible)return;
            if(DevicesOverlay.Visibility==Visibility.Visible)return;
            DevicesOverlay.Visibility=Visibility.Visible;
            Home.IsEnabled=false;
            DevicePanelStatus.Text=devicePanel?.ScanEnabled==true?
                (deviceRows.Count==0?"Нажми «Сканировать», чтобы найти устройства.":"Результат последнего поиска. Можно сканировать заново."):
                "Встроенный Intiface недоступен в этом комплекте. Здесь Central не запускается.";
            RefreshDevicePanel();
            if(!preview)DismissDevices.Focus();
            return;
        }
        if(DevicesOverlay.Visibility!=Visibility.Visible)return;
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
        OpenProfileWithoutDevice.IsEnabled=!deviceScanBusy&&!busy&&!closed;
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
        DevicePanelStatus.Text="Сканирую через встроенный Intiface…";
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

    void SelectDeviceClicked(object sender,RoutedEventArgs e)
    {
        var item=DeviceList.SelectedItem as DeviceBackend.DeviceCatalogItem;
        if(devicePanel?.SupportsSelection!=true||!SelectDeviceButton.IsEnabled||deviceScanBusy||busy||closed||
            session.Active!=null||session.View!=null||DevicesOverlay.Visibility!=Visibility.Visible||item?.CanVibrate!=true||
            !deviceRows.Any(x=>ReferenceEquals(x,item)))return;
        try
        {
            DevicePanelStatus.Text=devicePanel.TrySelect(item)?
                "Устройство выбрано. Реакция пока выключена.":
                "Устройство уже недоступно. Просканируй список заново.";
        }
        catch{DevicePanelStatus.Text="Не удалось подтвердить выбор. Просканируй список заново.";}
        RefreshDevicePanel();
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