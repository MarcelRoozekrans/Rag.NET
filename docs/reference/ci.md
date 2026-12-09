---
id: ci
title: CI and Test Tiers
sidebar_position: 3
---

# CI and Test Tiers

Rag.NET has 79 test projects and they do not all want the same thing. Some need nothing but a
runtime; some start Docker containers; one downloads two gigabytes of language model; five need
credentials or large local assets that a plain checkout does not have. Running them all on every
push would be slow and flaky. Running only the easy ones would be a lie.

So each test project **declares what it needs**, and the workflows select on those declarations.
Nothing in a workflow file names a project.

## The three tiers

A test project is in exactly **one** tier, determined by what its `.csproj` declares.

| Tier | Declares | Where it runs | Gates a merge? |
|---|---|---|---|
| **Fast** | nothing | `ci.yml`, every push and pull request | **Yes** |
| **Docker** | `<RequiresDocker>true</RequiresDocker>` | `ci.yml`, every push and pull request | **Yes** |
| **LLM** | `RequiresDocker` **and** `<RequiresLlm>true</RequiresLlm>` | `nightly.yml`, plus opt-in | **No — never** |

The fast tier is the large majority. The Docker tier is the Testcontainers suites — the vector
stores, the Service Bus ingestion tests, and the integration suites that use `PgVectorFixture` or
`QdrantFixture`. Both gate, because both are deterministic and `ubuntu-latest` has a Docker daemon.

Docker suites are **Linux-only**. The Windows runners have no Linux Docker daemon, so Testcontainers
cannot work there; `ci.yml`'s `build-test` job is an OS matrix (`ubuntu-latest` and
`windows-latest`) since Phase 4.0, and the Docker tier runs only on the Linux leg.

**"Gates" in that table means the failure is real and fails the run** — no `continue-on-error`
anywhere in `ci.yml` — **and, for both tiers, that a merge is mechanically blocked** (measured
2026-08-03, correcting this page, which said no branch protection existed): the repository's
**`Main` ruleset** requires both matrix legs, `build-test (ubuntu-latest)` and
`build-test (windows-latest)`, as status checks on the default branch, and the Docker tier runs
inside the Ubuntu leg, so both tiers block. Since 2026-08-11 it also requires **`pack-validate`**
and **`commitlint`** — Phase 6.3's first checklist item, done before either release dispatch,
because until then the only guard on the whole packaging surface could go red without blocking
anything. One honest limit remains: repository admins can always bypass the ruleset.

The LLM tier is one project, `Rag.NET.E2ETests`. It pulls `nomic-embed-text` and `llama3.2:1b`, and
its assertions are text a model wrote — Phase 2.1 measured one such assertion failing roughly **1 run
in 11**. That is not a defect, it is a model choosing different words, and a required check that
fails on it teaches people to press re-run instead of read. So it reports and never blocks, even when
you asked for it.

## Opting a pull request into a nightly job

Two labels, one per job, because the jobs cost very different amounts and are wanted for different
reasons:

| Label | Runs | Blocks the merge? |
|---|---|---|
| **`run-llm`** | the Ollama end-to-end suite — pulls ~2 GB of models | **No**, never, by design |
| **`run-secrets`** | the env-gated suites — Document Intelligence, ONNX embedding and late chunking, and the SciFact and ArguAna retrieval-quality parity runs | **Not yet** — it fails loudly, but it is not in the `Main` ruleset's required checks |

On `run-secrets`: the job *gates* in the sense that a failure is a real failure and is reported as
one — no `continue-on-error` anywhere in it. It does not *block* anything today: the `Main`
ruleset requires the two `build-test` legs, `pack-validate` and `commitlint`, and this job is not
among them. If a fifth is ever added, this is the nightly job to require; the `llm` one never is.

Use `run-llm` when you have changed the answer engine or a retrieval path and want to see the
end-to-end result before merging. Use `run-secrets` when you have touched PDF OCR, Document
Intelligence, ONNX embedding, or anything on the retrieval path that could move the
[retrieval-quality parity number](./retrieval-quality.md) — those suites are deterministic, so a
failure is a real regression rather than a model choosing different words.

They are separate labels on purpose: a PR touching the PDF parser has no use for a two-gigabyte
model download, and a single shared label would have made the cheap job unreachable without paying
for the expensive one.

`workflow_dispatch` runs both, off any branch, ad hoc.

**The label triggers on `labeled`, not on `synchronize`.** Pushing new commits to a pull request
that already carries `run-llm` or `run-secrets` does **not** re-run the job: no `labeled` event
fires, so nothing starts, and the newest result on the PR is from the commit that was current when
the label went on. To re-run against new commits, remove the label and add it again. That is
deliberate — a nightly job that re-ran on every push would be neither nightly nor opt-in — but it is
easy to misread a stale green tick as covering the latest commit.

## The secrets overlay

Nine projects contain tests that need credentials or large local assets:

| Project | Reads | Where the value comes from |
|---|---|---|
| `Rag.NET.Parsers.Pdf.AzureDocumentIntelligence.Tests` | `RAGNET_DOCINTEL_ENDPOINT`, `RAGNET_DOCINTEL_KEY` | repository secrets, never yet configured; provisionable by the fenced procedure below |
| `Rag.NET.Parsers.AzureDocumentIntelligence.Tests` | `RAGNET_DOCINTEL_ENDPOINT`, `RAGNET_DOCINTEL_KEY` | the same two repository secrets, never yet configured; provisionable by the fenced procedure below |
| `Rag.NET.Embeddings.Onnx.Tests` | `RAGNET_ONNX_EMBED_MODEL`, `RAGNET_ONNX_EMBED_VOCAB` | **downloaded by the job** |
| `Rag.NET.Chunking.IntegrationTests` | `RAGNET_ONNX_EMBED_MODEL`, `RAGNET_ONNX_EMBED_VOCAB` | **downloaded by the job** |
| `Rag.NET.Benchmarks.Quality.IntegrationTests` | those two, plus `RAGNET_BEIR_CACHE`, `RAGNET_BEIR_LONG_RUNS` and `RAGNET_ONNX_RERANK_MODEL`/`_VOCAB` | downloaded, plus a runner temp path; the last three are deliberately **never supplied by the job** — see below |
| `Rag.NET.Parsers.Audio.Tests` | `RAGNET_WHISPER_MODEL_DIR` | a local cache directory, **not a secret**; supplied by the fenced Whisper procedure below |
| `Rag.NET.Parsers.Vision.IntegrationTests` | `OPENROUTER_API_KEY` | repository secret, already configured for the LLM tier and now supplied here too — see below |
| `Rag.NET.Parsers.Pdf.Tests` | `RAGNET_TESSDATA` | repository secret in the nightly (where it reaches nothing — see below); supplied locally by the fenced OCR procedure below |
| `Rag.NET.Reranking.Onnx.Tests` | `RAGNET_ONNX_RERANK_MODEL`/`_VOCAB` for the English telemetry test, plus `RAGNET_ONNX_RERANK_TOKENIZER` and `RAGNET_ONNX_RERANK_XLMR_MODEL` | never supplied by any job; the first two by the fenced cross-encoder procedure below, the last two by the fenced XLM-RoBERTa procedure |

Each of those tests calls `Assert.Skip` when its variable is absent, so the projects are safe
anywhere and skip on a normal developer machine. They declare
`<RequiresSecrets>true</RequiresSecrets>`, and the `env-gated` job in `nightly.yml` selects on that
property and supplies the values.

**Only two of these are actually secret.** That distinction was missing for two phases and it cost
the whole point of the job. `RAGNET_ONNX_EMBED_MODEL` and `RAGNET_ONNX_EMBED_VOCAB` are *paths to
files*; every reader calls `File.Exists` on them. Held as repository secrets they named a path that
no step ever created on a fresh runner, so the ONNX suites skipped every night and the job went
green. `RAGNET_BEIR_CACHE` is a scratch directory, and it was not supplied at all. The job now
downloads `all-MiniLM-L6-v2` from Hugging Face at a pinned revision, checks it against a SHA-256,
caches it between runs, and points all three variables at runner paths — and **fails** if the files
are not there afterwards, because there is no fork-safety argument for skipping a test whose input
the job could have fetched.

**The corpora are cached too, and were not until #175.** Every nightly run re-downloaded all five —
four BEIR archives from TU Darmstadt and MultiHop-RAG's two Hugging Face files — because
`$RUNNER_TEMP` is fresh per job and nothing kept them. The models above are pinned behind caches and
so touch Hugging Face only on a miss; MultiHop-RAG touched it nightly, which is the part #175
raised. The job now caches `$RUNNER_TEMP/beir` on a key hashing `BeirDatasetDescriptor.cs` and
`MultiHopRagSource.cs`, the two files holding every pin.

Two properties of that step are load-bearing and are pinned by `BeirCorpusCacheTests`. The
`embeddings` subdirectory is **excluded** — `EmbeddingCache` writes vectors under the same root, they
grow with the ablation list rather than the corpus list, and caching them is a separate decision with
its own argument about size. And the step has **no `restore-keys`**, unlike the NuGet cache above it:
`BeirDatasetCache` treats a directory holding `corpus.jsonl` and `queries.jsonl` as present and never
re-verifies it, because the published MD5 is checked during download and a cache hit skips the
download. A prefix-matched restore would serve a corpus pinned to a digest the descriptors no longer
name, and every measurement taken over it would be filed under the new pin.

**The vectors are cached separately, and that step requires what the corpus step forbids.** The
corpus cache removed the download; the embedding cache removes the recomputation, which is the
larger cost — the two cells `BeirRunBudget` marks `FitsTheNightly`, SciFact and ArguAna under
Parity, embed roughly 29,000 texts on a CPU runner and account for most of the job's measurement
time. This step **does** carry `restore-keys`, and the reason is a property rather than a
preference: `EmbeddingCache` addresses entries by SHA-256 over the model identity and the text, so a
restored entry is either keyed by the exact text being embedded — in which case it is that text's
vector — or is never looked up. **A stale corpus measures; a stale vector cannot be read by
mistake.** The key also rotates on `run_id`, because a cache entry is immutable once written and a
fixed key would freeze whatever the first night embedded.

`MINILM_REVISION` appears on both the key and the fallback prefix, and it is load-bearing.
`BeirEmbeddingCacheTests` asserts it on each line separately, after a whole-step search passed a
mutation that removed it from the key while the prefix line still mentioned it.

