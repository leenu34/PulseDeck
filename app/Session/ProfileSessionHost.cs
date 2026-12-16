using System.Windows;
using System.Windows.Threading;

namespace PulseDeck.Session;

// UI-thread host. Individual adapters are trusted code in the reviewed build.
// No profile JSON, update metadata, path or URL can create an active view.
public sealed class ProfileSessionHost
{
    readonly Func<string, GameProfile?> resolve;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly TimeSpan timeout;
    bool busy;
    bool preview;
    bool activated;
    bool quarantined;

    public ProfileSessionHost() : this(ProfileRegistry.Find, TimeSpan.FromSeconds(8)) {}
    internal ProfileSessionHost(Func<string, GameProfile?> resolve, TimeSpan timeout)
        => (this.resolve, this.timeout) = (resolve, timeout);

    public GameProfile? Active { get; private set; }
    public FrameworkElement? View { get; private set; }
    public string? Fault { get; private set; }

    public async Task<bool> SelectAsync(string id, bool previewOnly)
    {
        dispatcher.VerifyAccess();
        if (busy || quarantined) return false;
        var next = resolve(id);
        if (next == null)
        {
            Fault = "Этот игровой профиль не зарегистрирован.";
            return false;
        }
        if (Active == next && preview == previewOnly) return true;
        busy = true;
        try
        {
            if (!await RetireAsync()) return false;
            var view = next.CreateView(previewOnly);
            if (view == null) throw new InvalidOperationException();
            Active = next;
            View = view;
            preview = previewOnly;
            activated = false;
            Fault = null;
            return true;
        }
        catch
        {
            Fault = "Не удалось создать игровой профиль.";
            return false;
        }
        finally { busy = false; }
    }

    // Shell sets the content to View before calling this method. Constructors
    // are inert; only ActivateAsync may begin profile telemetry.
    public async Task<bool> ActivateAsync()
    {
        dispatcher.VerifyAccess();
        if (busy || quarantined || Active == null || View == null) return false;
        if (preview || activated) return true;
        var profile = Active;
        var view = View;
        busy = true;
        try
        {
            await profile.ActivateViewAsync(view).WaitAsync(timeout);
            activated = true;
            return true;
        }
        catch (TimeoutException)
        {
            // An activation that has not settled might acquire resources late.
            // Retire if possible, but never activate a fallback in this process.
            quarantined = true;
            await RetireAsync();
            Fault = "Запуск профиля не подтвердился вовремя. Режим заблокирован до перезапуска PulseDeck.";
            return false;
        }
        catch
        {
            if (await RetireAsync()) Fault = "Не удалось запустить игровой профиль.";
            return false;
        }
        finally { busy = false; }
    }

    // Pause effects, without replacing the mounted pane. This is intentionally
    // separate from retirement, which must close all resources.
    public async Task<bool> DisarmAsync()
    {
        dispatcher.VerifyAccess();
        if (busy || quarantined) return false;
        if (preview || !activated || Active == null || View == null) return true;
        busy = true;
        try
        {
            await Active.DisarmViewAsync(View).WaitAsync(timeout);
            return true;
        }
        catch
        {
            quarantined = true;
            await RetireAsync();
            Fault = "Остановка эффекта не подтверждена. Проверь устройство и перезапусти PulseDeck.";
            return false;
        }
        finally { busy = false; }
    }

    public async Task<bool> StopAsync()
    {
        dispatcher.VerifyAccess();
        if (busy) return false;
        busy = true;
        try { return await RetireAsync(); }
        finally { busy = false; }
    }

    async Task<bool> RetireAsync()
    {
        if (Active == null || View == null) return true;
        try
        {
            await Active.StopViewAsync(View).WaitAsync(timeout);
            Active = null;
            View = null;
            activated = false;
            if (!quarantined) Fault = null;
            return true;
        }
        catch
        {
            quarantined = true;
            Fault = "Остановка старого профиля не подтверждена. Новый профиль заблокирован до перезапуска PulseDeck.";
            return false;
        }
    }
}
