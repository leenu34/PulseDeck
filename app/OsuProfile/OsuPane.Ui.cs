using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PulseDeck.OsuProfile;

public partial class OsuPane
{
    readonly GuidedProfileFlow guide=new();

    bool GuideDeviceIsLive()
    {
        try
        {
            return Devices.SelectedItem is ComboBoxItem {Tag:not null} choice &&
                client is {Connected:true} current && deviceConnection?.IsSafe==true &&
                current.Devices.Any(d=>ReferenceEquals(d,choice.Tag));
        }
        catch {return false;}
    }

    void UpdateGuide()
    {
        // Selection changes can be raised while XAML named controls are still loading.
        if(GuideStartPanel==null||GuideLaunchArea==null||GuideStartMark==null)return;
        bool game=available;
        bool live=GuideDeviceIsLive();
        var p=guide.Read(game,live,Dry.IsChecked==true,running,stopping);
        guide.Paint(p,GuideGameMark,GuideDeviceMark,GuideStartMark,GuideGamePanel,
            GuideDevicePanel,GuideStartPanel,GuideLaunchArea);
        bool edit=!preview&&!closing&&!running&&!stopping&&!scanning;
        GuideSkipDevice.IsEnabled=edit&&game;
        GuidedProfileFlow.Show(GuideConfirmDevice,live);
        GuideConfirmDevice.IsEnabled=edit&&live;
        GuidedProfileFlow.Show(GuideStartLinks,edit);
        bool showVibrationStart=CanStartWithVibration();
        StartWithVibrationBtn.IsEnabled=showVibrationStart;
        GuidedProfileFlow.Show(StartWithVibrationBtn,showVibrationStart);
    }

    bool CanStartWithVibration() =>
        !preview && activated && available && !closing && !running && !stopping && !scanning &&
        !diagnosticsOnly && !retiredUnverified && !outputUnconfirmed && pulse.IsCompleted &&
        Dry.IsChecked==true && StartBtn.IsEnabled && Good.IsEnabled &&
        PlaybackSource.SelectedIndex is >=0 and <=3 &&
        GuideLaunchArea.IsEnabled && GuideLaunchArea.Visibility==Visibility.Visible &&
        GuideStartPanel.Visibility==Visibility.Visible && GuideDeviceIsLive();

    void GuideStartWithVibration(object sender,RoutedEventArgs e)
    {
        if(!ReferenceEquals(sender,StartWithVibrationBtn)||e.RoutedEvent!=Button.ClickEvent||
            !ReferenceEquals(e.OriginalSource,StartWithVibrationBtn)||!StartWithVibrationBtn.IsEnabled||
            !CanStartWithVibration())return;
        // The caption explicitly says hits. Use the existing radio selection;
        // StartRun keeps the source, device, focus and intensity checks.
        try
        {
            Good.IsChecked=true;
            StartRun(sender,e);
        }
        finally
        {
            if(!running)
            {
                Dry.IsChecked=true;
                LockControls();
            }
        }
    }

    void GuideOpenDevicePicker(object sender,RoutedEventArgs e)
    {
        if(!Scan.IsEnabled||GuideDevicePanel.Visibility!=Visibility.Visible)return;
        var request=new ProfileDevicePickerRequest(this,false);
        RaiseEvent(request);
        if(!request.Handled)Find(sender,e); // No embedded engine: original Central-capable route.
    }

    internal void ResumeGuideFromCatalog(bool withoutDevice)
    {
        if(preview||closing||running||stopping)return;
        if(withoutDevice&&Dry.IsChecked==true)guide.AcceptDry();
        UpdateGuide();
    }

