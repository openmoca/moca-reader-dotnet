using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenMoca.Reader.Attestations;
using OpenMoca.Reader.Citations;
using OpenMoca.Reader.Json;

namespace OpenMoca.Reader;

/// <summary>
/// A package's state (Reader contract §9.4): what a store search needs, per package, to recompute every field of a
/// stored citation record that depends on the library or the trust root, without loading the package. Plain JSON a
/// host can keep beside its store.
/// </summary>
public sealed partial record PackageState
{
    /// <summary>The package digest.</summary>
    [JsonPropertyName("digest")] public required string Digest { get; init; }

    /// <summary>The package id.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>The package version.</summary>
    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary>The manifest's default language, if any.</summary>
    [JsonPropertyName("language")] public string? Language { get; init; }

    /// <summary>
    /// Package spec §5.3: node path to language, for each node whose default file sets a <c>moca.language</c> other
    /// than the manifest's, so a stored record's file is known (contract §9.4). Null when there is none.
    /// </summary>
    [JsonPropertyName("nodeLanguages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? NodeLanguages { get; init; }

    /// <summary>
    /// Contract §9.4: node path to the node's files, the default first, for each node with more than one, so a store
    /// search chooses one representation per node as a library does. Empty when no node has more than one; null in a
    /// state from before 0.8.0, whose records are matched by their own tag.
    /// </summary>
    [JsonPropertyName("representations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<StoredFile>>? Representations { get; init; }

    /// <summary>The package's own <c>validFrom</c> (package spec §4.4), so a store search knows whether a composite folds (§7.4).</summary>
    [JsonPropertyName("validFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValidFrom { get; init; }

    /// <summary>The package's own <c>validUntil</c> (package spec §4.4).</summary>
    [JsonPropertyName("validUntil")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValidUntil { get; init; }

    /// <summary>
    /// Package spec §7.4: what its files can return (<see cref="Search.Availability.FileSummary"/>), so a store search
    /// chooses only among editions it can return. Null in a state from before 0.8.0.
    /// </summary>
    [JsonPropertyName("files")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StoredFile>? Files { get; init; }

    /// <summary>The manifest's relations.</summary>
    [JsonPropertyName("relations")] public JsonArray Relations { get; init; } = [];

    /// <summary>Package ids the package's signers may speak for (package spec §7.2).</summary>
    [JsonPropertyName("relationScopes")] public IReadOnlyList<string> RelationScopes { get; init; } = [];

    /// <summary>Signers of the package's valid package attestations.</summary>
    [JsonPropertyName("signers")] public IReadOnlyList<string> Signers { get; init; } = [];

    /// <summary>Current reviews per node file, the latest from each signer.</summary>
    [JsonPropertyName("reviews")] public IReadOnlyDictionary<string, IReadOnlyList<AttestedReview>> Reviews { get; init; } = new Dictionary<string, IReadOnlyList<AttestedReview>>();

    /// <summary>Each node file's <c>moca.contested_by</c>.</summary>
    [JsonPropertyName("contests")] public IReadOnlyDictionary<string, IReadOnlyList<string>> Contests { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>The package's issued copy, when it has one (attestations §7.1), so a store search recomputes it.</summary>
    [JsonPropertyName("issuedCopy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IssuedCopy? IssuedCopy { get; init; }

    /// <summary>The package's reading order, when it resolves (package spec §4.10), so a store search applies upTo.</summary>
    [JsonPropertyName("readingOrder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenMoca.Reader.Structure.ReadingOrder? ReadingOrder { get; init; }

    /// <summary>The bindings by composition (package spec §5.6), when the package has valid members, so a store search filters and limits members as a library does.</summary>
    [JsonPropertyName("composition")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenMoca.Reader.Structure.CompositionState? Composition { get; init; }

    /// <summary>
    /// What resolving the package's terms needs (Reader contract §15.3): its declared terms and their authority, so a store
    /// search applies a terms request too. Null when the package has no terms result.
    /// </summary>
    [JsonPropertyName("terms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackageTermsState? Terms { get; init; }

    /// <summary>The state of a valid package result.</summary>
    public static PackageState From(PackageResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var contests = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (node, rep) in result.Nodes.SelectMany(n => n.Representations.Select(r => (n, r))))
        {
            // Package spec §5.4: a translation's contests are its default file's unless it writes its own.
            if (Content.Inheritance.Inherited(node, rep, "contested_by") is JsonArray list && list.Count > 0)
            {
                contests[rep.File] = [.. list.Select(JsonValues.StringOf).OfType<string>()];
            }
        }

        var language = JsonValues.StringOf(result.Manifest?["language"]);
        var nodeLanguages = result.Nodes.Where(n => n.Language is not null && n.Language != language)
            .ToDictionary(n => n.Path, n => n.Language!, StringComparer.Ordinal);
        return new PackageState
        {
            Digest = result.Digest ?? "",
            Id = result.Id,
            Version = result.Version,
            Language = language,
            NodeLanguages = nodeLanguages.Count > 0 ? nodeLanguages : null,
            ValidFrom = JsonValues.StringOf(result.Manifest?["validFrom"]),
            ValidUntil = JsonValues.StringOf(result.Manifest?["validUntil"]),
            Files = Search.Availability.FileSummary(result),
            Representations = RepresentationsOf(result),
            Relations = result.Manifest?["relations"] is JsonArray relations ? (JsonArray)relations.DeepClone() : [],
            RelationScopes = [.. result.RelationScopes],
            Signers = [.. result.Signers],
            Reviews = result.ReviewsByFile.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<AttestedReview>)[.. kv.Value], StringComparer.Ordinal),
            Contests = contests,
            ReadingOrder = result.ResolvedReadingOrder,
            IssuedCopy = result.IssuedCopy,
            Composition = OpenMoca.Reader.Structure.Composition.Of(result),
            Terms = result.Terms is { } terms ? new PackageTermsState(terms.Declared?.DeepClone() ?? new JsonObject(), terms.Authority) : null,
        };
    }

    /// <summary>
    /// This state with every trust-dependent field taken from a trust state (Reader contract §9.4): signers, relation
    /// scopes, current reviews, the issued copy and the terms' authority, and the <c>id</c>, <c>version</c> and
    /// <c>relations</c> of the signed manifest, so the relations a search acts on are the ones the signers signed. A host
    /// re-establishes trust with <see cref="PackageTrust"/> after its trust root changes, keeps this in place of the stored
    /// state, and updates its <see cref="Search.StoreIndex"/> with it (<see cref="Search.StoreIndex.With"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The trust state is for another package digest, or is
    /// <see cref="TrustState.Indeterminate"/> (keep the state you had, and evaluate again later).</exception>
    public PackageState WithTrust(TrustState trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        if (trust.Digest != Digest)
        {
            throw new ArgumentException($"the trust state is for {trust.Digest}, not {Digest}", nameof(trust));
        }

        if (trust.Indeterminate)
        {
            throw new ArgumentException("the trust state is indeterminate: keep the state you had and evaluate again", nameof(trust));
        }

        return this with
        {
            Id = trust.Id,
            Version = trust.Version,
            Relations = (JsonArray)trust.Relations.DeepClone(),
            Signers = [.. trust.Signers],
            RelationScopes = [.. trust.RelationScopes],
            Reviews = trust.Reviews.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<AttestedReview>)[.. kv.Value], StringComparer.Ordinal),
            IssuedCopy = trust.IssuedCopy,
            Terms = Terms is { } terms ? terms with { Authority = trust.TermsAuthority } : null,
        };
    }

    /// <summary>
    /// Package-level relation effects (package spec §7.2) over a set of packages. Linear in the packages and their
    /// relations; a store search keeps the result in its <see cref="Search.StoreIndex"/> rather than building it per search.
    /// </summary>
    public static RelationIndex RelationIndexOf(IReadOnlyList<PackageState> packages, bool allowUnsignedRelations)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return Search.StoreIndex.Build(packages.DistinctBy(p => p.Digest, StringComparer.Ordinal), allowUnsignedRelations).Relations;
    }

    /// <summary>Contract §9.4: each node with more than one file, its files with what steps 5.2 and 5.3 of the gate read.</summary>
    private static Dictionary<string, IReadOnlyList<StoredFile>> RepresentationsOf(PackageResult result)
    {
        var now = DateTimeOffset.UnixEpoch;
        var out_ = new Dictionary<string, IReadOnlyList<StoredFile>>(StringComparer.Ordinal);
        foreach (var node in result.Nodes.Where(n => n.Representations.Count > 1))
        {
            out_[node.Path] = [.. node.Representations.Select(rep =>
            {
                var record = Citations.Citations.For(result, node, rep, now);
                return new StoredFile
                {
                    Tag = Content.LocaleLookup.RepresentationTag(node, rep),
                    Default = rep.Locale is null ? true : null,
                    Status = record.Trust.Status,
                    ValidFrom = record.Trust.ValidFrom,
                    ValidUntil = record.Trust.ValidUntil,
                    Audience = record.Audience,
                    AudienceInvalid = record.AudienceInvalid == true ? true : null,
                };
            })];
        }

        return out_;
    }

    [GeneratedRegex(@"\.[Mm][Dd]\z")]
    private static partial Regex MdSuffix();

    /// <summary>
    /// A stored record with every library- and trust-dependent field recomputed from the package states and the
    /// clock (Reader contract §9.4); null when its package is not among the states.
    /// </summary>
    public static CitationRecord? Refresh(CitationRecord record, DateTimeOffset now, IReadOnlyDictionary<string, PackageState> states, RelationIndex index)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!states.TryGetValue(record.Package.Digest, out var state))
        {
            return null;
        }

        var trust = record.Trust;
        var staleAt = Content.Dates.Parse(trust.StaleAfter);
        var from = Content.Dates.Parse(trust.ValidFrom);
        var until = Content.Dates.Parse(trust.ValidUntil);
        var key = $"{state.Id}@{state.Version}";
        var locale = record.Node.Locale;
        // The default file when the locale is its node's language: the node's own moca.language, else the package's.
        var own = state.NodeLanguages is { } languages && languages.TryGetValue(record.Node.Path, out var nodeLanguage) ? nodeLanguage : state.Language;
        var file = locale is null || locale == own
            ? $"content/{record.Node.Path}"
            : $"content/{MdSuffix().Replace(record.Node.Path, "")}.{locale}.md";
        var supersededBy = index.Superseded.GetValueOrDefault(key) ?? [];
        var contestedBy = (state.Contests.GetValueOrDefault(file) ?? []).Concat(index.Contested.GetValueOrDefault(key) ?? []).ToList();
        var signed = state.Signers.Count > 0;
        var reviews = state.Reviews.GetValueOrDefault(file) ?? [];
        return record with
        {
            // Attestations §7.1: whether the copy is bound to its publisher depends on the trust root, so it comes from the state.
            Package = record.Package with
            {
                Signed = signed,
                Signers = signed ? [.. state.Signers] : null,
                IssuedCopy = state.IssuedCopy is { } issued ? new CitationIssuedCopy(issued.OriginalDigest, [.. issued.Issuers]) : null,
            },
            Node = record.Node with { IssuedChange = state.IssuedCopy?.ChangedFiles.Contains(file) == true ? true : null },
            Trust = trust with
            {
                Stale = trust.StaleAfter is not null && staleAt is not null && now >= staleAt,
                InForce = (trust.ValidFrom is null || (from is not null && now >= from)) && (trust.ValidUntil is null || (until is not null && now < until)),
                Superseded = supersededBy.Count > 0,
                SupersededBy = supersededBy.Count > 0 ? [.. supersededBy] : null,
                Contested = contestedBy.Count > 0,
                ContestedBy = contestedBy.Count > 0 ? contestedBy : null,
                AttestedReviews = [.. reviews.Select(r => CitationReview.From(r, signed))],
                ReviewStatus = OpenMoca.Reader.Attestations.Reviews.StatusOf([.. reviews], signed),
            },
        };
    }
}

/// <summary>A package state's terms (Reader contract §9.4, §15.3): the declared terms, <c>{}</c> for none, and their authority.</summary>
/// <param name="Terms">The manifest's terms as written; an empty object when it has none.</param>
/// <param name="Authority"><c>packager</c> or <c>unverified</c>.</param>
public sealed record PackageTermsState(
    [property: JsonPropertyName("terms")] JsonNode Terms,
    [property: JsonPropertyName("authority")] string Authority);

/// <summary>
/// One file of a node in a package state (Reader contract §9.4): its tag, whether it is the default file, and what
/// steps 5.2 and 5.3 of the search gate read: its status, the validity window it ends up with, and its audience.
/// </summary>
public sealed record StoredFile
{
    /// <summary>The file's language tag (the default file's is its node's language); null when it has none.</summary>
    [JsonPropertyName("tag")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tag { get; init; }

    /// <summary>True for the node's default file.</summary>
    [JsonPropertyName("default")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Default { get; init; }

    /// <summary>The file's status, as its citation record carries it.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }

    /// <summary>The start of the window the file ends up with.</summary>
    [JsonPropertyName("validFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValidFrom { get; init; }

    /// <summary>The end of the window the file ends up with.</summary>
    [JsonPropertyName("validUntil")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValidUntil { get; init; }

    /// <summary>The file's audience label.</summary>
    [JsonPropertyName("audience")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Audience { get; init; }

    /// <summary>True when the file's audience label is malformed.</summary>
    [JsonPropertyName("audienceInvalid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AudienceInvalid { get; init; }

    /// <summary>In a file summary, the node's path, when the package's terms have node-level entries.</summary>
    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    /// <summary>
    /// Contract §9.2 steps 5.2 and 5.3: whether the default retrieval policy (unless the host opted in) and the audience
    /// set keep this file now. <paramref name="superseded"/> is the package's.
    /// </summary>
    internal bool Kept(DateTimeOffset now, bool superseded, bool includeAll, IReadOnlyList<string>? audiences, bool allowUnlabelled)
    {
        if (!includeAll)
        {
            var from = ValidFrom is null ? null : Content.Dates.Parse(ValidFrom);
            var until = ValidUntil is null ? null : Content.Dates.Parse(ValidUntil);
            var inForce = (from is null || now >= from) && (until is null || now < until);
            if (!inForce || superseded || Status == "deprecated")
            {
                return false;
            }
        }

        return Search.Audience.Allowed(Audience, AudienceInvalid == true, audiences, allowUnlabelled);
    }
}
