using OpenMoca.Reader.Citations;
using OpenMoca.Reader.Diagnostics;
using OpenMoca.Reader.Structure;

namespace OpenMoca.Reader.Search;

/// <summary>A backend hit (<c>search-hit.schema.json</c>).</summary>
/// <param name="Digest">The package digest the hit was indexed from.</param>
/// <param name="Node">The node id, <c>&lt;package id&gt;#&lt;path&gt;</c>.</param>
/// <param name="Path">The node path.</param>
/// <param name="Locale">The representation's locale, or null for the default.</param>
/// <param name="Span">UTF-8 byte offsets into the node file, for a chunk.</param>
/// <param name="Score">Higher is better.</param>
/// <param name="Record">For store backends: the citation record written at ingest.</param>
public sealed record SearchHit(string Digest, string Node, string Path, string? Locale, CitationSpan? Span, double Score, CitationRecord? Record = null);

/// <summary>A node excluded by the retrieval policy: package digest and node id (contract §9.5).</summary>
public sealed record ExcludedNode(string Digest, string Node);

/// <summary>
/// Filters a backend with <c>filterPushdown</c> should apply (Reader contract §9.5). <c>Locale</c> is the caller's
/// priority list: keep only the representation package spec §5.4 selects for it.
/// </summary>
public sealed record SearchFilters(
    IReadOnlyList<string> Digests,
    IReadOnlyList<ExcludedNode> Exclude,
    IReadOnlyList<string>? Audiences = null,
    LocaleRequest? Locale = null,
    IReadOnlyList<string>? Concepts = null,
    bool AllowUnlabelled = false)
{
    /// <summary>
    /// The search's own candidate check for what has no pushdown filter: <c>upTo</c>, and concepts bound by
    /// composition (Reader contract §9.2). A backend that knows it applies it after scoring; others ignore it, and the
    /// gate still checks every candidate.
    /// </summary>
    public Func<SearchHit, bool>? Accept { get; init; }

    /// <summary>
    /// True when the caller named a locale and the search applies it in the gate instead of passing <c>Locale</c>
    /// (Reader contract §9.5): a backend then returns every representation of a node that matches, not only its best.
    /// </summary>
    public bool EveryRepresentation { get; init; }
}

/// <summary>Backend features (Reader interface §5.2).</summary>
[Flags]
public enum BackendFeatures
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>A lexical backend.</summary>
    Lexical = 1,

    /// <summary>A dense (vector) backend.</summary>
    Dense = 2,

    /// <summary>The backend applies <see cref="SearchFilters"/> itself.</summary>
    FilterPushdown = 4,
}

/// <summary>A search backend the host chooses (Reader contract §9.1). A package never chooses one.</summary>
public interface ISearchBackend
{
    /// <summary>What the backend is.</summary>
    BackendFeatures Features { get; }

    /// <summary>Findings about the backend itself, such as S006 or S007.</summary>
    IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>Returns hits for a query.</summary>
    ValueTask<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit, SearchFilters filters, CancellationToken cancellationToken);
}

/// <summary>What a text is embedded as (Reader interface §5.3). The embedder applies its model's convention.</summary>
public enum EmbeddingRole
{
    /// <summary>A search query.</summary>
    Query,

    /// <summary>Content, at store ingest or when a producer builds an index.</summary>
    Document,
}

/// <summary>A host-supplied embedder (Reader interface §5.3). A Reader never chooses one, and never adds text to what it embeds.</summary>
public interface IEmbedder
{
    /// <summary>The model name, compared with an index's <c>model.name</c>.</summary>
    string Name { get; }

    /// <summary>The model version, compared when both sides give one.</summary>
    string? Version { get; }

    /// <summary>Vector dimensions.</summary>
    int Dimensions { get; }

    /// <summary>The text this embedder puts before each query, declared for comparison with an index. Never applied by the Reader.</summary>
    string? QueryPrefix => null;

    /// <summary>The text this embedder puts before each document, declared for comparison with an index. Never applied by the Reader.</summary>
    string? DocumentPrefix => null;

    /// <summary>One vector per text, embedded with the model's convention for <paramref name="role"/>.</summary>
    ValueTask<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingRole role, CancellationToken cancellationToken);
}

/// <summary>Options for one search (Reader contract §9).</summary>
public sealed record SearchOptions
{
    /// <summary>Most records to return.</summary>
    public int Limit { get; init; } = 5;

    /// <summary>The smallest candidate pool (<see cref="Pool"/>).</summary>
    public const int MinPool = 200;

    /// <summary>The largest candidate pool (<see cref="Pool"/>).</summary>
    public const int MaxPool = 2000;

