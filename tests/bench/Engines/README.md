# Local engine benchmarks

These tests use temporary files and synthetic data. They make no model API calls and require no server login.

From the repository root, run the following commands in Release mode.

```sh
dotnet run -c Release --project tests/bench/Engines
python3 tests/bench/document-reads.py /path/to/old/oml /path/to/new/oml
```

The second command needs two Developer builds with their matching Code Mode folders and a working Python sandbox. It checks the last row of a DOCX after replacing it with a file of the same size and timestamp.

To compare revisions, use the same benchmark sources in each checkout. Finish both builds before measuring, alternate the executables, and compare the output hashes. The search hash covers ordered IDs and scores. Memory hashes cover the first result in each scope. Parser hashes cover the entire output. A different hash calls for an investigation before comparing speeds.

## macOS arm64 sample

The baseline was the Release build at `35ecae62`. Each engine value is the median of three process medians with 31 timed iterations per process after a warm-up. All corresponding hashes matched. Times are milliseconds. The last column shows the reduction in elapsed time.

| Workload | Before | After | Reduction |
|---|---:|---:|---:|
| Filtered search after an edit | 34.424 | 4.365 | 87% |
| Same search with reusable ID filter | 8.338 | 3.840 | 54% |
| Twelve module recalls with OutSystems terminology | 17.404 | 4.739 | 73% |
| Twelve module recalls with fixture vectors | 5.310 | 4.017 | 24% |
| Normalized Markdown, 16,000 lines | 0.737 | 0.154 | 79% |
| CSV, 16,000 rows | 6.886 | 5.435 | 21% |
| Eight DOCX reads through one running MCP process | 10.989 | 3.913 | 64% |
| One full Code Mode invocation with eight DOCX reads | 341.889 | 321.351 | 6% |

Search uses 50,000 indexed documents, one pending edit, a long query with common terms and a filter accepting 10% of IDs. The edit exercises the merge of indexed and pending documents. A separate single-index control without the pending edit showed no reliable gain. The filtered median went from 22.58 to 24.39 ms with wide variation, and the reusable filter went from 17.87 to 18.05 ms.

The memory workload rotates through 12 scopes of 30 notes each with graph expansion disabled. It measures reuse in a running process. It does not measure disk cache performance. The vectors are deterministic fixtures, so the timings exclude model inference.

The parser workloads use the same repeated six-field line. The Markdown input already has normalized line endings. The CSV results varied between runs. Neither measures PDF extraction speed.

The MCP timings use 21 batches per build after warm-up. Code Mode uses ten invocations per build in alternating order after warm-up, including startup, sandbox setup and transport. The test verifies eight tool calls per invocation. These figures do not predict Service Studio download or publish times.
