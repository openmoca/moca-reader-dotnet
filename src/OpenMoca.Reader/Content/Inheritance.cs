using System.Text.Json.Nodes;

namespace OpenMoca.Reader.Content;

/// <summary>
/// What a translation takes from its default file (package spec §5.4). A translation that does not write
/// <c>moca.audience</c>, <c>moca.concepts</c>, OKF <c>status</c>, OKF <c>stale_after</c>, <c>moca.valid_from</c>,
/// <c>moca.valid_until</c> or <c>moca.contested_by</c> has its default representation's value for each, key by key. A key
/// the translation writes is its own, even when its value is invalid. Every rule that reads one of these keys goes
/// through here, so they all find the default file the same way.
/// </summary>
internal static class Inheritance
{
    /// <summary>The node's default-language representation, or null for an orphan translation (C009).</summary>
    public static Representation? DefaultOf(ContentNode node) => node.Representations.FirstOrDefault(r => r.Locale is null);

    /// <summary>
    /// The representation whose value of <paramref name="key"/> applies to <paramref name="rep"/>: its own when it
    /// writes the key, else, for a translation, its default representation's. <c>status</c> is a top-level key; every
    /// other key is under <c>moca</c>.
    /// </summary>
    public static Representation SourceOf(ContentNode node, Representation rep, string key)
    {
        if (rep.Locale is null || Writes(rep.Frontmatter, key))
        {
            return rep;
        }

        return DefaultOf(node) ?? rep;
    }

    /// <summary>The value of <paramref name="key"/> that applies to <paramref name="rep"/> (package spec §5.4).</summary>
    public static JsonNode? Inherited(ContentNode node, Representation rep, string key)
    {
        var source = SourceOf(node, rep, key);
        return TopLevel(key) ? source.Frontmatter[key] : (source.Frontmatter["moca"] as JsonObject)?[key];
    }

    /// <summary>Whether a translation writes its own <paramref name="key"/>.</summary>
    public static bool WritesOwn(Representation rep, string key) => Writes(rep.Frontmatter, key);

    /// <summary>OKF keys at the top level of the front matter; every other inherited key is under <c>moca</c>.</summary>
    private static bool TopLevel(string key) => key is "status" or "stale_after";

    private static bool Writes(JsonObject frontmatter, string key) =>
        TopLevel(key) ? frontmatter.ContainsKey(key) : frontmatter["moca"] is JsonObject moca && moca.ContainsKey(key);
}
