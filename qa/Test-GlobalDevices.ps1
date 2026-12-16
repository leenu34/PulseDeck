#requires -Version 7.4
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    ![IO.Path]::IsPathFullyQualified($env:RUNNER_TEMP)) {
    throw 'The fake Global Devices fixture is for GitHub-hosted Windows only.'
}
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../app/PulseDeck.csproj'))
$root = Join-Path $env:RUNNER_TEMP ("PulseDeck-GlobalDevices-" + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'GlobalDevicesHostedFixture.cs'
$targets = Join-Path $root 'GlobalDevicesHostedFixture.targets'
$artifacts = Join-Path $root 'artifacts'
[void][IO.Directory]::CreateDirectory($root)

# Compile the fixture only into an isolated copy of the exact app; no public test
# API, no production entry point change, no files in the release build tree.
$srcXml = [Security.SecurityElement]::Escape($source)
$targetsContent = @"
<Project>
  <PropertyGroup Condition="'%MSBuildProjectName%' == 'PulseDeck'">
    <StartupObject>GlobalDevicesHostedFixture</StartupObject>
    <DisableWinExeOutputInference>true</DisableWinExeOutputInference>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup Condition="'%MSBuildProjectName%' == 'PulseDeck'">
    <Compile Include="$srcXml" />
  </ItemGroup>
</Project>
"@
$targetsContent.Replace('%MSBuildProjectName%', '$(MSBuildProjectName)') | Set-Content -LiteralPath $targets -Encoding utf8NoBOM

@'
using System.Diagnostics.Tracing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PulseDeck;
using PulseDeck.Session;
using Item = PulseDeck.Session.DeviceBackend.DeviceCatalogItem;
using ScanResult = PulseDeck.Session.DeviceBackend.DeviceScanResult;

internal static class GlobalDevicesHostedFixture
{
    static readonly Item[] Inventory =
    [
        new(1, "Lovense Lush", true, "Vibrate"),
        new(2, "Lovense Gush 2", true, "Vibrate"),
        new(3, "Lovense Nora 2", true, "Vibrate, Rotate"),
        new(4, "Lovense New Firmware Name", true, "Vibrate"),
        new(5, "Alias from supported firmware", true, "Vibrate"),
        new(6, "Rotate-only fixture", false, "Rotate"),
        new(7, "Input-only fixture", false, "Battery"),
    ];

    [STAThread]
    public static int Main()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int status = 1;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                using var probes = new NoTraffic();
                await ScanPolicy();
                await ShellEntryPoint();
                Check(probes.Events == 0, "fake matrix produced real network traffic");
                Console.WriteLine("PASS all Global Devices gates.");
                status = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); }
            finally { app.Shutdown(status); }
        }));
        return app.Run();
    }

    static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException(label);
    }

    static async Task Until(Func<bool> done, string label)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!done())
        {
            try { await Task.Delay(10, limit.Token); }
            catch (OperationCanceledException) { throw new TimeoutException(label); }
        }
    }

    static T Part<T>(MainWindow shell, string name) where T : FrameworkElement
        => shell.FindName(name) as T ?? throw new InvalidOperationException("Missing control: " + name);

    static bool PanelOpen(MainWindow shell)
        => Part<FrameworkElement>(shell, "DevicesOverlay").Visibility == Visibility.Visible;

    static void Click(MainWindow shell, string name)
    {
        var control = Part<Button>(shell, name);
        Check(control.IsEnabled, "Expected enabled user action: " + name);
        control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, control));
    }

    static async Task ShellEntryPoint()
    {
        var fake = new Catalog();
        var shell = new MainWindow(true, "osu", null, fake);
        var scan = Part<Button>(shell, "ScanDevicesButton");
        var list = Part<ListBox>(shell, "DeviceList");
        var select = Part<Button>(shell, "SelectDeviceButton");
        Check(!shell.IsVisible && !PanelOpen(shell) && fake.Calls == 0, "launcher must start without device discovery");
        Click(shell, "DeviceButton");
        Check(PanelOpen(shell) && !shell.IsVisible && fake.Calls == 0 && list.SelectedItem == null && !select.IsEnabled,
            "opening the Global Devices panel must not connect, scan or select");
        Click(shell, "ScanDevicesButton");
        await Until(() => fake.Calls == 1, "explicit Scan did not reach the injected catalog");
        Check(!scan.IsEnabled && fake.Selected.Count == 0, "scan can be started twice or auto-selected a device");
        scan.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, scan)); // synthetic queued click
        Check(fake.Calls == 1, "handler permitted a second Scan while first pending");
        fake.Complete(new("Synthetic inventory", Inventory));
        await Until(() => scan.IsEnabled && list.Items.Count == Inventory.Length, "not all supported inventory rows reached the UI");
        Check(list.SelectedItem == null && !select.IsEnabled && fake.Selected.Count == 0,
            "displaying search results must not select, arm or send a device command");
        list.SelectedItem = Inventory[5];
        Check(ReferenceEquals(list.SelectedItem, Inventory[5]), "rotation-only row not in inventory");
        Check(!select.IsEnabled, "rotation-only row allowed vibration selection");
        list.SelectedItem = Inventory[6];
        Check(ReferenceEquals(list.SelectedItem, Inventory[6]), "input-only row not in inventory");
        Check(!select.IsEnabled, "input-only row allowed vibration selection");
        list.SelectedItem = Inventory[4];
        Check(ReferenceEquals(list.SelectedItem, Inventory[4]), "supported unnamed fixture not in inventory");
        Check(select.IsEnabled && fake.Selected.Count == 0, "capability, not device name, should permit explicit selection");
        Click(shell, "SelectDeviceButton");
        await Until(() => fake.Selected.Count == 1, "explicit Select did not reach the injected catalog");
        Check(fake.Selected.Single() == Inventory[4] && !shell.IsVisible &&
            Part<TextBlock>(shell, "SelectedDeviceText").Text.Contains(Inventory[4].DisplayName, StringComparison.Ordinal),
            "explicit selection did not update only the expected device label");
        if (!PanelOpen(shell)) Click(shell, "DeviceButton");

        Click(shell, "ScanDevicesButton");
        await Until(() => fake.Calls == 2, "repeat explicit Scan was not available");
        var active = fake.CurrentToken;
        Click(shell, "DismissDevices");
        await Until(() => active.IsCancellationRequested && !PanelOpen(shell), "dismiss did not cancel pending scan and close panel");
        Check(fake.Selected.Count == 1, "cancel selected or armed another device");
        Click(shell, "DeviceButton");
        Click(shell, "ScanDevicesButton");
        await Until(() => fake.Calls == 3, "scan was not available after cancellation");
        fake.Complete(new("No devices in this scan", []));
        await Until(() => scan.IsEnabled && list.Items.Count == 0, "old devices survived an empty scan");
        Check(list.SelectedItem == null && !select.IsEnabled && fake.Selected.Count == 1,
            "empty repeat output exposed stale device selection");
        Click(shell, "DismissDevices");

        var externalCatalog = new Catalog();
        var external = new MainWindow(true, "osu", null, externalCatalog);
        Click(external, "DeviceButton");
        Click(external, "ScanDevicesButton");
        await Until(() => externalCatalog.Calls == 1, "external-conflict fixture did not receive Scan");
        const string externalStatus = "Synthetic external Intiface is busy";
        externalCatalog.Complete(new(externalStatus, []));
        await Until(() => Part<TextBlock>(external, "DevicePanelStatus").Text == externalStatus,
            "external-busy result did not reach the status text");
        Check(Part<ListBox>(external, "DeviceList").Items.Count == 0 &&
            !Part<Button>(external, "SelectDeviceButton").IsEnabled && externalCatalog.Calls == 1,
            "external busy enabled selection or retried without an explicit click");
        Click(external, "DismissDevices");

        var externallyBusy = new Catalog { ScanEnabled = false };
        var blocked = new MainWindow(true, "osu", null, externallyBusy);
        var navbar = Part<Button>(blocked, "DeviceButton");
        if (navbar.IsEnabled) Click(blocked, "DeviceButton");
        var blockedScan = Part<Button>(blocked, "ScanDevicesButton");
        Check(!blockedScan.IsEnabled, "external busy did not block global scan");
        blockedScan.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, blockedScan));
        Check(externallyBusy.Calls == 0 && !blocked.IsVisible, "external busy handler attempted a connection");
        Check(fake.ReleaseCalls == 0 && externalCatalog.ReleaseCalls == 0,
            "returning from Devices unexpectedly released the catalog");
        Check(await shell.FinishPreviewAsync() && await shell.FinishPreviewAsync() && fake.ReleaseCalls == 1 &&
            await external.FinishPreviewAsync() && externalCatalog.ReleaseCalls == 1 &&
            await blocked.FinishPreviewAsync() && externallyBusy.ReleaseCalls == 0,
            "terminal shutdown must release a touched fake exactly once and never open an untouched backend");
        Console.WriteLine("PASS UI: Global Devices opens inert; explicit, exclusive scan, honest feature eligibility, select, cancel, repeat and release");
    }

    private sealed class Catalog : IDevicePanelController
    {
        internal int Calls, ReleaseCalls;
        internal CancellationToken CurrentToken;
        internal readonly List<Item> Selected = [];
        TaskCompletionSource<ScanResult>? pending;
        public bool ScanEnabled { get; set; } = true;
        public bool SupportsSelection => true;
        public string? SelectedDeviceName => Selected.LastOrDefault()?.DisplayName;

        public Task<ScanResult> ScanAsync(CancellationToken token)
        {
            if (!ScanEnabled) throw new InvalidOperationException("Attempt to scan a busy fake backend");
            Calls++;
            CurrentToken = token;
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return pending.Task.WaitAsync(token);
        }
        internal void Complete(ScanResult inventory)
            => (pending ?? throw new InvalidOperationException("No fake Scan pending")).SetResult(inventory);

        public Task<bool> ReleaseAsync() { ReleaseCalls++; return Task.FromResult(true); }

        public bool TrySelect(Item device)
        {
            if (!device.CanVibrate) throw new InvalidOperationException("Attempt to select a non-vibration device");
            Selected.Add(device);
            return true;
        }
    }

    sealed class NoTraffic : EventListener
    {
        internal int Events;
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution")
                EnableEvents(source, EventLevel.Informational);
        }
        protected override void OnEventWritten(EventWrittenEventArgs evt)
        {
            if (evt.EventName is "RequestStart" or "ResolutionStart" or "ConnectStart" or "AcceptStart")
                Interlocked.Increment(ref Events);
        }
    }

    static async Task ScanPolicy()
    {
        var normalized = Inventory.Select(i => DeviceBackend.NormalizeDevice(i.Index, i.DisplayName, i.CanVibrate)).ToArray();
        Check(normalized.Length == Inventory.Length &&
            normalized.Select(i => i.Index).SequenceEqual(Inventory.Select(i => i.Index)) &&
            normalized.Select(i => i.DisplayName).SequenceEqual(Inventory.Select(i => i.DisplayName)) &&
            normalized.Select(i => i.CanVibrate).SequenceEqual(Inventory.Select(i => i.CanVibrate)),
            "backend normalization must not impose a named-model whitelist or grant unsupported output");
        var generic = DeviceBackend.NormalizeDevice(90, "Lovense Device", true);
        Check(!generic.CanVibrate && !DeviceBackend.SupportsVibration("", true) &&
            !DeviceBackend.SupportsVibration("Any vendor alias", false),
            "unidentified or non-vibrating rows must remain listing-only");
        var centralInventory = new ScanTransport { Rows = [normalized[2]] };
        var alreadyConnected = await DeviceBackend.RunCatalogDiscoveryAsync(centralInventory, true,
            TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(alreadyConnected is { Completed:true, StopConfirmed:true } &&
            alreadyConnected.Devices.Single().DisplayName == "Lovense Nora 2" &&
            centralInventory.Calls.SequenceEqual(["snapshot"]),
            "global Central catalog reuses a currently connected Nora without starting or stopping a scan");
        var centralNoVibration = new ScanTransport { Rows = [generic] };
        var discovery = await DeviceBackend.RunCatalogDiscoveryAsync(centralNoVibration, true,
            TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(discovery is { Completed:true, StopConfirmed:true } && !discovery.Devices.Any(d=>d.CanVibrate) &&
            centralNoVibration.Calls.SequenceEqual(["snapshot", "start", "stop", "snapshot"]),
            "non-vibrating Central inventory starts a bounded scan but grants no motor eligibility");
        var embedded = new ScanTransport { Rows = [normalized[2]] };
        var embeddedDiscovery = await DeviceBackend.RunCatalogDiscoveryAsync(embedded, false,
            TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(embeddedDiscovery is { Completed:true, StopConfirmed:true } &&
            embedded.Calls.SequenceEqual(["start", "stop", "snapshot"]),
            "embedded discovery still requires a fully verified scan");

        var scan = new ScanTransport { Rows = normalized };
        var first = await DeviceBackend.RunScanAsync(scan, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(first is { Completed:true, StopConfirmed:true } && first.Devices.SequenceEqual(normalized) &&
            scan.Calls.SequenceEqual(["start", "stop", "snapshot"]),
            "one explicit start, independently confirmed stop, then capability inventory");
        var second = await DeviceBackend.RunScanAsync(scan, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(second is { Completed:true, StopConfirmed:true } && second.Devices.SequenceEqual(normalized) &&
            scan.Calls.SequenceEqual(["start", "stop", "snapshot", "start", "stop", "snapshot"]),
            "repeat may start only a clean new scan");

        using var cancel = new CancellationTokenSource();
        var interrupted = new ScanTransport { Rows = normalized };
        var pending = DeviceBackend.RunScanAsync(interrupted, TimeSpan.FromSeconds(4), cancel.Token);
        await Until(() => interrupted.Started, "fixture did not start before cancellation");
        cancel.Cancel();
        var cancelled = await pending.WaitAsync(TimeSpan.FromSeconds(4));
        Check(!cancelled.Completed && cancelled.StopConfirmed && cancelled.Devices.Count == 0 &&
            interrupted.Calls.SequenceEqual(["start", "stop"]) && !interrupted.StopTokenWasAlreadyCancelled,
            "cancel must independently stop active scan and never publish partial rows");

        var uncertain = new ScanTransport { FailStop = true, Rows = normalized };
        var denied = await DeviceBackend.RunScanAsync(uncertain, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(!denied.Completed && !denied.StopConfirmed && denied.Devices.Count == 0 &&
            uncertain.Calls.SequenceEqual(["start", "stop"]),
            "unconfirmed stop must not publish inventory or a ready state");

        var noStartAck = new ScanTransport { FailStart = true, Rows = normalized };
        var orderUnclear = await DeviceBackend.RunScanAsync(noStartAck, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(!orderUnclear.Completed && !orderUnclear.StopConfirmed && orderUnclear.Devices.Count == 0 &&
            noStartAck.Calls.SequenceEqual(["start", "stop"]),
            "unconfirmed start requires independent Stop and does not prove command ordering");

        var stale = new ScanTransport { LoseOnStop = true, Rows = normalized };
        var lost = await DeviceBackend.RunScanAsync(stale, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(!lost.Completed && lost.Devices.Count == 0 && !stale.Calls.Contains("snapshot"),
            "lost transport ownership must not expose stale devices");

        var preBlocked = new ScanTransport { IsSafe = false, Rows = normalized };
        var blocked = await DeviceBackend.RunScanAsync(preBlocked, TimeSpan.FromMilliseconds(25), CancellationToken.None);
        Check(!blocked.Completed && blocked.Devices.Count == 0 && preBlocked.Calls.Count == 0,
            "unsafe/external conflict may not start synthetic or real discovery");
        Console.WriteLine("PASS backend: broad names, feature-based eligibility, one scan, confirmed stop, cancellation, repeat and lost ownership");
    }

    private sealed class ScanTransport : DeviceBackend.IGlobalDeviceScan
    {
        internal readonly List<string> Calls = [];
        internal IReadOnlyList<Item> Rows = [];
        internal bool FailStart, FailStop, LoseOnStop, StopTokenWasAlreadyCancelled;
        internal volatile bool Started;
        public bool IsSafe { get; set; } = true;
        public Task StartAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add("start");
            Started = true;
            return FailStart ? Task.FromException(new InvalidOperationException("synthetic start ACK failure")) : Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken token)
        {
            Calls.Add("stop");
            StopTokenWasAlreadyCancelled = token.IsCancellationRequested;
            if (LoseOnStop) IsSafe = false;
            return FailStop ? Task.FromException(new InvalidOperationException("synthetic stop failure")) : Task.CompletedTask;
        }

        public IReadOnlyList<Item> Snapshot()
        {
            Calls.Add("snapshot");
            return Rows;
        }
    }
}

'@ | Set-Content -LiteralPath $source -Encoding utf8NoBOM

dotnet build $project -c Release --artifacts-path $artifacts --disable-build-servers "-p:CustomAfterMicrosoftCommonTargets=$targets" -p:ContinuousIntegrationBuild=true -p:PulseDeckEnableEngineProbe=false -p:RestoreSources=https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) { throw 'Global Devices fixture did not compile.' }
$fixtures = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin/PulseDeck') -Recurse -Filter PulseDeck.dll -File)
if ($fixtures.Count -ne 1) { throw 'Expected exactly one isolated Global Devices fixture entry point.' }

$info = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source)
$info.WorkingDirectory = $root
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.ArgumentList.Add($fixtures[0].FullName)
$child = [Diagnostics.Process]::Start($info)
if (!$child) { throw 'Isolated Global Devices fixture did not start.' }
try {
    $outTask = $child.StandardOutput.ReadToEndAsync()
    $errTask = $child.StandardError.ReadToEndAsync()
    if (!$child.WaitForExit(35000)) { throw 'Global Devices fixture exceeded its time budget.' }
    $output = $outTask.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult()
    if ($output) { Write-Output $output.TrimEnd() }
    if ($child.ExitCode -ne 0 -or $output -notmatch '(?m)^PASS all Global Devices gates[.]\r?$') {
        $errorOutput = $errTask.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult()
        if ($errorOutput) { Write-Output $errorOutput.TrimEnd() }
        throw 'Global Devices fixture did not pass.'
    }
}
finally {
    if (!$child.HasExited) { $child.Kill(); [void]$child.WaitForExit(3000) }
    $child.Dispose()
}
