using OpenMoca.Reader.Content;
using Xunit;

namespace OpenMoca.Reader.Tests;

/// <summary>Package spec §5.4: choosing a representation by language, with the same vectors as the reference Reader's.</summary>
public sealed class LocaleLookupTests
{
    private static ContentNode Node(string? language, params string[] tags)
    {
        var node = new ContentNode { Path = "a.md", Language = language };
        node.Representations.Add(Rep(null));
        foreach (var tag in tags)
        {
            node.Representations.Add(Rep(tag));
        }

        return node;
    }

    private static Representation Rep(string? locale) => new()
    {
        Locale = locale,
        File = locale is null ? "content/a.md" : $"content/a.{locale}.md",
        Frontmatter = [],
        Body = "",
        BodyOffset = 0,
    };

    private static string Pick(ContentNode node, params string[] locale) =>
        Citations.Citations.PickRepresentation(node, locale).Locale ?? "default";

    [Fact]
    public void Lookup_ASiblingRegion_IsFoundThroughTheTruncatedRequest()
    {
        Assert.Equal("pt-BR", Pick(Node("en", "pt-BR", "pt-PT"), "pt-AO"));
        Assert.Equal("es-ES", Pick(Node("en", "es-ES"), "es-419"));
        Assert.Equal("fr-CA", Pick(Node("en", "fr-CA"), "fr-BE"));
    }

    [Fact]
    public void Lookup_TheDefaultFile_IsTaggedWithTheManifestLanguage()
    {
        Assert.Equal("default", Pick(Node("en", "en-GB"), "en"));
        Assert.Equal("default", Pick(Node("en", "en-GB"), "en-US"));
        Assert.Equal("en-GB", Pick(Node("en", "en-GB"), "en-GB"));
        // With no manifest language the default is only the fallback.
        Assert.Equal("en-GB", Pick(Node(null, "en-GB"), "en"));
    }

    [Fact]
    public void Lookup_EqualComesBeforeLonger_AtEachTruncation()
    {
        Assert.Equal("fr", Pick(Node("en", "fr", "fr-BE"), "fr-CA"));
        Assert.Equal("zh-Hant-HK", Pick(Node("en", "zh-Hant-HK", "zh-Hans"), "zh-Hant-TW"));
        Assert.Equal("pt-BR", Pick(Node("en", "pt-PT", "pt-BR"), "pt"));
        Assert.Equal("PT-br", Pick(Node("en", "PT-br"), "pt-br"));
    }

    [Fact]
    public void Lookup_APriorityList_TriesEachEntryInFullBeforeTheNext()
    {
        Assert.Equal("de", Pick(Node("en", "fr", "de"), "it", "de", "fr"));
        Assert.Equal("fr", Pick(Node("en", "fr"), "fr-CA", "en"));
        Assert.Equal("default", Pick(Node("de", "fr"), "it", "de"));
        Assert.Equal("default", Pick(Node("en", "fr"), "it", "ja"));
        Assert.Equal("default", Pick(Node("en", "fr")));
    }

    [Fact]
    public void ListAndMatches_FollowTheLookup()
    {
        Assert.Equal(["fr", "en"], LocaleLookup.List(["fr", "", null, "en"]));
        Assert.Empty(LocaleLookup.List(null));
        Assert.True(LocaleLookup.Matches("fr", ["fr-CA"]));
        Assert.True(LocaleLookup.Matches("pt-BR", ["pt-AO"]));
        Assert.False(LocaleLookup.Matches("en", ["fr"]));
        Assert.False(LocaleLookup.Matches(null, ["fr"]));
        // RFC 4647 §3.4: a trailing single-character subtag goes with the one after it, so en-a-bbb truncates to en.
        Assert.Null(LocaleLookup.Lookup([("x", "x")], ["en-a-bbb"]));
        Assert.Equal("en", LocaleLookup.Lookup([("en", "en")], ["en-a-bbb"]));
    }

    [Fact]
    public async Task LibraryGet_WithAPriorityList_ChoosesByTheLookup()
    {
        var ct = TestContext.Current.CancellationToken;
        var library = new Library().Add(await MocaReader.ReadPackageAsync(Path.Combine(MocaSpec.Examples, "support-kb"), cancellationToken: ct));
        var id = library.Packages[0].Result.Id + "#refund-window.md";

        Assert.Equal("fr", library.Get(id, ["fr-CA", "en"])!.Node.Locale);
        Assert.Equal(library.Packages[0].Result.Manifest!["language"]!.GetValue<string>(), library.Get(id, ["it"])!.Node.Locale);
    }