**`BeirHarness.ModelIdentity` now carries the revision too, and until
[#607](https://github.com/MarcelRoozekrans/Rag.NET/issues/607) it did not.** It named
`all-MiniLM-L6-v2/onnx` — a repository, not an export — so bumping the pin changed no cache key at
all, and every vector the previous export produced read as a hit. That made CI's protection the only
protection: a developer machine had nothing between a bumped model and the old export's vectors.
Both halves are now keyed on the revision, and `ModelRevisionAgreementTests` asserts that the
workflow's pin and the harness constant are the same string **and** that the identity is actually
built from it — because two constants that agree while nothing consumes them is not the property
worth having.

**Bumping the model now goes cold on purpose, everywhere.** An entry stores `RAGNETE1`, the 32-byte
key digest, the dimension and the floats — **never the text** — so no entry can be re-keyed in
place: computing the new digest needs the input, which was never kept. The old entries become
unreachable rather than wrong. Nothing is re-embedded until something asks for it, so the bill is
whatever cells are actually run: the nightly's two cost minutes, a full ablation sweep costs hours,
and it costs those hours only if somebody sweeps.

**`RAGNET_TESSDATA` reaches nothing in CI, and that is now a decision with a runnable procedure
rather than an open defect.** Its only reader, the real-Tesseract OCR test, is inside
`#if ENABLE_OCR`, which no workflow build defines — deliberately: the published
`Rag.NET.Parsers.Pdf` package compiles the Tesseract engine out so consumers do not carry its
native payload (Azure Document Intelligence is the packaged OCR engine), and CI builds what it
ships. The gated test is compiled and run **locally** by the procedure below, which was executed
green on 2026-08-03 — the test's first run anywhere:

```bash
# Compile the OCR flavour (every default build compiles Tesseract out) and run the gated test.
dotnet build tests/Rag.NET.Parsers.Pdf.Tests -c Release -p:EnableOcr=true
mkdir -p tessdata && curl -fsSL -o tessdata/eng.traineddata \
  https://github.com/tesseract-ocr/tessdata_fast/raw/main/eng.traineddata
RAGNET_TESSDATA="$PWD/tessdata" tests/Rag.NET.Parsers.Pdf.Tests/bin/Release/net10.0/Rag.NET.Parsers.Pdf.Tests.exe -c Release \
  -method "*OcrFallback_RealTesseract*"
```

The nightly still supplies the secret; it is harmless there and starts mattering only if someone
adds the OCR build flag and Tesseract's native binaries to that job — which the packaging
decision above argues against rather than toward.

**The Document Intelligence live suite is satisfiable by the procedure below — and has still
never run.** Both facts matter, so both are stated. `RAGNET_DOCINTEL_ENDPOINT` and
`RAGNET_DOCINTEL_KEY` are mapped from repository secrets that have never been configured, so
`AzureDocumentIntelligenceLiveTests`, and the parser package's
`AzureDocumentIntelligenceParserLiveTests` alongside it, have skipped on every run to date; their
offline coverage is hand-written WireMock cassettes that nothing has confirmed against the real
service, and the recorded-responses work that fixes *that* is Phase 6.1. What is no longer true is
that the gate is satisfiable nowhere: any maintainer with an Azure subscription can run the suite —
the **F0 free tier (500 pages/month) exists**, so satisfying the gate does not even require spend,
though a paid tier bills per page and the suite submits real documents. The procedure, not yet
executed by anyone:

```bash
# Once: an Azure Document Intelligence resource (the resource kind is still FormRecognizer).
az cognitiveservices account create --name <name> --resource-group <rg> \
  --kind FormRecognizer --sku F0 --location westeurope --yes
endpoint=$(az cognitiveservices account show --name <name> --resource-group <rg> \
  --query properties.endpoint -o tsv)
key=$(az cognitiveservices account keys list --name <name> --resource-group <rg> \
  --query key1 -o tsv)

# The live suites: skip without the variables, run and submit real pages with them. The
# parser's suite submits one single-frame TIFF, so it bills one page.
RAGNET_DOCINTEL_ENDPOINT="$endpoint" RAGNET_DOCINTEL_KEY="$key" \
  dotnet test tests/Rag.NET.Parsers.Pdf.AzureDocumentIntelligence.Tests --no-build -c Release
RAGNET_DOCINTEL_ENDPOINT="$endpoint" RAGNET_DOCINTEL_KEY="$key" \
  dotnet test tests/Rag.NET.Parsers.AzureDocumentIntelligence.Tests --no-build -c Release

# The same run, keeping what the service actually sent: one numbered file per HTTP call in
# $PWD/captured — 01-202.json for the analyze answer, then one per poll, the last of which
# carries the whole analyzeResult.
RAGNET_DOCINTEL_ENDPOINT="$endpoint" RAGNET_DOCINTEL_KEY="$key"   RAGNET_DOCINTEL_CAPTURE="$PWD/captured"   dotnet test tests/Rag.NET.Parsers.Pdf.AzureDocumentIntelligence.Tests --no-build -c Release
# The parser's suite captures the same way; give it its own directory, since both number from 01.
RAGNET_DOCINTEL_ENDPOINT="$endpoint" RAGNET_DOCINTEL_KEY="$key"   RAGNET_DOCINTEL_CAPTURE="$PWD/captured-parser"   dotnet test tests/Rag.NET.Parsers.AzureDocumentIntelligence.Tests --no-build -c Release

# Nightly coverage rides on the same two values as repository secrets:
gh secret set RAGNET_DOCINTEL_ENDPOINT --body "$endpoint"
gh secret set RAGNET_DOCINTEL_KEY --body "$key"
```

**Why this connector captures instead of recording.** Every other cassette in the repository is
re-recorded by pointing the WireMock proxy at the real service (`WIREMOCK_RECORD=true`). That
cannot work here, and would fail in the way that looks like success. Analysis is a long-running
operation: the real service answers the POST with an absolute `Operation-Location` on its own
host, so the SDK polls Azure **directly** and the poll — which carries the entire `analyzeResult`
— never crosses the proxy. A recording would capture the one response containing nothing and miss
the one containing everything, and on replay would send the SDK to the live host.

So the two halves come from different places on purpose. The mapping envelope stays hand-written,
because the parts a recording supplies here (path, status, and an `Operation-Location` rewritten
to `{{request.headers.Host}}` so the SDK polls back into the mock) are exactly the parts a
recording gets wrong. The response **body** — the part that encodes what the service really
returns, and the part a hand-written cassette can be wrong about — is pasted from `captured/`.

Two limits worth knowing before spending the call. Only `prebuilt-read` is capturable: the other
five cassettes are selected by synthetic model ids (`sparse-pages`, `words-only`, `no-pages`,
`failing`, `running`) for edge cases the service will not produce on request, and they stay
hand-written. And nothing of the caller's is in the capture — the document analysed is this
repository's own `sample-scanned.pdf`, embedded in the test assembly.

**`RAGNET_WHISPER_MODEL_DIR` is a cache directory, and the transcription it gates needs no
credential at all.** This is worth stating plainly because the Milestone 6 ledger had the package
filed under Phase 6.1 as owing "a hosted transcription model", which parked it behind an account
nobody has. `Whisper.net` runs **locally**: `AudioDocumentParser` calls `WhisperGgmlDownloader` to
fetch a GGML model and loads it in-process. There is no service and no key. What the gate actually
protects is bandwidth — the model is 141 MiB, and letting the parser fetch it on demand would cost
that on every cold runner for one test.

Before this, nothing in the repository had ever run Whisper. Every test in
`Rag.NET.Parsers.Audio.Tests` subclassed the parser and overrode `TranscribeAsync`, so the model was
never loaded and no audio was ever decoded. `RealTranscriptionTests` transcribes a real 16 kHz WAV —
synthesised by Windows' own speech engine, deliberately an unrelated producer, so a pass means two
implementations agree on the content rather than that the library round-trips itself. Executed green
2026-08-17:

```bash
# The model is public and unauthenticated. Revision and SHA-256 are the upstream LFS values from
# https://huggingface.co/api/models/ggerganov/whisper.cpp (repo revision 5359861c739e...), checked
# against the file this procedure was verified with rather than copied from a mirror.
(
set -euo pipefail
export RAGNET_WHISPER_MODEL_DIR="$PWD/.whisper-models"
mkdir -p "$RAGNET_WHISPER_MODEL_DIR"
curl -fsSL -o "$RAGNET_WHISPER_MODEL_DIR/ggml-base.bin"   https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin
echo "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe  $RAGNET_WHISPER_MODEL_DIR/ggml-base.bin"   | sha256sum -c -

tests/Rag.NET.Parsers.Audio.Tests/bin/Release/net10.0/Rag.NET.Parsers.Audio.Tests.exe \
  -class "*RealTranscriptionTests"
)
```

The download is optional: with the directory set but empty, the parser fetches the model itself on
first use and the fenced `curl` only buys the SHA-256 check and a warm cache.

**The nightly provisions it, on the same terms as MiniLM.** This document argues elsewhere that
"there is no fork-safety argument for skipping a test whose input the job could have fetched", and
that reasoning applies here exactly: the asset is a free, unauthenticated, pinned download. The
`env-gated` job caches it on the pinned revision, verifies the SHA-256, and exports
`RAGNET_WHISPER_MODEL_DIR` — failing rather than exporting an empty directory, because the parser
would otherwise fetch the model itself and the job would pass having quietly paid for the download
the cache exists to avoid.

**Linux needs `libgomp1`, and that was measured rather than assumed.** `Whisper.net.Runtime` ships
native binaries per platform and the verification above is Windows, so the Linux leg was checked
before the CI step was written — in a `mcr.microsoft.com/dotnet/sdk:10.0` container, the image the
job actually uses. It **failed**: `Failed to load native whisper library. Error: Cannot load the
library on this platform using NativeLibrary. PInvokeError: No such file or directory`. The
linux-x64 natives do ship in the package; `ldd` showed `libggml-base-whisper.so` needing
`libgomp.so.1`, the OpenMP runtime, which Debian-slim .NET images do not carry. Installing
`libgomp1` turned 2 failures into 3 passes with no other change, so the job installs it and
[the package README](https://github.com/MarcelRoozekrans/Rag.NET/blob/main/src/Rag.NET.Parsers.Audio/README.md) tells consumers to as well — the
error names neither OpenMP nor the missing file, so it reads as a broken library rather than a
missing apt package.

**A credential-needing, container-free suite had no tier, and that is why `OPENROUTER_API_KEY` is
now on this job as well as the LLM one.** The duplication is deliberate and should not be tidied
away. The LLM job selects on `RequiresLlm`, which `Rag.NET.RepoConventions.Tests` ties
**bidirectionally** to `OllamaFixture` — correctly, because that tier's fixtures are containers and
an LLM project that does not need Docker is a contradiction. `Rag.NET.Parsers.Vision.IntegrationTests`
needs a hosted vision model and starts no container, so it fitted neither the LLM tier nor, until
now, anything else: it would have skipped on every automated run while passing locally for whoever
wrote it. That is the same shape as the `RAGNET_*`-secrets-on-the-LLM-job gap this overlay was
created to fix, arriving from the opposite direction, so it is fixed the same way — the secrets
overlay is where a suite goes when it needs a credential and not a container.

The tier guard was extended to catch it rather than left to a reviewer: a project calling
`TestChatClientFactory.CreateVisionClient` — the factory method with **no local fallback** — must
declare `RequiresSecrets`. Matching on the method name rather than on `OPENROUTER_API_KEY` is
deliberate: two suites read that variable and fall back to Ollama, and they belong in the LLM tier.
The distinguishing fact is the absence of a fallback.

There is no fallback for vision on purpose. `TestChatClientFactory.Create` falls back to a 1B Ollama
text model, which cannot see; the smallest usable local vision model is a multi-gigabyte pull, which
the banner at the top of `nightly.yml` forbids on a gating path. Unset — in a fork, or before the
secret is configured — the suite skips and the presence report says so.

**This is an overlay, not a fourth tier.** All seven are fast-tier projects: they run in `ci.yml` on
every push (skipping the gated tests) *and* in `nightly.yml` with the values supplied. A project is
in one tier and may appear in more than one workflow.

## What the nightly actually measures, and what it does not

`Rag.NET.Benchmarks.Quality.IntegrationTests` describes **three** BEIR datasets — SciFact, FiQA
and ArguAna — under **ten** protocols. Two are measurements of Rag.NET against a published
figure or against itself: *parity* (one chunk per document, truncated at 256 tokens, the only
protocol comparable to a published figure) and *real* (Rag.NET's own chunking, max-pooled back
to documents, compared only to our own parity run). Three are the **ablation cells** Phase 3.14
added and Phase 3.15 measured — *+BM25 hybrid*, *+HyDE* and *+reranker*, each a variation on the
parity corpus. Five belong to the [library comparison](./library-comparison.md): the
run-file *comparison control* and the *Semantic Kernel*, *LangChain*, *LlamaIndex* and
*Haystack* entrant rows. Counting parity per separator leg the way this table always has, that
is **35 cases** — this page said "eleven" until 2026-08-03, a count from before the ablation
and comparison rows existed — and the nightly still runs **seven** of them.

| Case | Cost when last timed | In the nightly? |
|---|---|---|
| SciFact parity, both separators | ~5 min each, cold | **Yes** |
| ArguAna parity, both separators | ~4 min each cold, 50 s warm | **Yes** |
| Chunk-shape checks, all three datasets | ~1.5 s for all three | **Yes** — no model needed |
| FiQA parity | 1 h 11 m, one separator (FiQA has no titles) | No — opt-in |
| SciFact real | 10 m 43 s measured 2026-07-31, parity vectors warm; fully cold is derived, untimed | No — opt-in |
| ArguAna real | 11 m 7 s measured 2026-07-31, parity vectors warm (28 min cold pre-3.16) | No — opt-in |
| FiQA real | 1 h 4 m measured (59.8 min real leg, parity vectors warm) | No — opt-in |
| +BM25 hybrid cells (×3) | SciFact ~1 m 50 s, ArguAna ~2 m, FiQA ~58 m — warm; cold adds the parity embedding price | No — opt-in |
| +HyDE cells (×3) | ~1 m 30 s – ~3 m 49 s warm; needs the generated hypothetical cache, which no fresh runner can have | No — opt-in |
| +reranker cells (×3) | SciFact ~4 m, FiQA ~4 m warm, ArguAna ~28 m; needs the locally provisioned cross-encoder (below) | No — opt-in |
| Comparison controls (×3) | seconds-to-minutes warm; FiQA's never run | No — opt-in |
| Semantic Kernel entrants (×3) | seconds warm; FiQA's never run | No — opt-in |
| LangChain / LlamaIndex / Haystack entrants (×9) | minutes each producing the Python run file; FiQA's never run | No — opt-in, and they need the pinned Python harness's run files |

`BeirRunBudget` is the authority on every figure — it records each dataset × protocol pair's
measured (or honestly derived) cost and **throws on a pair nobody has timed**, so the code's own
inventory cannot drift the way this page's did.

The `env-gated` job has `timeout-minutes: 120` and spends part of that restoring, building the whole
solution and running the four other `RequiresSecrets` projects. FiQA's real leg alone is longer than
the job's entire budget, and its parity leg would consume most of what is left, so a job that ran
everything would not report a slow parity number — it would **time out and report nothing**, which
is the same silence supplying `RAGNET_BEIR_CACHE` was meant to end.

So the expensive cases are gated behind `RAGNET_BEIR_LONG_RUNS`, which `nightly.yml` never sets.
Each one skips with a message naming itself, its measured cost and the exact command that runs it —
the job's presence report also prints the variable as unset, so a log reader is told the long runs
were off rather than left to infer it from a test count. To run one:

```bash
RAGNET_BEIR_LONG_RUNS=1 tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -class "*BeirRealChunkingTests"   # every dataset; see "Selecting one dataset"
```

**`RAGNET_BEIR_RUN_INDEX` — repeat runs, for the cost measurement only.** Phase 5.1 publishes no
cost figure from a single run: `CostReproducibility` compares repeats and refuses a figure whose
runs disagree beyond its bar. Each entrant therefore has to be measured more than once, and the
variable says which repeat this invocation is writing, so run 2's timings sidecar lands beside
run 1's instead of overwriting it. It defaults to `1`, and **throws** on anything that is not a
positive integer rather than falling back — a silent fallback would overwrite run 1 with what the
operator meant to be run 2, and the gate would then compare a run against itself and report
perfect agreement.

`nightly.yml` does not set it, deliberately: one run per night is a run the gate cannot judge, and
a nightly that produced ungated figures would be worse than one that produces none. This is a
developer procedure, run twice by hand on one machine in one session, which is what the design's
comparability rule requires anyway. To measure both .NET entrants twice:

```bash
for i in 1 2; do
  RAGNET_BEIR_LONG_RUNS=1 RAGNET_BEIR_RUN_INDEX=$i \
    tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
    -class "*BeirComparisonControlTests"
done
```

The Python entrants take the same index as `--run-index`:

```bash
for i in 1 2; do
  uv run python run_entrant.py scifact langchain --run-index $i
done
```

**`RAGNET_COST_MATRIX_RUNS` — gating a finished sweep and dumping the publishable tables.** Once
every cell has been measured `N` times, `CostMatrixDumpTests` runs `CostReproducibility` over all
of them and prints the two tables the roadmap's §6 authorised: latency cross-ecosystem, index
construction per ecosystem. The variable says how many repeats to read, so it is also what refuses
a dump the data cannot support — below `2` it **throws** rather than skipping, because there is no
one-run table to fall back to:

```bash
RAGNET_COST_MATRIX_RUNS=3 tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -method "*DumpsTheGatedCostMatrix*"
```

A cell whose sidecars are missing or whose spread is past the bar **fails** and is named, along
with every other failing cell, instead of dropping out of the table — a matrix that quietly prints
eleven rows where twelve were measured reads exactly like a complete one.

**Run the dump immediately after a sweep, before believing the sweep.** A sweep's exit code says
its commands ran, not that they measured the matrix, and on 2026-08-12 that distinction cost half
an hour: a sweep exited **0** having written nine of twelve cells per repeat, because the two .NET
entrants live in *two* test classes — `BeirComparisonControlTests` writes `ragnet-control` and
`BeirSemanticKernelDefaultsTests` writes `semantic-kernel` — and the filter named only the first.
The missing row was the Semantic Kernel one, which is the row that calibrates whether the machine
was quiet, so the sweep dropped its own control and reported success. The dump is what catches
this; nothing upstream of it will.

**This project runs on xUnit v3's own runner, not the VSTest adapter, and that is load-bearing
rather than a preference.** `Rag.NET.Benchmarks.Quality.IntegrationTests` sets
`<TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>`, so `dotnet test` routes
through Microsoft.Testing.Platform in-process.

The adapter **deadlocked 2 of 4 runs** of `BeirGraphRagAnswerTests` on one machine, and it did so
*before entering any test code* — so no environment variable, filter or cap could affect it. A
minidump of the stalled `testhost` showed `VsTestRunner.RunTests` blocked on `WaitHandle.WaitOne`,
the host's main thread blocked on the task representing it, and **no `Rag.NET` frame on any thread**.
The failure is silent: no output, no timeout, no error, and it looks exactly like a long measurement,
which is what the process normally is. The first instance burned 32 minutes before anyone looked at a
counter (#275).

The in-process runner ran the same workload for over an hour at ~56% CPU with RSS climbing 273 MB to
1.4 GB, where `dotnet test` never got past 68 MB and 1 s of CPU.

Two things checked before this was turned on, because a runner change that breaks reporting is worse
than the deadlock:

- **A failing test still exits non-zero.** Verified with a deliberately failing probe:
  `Failed! - Failed: 1` and exit code 1; clean run, exit 0. Both workflows depend on that
  (`dotnet test "$project" ... || failed="$failed $project"`), and a runner that reported failures as
  success would green the whole tier silently.
- **`Microsoft.NET.Test.Sdk` stays referenced.** Both workflows *select* test projects by grepping
  for it, so removing it would drop this project out of CI entirely rather than change how it runs.

Per project rather than repo-wide, deliberately: `ci.yml` invokes `dotnet test` once per project, so
this changes one project and leaves the rest on the adapter they work fine under. What is **not**
established is whether the deadlock reproduces elsewhere — it was seen on one machine, and the
argument here is structural (the code path that hung is no longer in use) rather than statistical.

Two more things that sweep established, worth knowing before running one:

- **Stopping a sweep does not stop what it spawned.** An orphaned `dotnet test` kept writing to the
  log after it was truncated — NUL bytes in a run log are that signature — and then contended with
  the replacement sweep for the same run files. Check for live processes before starting, and treat
  any timing taken beside one as void.
- **When you check, do not check for `dotnet`.** xUnit v3 runs the tests in a process named after
  the assembly — `Rag.NET.Benchmarks.Quality.IntegrationTests` — so a filter on
  `dotnet|testhost|vstest` sees the runner's scaffolding at a few MB and misses the process actually
  holding 2 GB and 60% of the CPU. A stray-process check written that way reports a clean machine
  while the thing that would ruin the measurement is running. Match on `Rag.NET.Benchmarks` too, or
  simply sort by CPU and look.
- **`RAGNET_BEIR_LONG_RUNS=1` ungates everything, including cases nobody has measured.** Adding a
  descriptor to `BeirDatasetDescriptor.All` enrolls it in every theory that iterates that list, so
  an opted-in run will attempt it and fail on a cold embedding cache. Scope the filter to the
  datasets being measured, and confirm it with `--list-tests` before spending hours on it.

**The reranked ablation cells additionally need the cross-encoder, which the nightly deliberately
does not provision.** It used to: the job fetched, SHA-256-checked and cached the ~87 MB
`cross-encoder/ms-marco-MiniLM-L6-v2` export on every cold run — and both genuine runs on the
record showed it feeding nothing, because every reader sits behind `RAGNET_BEIR_LONG_RUNS`, which
that job never sets. Phase 4.1 removed the provisioning rather than keep paying for an input no
test consumes; the pins and the digest checks moved here, unchanged. If a checksum fails, do
**not** edit the checksum to match — check whether upstream republished the revision first:

```bash
# cross-encoder/ms-marco-MiniLM-L6-v2, pinned (recorded 2026-08-01: the revision is main's
# targetCommit from the HF API; the model SHA-256 is its Git LFS oid, re-verified locally; the
# vocab SHA-256 was computed locally — it is byte-identical to all-MiniLM-L6-v2's, expected,
# since both tokenize with the standard BERT uncased WordPiece vocabulary).
(
set -euo pipefail
revision=c5ee24cb16019beea0893ab7796b1df96625c6b8
dir="$RAGNET_BEIR_CACHE/models/ms-marco-MiniLM-L6-v2"
mkdir -p "$dir"
curl -fsSL -o "$dir/model.onnx" "https://huggingface.co/cross-encoder/ms-marco-MiniLM-L6-v2/resolve/$revision/onnx/model.onnx"
curl -fsSL -o "$dir/vocab.txt"  "https://huggingface.co/cross-encoder/ms-marco-MiniLM-L6-v2/resolve/$revision/vocab.txt"
echo "5d3e70fd0c9ff14b9b5169a51e957b7a9c74897afd0a35ce4bd318150c1d4d4a  $dir/model.onnx" | sha256sum -c -
echo "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3  $dir/vocab.txt"  | sha256sum -c -

RAGNET_ONNX_RERANK_MODEL="$dir/model.onnx" RAGNET_ONNX_RERANK_VOCAB="$dir/vocab.txt" \
RAGNET_BEIR_LONG_RUNS=1 tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -method "*UnderCrossEncoderRerank*"   # every dataset; see "Selecting one dataset"
)
```

**The XLM-RoBERTa reranker tests need two more downloads, which no workflow provisions.** The
Dutch ranking check and the SentencePiece tokenizer parity check in `Rag.NET.Reranking.Onnx.Tests`
read `RAGNET_ONNX_RERANK_XLMR_MODEL` and `RAGNET_ONNX_RERANK_TOKENIZER`. CI does not provision them:
the model is about 2.3 GB, and no unattended job reads it. `model.onnx` keeps its weights in
`model.onnx.data`, so both files must sit in the same directory. If a checksum fails, do **not**
edit the checksum to match — check whether upstream republished the revision first. The files go
under `$RAGNET_MODELS_DIR`, or `.reranker-models` in the current directory when it is unset. The
English telemetry test in the same project reads the cross-encoder variables from the procedure
above; it skips in this run unless those are set too.

```bash
# BAAI/bge-reranker-v2-m3 (tokenizer) and EmbeddedLLM/bge-reranker-v2-m3-onnx-o3-cpu (model),
# pinned (recorded 2026-11-14: the revisions are the commits the tests were written against; each
# SHA-256 is the Git LFS oid from the HF tree API, and matched a local sha256sum of the downloaded
# file).
(
set -euo pipefail
tok_revision=953dc6f6f85a1b2dbfca4c34a2796e7dde08d41e
model_revision=c46cc14e4748b2332899dfe5e6dcd4750caf7cef
dir="${RAGNET_MODELS_DIR:-$PWD/.reranker-models}/bge-reranker-v2-m3"
mkdir -p "$dir"
curl -fsSL -o "$dir/sentencepiece.bpe.model" "https://huggingface.co/BAAI/bge-reranker-v2-m3/resolve/$tok_revision/sentencepiece.bpe.model"
curl -fsSL -o "$dir/model.onnx"      "https://huggingface.co/EmbeddedLLM/bge-reranker-v2-m3-onnx-o3-cpu/resolve/$model_revision/model.onnx"
curl -fsSL -o "$dir/model.onnx.data" "https://huggingface.co/EmbeddedLLM/bge-reranker-v2-m3-onnx-o3-cpu/resolve/$model_revision/model.onnx.data"
echo "cfc8146abe2a0488e9e2a0c56de7952f7c11ab059eca145a0a727afce0db2865  $dir/sentencepiece.bpe.model" | sha256sum -c -
echo "0308488c0748152186d6bfb3bfc9589175211cfbe45ffcec909dd4465848eeaa  $dir/model.onnx"      | sha256sum -c -
echo "84b66c787b9b98977a16d5c993a3959210a214c98fc3466da263c949c2068945  $dir/model.onnx.data" | sha256sum -c -

RAGNET_ONNX_RERANK_TOKENIZER="$dir/sentencepiece.bpe.model" RAGNET_ONNX_RERANK_XLMR_MODEL="$dir/model.onnx" \
  dotnet test tests/Rag.NET.Reranking.Onnx.Tests -c Release
)
```

**The SPLADE cell needs a second model, which the nightly also does not provision** — for the reason
Phase 4.1 removed the reranker's provisioning, and more so: this export is **508 MB** against the
cross-encoder's 88, and every reader sits behind `RAGNET_BEIR_LONG_RUNS`, which that job never sets.
Provisioning an input no unattended job consumes is the inert-path shape this repository keeps
deleting.

**The canonical SPLADE model cannot be used here.** `naver/splade-cocondenser-ensembledistil`
publishes no ONNX export at all — only `pytorch_model.bin` — and converting it locally would produce
an artefact with no upstream digest to pin, which is precisely what these fenced procedures exist to
avoid. `Qdrant/Splade_PP_en_v1` publishes `model.onnx` and `vocab.txt` at its root and is pinned
below. If a checksum fails, do **not** edit the checksum to match — check whether upstream
republished the revision first.

```bash
# Qdrant/Splade_PP_en_v1, pinned (recorded 2026-09-04: the revision is main's sha from the HF API;
# both SHA-256s computed locally after download). The vocab digest is byte-identical to the
# cross-encoder's above — expected, and worth checking rather than assuming: all three models
# tokenize with the standard BERT uncased WordPiece vocabulary.
(
set -euo pipefail
revision=efcd182bc7eb351e81a9445752d4388c2bab500b
dir="$RAGNET_BEIR_CACHE/models/Splade_PP_en_v1"
mkdir -p "$dir"
curl -fsSL -o "$dir/model.onnx" "https://huggingface.co/Qdrant/Splade_PP_en_v1/resolve/$revision/model.onnx"
curl -fsSL -o "$dir/vocab.txt"  "https://huggingface.co/Qdrant/Splade_PP_en_v1/resolve/$revision/vocab.txt"
echo "65adbad0d7e1bc882c867d534821d52e60d6f666a91662be3f58457d08d25bf3  $dir/model.onnx" | sha256sum -c -
echo "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3  $dir/vocab.txt"  | sha256sum -c -

RAGNET_ONNX_SPLADE_MODEL="$dir/model.onnx" RAGNET_ONNX_SPLADE_VOCAB="$dir/vocab.txt" \
RAGNET_BEIR_LONG_RUNS=scifact \
  tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -method '*NdcgAt10_UnderSplade_*' -showLiveOutput
)
```

**Run it on a quiet machine.** The cell encodes every unit through the MLM before it retrieves
anything — 20,155 units on SciFact — and that dominates the run. A first attempt on 2026-09-04 took
roughly 80 minutes with a browser and an editor active, which is why no cost is recorded for it yet:
a benchmark timing taken under load is not a figure this table should carry.

One more opt-in gate lives in the same project and costs seconds, not hours:
`RAGNET_IDENTITY_BATTERY_DIR` points `IdentityBatteryDumpTests` at the directory
`identity_check.py --write-battery` filled with the library comparison's embedder-identity battery
inputs, and the fact dumps the .NET-side vector for each one (the full procedure is in
[Library Comparison](./library-comparison.md#reproducing-it)):

```bash
RAGNET_IDENTITY_BATTERY_DIR="$RAGNET_BEIR_CACHE/identity-battery" \
  tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -method "*DumpsEachBatteryInputsVector*"
```

**The answer-level GraphRAG evaluation (Phase 5.2.2) has three more, and they gate spend, not
coverage.** `BeirGraphRagAnswerTests` replays every model reply from the `graph-answers` cache
refuse-on-miss by default; the variables below exist so filling that cache is an explicit act.
`RAGNET_GRAPHRAG_ANSWERS_GENERATE` switches the cache to fill mode and requires `OPENROUTER_API_KEY`;
`RAGNET_GRAPHRAG_ANSWERS_MAX_QUERIES` bounds the run to N queries stratified by type — the pilot the
design calls for before the full run — and `RAGNET_GRAPHRAG_ANSWERS_ARMS` restricts the arms
(`dense`, `control`, `local`, `global`, `filtered`, `localspec`, `raptorcorpus`, `raptor`,
`raptorfiltered`, `raptorboost` — the full, current list is `AnswerArm.All`). Leaving it unset does
**not** mean every one of those ten runs: the default selection also drops any arm
`MultiHopRagAnswerReproduction` has no recorded figure for yet — the four RAPTOR arms, until Phase
6.2.1's sweep pins them — and says on the transcript what it skipped and why. Naming an arm
explicitly here always runs it, pinned or not. All three variables are read only by that class; none
is set by any workflow, and the nightly never spends. The pilot, then the full run, on a machine
holding the extraction and report caches (the case is opt-in through the `multihop-rag` / `GraphRag`
budget cell like the rest of the graph work):

```bash
# Pilot: 100 stratified queries, all three arms, generating what the cache lacks (~$1 derived).
RAGNET_GRAPHRAG_ANSWERS_GENERATE=1 RAGNET_GRAPHRAG_ANSWERS_MAX_QUERIES=100 \
RAGNET_GRAPHRAG_ANSWERS_ARMS=dense,local,global \
RAGNET_BEIR_LONG_RUNS=1 tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -class "*BeirGraphRagAnswerTests"

# Full run, all 2,255 judged and 301 null queries; drop GENERATE to replay only, which is what the pin checks.
RAGNET_GRAPHRAG_ANSWERS_GENERATE=1 \
RAGNET_BEIR_LONG_RUNS=1 tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe \
  -class "*BeirGraphRagAnswerTests"
```

### The graph caches are published, so none of the above is needed to replay

Everything in this section describes **filling** the caches, which costs money and needs a key. To
only **replay** them — which is what the pinned figures check, and what anyone reproducing the
GraphRAG results actually wants — download the published bundle instead:

```bash
curl -L -o ragnet-graphrag-cache.tar.gz   https://github.com/MarcelRoozekrans/Rag.NET/releases/download/graphrag-cache-2026-09-14/ragnet-graphrag-cache.tar.gz
tar -xzf ragnet-graphrag-cache.tar.gz -C "$RAGNET_BEIR_CACHE"
```

93 MB compressed, 143 MB unpacked: `graph-extractions`, `graph-reports` and `graph-answers`, which
is every cache the graph cells replay from. With those in place `BeirGraphRagAnswerTests` and the
extraction-backed cells run with **no `OPENROUTER_API_KEY` at all**, because refuse-on-miss is the
default and a populated cache never misses.

**It carries only MultiHop-RAG, and that is structural rather than a filter.**
`BeirProtocol.GraphRag` is declared by that dataset alone, so nothing else can have written to those
directories. MultiHop-RAG is **ODC-By 1.0** by its own authors' declaration, which permits
redistributing a derived database provided the attribution travels with it — so `NOTICE.md` is
inside the archive and belongs there if you pass the bundle on.

**The `hypotheticals`, `metadata-extraction` and `self-query` caches are deliberately absent.** They
span FiQA and TREC-COVID, whose upstream terms permit no redistribution — see the licence fields on
`BeirDatasetDescriptor`, which follow upstream rather than the Hugging Face mirrors' blanket tag —
and every cache here is hash-sharded with no dataset separation, so they cannot be split by corpus
without re-deriving them. Filling those still needs a key, and the sections above still apply.

### Self-query, `RAGNET_SELF_QUERY_GENERATE`

Fills the `self-query` cache with real model replies. Requires `OPENROUTER_API_KEY`; no workflow
sets it and the nightly never spends. Absent the variable the pilot replays from cache, and with an
empty cache it skips rather than reaching the network — `CachedGraphRagClient` is constructed with
no inner client in that mode, so a miss throws instead of silently costing money.

The pilot is six queries and costs about a hundredth of a cent.

```bash
# Pilot: six queries, generating what the cache lacks.
RAGNET_SELF_QUERY_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirSelfQueryPilotTests

# Replay, which is what a re-run should do: drop the variable and the same six come from cache.
tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirSelfQueryPilotTests
```

**These invoke the built executable rather than `dotnet test --filter`**, which the xunit v3
in-process runner silently discards — a filtered `dotnet test` runs the whole project and reports
success, which reads identically to a filtered run that passed. The `-class` argument is honoured.

### Mind-map extraction, `RAGNET_MIND_MAP_GENERATE`

Fills the `mind-map` cache with real model replies. Requires `OPENROUTER_API_KEY`; no workflow sets
it and the nightly never spends. Absent the variable the cell replays from cache, and with an empty
cache it skips rather than reaching the network.

One call per article over the sixty-document `MultiHopRagSlice` — 60 calls, about $0.03. Measured
2026-09-06: 398 s generating, under a second replaying.

**Read a run whose articles come back empty as a failure, not a finding.** `MindMapExtractor`
returns `EmptyRoot()` on an LLM failure and on an unparseable reply alike and never throws, so a run
that reached no model completes and reports sixty documents processed. The cell asserts two thirds
of the articles produced a titled root with children.

```bash
# Generating what the cache lacks.
RAGNET_MIND_MAP_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMindMapTests -showLiveOutput

# Replay, free.
tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMindMapTests -showLiveOutput
```

### Conversation memory, `RAGNET_CONVERSATION_MEMORY_GENERATE`

Fills the `conversation-memory` cache with real model replies. Requires `OPENROUTER_API_KEY`; no
workflow sets it and the nightly never spends. Same replay-and-skip behaviour as the gates above.

Twenty ten-turn conversations processed after every turn. **140 calls, not the 200 a turn count
suggests** — the first three turns of each conversation trim nothing, so no summary is requested.
About $0.04. Measured 2026-09-06: 297 s generating, under a second replaying.

**Read a run with zero summaries as a failure.** `GenerateSummaryAsync` catches every exception and
returns `null`, and `ProcessAsync` then omits the summary message rather than failing, so a run that
reached no model returns correctly-trimmed histories and looks like success.

```bash
# Generating what the cache lacks.
RAGNET_CONVERSATION_MEMORY_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.ConversationMemoryExerciseTests -showLiveOutput

# Replay, free.
tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.ConversationMemoryExerciseTests -showLiveOutput
```

### Deep research, `RAGNET_DEEP_RESEARCH_GENERATE`

Fills the `deep-research` cache with real model replies. Requires `OPENROUTER_API_KEY`; no workflow
sets it and the nightly never spends. Absent the variable the cell replays from cache, and with an
empty cache it skips rather than reaching the network.

The cell is SciFact's 300 judged queries at up to `MaxDepth` sufficiency checks each. The counting
pass prices 900 calls at about $0.89; **the measured run made 657**, because the loop stops early on
any query the model calls sufficient. 1,980.5 s generating, 73.6 s replaying.

**Read a run that reports `0 hits, 0 misses` as a failure, not a null result.** `DeepResearchRetriever`
catches every exception from the sufficiency check as "sufficient", so anything that stops the call
reaching the model — a cache that refuses the request shape, a missing key — silently returns the
inner page and reproduces the dense figure exactly. That is what happened on 2026-09-06 before
`CachedGraphRagClient` learned to key `ChatOptions.ResponseFormat`, and it is why the cell asserts
the loop expanded at least one page before its figure is read.

```bash
# The measured cell, generating what the cache lacks.
RAGNET_BEIR_LONG_RUNS=scifact RAGNET_DEEP_RESEARCH_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirDeepResearchTests -showLiveOutput

# Replay, free, and reproduce the pinned 0.70219.
RAGNET_BEIR_LONG_RUNS=scifact   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirDeepResearchTests -showLiveOutput
```

### Metadata extraction, `RAGNET_METADATA_EXTRACTION_GENERATE`

Fills the `metadata-extraction` cache with real model replies. Requires `OPENROUTER_API_KEY`; no
workflow sets it and the nightly never spends. Absent the variable the pilot replays from cache, and
with an empty cache it skips rather than reaching the network.

The pilot is 120 chunks — 60 from SciFact and 60 from FiQA — and costs about a cent. The measured
run is `BeirMetadataExtractionTests`: the whole of SciFact's 20,155 Real-protocol units, priced at
roughly $4.63 by `LlmCallShapeTests` and taking about 7¼ hours at the rate it actually ran, plus a
FiQA control capped at 1,000 units. **The cap is not thrift, it is arithmetic** — FiQA is 121,236
units, 6× SciFact, so a full arm is ~$28 and ~44 hours, and a control needs a defensible `n`, not
the whole corpus.

**Both arms are additionally gated by `RAGNET_BEIR_LONG_RUNS`**, which must name the dataset. Never
pass `1` here: it means every dataset.

```bash
# Pilot: 120 chunks, generating what the cache lacks.
RAGNET_METADATA_EXTRACTION_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMetadataExtractionPilotTests

# Replay: drop the variable and the same 120 come from cache, free.
tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMetadataExtractionPilotTests

# The measured run, both arms. Resumable: every reply is cached as it arrives, so an
# interrupted run replays what it already paid for and spends only on the remainder.
RAGNET_BEIR_LONG_RUNS=scifact,fiqa RAGNET_METADATA_EXTRACTION_GENERATE=1   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMetadataExtractionTests -showLiveOutput

# Replay both arms from cache, free, and reproduce the pinned coverage figures.
RAGNET_BEIR_LONG_RUNS=scifact,fiqa   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirMetadataExtractionTests -showLiveOutput
```

As with the self-query gate above, these invoke the built executable with `-class` rather than
`dotnet test --filter`, which the xunit v3 in-process runner silently discards.

The split keeps the *parity* number under nightly regression guard on two datasets, which is the
number the milestone exists to protect and the only one that can be checked against a published
figure at all. **What it gives up is stated rather than buried:** no chunk-to-document max-pooling
runs against a corpus in the nightly any more. The cheap chunk-shape checks still run there and
still catch a chunker that stopped chunking; pooling itself is covered by `DocumentRankingTests`'
fixture and by an opt-in run. The costs behind every row above live in `BeirRunBudget`, which throws
rather than guesses when a dataset is added without being timed.

Every figure is the **cold** cost, because `RAGNET_BEIR_CACHE` is `RUNNER_TEMP/beir` — a fresh
directory every night. The embedding cache makes a developer's second run much faster and saves the
nightly nothing at all. Note also that it only caches *embeddings*: retrieval and scoring are paid
in full on every run, which is why four warm parity cases still take about five minutes.

**The `env-gated` job gates.** Unlike the LLM tier these suites are deterministic — the same model
over the same corpus produces the same vectors — so a failure is a regression. The honest caveat is
now narrower than it was: when the *Document Intelligence* secrets are not configured, that one
suite skips and the job still passes. A step prints which variables are present so a log reader can
tell a real pass from a run in which nothing executed. Forks never receive secrets, and that is
deliberate: an unset secret is not a failure. A missing model file is.

## Adding a test project

The rules are enforced by `tests/Rag.NET.RepoConventions.Tests`, which reads the repository off disk
and fails the build when a declaration and reality disagree. Both directions, so a stale declaration
fails just as loudly as a missing one.

**First, add it to `Rag.NET.slnx`.** This is not bookkeeping. `ci.yml` builds the solution once and
then runs each project with `--no-build`; a project the solution does not list is never built, and
on a CI checkout — where `obj/` is empty — `dotnet test --no-build` against it exits 0 having
printed nothing and run nothing. That is exactly what happened to
`Rag.NET.WebSearch.Tavily.Tests`: four real tests, a correct tier, and not one of them ever ran.
`EveryTestProjectIsInTheSolution` now fails naming any project that is missing, and each tier loop
independently fails a project whose test assembly is not on disk — the guard covers every reason a
project might not have been built, not only this one.

**If your new suite starts a container** — a `Testcontainers.*` package reference, or a container
fixture from `tests/Rag.NET.Testing` — it must declare:

```xml
<PropertyGroup>
  <RequiresDocker>true</RequiresDocker>
</PropertyGroup>
```

Forget it and `EveryProjectThatStartsAContainerDeclaresRequiresDocker` fails naming your project.
Declare it without starting a container and the same test fails the other way.

**Its image is pinned, not named inline.** Every image a test starts is a `ContainerImage` item in
`Directory.Packages.props`, with a tag and a digest:

```xml
<ContainerImage Include="qdrant/qdrant" Version="v1.20.2" Digest="sha256:d2775927…" />
```

The test asks for it by repository, `new ContainerBuilder(ContainerImages.For("qdrant/qdrant"))`.
`Directory.Build.targets` links `tests/Shared/ContainerImages.cs` into every project that declares
`RequiresDocker`, and writes the pins into its assembly. Renovate bumps tag and digest together
through the custom manager in `renovate.json`. `ContainerImagePinningTests` fails on an image string
handed to a builder, a pin without a digest, a lookup with no pin, and a pin nothing looks up. A
project that starts containers without declaring `RequiresDocker`, such as `tests/Rag.NET.Testing`,
sets `<RagNetUsesContainerImages>true</RagNetUsesContainerImages>` to get the lookup.

**A hung suite fails after 10 minutes.** Both tiers run with
`--hangdump --hangdump-timeout 10m --hangdump-type Heap`. When a test app shows no activity for 10
minutes, Microsoft.Testing.Platform prints the tests still running, writes a heap dump, kills the
app and fails the step. Each leg uploads its dumps as the `hang-dumps-<os>` artifact. Before #1110
one stalled Docker-tier suite used up the job's 45 minutes and named no test, and before #1216 a
fast-tier suite did the same. Each tier step also has its own timeout, 20 minutes for the fast tier
and 25 for the Docker tier, and the job's 60 minutes outlast both, so a hang in either tier still
leaves time for the upload. The Docker tier runs after a failed fast tier too, unless the run was
cancelled. `HangBoundTests` pins these bounds. A heap dump, not a mini dump, because a mini
dump holds no managed heap: the one from #1128 showed every thread idle and could not show which
await never finished.

**A container's readiness wait gives up after 3 minutes.** The Docker tier and the nightly LLM
tier set `TESTCONTAINERS_WAIT_STRATEGY_TIMEOUT` to `00:03:00`, which bounds every wait strategy that
sets no timeout of its own. Testcontainers' default is one hour, so before #1128 such a container
hung the suite until the hang dump fired. The Azure AI Search tests then spend at most 30 seconds
reading the container's log into the failure, so their start fails within three and a half
minutes. Anything else that stalls is left to the hang dump. `ContainerWaitTimeoutTests` pins both
settings.

**If your new suite reads a `RAGNET_*` environment variable** it must declare:

```xml
<PropertyGroup>
  <RequiresSecrets>true</RequiresSecrets>
</PropertyGroup>
```

`EveryProjectThatReadsASecretDeclaresRequiresSecrets` enforces both directions the same way. The
declaration only gets `nightly.yml` to *select* your project; something still has to supply the
value, or the test skips there exactly as it does locally. If the value is a real credential, add it
to the repository secrets. **If it is a file path or a directory — a model, a vocab, a cache — add a
step to the `env-gated` job that creates it, and do not make it a secret.** A secret cannot put a
file on a runner, and a variable pointing at a path that does not exist skips silently and green.

**If it needs a model as well as a container**, add `<RequiresLlm>true</RequiresLlm>` alongside
`RequiresDocker` — the Ollama fixture is a container, so `RequiresLlm` without `RequiresDocker` is a
contradiction the conventions tests reject. That guard runs the other way too: a project using
`OllamaFixture` **must** declare `RequiresLlm`. Without it the suite lands in the Docker tier, which
gates on every push, and the whole reason the LLM tier is nightly and advisory is undone by a single
deleted line.

**If it needs none of these**, do nothing. It lands in the fast tier, which is the point of the
default: forget a declaration and the project fails loudly for want of a daemon rather than quietly
vanishing from CI. Being *in the solution* is the one thing that is not a default — see above, and
it is the one omission that used to vanish silently rather than fail.

## Why declarations rather than a list in the workflow

A list of project names in a workflow file fails silently in the one direction that matters. Add a
Testcontainers suite, forget to update the list, and it never runs again — with nothing anywhere to
notice, and a green tick every time. Self-declaration inverts that failure. It is also why the
conventions tests assert that the workflows still *select on the properties*: replace a property
query with a list of names and the guard tests become decorative.

Those assertions name the selection pipelines verbatim, and they read the workflow with its comment
lines stripped first. The earlier version asserted only that the string `RequiresDocker` appeared
somewhere in `ci.yml` — where it appears four times in prose — so replacing the entire tier
selection with a hardcoded list passed it. A guard that a comment can satisfy is not a guard.

## Packing, the rehearsed push, and the one that is gated

`ci.yml` has a second gating job besides the test matrix: `pack-validate`, on `ubuntu-latest`.
Every run it derives the version from git history (see [Versioning](#versioning-gitversion-and-the-release-tooling)
below), packs the 74 shippable packages with it (`dotnet pack Rag.NET.slnx -c Release -o
artifacts/packages -p:Version="$PACKAGE_VERSION"` — 74 `.nupkg`, each assembly carrying its PDB
embedded, so there is no `.snupkg`), validates
them with `tests/Rag.NET.PackageValidation.Tests` — the only guard there is, because `dotnet
pack` enforces almost none of its own metadata — and then **pushes every package to a local
directory feed, twice, asserting per file that each one arrived**.

The rehearsal exists because the push to nuget.org cannot run before Phase 6.3, and this
repository keeps finding defects in exactly such never-run paths: the rewritten `nightly.yml`
failed on its first-ever execution, the OCR test is not skipped but not compiled, and three
env-gated guards were green by skipping. So everything except the credential and the endpoint
runs on every push — the command, its arguments, the glob that selects the packages, and what a
rerun does.

Three things the rehearsal measured (2026-08-03), each pinned by a workflow assertion:

- a directory feed delivers flat, one file per package, and the glob push delivers all of them;
- duplicates against a directory feed are **silently overwritten** — it cannot produce the 409
  that `--skip-duplicate` exists to tolerate, and the CLI warns the flag is unsupported for this
  push type — so the second push proves a rerun is harmless, not that the skip works;
- there is no symbol package to rehearse: each DLL carries its PDB embedded
  (`DebugType=embedded` in `Directory.Build.props`), so Visual Studio and Rider find it without
  the NuGet.org symbol server being enabled. `ProducedPackageTests` asserts the embedded PDB on
  every shipped assembly and fails if a `.snupkg` is produced. The workflow used to push
  `.snupkg` files to the local feed and assert nothing arrived; that step was removed with the
  package it rehearsed. CI also sets `ContinuousIntegrationBuild`, which makes the build
  deterministic and writes `/_/` source paths into the PDB instead of runner paths.

`--skip-duplicate` is the deliberate duplicate policy for the real push: nuget.org never forgets
a published version, so a push that dies partway through 74 packages must be re-runnable, and
without the flag the retry fails on the first package that already arrived. Idempotent is the
only retry-safe shape against an append-only feed.

`--timeout 1200` gives each package 20 minutes instead of the default 300 seconds. Two releases
stopped partway on the default: 3.0.1 on `Rag.NET.Parsers.Pdf` after 57 of 74 packages, and
3.1.1 on `Rag.NET.Mcp.Tool` after 69. Both needed a re-run of `publish-nuget` to push the rest.
The rehearsal pushes in `pack-validate` carry the same flags, and `NuGetPushTimeoutTests` pins
them.

### The API compatibility check

Rag.NET publishes its packages under semver, and release-please picks the bump from commit
types. Nothing in a commit type proves the public API is unchanged, so `pack-validate` checks it.
The SDK's package validation compares each package with a baseline, on both target frameworks,
and fails the pack when a type or member was removed or changed. Additions are not flagged.
The design and the options it weighed are in
[`docs/plans/2026-11-16-api-compat-package-validation-design.md`](https://github.com/MarcelRoozekrans/Rag.NET/blob/main/docs/plans/2026-11-16-api-compat-package-validation-design.md).

**The baseline is looked up, not pinned.** For each package id, the step "Look up the API
baselines" asks nuget.org for the versions and takes the highest stable one strictly below the
version being packed. The comparison is on major.minor.patch and ignores a prerelease label, so
2.0.0-rc.1 packs against the last 1.x release. A pinned version lags behind every release, and it
needs a manual opt-out for every new package. The lookup needs neither. While a release is still
publishing, a commit is checked against the previous release, which is a weaker check but never a
red `main`.

**A package that was never published is skipped, and named.** An id with no stable version on
nuget.org (a 404, or only prereleases) is a new package. The script lists it as a
`RagNetUnpublishedPackage` item and logs its name, so a retired id that comes back as a project
shows up in the log. An id that has stable versions but none below the packing version fails the
step, and so does any HTTP failure other than a 404. A lookup that cannot answer must not switch
the check off.

**The release packs the same way.** `publish-nuget` runs the same lookup step and the same pinned
pack command as `pack-validate`, with `-p:RagNetPackageBaselines` pointing at the generated
`artifacts/package-baselines.props`. `Directory.Build.targets` imports that file only when the
property is set, so local builds, tests and the matrix legs are unchanged.

**An intentional break is a committed suppression file.** Suppressions live beside the project as
`CompatibilitySuppressions.<major>.x.xml`, where `<major>` is the major of the baseline. Only the
file for the current baseline's major is passed to the SDK. Within a major, a suppression that no
longer matches a break fails the pack as unnecessary. Once the next major is on nuget.org, the
baseline moves to it and the old file is inert, so `main` does not turn red over a release. The
lookup step prints a `::warning::` naming each suppression file whose major is below the baseline
major of its own package, taken from the project directory name, which is the package id. A
package that is still on an older major, for example during a partial publish, keeps its file
without a warning, and a directory with no baseline gets none. Delete the files it names. A file
named `CompatibilitySuppressions.xml` is refused: the SDK falls back to that name for every major,
so the build fails with an error naming the per-major file to rename it to. The recipe is in
[CONTRIBUTING](https://github.com/MarcelRoozekrans/Rag.NET/blob/main/CONTRIBUTING.md#an-intentional-api-break).

**The title has to say so.** The workflow `api-compat-title.yml` runs on its own, and again when
the title is edited, so fixing a title does not re-run the matrix. It reads the pull request's
file list from the GitHub API. If a `CompatibilitySuppressions*.xml` file is changed in any
way except a removal, the title must be breaking: `feat!:` or `fix(scope)!:`. Removing one needs
nothing. That ties the version bump to the API break.

That tie depends on two repository settings, both set on 2026-11-17. The `Main branch` ruleset
accepts squash merges only, and the squash commit title defaults to the pull request title. A merge
commit or a rebase would land the branch's own commits instead. Under the older title default, a
pull request with a single commit was squashed under that commit's header. Either way, a `fix:`
header would ship the break as a patch. The person merging can still edit the subject, so keep
the `!` when you do.

### The gated nuget.org push

**Publishing is automatic from a tag.** Merging a release-please pull request creates the tag
*and* a published GitHub release, and that release event triggers `publish-nuget`. No second
human action is required, and none is waited for.

It was a manual dispatch until 2026-09-16, and the failure mode that changed it is worth stating:
a gate whose cost is paid when somebody *forgets* protects nothing. **v1.0.1 was tagged, written
into the CHANGELOG and published as a GitHub release, and never reached nuget.org** — for a full
day, while every check was green and the release page said it had shipped. The only thing that
surfaced it was a version badge still reading `v1.0.0`.

What guards the push now is the thing that can actually go wrong — the **version**:

| | |
|---|---|
| **Name** | `publish-nuget`, a job in `ci.yml` |
| **Triggered by** | a published GitHub release (the automatic path), or a manual `workflow_dispatch` with `publish_to_nuget=true` (the escape hatch) |
| **Refuses** | any prerelease version. `Refuse to publish a prerelease` runs after the version is derived and before anything is packed or any key is minted |
| **Gated on** | `needs: [build-test, pack-validate]` — the full matrix and the pack rehearsal, green on that exact commit |
| **Also needs** | a Trusted Publishing policy on nuget.org and the `NUGET_USER` repository variable — the job fails loudly when no key is minted rather than 401ing |

```bash
# Once: the nuget.org account name the Trusted Publishing policy belongs to. Not a secret —
# it is a username, and holding it as a variable keeps it visible and editable.
gh variable set NUGET_USER
```

**Dispatch against the TAG, never against main.** GitVersion returns a stable version only on a
tagged commit; on `main` it derives a prerelease from the commits since the last tag — three
commits past `v1.0.1` it returns `1.0.2-preview.3`. That is why the old procedure's
`--ref main` is gone:

```bash
# Escape hatch: a push that died partway (--skip-duplicate makes the retry safe), or a tag
# whose release event was missed. Name the tag.
gh workflow run ci.yml --ref v1.2.3 -f publish_to_nuget=true
```

Running it against `main` no longer publishes a prerelease by accident — it fails at the refusal
step with the command above in the error message.

**One step in this procedure is not a command, and it is the one that fails last.** Trusted
Publishing needs a policy created on nuget.org itself — under *Account → Trusted Publishing* —
naming this repository, the `ci.yml` workflow and the owner. Nothing in the repository can
create it, assert it or detect its absence: the workflow runs, `NuGet/login` requests a token,
and nuget.org declines. Create it before the first dispatch.

**Why Trusted Publishing rather than a stored key.** NuGet deprecated long-lived API keys in
favour of short-lived tokens minted per run from the workflow's OIDC identity. The practical
difference is that there is no credential in the repository to leak, rotate or forget: the token
this job receives lasts minutes and is bound to this repository and workflow. Raised by StefH on
issue #87, tracked as #89.

**The push command did not change**, deliberately. Only the origin of `$NUGET_API_KEY` did — a
secret before, a step output now — so the command Phase 4.1 rehearsed against a local feed on
every push is still the command that runs on release day. `WorkflowWiringTests` pins the command,
the login action, the step output it reads and the `id-token: write` permission together, because
a push command that stays stable while its credential changes underneath is exactly the drift
nothing else would notice.

> **The `NUGET_API_KEY` secret was deleted on 2026-08-12**, after the 2026-08-11 Trusted
> Publishing push put 70 packages and 70 symbol packages on nuget.org. A retired credential that
> still works is how these migrations stall — the old mechanism stays usable, so nothing forces the
> new one to be correct. `OPENROUTER_API_KEY` is now the repository's only secret.
>
> **`$NUGET_API_KEY` still appears in `ci.yml` and that is not a leftover.** It is the *environment
> variable* the push step sets, fed from `steps.nuget-login.outputs.NUGET_API_KEY` — the key minted
> per run by `NuGet/login@v1`. Nothing reads `secrets.NUGET_API_KEY`; grep for that exact form
> before concluding the key is still in use, because the two differ only by their prefix.

**`TestGateTests` does not cover this gate, and that is stated rather than assumed away.** That
guard scans *test* gates — `RAGNET_*` environment variables, `#if` symbols, skip attributes —
and knows nothing of workflow `if:` conditions, so a workflow gate sits outside it. Extending
its scanner to workflows was considered and declined: there is exactly one workflow gate, and a
general workflow-gate scanner built for one instance is speculation of the kind this repository
keeps deleting. What holds this gate instead is `WorkflowWiringTests` in the gating fast tier,
which pins the job's condition, the endpoint, the push command text and this page's fenced
procedure — the same properties `TestGateTests` demands: named, condition stated, satisfiable by
a documented procedure, and guarded so it cannot be deleted or drift silently.

### What the rehearsal could not prove — the 6.3 residual, now mostly answered

> **Superseded by reality on 2026-08-11.** The paragraph below was written before the first real
> push and is kept because the residual it describes was correct: none of this *was* provable from
> a directory feed. It is no longer *unproven*. Verified against nuget.org's own API on
> 2026-08-16:
>
> - **71 packages are live at `0.1.0`**, published 2026-08-11T15:10:03Z, `listed: true`, licence
>   `MIT`, `projectUrl` pointing at this repository.
> - **Authentication and API-key scoping work.** 71 successful pushes is the proof.
> - **Every package ID was available and is now owned.** The exposure this section records — that
>   no ID was reserved — is closed, and closed favourably.
> - **nuget.org's own validation passed** on all 71.
> - **`.snupkg` symbol delivery works**: `rag.net.0.1.0.snupkg` is served by the symbol CDN
>   (HTTP 200). This is the item the section singles out as unrehearsable at all.
> - **`Rag.NET.Benchmarks.Quality` is correctly absent** (404) — `IsPackable=false` held through a
>   real publish, not just through `pack-validate`.
>
> **Still unproven, and the whole of what is left:** the real `409`-and-skip behaviour of
> `--skip-duplicate`, which only fires on a *second* push of the same version and so has not
> happened yet. It will be exercised by the first republish, not by the v1.0 push.

Pushing to a local feed is not pushing to nuget.org. **Exercised for real exactly once, on
release day:** authentication, API-key scoping, package-ID availability (none of the 74 IDs is
reserved until then — an exposure the design accepts and records), the service's own validation,
and the real 409-and-skip behaviour of `--skip-duplicate`. (Symbol delivery used to be on this
list as `.snupkg` delivery; since the PDB is embedded in each DLL there is nothing separate to
deliver.) This gap is the argument the rejected alternative — publish prereleases now — was
making, and it does not vanish because that alternative was not chosen.

## Versioning: GitVersion and the release tooling

Until Phase 4.1 every package packed as **1.0.0** — the SDK default, chosen by nobody. The
version is now **derived from git history by GitVersion**, the house convention
(`MarcelRoozekrans/AdoNet.Async`): `GitVersion.yml` is the configuration, the tool is pinned in
`.config/dotnet-tools.json`, and the output is parsed with `jq`. Both packing jobs consume it —
a derive step runs `dotnet dotnet-gitversion --output json | jq -r '.SemVer'`, fails loudly when
the result is not a version (because `-p:Version=` with an empty value packs 1.0.0 again,
silently), and hands it to the pack command.

The repository has **one tag, `v0.1.0`**, cut 2026-08-11 (GitHub release `v0.1.0`, commit
`9f4ea181 chore(main): release 0.1.0 (#158)`), and the 71 packages published from it are live on
nuget.org. *(This paragraph said "no tags yet, deliberately — Phase 6.3 decides the release
version" until 2026-08-16. That was true when written and stopped being true five days later,
without anything noticing: the drift a Milestone 6 audit is supposed to catch, caught. **Phase 6.3
still decides the release version** — v1.0 is not tagged — but it no longer decides whether this
project can publish at all.)* Measured on 2026-08-03: `main` derived
`0.1.0-preview.1495`, and in a throwaway clone a `v1.0.0` tag on HEAD derived a stable `1.0.0`
with **no configuration change** — the mechanism release day depends on, verified before release
day. Two guards keep the wiring from rotting into decoration: `WorkflowWiringTests` pins the
derive and pack command text in both packing jobs, and
`EveryPackageCarriesTheVersionGitVersionDerives` re-derives the version after every pack and
reads what the produced packages actually say — so a deleted derive step, a dropped `-p:Version`
flag and a stale `GitVersion.yml` all fail a gating job instead of quietly shipping 1.0.0.

### Conventional commits, enforced mechanically

release-please derives release versions from commit messages, so a malformed commit is not a
style nit — it is input the release tooling cannot read. The `commitlint` job lints **only the
commits a pull request adds**, against `.commitlintrc.yml`: stock
`@commitlint/config-conventional` with three deviations, each measured against the full history
on 2026-08-03 rather than guessed. `bench` is a permitted type (19 historical commits use it,
and benchmark work recurs here); `subject-case` is off (83 historical commits start the subject
with a proper noun — `LangChain`, `SciFact`, `Milestone` — which the rule cannot tell from
shouting); `body-max-line-length` is off (bodies quote error messages and command lines
verbatim).

**Existing history is deliberately not linted.** Stock config-conventional fails 184 of the
1,506 commits; even the tuned rules fail 70 — 44 headers over 100 characters (none after
2026-07-26), 24 typeless subjects from the pre-convention era (none after 2026-07-29), and 2
one-off types. Turning a gating check permanently red for commits nobody can amend teaches
people to ignore it, so the start point is the commit that introduced `.commitlintrc.yml`, and
the job lints the pull request's base-to-head range only.

### Catching a long commit header before you push

`commitlint` runs in CI only, and it lints **every commit a pull request adds** — not just the tip.
A header over 100 characters therefore fails after the push, and if the offending commit is not the
tip, fixing it costs a rebase rather than an amend.

A tracked hook catches it at `git commit` instead. Enable it once per clone:

```bash
git config core.hooksPath .githooks
```

It checks **header length only**. It is not a local reimplementation of commitlint — this repository
tunes `type-enum`, `subject-case` and `body-max-line-length` in `.commitlintrc.yml`, and a second
implementation of those rules would drift from the first. CI remains authoritative.

**The hook does nothing until you run that line.** It is tracked, not installed.

It also forces `LC_ALL=C.UTF-8` before counting the header's length, and then runs a behavioural
probe — measuring a known one-character, three-byte string — rather than trusting that the export
succeeded: a bare `git commit` may have no UTF-8-aware locale set at all, and `bash` then counts
*bytes* instead of characters, which would silently reject valid headers containing multi-byte
characters such as em dashes. If the probe comes back wrong, the hook **refuses to run at all**
rather than risk a false rejection that would look like the guard working correctly.

### The release, and the gate that was removed on purpose

**Until v1.0.0 this workflow was `workflow_dispatch`-only, and that restriction is gone.** It
existed so that nothing would propose a release before Phase 6.3 chose the first version.
**6.3 executed on 2026-09-15** — `v1.0.0` is tagged and 73 packages are on nuget.org — so the
condition the gate protected cannot be violated again, and the gate was removed rather than left
in place as ceremony.

| | |
|---|---|
| **Name** | `release-please`, the workflow in `.github/workflows/release-please.yml` |
| **Trigger** | `push` to `main`, plus `workflow_dispatch` for re-runs. Never `pull_request`, and the job still refuses any ref but `main` |
| **What it can do** | propose. It opens and updates a release pull request, and creates the tag and the GitHub release once that PR is merged |
| **What it cannot do** | push to nuget.org itself. It has no `nuget push`, no `publish_to_nuget` and no credential — `WorkflowWiringTests` asserts all three absences. The release it publishes is what triggers `publish-nuget` in `ci.yml`; the two workflows stay separate |

From 1.0.0 the release pull request tracks `main` continuously: every merge updates its changelog
and its proposed version, so the next release is one merge away rather than a procedure somebody
has to remember.

**One human decision stands between a merge and a package on nuget.org: merging the release pull
request.** It used to be two — merging, and then remembering to dispatch the publish — and the
second one is what failed. `v1.0.1` was tagged, changelogged and released on 2026-09-16 and never
shipped, because nothing and nobody prompted the dispatch. The decision that mattered was already
made when the release PR was merged; the second step only added a way to not notice.

`WorkflowWiringTests` pins both halves, in two separate tests: that the push trigger is present and
the ref check intact, and that no `nuget push`, `publish_to_nuget` or `NUGET_API_KEY` ever appears
in this workflow. The second is what makes the first safe — release-please now runs on every merge,
so if it could publish, one merge would ship packages with nobody deciding.

```bash
# Normally nothing needs running: a merge to main updates the release PR by itself, and merging
# that PR creates the tag. Dispatch is for re-running after a flake, or when a push event was
# never delivered.
gh workflow run release-please.yml --ref main
# Overriding the version release-please infers — an empty commit carrying a Release-As footer,
# merged before the release PR:
git commit --allow-empty -m "chore: set the release version" -m "Release-As: 1.1.0"
```

Publishing is the separate procedure above, dispatched on the tagged commit — where GitVersion
returns the tag's stable version and `publish-nuget` packs and pushes exactly that.

> **Historical note, kept because the reasoning still applies to the next gate.** This one was
> recorded to the same standard as the push gate — named, condition stated, satisfiable by a
> documented procedure — precisely so that removing it would be a decision somebody had to make
> and justify, rather than something that drifted. That is what happened: the gate came off on the
> day its condition expired, with the guard inverted in the same change rather than deleted.

**The release pull request and the release run on the release bot GitHub App's token, not on
`GITHUB_TOKEN`.** Events triggered by the built-in `GITHUB_TOKEN` do not start workflow runs — the
rule that stops workflows triggering themselves forever. With that token the release PR arrived
with **none of the four required checks** and could only merge through the admin bypass, and the
GitHub release it created raised no `published` event, so `publish-nuget` never ran: v1.0.1 through
v1.0.12 were tagged and released on GitHub and never reached nuget.org.

`release-please.yml` now mints a short-lived installation token from the release bot App
(`actions/create-github-app-token`, with the `RELEASE_BOT_CLIENT_ID` variable and the
`RELEASE_BOT_PRIVATE_KEY` secret) and passes it as the action's `token:`. Its PR pushes run
`ci.yml` like anyone's, so the required checks report without a bypass, and the release it creates
starts `publish-nuget`. The App key never expires and acts as no person, which is the credential
cost the earlier note weighed against Trusted Publishing.

A release whose publish was missed is still shipped by hand, against the tag:

```bash
gh workflow run ci.yml --ref v1.2.3 -f publish_to_nuget=true
```

**The residual, stated:** the action's first real execution is release day. What holds it until
then is `WorkflowWiringTests`, which pins the dispatch-only trigger, the `main`-ref condition,
the action reference and this fenced procedure — the same properties every other gate in this
repository is held to: named, condition stated, satisfiable by a documented procedure.

### Renovate

`renovate.json` extends `config:recommended` and `:semanticCommits` (so Renovate's own commits
pass the commitlint gate) and carries the `dependencies` label. Phase 4.8 added one
`packageRules` entry: patch and minor bumps are grouped into a single PR on a weekly schedule
(`before 6am on monday`); majors get no rule of their own and fall through to
`config:recommended`'s default — ungrouped, unscheduled — which is already "one PR per major,
proposed as soon as it is available". That is deliberate, not an omission: majors are where
breakage lives — `Qdrant.Client` floating to 1.18.1 overnight and deprecating `SearchAsync` is
the worked example (Phase 4.8's entry in `docs/planning/ROADMAP.md` has the full account) — so
each major earns its own PR and its own changelog read rather than riding inside a batched weekly
bump. It was validated with `renovate-config-validator` on 2026-08-03 (the original config) and
re-validated 2026-08-04 after the `packageRules` addition — both runs reported `Config validated
successfully`.

**Correction, 2026-08-08 (Phase 4.5's documentation pass): the app is enabled and opening PRs.**
This section previously read "inert until the Renovate GitHub App is enabled" — true when Phase
4.8 wrote it, false by the time this page was next read. Evidence: five `renovate/*` branches live
on the repository as of this correction (`box.v2-10.x`, `major-ml-dotnet-monorepo`,
`pinecone.client-4.x`, `wiremock.net-2.x`, `zeroalloc.mediator.generator-5.x`), and `gh pr list`
shows Renovate PRs opening since 2026-08-05, several already merged — including a major-version
bump (`zeroalloc.valueobjects` to v2, PR #54, merged into `main`). Enabling the app is still the
repository owner's action, taken in a browser, with no CLI or API equivalent to fence — that half
of this section stands unchanged; only the "unexercised" claim was stale.

**Two claims, and Phase 4.8 recorded them separately rather than letting one imply the other —
both now demonstrated.** *Dependency pinning is delivered and provable*: the phase's nuspec diff
came back empty over 156 external dependency lines, so no published floor moved. *Upgrade
automation is configured and exercised*: the app has opened and merged real PRs against this
repository, both patch/minor batches and standalone majors, matching the `packageRules` shape
Phase 4.8 configured.

## Running the tiers locally

```bash
# fast tier — no Docker, no secrets
dotnet build Rag.NET.slnx
dotnet test tests/Rag.NET.Tests/Rag.NET.Tests.csproj --no-build

# Docker tier — needs a running Docker daemon
dotnet test tests/Rag.NET.VectorStores.Qdrant.Tests/Rag.NET.VectorStores.Qdrant.Tests.csproj --no-build
```

The explicit `dotnet build` before any `--no-build` run is load-bearing rather than an optimisation:
`Directory.Build.props` documents an SDK regression under which `dotnet test` from a completely empty
`obj/` still requires a build first, and a CI checkout is empty every single run.

Warnings are errors across the whole solution (`Directory.Build.props`), so CI needs no extra
strictness flag — a warning fails the build wherever it is built.

### Narrowing a run: `--filter` is refused everywhere

**`--filter` no longer works with `dotnet test` anywhere in this repository.** It is **refused with
`error RAGNET0001`** rather than silently ignored, on every test project.

Since phase 6.2.41, `tests/Directory.Build.props` sets `TestingPlatformDotnetTestSupport` for every
test project, so Microsoft.Testing.Platform is the runner throughout. Before that it was one project,
and this section described the exception; the exception is now the rule.
`--filter` sets the MSBuild property `VSTestTestCaseFilter`, which MTP does not apply: it raises the
warning `MTP0001` and then **runs every test in the assembly**. Measured 2026-09-10 — a filter naming
one class ran **267** tests, 149 of them for real. The failure mode is not an error but a long green
run whose results are attributed to the wrong test; during #495 it produced exactly that, sampling
self-query prompts while they were read as deep-research ones.

The guard lives in the repository root `Directory.Build.targets` and arms itself for any project MTP
runs. **That is why the 6.2.41 migration needed no change to it**: it was written to key on the
runner rather than on the property, and it began covering all 78 projects the moment the property
moved into the shared props file.

**Use the native xunit v3 runner instead**, which honours `-class`, `-method` and `-filter` (query
syntax):

```bash
dotnet build tests/Rag.NET.Benchmarks.Quality.IntegrationTests -c Release

./tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class Rag.NET.Benchmarks.Quality.IntegrationTests.BeirDeepResearchTests
```

#### Selecting one dataset

**One thing `--filter` could do that the native runner cannot: select a single theory data row.**
Commands in this file used to read `--filter "DisplayName~BeirRealChunkingTests&DisplayName~arguana"`
to run one BEIR dataset. Neither the simple filters nor the query filter language addresses a data
row — `-method` and `-filter` both select the *theory* and run **all** of its rows. Verified
2026-09-12.

For BEIR that is a real cost difference, so the converted commands in this file say so inline rather
than quietly running every dataset.

**Corrected 2026-09-13.** This section previously said there was no environment variable that
narrowed the dataset either, and then listed the one that does. **`RAGNET_BEIR_LONG_RUNS` takes a
comma-separated list of dataset names** — `1` or `true` opts every dataset in, `0` or `false` opts
out, and anything else is read as dataset names, *throwing* on a name the suite does not know rather
than falling back to "everything" and turning a typo into the most expensive run available. See
`BeirRunBudget.IsOptedInFor`.

So the cost *is* narrowable for every cell the budget gates: a row for a dataset you did not select
skips, and the run pays for the one you asked for.

```bash
RAGNET_BEIR_LONG_RUNS=arguana   tests/Rag.NET.Benchmarks.Quality.IntegrationTests/bin/Release/net11.0/Rag.NET.Benchmarks.Quality.IntegrationTests.exe   -class "*BeirRealChunkingTests"
```

**The filter-level limitation above is unchanged and still true**: no filter selects a theory data
row, so the theory still *runs* and its other rows still appear — they skip rather than work. What
was wrong was only the claim about environment variables, and the error came from enumerating the
three names without reading what the second one does with its value.

**It is worth preferring for a second reason:** it prints per-test output and the **skip reason** for
skipped tests, which `dotnet test` suppresses. On this project, where almost everything is gated
behind `RAGNET_*` environment variables, the skip reason is usually the thing you actually needed to
read — it names the variable to set.
