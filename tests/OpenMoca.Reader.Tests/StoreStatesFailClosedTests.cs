using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using OpenMoca.Reader.ConformanceAdapter;
using OpenMoca.Reader.Diagnostics;
using OpenMoca.Reader.Json;
using OpenMoca.Reader.Search;
using Xunit;

namespace OpenMoca.Reader.Tests;

/// <summary>
/// A store search over states supplied on demand fails closed (Reader contract §9.4): a record whose own, composing or
/// relating package's state was asked for and not given is withheld with <c>S011_STATE_MISSING</c>, never returned as if
/// nothing limited it; and a cached index that disagrees with the loaded states is corrected for the search, so relation
/// effects come from the same states as <c>signed</c>.
/// </summary>
public sealed class StoreStatesFailClosedTests
{
    private static readonly Lazy<JsonObject> Corpus = new(() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(MocaSpec.Conformance, "cases.json")))!.AsObject());

    private static JsonObject Case(string id, Action<JsonObject>? change = null)
    {
        var c = (JsonObject)Corpus.Value["cases"]!.AsArray().OfType<JsonObject>().Single(x => JsonValues.StringOf(x["id"]) == id).DeepClone();
        change?.Invoke(c);
        return c;
    }

    private static Task<JsonObject> Run(JsonObject c) => ConformanceCases.ActualForAsync(MocaSpec.Conformance, c, TestContext.Current.CancellationToken);

    private static List<string> Refs(JsonObject actual) =>
        [.. actual["records"]!.AsArray().OfType<JsonObject>().Select(r => JsonValues.StringOf(r["node"]?["ref"])!)];

    private static List<string> Codes(JsonObject actual) => [.. actual["codes"]!.AsArray().Select(JsonValues.StringOf).OfType<string>()];

    [Fact]
    public async Task UpTo_ComposersStateMissing_WithholdsTheMembersRecords()
    {
        // The review's S1: upTo w1, the composer's state left out of the load. Before, late.md came back past upTo.
        var whole = await Run(Case("search-upto-member-signed-store"));
        Assert.Contains("https://example.com/conformance/upto-member@1.0.0#early.md", Refs(whole));
        Assert.DoesNotContain(DiagnosticCodes.S011StateMissing, Codes(whole));

        var actual = await Run(Case("search-upto-member-signed-store", c =>
            c["options"]!["withhold"] = new JsonArray("fixtures/upto-member-signed/composer")));

        Assert.DoesNotContain("https://example.com/conformance/upto-member@1.0.0#late.md", Refs(actual));
        Assert.Empty(Refs(actual));
        Assert.Contains(DiagnosticCodes.S011StateMissing, Codes(actual));
    }

    [Fact]
    public async Task Composition_ComposersStateMissing_WithholdsTheMembers_AndKeepsTheRest()
    {
        // Without upTo: bindings, edition folding and composite terms all come from the composer's state.
        var actual = await Run(Case("search-composition-store", c =>
        {
            c["search"]!.AsObject().Remove("scope");
            c["options"]!["withhold"] = new JsonArray("fixtures/composite/season-1");
        }));

        var refs = Refs(actual);
        Assert.Contains(DiagnosticCodes.S011StateMissing, Codes(actual));
        // The season composes episodes 1 and 2 and its own state is missing: none of their records, nor its own.
        Assert.DoesNotContain(refs, r => r.Contains("series-episode-1", StringComparison.Ordinal)
            || r.Contains("series-episode-2", StringComparison.Ordinal) || r.Contains("series-season-1", StringComparison.Ordinal));
        // Episode 3 is not in the season, and the show depends on no missing state: both still come back.
        Assert.Contains(refs, r => r.StartsWith("https://example.com/conformance/series-episode-3@", StringComparison.Ordinal));
        // The show depends on no missing state.
        Assert.Contains(refs, r => r.StartsWith("https://example.com/conformance/series-show@", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Relations_ActingPackagesStateMissing_WithholdsTheRecordsItActsOn()
    {
        // Version 2.0.0 supersedes 1.0.0; its state is not given. 1.0.0 must not come back as if nothing superseded it.
        var actual = await Run(Case("search-store-recomputed", c =>
        {
            c["search"]!["includeAll"] = true;
            c["options"]!["withhold"] = new JsonArray("fixtures/search-policy/v2");
        }));

        Assert.Empty(Refs(actual));
        Assert.Contains(DiagnosticCodes.S011StateMissing, Codes(actual));
    }

    [Fact]
    public async Task StaleIndex_StatesRecomputedAsUnsigned_GivesTheRecordsARebuiltIndexGives()
    {
        // The review's S2: the host recomputes every state as unsigned (a key removed) and keeps its old index.
        static PackageState Unsigned(PackageState s) => s with { Signers = [], RelationScopes = [] };

        ConformanceCases.StateSource.Value = (states, allowUnsigned) => new MemoryPackageStates(states.Select(Unsigned), allowUnsigned);
        JsonObject rebuilt;
        try
        {
            rebuilt = await Run(Case("search-store-recomputed"));
        }
        finally
        {
            ConformanceCases.StateSource.Value = null;
        }

        ConformanceCases.StateSource.Value = (states, allowUnsigned) => new StaleIndexStates(states.ToList(), Unsigned, allowUnsigned);
        JsonObject stale;
        try
        {
            stale = await Run(Case("search-store-recomputed"));
        }
        finally
        {
            ConformanceCases.StateSource.Value = null;
        }

        // Unsigned, 2.0.0 no longer supersedes 1.0.0, so both versions' records come back, with or without a fresh index.
        Assert.Contains("https://example.com/conformance/search-policy@1.0.0#current.md", Refs(rebuilt));
        Assert.Equal(rebuilt.ToJsonString(), stale.ToJsonString());
    }

    [Fact]
    public void Index_WithAndWithout_GiveWhatBuildingAgainGives()
    {
        var states = Enumerable.Range(0, 6).Select(i => new PackageState
        {
            Digest = $"sha256:{i:x64}",
            Id = $"https://example.com/p/{i % 3}",
            Version = $"{i}.0.0",
            Relations = i == 4 ? [new JsonObject { ["type"] = "supersedes", ["target"] = "https://example.com/p/0" }] : [],
            RelationScopes = ["https://example.com/p/"],
        }).ToList();
        var index = StoreIndex.Build(states, allowUnsignedRelations: false);
        Assert.NotEmpty(index.Relations.Superseded);
        Assert.All(states, s => Assert.True(index.Agrees(s)));

        var unsigned = states[4] with { RelationScopes = [] };
        Assert.False(index.Agrees(unsigned));
        var updated = index.With(unsigned);
        var built = StoreIndex.Build(states.Select(s => s.Digest == unsigned.Digest ? unsigned : s), allowUnsignedRelations: false);
        Assert.True(updated.Agrees(unsigned));
        Assert.Equal(built.FingerprintOf(unsigned.Digest), updated.FingerprintOf(unsigned.Digest));
        Assert.Empty(updated.Relations.Superseded);
        Assert.Equal(built.Count, updated.Count);
        // The old index is unchanged.
        Assert.NotEmpty(index.Relations.Superseded);

        var removed = index.Without(states[4].Digest);
        Assert.Equal(5, removed.Count);
        Assert.Null(removed.FingerprintOf(states[4].Digest));
        Assert.Empty(removed.Relations.Superseded);
        Assert.Same(index, index.Without("sha256:none"));
    }

    [Fact]
    public async Task Search_WhenMeasured_CountsWithheldRecordsAndStaleStates_InItsOwnTrace()
    {
        // A metric listener hears every test in the process: keep only measurements taken inside this test's own trace.
        var measured = new ConcurrentQueue<(string Instrument, long Value, string? Role)>();
        using var testSource = new ActivitySource("OpenMoca.Reader.Tests.StoreStatesFailClosed");
        using var spans = new ActivityListener
        {
            ShouldListenTo = s => s.Name == ReaderTelemetry.SourceName || s.Name == testSource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(spans);
        ActivityTraceId trace = default;
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ReaderTelemetry.SourceName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (Activity.Current is { } current && current.TraceId == trace)
            {
                string? role = null;
                foreach (var tag in tags)
                {
                    role = tag.Key == "moca.state.role" ? tag.Value as string : role;
                }

                measured.Enqueue((instrument.Name, value, role));
            }
        });
        meters.Start();

        using (var parent = testSource.StartActivity("test"))
        {
            trace = parent!.TraceId;
            await Run(Case("search-upto-member-signed-store", c =>
                c["options"]!["withhold"] = new JsonArray("fixtures/upto-member-signed/composer")));
            ConformanceCases.StateSource.Value = (states, allowUnsigned) => new StaleIndexStates(states.ToList(), s => s with { Signers = [], RelationScopes = [] }, allowUnsigned);
            try
            {
                await Run(Case("search-store-recomputed"));
            }
            finally
            {
                ConformanceCases.StateSource.Value = null;
            }
        }

        var snapshot = measured.ToArray();
        var withheld = snapshot.Where(m => m.Instrument == ReaderTelemetry.RecordsWithheldMetric).ToList();
        Assert.Equal(2, withheld.Sum(m => m.Value));
        Assert.All(withheld, m => Assert.Equal("composer", m.Role));
        Assert.True(snapshot.Where(m => m.Instrument == ReaderTelemetry.IndexStaleMetric).Sum(m => m.Value) >= 1);
    }

    /// <summary>A host that recomputed its states and kept the index it built from the old ones.</summary>
    private sealed class StaleIndexStates(List<PackageState> old, Func<PackageState, PackageState> recompute, bool allowUnsigned) : IPackageStateSource
    {
        private readonly MemoryPackageStates _current = new(old.Select(recompute), allowUnsigned);

        public IReadOnlyList<string> Digests => _current.Digests;

        public StoreIndex Index { get; } = StoreIndex.Build(old, allowUnsigned);

        public bool Contains(string digest) => _current.Contains(digest);

        public ValueTask<IReadOnlyList<PackageState>> LoadAsync(IReadOnlyCollection<string> digests, CancellationToken cancellationToken) =>
            _current.LoadAsync(digests, cancellationToken);
    }
}