    /// <summary>
    /// A candidate pool for a host's own advanced layer, from <see cref="MinPool"/> to <see cref="MaxPool"/>: the search
    /// returns up to this many records that passed the gate, best first, in place of <see cref="Limit"/>, for the host to
    /// fuse, group or page itself. Every record is still the gate's (Reader contract §9.2); only how many differs. Null
    /// (the default) uses <see cref="Limit"/>. Pair it with <see cref="MocaSearch.MaxCandidates"/> to bound the asking
    /// again.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 200 to 2,000.</exception>
    public int? Pool
    {
        get;
        init => field = value is null or (>= MinPool and <= MaxPool)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Pool), value, $"must be from {MinPool} to {MaxPool}");
    }

    /// <summary>The host's opt-in to content the default retrieval policy excludes.</summary>
    public bool IncludeAll { get; init; }

    /// <summary>
    /// A language tag or a priority list of them, most preferred first (<c>"fr"</c>, <c>["fr-CA", "en"]</c>): keep, for
    /// each node, only the representation package spec §5.4 selects for it. Null or empty is no locale.
    /// </summary>
    public LocaleRequest? Locale { get; init; }

    /// <summary>
    /// What the locale does (Reader contract §9); no effect without one. <see cref="LocaleMode.Choose"/> (the default)
    /// chooses each node's representation; <see cref="LocaleMode.Only"/> also leaves out records in no language of the
    /// list; <see cref="LocaleMode.First"/> orders records by the first entry of the list they match.
    /// </summary>
    public LocaleMode LocaleMode { get; init; }

    /// <summary>
    /// With a locale, whether a composite package's edition groups keep one edition per slot (<see
    /// cref="EditionsMode.Choose"/>, the default) or every edition (<see cref="EditionsMode.All"/>) (package spec §7.4,
    /// Reader contract §9). Without a locale it has no effect.
    /// </summary>
    public EditionsMode Editions { get; init; }

    /// <summary>Keep records bound to at least one of these concept IRIs.</summary>
    public IReadOnlyList<string>? Concepts { get; init; }

    /// <summary>Keep records bound to this concept or its descendants.</summary>
    public string? Scope { get; init; }

    /// <summary>
    /// A member of a package's reading order: leave out material that comes after it (Reader contract §9). Follows the
    /// caller only; an ingress hook never changes it.
    /// </summary>
    public string? UpTo { get; init; }

    /// <summary>
    /// The host's terms request (Reader contract §15.4): with one, the terms gate also removes records the creator's
    /// terms do not allow, and each record carries its resolved terms. Without one, terms remove nothing. Follows the
    /// caller only; a hook never changes it.
    /// </summary>
    public TermsRequest? Terms { get; init; }
}

/// <summary>What a search's locale does (Reader contract §9).</summary>
public enum LocaleMode
{
    /// <summary>For each node, the representation the locale selects. Nothing is left out or reordered. The default.</summary>
    Choose,

    /// <summary>
    /// As <see cref="Choose"/>, then records are ordered by the first entry of the locale list their language matches,
    /// then the next, then records that match none; each group keeps the order it would otherwise have.
    /// </summary>
    First,

    /// <summary>As <see cref="Choose"/>, then only records whose language matches an entry of the locale list pass.</summary>
    Only,
}

/// <summary>What a search does with a composite package's edition groups when it has a locale (Reader contract §9).</summary>
public enum EditionsMode
{
    /// <summary>One edition per slot, chosen by the locale (package spec §7.4). The default.</summary>
    Choose,

    /// <summary>Every edition.</summary>
    All,
}

/// <summary>What an ingress hook may change: the query, and the concepts or scope the backend searches.</summary>
public sealed record IngressResult(string? Query = null, IReadOnlyList<string>? Concepts = null, string? Scope = null);

/// <summary>Read-only context for retrieval hooks (Reader interface §5.4).</summary>
public sealed record HookContext(
    SearchOptions Request,
    Library? Library,
    StructureIndex? Structure,
    IReadOnlyList<string>? Audiences,
    DateTimeOffset Now);

/// <summary>
/// Retrieval hooks: host code, never package content (moca-spec ADR-0010). The gate runs after both, so no hook
/// can return what the retrieval policy excludes.
/// </summary>
public sealed record SearchHooks
{
    /// <summary>May rewrite the query and narrow what the backend searches.</summary>
    public Func<string, HookContext, CancellationToken, ValueTask<IngressResult?>>? Ingress { get; init; }

    /// <summary>May reorder candidates or add records found through structure operations.</summary>
    public Func<IReadOnlyList<CitationRecord>, HookContext, CancellationToken, ValueTask<IReadOnlyList<CitationRecord>>>? Egress { get; init; }
}
