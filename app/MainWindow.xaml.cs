using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PulseDeck.Session;
using FsPath = System.IO.Path;

namespace PulseDeck;

public partial class MainWindow : Window
{
    static readonly Brush Green = BrushOf("#86F4CC"), Amber = BrushOf("#FFC175"), Gray = BrushOf("#ADB2BE");
    readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1250) };
    readonly bool preview;
    readonly ProfileSessionHost session = new();
    readonly IRestartTransport? updateTransport;
#if PULSEDECK_OTA_WPF_FIXTURE
    internal event Action<RestartOutcome>? HostedUpdateFinished;
#endif
    CancellationTokenSource? updateCancellation;
    bool updateRunning, updateExitQueued, updateReleaseAttempted;
    readonly Dictionary<string,(RadioButton Card, Ellipse Dot, TextBlock Status)> cards = new(StringComparer.Ordinal);
    GameProfile? selected;
    bool started, busy, closed, allowClose, processCheckFailed, blockedUntilRestart;
    string? notice;
    long noticeUntil;
    readonly AutoProfileAttempts autoProfileAttempts=new();
    bool autoProfileOptIn,autoProfilePreferenceLoaded,changingAutoProfilePreference;
    const string AutoOpenProfileHelp="Откроет профиль активной игры. Не ищет устройства и не включает вибрацию.";

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);

    static SolidColorBrush BrushOf(string value)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        b.Freeze();
        return b;
    }

    // No production transport is shipped yet: signed feed + authenticated helper
    // and safe real restart still need verification.
    public MainWindow(bool check, string choice) : this(check, choice, null) { }

    internal MainWindow(bool check, string choice, IRestartTransport? transport, IDevicePanelController? catalog=null)
    {
        preview = check;
        updateTransport = check ? null : transport;
        devicePanel=catalog??(check?null:new ProductDevicePanelController());
        InitializeComponent();
        ApplyVersionLabels();
        AddHandler(ProfileDevicePickerRequest.OpenEvent,new RoutedEventHandler(OpenDevicePickerFromProfile));
        BuildCards();
        if (!check)
        {
            var desktop = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, desktop.Width - 10);
            MinHeight = Math.Min(MinHeight, desktop.Height - 10);
            Width = Math.Min(Width, desktop.Width - 10);
            Height = Math.Min(Height, desktop.Height - 10);
            timer.Tick += LauncherTick;
            Loaded += (_, _) => {LoadAutoOpenProfile();timer.Start();};
            Closing += HandleClose;
            Closed += (_, _) => { closed = true; timer.Stop(); };
        }
        selected = ProfileRegistry.Find(choice) ?? ProfileRegistry.Profiles.FirstOrDefault();
        if (selected!=null) cards[selected.GameId].Card.IsChecked=true;
        started = true;
        Refresh();
        if (choice=="help") ShowHelp(true);
        if (choice=="updates") ShowUpdates(true);
        if (choice=="devices") ShowDevices(true);
    }

    void ApplyVersionLabels()
    {
        string? version;
        try { version=UpdateLauncherBridge.CompiledVersion(); }
        catch(InvalidDataException) { version=null; }

        HeaderVersion.Text=VersionTag.Text=version??"Версия неизвестна";
        string current=version==null?"Версия PulseDeck не определена":$"PulseDeck {version}";
        string updates=updateTransport?.ProductionReady==true?"Обновление запускается вручную":
            "Обновление из приложения недоступно";
        HelpVersion.Text=$"{current} · {updates}";
        UpdateVersion.Text=version==null?"Текущая версия не определена":$"Текущая версия: {version}";
    }

    static TextBlock Text(string text,double size, Brush? foreground=null, bool bold=false)
    {
        var e=new TextBlock { Text=text,FontSize=size,VerticalAlignment=VerticalAlignment.Center };
        if (foreground!=null)e.Foreground=foreground;
        if (bold)e.FontWeight=FontWeights.Bold;
        return e;
    }

    void BuildCards()
    {
        int position=0;
        foreach(var game in ProfileRegistry.Profiles)
        {
            bool osu=game.GameId=="osu", cs=game.GameId=="cs2";
            var accent=BrushOf(game.AccentHex);
            var card=new RadioButton { GroupName="Games",Height=187,Margin=new Thickness(0,position==0?0:16,0,0),
                Style=(Style)FindResource("Game"),Tag=game,Foreground=accent,
                Background=new LinearGradientBrush(Color.FromRgb(40,34,41),accent.Color,31) };
            card.Background=new LinearGradientBrush(
                osu?Color.FromRgb(38,28,39):cs?Color.FromRgb(39,34,31):Color.FromRgb(32,32,41),
                osu?Color.FromRgb(68,30,55):cs?Color.FromRgb(74,44,24):Color.FromRgb(48,48,59),
                osu?26:-26);
            System.Windows.Automation.AutomationProperties.SetName(card,game.Title+", выбрать профиль");
            var inner=new Grid();
            var art=new Canvas { IsHitTestVisible=false };
            inner.Children.Add(art); DrawArt(osu?art:null,cs?art:null);
            var texts=new StackPanel{Margin=new Thickness(25,22,0,0),HorizontalAlignment=HorizontalAlignment.Left};
            texts.Children.Add(Text($"{++position:00}    /    {(osu?"РИТМ":cs?"ШУТЕР":"ПРОФИЛЬ")}",12,accent,true));
            var title=Text(game.Title,cs?31:34,BrushOf("#FFF9F7"),true);
            title.Margin=new Thickness(-1,12,0,0); texts.Children.Add(title);
            var info=Text(game.ShortDescription,15,BrushOf("#E0D4DF"));
            info.Margin=new Thickness(0,3,0,0); texts.Children.Add(info);
            inner.Children.Add(texts);
            var line=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(26,0,0,21)};
            var dot=new Ellipse{Width=7,Height=7,Margin=new Thickness(0,2,8,0)};
            var status=Text("",14,BrushOf("#E7DDE8"));
            line.Children.Add(dot);line.Children.Add(status);inner.Children.Add(line);
            card.Content=inner;
            card.Checked+=(_,_)=>{ if(started){selected=game;Refresh();} };
            GameCards.Children.Add(card);cards.Add(game.GameId,(card,dot,status));
        }
    }

    // Original artwork. No imported game assets.
    void DrawArt(Canvas? rings, Canvas? stripes)
    {
        if (rings!=null) rings.Clip = new RectangleGeometry(new Rect(0,0,532,184),16,16);
        if (stripes!=null) stripes.Clip = new RectangleGeometry(new Rect(0,0,532,184),16,16);
        var pink = BrushOf("#FC7CBC"); var orange = BrushOf("#FFB263");
        if (rings!=null)
        {
        for (int i=0; i<19; i++)
        {
            var radius = 48d+i*6.4;
            var center = new Point(406 + Math.Cos(i*.26)*19, 94+Math.Sin(i*.28)*21);
            var ellipse = new Ellipse {
                Width=radius*2.08, Height=radius*1.5, Stroke = pink,
                StrokeThickness = i % 8 == 0 ? 2 : 1.15, Opacity=.65-i*.028,
                RenderTransformOrigin=new Point(.5,.5), RenderTransform=new RotateTransform(-52+i*2.5)
            };
            Canvas.SetLeft(ellipse,center.X-radius*1.04);
            Canvas.SetTop(ellipse,center.Y-radius*.75);
            rings.Children.Add(ellipse);
        }
        var disk = new Ellipse {
            Width=84, Height=84, Fill=new LinearGradientBrush(Color.FromRgb(255,199,225),Color.FromRgb(254,70,152),63)
        };
        Canvas.SetLeft(disk,385); Canvas.SetTop(disk,55); rings.Children.Add(disk);
        for (int j=0;j<3;j++)
        {
            var orbit = new Ellipse { Width=108+42*j,Height=108+42*j,
                Stroke=j==0?BrushOf("#FFE3F2"):pink, StrokeThickness=j==0?3.5:1.6,Opacity=j==0?1:.52 };
            Canvas.SetLeft(orbit,373-21*j);Canvas.SetTop(orbit,43-21*j);rings.Children.Add(orbit);
        }
        }
        if (stripes!=null)
        {
        for (int i=0;i<27;i++)
        {
            var x=268+i*12;
            var f=Math.Max(.08,1-Math.Abs((i-15)/16d));
            var h=13+f*(62+49*Math.Cos(i*.5)+24*Math.Sin(i*.87));
            var poly = new Polygon { Points = new PointCollection {
                new(x-h*.21,92+h*.5), new(x+4-h*.21,92+h*.5), new(x+4+h*.21,92-h*.5), new(x+h*.21,92-h*.5)},
                Fill=orange,Opacity=.14+f*.42 };
            stripes.Children.Add(poly);
        }
        for (int i=0; i<3; i++)
        {
            double x=378+i*39;
            var poly = new Polygon { Points = new PointCollection {
                new(x-23,36),new(x+6,36), new(x+41,92), new(x+6,148),new(x-23,148),new(x+12,92)},
                Fill=new LinearGradientBrush(Color.FromRgb(255,208,141),Color.FromRgb(255,130,38),82),
                Opacity=.4+i*.29 };
            stripes.Children.Add(poly);
        }
        }
    }

    static (bool Open, bool Focused) Find(string name, uint pid)
    {
        var processes=Process.GetProcessesByName(name);
        try { return (processes.Length!=0, processes.Any(p=>p.Id==pid)); }
        finally { foreach(var p in processes)p.Dispose(); }
    }

    static bool LegacyIsOpen() => Find("LazerLinkUI",0).Open ||
        Find("LazerLink-CS2",0).Open || Find("LazerLink",0).Open;

    enum TosuFiles { Ready, MissingPackage, IncompleteExtraction }
    enum DashboardAction { None, ShowTosuHelp, ChooseDevice, OpenProfile }
    DashboardAction dashboardAction;
    string tosuHelp = "";

    // An existence check for dashboard guidance only. The profile still verifies the bundled files.
    static TosuFiles ReadTosuFiles()
    {
        var root=FsPath.Combine(AppContext.BaseDirectory,"games","osu","tosu");
        if(!Directory.Exists(root))return TosuFiles.IncompleteExtraction;
        if(!File.Exists(FsPath.Combine(root,"tosu.exe")))return TosuFiles.MissingPackage;
        return File.Exists(FsPath.Combine(root,"tosu.env"))?TosuFiles.Ready:TosuFiles.IncompleteExtraction;
    }

    bool CanChooseGlobalDevice()
    {
        try { return devicePanel?.SupportsSelection==true && string.IsNullOrWhiteSpace(devicePanel.SelectedDeviceName); }
        catch {return false;}
    }

    void Refresh()
    {
        if(!started||closed)return;
        if(LiveShell.Visibility==Visibility.Visible){LiveState();return;}
        bool legacy=false, osuOn=false, csOn=false, central=false;
        processCheckFailed=false;
        if(!preview)
        {
            try
            {
                _=GetWindowThreadProcessId(GetForegroundWindow(),out var pid);
                var osuGame=Find("osu!",pid);var csGame=Find("cs2",pid);
                legacy=LegacyIsOpen(); central=Find("intiface_central",0).Open;
                osuOn=osuGame.Open;csOn=csGame.Open;
                if(!preserveCatalogProfile&&AutoPick.IsChecked==true&&!busy&&Overlay.Visibility!=Visibility.Visible&&UpdateOverlay.Visibility!=Visibility.Visible&&DevicesOverlay.Visibility!=Visibility.Visible)
                {
                    var game=osuGame.Focused?"osu":csGame.Focused?"cs2":null;
                    if(game!=null && cards.TryGetValue(game,out var card) && card.Card.IsChecked!=true)
                    { card.Card.IsChecked=true;return; }
                }
            }
            catch {processCheckFailed=true;legacy=true;}
        }
        var tosu=ReadTosuFiles();
        var osuAvailable=tosu==TosuFiles.Ready;
        tosuHelp=tosu==TosuFiles.MissingPackage?
            "tosu не найден в комплекте. Скачай полный архив PulseDeck.":
            "Папка tosu не распакована полностью. Распакуй ZIP целиком.";
        foreach(var (id,card) in cards)
        {
            var gameRunning=id=="osu"?osuOn:id=="cs2"&&csOn;
            bool available=id!="osu"||osuAvailable;
            card.Status.Text=!available?(tosu==TosuFiles.MissingPackage?"В комплекте нет tosu":"Нужно распаковать ZIP"):gameRunning?"Игра запущена":"Встроенный профиль";
            card.Dot.Fill=!available?Amber:Green;
        }
        bool osu=selected?.GameId=="osu", cs=selected?.GameId=="cs2", ready=selected!=null&&(!osu||osuAvailable);
        ModuleTitle.Text=selected?.Title??"Нет профиля";
        ModuleInfo.Text=osu?(osuAvailable?"tosu запускается в фоне":tosuHelp):cs?"Урон и три ритма для смерти":"Встроенный игровой профиль";
        ModuleInfo.Foreground=ready?Gray:Amber;
        GameTitle.Text=cs?"Связь с CS2":"Окно игры";
        GameInfo.Text=cs?"Настройка GSI внутри профиля":osuOn?"osu! открыта · используй lazer":"Открой игру обычным способом";
        ShowEngineStatus(central);
        dashboardAction=busy||legacy||processCheckFailed||blockedUntilRestart||selected==null?DashboardAction.None:
            !ready?DashboardAction.ShowTosuHelp:CanChooseGlobalDevice()?DashboardAction.ChooseDevice:DashboardAction.OpenProfile;
        ActionNote.Text=blockedUntilRestart?"Профили заблокированы до перезапуска PulseDeck. Проверь, что устройство остановилось.":
            processCheckFailed?"Не удалось проверить открытые приложения. Повтори запуск.":
            legacy?"Закрой отдельный LazerLink перед запуском встроенного профиля.":
            selected==null?"Выбери игру.":
            !ready?tosuHelp:
            dashboardAction==DashboardAction.ChooseDevice?"Устройство можно выбрать заранее. Реакция пока выключена.":
            "Открой профиль. Реакция включается отдельно внутри профиля.";
        Start.IsEnabled=dashboardAction!=DashboardAction.None&&(!preview||dashboardAction!=DashboardAction.ShowTosuHelp);
        StartTitle.Text=busy?"Открываю профиль…":blockedUntilRestart?"Нужен перезапуск":legacy?"Закрой отдельный LazerLink":
            dashboardAction switch
            {
                DashboardAction.ShowTosuHelp=>"Распаковать tosu",
                DashboardAction.ChooseDevice=>"Выбрать устройство",
                _=>"Начать"
            };
        Notice.Text=notice!=null&&Environment.TickCount64<noticeUntil?notice:
            "Сила при открытии до 20%. Предел 50%; до 100% только вручную на этот сеанс. «Стоп» виден в каждом профиле.";
        AutoLabel.Text=AutoPick.IsChecked==true?"Автовыбор по окну игры":"Ручной выбор";
        AutoDot.Fill=AutoPick.IsChecked==true?Green:Gray;
    }

    void ShowEngineStatus(bool centralOpen)
    {
        // Dashboard and --check never start the service or look for a device.
        EngineTitle.Text="Intiface Central";
        EngineInfo.Text=centralOpen?"Central открыт · проверь Start Engine":"Внешний движок · нажми Start Engine";
        if(preview)return;
        try
        {
            var backend=DeviceBackend.Shared;
            if(!backend.BuiltInPackaged)return;
            EngineTitle.Text="Intiface";
            var status=backend.StatusText;
            EngineInfo.Text=string.IsNullOrWhiteSpace(status)?"Режим зависит от комплекта":status;
        }
        catch
        {
            EngineTitle.Text="Intiface";
            EngineInfo.Text="Не удалось проверить состояние движка";
        }
    }

    void LiveState()
    {
        GoHome.IsEnabled=!busy && session.Fault==null;
        Panic.IsEnabled=!busy && session.View!=null && session.Fault==null;
        ProfileView.IsEnabled=!busy&&session.Fault==null;
        if(session.Fault!=null)
            ProfileNote.Text="Не удалось безопасно завершить профиль. Отключи устройство физически. Если оно уже выключено, закрой PulseDeck обычным способом.";
    }

    void Notify(string text){notice=text;noticeUntil=Environment.TickCount64+10000;Notice.Text=text;}
    void AutoChanged(object sender,RoutedEventArgs e){if(started)Refresh();}
    void KeyPressed(object sender, KeyEventArgs e)
    {
        if(e.Key!=Key.Escape)return;
        if(profileCatalogOpening){profileCatalogOpening=false;e.Handled=true;}
        else if(DevicesOverlay.Visibility==Visibility.Visible){ShowDevices(false);e.Handled=true;}
        else if(UpdateOverlay.Visibility==Visibility.Visible){ShowUpdates(false);e.Handled=true;}
        else if(Overlay.Visibility==Visibility.Visible){ShowHelp(false);e.Handled=true;}
        else if(LiveShell.Visibility==Visibility.Visible&&!busy){e.Handled=true;_ = Disarm();}
    }
    void ShowHelp(bool show)
    {
        Home.IsEnabled=!show;
        Overlay.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!preview){if(show)Dismiss.Focus();else HelpButton.Focus();}
    }
    void OpenHelp(object sender,RoutedEventArgs e)
    {
        if(UpdateOverlay.Visibility!=Visibility.Visible&&DevicesOverlay.Visibility!=Visibility.Visible)ShowHelp(true);
    }
    void ShowUpdates(bool show)
    {
        // This build intentionally has no update runner or production trust anchor.
        // Never offer a handoff while a profile is mounted or still closing.
        if(show&&(busy||closed||session.Active!=null||session.View!=null||
            Overlay.Visibility==Visibility.Visible||DevicesOverlay.Visibility==Visibility.Visible||LiveShell.Visibility==Visibility.Visible))return;
        if(!show&&UpdateOverlay.Visibility!=Visibility.Visible)return;
        if(!show&&updateRunning)
        {
            if(!updateExitQueued)updateCancellation?.Cancel();
            return;
        }
        if(show)UpdateAction.Visibility=updateTransport?.ProductionReady==true?Visibility.Visible:Visibility.Collapsed;
        if(show&&!updateReleaseAttempted&&updateTransport?.ProductionReady==true)
        {
            UpdateBadge.Text="РУЧНОЙ ЗАПУСК";
            UpdateHeadline.Text="Проверка обновления";
            UpdateDetails.Text="PulseDeck проверит подписанный выпуск, подготовит его в отдельной папке и только потом запросит собственный перезапуск.";
            UpdateAction.IsEnabled=true;
            System.Windows.Automation.AutomationProperties.SetHelpText(UpdateAction,
                "Проверить и скачать подписанный выпуск после выхода из игры.");
        }
        UpdateOverlay.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        Home.IsEnabled=!show;
        if(!preview){if(show)DismissUpdates.Focus();else UpdateButton.Focus();}
    }
    void OpenUpdates(object sender,RoutedEventArgs e)=>ShowUpdates(true);
    void CloseUpdates(object sender,RoutedEventArgs e)=>ShowUpdates(false);

    bool IsIdleForUpdate()
    {
        if(preview||closed||busy||blockedUntilRestart||session.Fault!=null||session.Active!=null||
            session.View!=null||LiveShell.Visibility==Visibility.Visible||
            UpdateOverlay.Visibility!=Visibility.Visible)return false;
        try { return !Find("osu!",0).Open&&!Find("cs2",0).Open&&!LegacyIsOpen(); }
        catch {return false;}
    }

    async void ApplyUpdateClicked(object sender,RoutedEventArgs e)
    {
        if(updateRunning||updateReleaseAttempted||UpdateAction.IsEnabled!=true||updateTransport?.ProductionReady!=true||
            preview||closed||UpdateOverlay.Visibility!=Visibility.Visible)return;
        if(!IsIdleForUpdate())
        {
            UpdateHeadline.Text="Сначала заверши игру";
            UpdateDetails.Text="PulseDeck не закрывает игры или активный профиль для обновления.";
#if PULSEDECK_OTA_WPF_FIXTURE
            HostedUpdateFinished?.Invoke(RestartOutcome.NotIdle);
#endif
            return;
        }
        updateRunning=true;
        using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(10));
        updateCancellation=cancel;
        UpdateAction.IsEnabled=false;
        DismissUpdates.Content="Отмена";
        UpdateHeadline.Text="Проверяю обновление…";
        UpdateDetails.Text="Пока проверка не закончится, текущая папка PulseDeck останется нетронутой.";
        try
        {
            using var self=Process.GetCurrentProcess();
            var origin=new RestartOrigin(self.Id,self.StartTime.ToUniversalTime().Ticks);
            var controller=new UpdateRestart(AppContext.BaseDirectory);
            var outcome=await controller.PrepareAfterClickAsync(true,origin,new ShellRestartOps(this,updateTransport),cancel.Token);
#if PULSEDECK_OTA_WPF_FIXTURE
            HostedUpdateFinished?.Invoke(outcome);
#endif
            if(outcome==RestartOutcome.WaitingForOriginal)
            {
                UpdateHeadline.Text="Обновление готово к запуску";
                UpdateDetails.Text="Новая версия сможет открыться только после завершения этой копии PulseDeck.";
                return;
            }
            UpdateHeadline.Text=outcome switch
            {
                RestartOutcome.NothingAvailable=>"Нет нового выпуска",
                RestartOutcome.NotIdle=>"Игра или другой профиль всё ещё открыт",
                RestartOutcome.UntrustedCandidate=>"Подпись или файлы не прошли проверку",
                RestartOutcome.Cancelled=>"Обновление отменено",
                _=>"Обновление не применено"
            };
            UpdateDetails.Text="PulseDeck продолжает работать из текущей папки. Прежний ярлык не менялся.";
        }
        catch
        {
#if PULSEDECK_OTA_WPF_FIXTURE
            HostedUpdateFinished?.Invoke(RestartOutcome.PreparationFailed);
#endif
            UpdateHeadline.Text="Не удалось подготовить безопасный перезапуск";
            UpdateDetails.Text="Прежняя папка и ярлык остались без изменений.";
        }
        finally
        {
            updateCancellation=null;
            updateRunning=false;
            DismissUpdates.Content="К профилям";
            UpdateAction.IsEnabled=!updateReleaseAttempted&&!updateExitQueued&&updateTransport?.ProductionReady==true;
            if(updateReleaseAttempted&&!updateExitQueued)
                UpdateDetails.Text="Перезапуск не подтверждён. Прежняя версия осталась на месте. Для новой попытки закрой и открой PulseDeck вручную.";
        }
    }

    private sealed class ShellRestartOps(MainWindow owner,IRestartTransport transport):IRestartPreparation
    {
        public bool ProductionReady=>transport.ProductionReady;
        public Task<bool> IsIdleAsync(CancellationToken token)
        {token.ThrowIfCancellationRequested();return Task.FromResult(owner.IsIdleForUpdate());}
        public Task<ApprovedUpdate?> StageClickedUpdateAsync(CancellationToken token)=>transport.StageClickedUpdateAsync(token);
        public Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate offer,CancellationToken token)=>transport.VerifySiblingAsync(offer,token);
        public Task<IPreparedRestartWaiter?> PrepareWaiterAsync(RestartGrant grant,CancellationToken token)=>transport.PrepareWaiterAsync(grant,token);
        public async Task<bool> DrainProfileAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return owner.IsIdleForUpdate()&&await owner.session.StopAsync()&&await owner.ReleaseDeviceCatalogAsync()&&owner.IsIdleForUpdate();
        }
        public Task<bool> ReleaseAndRequestOwnShutdownAsync(IPreparedRestartWaiter waiter,CancellationToken token)
        {
            if(!owner.IsIdleForUpdate()||owner.updateReleaseAttempted||Application.Current is not App app)
                return Task.FromResult(false);
            // Reserve the only local restart request on the GUI Dispatcher before
            // granting RELEASE. Closing interception continues to cancel ordinary
            // close while release is pending. No game/device is ever closed.
            var result=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _=owner.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if(!owner.IsIdleForUpdate()||!owner.updateRunning||token.IsCancellationRequested)
                    {result.TrySetResult(false);return;}
                    owner.updateReleaseAttempted=true;
                    app.LatchUnconfirmedUpdateRelease();
                    // An ACK can be lost after the helper received RELEASE. In that case
                    // this process must never later exit zero or attempt another handoff.
                    if(!await waiter.ReleaseScheduledShutdownAsync(token)||token.IsCancellationRequested||!owner.IsIdleForUpdate())
                    {result.TrySetResult(false);return;}
                    owner.updateExitQueued=true;
                    _=owner.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if(!owner.IsIdleForUpdate())
                        {
                            owner.updateExitQueued=false;
                            owner.UpdateHeadline.Text="Перезапуск отменён: открыта игра или профиль";
                            owner.UpdateDetails.Text="Прежняя версия осталась на месте. Для новой попытки закрой и открой PulseDeck вручную.";
                            return;
                        }
                        app.ConfirmReleasedUpdateShutdown();
                        try {owner.Close();}
                        catch
                        {
                            app.LatchUnconfirmedUpdateRelease();
                            owner.updateExitQueued=false;
                        }
                    }));
                    result.TrySetResult(true);
                }
                catch{result.TrySetResult(false);}
            }));
            return result.Task;
        }
    }
    void CloseHelp(object sender,RoutedEventArgs e)=>ShowHelp(false);


    bool CanAutoOpenProfile()=>!preview&&autoProfileOptIn&&started&&IsLoaded&&IsVisible&&IsEnabled&&Opacity>0&&
        WindowState!=WindowState.Minimized&&!closed&&!allowClose&&!busy&&!blockedUntilRestart&&!processCheckFailed&&
        !profileCatalogOpening&&!deviceScanBusy&&!devicePanelClosePending&&!deviceWindowClosePending&&
        !updateRunning&&!updateExitQueued&&!updateReleaseAttempted&&session.Active==null&&session.View==null&&
        session.Fault==null&&ProfileView.Content==null&&Dashboard.Visibility==Visibility.Visible&&
        LiveShell.Visibility!=Visibility.Visible&&Home.IsEnabled&&Overlay.Visibility!=Visibility.Visible&&
        UpdateOverlay.Visibility!=Visibility.Visible&&DevicesOverlay.Visibility!=Visibility.Visible;

    async void LauncherTick(object? sender,EventArgs e)
    {
        Refresh();
        if(!CanAutoOpenProfile())return;
        try
        {
            if(LegacyIsOpen()||ReadForegroundGame() is not { } game||
                !AutoProfileAttempts.Eligible(game,autoProfileOptIn,true,false,
                    game.GameId!="osu"||ReadTosuFiles()==TosuFiles.Ready))return;
            await OpenSelectedProfileAsync(automaticGame:game);
        }
        catch { /* An uncertain foreground image or inaccessible process never opens a profile. */ }
    }

    static AutoGameIdentity? ReadForegroundGame()
    {
        IntPtr window=GetForegroundWindow();
        if(window==IntPtr.Zero||GetWindowThreadProcessId(window,out uint pid)==0||pid==0||pid>int.MaxValue)
            return null;
        using var process=Process.GetProcessById((int)pid);
        var game=ReadGameIdentity(process);
        return GetForegroundWindow()==window&&GetWindowThreadProcessId(window,out uint again)!=0&&again==pid?game:null;
    }

    static AutoGameIdentity? ReadGameIdentity(Process process)
    {
        var name=process.ProcessName;
        if(!string.Equals(name,"osu!",StringComparison.OrdinalIgnoreCase)&&
            !string.Equals(name,"cs2",StringComparison.OrdinalIgnoreCase))return null;
        long startedAt=process.StartTime.ToUniversalTime().Ticks;
        var image=process.MainModule;
        if(image==null||!FsPath.IsPathFullyQualified(image.FileName)||
            FsPath.GetPathRoot(image.FileName) is not {Length:3} drive||drive[1]!=':'||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable))return null;
        string? game=null;
        if(string.Equals(name,"osu!",StringComparison.OrdinalIgnoreCase)&&
            string.Equals(FsPath.GetFileName(image.FileName),"osu!.exe",StringComparison.OrdinalIgnoreCase)&&
            string.Equals(image.FileVersionInfo.ProductName,"osu!(lazer)",StringComparison.OrdinalIgnoreCase))
            game="osu"; // stable uses the same executable name, not this official product marker.
        else if(string.Equals(name,"cs2",StringComparison.OrdinalIgnoreCase)&&
            image.FileName.EndsWith(@"\game\bin\win64\cs2.exe",StringComparison.OrdinalIgnoreCase))
            game="cs2";
        return game!=null&&!process.HasExited?new AutoGameIdentity(game,process.Id,startedAt):null;
    }

    void RememberDismissedGame()
    {
        if(preview||!autoProfileOptIn||session.Active is not {GameId:"osu" or "cs2"} active)return;
        try
        {
            var processes=Process.GetProcessesByName(active.GameId=="osu"?"osu!":"cs2");
            try
            {
                foreach(var process in processes)
                    try
                    {
                        if(ReadGameIdentity(process) is { } game&&game.GameId==active.GameId)
                            _=autoProfileAttempts.TryOnce(game);
                    }
                    catch { /* A game can close or recycle its window while the list is read. */ }
            }
            finally {foreach(var process in processes)process.Dispose();}
        }
        catch{}
    }

    static string AutoOpenPreferencePath()
    {
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if(!FsPath.IsPathFullyQualified(local)||new DriveInfo(FsPath.GetPathRoot(local)!).DriveType!=DriveType.Fixed)
            throw new IOException("Нельзя открыть локальные настройки PulseDeck.");
        return FsPath.Combine(local,"PulseDeck","open-game-profile.flag");
    }

    static void CheckAutoOpenPreferencePath(string path)
    {
        for(string? dir=FsPath.GetDirectoryName(path);dir!=null;dir=FsPath.GetDirectoryName(dir))
            if(Directory.Exists(dir)&&(File.GetAttributes(dir)&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
                throw new IOException("Папка настроек является ссылкой.");
        if(File.Exists(path)&&(File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
            throw new IOException("Файл настроек является ссылкой.");
    }

    void LoadAutoOpenProfile()
    {
        if(preview||autoProfilePreferenceLoaded)return;
        autoProfilePreferenceLoaded=true;
        changingAutoProfilePreference=true;
        try
        {
            string path=AutoOpenPreferencePath();
            CheckAutoOpenPreferencePath(path);
            if(File.Exists(path))
            {
                using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                autoProfileOptIn=file.Length==1&&file.ReadByte()==(byte)'1'&&file.ReadByte()==-1;
            }
        }
        catch {autoProfileOptIn=false;}
        finally
        {
            AutoOpenProfile.IsChecked=autoProfileOptIn;
            AutoOpenProfile.IsEnabled=true;
            changingAutoProfilePreference=false;
        }
    }

    void AutoOpenProfileChanged(object sender,RoutedEventArgs e)
    {
        if(preview||closed||!autoProfilePreferenceLoaded||changingAutoProfilePreference)return;
        bool enable=AutoOpenProfile.IsChecked==true;
        autoProfileOptIn=false;
        try
        {
            string path=AutoOpenPreferencePath();
            CheckAutoOpenPreferencePath(path);
            string folder=FsPath.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            CheckAutoOpenPreferencePath(path);
            string temp=FsPath.Combine(folder,FsPath.GetRandomFileName());
            bool owned=false;
            try
            {
                using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    owned=true;
                    file.WriteByte(enable?(byte)'1':(byte)'0');
                    file.Flush(true);
                }
                CheckAutoOpenPreferencePath(path);
                File.Move(temp,path,overwrite:true);
                owned=false;
            }
            finally{if(owned)try{File.Delete(temp);}catch{}}
            autoProfileOptIn=enable;
            AutoOpenProfileHint.Text=AutoOpenProfileHelp;
        }
        catch
        {
            changingAutoProfilePreference=true;
            try{AutoOpenProfile.IsChecked=false;}
            finally{changingAutoProfilePreference=false;}
            AutoOpenProfileHint.Text="Не удалось сохранить выбор. До закрытия PulseDeck автооткрытие выключено.";
        }
    }

    void Mount(bool focus=true)
    {
        var active=session.Active ?? throw new InvalidOperationException("Профиль не выбран.");
        ProfileHeadline.Text=active.Title;
        ProfileHeadline.Foreground=BrushOf(active.AccentHex);
        ProfileSubheading.Text=active.ShortDescription;
        ProfileNote.Text="Стоп отключает реакцию. После потери фокуса или связи включи её снова вручную.";
        ProfileView.Content=session.View??throw new InvalidOperationException("Профиль недоступен.");
        Dashboard.Visibility=Visibility.Collapsed;
        LiveShell.Visibility=Visibility.Visible;
        LiveState();
        if(!preview&&focus)GoHome.Focus();
    }

    async void RunProfile(object sender,RoutedEventArgs e)=>await OpenSelectedProfileAsync();

    async void ContinueWithoutDevice(object sender,RoutedEventArgs e)
    {
        if(OpenProfileWithoutDevice.Visibility!=Visibility.Visible||!OpenProfileWithoutDevice.IsEnabled||
            DevicesOverlay.Visibility!=Visibility.Visible||deviceScanBusy||deviceCatalogRoute is not { } route)return;
        ShowDevices(false);
        await OpenSelectedProfileAsync(withoutDevice:true,route:route);
    }

    async Task OpenSelectedProfileAsync(bool withoutDevice=false,DeviceCatalogRoute? route=null,AutoGameIdentity? automaticGame=null)
    {
        if(preview||busy||closed||updateRunning||deviceScanBusy||UpdateOverlay.Visibility==Visibility.Visible||DevicesOverlay.Visibility==Visibility.Visible)return;
        if(automaticGame is { } initial&&(!CanAutoOpenProfile()||ReadForegroundGame()!=initial||
            (initial.GameId=="osu"&&ReadTosuFiles()!=TosuFiles.Ready)))return;
        string? id=automaticGame?.GameId??route?.GameId??selected?.GameId;
        if(id==null||!RefreshPinnedCatalogProfile(id)||!Start.IsEnabled)return;
        if(dashboardAction==DashboardAction.ShowTosuHelp)
        {
            Notify(tosuHelp);
            return;
        }
        if(dashboardAction==DashboardAction.ChooseDevice&&!withoutDevice&&automaticGame==null)
        {
            ShowDevices(true,route??new DeviceCatalogRoute(id,false));
            return;
        }
        if(dashboardAction!=DashboardAction.OpenProfile&&dashboardAction!=DashboardAction.ChooseDevice)return;
        if(automaticGame is { } queued&&(ReadForegroundGame()!=queued||!autoProfileAttempts.TryOnce(queued)))return;
        busy=true;
        Home.IsEnabled=false;
        Refresh();
        try
        {
            if(LegacyIsOpen()){Notify("Закрой отдельный LazerLink и попробуй снова.");return;}
            if(!await session.SelectAsync(id,false))
            {Notify("Не удалось открыть встроенный профиль. "+session.Fault);return;}
            if(automaticGame is { } accepted&&(ReadForegroundGame()!=accepted||LegacyIsOpen()))
            {
                if(!await session.StopAsync())blockedUntilRestart=true;
                return;
            }
            Mount(focus:automaticGame==null);
            // The profile can claim the shared catalog; stale dashboard rows cannot re-select it.
            SetDeviceRows(Array.Empty<DeviceBackend.DeviceCatalogItem>());
            ProfileNote.Text="Подготавливаю профиль…";
            if(!await session.ActivateAsync())
            {
                if(session.View==null)
                {blockedUntilRestart=true;ShowDashboard();Notify(session.Fault??"Профиль не запустился.");}
                else ProfileNote.Text="Не удалось запустить профиль. Вернись к списку игр.";
            }
            else
            {
                if(route is { } destination)
                {
                    if(session.View is CsProfile.CsPane cs)cs.ResumeGuideFromCatalog(withoutDevice,destination.SetupConfirmed);
                    else if(session.View is OsuProfile.OsuPane osu)osu.ResumeGuideFromCatalog(withoutDevice);
                }
                bool deviceChosen=session.View?.FindName("Devices") is ComboBox {SelectedItem:ComboBoxItem {Tag:not null}};
                ProfileNote.Text=automaticGame!=null&&!deviceChosen?
                    "Устройство не выбрано. Закончи настройку игры и выбери его в профиле. Реакция выключена.":
                    "Стоп отключает реакцию. После потери фокуса или связи включи её снова вручную.";
            }
        }
        catch
        {
            try { await session.StopAsync(); }catch { }
            if(session.View==null)ShowDashboard();
            Notify("Не удалось открыть профиль. Распакуй PulseDeck целиком и попробуй снова.");
        }
        finally{busy=false;Home.IsEnabled=true;Refresh();}
    }

    void ShowDashboard()
    {
        ProfileView.Content=null;
        LiveShell.Visibility=Visibility.Collapsed;
        Dashboard.Visibility=Visibility.Visible;
        Refresh();
    }

    async void ReturnHome(object sender,RoutedEventArgs e)=>await GoBack();
    async Task GoBack()
    {
        if(busy||closed)return;
        // Suppress reopening this same process after Back or a cancelled picker.
        RememberDismissedGame();
        busy=true;LiveState();
        try
        {
            ProfileNote.Text="Останавливаю реакцию и закрываю профиль…";
            if(await session.StopAsync())ShowDashboard();
            else {blockedUntilRestart=true;LiveState();}
        }
        catch {ProfileNote.Text="Не удалось остановить профиль. Проверь устройство.";}
        finally {busy=false;Refresh();}
    }

    async void StopResponse(object sender,RoutedEventArgs e)=>await Disarm();
    async Task Disarm()
    {
        if(busy||closed||session.View==null)return;
        busy=true;LiveState();
        try
        {
            ProfileNote.Text="Останавливаю реакцию…";
            if(await session.DisarmAsync())ProfileNote.Text="Реакция остановлена. Включить её снова можно вручную.";
            else
            {
                blockedUntilRestart=true;
                if(session.View==null){ ShowDashboard(); Notify(session.Fault??"Не удалось подтвердить остановку. Проверь устройство."); }
                else ProfileNote.Text="Не удалось подтвердить остановку. Проверь устройство.";
            }
        }
        catch {ProfileNote.Text="Не удалось подтвердить остановку. Проверь устройство.";}
        finally {busy=false;Refresh();}
    }

    async void HandleClose(object? sender, CancelEventArgs e)
    {
        if(updateRunning&&!updateExitQueued)
        {
            e.Cancel=true;
            updateCancellation?.Cancel();
            return;
        }
        if(allowClose||closed)return;
        if(deviceScanBusy)
        {
            e.Cancel=true;
            deviceWindowClosePending=true;
            deviceScanCancellation?.Cancel();
            return;
        }
        if(!busy&&session.View==null&&!deviceCatalogTouched)return;
        e.Cancel=true;
        if(busy)return;
        busy=true;LiveState();
        try
        {
            ProfileNote.Text="Закрываю профиль…";
            if(await session.StopAsync()&&await ReleaseDeviceCatalogAsync())
            {
                allowClose=true;
                _=Dispatcher.BeginInvoke(new Action(Close));
            }
            else ReportCloseFailure("Не удалось подтвердить остановку. Для безопасности отключи устройство физически.");
        }
        catch {ReportCloseFailure("Не удалось безопасно остановить подключение. Проверь устройство.");}
        finally {busy=false;if(!closed){LiveState();RefreshDevicePanel();}}
    }

    internal async Task PreparePreviewAsync(string choice)
    {
        if(!preview)throw new InvalidOperationException();
        if(choice=="devices"&&(DevicesOverlay.Visibility!=Visibility.Visible||ScanDevicesButton.IsEnabled||
            SelectDeviceButton.IsEnabled||DeviceList.Items.Count!=0||Home.IsEnabled||session.Active!=null||session.View!=null))
            throw new InvalidOperationException("Device preview must be inert.");
        if(choice=="updates"&&(UpdateOverlay.Visibility!=Visibility.Visible||UpdateAction.IsEnabled||
            Dashboard.Visibility!=Visibility.Visible||Home.IsEnabled||session.Active!=null||session.View!=null||
            Application.Current.Windows.Count!=1))
            throw new InvalidOperationException("Updates preview must be inert.");
        if(choice=="switch")
        {
            if(!await session.SelectAsync("osu",true))throw new InvalidOperationException("osu");
            Mount();var oldOsu=session.View;
            if(oldOsu==null||!await session.ActivateAsync()||!await session.SelectAsync("cs2",true))
                throw new InvalidOperationException("osu → cs2");
            Mount();var oldCs=session.View;
            if(oldCs==null||ReferenceEquals(oldOsu,oldCs)||!await session.ActivateAsync()||
                !await session.SelectAsync("osu",true))throw new InvalidOperationException("cs2 → osu");
            Mount();
            if(session.Active?.GameId!="osu"||ReferenceEquals(oldOsu,session.View)||!await session.ActivateAsync()||
                Application.Current.Windows.Count!=1||VisibleProfileCount()!=1)
                throw new InvalidOperationException("duplicate pane");
            return;
        }
        if(choice is "osu-pane" or "cs2-pane")
        {
            if(!await session.SelectAsync(choice[..^5],true))throw new InvalidOperationException(choice);
            Mount();
            if(!await session.ActivateAsync()||VisibleProfileCount()!=1)throw new InvalidOperationException(choice);
        }
    }

    int VisibleProfileCount()=>ProfileView.Content is FrameworkElement&&LiveShell.Visibility==Visibility.Visible?1:0;
    internal async Task<bool> FinishPreviewAsync()=>await session.StopAsync()&&await ReleaseDeviceCatalogAsync();
}

// Presentation only. This class has no knowledge of the SDK, telemetry,
// settings or authorization; callers pass already-observed adapter state.

internal readonly record struct AutoGameIdentity(string GameId,int ProcessId,long StartedUtcTicks);

internal sealed class AutoProfileAttempts
{
    // Bounded in memory only. Do not retry the same instance after Back, a
    // failed open, switching windows, or PID reuse. Never write game IDs to disk.
    readonly HashSet<AutoGameIdentity> visited=[];
    const int MaxInstances=256;
    static bool IsValid(AutoGameIdentity game)=>(game.GameId is "osu" or "cs2")&&
        game.ProcessId>0&&game.StartedUtcTicks>0&&game.StartedUtcTicks<=DateTime.MaxValue.Ticks;

    internal static bool Eligible(AutoGameIdentity candidate,bool optedIn,bool dashboardVisible,bool blocked,bool tosuReady)
        =>optedIn&&dashboardVisible&&!blocked&&IsValid(candidate)&&(candidate.GameId!="osu"||tosuReady);

    internal bool TryOnce(AutoGameIdentity game)=>IsValid(game)&&visited.Count<MaxInstances&&visited.Add(game);
}

internal enum GuidedStage { Game, Device, Start }

internal readonly record struct GuidedProgress(GuidedStage Stage,bool GameDone,bool DeviceDone,bool Started,bool DrySkip)
{
    internal static GuidedProgress Read(bool gameReady,bool deviceSelected,bool dry,bool skipConfirmed,
        bool editingGame,bool editingDevice,bool active,bool stopping)
    {
        bool setup=gameReady&&!editingGame;
        bool drySkip=dry&&skipConfirmed&&!deviceSelected;
        bool device=setup&&!editingDevice&&(deviceSelected||drySkip);
        var stage=active||stopping?GuidedStage.Start:!setup?GuidedStage.Game:!device?GuidedStage.Device:GuidedStage.Start;
        return new(stage,setup,device,active,drySkip&&device);
    }
}

internal sealed class GuidedProfileFlow
{
    bool skip,editGame,editDevice;
    GuidedProgress? lastPainted;

    internal void RevisitGame()=>editGame=true;
    internal void AcceptGame()=>editGame=false;
    internal void RevisitDevice(){skip=false;editDevice=true;}
    internal void AcceptDevice(){skip=false;editDevice=false;}
    internal void AcceptDry(){skip=true;editDevice=false;}
    internal bool EditingGame=>editGame;

    internal GuidedProgress Read(bool gameReady,bool deviceSelected,bool dry,bool active,bool stopping)
    {
        if(!dry)skip=false;
        return GuidedProgress.Read(gameReady,deviceSelected,dry,skip,editGame,editDevice,active,stopping);
    }

    internal void Paint(GuidedProgress p,TextBlock game,TextBlock device,TextBlock start,
        UIElement gamePanel,UIElement devicePanel,UIElement startPanel,UIElement launch)
    {
        if(lastPainted==p)return;
        lastPainted=p;
        PaintMark(game,1,"Настроить игру",p.GameDone,p.Stage==GuidedStage.Game);
        PaintMark(device,2,"Выбрать устройство",p.DeviceDone,p.Stage==GuidedStage.Device);
        device.ToolTip=p.DrySkip?"Выбрана проверка без устройства.":null;
        PaintMark(start,3,"Начать",p.Started,p.Stage==GuidedStage.Start);
        Show(gamePanel,p.Stage==GuidedStage.Game);
        Show(devicePanel,p.Stage==GuidedStage.Device);
        Show(startPanel,p.Stage==GuidedStage.Start);
        Show(launch,p.Stage==GuidedStage.Start);
        launch.IsEnabled=p.Stage==GuidedStage.Start;
    }

    static void PaintMark(TextBlock mark,int number,string title,bool done,bool active)
    {
        mark.Text=(done?"✓":number.ToString())+"  "+title;
        mark.Opacity=active||done?1:.55;
        mark.FontWeight=active?FontWeights.Bold:FontWeights.SemiBold;
    }

    internal static void Show(UIElement item,bool value)=>item.Visibility=value?Visibility.Visible:Visibility.Collapsed;
}
