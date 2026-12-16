using System.Collections.ObjectModel;
using System.Windows;
using PulseDeck.CsProfile;
using PulseDeck.OsuProfile;

namespace PulseDeck.Session;

public sealed record GameProfile(
    string GameId,
    string Title,
    string ShortDescription,
    string AccentHex,
    Func<bool, FrameworkElement> CreateView,
    Func<FrameworkElement, Task> ActivateViewAsync,
    Func<FrameworkElement, Task> StopViewAsync,
    Func<FrameworkElement, Task> DisarmViewAsync);

public static class ProfileRegistry
{
    public static IReadOnlyList<GameProfile> Profiles { get; } =
        new ReadOnlyCollection<GameProfile>(new GameProfile[]
        {
            Bind("osu", "osu!lazer", "standard / mania\nTaiko / Catch · без вибрации", "#FC7CBC",
                preview => new OsuPane(preview), pane => pane.ActivateAsync(),
                pane => pane.StopAsync(), pane => pane.DisarmAsync()),
            Bind("cs2", "Counter-Strike 2", "Урон и разные ритмы смерти", "#FFB263",
                preview => new CsPane(preview), pane => pane.ActivateAsync(),
                pane => pane.StopAsync(), pane => pane.DisarmAsync())
        });

    public static GameProfile? Find(string id) =>
        Profiles.FirstOrDefault(x => string.Equals(x.GameId, id, StringComparison.Ordinal));

    // This typed binding is the seam for new reviewed adapters. Data can label
    // or select a known adapter, but cannot supply an executable or a type.
    static GameProfile Bind<T>(string id, string title, string description, string accent,
        Func<bool, T> create, Func<T, Task> activate, Func<T, Task> stop, Func<T, Task> disarm)
        where T : FrameworkElement
        => new(id, title, description, accent, p => create(p), v => activate((T)v),
            v => stop((T)v), v => disarm((T)v));
}
