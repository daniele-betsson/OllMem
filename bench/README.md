# OllMem bench

A benchmark harness that drives the real `ollmem-mcp` server over stdio
(newline-delimited JSON-RPC, one call at a time) against a fresh SQLite store,
the way an agent does, and runs its Claude Code hooks as separate processes.

```bash
dotnet build src/OllMem.Mcp -c Release
dotnet run --project bench/OllMem.Bench -c Release -- --ollama off
dotnet run --project bench/OllMem.Bench -c Release -- --ollama on    # needs a local Ollama with nomic-embed-text
dotnet run --project bench/OllMem.Bench -c Release -- --onnx ~/.ollmem/models/nomic-embed-text-v1.5   # in-process
```

Options: `--filler N` (unrelated memories written first, default 300),
`--label NAME`, `--out DIR` (default `bench/results`, git-ignored),
`--env K=V` (an extra server variable, repeatable — e.g.
`OLLMEM_RECALL_WEAK_SIMILARITY=0.6` to try a threshold),
`--mcp PATH` (an `OllMem.Mcp.dll` other than the repository build).

## What it measures

| Suite | Data | Reports |
|---|---|---|
| Recall | `data/recall.json`: 36 facts of a developer's memory (4 of them superseded by a later value) and 41 queries | hit@1, hit@5 and MRR per query kind (paraphrase, exact token, current value, cross-scope), stale answers, confident answers to unanswerable questions, latency, response size in tokens |
| Dead ends | `data/deadends.json`: 6 dead ends and 14 probes | `ollmem_check_abandoned` precision and recall, both for every match and for strong matches only; what the pre-tool-use hook blocks and wrongly blocks |
| Session | the same dead ends | how many tokens the session-start hook injects, and how many of the logged dead ends it names |

Tokens are characters divided by four. Latency includes the JSON-RPC round
trip; hook latency includes starting a .NET process, as Claude Code pays it.

## Reading the results

The offline run uses the deterministic hashing embedding, which matches words,
not meaning, so its paraphrase scores are a floor, not OllMem's real recall
quality: compare runs with `--ollama on` before drawing conclusions about
recall. What the offline run does measure fairly is exact-token recall, the
current-value guarantee, dead-end matching and the hooks, none of which need a
model.

What it can't measure is whether an agent behaves better with the hooks
installed: that needs an agent in the loop. The session suite only shows what
the hooks put in front of one, and at what cost.

Baseline (2026-12-10, offline, 336 memories): exact-token hit@1 10/11, current
value hit@5 4/4 with no stale answers, paraphrase hit@5 12/19; strong dead-end
matches precision 1 and recall 1; hook blocked 3 of 3 repeats with no false
blocks; briefing 672 tokens naming all 6 dead ends. All 4 unanswerable queries
got a top answer not flagged weak, because `weakMatch` is judged relative to the
top result unless `OLLMEM_RECALL_WEAK_SIMILARITY` sets an absolute floor.

In-process ONNX (2026-12-11, nomic-embed-text v1.5 int8, 336 memories):
paraphrase hit@5 18/19 (offline 12/19), all answerable hit@1 31/37, MRR 0.894;
exact and current-value 15/15 at rank 1, no stale answers. Before calibration
all 4 unanswerable queries still got a confident answer: this model scores
unrelated text around 0.6, so its unanswerable queries topped out at
0.589-0.640 while correct answers started at 0.684. With the model's
calibrated weak floor of 0.66 (`EmbeddingCalibration`), 0 of 4 are confident
and no correct answer is flagged weak; the same holds with 1000 filler
memories. Four negative queries is a small sample: rerun when adding queries.
Per-query similarities are in the JSON (`topSimilarity`, `expectedSimilarity`).
