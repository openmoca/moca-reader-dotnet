namespace OpenMoca.Reader.Content;

/// <summary>
/// Choosing by language (package spec §5.4): RFC 4647 §3.4 Lookup over a priority list, with MOCA's two additions. At
/// each truncation of a request, a tag equal to it is taken first, then the lowest tag that starts with it and
/// <c>-</c>; and the default representation is tagged with its node's language.
/// </summary>
public static class LocaleLookup
{
    /// <summary>Package spec §5.4: a priority list keeps at most this many entries.</summary>
    public const int MaxEntries = 16;

    /// <summary>Package spec §5.4: a longer entry is dropped (RFC 5646 §4.4.1 suggests 35 characters).</summary>
    public const int MaxTagLength = 35;

    /// <summary>
    /// A request for a locale as a priority list (package spec §5.4): the non-empty entries of at most 35 characters, in
    /// order, at most 16 of them. Null, or a list with no such entry, is no request.
    /// </summary>
    /// <param name="locale">The caller's tags, most preferred first.</param>
    public static IReadOnlyList<string> List(IEnumerable<string?>? locale) => Trimmed(locale).List;

    /// <summary>As <see cref="List"/>, with how many entries were dropped (for <c>S014</c>).</summary>
    /// <param name="locale">The caller's tags, most preferred first.</param>
    public static (IReadOnlyList<string> List, int Dropped) Trimmed(IEnumerable<string?>? locale)
    {
        var all = locale is null ? [] : locale.Where(l => !string.IsNullOrEmpty(l)).Select(l => l!).ToList();
        var list = all.Where(l => l.Length <= MaxTagLength).Take(MaxEntries).ToList();
        return (list, all.Count - list.Count);
    }

    /// <summary>The script subtag of a lower-cased tag (its second subtag when it is four letters), or null.</summary>
    private static string? ScriptOf(string lower)
    {
        var parts = lower.Split('-');
        return parts.Length > 1 && parts[1].Length == 4 && parts[1].All(char.IsAsciiLetter) ? parts[1] : null;
    }

    /// <summary>
    /// Package spec §5.4: for each entry of the priority list, and each truncation of it, the candidate whose tag
    /// equals it, else the candidate with the lowest tag (lower-cased, in code-point order) that starts with it and
    /// <c>-</c>. Tags are compared case-insensitively. A candidate with no tag is never matched here.
    /// </summary>
    /// <typeparam name="T">What is chosen.</typeparam>
    /// <param name="candidates">Each candidate with its tag.</param>
    /// <param name="locale">The priority list.</param>
    /// <returns>The value chosen, or null when no entry finds one.</returns>
    public static T? Lookup<T>(IEnumerable<(string? Tag, T Value)> candidates, IReadOnlyList<string>? locale)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var tagged = candidates.Where(c => !string.IsNullOrEmpty(c.Tag)).Select(c => (Lower: c.Tag!.ToLowerInvariant(), c.Value)).ToList();
        foreach (var range in List(locale))
        {
            // Package spec §5.4: the sibling step is MOCA's addition to RFC 4647; when the entry names a script, a tag
            // in another script is not taken by it.
            var script = ScriptOf(range.ToLowerInvariant());
            foreach (var prefix in Truncations(range))
            {
                foreach (var c in tagged)
                {
                    if (c.Lower == prefix)
                    {
                        return c.Value;
                    }
                }

                var longer = tagged.Where(c => c.Lower.StartsWith(prefix + "-", StringComparison.Ordinal)
                        && (script is null || ScriptOf(c.Lower) is not { } other || other == script))
                    .OrderBy(c => c.Lower, StringComparer.Ordinal)
                    .Select(c => c.Value)
                    .FirstOrDefault();
                if (longer is not null)
                {
                    return longer;
                }
            }
        }

        return null;
    }

    /// <summary>Whether a language tag matches a request: the lookup over that one tag selects it (Reader contract §9).</summary>
    /// <param name="tag">The tag, or null for none (which matches nothing).</param>
    /// <param name="locale">The priority list.</param>
    public static bool Matches(string? tag, IReadOnlyList<string>? locale) =>
        Lookup([(tag, (object)tag!)], locale) is not null;

    /// <summary>
    /// A representation's tag (package spec §5.4): a translation's own, or, for the default representation, its node's
    /// language. Null when the default representation has none.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="rep">One of its representations.</param>
    public static string? RepresentationTag(ContentNode node, Representation rep)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(rep);
        return rep.Locale ?? node.Language;
    }

    /// <summary>The range, then each RFC 4647 §3.4 truncation of it: a trailing single-character subtag goes with the one after it.</summary>
    private static List<string> Truncations(string range)
    {
        var output = new List<string>();
        var parts = range.ToLowerInvariant().Split('-').ToList();
        while (parts.Count > 0)
        {
            output.Add(string.Join('-', parts));
            parts.RemoveAt(parts.Count - 1);
            if (parts.Count > 1 && parts[^1].Length == 1)
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }

        return output;
    }
}
