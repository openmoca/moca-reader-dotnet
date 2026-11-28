using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OpenMoca.Reader;

/// <summary>
/// The Reader's OpenTelemetry spans and metrics, through <see cref="ActivitySource"/> and <see cref="Meter"/> (part of
/// .NET, so no package). A host that traces adds this source by name (with OpenTelemetry's <c>AddSource</c>), and one
/// that collects metrics adds the meter by the same name (<c>AddMeter</c>). Spans and metrics carry counts, outcomes and
/// durations, and never package content: no text, no manifest fields beyond the package id and version, no keys.
/// </summary>
public static class ReaderTelemetry
{
    /// <summary>The name of the Reader's activity source.</summary>
    public const string SourceName = "OpenMoca.Reader";

    /// <summary>The span for <see cref="PackageTrust.Evaluate(string, ReadOnlyMemory{byte}, IReadOnlyDictionary{string, string}, IReadOnlyDictionary{string, byte[]}, ReadOptions?)"/>.</summary>
    public const string PackageTrustSpan = "moca.reader.package_trust";

    /// <summary>The span for one load of package states from a host's <see cref="Search.IPackageStateSource"/>.</summary>
    public const string StateLoadSpan = "moca.reader.package_states.load";

    /// <summary>
    /// The counter of records a store search did not return because a package state it depends on was asked for and not
    /// given (<c>S011_STATE_MISSING</c>): its own package's, a composer's, or a package whose relations act on it. Tagged
    /// with <c>moca.state.role</c> (<c>own</c>, <c>composer</c> or <c>relation</c>). Its target is 0.
    /// </summary>
    public const string RecordsWithheldMetric = "moca.reader.search.records_withheld";

    /// <summary>
    /// The counter of package states a store search loaded that disagreed with the host's cached index
    /// (<see cref="Search.StoreIndex"/>), so the search corrected the index for itself. Each one means the host should
    /// update its index (<see cref="Search.StoreIndex.With"/>). Its target is 0.
    /// </summary>
    public const string IndexStaleMetric = "moca.reader.search.index_stale";

    internal static Meter Meter { get; } = new(SourceName, typeof(ReaderTelemetry).Assembly.GetName().Version?.ToString());

    internal static Counter<long> RecordsWithheld { get; } = Meter.CreateCounter<long>(RecordsWithheldMetric, "{record}",
        "Records a store search did not return because a package state they depend on was missing");

    internal static Counter<long> IndexStale { get; } = Meter.CreateCounter<long>(IndexStaleMetric, "{state}",
        "Package states that disagreed with the cached store index and were corrected for the search");

    internal static ActivitySource Source { get; } = new(SourceName, typeof(ReaderTelemetry).Assembly.GetName().Version?.ToString());
}
