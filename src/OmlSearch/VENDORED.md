# OmlSearch, vendored

Source: the user's engine, C:\Users\user\Desktop\ForOmlCli\search at HEAD f4b369c (src\OmlSearch and src\OmlSearch.Adapters.OutSystems).
Port guide: ForOmlCli\search\PORTING.md.

Differences from the source (everything else is byte for byte the same):

- `OmlSearch.csproj` and `OmlSearch.Adapters.OutSystems.csproj`: net10.0 only (the source multi-targets net10.0 and net11.0), the shared
  properties of the source's Directory.Build.props inlined, no `InternalsVisibleTo` for the test and bench projects (not vendored).
- `Index\ParallelSegmentBuilder.cs`, the SymSpell block of `BuildBytes`: the delete hashes are made per word in parallel and grouped by
  one sort, instead of a `Dictionary<ulong, List<int>>` and LINQ per bucket. The segment bytes are identical (SHA-256 of the output
  equal on a 12,097-element module and on 3,000 of them); the build of that module went from 2.7 s (2.2 s in this block) to 0.7 s.
  Without it `oml find --text` over 15 modules was slower than the engine it replaced. To take back into the source.

Not vendored: tests, bench, the standalone CLI, Model2Vec models. Hybrid search stays off (no Embedder: no model, no network).
