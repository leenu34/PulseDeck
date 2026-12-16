using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using PulseDeck.Profiles;
using Path = System.IO.Path;

namespace PulseDeck;

public partial class MainWindow : Window
{
    static readonly string Root = AppContext.BaseDirectory;
    static readonly Brush Green = BrushOf("#86F4CC"), Amber = BrushOf("#FFC175"), Gray = BrushOf("#9098AA");
    readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1250) };
    readonly bool preview;
    bool started, busy, closed, catalogOk, conflict, setupRunning, osuReady, csReady;
    string selected = "osu";
    string? notice;
    long noticeUntil;
    GameProfile osu = GameCatalog.BuiltIn.Single(x => x.Id == "osu");
    GameProfile cs = GameCatalog.BuiltIn.Single(x => x.Id == "cs2");

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);

    static Brush BrushOf(string value)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        b.Freeze();
        return b;
    }

    public MainWindow(bool check, string choice)
    {
        preview = check;
        InitializeComponent();
        DrawArt();
        if (!check)
        {
            var desktop = SystemParameters.WorkArea;
            MinWidth = Math.Min(MinWidth, desktop.Width - 10);
            MinHeight = Math.Min(MinHeight, desktop.Height - 10);
            Width = Math.Min(Width, desktop.Width - 10);
            Height = Math.Min(Height, desktop.Height - 10);
        }
        selected = choice == "cs2" ? "cs2" : "osu";
        (selected == "cs2" ? CsCard : OsuCard).IsChecked = true;
        started = true;
        Refresh();
        if (choice == "help") ShowHelp(true);
        if (!preview)
        {
            timer.Tick += (_, _) => Refresh();
            Loaded += (_, _) => timer.Start();
            Closed += (_, _) => { closed = true; timer.Stop(); };
        }
    }

    // Original artwork. No imported game assets.
    void DrawArt()
    {
        Rings.Clip = Stripes.Clip = new RectangleGeometry(new Rect(0,0,532,184),16,16);
        var pink = BrushOf("#FC7CBC"); var orange = BrushOf("#FFB263");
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
            Rings.Children.Add(ellipse);
        }
        var disk = new Ellipse {
            Width=84, Height=84, Fill=new LinearGradientBrush(Color.FromRgb(255,199,225),Color.FromRgb(254,70,152),63)
        };
        Canvas.SetLeft(disk,385); Canvas.SetTop(disk,55); Rings.Children.Add(disk);
        for (int j=0;j<3;j++)
        {
            var orbit = new Ellipse { Width=108+42*j,Height=108+42*j,
                Stroke=j==0?BrushOf("#FFE3F2"):pink, StrokeThickness=j==0?3.5:1.6,Opacity=j==0?1:.52 };
            Canvas.SetLeft(orbit,373-21*j);Canvas.SetTop(orbit,43-21*j);Rings.Children.Add(orbit);
        }
        for (int i=0;i<27;i++)
        {
            var x=268+i*12;
            var f=Math.Max(.08,1-Math.Abs((i-15)/16d));
            var h=13+f*(62+49*Math.Cos(i*.5)+24*Math.Sin(i*.87));
            var poly = new Polygon { Points = new PointCollection {
                new(x-h*.21,92+h*.5), new(x+4-h*.21,92+h*.5), new(x+4+h*.21,92-h*.5), new(x+h*.21,92-h*.5)},
                Fill=orange,Opacity=.14+f*.42 };
            Stripes.Children.Add(poly);
        }
        for (int i=0; i<3; i++)
        {
            double x=378+i*39;
            var poly = new Polygon { Points = new PointCollection {
                new(x-23,36),new(x+6,36), new(x+41,92), new(x+6,148),new(x-23,148),new(x+12,92)},
                Fill=new LinearGradientBrush(Color.FromRgb(255,208,141),Color.FromRgb(255,130,38),82),
                Opacity=.4+i*.29 };
            Stripes.Children.Add(poly);
        }
    }

    // Observe precisely the known module/game names. No network or device probes.
    static (bool Open, bool Focused) Find(string name, uint pid)
    {
        var processes = Process.GetProcessesByName(name);
        try { return (processes.Length != 0, processes.Any(p => p.Id == pid)); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    static bool IsProfileOpen() => Find("LazerLinkUI",0).Open || Find("LazerLink-CS2",0).Open ||
        Find("LazerLink",0).Open;

    static bool LocalCsKey()
    {
        try
        {
            var token = new FileInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LazerLink-CS2","gsi.token"));
            return token.Exists && token.Length is >= 64 and <= 256;
        }
        catch { return false; }
    }

    void Refresh()
    {
        if (!started || closed) return;
        try
        {
            var games=GameCatalog.Load(Root);
            osu=games.Single(p=>p.Id=="osu"); cs=games.Single(p=>p.Id=="cs2");
            catalogOk=true;
        }
        catch { catalogOk=false; }
        osuReady=catalogOk && osu.ResolveModule(Root)!=null;
        csReady=catalogOk && cs.ResolveModule(Root)!=null;
        bool csSetup=catalogOk && cs.ResolveSetup(Root)!=null;
        bool osuOn=false,csOn=false,central=false,osuOpen=false,csOpen=false,unknown=false;
        conflict=false;
        setupRunning=false;
        if(!preview)
        {
            try
            {
                _=GetWindowThreadProcessId(GetForegroundWindow(),out var pid);
                var osuGame=Find("osu!",pid); var csGame=Find("cs2",pid);
                osuOn=osuGame.Open; csOn=csGame.Open;
                central=Find("intiface_central",0).Open;
                osuOpen=Find("LazerLinkUI",0).Open || Find("LazerLink",0).Open;
                csOpen=Find("LazerLink-CS2",0).Open;
                setupRunning=Find("Настроить CS2",0).Open;
                conflict=osuOpen||csOpen;
                if(AutoPick.IsChecked==true && !busy && Overlay.Visibility!=Visibility.Visible)
                {
                    if(osuGame.Focused) OsuCard.IsChecked=true;
                    else if(csGame.Focused) CsCard.IsChecked=true;
                }
            }
            catch { unknown=true; conflict=true; }
        }
        static string Status(bool ok,bool open,bool active) =>
            open?"Профиль уже открыт":!ok?"Нужна распаковка":active?"Игра запущена":"Профиль найден";
        OsuStatus.Text=Status(osuReady,osuOpen,osuOn);
        CsStatus.Text=Status(csReady,csOpen,csOn);
        OsuDot.Fill=!osuReady?Amber:Green;CsDot.Fill=!csReady?Amber:Green;
        bool first=selected=="osu", ready=first?osuReady:csReady;
        bool key=!preview && !first && LocalCsKey();
        VersionTag.Text="v"+(first?osu.Version:cs.Version);
        ModuleTitle.Text=first?"Профиль osu!lazer":"Профиль CS2";
        ModuleInfo.Text=!catalogOk?"Нет корректного каталога игр":!ready?"Не хватает файлов модуля":
            first?"tosu запускается автоматически":"Урон и три ритма для смерти";
        ModuleInfo.Foreground=ready?Gray:Amber;
        GameTitle.Text=first?"Окно игры":"Связь с CS2";
        GameInfo.Text=first?(osuOn?"osu! открыта · используй lazer":"Открой osu!lazer до начала карты"):
            !csSetup?"Нет утилиты настройки":key?"Ключ найден · нужна проверка":"Настрой GSI при первом запуске";
        Setup.Visibility=first?Visibility.Collapsed:Visibility.Visible;
        Setup.IsEnabled=!busy && !conflict && !setupRunning && csSetup;
        EngineInfo.Text=central?"Приложение открыто · проверь Engine":"Для вибрации нужен Start Engine";
        ActionNote.Text=!catalogOk?"Распакуй папку profiles из исходного ZIP и проверь games.json.":
            !ready?"Распакуй весь архив заново в пустую папку. Не перемещай EXE отдельно.":
            unknown?"Не удалось проверить процессы. Повтори запуск приложения.":
            conflict?"Останови реакцию и закрой открытый LazerLink, прежде чем запускать другой профиль.":
            setupRunning?"Дождись завершения настройки CS2.":
            !first && !key?(csSetup?"Нажми «Настроить». Если CS2 уже открыта, перезапусти её после настройки.":"Распакуй заново папку games/cs2-setup из ZIP."):
            "Силу и события можно изменить в окне профиля. Начни с проверки без вибрации.";
        Start.IsEnabled=!busy && !conflict && !setupRunning && ready && (first || key);
        StartTitle.Text=busy?"Проверяю файлы…":unknown?"Проверка недоступна":conflict?"Профиль уже открыт":
            !ready?"Профиль недоступен":!first && !key?"Сначала настрой CS2":first?"Открыть профиль osu!":"Открыть профиль CS2";
        Notice.Text=notice!=null && Environment.TickCount64<noticeUntil ? notice :
            conflict?"Чтобы остановить реакцию, нажми «Стоп» в профиле. Закрытие PulseDeck не остановит его.":
            "Вибрация включается только вручную. Кнопка «Стоп» находится в окне запущенного профиля.";
        AutoLabel.Text=AutoPick.IsChecked==true?"Автовыбор по окну игры":"Ручной выбор";
        AutoDot.Fill=AutoPick.IsChecked==true?Green:Gray;
    }

    void Notify(string text){notice=text;noticeUntil=Environment.TickCount64+10000;Notice.Text=text;}
    void CardSelected(object sender, RoutedEventArgs e)
    {
        if (!started) return;
        selected=(string)((RadioButton)sender).Tag;
        Refresh();
    }
    void AutoChanged(object sender,RoutedEventArgs e){if(started)Refresh();}
    void KeyPressed(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape && Overlay.Visibility==Visibility.Visible){ShowHelp(false);e.Handled=true;}
    }
    void ShowHelp(bool show)
    {
        Home.IsEnabled=!show;
        Overlay.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if (!preview) { if(show) Dismiss.Focus(); else HelpButton.Focus(); }
    }
    void OpenHelp(object sender,RoutedEventArgs e)=>ShowHelp(true);
    void CloseHelp(object sender,RoutedEventArgs e)=>ShowHelp(false);
    async void RunProfile(object sender,RoutedEventArgs e)=>await Launch(false);
    async void RunSetup(object sender,RoutedEventArgs e)=>await Launch(true);

    async Task Launch(bool setup)
    {
        if (preview || busy || closed) return;
        Refresh();
        if (setup ? selected!="cs2" || !Setup.IsEnabled : !Start.IsEnabled) return;
        var game=selected=="osu"?osu:cs;
        busy=true;
        OsuCard.IsEnabled=CsCard.IsEnabled=HelpButton.IsEnabled=false;
        Refresh();
        try
        {
            string? file=await Task.Run(()=>setup?game.ResolveVerifiedSetup(Root):game.ResolveVerifiedModule(Root));
            if(closed)return;
            if(file==null)
            {
                Notify("Проверка файлов не прошла. Распакуй исходный ZIP полностью в новую папку.");
                return;
            }
            // Serialize final launch checks, even across multiple PulseDeck windows.
            using var gate=new Mutex(false,@"Local\PulseDeck.Launch.v1");
            bool acquired;
            try { acquired=gate.WaitOne(0); } catch(AbandonedMutexException){ acquired=true; }
            if(!acquired){Notify("Другой экземпляр PulseDeck уже открывает профиль.");return;}
            try
            {
                if(IsProfileOpen() || Find("Настроить CS2",0).Open)
                { Notify("Другое окно уже открыто. Закрой профиль или дождись завершения настройки.");return; }
                var path=setup?game.ResolveSetup(Root):game.ResolveModule(Root);
                if(file!=path || (!setup && game.Id=="cs2" && !LocalCsKey()))
                { Notify("Файлы изменились. Проверь распаковку и настройки профиля.");return; }
                using var process=Process.Start(new ProcessStartInfo(file){
                    WorkingDirectory=Path.GetDirectoryName(file)!,UseShellExecute=false });
                if(process==null){Notify("Windows не запустила приложение. Проверь распаковку архива.");return;}
                Notify(setup?"После настройки перезапусти CS2, если игра уже была открыта.":
                    "Открыл профиль. Подключение устройства и остановка доступны в его окне.");
            }
            finally {gate.ReleaseMutex();}
        }
        catch {Notify("Не удалось открыть приложение. Проверь файлы и разрешения Windows. Не отключай защиту.");}
        finally
        {
            if(!closed)
            {
                busy=false;
                OsuCard.IsEnabled=CsCard.IsEnabled=HelpButton.IsEnabled=true;
                Refresh();
            }
        }
    }
}