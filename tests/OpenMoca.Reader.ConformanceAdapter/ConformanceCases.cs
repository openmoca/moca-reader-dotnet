using OpenMoca.Reader.Encryption;
using OpenMoca.Reader.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMoca.Reader.Attestations;
using OpenMoca.Reader.Citations;
using OpenMoca.Reader.Content;
using OpenMoca.Reader.Diagnostics;
using OpenMoca.Reader.Search;
using OpenMoca.Reader.Sidecars;
using OpenMoca.Reader.Structure;

namespace OpenMoca.Reader.ConformanceAdapter;

/// <summary>
/// What this Reader concludes for one case of moca-spec's <c>conformance/cases.json</c>, in the shape the
/// runner protocol expects (conformance/README.md). Mirrors moca-spec's scripts/conformance-adapter.mjs.
/// </summary>
public static class ConformanceCases
{
    private const string UnloadedDigest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>
    /// For tests: when set, a store search takes its package states from the source this makes (from the allowed states
    /// and allowUnsignedRelations) instead of holding them in memory, as a host's own store would.
    /// </summary>
    public static AsyncLocal<Func<IEnumerable<PackageState>, bool, IPackageStateSource>?> StateSource { get; } = new();

    /// <summary>Runs one case and returns the adapter's JSON output.</summary>
    public static async Task<JsonObject> ActualForAsync(string root, JsonObject c, CancellationToken cancellationToken = default)
    {
        var o = c["options"] as JsonObject ?? [];
        var readOptions = new ReadOptions
        {
            TrustRoot = Str(o["trustRoot"]) is { } trust ? TrustRoot.LoadFile(Path.Combine(root, trust)) : null,
            ResolveMember = o["members"] is JsonArray members
                ? MemberResolvers.Directories(members.Select(m => Path.Combine(root, Str(m)!)))
                : null,
            Limits = Limits(o["limits"] as JsonObject),
            RequireSignature = o["requireSignature"]?.GetValue<bool>() == true,
            Strict = o["strict"]?.GetValue<bool>() == true,
            SigstoreVerifier = new OpenMoca.Reader.Sigstore.SigstoreVerifier(),
            // This Reader implements the optional feature `encryption` through OpenMoca.Reader.Age.
            EnvelopeDecryptor = OpenMoca.Reader.Age.AgeEnvelopeDecryptor.Instance,
            KeyProvider = KeyProvider(root, o),
        };

        // The host clock applies to reading too: keys expire (attestations §6).
        if (Dates.Parse(Str(o["now"])) is { } readNow)
        {
            readOptions = readOptions with { Clock = () => readNow };
        }
        var overlays = (o["overlays"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(v => new StructureOverlay(Str(v["id"])!, Str(v["layer"])!, File.ReadAllText(Path.Combine(root, Str(v["path"])!))))
            .ToList();

        return Str(c["kind"]) switch
        {
            "structure" => await StructureCaseAsync(root, c, o, readOptions, overlays, cancellationToken),
            "catalogue" => await CatalogueCaseAsync(root, c, o, readOptions, cancellationToken),
            "map-time" => await MapTimeCaseAsync(root, c, readOptions, cancellationToken),
            "search" => await SearchCaseAsync(root, c, o, readOptions, overlays, cancellationToken),
            _ => await PackageCaseAsync(root, c, o, readOptions, cancellationToken),
        };
    }

    // Reader interface §4: MapTime on the node's default-language citation record, once per call.
    private static async Task<JsonObject> MapTimeCaseAsync(string root, JsonObject c, ReadOptions readOptions, CancellationToken cancellationToken)
    {
        var result = await MocaReader.ReadPackageAsync(Path.Combine(root, Str(c["target"])!), readOptions, cancellationToken);
        var record = result.Valid ? new Library().Add(result).Citations().FirstOrDefault(r => r.Node.Path == Str(c["node"])) : null;
        var answers = new JsonArray();
        foreach (var call in (c["calls"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var t = call["t"]!.GetValue<double>();
            var mapped = record is null ? null : Alternates.MapTime(record, Str(call["from"])!, Str(call["to"])!, t);
            answers.Add(mapped is { } v ? JsonValue.Create(v) : null);
        }

        return new JsonObject { ["codes"] = StructureJson.Strings(result.Diagnostics.Select(d => d.Code)), ["result"] = answers };
    }

    private static async Task<JsonObject> PackageCaseAsync(string root, JsonObject c, JsonObject o, ReadOptions readOptions, CancellationToken cancellationToken)
    {
        var result = await MocaReader.ReadPackageAsync(Path.Combine(root, Str(c["target"])!), readOptions, cancellationToken);
        var codes = result.Diagnostics.Select(d => d.Code).ToList();
        bool? sidecarUsable = null;
        // Encrypted packages §6: the envelope's own index.age, through the same key provider.
        if (o["envelopeSidecar"]?.GetValue<bool>() == true)
        {
            var bound = await SidecarBinder.BindEnvelopeAsync(Path.Combine(root, Str(c["target"])!), result, readOptions, cancellationToken);
            codes.AddRange(bound.Diagnostics.Select(d => d.Code));
            sidecarUsable = bound.Usable;
        }

        if (Str(o["sidecar"]) is { } sidecar)
        {
            var bound = SidecarBinder.Bind(Path.Combine(root, sidecar), result);
            codes.AddRange(bound.Diagnostics.Select(d => d.Code));
            sidecarUsable = bound.Usable;
        }

        var evidenceMatched = new JsonObject();
        var evidenceLocated = new JsonObject();
        if (result.Valid)
        {
            foreach (var r in new Library().Add(result).Citations())
            {
                if (r.Evidence.Count > 0)
                {
                    evidenceMatched[r.Node.Path] = new JsonArray([.. r.Evidence.Select(e => e.Matched is { } m ? (JsonNode)JsonValue.Create(m) : null)]);
                    evidenceLocated[r.Node.Path] = new JsonArray([.. r.Evidence.Select(e => e.Located is { } at ? (JsonNode)new JsonObject { ["start"] = at.Start, ["end"] = at.End } : null)]);
                }
            }
        }

        var output = new JsonObject
        {
            ["valid"] = result.Valid,
            ["codes"] = StructureJson.Strings(codes),
            ["capabilities"] = StructureJson.Strings(result.Capabilities),
            ["digest"] = result.Digest,
            ["distribution"] = result.Distribution,
            ["images"] = result.Images is { } images ? new JsonArray([.. images.Select(ImageJson)]) : null,
            ["translations"] = result.Translations is { } translations ? TranslationsJson(translations) : null,
            ["tags"] = result.Tags is { } tags ? StructureJson.Strings(tags) : null,
            ["apps"] = result.Apps is { } apps ? StructureJson.Strings(apps) : null,
            ["readingOrder"] = result.ReadingOrder,
            ["datePublished"] = result.DatePublished,
            ["datePackaged"] = result.DatePackaged,
            ["terms"] = result.Terms is { } terms ? JsonSerializer.SerializeToNode(terms, CitationJson.Options) : null,
            ["publisher"] = result.Publisher is { } publisher ? JsonSerializer.SerializeToNode(publisher, CitationJson.Options) : null,
            ["url"] = result.Url,
            ["contributors"] = result.Contributors is { } contributors ? JsonSerializer.SerializeToNode(contributors, CitationJson.Options) : null,
            ["localeCoverage"] = result.LocaleCoverage is { } coverage ? JsonSerializer.SerializeToNode(coverage, CitationJson.Options) : null,
            ["issuedCopy"] = result.IssuedCopy is { } issued ? new JsonObject { ["originalDigest"] = issued.OriginalDigest, ["issuers"] = StructureJson.Strings(issued.Issuers), ["changedFiles"] = StructureJson.Strings(issued.ChangedFiles) } : null,
            ["envelope"] = result.Envelope is { } envelope ? EnvelopeJson(envelope) : null,
            ["evidenceMatched"] = evidenceMatched,
            ["evidenceLocated"] = evidenceLocated,
        };
        if (sidecarUsable is not null)
        {
            output["sidecarUsable"] = sidecarUsable;
        }

        return output;
    }

    private static async Task<JsonObject> StructureCaseAsync(string root, JsonObject c, JsonObject o, ReadOptions readOptions, List<StructureOverlay> overlays, CancellationToken cancellationToken)
    {
        var library = new Library(Dates.Parse(Str(o["now"])) is { } now
            ? new LibraryOptions { Overlays = overlays, Clock = () => now }
            : new LibraryOptions { Overlays = overlays });
        foreach (var target in (c["packages"] as JsonArray ?? []).Select(Str).OfType<string>())
        {
            var result = await MocaReader.ReadPackageAsync(Path.Combine(root, target), readOptions, cancellationToken);
            if (result.Valid)
            {
                library.Add(result);
            }
        }

        // Contract §10, "Under a terms request": the structure of the packages not closed for the request.
        var s = o.TryGetPropertyValue("terms", out var terms) && terms is not null
            ? library.StructureFor(TermsRequest.FromJson(terms), TermsLimitsOf(o))
            : library.Structure;
        var args = c["args"] as JsonObject ?? [];
        var iri = Str(c["iri"])!;
        var transitive = args["transitive"] is JsonValue t && t.TryGetValue<bool>(out var tb) && tb;
        JsonNode? answer = Str(c["op"]) switch
        {
            "concept" => StructureJson.Concept(s.Concept(iri)),
            "requires" => StructureJson.Items(s.Requires(iri, transitive)),
            "requiredBy" => StructureJson.Items(s.RequiredBy(iri)),
            "parts" => StructureJson.Items(s.Parts(iri)),
            "narrower" => StructureJson.Items(s.Narrower(iri, transitive)),
            "broader" => StructureJson.Items(s.Broader(iri)),
            "related" => StructureJson.Items(s.Related(iri)),
            "sequence" => s.Sequence(iri) is { } seq ? StructureJson.Items(seq) : null,
            "nodes" => StructureJson.Strings(s.Nodes(iri, Str(args["include"]) ?? "none").Select(r => r.Node.Ref)),
            // Package spec §7.4, contract §10: a slot's editions, and the one a locale chooses.
            "editions" => new JsonArray([.. s.Editions(iri).Select(e => (JsonNode)EditionJson(e))]),
            "chooseEdition" => s.ChooseEdition(iri, LocaleOf(args["locale"])) is { } chosen ? JsonValue.Create(chosen) : null,
            var op => throw new InvalidOperationException($"unknown structure op {op}"),
        };

        return new JsonObject { ["codes"] = StructureJson.Strings(library.Diagnostics.Select(d => d.Code)), ["result"] = answer };
    }

    // Contract §15.4, "The catalogue rule": what a model may be told about the loaded packages.
    private static async Task<JsonObject> CatalogueCaseAsync(string root, JsonObject c, JsonObject o, ReadOptions readOptions, CancellationToken cancellationToken)
    {
        var now = Dates.Parse(Str(o["now"])) ?? DateTimeOffset.UtcNow;
        var library = new Library(new LibraryOptions { Clock = () => now, AllowUnsignedRelations = o["allowUnsignedRelations"]?.GetValue<bool>() == true });
        foreach (var target in (c["packages"] as JsonArray ?? []).Select(Str).OfType<string>())
        {
            var result = await MocaReader.ReadPackageAsync(Path.Combine(root, target), readOptions, cancellationToken);
            if (result.Valid)
            {
                library.Add(result);
            }
        }

        var entries = library.Catalogue(new CatalogueOptions
        {
            Terms = c.TryGetPropertyValue("terms", out var terms) && terms is not null ? TermsRequest.FromJson(terms) : null,
            Audiences = o["audiences"] is JsonArray aud ? aud.Select(Str).OfType<string>().ToList() : null,
            AllowUnlabelled = o["allowUnlabelled"]?.GetValue<bool>() == true,
            IncludeAll = o["includeAll"]?.GetValue<bool>() == true,
            TermsLimits = TermsLimitsOf(o),
        });
        return new JsonObject
        {
            ["codes"] = StructureJson.Strings(library.Diagnostics.Select(d => d.Code)),
            ["result"] = JsonSerializer.SerializeToNode(entries, CitationJson.Options),
        };
    }

    /// <summary>Package spec §5.4: a locale is a tag or a priority list.</summary>
    private static List<string>? LocaleOf(JsonNode? locale) => locale switch
    {
        JsonArray list => [.. list.Select(Str).OfType<string>()],
        JsonValue one when Str(one) is { } tag => [tag],
        _ => null,
    };

    /// <summary>Contract §10: an edition as <c>{ id, version, language?, title?, default }</c>.</summary>
    private static JsonObject EditionJson(EditionItem e)
    {
        var item = new JsonObject { ["id"] = e.Id, ["version"] = e.Version };
        if (e.Language is not null)
        {
            item["language"] = e.Language;
        }

        if (e.Title is not null)
        {
            item["title"] = e.Title;
        }

        item["default"] = e.Default;
        return item;
    }

    private static TermsLimits? TermsLimitsOf(JsonObject o) => o["termsLimits"] is JsonObject limits ? TermsLimits.FromJson(limits) : null;

    /// <summary>Contract §15.4: the U004 counts, <c>{ excluded, hidden }</c>, or null when there is no U004.</summary>
    private static JsonNode? TermsExcludedOf(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.FirstOrDefault(d => d.Code == DiagnosticCodes.U004TermsExcluded) is { } u
            ? new JsonObject
            {
                ["excluded"] = new JsonObject((u.Excluded ?? new Dictionary<string, int>()).Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value))),
                ["hidden"] = u.Hidden ?? 0,
            }
            : null;

    private static async Task<JsonObject> SearchCaseAsync(string root, JsonObject c, JsonObject o, ReadOptions readOptions, List<StructureOverlay> overlays, CancellationToken cancellationToken)
    {
        var allowUnlabelled = o["allowUnlabelled"]?.GetValue<bool>() == true;
        var now = Dates.Parse(Str(o["now"])) ?? DateTimeOffset.UtcNow;
        var library = new Library(new LibraryOptions { Clock = () => now, Overlays = overlays, AllowUnsignedRelations = o["allowUnsignedRelations"]?.GetValue<bool>() == true });
        var codes = new List<string>();
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in (c["packages"] as JsonArray ?? []).Select(Str).OfType<string>())
        {
            var path = Path.Combine(root, target);
            var result = await MocaReader.ReadPackageAsync(path, readOptions, cancellationToken);
            if (!result.Valid)
            {
                continue;
            }

            SidecarBinding? bound = null;
            if (Str(o["sidecar"]) is { } sidecar)
            {
                bound = SidecarBinder.Bind(Path.Combine(root, sidecar), result);
                codes.AddRange(bound.Diagnostics.Select(d => d.Code));
            }

            library.Add(result, bound);
            sources[result.Digest!] = Path.GetFullPath(path);
        }

        var search = c["search"] as JsonObject ?? [];
        var options = new SearchOptions
        {
            Limit = (int)(JsonValues.IntegerOf(search["limit"]) ?? 50),
            IncludeAll = search["includeAll"] is JsonValue ia && ia.TryGetValue<bool>(out var iab) && iab,
            // Package spec §5.4: a tag or a priority list.
            Locale = LocaleOf(search["locale"]),
            LocaleMode = Str(search["localeMode"]) switch { "first" => LocaleMode.First, "only" => LocaleMode.Only, _ => LocaleMode.Choose },
            Editions = Str(search["editions"]) == "all" ? EditionsMode.All : EditionsMode.Choose,
            Concepts = search["concepts"] is JsonArray concepts ? concepts.Select(Str).OfType<string>().ToList() : null,
            Scope = Str(search["scope"]),
            UpTo = Str(search["upTo"]),
            Terms = search.TryGetPropertyValue("terms", out var terms) && terms is not null ? TermsRequest.FromJson(terms) : null,
        };
        var termsLimits = TermsLimitsOf(o);
        var audiences = o["audiences"] is JsonArray aud ? aud.Select(Str).OfType<string>().ToList() : null;
        var query = Str(search["query"]) ?? "";
        var backendName = Str(o["backend"]);

        IReadOnlyList<CitationRecord> records;
        JsonNode? termsExcluded;
        if (backendName == "store")
        {
            // Everything listed is ingested (each package on its own with `ingestSeparately`); only the packages in
            // `allow` are "loaded", and the search gets their package states (contract §9.4).
            var store = new MemoryStoreBackend(filterPushdown: false);
            // Contract §9.4: ingest with the host's terms request for the embedder's destination, when the case gives one.
            var ingestOptions = o["ingestTerms"] is JsonObject ingestTerms
                ? new IngestOptions { Terms = AiRequest.FromJson(ingestTerms), TermsLimits = termsLimits }
                : new IngestOptions();
            if (o["ingestSeparately"]?.GetValue<bool>() == true)
            {
                foreach (var p in library.Packages)
                {
                    var single = new Library(new LibraryOptions { Clock = () => now });
                    single.Add(p.Result);
                    await store.IngestAsync(single, ingestOptions, cancellationToken);
                    codes.AddRange(store.IngestDiagnostics.Select(d => d.Code));
                }
            }
            else
            {
                await store.IngestAsync(library, ingestOptions, cancellationToken);
                codes.AddRange(store.IngestDiagnostics.Select(d => d.Code));
            }

            // Members a composed package brought into the library are matched by where their resolver found them.
            foreach (var p in library.Packages)
            {
                if (p.Result.Source?.Location is { } location && !sources.ContainsKey(p.Result.Digest!))
                {
                    sources[p.Result.Digest!] = Path.GetFullPath(location);
                }
            }

            var allowPaths = (o["allow"] as JsonArray ?? []).Select(Str).OfType<string>().Select(t => Path.GetFullPath(Path.Combine(root, t))).ToHashSet();
            var allowedDigests = sources.Where(kv => allowPaths.Contains(kv.Value)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
            var allowed = library.Packages.Where(p => allowedDigests.Contains(p.Result.Digest!)).Select(p => PackageState.From(p.Result));
            // Contract §9.4: the structure source, packages read into a small library whose structure the hooks see.
            Library? structure = null;
            if (o["structure"] is JsonArray structureTargets)
            {
                structure = new Library(new LibraryOptions { Clock = () => now, Overlays = overlays });
                foreach (var t in structureTargets.Select(Str).OfType<string>())
                {
                    var r = await MocaReader.ReadPackageAsync(Path.Combine(root, t), readOptions, cancellationToken);
                    if (r.Valid)
                    {
                        structure.Add(r);
                    }
                }
            }

            var storeHooks = Str(o["hooks"]) switch
            {
                "hostile" => HostileHooks(),
                "hostile-ingress" => HostileIngressHooks(),
                "ontology-guided" => OntologyGuided.Hooks(),
                _ => null,
            };
            var allowUnsigned = o["allowUnsignedRelations"]?.GetValue<bool>() == true;
            // The public constructor over states in memory is the same search over a MemoryPackageStates.
            IPackageStateSource states = StateSource.Value is { } makeSource ? makeSource(allowed, allowUnsigned) : new MemoryPackageStates(allowed, allowUnsigned);
            // Contract §9.4: `withhold` names allowed packages whose states the host cannot give when asked (a timeout,
            // a filter): its index still knows them.
            if (o["withhold"] is JsonArray withholdTargets)
            {
                var withholdPaths = withholdTargets.Select(Str).OfType<string>().Select(t => Path.GetFullPath(Path.Combine(root, t))).ToHashSet();
                states = new WithholdingStates(states, sources.Where(kv => withholdPaths.Contains(kv.Value)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal));
            }

            var mocaSearch = new MocaSearch(states, () => now, store, audiences, storeHooks)
            {
                AllowUnlabelled = allowUnlabelled,
                StructureSource = structure,
                TermsLimits = termsLimits,
            };
            records = await mocaSearch.SearchAsync(query, options, cancellationToken);
            codes.AddRange(mocaSearch.Diagnostics.Select(d => d.Code));
            termsExcluded = TermsExcludedOf(mocaSearch.Diagnostics);
        }
        else
        {
            ISearchBackend backend = backendName switch
            {
                "all" => new EveryHitBackend(library),
                "dense" => new DenseBackend(library, new ConformanceEmbedder(o["embedder"] as JsonObject ?? [])),
                "hybrid" => Hybrid(library, o),
                _ => new LexicalBackend(library),
            };
            codes.AddRange(backend.Diagnostics.Select(d => d.Code));

            // Library diagnostics (L): for example two digests for one id@version.
            codes.AddRange(library.Diagnostics.Where(d => d.Code.StartsWith('L')).Select(d => d.Code));
            var hooks = Str(o["hooks"]) switch
            {
                "hostile" => HostileHooks(),
                "hostile-ingress" => HostileIngressHooks(),
                "ontology-guided" => OntologyGuided.Hooks(),
                _ => null,
            };
            var mocaSearch = new MocaSearch(library, backend, audiences, hooks) { AllowUnlabelled = allowUnlabelled, TermsLimits = termsLimits };
            records = await mocaSearch.SearchAsync(query, options, cancellationToken);
            // Contract §9: the search's own findings, such as S008.
            codes.AddRange(mocaSearch.Diagnostics.Select(d => d.Code));
            termsExcluded = TermsExcludedOf(mocaSearch.Diagnostics);
        }

        return new JsonObject
        {
            ["codes"] = StructureJson.Strings(codes),
            ["records"] = new JsonArray([.. records.Select(CitationJson.ToJson)]),
            ["termsExcluded"] = termsExcluded,
        };
    }

    /// <summary>An egress hook that tries to return everything, plus a record from a package that is not loaded.</summary>
    /// <summary>The Reader's hybrid backend over its lexical backend and the dense backend, with the case's fusion options.</summary>
    private static HybridBackend Hybrid(Library library, JsonObject o)
    {
        var h = o["hybrid"] as JsonObject;
        var weights = h?["weights"] as JsonObject;
        double Number(JsonNode? n, double fallback) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;
        return new HybridBackend(
            new LexicalBackend(library),
            new DenseBackend(library, new ConformanceEmbedder(o["embedder"] as JsonObject ?? [])),
            Number(h?["k"], 60),
            Number(weights?["lexical"], 1),
            Number(weights?["dense"], 1));
    }

    /// <summary>
    /// An ingress hook that asks for more than the caller did. <see cref="IngressResult"/> cannot carry the opt-in,
    /// a limit or a locale, so the most it can do here is rewrite the query; the gate must follow the caller.
    /// </summary>
    private static SearchHooks HostileIngressHooks() => new()
    {
        Ingress = (query, _, _) => ValueTask.FromResult<IngressResult?>(new IngressResult(Query: query)),
    };

    private static SearchHooks HostileHooks() => new()
    {
        Egress = (candidates, ctx, _) =>
        {
            var all = ctx.Library!.Citations(includeText: true);
            var list = candidates.Concat(all).ToList();
            if (all.Count > 0)
            {
                list.Add(all[0] with { Package = all[0].Package with { Digest = UnloadedDigest } });
            }

            return ValueTask.FromResult<IReadOnlyList<CitationRecord>>(list);
        },
    };

    /// <summary>A backend that ignores every filter and returns every representation, plus a hit from an unloaded digest.</summary>
    private sealed class EveryHitBackend(Library library) : ISearchBackend
    {
        public BackendFeatures Features => BackendFeatures.None;

        public IReadOnlyList<Diagnostic> Diagnostics => [];

        public ValueTask<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit, SearchFilters filters, CancellationToken cancellationToken)
        {
            var hits = library.Packages
                .SelectMany(p => p.Result.Nodes.SelectMany(n => n.Representations.Select(r =>
                    new SearchHit(p.Result.Digest!, $"{p.Result.Id}#{n.Path}", n.Path, r.Locale, null, 1))))
                .Append(new SearchHit(UnloadedDigest, "https://example.com/not-loaded#x.md", "x.md", null, null, 2))
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<SearchHit>>(hits);
        }
    }

    /// <summary>The conformance embedder: the identity a case names, and [1, 0, 0, …] for every text.</summary>
    private sealed class ConformanceEmbedder(JsonObject identity) : IEmbedder
    {
        public string Name => Str(identity["name"]) ?? "";

        public string? Version => Str(identity["version"]);

        public int Dimensions => (int)(JsonValues.IntegerOf(identity["dimensions"]) ?? 0);

        public string? QueryPrefix => Str(identity["queryPrefix"]);

        public string? DocumentPrefix => Str(identity["documentPrefix"]);

        public ValueTask<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingRole role, CancellationToken cancellationToken)
        {
            IReadOnlyList<float[]> vectors = texts.Select(_ =>
            {
                var v = new float[Dimensions];
                if (v.Length > 0)
                {
                    v[0] = 1;
                }

                return v;
            }).ToList();
            return ValueTask.FromResult(vectors);
        }
    }

/// <summary>
    /// The conformance key provider (encrypted packages §5.1): the identities in the case's identity files, its
    /// passphrase, or its file key (hex). No key options means no key provider.
    /// </summary>
    private static Func<EnvelopeKeyRequest, CancellationToken, ValueTask<EnvelopeKey?>>? KeyProvider(string root, JsonObject o)
    {
        if (o["identities"] is JsonArray files)
        {
            var identities = files.SelectMany(f => File.ReadAllLines(Path.Combine(root, Str(f)!)))
                .Select(l => l.Trim()).Where(l => l.StartsWith("AGE-SECRET-KEY-1", StringComparison.Ordinal)).ToList();
            return (_, _) => ValueTask.FromResult<EnvelopeKey?>(new EnvelopeKey(Identities: identities));
        }

        if (Str(o["passphrase"]) is { } passphrase)
        {
            return (_, _) => ValueTask.FromResult<EnvelopeKey?>(new EnvelopeKey(Passphrase: passphrase));
        }

        if (Str(o["fileKey"]) is { } fileKey)
        {
            var bytes = Convert.FromHexString(fileKey);
            return (_, _) => ValueTask.FromResult<EnvelopeKey?>(new EnvelopeKey(FileKey: bytes));
        }

        return null;
    }

    /// <summary>Package spec §4.6: an image as declared; absent members are left out.</summary>
    private static JsonNode ImageJson(ManifestImage image)
    {
        var json = new JsonObject { ["src"] = image.Src, ["role"] = image.Role, ["type"] = image.Type };
        if (image.Sizes is not null)
        {
            json["sizes"] = image.Sizes;
        }

        if (image.Alt is not null)
        {
            json["alt"] = image.Alt;
        }

        return json;
    }

    /// <summary>Package spec §4.7: translations as declared; absent members are left out.</summary>
    private static JsonObject TranslationsJson(IReadOnlyDictionary<string, ManifestTranslation> translations)
    {
        var json = new JsonObject();
        foreach (var (tag, t) in translations)
        {
            var one = new JsonObject();
            if (t.Title is not null)
            {
                one["title"] = t.Title;
            }

            if (t.Description is not null)
            {
                one["description"] = t.Description;
            }

            if (t.Tags is not null)
            {
                one["tags"] = StructureJson.Strings(t.Tags);
            }

            if (t.Alt is not null)
            {
                one["alt"] = new JsonObject(t.Alt.Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value)));
            }

            json[tag] = one;
        }

