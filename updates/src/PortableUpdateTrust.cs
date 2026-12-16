#if PULSEDECK_RELEASE_OTA && PULSEDECK_OTA_WPF_FIXTURE
#error The production updater cannot contain the hosted fixture trust path.
#endif
#if PULSEDECK_RELEASE_OTA
using System.Reflection;
#endif

namespace PulseDeck.Updates;

public static class PortableUpdateTrust
{
    public const string Repository = "leenu34/PulseDeck";
    internal const string PublicSpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqbvbk1rgirAHd2wZcd+90gI94aEVl5kBkg6tbK3YRDZqnFFjI8mXQpHCRsh1jiiBk5GFv7+h/k1H+8Atelgiew==";
    // Only the explicit release build can use the fixed repository and pinned key.
    // No preferences, command line, environment, manifest, or fixture can enable it at runtime.
#if PULSEDECK_RELEASE_OTA
    static readonly bool releaseBuild = typeof(PortableUpdateTrust).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(a => string.Equals(a.Key, "PulseDeck.ReleaseOta", StringComparison.Ordinal))
        .Select(a => a.Value ?? string.Empty)
        .SequenceEqual(new[] { "v1" }, StringComparer.Ordinal);
    public static bool ProductionConfigured => releaseBuild;
#else
    public static bool ProductionConfigured => false;
#endif

    public static PortableUpdateCoordinator? TryCreate(string installedVersion, string executableDirectory,
        string? lastAcceptedVersion = null)
    {
        if (!ProductionConfigured) return null;
        var feed = new ReleaseFeed(Repository, PublicSpkiBase64);
        try { return new(feed, installedVersion, executableDirectory, lastAcceptedVersion, AcceptedUpdateFloor.ForProduction()); }
        catch { feed.Dispose(); throw; }
    }

#if PULSEDECK_OTA_WPF_FIXTURE
    // Compiled exclusively into the isolated CI fixture. Normal product builds
    // embed only the release key above. Environment checks are defense in depth,
    // not trust material or a way to turn updates on in a product executable.
    public static PortableUpdateCoordinator CreateHostedFixture(string installedVersion,
        string executableDirectory, byte[] ephemeralSpki, HttpMessageHandler isolatedHandler,
        string? lastAcceptedVersion = null)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Only a hosted Windows update fixture can use isolated release trust.");
        ArgumentNullException.ThrowIfNull(ephemeralSpki);
        ArgumentNullException.ThrowIfNull(isolatedHandler);
        string runnerTemp = Environment.GetEnvironmentVariable("RUNNER_TEMP")
            ?? throw new InvalidOperationException("Hosted fixture scratch absent.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnerTemp));
        PortablePaths.VerifyDirectory(root);
        string installed = PortablePaths.LocalInstall(executableDirectory);
        if (!Path.IsPathFullyQualified(runnerTemp) ||
            !installed.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetDirectoryName(installed), root, StringComparison.OrdinalIgnoreCase) ||
            ephemeralSpki.AsSpan().SequenceEqual(Convert.FromBase64String(PublicSpkiBase64)))
            throw new InvalidOperationException("Fixture paths and key must be isolated from production.");

        var feed = new ReleaseFeed(Repository, ephemeralSpki, TimeProvider.System, isolatedHandler);
        try
        {
            var isolatedFloor = AcceptedUpdateFloor.ForHostedFixture(Path.GetDirectoryName(installed)!);
            return new(feed, installedVersion, installed, lastAcceptedVersion, isolatedFloor);
        }
        catch { feed.Dispose(); throw; }
    }
#endif
}
