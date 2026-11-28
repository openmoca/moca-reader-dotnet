using System.Text.Json.Nodes;
using OpenMoca.Reader.Attestations;
using OpenMoca.Reader.Citations;
using OpenMoca.Reader.Json;
using OpenMoca.Reader.Structure;

namespace OpenMoca.Reader.Search;

/// <summary>
/// The package states a store search may use (Reader contract §9.4), supplied on demand by the host. A search asks only
/// for the states of the packages its candidates come from, the packages that compose them, and, with a terms request,
/// the packages their records name; everything a search needs about the whole store comes from the cached
/// <see cref="Index"/>. So a search does not hold every package's state in memory.
/// </summary>
/// <remarks>
/// The host keeps the allowlist and the index, and rebuilds the index (<see cref="StoreIndex.Build"/>) when a state is
/// added, replaced or removed. A search reads them once at its start; changing them while a search runs is the host's
/// own race.
/// </remarks>
public interface IPackageStateSource
{
    /// <summary>
    /// The digests a search may return records from: the allowlist (Reader contract §9.2 step 5.1). Handed to the backend
    /// as its digest filter as it is, never copied.
    /// </summary>
    IReadOnlyList<string> Digests { get; }

    /// <summary>Whether a digest is on the allowlist.</summary>
    bool Contains(string digest);

    /// <summary>The store-wide facts a search needs, cached by the host: built from the same states.</summary>
    StoreIndex Index { get; }

    /// <summary>
    /// The states of the given digests. A digest that is not on the allowlist, or has no state, is left out. Never
    /// called with an empty set.
    /// </summary>
    ValueTask<IReadOnlyList<PackageState>> LoadAsync(IReadOnlyCollection<string> digests, CancellationToken cancellationToken);
}

/// <summary>
/// The store-wide facts a store search needs, built once from the package states and kept by the host (Reader contract
/// §9.4): the relation index (package spec §7.2), which packages compose which, whether any binds a member to a
/// concept, the concepts on any reading order, and each package by id. It holds no reviews, terms, contests or
/// structure, so it is much smaller than the states.
/// </summary>
/// <remarks>
/// For each package the index keeps a fingerprint of what it took from that package's state (<see cref="Agrees"/>). A
/// search compares every state it loads with it; a state that disagrees is used to correct the index for that search
/// (counted in <see cref="ReaderTelemetry.IndexStaleMetric"/>), never ignored. A host keeps its index current with
/// <see cref="With"/> and <see cref="Without"/> when it adds, replaces or removes a state (after re-establishing trust,
/// <see cref="PackageState.WithTrust"/>), or builds it again. A search sees a change it was not told of only when it
/// loads that package's state.
/// </remarks>
public sealed class StoreIndex
{
    private readonly List<Entry> _entries;
    private readonly Dictionary<string, int> _order;
    private readonly Dictionary<string, List<string>> _composersByMember;
    private readonly HashSet<string> _placed;
    private readonly Dictionary<string, List<(string Version, string Digest)>> _byId;

    private StoreIndex(List<Entry> entries, bool allowUnsignedRelations)
    {
        _entries = entries;
        AllowUnsignedRelations = allowUnsignedRelations;
        _order = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
        _byId = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
        _composersByMember = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        _placed = new HashSet<string>(StringComparer.Ordinal);
        var relations = new List<(string Self, string Type, string? TargetId, string? TargetVersion)>();
        foreach (var entry in entries)
        {
            _order[entry.Digest] = _order.Count;
            if (!_byId.TryGetValue(entry.Id, out var versions))
            {
                versions = [];
                _byId[entry.Id] = versions;
            }

            versions.Add((entry.Version, entry.Digest));
            var self = $"{entry.Id}@{entry.Version}";
            relations.AddRange(entry.Relations.Select(r => (self, r.Type, r.TargetId, r.TargetVersion)));
            HasBindings |= entry.Binds;
            HasSlots |= entry.Slots;
            foreach (var member in entry.Members)
            {
                if (!_composersByMember.TryGetValue(member, out var list))
                {
                    list = [];
                    _composersByMember[member] = list;
                }

                list.Add(entry.Digest);
            }

            _placed.UnionWith(entry.Places);
        }

        Relations = RelationsOf(relations, _byId);
    }

    /// <summary>Package-level relation effects among the indexed packages, as <see cref="PackageState.RelationIndexOf"/>.</summary>
    public RelationIndex Relations { get; }

    /// <summary>Whether relations from unsigned packages took effect when the index was built.</summary>
    public bool AllowUnsignedRelations { get; }

    /// <summary>Whether any indexed package binds a member to a concept (Reader contract §9.5).</summary>
    public bool HasBindings { get; }

    /// <summary>
    /// Whether any indexed package has edition groups (package spec §7.4), so a store search with a locale asks for more
    /// than the limit only when a slot may fold.
    /// </summary>
    public bool HasSlots { get; }

    /// <summary>How many packages are indexed.</summary>
    public int Count => _entries.Count;

