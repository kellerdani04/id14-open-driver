using System.Text.RegularExpressions;

namespace ID14.Setup;

/// <summary>Which copy of the driver package in the Windows driver store is the one just installed.</summary>
public static class PublishedDriver
{
    /// <summary>
    /// The published name (oemNN.inf) in the output of "pnputil /add-driver". The name looks the same in
    /// every Windows language. Null when there is none or more than one, so nothing is concluded from it.
    /// </summary>
    public static string? NameFrom(string pnputilOutput)
    {
        var names = Regex.Matches(pnputilOutput, @"\boem\d+\.inf\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();
        return names.Count == 1 ? names[0] : null;
    }

    /// <summary>The copies to remove: all but the one just added, or none when that one is not known.</summary>
    public static IReadOnlyList<string> Outdated(IEnumerable<string> ours, string? added) =>
        added == null ? [] : ours.Where(n => !n.Equals(added, StringComparison.OrdinalIgnoreCase)).ToList();
}