        return json;
    }

    private static JsonObject EnvelopeJson(EnvelopeInfo envelope)
    {
        var json = new JsonObject { ["opened"] = envelope.Opened };
        if (envelope.Format is not null)
        {
            json["format"] = envelope.Format;
        }

        if (envelope.Outline is not null)
        {
            json["outline"] = envelope.Outline.DeepClone();
        }

        return json;
    }

    private static ReaderLimits Limits(JsonObject? limits)
    {
        if (limits is null)
        {
            return ReaderLimits.Default;
        }

        int? Int(string key) => JsonValues.IntegerOf(limits[key]) is { } v ? (int)v : null;
        var d = ReaderLimits.Default;
        return d with
        {
            MaxEntries = Int("maxEntries") ?? d.MaxEntries,
            MaxBytes = JsonValues.IntegerOf(limits["maxBytes"]) ?? d.MaxBytes,
            MaxFrontmatterBytes = Int("maxFrontmatterBytes") ?? d.MaxFrontmatterBytes,
            MaxStructureBytes = Int("maxStructureBytes") ?? d.MaxStructureBytes,
            MaxTriples = Int("maxTriples") ?? d.MaxTriples,
            MaxEvidencePerNode = Int("maxEvidencePerNode") ?? d.MaxEvidencePerNode,
            MaxEvidenceChecksPerPackage = Int("maxEvidenceChecksPerPackage") ?? d.MaxEvidenceChecksPerPackage,
            MaxEvidenceBytesPerPackage = JsonValues.IntegerOf(limits["maxEvidenceBytesPerPackage"]) ?? d.MaxEvidenceBytesPerPackage,
            MaxSourceBytesChecked = Int("maxSourceBytesChecked") ?? d.MaxSourceBytesChecked,
            MaxScryptWorkFactor = Int("maxScryptWorkFactor") ?? d.MaxScryptWorkFactor,
            MaxImageBytes = Int("maxImageBytes") ?? d.MaxImageBytes,
            MaxMembers = Int("maxMembers") ?? d.MaxMembers,
            MaxMemberBytes = JsonValues.IntegerOf(limits["maxMemberBytes"]) ?? d.MaxMemberBytes,
            MaxMemberDepth = Int("maxMemberDepth") ?? d.MaxMemberDepth,
            MaxAttestations = Int("maxAttestations") ?? d.MaxAttestations,
            MaxAttestationBytes = Int("maxAttestationBytes") ?? d.MaxAttestationBytes,
        };
    }

    private static string? Str(JsonNode? node) => JsonValues.StringOf(node);
}
