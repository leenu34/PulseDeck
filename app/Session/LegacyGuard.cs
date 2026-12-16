using System.Diagnostics;

namespace PulseDeck.Session;

public static class LegacyGuard
{
    static readonly string[] Names = { "LazerLink", "LazerLinkUI", "LazerLink-CS2" };

    internal static bool IsLegacyName(string name) =>
        Names.Contains(name, StringComparer.OrdinalIgnoreCase);

    // Best-effort interop with already-installed legacy programs. Those
    // releases do not all participate in a common cross-process mutex.
    // Re-check at arming and while armed; on enumeration failure, fail closed.
    public static bool IsBlocked()
    {
        try
        {
            foreach (var name in Names)
            {
                var matches = Process.GetProcessesByName(name);
                try { if (matches.Any(p => p.Id != Environment.ProcessId)) return true; }
                finally { foreach (var process in matches) process.Dispose(); }
            }
            return false;
        }
        catch { return true; }
    }
}
