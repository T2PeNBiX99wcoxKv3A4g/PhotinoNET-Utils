using JetBrains.Annotations;

namespace PhotinoNetUtils.Utils;

/// <summary>
///     How the platform compares file paths. Windows ignores case in file names; Unix does not, so
///     a set or dictionary keyed by path must not fold two different paths into one entry.
/// </summary>
[PublicAPI]
public static class PathComparison
{
    /// <summary>The comparison the running platform uses for paths.</summary>
    public static StringComparison Comparison => ComparisonFor(OperatingSystem.IsWindows());

    /// <summary>The comparer the running platform uses for path-keyed collections.</summary>
    public static StringComparer Comparer => ComparerFor(OperatingSystem.IsWindows());

    /// <summary>The comparison a Windows host (true) or Unix host (false) uses for paths.</summary>
    public static StringComparison ComparisonFor(bool windows) =>
        windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The comparer a Windows host (true) or Unix host (false) uses for path-keyed collections.</summary>
    public static StringComparer ComparerFor(bool windows) =>
        windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether two paths name the same entry under the given platform's rules.</summary>
    public static bool Same(string? first, string? second, bool windows) =>
        string.Equals(first, second, ComparisonFor(windows));

    /// <summary>Whether two paths name the same entry under the running platform's rules.</summary>
    public static bool Same(string? first, string? second) => Same(first, second, OperatingSystem.IsWindows());
}