    [Fact]
    public void LocaleRequest_TakesATagOrAPriorityList_AndEmptyIsNoRequest()
    {
        LocaleRequest? one = "fr";
        LocaleRequest? list = ["fr-CA", "", "en"];
        LocaleRequest? array = new[] { "pt-AO", "en" };
        LocaleRequest? none = "";
        LocaleRequest? empty = [];

        Assert.Equal(["fr"], one!);
        Assert.Equal(["fr-CA", "en"], list!);
        Assert.Equal(["pt-AO", "en"], array!);
        Assert.Null(none);
        Assert.True(empty!.IsEmpty);
        Assert.Equal("default", Citations.Citations.PickRepresentation(Node("en", "fr"), empty).Locale ?? "default");
    }

    [Fact]
    public async Task SearchAndGet_TakeAPlainTag()
    {
        var ct = TestContext.Current.CancellationToken;
        var library = new Library().Add(await MocaReader.ReadPackageAsync(Path.Combine(MocaSpec.Examples, "support-kb"), cancellationToken: ct));
        var id = library.Packages[0].Result.Id + "#refund-window.md";

        Assert.Equal("fr", library.Get(id, "fr")!.Node.Locale);
        var french = await library.SearchAsync("remboursement", new Search.SearchOptions { Locale = "fr", Limit = 3 }, cancellationToken: ct);

        Assert.NotEmpty(french);
        Assert.All(french, r => Assert.Equal("fr", r.Node.Locale));
    }
    [Fact]
    public void Pick_WhenTheDefaultIsNotACandidate_FallsBackToTheLowestTag()
    {
        // Contract §9.2 step 5.4, with the reference Reader's vectors.
        var node = Node("en", "fr", "de", "pt-BR");
        static bool NotDefault(Representation r) => r.Locale is not null;
        Assert.Equal("de", Citations.Citations.PickRepresentation(node, ["es"], NotDefault)!.Locale);
        Assert.Equal("de", Citations.Citations.PickRepresentation(node, ["en"], NotDefault)!.Locale);
        Assert.Equal("fr", Citations.Citations.PickRepresentation(node, ["fr"], NotDefault)!.Locale);
        Assert.Equal("fr", Citations.Citations.PickRepresentation(node, ["es"], r => r.Locale is "pt-BR" or "fr")!.Locale);
        Assert.Null(Citations.Citations.PickRepresentation(node, ["es"], _ => false));
    }

    [Fact]
    public void StoredFile_Kept_FollowsThePolicyAndTheAudience()
    {
        // Contract §9.4: a file a package state lists passes steps 5.2 and 5.3 as its citation record would.
        var now = DateTimeOffset.Parse("2026-11-28T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(new StoredFile { Tag = "fr", Status = "stable" }.Kept(now, false, false, null, false));
        Assert.False(new StoredFile { Tag = "fr", Status = "deprecated" }.Kept(now, false, false, null, false));
        Assert.True(new StoredFile { Tag = "fr", Status = "deprecated" }.Kept(now, false, true, null, false));
        Assert.False(new StoredFile { Tag = "fr", Status = "stable", ValidUntil = "2026-01-01T00:00:00Z" }.Kept(now, false, false, null, false));
        Assert.False(new StoredFile { Tag = "fr", Status = "stable" }.Kept(now, true, false, null, false));
        Assert.False(new StoredFile { Tag = "fr", Status = "stable", Audience = "staff" }.Kept(now, false, false, ["public"], false));
        Assert.True(new StoredFile { Tag = "fr", Status = "stable", Audience = "public" }.Kept(now, false, false, ["public"], false));
    }
    [Fact]
    public void OwnsSlot_OnlyInsideTheCompositesNamespace()
    {
        // Package spec §7.4, "A slot".
        Assert.True(Structure.Editions.OwnsSlot("https://example.com/course", "https://example.com/course#bread"));
        Assert.True(Structure.Editions.OwnsSlot("https://example.com/course", "https://example.com/course/bread"));
        Assert.False(Structure.Editions.OwnsSlot("https://example.com/course", "https://example.com/course-b#bread"));
        Assert.False(Structure.Editions.OwnsSlot(null, "https://example.com/course#bread"));
    }

    [Theory]
    [InlineData("2.0.0", "1.9.9", 1)]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("1.0.0-rc.1", "1.0.0", -1)]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-1", "1.0.0-alpha", -1)]
    [InlineData("1.0.0+build.2", "1.0.0+build.1", 0)]
    public void CompareSemver_FollowsSemVerPrecedence(string a, string b, int expected)
    {
        // Package spec §7.4, "Display", with the reference Reader's vectors.
        Assert.Equal(expected, Structure.Editions.CompareSemver(a, b));
    }

