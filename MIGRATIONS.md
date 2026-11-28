# Migrations

What a caller of OpenMoca.Reader changes between versions. What a Reader must do is in moca-spec's MIGRATIONS.md.

## From 0.8.0-preview.1 to 0.8.0

| Was (preview.1) | Is | What to do |
| --- | --- | --- |
| `PackageTrust.Evaluate(manifest, fileDigests, attestations, ...)` | `PackageTrust.Evaluate(digest, manifest, fileDigests, attestations, ...)` | Pass the package digest your store keeps. A digest the file digests do not reproduce throws `ArgumentException`. |
| `TrustState.TrustedUntil` | `TrustState.StateChangesAt` | Use it only for when to evaluate again: a reviewer's key ends it too. Name no column after the old name. |
| — | `TrustState.SignedUntil` | Filter on `Signed` and `SignedUntil`: how long the package is signed, empty when unsigned. |
| `TrustState.Holds(time)` true for an unsigned package, and for times before `At` | `Holds(time)` false when unsigned or indeterminate; true only in `[At, StateChangesAt)` | Do not read an unsigned state's dates as trust. |
| An indeterminate verifier gave an ordinary unsigned state | `TrustState.Indeterminate`; `PackageState.WithTrust` throws for it | Keep the state you had, and evaluate again later. |
| `PackageState.WithTrust` kept the stored `id`, `version` and `relations` | It takes them from the signed manifest (`TrustState.Relations`) | Update your `StoreIndex` with the new state (`index.With(state)`), or build it again. |
| A store search returned a record whose composer's state was not given, unlimited | It withholds the record and reports `S011_STATE_MISSING` | Treat `S011` as a short result and a fault in your state source; watch `moca.reader.search.records_withheld`. |
| A cached `StoreIndex` was used as it was | A search corrects it from any loaded state that disagrees, and counts it (`moca.reader.search.index_stale`) | Keep the index in line with `StoreIndex.With` and `Without` when you add, replace or remove a state. |