    /// <summary>
    /// Builds the index from every state, reading each once and keeping none: relations a signer may make (or every
    /// relation, when <paramref name="allowUnsignedRelations"/>), who composes whom, and the reading orders' concepts.
    /// The order of <paramref name="states"/> is the order a search lists composers and relation effects in.
    /// </summary>
    /// <exception cref="ArgumentException">Two states have the same digest.</exception>
    public static StoreIndex Build(IEnumerable<PackageState> states, bool allowUnsignedRelations)
    {
        ArgumentNullException.ThrowIfNull(states);
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            ArgumentNullException.ThrowIfNull(state, nameof(states));
            if (!seen.Add(state.Digest))
            {
                throw new ArgumentException($"two package states have the digest {state.Digest}", nameof(states));
            }

            entries.Add(Entry.Of(state, allowUnsignedRelations));
        }

        return new StoreIndex(entries, allowUnsignedRelations);
    }

    /// <summary>
    /// A new index with this state added, or in place of the state with its digest (keeping that package's place in the
    /// order). This index is unchanged. Linear in the indexed packages and their relations, as <see cref="Build"/> is,
    /// without reading any other state.
    /// </summary>
    public StoreIndex With(PackageState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var entry = Entry.Of(state, AllowUnsignedRelations);
        var entries = new List<Entry>(_entries);
        if (_order.TryGetValue(state.Digest, out var i))
        {
            entries[i] = entry;
        }
        else
        {
            entries.Add(entry);
        }

        return new StoreIndex(entries, AllowUnsignedRelations);
    }

    /// <summary>A new index without the package with this digest; this index when it holds none. This index is unchanged.</summary>
    public StoreIndex Without(string digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return _order.TryGetValue(digest, out var i)
            ? new StoreIndex([.. _entries.Where((_, j) => j != i)], AllowUnsignedRelations)
            : this;
    }

    /// <summary>
    /// Whether the index took from this package what <paramref name="state"/> gives now: its id, version, the relations
    /// that take effect, its members and bindings, and its reading order's concepts, compared by fingerprint. False when
    /// the package is not indexed.
    /// </summary>
    public bool Agrees(PackageState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return _order.TryGetValue(state.Digest, out var i)
            && _entries[i].Fingerprint == Entry.Of(state, AllowUnsignedRelations).Fingerprint;
    }

    /// <summary>
    /// The fingerprint of what the index took from a package's state, a SHA-256 in lowercase hexadecimal; null when the
    /// package is not indexed. A host may keep it beside the state to find states its index has not seen.
    /// </summary>
    public string? FingerprintOf(string digest) =>
        _order.TryGetValue(digest, out var i) ? _entries[i].Fingerprint : null;

    // The same effects, in the same order, as the scan over every pair of packages it replaces.
    internal static RelationIndex RelationsOf(List<(string Self, string Type, string? TargetId, string? TargetVersion)> relations,
        Dictionary<string, List<(string Version, string Digest)>> byId)
    {
        var superseded = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var contested = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        static void Push(Dictionary<string, List<string>> map, string key, string value)
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }

            if (!list.Contains(value))
            {
                list.Add(value);
            }
        }

        foreach (var (self, type, targetId, targetVersion) in relations)
        {
            if (targetId is null || !byId.TryGetValue(targetId, out var targets))
            {
                continue;
            }

            foreach (var (version, _) in targets)
            {
                if (!string.IsNullOrEmpty(targetVersion) && version != targetVersion)
                {
                    continue;
                }

                var key = $"{targetId}@{version}";
                if (type == "supersedes")
                {
                    Push(superseded, key, self);
                }

                if (type == "conflictsWith")
                {
                    Push(contested, key, self);
                    Push(contested, self, key);
                }
            }
        }

        return new RelationIndex(superseded, contested);
    }

    /// <summary>The digests of the indexed packages that compose a member, at any depth.</summary>
    internal IReadOnlyList<string> ComposersOf(string digest) => _composersByMember.GetValueOrDefault(digest) ?? [];

    /// <summary>
    /// The digests of the indexed packages whose relations act on a package (<c>supersededBy</c>, <c>contestedBy</c>):
    /// a store search needs their states too, so the effects come from the states it loaded (Reader contract §9.4).
    /// </summary>
    internal IEnumerable<string> ActingOn(string digest)
    {
        if (!_order.TryGetValue(digest, out var i))
        {
            return [];
        }

        var key = $"{_entries[i].Id}@{_entries[i].Version}";
        return (Relations.Superseded.GetValueOrDefault(key) ?? []).Concat(Relations.Contested.GetValueOrDefault(key) ?? [])
            .SelectMany(DigestsNamed)
            .Where(d => d != digest);
    }

    /// <summary>Whether any indexed package's reading order places a concept (for <c>S008</c>).</summary>
    internal bool Places(string concept) => _placed.Contains(concept);

    /// <summary>Where a digest was in the states the index was built from; past the end when it was not indexed.</summary>
    internal int OrderOf(string digest) => _order.TryGetValue(digest, out var i) ? i : int.MaxValue;

    /// <summary>
    /// The digests of the packages a reference names (Reader contract §15.4, "Nothing names a hidden package"): a
    /// package id or id@version, alone or before <c>#</c>.
    /// </summary>
    internal IEnumerable<string> DigestsNamed(string reference)
    {
        for (var i = 1; i <= reference.Length; i++)
        {
            if (i < reference.Length && reference[i] is not ('@' or '#'))
            {
                continue;
            }

            if (!_byId.TryGetValue(reference[..i], out var versions))
            {
                continue;
            }

            var id = reference[..i];
            foreach (var (version, digest) in versions)
            {
                var key = $"{id}@{version}";
                if (reference == id || reference.StartsWith(id + "#", StringComparison.Ordinal)
                    || reference == key || reference.StartsWith(key + "#", StringComparison.Ordinal))
                {
                    yield return digest;
                }
            }
        }
    }

    /// <summary>What the index takes from one package's state, and its fingerprint.</summary>
    private sealed record Entry(string Digest, string Id, string Version, List<(string Type, string? TargetId, string? TargetVersion)> Relations,
        List<string> Members, bool Binds, bool Slots, List<string> Places, string Fingerprint)
    {
        public static Entry Of(PackageState state, bool allowUnsignedRelations)
        {
            var relations = new List<(string, string?, string?)>();
            foreach (var relation in state.Relations.OfType<JsonObject>())
            {
                var targetId = JsonValues.StringOf(relation["target"]);
                // Package spec §7.2: only relations a signer of the package may make take effect.
                if (!allowUnsignedRelations && !TrustRoot.ScopeCovers(state.RelationScopes, targetId))
                {
                    continue;
                }

                relations.Add((JsonValues.StringOf(relation["type"]) ?? "", targetId, JsonValues.StringOf(relation["version"])));
            }

            var members = new List<string>();
            var binds = false;
            var slots = false;
            if (state.Composition is { } composition)
            {
                var composer = new Composer(state.Digest, composition);
                binds = composer.HasBindings;
                slots = composer.HasSlots;
                members.AddRange(composer.MemberDigests);
            }

            var places = (state.ReadingOrder?.Positions.Keys ?? []).Order(StringComparer.Ordinal).ToList();
            return new Entry(state.Digest, state.Id, state.Version, relations, members, binds, slots, places,
                FingerprintOf(state.Id, state.Version, relations, members, binds, slots, places));
        }

        // A length-prefixed text of every field, so no two different entries share it, hashed.
        private static string FingerprintOf(string id, string version, List<(string Type, string? TargetId, string? TargetVersion)> relations,
            List<string> members, bool binds, bool slots, List<string> places)
        {
            var text = new System.Text.StringBuilder();
            void Add(string? value) => text.Append(value is null ? "-1:" : $"{value.Length}:{value}");
            Add(id);
            Add(version);
            text.Append(relations.Count).Append('|');
            foreach (var (type, targetId, targetVersion) in relations)
            {
                Add(type);
                Add(targetId);
                Add(targetVersion);
            }

            text.Append(members.Count).Append('|');
            members.ForEach(Add);
            text.Append(binds ? 'b' : 'n');
            text.Append(slots ? 's' : 'n');
            text.Append(places.Count).Append('|');
            places.ForEach(Add);
            return PackageDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        }
    }
}

