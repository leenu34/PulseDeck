using PulseDeck.Session;

namespace PulseDeck;

// Test injection is internal and the normal preview never constructs the product
// controller. This surface intentionally has no SDK, arm, output, or connection API.
internal interface IDevicePanelController
{
    bool ScanEnabled { get; }
    bool SupportsSelection { get; }
    string? SelectedDeviceName { get; }
    Task<DeviceBackend.DeviceScanResult> ScanAsync(CancellationToken token);
    bool TrySelect(DeviceBackend.DeviceCatalogItem item);
    Task<bool> ReleaseAsync();
}

internal sealed class ProductDevicePanelController : IDevicePanelController
{
    public bool ScanEnabled=>DeviceBackend.Shared.BuiltInPackaged;
    public bool SupportsSelection=>ScanEnabled;
    public string? SelectedDeviceName=>DeviceBackend.Shared.SelectedDeviceName;
    public Task<DeviceBackend.DeviceScanResult> ScanAsync(CancellationToken token)
        =>DeviceBackend.Shared.ScanDevicesAsync(token);
    public bool TrySelect(DeviceBackend.DeviceCatalogItem item)=>DeviceBackend.Shared.TrySelectDevice(item);
    public Task<bool> ReleaseAsync()=>DeviceBackend.Shared.ReleaseGlobalAsync();
}