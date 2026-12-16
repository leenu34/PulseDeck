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
    readonly Dictionary<string,(RadioButton Card, Ellipse Dot, TextBlock Status)> cards = new(StringComparer.Ordinal);
    GameProfile? selected;
    bool started, busy, closed, allowClose, processCheckFailed, blockedUntilRestart;
    string? notice;
    long noticeUntil;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);

    static SolidColorBrush BrushOf(string value)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        b.Freeze();
        return b;
    }

    public MainWindow(bool check, string choice)
    {
        preview = check;
        InitializeComponent();
        BuildCards();
        if (!check)
        {
            var desktop = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, desktop.Width - 10);
            MinHeight = Math.Min(MinHeight, desktop.Height - 10);
            Width = Math.Min(Width, desktop.Width - 10);
            Height = Math.Min(Height, desktop.Height - 10);
            timer.Tick += (_, _) => Refresh();
            Loaded += (_, _) => timer.Start();
            Closing += HandleClose;
            Closed += (_, _) => { closed = true; timer.Stop(); };
        }
        selected = ProfileRegistry.Find(choice) ?? ProfileRegistry.Profiles.FirstOrDefault();
        if (selected!=null) cards[selected.GameId].Card.IsChecked=true;
        started = true;
        Refresh();
        if (choice=="help") ShowHelp(true);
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

    static bool CanReadTosu() => File.Exists(FsPath.Combine(AppContext.BaseDirectory,"games","osu","tosu","tosu.exe")) &&
        File.Exists(FsPath.Combine(AppContext.BaseDirectory,"games","osu","tosu","tosu.env"));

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
                if(AutoPick.IsChecked==true&&!busy&&Overlay.Visibility!=Visibility.Visible)
                {
                    var game=osuGame.Focused?"osu":csGame.Focused?"cs2":null;
                    if(game!=null && cards.TryGetValue(game,out var card) && card.Card.IsChecked!=true)
                    { card.Card.IsChecked=true;return; }
                }
            }
            catch {processCheckFailed=true;legacy=true;}
        }
        bool osuAvailable=CanReadTosu();
        foreach(var (id,card) in cards)
        {
            var gameRunning=id=="osu"?osuOn:id=="cs2"&&csOn;
            bool available=id!="osu"||osuAvailable;
            card.Status.Text=!available?"Нет tosu в архиве":gameRunning?"Игра запущена":"Встроенный профиль";
            card.Dot.Fill=!available?Amber:Green;
        }
        bool osu=selected?.GameId=="osu", cs=selected?.GameId=="cs2", ready=selected!=null&&(!osu||osuAvailable);
        VersionTag.Text="ALPHA 07";
        ModuleTitle.Text=selected?.Title??"Нет профиля";
        ModuleInfo.Text=osu?(osuAvailable?"tosu запускается в фоне":"Распакуй папку games/osu/tosu"):cs?"Урон и три ритма для смерти":"Встроенный игровой профиль";
        ModuleInfo.Foreground=ready?Gray:Amber;
        GameTitle.Text=cs?"Связь с CS2":"Окно игры";
        GameInfo.Text=cs?"Настройка GSI внутри профиля":osuOn?"osu! открыта · используй lazer":"Открой игру обычным способом";
        EngineInfo.Text=central?"Приложение открыто · проверь Engine":"Для устройства нужен Start Engine";
        ActionNote.Text=blockedUntilRestart?"Профили заблокированы до перезапуска PulseDeck. Проверь, что устройство остановилось.":
            processCheckFailed?"Не удалось проверить открытые приложения. Повтори запуск.":
            legacy?"Закрой отдельный LazerLink перед запуском встроенного профиля.":
            !ready?"Распакуй весь PulseDeck заново в пустую папку. Не перемещай EXE отдельно.":
            "Всё управление находится внутри PulseDeck. Начни с проверки без вибрации.";
        Start.IsEnabled=!busy&&!legacy&&ready&&!processCheckFailed&&!blockedUntilRestart;
        StartTitle.Text=busy?"Открываю профиль…":blockedUntilRestart?"Нужен перезапуск":legacy?"Закрой отдельный LazerLink":
            ready?(osu?"Открыть профиль osu!":cs?"Открыть профиль CS2":"Открыть профиль"):"Профиль недоступен";
        Notice.Text=notice!=null&&Environment.TickCount64<noticeUntil?notice:
            "Сила при открытии до 20%. Предел 50%; до 100% только вручную на этот сеанс. «Стоп» виден в каждом профиле.";
        AutoLabel.Text=AutoPick.IsChecked==true?"Автовыбор по окну игры":"Ручной выбор";
        AutoDot.Fill=AutoPick.IsChecked==true?Green:Gray;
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
        if(Overlay.Visibility==Visibility.Visible){ShowHelp(false);e.Handled=true;}
        else if(LiveShell.Visibility==Visibility.Visible&&!busy){e.Handled=true;_ = Disarm();}
    }
    void ShowHelp(bool show)
    {
        Home.IsEnabled=!show;
        Overlay.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if(!preview){if(show)Dismiss.Focus();else HelpButton.Focus();}
    }
    void OpenHelp(object sender,RoutedEventArgs e)=>ShowHelp(true);
    void CloseHelp(object sender,RoutedEventArgs e)=>ShowHelp(false);

    void Mount()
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
        if(!preview)GoHome.Focus();
    }

    async void RunProfile(object sender,RoutedEventArgs e)
    {
        if(preview||busy||closed||selected==null)return;
        var id=selected.GameId;
        Refresh();
        if(!Start.IsEnabled)return;
        busy=true;
        Home.IsEnabled=false;
        Refresh();
        try
        {
            if(LegacyIsOpen()){Notify("Закрой отдельный LazerLink и попробуй снова.");return;}
            if(!await session.SelectAsync(id,false))
            {Notify("Не удалось открыть встроенный профиль. "+session.Fault);return;}
            Mount();
            ProfileNote.Text="Подготавливаю профиль…";
            if(!await session.ActivateAsync())
            {
                if(session.View==null)
                {blockedUntilRestart=true;ShowDashboard();Notify(session.Fault??"Профиль не запустился.");}
                else ProfileNote.Text="Не удалось запустить профиль. Вернись к списку игр.";
            }
            else ProfileNote.Text="Стоп отключает реакцию. После потери фокуса или связи включи её снова вручную.";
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
        if(allowClose||closed||!busy&&session.View==null)return;
        e.Cancel=true;
        if(busy)return;
        busy=true;LiveState();
        try
        {
            ProfileNote.Text="Закрываю профиль…";
            if(await session.StopAsync())
            {
                allowClose=true;
                _=Dispatcher.BeginInvoke(new Action(Close));
            }
            else ProfileNote.Text="Не удалось подтвердить остановку. Для безопасности отключи устройство физически.";
        }
        catch {ProfileNote.Text="Не удалось остановить профиль. Проверь устройство.";}
        finally {busy=false;if(!closed)LiveState();}
    }

    internal async Task PreparePreviewAsync(string choice)
    {
        if(!preview)throw new InvalidOperationException();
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
    internal Task<bool> FinishPreviewAsync()=>session.StopAsync();
}