/// <summary>
/// Package states the host holds in memory, as an <see cref="IPackageStateSource"/>: what the store search's
/// <see cref="MocaSearch(IEnumerable{PackageState}, Func{DateTimeOffset}, ISearchBackend, IReadOnlyList{string}?, SearchHooks?, int, bool)"/>
/// constructor uses. Build it once and share it between searches so the index is built once.
/// </summary>
public sealed class MemoryPackageStates : IPackageStateSource
{
    private readonly Dictionary<string, PackageState> _states;
    private readonly List<string> _digests;

    /// <summary>Holds the states and builds their index.</summary>
    /// <exception cref="ArgumentException">Two states have the same digest.</exception>
    public MemoryPackageStates(IEnumerable<PackageState> states, bool allowUnsignedRelations = false)
    {
        ArgumentNullException.ThrowIfNull(states);
        var list = states.ToList();
        Index = StoreIndex.Build(list, allowUnsignedRelations);
        _states = list.ToDictionary(s => s.Digest, StringComparer.Ordinal);
        _digests = [.. _states.Keys];
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> Digests => _digests;

    /// <inheritdoc/>
    public StoreIndex Index { get; }

    /// <inheritdoc/>
    public bool Contains(string digest) => _states.ContainsKey(digest);

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<PackageState>> LoadAsync(IReadOnlyCollection<string> digests, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Load(digests));

    internal IReadOnlyList<PackageState> Load(IReadOnlyCollection<string> digests)
    {
        ArgumentNullException.ThrowIfNull(digests);
        return [.. digests.Select(d => _states.GetValueOrDefault(d)).OfType<PackageState>()];
    }
}
