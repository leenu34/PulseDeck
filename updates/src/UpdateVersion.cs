using System.Globalization;
using System.Text.RegularExpressions;
using static PulseDeck.Updates.Manifest;

namespace PulseDeck.Updates;

internal readonly record struct UpdateVersion(int Major, int Minor, int Patch, int Alpha)
{
    internal bool IsAlpha => Alpha != 0;
    internal static UpdateVersion Parse(string value)
    {
        Require(value is not null && value.Length <= 35, "Invalid version");
        var m = Regex.Match(value!,
            @"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(?:-alpha\.([1-9][0-9]{0,5}))?\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        Require(m.Success, "Invalid version");
        int Component(int i) => m.Groups[i].Success
            ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        return new(Component(1), Component(2), Component(3), Component(4));
    }

    internal int CompareWithin(UpdateVersion other)
    {
        Require(IsAlpha == other.IsAlpha, "Release channel mismatch");
        return (Major, Minor, Patch, Alpha).CompareTo((other.Major, other.Minor, other.Patch, other.Alpha));
    }

    public override string ToString() => IsAlpha
        ? FormattableString.Invariant($"{Major}.{Minor}.{Patch}-alpha.{Alpha}")
        : FormattableString.Invariant($"{Major}.{Minor}.{Patch}");
}