    [Fact]
    public void PackageInForce_IgnoresAWindowThatEndsBeforeItStarts()
    {
        var now = DateTimeOffset.Parse("2026-11-28T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(Search.Availability.PackageInForce(null, "2026-01-01T00:00:00Z", now));
        Assert.False(Search.Availability.PackageInForce("2026-12-01T00:00:00Z", null, now));
        Assert.True(Search.Availability.PackageInForce("2026-12-01T00:00:00Z", "2026-01-01T00:00:00Z", now));
    }
    [Fact]
    public void StoreIndex_HasSlots_OnlyWhenAComposerHasEditionGroups()
    {
        // Package spec §7.4: a store search with a locale asks for more than the limit only when a slot may fold.
        static PackageState State(string digest, IReadOnlyList<Structure.EditionSlot>? slots) => new()
        {
            Digest = digest,
            Id = $"https://example.com/{digest}",
            Version = "1.0.0",
            Composition = new Structure.CompositionState
            {
                Members = [new Structure.CompositionMember { Digest = "sha256:m", Id = "https://example.com/m", Direct = true, Bound = false, Nodes = [], Parents = [] }],
                Up = new Dictionary<string, IReadOnlyList<string>>(),
                Slots = slots,
            },
        };

        Assert.False(Search.StoreIndex.Build([State("a", null)], false).HasSlots);
        var slot = new Structure.EditionSlot { Iri = "https://example.com/b#s", Editions = ["https://example.com/m"] };
        Assert.True(Search.StoreIndex.Build([State("a", null), State("b", [slot])], false).HasSlots);
    }
    [Fact]
    public void Lookup_WhenTheEntryNamesAScript_TakesNoSiblingInAnotherScript()
    {
        // Package spec §5.4, with the reference Reader's vectors.
        var n = Node("en", "zh-Hans", "sr-Cyrl", "zh-Hant-HK");
        Assert.Equal("zh-Hant-HK", Pick(n, "zh-Hant-TW", "en"));
        Assert.Equal("default", Pick(Node("en", "zh-Hans"), "zh-Hant-TW", "en"));
        Assert.Equal("default", Pick(n, "sr-Latn", "en"));
        Assert.Equal("zh-Hans", Pick(n, "zh"));
        Assert.Equal("zh-Hans", Pick(n, "zh-TW"));
    }

    [Fact]
    public void Trimmed_KeepsSixteenEntriesOfAtMostThirtyFiveCharacters()
    {
        var many = Enumerable.Range(0, 20).Select(i => $"x{i}").ToList();
        var (list, dropped) = LocaleLookup.Trimmed(many);
        Assert.Equal(many.Take(16), list);
        Assert.Equal(4, dropped);
        var tooLong = LocaleLookup.Trimmed(["a-" + new string('b', 34), "fr"]);
        Assert.Equal(["fr"], tooLong.List);
        Assert.Equal(1, tooLong.Dropped);
        Assert.Equal(0, LocaleLookup.Trimmed(["a-" + new string('b', 33)]).Dropped);
    }

    [Fact]
    public void Choose_TagsEditionsWithTheirLocales_AndFallsBackToTheCompositesLanguage()
    {
        // Package spec §7.4, "Choosing", with the reference Reader's vectors.
        var slot = new Structure.EditionSlot { Iri = "https://example.com/c#s", Editions = ["https://example.com/ar", "https://example.com/en", "https://example.com/zh"], Default = "https://example.com/zh" };
        var tags = new Dictionary<string, IReadOnlyList<string>>
        {
            ["https://example.com/ar"] = ["ar"],
            ["https://example.com/en"] = ["en", "fr"],
        };
        Assert.Equal("https://example.com/en", Structure.Editions.Choose(slot, tags, ["fr"], null));
        Assert.Equal("https://example.com/en", Structure.Editions.Choose(slot, tags, ["de"], "en"));
        Assert.Equal("https://example.com/ar", Structure.Editions.Choose(slot, tags, ["de"], null));
        Assert.Equal("https://example.com/ar", Structure.Editions.Choose(slot, tags, ["de"], "ja"));
    }
}
