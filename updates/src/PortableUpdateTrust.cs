namespace PulseDeck.Updates;

public static class PortableUpdateTrust
{
    public const string Repository = "leenu34/PulseDeck";
    internal const string PublicSpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqbvbk1rgirAHd2wZcd+90gI94aEVl5kBkg6tbK3YRDZqnFFjI8mXQpHCRsh1jiiBk5GFv7+h/k1H+8Atelgiew==";
    // Deliberately disabled pending signed feed publication and independent real restart/rollback verification.
    public static bool ProductionConfigured => false;

    public static PortableUpdateCoordinator? TryCreate(string installedVersion, string executableDirectory,
        string? lastAcceptedVersion = null)
    {
        if (!ProductionConfigured) return null;
        var feed = new ReleaseFeed(Repository, PublicSpkiBase64);
        try { return new(feed, installedVersion, executableDirectory, lastAcceptedVersion); }
        catch { feed.Dispose(); throw; }
    }
}
