using OpenMoca.Reader.Citations;
using OpenMoca.Reader.Json;

namespace OpenMoca.Reader.Structure;

/// <summary>A concept item: its IRI, preferred label and the layer that stated the fact (Reader contract §10).</summary>
/// <param name="Iri">The concept IRI.</param>
/// <param name="Label">The preferred label, when there is one.</param>
/// <param name="Layer">package, application or organisation.</param>
public sealed record ConceptItem(string Iri, string? Label, string Layer);

/// <summary>A concept as <see cref="StructureIndex.Concept"/> returns it.</summary>
public sealed record ConceptDetails(
    string Iri,
    string? Label,
    IReadOnlyDictionary<string, string> Labels,
    string? Definition,
    bool Deprecated,
    IReadOnlyList<string> ReplacedBy,
    IReadOnlyList<string> Replaces,
    string Layer)
{
    /// <summary>Alternative labels by language tag, each a list in the order read (package spec §5.6). Empty when none.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> AltLabels { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

/// <summary>
/// Structure operations over the merged structure of the loaded packages plus the host's overlays (Reader contract §10).
/// They are facts: every Reader answers them identically. Under a terms request
/// (<see cref="Library.StructureFor"/>), the packages are those not closed for it.
/// </summary>
public sealed class StructureIndex
{
    private readonly Library _library;
    private readonly IReadOnlyList<LoadedPackage> _packages;

    /// <param name="library">The library the packages are loaded in.</param>
    /// <param name="overlayFacts">The host's overlays.</param>
    /// <param name="packages">
    /// The loaded packages whose structure is merged: every one, or, under a terms request, those not closed for it
    /// (contract §10, "Under a terms request"). Null for every loaded package.
    /// </param>
    internal StructureIndex(Library library, IReadOnlyList<StructureFact> overlayFacts, IReadOnlyList<LoadedPackage>? packages = null)
    {
        _library = library;
        _packages = packages ?? library.Packages;
        var facts = _packages.SelectMany(p => p.Result.Structure?.Facts ?? []).Concat(overlayFacts);
        Graph = new StructureGraph(facts);
    }

    /// <summary>The merged graph.</summary>
    public StructureGraph Graph { get; }

    /// <summary>The concept, or null when no layer declares it.</summary>
    public ConceptDetails? Concept(string iri)
    {
        if (!Graph.Concepts.TryGetValue(iri, out var c) || c.Declared is null)
        {
            return null;
        }

        return new ConceptDetails(
            iri,
            StructureGraph.Preferred(c.Labels),
            new Dictionary<string, string>(c.Labels),
            StructureGraph.Preferred(c.Definitions),
            c.Deprecated,
            Graph.In("replaces", iri).Select(e => e.Iri).ToList(),
            Graph.Out("replaces", iri).Select(e => e.Iri).ToList(),
            c.Declared.Layer)
        {
            AltLabels = c.AltLabels.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)[.. kv.Value], StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// What <paramref name="iri"/> requires. Direct: by IRI. Transitive: every concept after the concepts
    /// it requires (depth first, ties by IRI).
    /// </summary>
    public IReadOnlyList<ConceptItem> Requires(string iri, bool transitive = false)
    {
        if (!transitive)
        {
            return Graph.Out("requires", iri).Select(Item).ToList();
        }

        // Depth first and iterative, so a long chain cannot exhaust the call stack: each concept is
        // emitted after the concepts it requires.
        var result = new List<ConceptItem>();
        var done = new HashSet<string>(StringComparer.Ordinal) { iri };
        var frames = new Stack<(Edge? Edge, IEnumerator<Edge> Pending)>();
        frames.Push((null, Graph.Out("requires", iri).GetEnumerator()));
        while (frames.Count > 0)
        {
            var (edge, pending) = frames.Peek();
            if (!pending.MoveNext())
            {
                frames.Pop();
                if (edge is not null)
                {
                    result.Add(Item(edge));
                }

                continue;
            }

            var e = pending.Current;
            if (done.Add(e.Iri))
            {
                frames.Push((e, Graph.Out("requires", e.Iri).GetEnumerator()));
            }
        }

        return result;
    }

    /// <summary>What requires <paramref name="iri"/> (direct), by IRI.</summary>
    public IReadOnlyList<ConceptItem> RequiredBy(string iri) => Graph.In("requires", iri).Select(Item).ToList();

    /// <summary>Direct parts, by IRI.</summary>
    public IReadOnlyList<ConceptItem> Parts(string iri) => Graph.Out("hasPart", iri).Select(Item).ToList();

    /// <summary>Narrower concepts; transitively, breadth first (by depth, then IRI).</summary>
    public IReadOnlyList<ConceptItem> Narrower(string iri, bool transitive = false)
    {
        var result = new List<ConceptItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { iri };
        var level = new List<string> { iri };
        while (level.Count > 0)
        {
            var next = new List<ConceptItem>();
            foreach (var n in level)
            {
                foreach (var e in Graph.In("broader", n))
                {
                    if (seen.Add(e.Iri))
                    {
                        next.Add(Item(e));
                    }
                }
            }

            next.Sort((a, b) => string.CompareOrdinal(a.Iri, b.Iri));
            result.AddRange(next);
            if (!transitive)
            {
                break;
            }

            level = next.Select(x => x.Iri).ToList();
        }

        return result;
    }

    /// <summary>Direct broader concepts, by IRI.</summary>
    public IReadOnlyList<ConceptItem> Broader(string iri) => Graph.Out("broader", iri).Select(Item).ToList();

    /// <summary>Related concepts in either direction, by IRI.</summary>
    public IReadOnlyList<ConceptItem> Related(string iri)
    {
        var seen = new Dictionary<string, Edge>(StringComparer.Ordinal);
        foreach (var e in Graph.Out("related", iri).Concat(Graph.In("related", iri)))
        {
            seen.TryAdd(e.Iri, e);
        }

        return seen.Values.OrderBy(e => e.Iri, StringComparer.Ordinal).Select(Item).ToList();
    }

    /// <summary>The members of an ordered collection, in order; null when it isn't one.</summary>
    public IReadOnlyList<ConceptItem>? Sequence(string iri) =>
        Graph.Collections.TryGetValue(iri, out var c)
            ? c.Members.Select(m => Item(new Edge(m, c.Source.Layer, c.Source.Origin))).ToList()
            : null;

    /// <summary>Every concept below <paramref name="iri"/> by hierarchy or parts, transitively, by IRI.</summary>
    public IReadOnlyList<string> Descendants(string iri)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>([iri]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            // Package spec §7.4: an edition is below its slot, as a part is.
            foreach (var e in Graph.In("broader", n).Concat(Graph.Out("hasPart", n)).Concat(Graph.Out("workExample", n)))
            {
                if (e.Iri != iri && result.Add(e.Iri))
                {
                    stack.Push(e.Iri);
                }
            }
        }

        return result.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Citation records of the nodes bound to <paramref name="iri"/>, by their own concepts or by composition, and, with <paramref name="include"/>
    /// of narrower, parts or both, to its descendants. The default retrieval policy applies unless
    /// <paramref name="includeAll"/>. Ordered by <c>node.ref</c>.
    /// </summary>
    public IReadOnlyList<CitationRecord> Nodes(string iri, string include = "none", LocaleRequest? locale = null, bool includeAll = false)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal) { iri };
        if (include != "none")
        {
            var stack = new Stack<string>([iri]);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                var next = Enumerable.Empty<Edge>();
                if (include is "narrower" or "both")
                {
                    next = next.Concat(Graph.In("broader", n));
                }

                if (include is "parts" or "both")
                {
                    next = next.Concat(Graph.Out("hasPart", n)).Concat(Graph.Out("workExample", n));
                }

                foreach (var e in next)
                {
                    if (wanted.Add(e.Iri))
                    {
                        stack.Push(e.Iri);
                    }
                }
            }
        }

        // Package spec §5.6: a record is bound by its node's own concepts and by composition, as for search.
        var composition = new CompositionIndex(_packages
            .Where(p => p.Result.Digest is not null)
            .Select(p => (p.Result.Digest!, Composition.Of(p.Result))));
        return _library.Citations(locale, includeText: true, _packages)
            .Where(r => composition.BoundTo(r, wanted))
            .Where(r => includeAll || Citations.Citations.PassesDefaultPolicy(r))
            .OrderBy(r => r.Node.Ref, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The editions of the slot <paramref name="iri"/> that can be chosen (package spec §7.4: resolved, pin-matched and
    /// valid), ordered by id (Reader contract §10). Empty when it is no slot of a loaded package. Only a composite whose
    /// id the IRI starts with declares it; of several loaded versions, package spec §7.4 ("Display") names the one that
    /// answers.
    /// </summary>
    public IReadOnlyList<EditionItem> Editions(string iri)
    {
        if (SlotOf(iri) is not { } found)
        {
            return [];
        }

        return [.. found.Available.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new EditionItem(
            kv.Key,
            kv.Value.Version,
            JsonValues.StringOf(kv.Value.Manifest?["language"]) is { Length: > 0 } language ? language : null,
            JsonValues.StringOf(kv.Value.Manifest?["title"]),
            found.Slot.Default == kv.Key))];
    }

    /// <summary>
    /// The id of the edition of the slot <paramref name="iri"/> that a search with this locale keeps (package spec §7.4,
    /// "Choosing"), or null when it is no slot or has no edition that can be chosen.
    /// </summary>
    /// <param name="iri">The slot.</param>
    /// <param name="locale">A language tag or a priority list of them; null or empty for none.</param>
    public string? ChooseEdition(string iri, LocaleRequest? locale)
    {
        if (SlotOf(iri) is not { } found)
        {
            return null;
        }

        // Package spec §7.4, "Choosing": as a search with no audience set, only editions with a record that passes the
        // default retrieval policy.
        var now = _library.Clock();
        var index = _library.Relations();
        var loaded = _library.Packages.Select(p => p.Result.Digest).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool Returns(PackageResult r) => r.Digest is { } d && loaded.Contains(d)
            && Search.Availability.SummaryPasses(Search.Availability.FileSummary(r), now, (index.Superseded.GetValueOrDefault($"{r.Id}@{r.Version}")?.Count ?? 0) > 0, false, null, false, null);
        var tags = found.Available.Where(kv => Returns(kv.Value))
            .ToDictionary(kv => kv.Key, kv => OpenMoca.Reader.Structure.Editions.TagsOf(
                JsonValues.StringOf(kv.Value.Manifest?["language"]),
                (kv.Value.Manifest?["locales"] as System.Text.Json.Nodes.JsonArray)?.Select(JsonValues.StringOf).OfType<string>().ToList()), StringComparer.Ordinal);
        return OpenMoca.Reader.Structure.Editions.Choose(found.Slot, tags, locale, found.Language);
    }

    /// <summary>
    /// Package spec §7.4, "Display": the composite that answers for the slot <paramref name="iri"/>, with the editions
    /// that can be chosen: of the loaded composites that declare it, the one in force and not superseded, then the highest
    /// version, then the lowest digest.
    /// </summary>
    private (EditionSlot Slot, Dictionary<string, PackageResult> Available, string? Language)? SlotOf(string iri)
    {
        var now = _library.Clock();
        var index = _library.Relations();
        bool Live(PackageResult r) => Search.Availability.PackageInForce(JsonValues.StringOf(r.Manifest?["validFrom"]), JsonValues.StringOf(r.Manifest?["validUntil"]), now)
            && (index.Superseded.GetValueOrDefault($"{r.Id}@{r.Version}")?.Count ?? 0) == 0;
        var declaring = _packages.Select(p => p.Result).Where(r => r.Structure?.Slots.Any(s => s.Iri == iri) == true)
            .OrderByDescending(Live)
            .ThenByDescending(r => r.Version, Comparer<string>.Create(OpenMoca.Reader.Structure.Editions.CompareSemver))
            .ThenBy(r => r.Digest, StringComparer.Ordinal)
            .ToList();
        foreach (var result in declaring.Take(1))
        {
            var slot = result.Structure!.Slots.First(s => s.Iri == iri);
            var available = new Dictionary<string, PackageResult>(StringComparer.Ordinal);
            foreach (var m in result.Members)
            {
                if (m.Status == "resolved" && m.Result is { Valid: true } child && slot.Editions.Contains(child.Id, StringComparer.Ordinal))
                {
                    available.TryAdd(child.Id, child);
                }
            }

            return (slot, available, JsonValues.StringOf(result.Manifest?["language"]) is { Length: > 0 } own ? own : null);
        }

        return null;
    }

    private ConceptItem Item(Edge e)
    {
        var label = Graph.Concepts.TryGetValue(e.Iri, out var c) ? StructureGraph.Preferred(c.Labels) : null;
        return new ConceptItem(e.Iri, label, e.Layer);
    }
}
