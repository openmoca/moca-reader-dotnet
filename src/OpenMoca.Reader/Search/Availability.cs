using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMoca.Reader.Search;

/// <summary>
/// What a package can return to a search (package spec §7.4, "Choosing"; Reader contract §9.2 step 5.4, §9.4). A slot
/// chooses only among editions the search can return, so it never leaves a reader who could see one of its editions
/// with none. A package's file summary holds what steps 5.2 and 5.3 of the gate read, each distinct combination once,
/// so a library search and a store search (from the package state) decide alike.
/// </summary>
public static class Availability
{
    private static readonly ConditionalWeakTable<PackageResult, IReadOnlyList<StoredFile>> Summaries = [];

    private static readonly JsonSerializerOptions KeyOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Contract §9.4: the distinct combinations of what steps 5.2 and 5.3 read over every file of a package: status,
    /// the window the file ends up with and its audience; with the node's path too when the package's terms have
    /// node-level entries, so the terms gate can be applied to it. Ordered.
    /// </summary>
    public static IReadOnlyList<StoredFile> FileSummary(PackageResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Summaries.GetValue(result, Build);
    }

    private static IReadOnlyList<StoredFile> Build(PackageResult result)
    {
        var byPath = result.Terms?.Declared?["nodes"] is not null;
        var seen = new SortedDictionary<string, StoredFile>(StringComparer.Ordinal);
        foreach (var node in result.Nodes)
        {
            foreach (var rep in node.Representations)
            {
                var record = Citations.Citations.For(result, node, rep, DateTimeOffset.UnixEpoch);
                var file = new StoredFile
                {
                    Status = record.Trust.Status,
                    ValidFrom = record.Trust.ValidFrom,
                    ValidUntil = record.Trust.ValidUntil,
                    Audience = record.Audience,
                    AudienceInvalid = record.AudienceInvalid == true ? true : null,
                    Path = byPath ? node.Path : null,
                };
                seen.TryAdd(KeyOf(file), file);
            }
        }

        return [.. seen.Values];
    }

    /// <summary>The entry as the reference Reader writes it, keys in order, for a stable order.</summary>
    private static string KeyOf(StoredFile f)
    {
        var o = new JsonObject { ["status"] = f.Status };
        if (f.ValidFrom is not null)
        {
            o["validFrom"] = f.ValidFrom;
        }

        if (f.ValidUntil is not null)
        {
            o["validUntil"] = f.ValidUntil;
        }

        if (f.Audience is not null)
        {
            o["audience"] = f.Audience;
        }

        if (f.AudienceInvalid == true)
        {
            o["audienceInvalid"] = true;
        }

        if (f.Path is not null)
        {
            o["path"] = f.Path;
        }

        return o.ToJsonString(KeyOptions);
    }

    /// <summary>
    /// Whether any file of a summary passes steps 5.2 and 5.3 and, when <paramref name="terms"/> is given, the terms
    /// gate (a test of the entry's path, or null for the package level). A summary that is null (a state from before
    /// 0.8.0) passes.
    /// </summary>
    internal static bool SummaryPasses(IReadOnlyList<StoredFile>? files, DateTimeOffset now, bool superseded, bool includeAll,
        IReadOnlyList<string>? audiences, bool allowUnlabelled, Func<string?, bool>? terms) =>
        files is null || files.Any(f => f is not null && f.Kept(now, superseded, includeAll, audiences, allowUnlabelled) && (terms is null || terms(f.Path)));

    /// <summary>Package spec §4.4: whether a package's own window holds now (a bound that does not parse is ignored).</summary>
    internal static bool PackageInForce(string? validFrom, string? validUntil, DateTimeOffset now)
    {
        var from = validFrom is null ? null : Content.Dates.Parse(validFrom);
        var until = validUntil is null ? null : Content.Dates.Parse(validUntil);
        if (from is not null && until is not null && until <= from)
        {
            return true;
        }

        return (from is null || now >= from) && (until is null || now < until);
    }
}