    void GuideSelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(GuideDeviceIsLive())guide.AcceptDevice();
        UpdateGuide();
    }

    void GuideKeepDevice(object sender,RoutedEventArgs e)
    {
        if(!GuideConfirmDevice.IsEnabled||GuideDevicePanel.Visibility!=Visibility.Visible||!GuideDeviceIsLive())return;
        guide.AcceptDevice();UpdateGuide();
    }

    void GuideChooseDry(object sender,RoutedEventArgs e)
    {
        if(!GuideSkipDevice.IsEnabled||GuideDevicePanel.Visibility!=Visibility.Visible)return;
        Dry.IsChecked=true;
        guide.AcceptDry();UpdateGuide();
    }

    void GuideEditDevice(object sender,RoutedEventArgs e)
    {
        if(preview||closing||running||stopping||scanning)return;
        guide.RevisitDevice();UpdateGuide();
    }


    // At the normal shell width, put setup and reaction side by side. A
    // narrower window stacks them in the shell's single shared viewport.
    private void FitSettingsColumns(object sender, SizeChangedEventArgs e)
    {
        if (sender is not WrapPanel panel || !e.WidthChanged || e.NewSize.Width <= 0) return;
        double width = e.NewSize.Width;
        double card = Math.Floor(width >= 630 ? width / 2 : width);
        if (card > 0) panel.ItemWidth = card;
    }

    // Do not store an active mode, a selected device or connection credentials.
    private readonly DispatcherTimer uiRefresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer uiSave = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly List<string> uiEvents = [];
    private string? uiFile;
    private bool uiDirty;
    private string? uiGame, uiConnection, uiOutput, uiNote, uiFooter;

    private static readonly Brush uiMuted = UiBrush(193,196,217);
    private static readonly Brush uiOk = UiBrush(106,232,204);
    private static readonly Brush uiWait = UiBrush(255,207,127);
    private static readonly Brush uiError = UiBrush(255,148,167);
    private static Brush UiBrush(byte red, byte green, byte blue)
    {
        var b = new SolidColorBrush(Color.FromRgb(red, green, blue));
        b.Freeze();
        return b;
    }

    private void BeginUi()
    {
        // Tests and packaging checks never touch the user's configuration.
        if (preview || closing)
        {
            SettingsHint.Text = "Настройки в этом запуске не сохраняются.";
            return;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            uiFile = Path.Combine(local, "PulseDeck", "osu-profile.json");
            var folder = Path.GetDirectoryName(uiFile)!;
            if (File.Exists(uiFile))
            {
                try
                {
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                        (File.GetAttributes(uiFile) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Папка настроек не должна быть ссылкой.");
                    var (power, duration) = ReadUi(uiFile);
                    normalPower=Math.Min(20, power);
                    Power.Value = normalPower;
                    Duration.Value = duration;
                    SettingsHint.Text = "Длительность загружена; стартовая сила не выше 20 %.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    SettingsHint.Text = "Настройки не прочитаны. Используются 20 % и 90 мс.";
                    SettingsHint.Foreground = uiWait;
                }
            }
            Power.ValueChanged += UiValueChanged;
            Duration.ValueChanged += UiValueChanged;
            uiSave.Tick += SaveUi;
        }
        else
        {
            SettingsHint.Text = "Не удалось открыть папку настроек. Сохранение отключено.";
            SettingsHint.Foreground = uiWait;
        }
        uiRefresh.Tick += RefreshUi;
        RefreshUi(null, EventArgs.Empty);
        uiRefresh.Start();
    }

    private static (int power, int duration) ReadUi(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 4096) throw new InvalidDataException();
        using var json = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 4 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("power", out var p) || p.ValueKind != JsonValueKind.Number ||
            !p.TryGetInt32(out int power) || power is < 5 or > 50 || power % 5 != 0 ||
            !root.TryGetProperty("duration", out var d) || d.ValueKind != JsonValueKind.Number ||
            !d.TryGetInt32(out int duration) || duration is < 40 or > 400 || duration % 10 != 0)
            throw new InvalidDataException();
        return (power, duration);
    }

    private static void PersistUi(string path, int power, int duration)
    {
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
            (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("Папка настроек не должна быть ссылкой.");
        string temporary = Path.Combine(folder, Path.GetRandomFileName());
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, new { power=Math.Clamp(power,5,50), duration });
        try { File.Move(temporary, path, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void UiValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if(changingPowerPolicy)return;
        if(ReferenceEquals(sender,Power)){
            if(highPowerAllowed)return;
            normalPower=Math.Clamp((int)Power.Value,5,50);
        }
        uiDirty = true;
        uiSave.Stop();
        uiSave.Start();
    }

    private void SaveUi(object? sender, EventArgs e)
    {
        uiSave.Stop();
        if (!uiDirty || uiFile == null) return;
        // Never block a running output's dispatcher stop deadline on file system I/O.
        if (running || stopping)
        {
            SettingsHint.Text = "Настройки сохранятся после остановки.";
            uiSave.Start();
            return;
        }
        try
        {
            PersistUi(uiFile, normalPower, (int)Duration.Value);
            uiDirty = false;
            SettingsHint.Text = "Настройки сохранены. При следующем открытии сила не выше 20 %.";
            SettingsHint.Foreground = uiMuted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingsHint.Text = "Не удалось сохранить настройки. Проверь доступ к папке PulseDeck.";
            SettingsHint.Foreground = uiWait;
        }
    }

    private void EndUi()
    {
        uiRefresh.Stop();
        SaveUi(null, EventArgs.Empty);
        uiSave.Stop();
    }

    // Presentation only: published after the existing Intiface call returns successfully.
    // The high bits timestamp the ACK; the low ten store the requested per-mille level plus one.
    private long uiCommandWord;
    private long uiObservedGame, uiObservedGameNonce, uiObservedGameAt;
    private long uiPaintedCommand = long.MinValue, uiPaintedGameNonce = long.MinValue;
    private string? uiPaintedDevice;
    private int uiPaintedDeviceState = -1, uiPaintedLevel = -1, uiPaintedCap = -1;
    private int uiPaintedAccent = -1;
    private bool uiPaintedDry, uiPaintedSettings;

    private void ResetUiFeedback()
    {
        uiObservedGame = uiObservedGameAt = 0;
        uiObservedGameNonce = 0;
        ResetUiArmCap();
        Volatile.Write(ref uiCommandWord, 0L);
    }

    private void CaptureGameEventForUi(long value)
    {
        uiObservedGame = value;
        uiObservedGameAt = Environment.TickCount64;
        ++uiObservedGameNonce;
    }

    private void CaptureSdkAckForUi(double normalized) =>
        Volatile.Write(ref uiCommandWord, (Environment.TickCount64 << 10) | (1 + (long)Math.Round(normalized * 1000d)));

    private void PaintUiFeedback(bool dry, bool connected)
    {
        // This is the existing 200ms UI refresh, not an output or telemetry callback.
        bool deviceLive = PaintUiDevice(dry, connected);
        long nonce = uiObservedGameNonce;
        if (nonce != uiPaintedGameNonce)
        {
            uiPaintedGameNonce = nonce;
            FeedbackGame.Text = FormatUiEvent(uiObservedGame);
            FeedbackEventBadge.Text = nonce == 0 ? "" : $"Событие №{nonce}";
        }
        long age = Environment.TickCount64 - uiObservedGameAt;
        int accent = nonce == 0 || !running || stopping || wasPaused ? 0 :
            age < 240 ? 2 : age < 620 ? 1 : 0;
        if (accent != uiPaintedAccent)
        {
            uiPaintedAccent = accent;
            FeedbackEventAccent.Opacity = accent == 2 ? 1 : accent == 1 ? .55 : .22;
        }

        long command = dry ? -1 : running && !stopping && !wasPaused && deviceLive &&
            !outputUnconfirmed ? Volatile.Read(ref uiCommandWord) : 0;
        if (command > 0 && Environment.TickCount64 - (command >> 10) >= 900) command = 0;
        if (command == uiPaintedCommand) return;
        uiPaintedCommand = command;
        FeedbackLevel.Visibility = command > 0 ? Visibility.Visible : Visibility.Collapsed;
        FeedbackLevel.Value = command > 0 ? ((command & 1023) - 1) / 10d : 0;
        if (dry)
            FeedbackCommand.Text = "Проверка, без вибрации · команда не отправляется";
        else if (command == 0)
            FeedbackCommand.Text = "Последняя команда: —";
        else
        {
            double percent = ((command & 1023) - 1) / 10d;
            FeedbackCommand.Text = $"Intiface подтвердил команду: {percent:0.#} %";
        }
    }
    private bool PaintUiDevice(bool dry,bool connected)
    {
        // Read exact current SDK object identity; never reuse cached combo text,
        // a recycled DeviceIndex, or a remembered friendly device name after loss.
        var c = client;
        object? pick = (running && !dry ? activeDevice : null) ??
            (Devices.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag;
        string? deviceName = null;
        bool deviceLive = false;
        if (connected && c != null && pick != null)
        {
            try
            {
                foreach (var device in c.Devices)
                    if (ReferenceEquals(device, pick))
                    {
                        deviceName = device.Name;
                        deviceLive = true;
                        break;
                    }
            }
            catch (Exception) { deviceName = null; deviceLive = false; }
        }
        int state = deviceLive ? 2 : connected ? 1 : 0;
        if (state != uiPaintedDeviceState || !string.Equals(deviceName, uiPaintedDevice, StringComparison.Ordinal))
        {
            uiPaintedDeviceState = state;
            uiPaintedDevice = deviceName;
            string label = string.IsNullOrWhiteSpace(deviceName) ? "без имени" : deviceName;
            if (label.Length > 70) label = label[..70] + "…";
            if (label.Any(char.IsControl)) label = new string(label.Where(ch => !char.IsControl(ch)).ToArray());
            FeedbackDevice.Text = state == 2 ? $"Устройство: {label}" :
                state == 1 ? "Устройство: не выбрано" : "Устройство: нет связи";
        }

        int cap = EffectiveUiCap();
        int level = (int)Math.Clamp(Math.Round(Power.Value), 0, cap);
        if (!uiPaintedSettings || dry != uiPaintedDry || cap != uiPaintedCap || level != uiPaintedLevel)
        {
            uiPaintedSettings = true;
            uiPaintedDry = dry;
            uiPaintedCap = cap;
            uiPaintedLevel = level;
            FeedbackSettings.Text = dry ? "Уровень и предел не применяются при проверке" :
                $"Настройка · уровень {level} % · предел {cap} %";
        }
        return deviceLive;
    }

    // The configuration cap is separate from the exact per-command requested level.
    private bool uiBoostAtArm;
    private void ResetUiArmCap() =>
        uiBoostAtArm = selected != null && highPowerAllowed && HighPower.IsChecked == true;

    private int EffectiveUiCap() =>
        highPowerAllowed && HighPower.IsChecked == true && (!running || uiBoostAtArm) ? 100 : 50;

    private static string FormatUiEvent(long game)
    {
        int hits = (int)(game >> 32), misses = (int)game;
        return hits > 0 && misses > 0 ? $"Событие: +{hits} попад. · +{misses} пром." :
            hits > 0 ? $"Событие: +{hits} попад." :
            misses > 0 ? $"Событие: +{misses} пром." : "Событие: —";
    }

    private static bool UiFault(string note) =>
        note.Contains("ошиб", StringComparison.OrdinalIgnoreCase) ||
        note.Contains("потер", StringComparison.OrdinalIgnoreCase) ||
        note.Contains("нет связи", StringComparison.OrdinalIgnoreCase) ||
        note.Contains("не удалось", StringComparison.OrdinalIgnoreCase) ||
        note.Contains("отключил", StringComparison.OrdinalIgnoreCase) ||
        note.Contains("не прекратилась", StringComparison.OrdinalIgnoreCase);

    // Take a settled UI snapshot rather than logging the intermediate state on each tosu frame.
    // These are indicators only; the display timer never initiates a connection or a command.
    private void RefreshUi(object? sender, EventArgs e)
    {
        UpdateGuide();
        bool connected = false;
        try { connected = client?.Connected == true && deviceConnection?.IsSafe != false; }
        catch (Exception) { /* A retired SDK client is treated as disconnected. */ }
        if (Diagnostics.IsExpanded)
        {
            ClockDetail.Text = clock is double ms ? $"Время карты: {ms:0} мс" : "Время карты: нет данных";
            OutputDiagnostics.Text = $"Команд подтверждено Intiface: {acceptedPulses}\n" +
                $"Кадров с промахом: канал занят — {busyMissSamples}, время карты не шло — {stationaryMissSamples}";
            static string Ms(double? value) => value.HasValue ? $"{value.Value:0.#} мс" : "—";
            OutputDecision.Text = $"Последнее решение: {outputReason}\n" +
                $"Между опросами: {Ms(latestCycleMs)} · чтение: {Ms(latestReadMs)} · сверка: {Ms(latestPairMs)}\n" +
                $"От кадра до команды: {Ms(latestDispatchMs)} · ответ Intiface: {Ms(latestAckMs)}";
            OutputDecision.ToolTip = "Локальные измерения. Не учитывают ожидание события внутри игры, Bluetooth и мотор.";
        }
        var game = Status.Text + "  ·  " + Mode.Text;
        var link = scanning ? "Поиск устройств…" : connected ? "Intiface подключён" : "Intiface не подключён";
        bool dry = Dry.IsChecked == true;
        var output = outputUnconfirmed ? "Остановка не подтверждена" :
            stopping ? "Остановка…" :
            dry ? "Проверка, без вибрации" :
            !running ? "Реакция выключена" :
            !connected ? "Нет связи" :
            wasPaused ? Status.Text == "Пауза" ? "Пауза" : "Ожидание игры" :
            "Реакция включена";
        PaintUiFeedback(dry, connected);
        bool changed = false;
        void Record(ref string? previous, string text, bool logFirst = true)
        {
            if (previous == text) return;
            if (logFirst || previous != null)
            {
                uiEvents.Insert(0, $"{DateTime.Now:HH:mm:ss}   {text}");
                if (uiEvents.Count > 12) uiEvents.RemoveAt(12);
                changed = true;
            }
            previous = text;
        }

        Record(ref uiGame, game);
        Record(ref uiConnection, link);
        Record(ref uiOutput, output);
        Record(ref uiNote, Note.Text, false);
        Record(ref uiFooter, Footer.Text, false);
        if (!changed) return;
        SessionHistory.Text = string.Join(Environment.NewLine, uiEvents);
        IntifaceState.Text = link;
        IntifaceState.Foreground = scanning ? uiWait : connected ? uiOk : uiMuted;
        OutputState.Text = output;
        OutputState.Foreground = outputUnconfirmed || output == "Нет связи" ? uiError :
            stopping || (running && wasPaused) ? uiWait : running && !dry ? uiOk : uiMuted;
        Status.Foreground = UiFault(Status.Text) ? uiError :
            (running && wasPaused) || Status.Text.Contains("пауз", StringComparison.OrdinalIgnoreCase) ? uiWait :
            Status.Text is "Идёт игра" or "lazer подключён" ? uiOk : uiMuted;
        Note.Foreground = UiFault(Note.Text) ? uiError : uiMuted;
        Footer.Foreground = UiFault(Footer.Text) ? uiError : uiMuted;
    }
}


