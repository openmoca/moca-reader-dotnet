using OpenMoca.Reader.Search;

namespace OpenMoca.Reader.ConformanceAdapter;

/// <summary>
/// A host's state source that cannot give some states when asked (the corpus's <c>withhold</c>, Reader contract §9.4):
/// they stay on the allowlist and in the index, and are left out of every load, as a timeout or a filter would.
/// </summary>
public sealed class WithholdingStates(IPackageStateSource inner, IReadOnlySet<string> withheld) : IPackageStateSource
{
    /// <inheritdoc/>
    public IReadOnlyList<string> Digests => inner.Digests;

    /// <inheritdoc/>
    public StoreIndex Index => inner.Index;

    /// <inheritdoc/>
    public bool Contains(string digest) => inner.Contains(digest);

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<PackageState>> LoadAsync(IReadOnlyCollection<string> digests, CancellationToken cancellationToken)
    {
        var asked = digests.Where(d => !withheld.Contains(d)).ToList();
        return asked.Count == 0 ? [] : [.. (await inner.LoadAsync(asked, cancellationToken).ConfigureAwait(false)).Where(s => !withheld.Contains(s.Digest))];
    }
}
