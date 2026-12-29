---
id: ingestion
title: Ingestion
sidebar_position: 2
---

# Ingestion

Ingestion is the process of taking a raw document, converting it to searchable text, splitting it into chunks, generating embeddings, and writing everything to the vector store. Understanding each sub-stage helps you choose the right parser, configure metadata correctly, and track progress in production.

## The four stages

`IngestAsync` progresses through four sequential stages. If you pass an `IProgress<IngestionProgress>`, a callback fires at the end of each stage:

```mermaid
flowchart TD
    S1["Stage 1 — Parsing<br>Document parsed into DocumentSection objects"]
    S2["Stage 2 — Chunking<br>Sections split into TextChunk objects; metadata applied"]
    S3["Stage 3 — Embedding<br>Batch embedding call completed"]
    S4["Stage 4 — Storing<br>Chunks written to the vector store and BM25 index"]

    S1 --> S2 --> S3 --> S4
```

| Stage | `IngestionProgressStage` value | What happened |
|-------|-------------------------------|---------------|
| 1 | `Parsing` | Document parsed into `DocumentSection` objects |
| 2 | `Chunking` | Sections split into `TextChunk` objects; metadata applied |
| 3 | `Embedding` | Batch embedding call completed |
| 4 | `Storing` | Chunks written to the vector store and BM25 index |

## `DocumentMetadata`

Every ingestion call requires a `DocumentMetadata` record:

```csharp
public sealed record DocumentMetadata
{
    public required string DocumentId { get; init; }
    public required string FileName   { get; init; }
    public string? ContentType        { get; init; }
    public IDictionary<string, MetadataValue> Tags { get; init; }
        = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
}
```

| Property | Purpose |
|----------|---------|
| `DocumentId` | Stable identifier for the document. Used to delete or overwrite all its chunks. Must be unique per document across your corpus. |
| `FileName` | Human-readable file name. Written into every chunk's `Metadata["file_name"]`. |
| `ContentType` | MIME type used for parser selection (e.g., `"application/pdf"`). Defaults to `"text/plain"` when `null`. |
| `Tags` | Arbitrary key-value pairs propagated into every chunk's `Metadata`. Use these for [metadata filtering](retrieval.md#metadata-filtering) at query time. |

```csharp
var metadata = new DocumentMetadata
{
    DocumentId  = "policy-hr-001",
    FileName    = "hr-policy.docx",
    ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    Tags = new Dictionary<string, MetadataValue>
    {
        ["category"] = "hr",
        ["version"]  = "2024-01",
    },
};
```

After ingestion, every `TextChunk.Metadata` for this document will contain:
- `"document_id"` → `"policy-hr-001"`
- `"file_name"` → `"hr-policy.docx"`
- `"category"` → `"hr"`
- `"version"` → `"2024-01"`
- Plus any heading metadata injected by the parser (see below)

### Typed metadata values

Metadata values are `MetadataValue`, a small discriminated value carrying one of four kinds — **string**, **number** (a `double`; `int`/`long` convert exactly up to 2^53), **boolean**, or **date** (`DateTimeOffset`, compared and stored by UTC instant). Implicit conversions exist *from* each carried type, so plain-string write sites keep their shape, and a number written as a number stays a number all the way into the vector store — filterable numerically, not as the text `"3"`:

```csharp
Tags = new Dictionary<string, MetadataValue>
{
    ["category"]    = "hr",              // string
    ["page_count"]  = 42,                // number
    ["confidential"] = true,             // boolean
    ["approved_at"] = DateTimeOffset.UtcNow, // date
},
```

There is deliberately **no** implicit conversion back to `string` — that would silently stringify numbers at read sites, which is exactly the bug the typed value removes. Read through `Kind` and the kind-checked accessors (`StringValue`, `NumberValue`, `BooleanValue`, `DateTimeOffsetValue`), or `ToString()` for a lossless textual form of any kind.

The typing runs the whole chain: a data-provider connector's `FileEntry.Metadata`, `DocumentMetadata.Tags`, `TextChunk.Metadata`, `SearchOptions.MetadataFilter`, and each store's persisted representation (see [Vector stores](vector-stores.md#typed-metadata)). Values stored before metadata carried types read back losslessly as string-kind values.

Chunk-level values win: `MetadataBehavior` applies document tags to chunks with `TryAdd`, so a key a chunking strategy already set is never clobbered by a document tag.

## `IngestionOptions`

```csharp
public sealed class IngestionOptions
{
    public bool Overwrite { get; set; }

    /// <summary>
    /// Maximum number of documents to ingest concurrently
    /// when using IngestFromProviderAsync. Default is 1 (sequential).
    /// </summary>
    public int MaxDegreeOfParallelism { get; init; } = 1;

    /// <summary>Chunks per embedding batch within a single document. Default 100.</summary>
    public int EmbedBatchSize { get; init; } = 100;

    /// <summary>Maximum embedding batches in flight concurrently per document. Default 2.</summary>
    public int MaxConcurrentEmbeddingBatches { get; init; } = 2;
}
```

Ingesting a `DocumentId` again replaces the document, with or without `Overwrite`. A plain re-ingest writes the new version first and then removes the chunks it no longer has, so an ingest that fails before the write keeps the old version. A write that fails partway can leave a mix of the two in the vector store. Ingest the document again to finish it.

`Overwrite = true` deletes the old version *before* the document is parsed, so it is gone whatever happens next, also when the new version fails to parse or yields no chunks. The price is that a failed ingest leaves the document missing until you ingest it again. Use it when the old version must not stay searchable; an ordinary refresh does not need it.

```csharp
await pipeline.IngestAsync(stream, metadata,
    options: new IngestionOptions { Overwrite = true });
```

| Store | Re-ingest **without** `Overwrite` | Re-ingest **with** `Overwrite` |
|---|---|---|
| Vector store | Replaced: written first, surplus removed after | Deleted before parsing, then written |
| BM25 index and `IRagDataManager` | Replaced after the vector store write | Deleted before parsing, then written |
| GraphRAG graph and graph chunks | Replaced when the new version is written | Deleted before parsing, then written |
| Parent chunk store | **Partial**: upserted on `(documentId, parentChunkIndex)` | **Partial**: only `IIngestor.DeleteAsync` removes parent chunks |

**A new version without chunks keeps the old one.** An emptied file, or a scanned PDF without OCR, parses and yields nothing; a behaviour of your own can also drop every chunk. A plain re-ingest then succeeds with `ChunksStored` 0, logs a warning that names the document, and leaves the old version searchable everywhere. Ingest it with `Overwrite`, or call `DeleteAsync`, to remove it.

**On a vector store written outside this library** that cannot delete a range of chunk indices, or that holds sparse vectors it can neither clear nor replace, a plain re-ingest deletes the document's chunks just before it writes the new ones, and a write that fails there leaves the document missing. A store that can at least delete from a chunk index up still writes first when the new chunks run from 0 without a gap and it has no sparse vectors to clear. See [Replacing a document without a gap](vector-stores.md#replacing-a-document-without-a-gap).

**Before this release a plain re-ingest left surplus chunks behind** in the vector store: a 9-chunk document re-ingested as 5 chunks kept chunks 5 to 8 searchable (#1368). Ingest such a document once more to remove them.

> BM25 scores changed when re-ingest became a replace there. A corpus that had been re-ingested carried inflated term statistics from duplicated postings; they are gone, so keyword and hybrid scores move. Re-baseline any score thresholds tuned against the old behaviour. See [Re-ingest semantics](data-providers.md#re-ingest-semantics).

`MaxDegreeOfParallelism` controls how many documents `IngestFromProviderAsync` processes concurrently. The default `1` preserves the previous sequential behaviour. Increase it when your vector store and embedding service can handle concurrent requests:

```csharp
var result = await pipeline.IngestFromProviderAsync(provider, "my-corpus",
    options: new IngestionOptions { MaxDegreeOfParallelism = 4 },
    hashStore: hashStore);
```

A value of `4` is a reasonable starting point for most cloud embedding APIs. The optimal value depends on your embedding service's rate limits and your vector store's connection pool size.

### Chunk-batch embedding

Within a single document, chunks that need embedding are sliced into batches of `EmbedBatchSize` (default 100) and the batches are embedded concurrently, bounded by `MaxConcurrentEmbeddingBatches` (default 2). A document with at most `EmbedBatchSize` pending chunks is embedded in one generator call, exactly as before — batching only kicks in for larger documents. Chunk order and precomputed embeddings are always preserved; results are reassembled by original chunk index. Tune `EmbedBatchSize` to your embedding API's maximum inputs per request, and raise `MaxConcurrentEmbeddingBatches` when the service tolerates more parallel requests. Both values must be greater than zero. Note that `MaxDegreeOfParallelism` (documents) and `MaxConcurrentEmbeddingBatches` (batches per document) multiply: with `4 × 2` you can have up to eight embedding requests in flight. This changed the default behaviour for documents with more than 100 pending chunks: previously they were embedded in a single request, now in up to 2 concurrent requests of at most 100 chunks each — operators with strict embedding-API rate limits can set `MaxConcurrentEmbeddingBatches = 1` to keep requests sequential.

> **The ingestor orders a document's ingests and deletes.** Every `PipelineIngestor` in the process shares one lock per `DocumentId`, held for the whole of an `IngestAsync` and a `DeleteAsync`. Two ingests of one document run one after the other instead of interleaving as `A.Remove → B.Remove → A.Add → B.Add`, which would reproduce the duplicate postings the replace exists to prevent. A `DeleteAsync` issued while the document is being ingested waits for that ingest, then removes everything it wrote: vectors, postings, graph data and graph chunks. Before, the delete finished early and whatever the ingest wrote afterwards stayed searchable. A delete can therefore take as long as one ingest of the document, and its cancellation token cancels the wait.
>
> The lock decides that two ingests do not overlap, not which one goes last: when two versions of a document arrive at once, either may end up stored. It also stops at the process: separate processes writing one document, such as competing consumers on several hosts, are not ordered against each other. Order them at the application layer. For ingests, the Service Bus trigger's [sessions](data-providers.md#sessions-ordering-and-the-single-writer-caveat) give per-document FIFO while a host holds the session; they do not order a `DeleteAsync` called from another host, which needs ordering in the application.

## Parsers

Parsers implement `IDocumentParser`. The pipeline selects the first registered parser whose `CanParse(contentType)` returns `true`.

### Built-in parsers (always available in `Rag.NET` core)

| Content type | Parser | Notes |
|-------------|--------|-------|
| `text/plain` | `TextDocumentParser` | Produces a single `DocumentSection` |
| `text/markdown` | `MarkdownDocumentParser` | Heading-aware: extracts `HeadingLevel` and `Heading` per section |

### Optional parsers (separate packages)

| Content type | Package | Notes |
|-------------|---------|-------|
| `application/pdf` | `Rag.NET.Parsers.Pdf` | Table extraction (default on) + OCR for scanned pages via Tesseract or Azure Document Intelligence — see [below](#pdf-table-extraction-and-ocr) |
| `text/html` | `Rag.NET.Parsers.Html` | Heading-aware (AngleSharp) |
| `application/vnd.openxmlformats-officedocument.wordprocessingml.document` | `Rag.NET.Parsers.Office` | Word `.docx` (OpenXml) |
| `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet` | `Rag.NET.Parsers.Office` | Excel `.xlsx` (OpenXml) |
| `application/vnd.openxmlformats-officedocument.presentationml.presentation` | `Rag.NET.Parsers.Office` | PowerPoint `.pptx` (OpenXml) |
| `message/rfc822`, `application/vnd.ms-outlook` | `Rag.NET.Parsers.Email` | `.eml` and `.msg` (MimeKit); attachments are traversed and flattened |
| `application/epub+zip` | `Rag.NET.Parsers.Epub` | Chapter-aware, emits a `DocumentSection` per chapter |
| `application/zip`, `application/x-zip-compressed` | `Rag.NET.Parsers.Archive` | Container: each entry is parsed by whichever parser claims its content type, under read and entry-count budgets |
| `audio/wav`, `audio/mpeg`, `audio/flac`, `audio/mp4`, `audio/ogg` | `Rag.NET.Parsers.Audio` | Transcription via Whisper.net (local, no API key) |
| `image/tiff`, `image/heif`, `image/heic` | `Rag.NET.Parsers.AzureDocumentIntelligence` | OCR via Azure AI Document Intelligence; PDF, image, Office and HTML formats are opt-in — see [below](#azure-document-intelligence-as-a-parser) |
| `image/png`, `image/jpeg`, `image/webp`, `image/gif`, `image/bmp` | `Rag.NET.Parsers.Vision` | Description via a vision LLM — `UseImageDescription()` |
| `video/mp4`, `video/webm`, `video/quicktime`, `video/x-matroska`, `video/x-msvideo` | `Rag.NET.Parsers.Vision` | Keyframe description via FFMpeg + a vision LLM — `UseVideoDescription()` |
| `text/csv` | (core) `CsvDocumentParser` | |
| `application/json` | (core) `JsonDocumentParser` | |

Three packages register under a different name from the parser class, because one package claims
several types: `Rag.NET.Parsers.Office` is Word, Excel and PowerPoint in one (it was three packages
before the decomposition — `Rag.NET.Parsers.Word`, `.Excel` and `.PowerPoint` no longer exist), and
`Rag.NET.Parsers.Vision` carries both the image and the video parser.

Register additional parsers via `AddParser<T>()` or by calling the package-specific extension method:

```csharp
services.AddRagNet(rag => rag
    .AddPdfParser()
    .AddHtmlParser()
    // All three live in Rag.NET.Parsers.Office — one package, three registrations.
    .AddWordParser()
    .AddExcelParser()
    .AddPowerPointParser()
    .AddEmailParser()
    .AddEpubParser()
    .AddArchiveParser()
    .AddAudioParser());
```

The two vision parsers are registered by the feature call rather than an `Add…Parser()` method,
because each needs a chat client to describe with:

```csharp
services.AddRagNet(rag => rag
    .UseImageDescription(o => o.ChatClient = visionChatClient)
    .UseVideoDescription(o => o.ChatClient = visionChatClient));
```

Both sanitise the model's output before it reaches a chunk (`SanitiseOutput`, on by default): a
described image is untrusted text arriving from outside the corpus, and the
[security guide](security.md) covers why that matters.

Some parsers take options. `AddHtmlParser` accepts a callback for how links are handled — by
default a link's URL is appended to its text, which for site-internal paths is noise in the
embedding:

```csharp
services.AddRagNet(rag => rag
    .AddHtmlParser(o => o.HrefHandling = HtmlHrefHandling.MakeAbsolute));
```

`Remove` drops the URL and keeps the link text; `MakeAbsolute` resolves it against the page's
`<base href>`, failing that the document's `url` tag — which every web data provider here sets —
and failing that `HtmlParserOptions.BaseUri`. With no base available the URL is left as it is
rather than resolved against a guess.

To register your own parser implementation directly:

```csharp
services.AddRagNet(rag => rag
    .AddParser<MyXmlParser>());
```

### Content-type ownership and the claim model

Two parsers can end up claiming the same content type — a package you added and a built-in, or two
packages you added deliberately. `AddRagNet` detects that **before anything is resolved**: a
registration that declares a `ParserClaim` for a content type another declared claimant already
holds is an `InvalidOperationException` at startup, naming both parsers, both registration calls,
and (when one exists) a way out — never silent content loss at ingestion time.

**Not every parser declares a claim, and that is by design, not a gap.** `CanParse` is a predicate,
not an enumeration — nothing can discover what an arbitrary parser accepts without probing it
against a guessed list of content types, which is worse than an undetected collision. A parser can
opt in to being seen by implementing `IDeclaresContentTypes` alongside `IDocumentParser`:

```csharp
public sealed class MyXmlParser : IDocumentParser, IDeclaresContentTypes
{
    public static IReadOnlyCollection<string> ContentTypes { get; } =
        ["application/xml", "text/xml"];

    public bool CanParse(string contentType) =>
        ContentTypes.Contains(contentType, StringComparer.OrdinalIgnoreCase);

    // ParseAsync(...) as usual
}
```

When `TParser` implements `IDeclaresContentTypes`, `AddParser<TParser>()` declares one
`ParserClaim` per reported type automatically. A parser that implements only `IDocumentParser` —
most of the parsers this library ships, and any custom parser that does not opt in — declares
nothing and stays invisible to the guard, exactly as before this interface existed; nothing about
it needs to change to keep working.

**A deliberate override is expressed with `AddParser<TParser>(replaces:, replacesTypeNames:)`,**
which is different from silencing the conflict — it **removes** the replaced parser's
`IDocumentParser` registration and its claim together:

```csharp
services.AddRagNet(rag => rag
    .AddParser<MyCsvParser>(replaces: typeof(CsvDocumentParser)));
```

Removal, not just silencing, is load-bearing: parser selection takes the *first* registered parser
whose `CanParse` matches, and built-in parsers register before your `configure` delegate runs. An
override that only suppressed the conflict check would still lose selection to the parser it was
supposed to replace. `replaces` matches by full type name, so replacing a parser you cannot
reference at compile time — one from an optional package that may not even be installed — use
`replacesTypeNames` instead:

```csharp
services.AddRagNet(rag => rag
    .AddParser<MyExcelParser>(replacesTypeNames: ["Rag.NET.Parsers.Excel.ExcelDocumentParser"]));
```

A name (or type) that matches neither a registration nor a claim removes nothing and is **not**
an error — replacing a parser from a package you never installed is a no-op, which is exactly what
an optional dependency needs. `Rag.NET.Chunking.Templates`'s `UseQAPairsChunking()` uses this to
declare `QAPairsDocumentParser` as a deliberate override of core's `CsvDocumentParser` and, when
`Rag.NET.Parsers.Office` is installed, its `ExcelDocumentParser` — see [domain-specific chunking
templates](chunking.md#domain-specific-templates-ragnetchunkingtemplates) for the resulting
behaviour change.

**A parser registered by factory lambda is reachable only if it was registered to be.** A plain
`services.AddSingleton<IDocumentParser>(sp => new MyParser(...))` leaves
`ServiceDescriptor.ImplementationType` `null`, so `replaces` has nothing to match. If the parser
declares claims, naming it in `replaces` or `replacesTypeNames` throws `InvalidOperationException`
rather than doing nothing silently; a name that matches nothing at all is still a no-op. All
replaced names are validated before any is removed. Every parser Rag.NET itself registers is
reachable: the built-in `TextDocumentParser` and `MarkdownDocumentParser` are registered by type,
and the packages that build their parser from a factory (`Rag.NET.Parsers.Vision`, `.Email`,
`.Archive`, `.AzureDocumentIntelligence`, and `.Pdf` with its configuring overload) register
through `AddParserFactory`, so replacing any of them works.

**For package authors: `AddParserFactory<TParser>`.** A parser whose construction needs the
container belongs behind `AddParserFactory<TParser>(factory, replaces:, replacesTypeNames:)`, an
extension on `IRagBuilder`. It registers the singleton `IDocumentParser` and a `ParserRegistration`
marker recording `TParser`'s full name, which is what lets a later `replaces:` find and remove it.
`TParser` must therefore be the concrete type the factory returns, the same type your claims name;
an interface or abstract `TParser` is rejected with `ArgumentException`. The marker covers only
`AddParserFactory` registrations: a parser registered by type or as an instance is matched
directly, with no marker. It declares no `ParserClaim`s. A generic helper cannot know the label
users see, such as `AddPdfParser(configure)`, and declaring claims would duplicate the ones your
package already declares. Keep declaring them yourself:

```csharp
rag.AddParserFactory(sp => new MyXmlParser(sp.GetRequiredService<TimeProvider>()));
rag.Services.AddSingleton(ParserClaim.For<MyXmlParser>("application/xml", "AddMyXmlParser()"));
```

### PDF: table extraction and OCR

The PDF parser accepts `PdfParserOptions` via a configuring overload:

```csharp
services.AddRagNet(rag => rag
    .AddPdfParser(options =>
    {
        options.ExtractTables = true;    // default
        options.MinTableRows = 3;        // default
        options.MinTableColumns = 2;     // default
        options.OcrMinCharacters = 50;   // default; the OCR trigger, shared by both engines
        options.MaxOcrPages = 200;       // default; document-level (paid) OCR engines only
        options.UseOcrFallback = false;  // default; the Tesseract switch, requires <EnableOcr>true</EnableOcr>
        options.TessDataPath = "./tessdata"; // default; Tesseract only
        options.OcrLanguage = "eng";     // default; Tesseract only
    }));
```

#### Table extraction

Table extraction is **on by default**. A pure-geometry heuristic clusters each page's words
into rows by baseline Y-bands and detects column gutters — word-free X-intervals that persist
across at least `MinTableRows` vertically adjacent rows. Each detected table is emitted as a
pipe-delimited Markdown table in its own `DocumentSection` with `Heading = "table"` and
`PageNumber` set; the page's remaining prose is emitted as separate sections interleaved in
document order (above → table → below).

Two behavioral notes versus the pre-table parser:

- **Reading order:** on pages *with* a detected table, prose text is reassembled from word
  geometry (sorted top-down, then left-to-right) rather than taken verbatim from
  `page.Text`, so whitespace can differ slightly. Pages without tables keep the exact
  legacy `page.Text` output.
- **Header assumption:** the first detected row is rendered as the Markdown header row.

Known limitations (the guards deliberately prefer a conservative false negative — the page
parses as prose, exactly the old behavior — over a false-positive table):

- Extraction is per page: a table spanning a page break is emitted as two tables.
- Column gutters narrower than 1.5x the median word height are not detected, so very tight
  tables degrade to prose.
- Tables whose cells average more than 4 words degrade to prose (e.g. long description
  columns).
- A 2-3-column run of 8 or more rows spanning more than half the page's rows is treated as a
  multi-column page layout (academic two-column, newsletter three-column) and stays prose,
  **unless** its cells average 2 words or fewer — dense Key/Value content is extracted even
  when it fills the page. Whole-page 2/3-column tables whose cells run longer than that are
  still missed by design.
- Any extractor failure logs a warning and the page parses as plain text (degraded, never
  broken).

#### OCR for scanned PDFs

Scanned pages are full-page images with no text layer, so PdfPig extracts little or nothing
from them. The parser can route those pages through an OCR engine, and there are **two**, with
different shapes, costs and limitations:

| | Tesseract | Azure Document Intelligence |
|---|---|---|
| Package | `Rag.NET.Parsers.Pdf` | `Rag.NET.Parsers.Pdf.AzureDocumentIntelligence` |
| Unit of work | One embedded image at a time | The whole PDF — one call per document |
| Runs | In process, local native library | Azure cloud service |
| Compile gate | `-p:EnableOcr=true`, **source builds of this repository only** — the published package compiles the engine out | **None** |
| Opt-in | `UseOcrFallback = true` | Registering the engine |
| Cost | Free | Paid, **per page of the submitted document** |
| Concurrency | Serialized (Tesseract is not thread-safe) | Unserialized — it is a network client |

Configuring **both** is a registration-time error rather than a silent precedence rule:
`UseOcrFallback = true` combined with a document-level engine throws an
`InvalidOperationException` from whichever registration call comes second.

The trigger and the output shape are the same either way. When a page's extracted text is
shorter than `OcrMinCharacters` (default 50), recognized text replaces it and is emitted as a
`DocumentSection` with `Heading = "ocr"` and `PageNumber` set; pages PdfPig read successfully
keep PdfPig's text, which is exact. Every degraded case is **lossless**: no recognized text, an
engine failure, or a skipped call logs a warning and leaves the page exactly as it would be
with no engine configured — short-but-real extracted text is never lost by enabling OCR, and
genuinely empty pages still emit nothing.

#### Tesseract: the per-image fallback

When `UseOcrFallback` is enabled and a page falls below `OcrMinCharacters`, the parser extracts
that page's embedded images (largest display area first) and runs Tesseract over each until one
yields text.

Tesseract is **off by default**, compile-gated (the same pattern as `Rag.NET.Parsers.Vision`) —
and the gate is a property of **this repository's build, not yours**. The published
`Rag.NET.Parsers.Pdf` package is compiled without the Tesseract engine, deliberately, so
consumers do not carry its native payload; setting `EnableOcr` in a consuming project has no
effect on the already-compiled package assembly. To get the per-image Tesseract path you must
build `Rag.NET.Parsers.Pdf` **from source**:

1. Build this repository (or your vendored copy of it) with `dotnet build -p:EnableOcr=true` —
   this defines `ENABLE_OCR` and pulls in the `Tesseract` package for `Rag.NET.Parsers.Pdf`,
   and reference that build instead of the NuGet package.
2. Provide a tessdata directory (e.g. download `eng.traineddata` from
   [tessdata](https://github.com/tesseract-ocr/tessdata)) and point `TessDataPath` at it.
3. Set `OcrLanguage` to the language code matching your traineddata (default `eng`).
4. Set `UseOcrFallback = true`.

Enabling `UseOcrFallback` against a build without the gate — which includes the published
package, always — throws an instructive `InvalidOperationException` at parser construction that
points at Azure Document Intelligence below: misconfiguration fails fast, not at the first
scanned page. If you consume Rag.NET as packages and need OCR, Azure Document Intelligence is
the supported engine.

#### Azure Document Intelligence: the whole-document engine

```bash
dotnet add package Rag.NET.Parsers.Pdf.AzureDocumentIntelligence
```

```csharp
using Azure;
using Rag.NET.Parsers.Pdf.AzureDocumentIntelligence;

services.AddRagNet(rag => rag
    .AddPdfParser()
    .UseAzureDocumentIntelligenceOcr(
        new Uri("https://my-resource.cognitiveservices.azure.com/"),
        new AzureKeyCredential(key),
        o =>
        {
            o.ModelId = "prebuilt-read";                 // default
            o.PricePerPage = 0.0015m;                    // default — indicative only, see below
            o.PollingInterval = TimeSpan.FromSeconds(1); // default
            o.Locale = null;                             // default: let the service detect
        }));
```

The endpoint is a `Uri`; the credential is either an `AzureKeyCredential` or a
`TokenCredential` (managed identity / OAuth) — there is an overload for each.

**No `<EnableOcr>` compile gate applies**, and `UseOcrFallback` stays `false`. That gate exists
for Tesseract's native binaries and out-of-band traineddata; a managed REST client has neither,
and reusing it would force an Azure-only consumer to pull Tesseract's native payload.
Registering the engine *is* the opt-in — the parser routes sub-threshold pages through it
without any options change.

The service is called **at most once per document**, the moment the first sub-threshold page
appears — never once per page, and never at all for a PDF PdfPig reads in full. It receives the
PDF itself, rasterizes server-side, and returns every page from a single long-running
operation. `PollingInterval` governs how often that operation is polled when the service sends
no `Retry-After`. When it does send one, the longer of the two applies — so raising
`PollingInterval` throttles polling, while lowering it below what the service asks for does not
speed anything up.

Configuration is validated at **registration** (`ModelId` non-empty, `PricePerPage` and
`PollingInterval` non-negative), so a bad value throws from the `UseAzureDocumentIntelligenceOcr`
call rather than out of a DI factory during the first parse.

Service failures are not fatal: the parser logs a warning and falls back to PdfPig's own
extraction. Cancellation is not a failure and propagates.

#### What Azure OCR costs

- **Every page of the submitted document is billed, not just the pages that needed OCR.** A
  500-page PDF containing one scanned page costs 500 pages — that document is above the default
  cap, so out of the box it would be skipped and billed nothing; raise `MaxOcrPages` past 500 and
  this is what you buy. Extracting only the pages that need it would mean *writing* PDFs, a
  dependency this repo does not have.
- **`MaxOcrPages` (default 200) is what bounds that exposure.** A document with more pages than
  the cap skips OCR entirely: the parser logs a warning naming both numbers and emits PdfPig's
  text exactly as it would with no engine configured — lossless, not silent. The default is a
  tenth of Azure Document Intelligence's verified 2,000-page per-document service limit, and
  generous enough that the documents people actually ingest (reports, papers, contracts, slide
  exports) are never quietly downgraded. Raise it deliberately, with the per-page price in
  view. It has no effect on the Tesseract path, which runs locally and free.
- **`PricePerPage` defaults to `0.0015`** — the widely published pay-as-you-go rate for the
  `prebuilt-read` model (USD 1.50 per 1,000 pages) at the time of writing. **That default is
  indicative, not authoritative.** Azure pricing varies by tier, region, model and commitment,
  and changes without this library changing; set it from your own price sheet. It is used only
  to compute what is written to the cost ledger — the service bills whatever it bills.
- `prebuilt-read` is the default model because the parser wants page text; the richer prebuilt
  models cost more per page for structure this package deliberately discards.

#### Memory: budget for roughly twice the document

Two costs that compound, both specific to the document-level path:

- **Registering a document engine turns the parser from streaming into whole-file-resident.**
  PdfPig consumes its stream lazily throughout `GetPages()`, so the PDF is buffered in full up
  front to give PdfPig and the engine each their own view of it. This happens for **every** PDF
  on that path, not only the ones that turn out to need OCR — you cannot know which those are
  before parsing. Large files land on the large object heap, multiplied by however many
  documents ingest in parallel.
- **During an OCR call the PDF is buffered a second time**, because the SDK's
  `AnalyzeDocumentOptions` accepts `BinaryData` rather than a `Stream`. Peak resident bytes are
  therefore roughly **2× the document size** per concurrent OCR call. That is forced by the
  SDK's surface, not a defect here.

Size the host accordingly, or keep the engine off the parser that handles your largest inputs.

#### OCR spend, the cost ledger and your budget

When an `ICostLedger` is registered, the Azure engine records each OCR call to it as a
`CostKind.Ocr` entry carrying `Pages` and **zero tokens** — no token count is fabricated for an
API that never reports one. `Cost` is billed pages × `PricePerPage`, computed by the engine
because the ledger prices nothing itself. With no ledger registered, recording is a silent
no-op rather than an error, and a ledger *write* failure is logged and swallowed: the OCR result
was already paid for.

Two consequences to know before enabling it:

- **OCR spend counts toward the same budget window `UseCostBudgeting` enforces for chat and
  embedding calls**, so enabling OCR can cause *those* gates to trip. See
  [cost budgeting](resilience.md#cost-budgeting).
- **OCR emits no `ragnet.llm.cost` / `ragnet.llm.tokens` telemetry.** The type that publishes
  those meters (`CostAccounting`) is internal to `Rag.NET` and unreachable from the Azure
  package. Dashboards built on those meters therefore **under-report total spend by exactly the
  OCR portion** — query the ledger for the complete picture. This is a known limitation, not an
  oversight.

#### OCR limitations, by engine

**Tesseract only** — none of these applies to the Azure path:

- Only **embedded images** are OCR-ed. Vector-only scanned pages (no embedded images) cannot be
  OCR-ed without a PDF rasterizer and degrade to the plain-text path with a warning. Azure
  rasterizes server-side, so vector-only pages are recognized normally.
- CCITT G4 / JBIG2-compressed scans (common in real scanned PDFs) may not decode via PdfPig's
  PNG re-encoding, and their raw streams are not loadable by Leptonica — such pages also
  degrade to the plain-text path. Azure receives the PDF itself, so its own decoders apply.
- Tesseract engines are not thread-safe: the parser serializes OCR calls, so scanned-page
  throughput does not scale with parallel document ingestion. The document path takes no such
  lock.

**Azure Document Intelligence only:**

- It is a **paid** API reached from an automatic fallback, billed per submitted page — see
  [what Azure OCR costs](#what-azure-ocr-costs) and `MaxOcrPages`.
- Whole-file buffering, twice over during a call — see
  [memory](#memory-budget-for-roughly-twice-the-document).
- Recorded spend reaches the budget window but not the `ragnet.llm.*` meters — see
  [OCR spend](#ocr-spend-the-cost-ledger-and-your-budget).
- Only **text** is used. Tables, key/value pairs and selection marks the service returns are
  discarded; the PDF parser has its own table extractor, and merging two table sources is a
  separate question.

**Both engines:**

- OCR replaces only pages below `OcrMinCharacters`; a page whose extracted text clears the
  threshold keeps PdfPig's text, which is exact. On the Azure path that page is still submitted
  and still billed — the whole document goes in one call — but its recognized text is discarded.

### Azure Document Intelligence as a parser

`Rag.NET.Parsers.AzureDocumentIntelligence` is a parser in its own right: it sends a whole
document to an Azure AI Document Intelligence model and turns the result into sections. It is
not the PDF OCR engine above, and installing one does not register the other.

```bash
dotnet add package Rag.NET.Parsers.AzureDocumentIntelligence
```

```csharp
using Azure;
using Rag.NET.Parsers.AzureDocumentIntelligence;

Uri endpoint = new("https://example.cognitiveservices.azure.com/");
var credential = new AzureKeyCredential("<key>");

services.AddRagNet(rag => rag
    .AddAzureDocumentIntelligenceParser(endpoint, credential));
```

The credential is either an `AzureKeyCredential` or a `TokenCredential` (managed identity /
OAuth); there is an overload for each. The package does not depend on `Rag.NET.Parsers.Pdf`, so
it brings in no PDF library.

#### What it claims by default

**TIFF and HEIF only**: `image/tiff`, `image/heif` and `image/heic`. Those are the formats no
other Rag.NET parser reads. `.tif`, `.tiff`, `.heif` and `.heic` files resolve to those content
types, so a scan from any data provider reaches this parser. Without it, they are warned about
and skipped like any other unclaimed binary type.

Every other format is an opt-in on `Formats`, because a local parser already reads it for free:

```csharp
services.AddRagNet(rag => rag
    .AddAzureDocumentIntelligenceParser(endpoint, credential, o =>
    {
        o.Formats |= AzureDocumentIntelligenceFormats.Office;  // Word, Excel and PowerPoint
        o.Analyzer.ModelId = "prebuilt-read";                  // default
        o.Analyzer.PricePerPage = 0.0015m;                     // default; indicative only
        o.MaxBytes = 500_000_000;                              // default
    }));
```

#### What Azure returns, and what it costs, per format

From Microsoft's Read model page for v4.0, API version `2024-11-30`:

| Format | `Formats` flag | Azure returns | Billed per | Rag.NET without Azure |
|---|---|---|---|---|
| TIFF | `Tiff` (default) | OCR text, one page per frame | frame | nothing |
| HEIF / HEIC | `Heif` (default) | OCR text | image | nothing |
| PDF | `Pdf` | OCR text, lines, paragraphs | page | `AddPdfParser`, plus the PDF OCR engine for scanned pages |
| PNG, JPEG, BMP | `Images` | OCR text | image | `UseImageDescription`: a vision LLM's description, optionally Tesseract first |
| DOCX | `Word` | the embedded text as is; images ignored; no lines | 3,000 characters | `AddWordParser`, locally, free |
| XLSX | `Excel` | the same | worksheet | `AddExcelParser`, locally, free |
| PPTX | `PowerPoint` | the same | slide | `AddPowerPointParser`, locally, free |
| HTML | `Html` | the same | 3,000 characters | `AddHtmlParser`, locally, free |

**For Office and HTML, Azure adds cost, not text.** It extracts the same embedded text the local
parsers do and ignores embedded images. The only reason to route them here is one pipeline for
every format. **Word and HTML are billed per 3,000 characters, Excel per worksheet and PowerPoint
per slide**, so their cost depends on the amount of text, sheets or slides and cannot be known, or
capped by a page count, before the call.

#### Opting in to a format another parser claims

Every claimed content type is declared to `AddRagNet`'s claim check. Enabling a format that
another registered parser also claims is an `InvalidOperationException` at startup naming both
parsers: `Word` alongside `AddWordParser()`, `Pdf` alongside `AddPdfParser()`, `Html` alongside
`AddHtmlParser()` or `Images` alongside `UseImageDescription()`. Nothing is resolved first and no
parser silently wins. Choose one parser per format; see
[the claim model](#content-type-ownership-and-the-claim-model). The default TIFF and HEIF claims
conflict with nothing this library ships.

An empty `Formats` is a registration error, not a parser that claims nothing.

#### Replacing the default formats

`Formats` starts as TIFF and HEIF. `|=` adds to that; `=` replaces it, which is how you drop TIFF
and HEIF when you want Azure for something else only:

```csharp
services.AddRagNet(rag => rag
    .AddAzureDocumentIntelligenceParser(endpoint, credential, o =>
    {
        o.Formats = AzureDocumentIntelligenceFormats.Word;  // Word only: TIFF and HEIF are dropped
    }));
```

#### Taking a format over from another parser

There are two routes. The first is to remove the other parser's `Add...Parser()` call, so Azure is
the only claimant. The second is to keep that call and set `ReplaceExistingParsers`, which removes
the parsers that already claim the formats Azure takes:

```csharp
services.AddRagNet(rag => rag
    .AddWordParser()                                              // registered first
    .AddAzureDocumentIntelligenceParser(endpoint, credential, o =>
    {
        o.Formats = AzureDocumentIntelligenceFormats.Word;
        o.ReplaceExistingParsers = true;                          // Azure now reads .docx
    }));
```

- **Register Azure last.** Only parsers registered before the Azure call are replaced. A parser
  registered after it still conflicts with Azure's claims at `AddRagNet`, as it does without the
  option.
- **Only declared claims are found.** The option looks at the `ParserClaim`s already declared for
  the content types `Formats` enables, compared case-insensitively. A parser registered without
  claims is invisible to it, as it is to the conflict check.
- **Partial overlap throws.** Replacing removes a whole parser. If a parser Azure would replace
  also claims content types outside `Formats`, registration throws `InvalidOperationException`,
  naming every such parser with its leftover types sorted, and adds nothing. Removing the parser
  anyway would leave those types with no reader.
- **Images with `UseImageDescription()` always throws.** The vision parser also claims
  `image/gif` and `image/webp`, and Azure never emits those: `Images` covers PNG, JPEG and BMP
  only. No setting of `Formats` changes that, so there is no way to take PNG, JPEG or BMP over from
  the vision parser. Keep the vision parser for images, or drop `UseImageDescription()`.
- **Bundled services stay registered.** Only the parser is removed. For example the chunking
  strategy that `UseImageDescription()` registers remains in the container.
- **The override is recorded.** When exactly one parser is replaced, the claims Azure declares
  carry its type name in `ReplacesParserTypeName`.

#### Sections

- **One section per page**, with `PageNumber` set, built from the result's paragraphs joined by a
  blank line. A paragraph that crosses a page break appears once, on the page it starts on.
- **Office and HTML pages come from Azure's page units.** Their paragraphs carry no position on a
  page, so each is placed on the page whose content range holds the paragraph's start, and
  groups with that page like any other. For Word and HTML a page is a run of about 3,000
  characters, for Excel a worksheet and for PowerPoint a slide. A paragraph no page holds, or any
  paragraph in a result without page ranges, comes out as its own section without a
  `PageNumber`, in document order, after the paged sections.
- **Headings come only from a layout model.** `prebuilt-read`, the default, assigns no paragraph
  roles, so it yields no headings. With `o.Analyzer.ModelId = "prebuilt-layout"`, title and
  section-heading paragraphs set `Heading` and `HeadingLevel` (1 and 2) from the section that
  starts with them until the next heading. A heading partway down a page applies from the next
  section, the next page, onwards. Page headers, footers and page numbers are dropped. Tables,
  key-value pairs and selection marks are not mapped.

#### Limits and spend

- **`MaxBytes` defaults to 500,000,000 bytes**, Azure's documented 500 MB limit on the S0 tier.
  It is checked before anything is sent: a larger document throws
  `AzureDocumentIntelligenceException` naming the file and the cap, and no request is made. An
  empty document is refused the same way. Values above `Array.MaxLength` are rejected at
  registration, because the document is buffered in one array.
- **Budget roughly 2.5 to 3.5 times the document in memory per concurrent parse.** The SDK takes
  the document as one in-memory buffer, not a stream. A stream without a length is buffered in
  an array that grows by doubling, so it can hold up to twice the document, and the SDK then
  posts the document base64-encoded inside a JSON body, about 1.33 times the document again.
  `MaxBytes` caps the document, not this multiple of it.
- **Spend is recorded, not capped.** When an `ICostLedger` is registered, each call is recorded
  as a `CostKind.Ocr` entry with the analyzed page count and that count × `PricePerPage`, as the
  PDF OCR engine does. That spend counts toward the [cost budgeting](resilience.md#cost-budgeting)
  window, but the parser checks no budget before submitting a document. `MaxBytes` is the only
  limit applied in advance.
- **`PricePerPage` defaults to `0.0015`** (USD 1.50 per 1,000 pages for `prebuilt-read`), which is
  indicative only; set it from your own price sheet. It only prices the ledger entry.
- **Failures throw.** There is no local text to fall back to, so a service failure (throttling,
  authentication, unsupported content) throws `AzureDocumentIntelligenceException`, naming the
  file and wrapping the SDK's exception. Cancellation propagates unwrapped.

#### The PDF OCR package is unchanged

`Rag.NET.Parsers.Pdf.AzureDocumentIntelligence` keeps its id, API and behaviour. It serves a
different purpose: it is an OCR engine for `AddPdfParser()`, called only for PDFs with pages
below `OcrMinCharacters`, and the PDF parser keeps PdfPig's text for every other page. It now
depends on this package, whose analyzer makes its service call, but it does not register the
parser. To read scanned PDFs, use the OCR engine; to read TIFF and HEIF scans, or to send whole
documents of other formats to Azure, use this parser.

## `DocumentSection`

Parsers produce a stream of `DocumentSection` records:

```csharp
public sealed record DocumentSection
{
    public required string Text        { get; init; }
    public required string DocumentId  { get; init; }
    public int? HeadingLevel           { get; init; }  // 1–6 (H1–H6), null if no heading
    public string? Heading             { get; init; }  // heading text, null if no heading
    public int? PageNumber             { get; init; }  // null for non-paginated formats
    public int SectionIndex            { get; init; }
}
```

### Heading-aware metadata

When `HeadingLevel` and `Heading` are set (by the Markdown or HTML parser), the pipeline automatically builds a breadcrumb trail and writes three entries into every `TextChunk.Metadata` produced from that section:

| Key | Example value |
|-----|--------------|
| `heading` | `"Section 2"` |
| `heading_level` | `"2"` |
| `heading_breadcrumb` | `"Chapter 1 > Section 2"` |

The breadcrumb is built by concatenating all ancestor headings in order, separated by ` > `. A new heading at level N resets all headings at levels N+1 through 6.

These metadata keys can be used for [metadata filtering](retrieval.md#metadata-filtering).

### Page attribution

When `PageNumber` is set (the PDF parser reads it from PdfPig's page number on every path —
plain text, per-page OCR fallback, and document-level OCR — and the PowerPoint parser sets it
to the slide number), every chunking strategy copies it onto the chunks it produces as the
reserved `page` / `page_end` metadata pair, written as **numbers**, so a retrieved chunk can be
cited back to its source page and filtered numerically:

- A chunk that sits entirely on page 3 has `page: 3, page_end: 3` — the keys are always
  written together, so consumers can render a range without probing for a missing half.
- A chunk merged from sections spanning pages 3–4 (hierarchical merging, semantic
  document-level grouping, proposition passages) has `page: 3, page_end: 4` — the min/max of
  the contributing sections' page numbers.
- A merged run that mixes paginated and unpaginated sections keeps the pages that are present:
  a chunk touching page 3 and an unpaginated section is still findable on page 3.
- Both keys are **absent** (not null-valued) for non-paginated formats (Markdown, HTML, plain
  text, …) and for chunks whose origin page is unknowable (LLM-rewritten resume fields; video
  "pages" are scene timestamps and stay in `timestamp_seconds`).

`page` and `page_end` are [reserved metadata keys](data-providers.md#the-convention): the
framework writes them, and a connector emitting either from entry metadata is rejected with
`ReservedMetadataKeyException`. Chunks stored before the keys existed read back without them
until re-ingested.

## Progress reporting

Pass any `IProgress<IngestionProgress>` to receive stage-completion callbacks:

```csharp
public sealed record IngestionProgress
{
    public required IngestionProgressStage Stage { get; init; }
    public required string DocumentId            { get; init; }
    public int? Current                          { get; init; }
    public int? Total                            { get; init; }
    public required string Message               { get; init; }
}
```

```csharp
var progress = new Progress<IngestionProgress>(p =>
    Console.WriteLine($"[{p.Stage}] {p.Message} ({p.Current}/{p.Total})"));

using var stream = File.OpenRead("report.pdf");
var result = await pipeline.IngestAsync(stream, metadata, progress: progress);
```

Example output:

```
[Parsing] Parsing complete (/)
[Chunking] Chunked into 42 chunks (42/42)
[Embedding] Generated 42 embeddings (42/42)
[Storing] Stored 42 chunks (42/42)
```

`Current` and `Total` are `null` for the `Parsing` stage because the total section count is not known until parsing completes.

## Ingestion return value

```csharp
public sealed record IngestionResult
{
    public required string DocumentId  { get; init; }
    public required int ChunksStored   { get; init; }
}
```

`ChunksStored` can be 0 if the document parsed to no content (empty file or all-whitespace input). The pipeline short-circuits before the embedding call in that case.

## Performance notes

See [benchmarks](../reference/benchmarks.md) for detailed measurements. Key takeaways:

- Parsing and chunking of a 50 KB document completes in under 400 µs (mocked embedder).
- Real ingestion time is dominated by the embedding API call, typically 50–500 ms per batch.
- Use a stable `DocumentId` for incremental refreshes, so each ingest replaces the previous version.

## Data providers

For batch ingestion from a directory, website, or GitHub repository, use `IngestFromProviderAsync` instead of calling `IngestAsync` in a loop. It handles ETag/hash deduplication, optional cleanup, and — via `IngestionOptions.MaxDegreeOfParallelism` — parallel processing of multiple documents.

### `LocalFilesDataProvider`

```csharp
var provider = new LocalFilesDataProvider("/data/docs", new LocalFilesOptions
{
    Extensions   = [".pdf", ".docx", ".md"],
    SearchOption = SearchOption.AllDirectories,
    Filter       = path => !path.Contains(".git"),
});

var result = await pipeline.IngestFromProviderAsync(provider, "my-corpus",
    hashStore: sp.GetRequiredService<IContentHashStore>(),
    cleanupMode: CleanupMode.Full);

Console.WriteLine($"Ingested: {result.IngestedCount}, Skipped: {result.SkippedCount}, Failed: {result.FailedCount}, Deleted: {result.DeletedCount}");

// The counts are derived from lists, so you can name the files rather than just tally them:
foreach (var entry in result.Failed)
    Console.WriteLine($"  failed: {entry.FileName} ({entry.Id.Value})");
```

### `SitemapDataProvider`

```csharp
var provider = new SitemapDataProvider("https://docs.example.com/sitemap.xml", httpClient);
await pipeline.IngestFromProviderAsync(provider, "docs-site", hashStore: hashStore);
```

### `RssDataProvider`

```csharp
var provider = new RssDataProvider("https://example.com/feed.rss", httpClient);
await pipeline.IngestFromProviderAsync(provider, "blog-feed", hashStore: hashStore);
```

Supports RSS 2.0 and Atom feeds. `Id` is the `<guid>` or `<link>` element; `ETag` is `<pubDate>` / `<updated>` — so unchanged posts are automatically skipped on subsequent runs.

### `WebCrawlerDataProvider`

```csharp
var provider = new WebCrawlerDataProvider("https://docs.example.com", httpClient, new WebCrawlerOptions
{
    MaxDepth = 3,
    MaxPages = 500,
    SameDomain = true,
    RespectRobotsTxt = true,
});
await pipeline.IngestFromProviderAsync(provider, "docs-site", hashStore: hashStore);
```

### `GitHubDataProvider`

```csharp
var provider = new GitHubDataProvider("my-org", "my-repo", githubClient, new GitHubDataProviderOptions
{
    Branch                = "main",
    Extensions            = [".md", ".cs"],
    Filter                = path => !path.StartsWith("docs/plans/"),
    LastIngestedCommitSha = settings.LastIngestedCommitSha, // null on first run
});
await pipeline.IngestFromProviderAsync(provider, "github-repo", hashStore: hashStore);
// Save result to settings for next run: settings.LastIngestedCommitSha = latestCommitSha;
```

### Registration

```csharp
services.AddRagNet(b => b
    .UsePgVector(connectionString, vectorDimensions: 1536)
    .UseContentHashRecordManager("ragnet-hashes.db"));
```

## Event-driven ingestion

Ingestion can also be push-based. Three triggers ship:

- an HMAC-verified **webhook** endpoint (`Rag.NET.Api`), which enqueues onto the bounded in-memory job queue drained by the `UseEventDrivenIngestion` `BackgroundService` processor;
- a background **polling** trigger (`UsePollingIngestion`), which re-runs `IngestFromProviderAsync` on an interval;
- an **Azure Service Bus** trigger (`UseServiceBusIngestion`, `Rag.NET.Ingestion.AzureServiceBus`), which ingests each message end to end and settles it on the outcome — complete, abandon for redelivery, or dead-letter with a reason. It does **not** use the job queue; that is what makes it durable, and it is the only ingestion path with a dead-letter queue.

See [Event-driven ingestion in the data providers guide](data-providers.md#event-driven-ingestion) for setup, the shared payload contract, signature examples, and the [settlement table](data-providers.md#settlement).

## Embedding versioning & re-indexing

Switching embedding models invalidates every stored vector — dense similarity scores are only meaningful within one model's embedding space. `UseEmbeddingVersioning` tracks which model produced each document's vectors so you can re-embed only what is stale instead of wiping and re-ingesting the corpus.

### Model migration walkthrough

**1. Register versioning before (or at) your first ingest:**

```csharp
services.AddRagNet(b => b
    .UseEmbeddingVersioning(o => o.DatabasePath = "ragnet-versions.db"));

// Stores chunk text — enables real re-indexing (otherwise ReindexStaleAsync is report-only):
services.AddSingleton<IRagDataManager>(new SqliteDocumentStore("ragnet-data.db"));
```

After every successful store, the pipeline stamps the document with the resolved model identity and the vector dimension. The identity comes from the generator's `EmbeddingGeneratorMetadata` (`"{ProviderName}/{DefaultModelId}"`); for adapters that expose no metadata, set `o.ModelId` explicitly — without either source, stamping is disabled with a one-time warning (the identity is never guessed). `DeleteAsync` removes the stamp along with the document.

Every chunk written to the vector store then also carries that identity, as the reserved metadata key `embedding_model` (see [Which model embedded a chunk](#which-model-embedded-a-chunk)).

**2. Switch the embedding model** (new registration, new deployment — nothing else changes). Newly ingested documents are stamped with the new identity; existing documents keep their old stamp.

**3. Re-index the stale documents:**

```csharp
var result = await pipeline.ReindexStaleAsync(serviceProvider, cancellationToken: cancellationToken);
// Optionally pass IngestionOptions to tune the re-embedding batch size:
// await pipeline.ReindexStaleAsync(serviceProvider, new IngestionOptions { EmbedBatchSize = 50 }, cancellationToken);
// result.Reindexed     — re-embedded, re-stored, re-stamped
// result.ReportedStale — stale but not re-indexable (no data manager registered)
// result.Failed        — (documentId, error) pairs; the loop continued past them
// result.Unstamped     — documents with no stamp that this run left alone (needs a data manager)
```

To follow a long run, pass an `IProgress<ReindexProgress>`:

```csharp
var progress = new Progress<ReindexProgress>(p => Console.WriteLine($"{p.Done}/{p.Total} {p.DocumentId}"));
var tracked = await pipeline.ReindexStaleAsync(serviceProvider, ingestionOptions: null, progress, cancellationToken);
```

It reports before each document and once after the last, when `DocumentId` is null. `Total` counts the documents the run looks at: the stale ones and, with `IncludeUnstamped`, also those without a stamp and the current ones it checks. Without a data manager it is zero. What a package re-embeds once per run, such as RAPTOR's corpus tree, comes after the last report. A cancelled run can be started again: finished documents carry the new stamp, so it goes on with the others, and only the document it was working on is embedded again.

A document is stale when its stamped model identity differs from the current one, or when its stamped dimension differs from the current model's output dimension (learned by embedding one constant probe text — a single extra embedding call per run, only made when at least one stamp matches the current model id). Stale documents are re-embedded from the chunk text stored by the `IRagDataManager`, the new vectors replace the old ones, anything else stored under the document's id is removed (so surplus stale chunks under higher chunk indices cannot survive), and the stamp is updated. The new vectors are written first and leftovers removed after, so a failed write never leaves the store without the document. This needs a store that can delete a range of chunk indices and, if it holds sparse vectors, can clear or replace those, as every bundled store can. Otherwise the document is deleted first, except one with per-document RAPTOR summaries: those exist only in the vector store, so the run lists it in `Failed` and [leaves it as it is](raptor.md#re-indexing-after-a-model-switch). A document whose run failed can still hold old vectors: they are not comparable with the new model's queries, and a query of another width skips them or fails, until a later run finishes the document. Just before the first write the document gets an unfinished stamp, the new identity with dimension 0, and the real one at the end. A document whose run failed or was cancelled in between is therefore stale for every model: the next run re-embeds it, also when you go back to the old model first. That run needs the data manager, and on a store that deletes first the chunks that only the vector store held are gone, such as GraphRAG's in a shared store: re-ingest the document there. A failure before the first write leaves the old stamp. An `IEmbeddingVersionStore` of your own has to accept the 0. A document that an earlier release left half-written still has its old stamp: before you go back to the old model, let a run finish it, or re-ingest it (#1367). Re-embedding honours `IngestionOptions.EmbedBatchSize`. When a sparse encoder (`ISparseEmbeddingGenerator`) and a sparse-capable store are both registered, sparse vectors are regenerated from the same text; a sparse failure is logged and the dense re-index still succeeds. BM25 needs no re-index (the text is unchanged).

An overload taking explicit dependencies (`versionStore`, `embedder`, `vectorStore`, `dataManager`, options) is available for non-DI composition, mirroring `IngestFromProviderAsync`. It covers the vector store only; to re-embed the stores described below as well, use the overload that also takes `participants`.

### Which model embedded a chunk

With `UseEmbeddingVersioning` on, each chunk in the vector store carries the model identity that was active when it was stored, in `embedding_model`. It is the identity in the document's stamp, `#purpose=<profile>` included. Summaries from a separate `RaptorOptions.SummaryEmbedder` carry it too, not the summary embedder's own name, so that embedder has to be the same model. Ingestion, `ReindexStaleAsync`, the RAPTOR tree rebuilder, GraphRAG's chunk store and persistent conversation memory all write it, as the container builds them. A `RaptorTreeRebuilder`, `GraphChunkRoutingBehavior` or `PersistentConversationMemory` that you construct yourself does not. No search filters on it by default; [`SearchActiveModelOnly`](#searching-only-the-active-model) makes dense search do so.

Only the vector store's copy of a chunk has the key. The keyword index and the data manager keep the chunk without it, so a keyword hit does not carry it and a dense hit does. The key is reserved: a data provider that sets `embedding_model` itself now fails at ingest, as for every key in `ReservedMetadataKeys`, whether or not versioning is on.

**Chunks stored before this release have no `embedding_model`.** Stamp them once after upgrading, before you switch models. This embeds nothing:

```csharp
ChunkStampResult stamps = await pipeline.StampStoredChunksAsync(serviceProvider, cancellationToken: cancellationToken);
// stamps.Stamped   — chunks that got the model recorded for their document
// stamps.Unstamped — chunks that still have none
```

- It finds a document's chunks by the `document_id` in their metadata and never replaces a stamp, so you can run it again. If a call was cancelled or failed, do run it again: `IncludeUnstamped`, below, looks at a few chunks of each document and can miss one that was stamped in part.
- RAPTOR summaries, graph chunks in a shared store and remembered conversations have no `document_id`. Pass `unstampedModelId`, the full identity as the version store records it, to stamp those too. It is used only when every recorded document names that same model, or none is recorded. With two models in the store nothing says which one embedded such a chunk, so they are left alone and counted in `Unstamped`. **It also stamps the chunks of documents that have no record,** because they were ingested before versioning was on. If another model may have embedded any of those, re-ingest them before you pass it: a second call does not correct a wrong stamp.
- It trusts the recorded stamps and cannot check them against the vectors. A document whose re-index did not finish can hold vectors of both models, so its chunks are left alone and counted in `Unstamped`, and `unstampedModelId` is not used while there is one: let `ReindexStaleAsync` finish it first. A document that failed in a release before this one is not recognised; finish it before you call this. If an ingest logged "Failed to stamp the embedding version" after a model switch, re-ingest that document first: its record still names the old model. A wrong stamp is not corrected by a second call, only by storing the chunk again.
- If your own metadata already used `embedding_model`, those values stay and count as stamps, here and for `IncludeUnstamped`. Re-ingest those documents. Do not set the key yourself with `ChunkMetadataTagger` either.
- The store must support `IChunkMetadataWritable`: the in-memory, pgvector and Qdrant stores do. On any other the call throws `NotSupportedException` and changes nothing.
- Of a federated store it stamps the primary, the member that ingestion writes to. A graph chunk store of its own is not covered, and neither is RAPTOR's leaf store.

**Where the call cannot stamp a chunk, re-embed it.** With `o.IncludeUnstamped = true` and a data manager, `ReindexStaleAsync` also looks at documents whose own stamp is current. It reads the document's first chunk, its first RAPTOR summary and its first graph chunk in a shared store, and re-indexes the document when one of them has no `embedding_model`. That costs one lookup per document. Such a document gets the same unfinished stamp before the first write, so when it fails halfway the next run retries it, also one without `IncludeUnstamped`. The store must be able to read back every chunk by key, as every bundled store can; on another the run logs a warning and leaves those documents alone. The corpus RAPTOR tree and the leaves in its leaf store are re-embedded too when they name no model, once per run. Conversation memory has no re-index: an exchange keeps the vector it was stored with.

### Searching only the active model

After a switch of model, dense search compares old vectors with queries of the new model, and those scores mean nothing. Turn on `SearchActiveModelOnly` to leave those chunks out until they are re-embedded:

```csharp
services.AddRagNet(b => b.UseEmbeddingVersioning(o => o.SearchActiveModelOnly = true));
```

It is off by default in 3.x, and Rag.NET 4.0 turns it on.

**What it hides.** Dense search then returns only chunks whose `embedding_model` is the active identity. Chunks of another model and chunks without the key are left out. Before you turn it on, stamp older chunks as described [above](#which-model-embedded-a-chunk), or dense search will not find them. After a switch, dense search finds little until `ReindexStaleAsync` has worked through the documents.

**What still finds every chunk.** The keyword and learned sparse halves of a hybrid search, because the embedding model does not make their data. The exception is a store's own hybrid query, on Azure AI Search and Weaviate. It takes one filter for both halves, so there an old chunk is hidden from the keyword half too.

**A filter of your own on `embedding_model`** is combined with it. A request for another model gets no dense results.

**The identity has to resolve.** With the option on and no identity, a dense search fails and names `EmbeddingVersioningOptions.ModelId`, instead of searching without the filter. A query answered only by GraphRAG's own search is not affected.

**The store has to filter on the key:**

- Redis filters only on declared keys, and an existing index cannot gain one. Add `embedding_model` to `filterableMetadataKeys`, recreate the index and ingest again. Until then every dense search fails with a message that names the key.
- Weaviate compares the whole identity only when the class property was made for that. The store checks this, and a search fails when your own metadata made the property first. See [Weaviate](vector-stores.md#weaviate).
- pgvector can return fewer than `TopK` results when most candidates belong to another model. See [pgvector](vector-stores.md#postgresql--pgvector).

These refusals fail the search with multi-query on too. In a federation a member that refuses is skipped with a warning, as for every other error of a member.

**What it does not cover:**

- Two vector widths under one model name. The filter compares the name, so give the new configuration its own `ModelId`.
- GraphRAG's own searches and persistent conversation memory. They compare what they hold with the new model's queries, until the graph chunks are re-embedded; memory has no re-index.
- Code of yours that calls `IVectorStore.SearchAsync` itself.
- Stores of a federation that another application fills. Their chunks have no `embedding_model`, or another application's name for the model, so the option hides them. Leave it off there.

**Several hosts.** The option and the identity belong to each host, so a host that only searches needs `UseEmbeddingVersioning` with the same `ModelId` and purpose profile as the host that ingests. While some hosts still run the old model, each finds only its own model's chunks, and hosts on the old model find fewer as the re-index proceeds. Move all hosts to the new model before you re-index.

**Going back to an older release.** Releases before 3.15.0 write chunks without `embedding_model`. After you upgrade again, stamp what they wrote.

**Caches.** With the option on, the model is part of the key of both [retrieval caches](retrieval.md#search-result-caching), so results found with the old model are not returned after a switch. A list cached during the re-index keeps missing the documents that were not done yet, until it expires.

### What the log says at startup

`UseEmbeddingVersioning` registers a hosted service that runs once, in the background, when the host starts. It logs:

- a warning with the number of documents per model that is not the active one, or information when there are none;
- a warning with the number of documents whose re-index did not finish, or is still running, if there are any; they are not in the count per model;
- a warning with the number of stored chunks without `embedding_model`, if there are any and the store can count them, as every bundled store can. Of a federation it counts every member.

The documents come from the version store, so the corpus RAPTOR tree is not in the count, and neither is a document that only changed vector width. When the identity does not resolve it logs that instead, as a warning when `SearchActiveModelOnly` is on. A check that fails logs a warning and never stops the host. Weaviate, Chroma, Redis and Pinecone read every chunk's metadata to count, so on a large store that takes as long as one pass over it. A console application without a host does not run the check, and neither does a [named pipeline](architecture.md#named-pipelines).

### Stores beside the vector store

A package can keep vectors derived from your documents in a store of its own. It registers an `IReindexParticipant`, and `ReindexStaleAsync(serviceProvider)` re-embeds that store with the documents. For each stale document, under its lock, the run reads the chunks and checks the stamp, then asks every participant to read and re-embed what it holds for the document. Only then does it replace the document in the vector store and regenerate sparse vectors. A participant that keeps chunks in the document store, under the document's own id, returns them as `IReindexWrite.DocumentChunks`, and they are stored in that same replacement; anything else under the id is removed. With `ReplacesDocumentsOwnChunks` they are stored in place of the document's own chunks. Such a participant names its store as `DocumentStore`, and a run on another store fails each stale document instead of copying chunks between the two. Each participant then writes its other vectors, and the run stamps the document. The run writes `embedding_model` on the chunks it stores, `DocumentChunks` included; a participant of your own writes it on what it stores itself, from `ReindexEmbedding.ModelId`. A failure in any of these steps fails the document, and the next run retries it with every participant: until the replacement starts it keeps its old stamp, and after that it has the unfinished one. On a store that [deletes first](#embedding-versioning--re-indexing) a failed write can lose `DocumentChunks`; a participant that could not tell afterwards that they are gone should throw while it prepares, as RAPTOR does. Participants embed through the run's `ReindexEmbedding`, so their vectors are embedded as `Document`, through the purpose hook, in the same batch size as the chunks.

After the documents, each participant re-embeds data that belongs to no single document, once per run. Its ids land in the same `ReindexResult` lists as document ids. Without a data manager these are only reported, as documents are. Data without a stamp is listed in `Unstamped`; it is re-embedded only when `IncludeUnstamped` is set and a data manager is registered.

Two participants ship: RAPTOR's and GraphRAG's.

[RAPTOR](raptor.md) stores a per-document tree's summaries under the document's own id, and the data manager does not hold them. `UseRaptor` registers a participant that re-embeds their stored text, without an LLM call, and has the run store them with the document's chunks. With `StoreLeafChunks` off the run stores the summaries alone. The vector store must implement `IChunkLookup` with `SupportsLookupOfEveryChunk`, as every bundled one does; on any other store each stale document fails and is left as it is. A `Corpus` tree and the leaves it is clustered from belong to no single document, so they are re-embedded once per run, also without an LLM call. They are listed as `raptor://corpus-tree` and `raptor://corpus-leaves`. [The RAPTOR guide](raptor.md#the-corpus-tree-and-its-leaves) says when each counts as stale and what it needs.

[GraphRAG](graphrag.md): `UseGraphRag` registers `GraphChunkReembedder`, which covers:

- **Entity and relationship chunks.** They are re-embedded from their stored text whenever their document is, before its stamp, so one stamp describes both. When the graph chunk store is the document store, the run stores them together with the document's own chunks, so a store that writes first keeps the old ones when a write fails. The run must then write to the registered document store itself.
- **The community report set.** Each report chunk carries the model and dimension it was embedded with in its metadata. A set embedded with another model is re-embedded under the id it is stored under, which is the id listed in the result: `graphrag://communities/{generation}` for a set published under a generation, and `graphrag://communities` for generation 0: a set published before generations, also in a `SqliteGraphStore`, or by a graph store that keeps no version. A set published before this release has no stamp and is listed in `Unstamped`. No LLM call is made.

`GraphChunkReembedder` reads the chunks back by key, so the graph chunk store must implement `IChunkLookup` with `SupportsLookupOfEveryChunk`, as every bundled vector store does; with a store that cannot read back every chunk, each stale document fails and its graph chunks are left as they are. It replaces them as [the GraphRAG guide](graphrag.md) describes; `ReembedAllAsync` on a graph chunk store shared with the documents never deletes on a store it recognises as shared, as described below. A document that contributed an extracted entity, by `IGraphStore.GetDocumentContributionsAsync`, but whose graph chunks cannot be read, fails with a message to re-ingest it, also when its entities were all merged into entities another document wrote last (#1197). That happens when a write after the delete failed in an earlier run, or when the store cannot read them back, rather than the document being stamped current without them.

If you ran `ReindexStaleAsync` after a model switch or a profile change before upgrading to this release, your documents are stamped current while their graph chunks still hold the old vectors, and no stamp shows it. Re-embed the graph once:

```csharp
var reembedder = serviceProvider.GetRequiredService<GraphChunkReembedder>();
ReindexResult result = await reembedder.ReembedAllAsync(cancellationToken: cancellationToken);
```

It re-embeds the graph chunks of every document the graph names and the published report set, whatever their stamps say, and leaves document stamps alone. It needs no data manager. When the graph chunk store is the document store, it stores a document's graph chunks again without deleting first, since the delete would remove the document's own chunks too. On a Qdrant collection written by an earlier version, which holds random point ids, run [`MigratePointIdsAsync`](vector-stores.md#point-ids) first, or the old graph vectors stay beside the new ones. On Weaviate the same holds for graph chunks written by a host whose culture writes the minus sign as U+2212; re-ingest those documents first, as [Object ids](vector-stores.md#object-ids) describes.

### Limitations

- **Chunks are reused verbatim.** Re-indexing re-embeds the stored chunk text; it does not re-parse or re-chunk the source document. If you also changed chunking settings, re-ingest instead.
- **Report-only without a data manager.** Without an `IRagDataManager` (which stores the chunk text), stale documents land in `ReportedStale` for caller-driven re-ingest from the original source.
- **Fixed-dimension backends need the collection recreated first.** On Qdrant and pgvector the collection/column dimension is fixed at creation. For a dimension-changing migration, recreate the collection (or column) for the new dimension *before* calling `ReindexStaleAsync` — otherwise every stale document lands in `Failed` with a backend error. Only the in-memory store tolerates mixed dimensions: it skips a stored vector whose width differs from the query. Recreating the collection also deletes chunks that only the vector store holds, such as RAPTOR's summaries and graph chunks kept in the document store. The re-index cannot restore them, and for RAPTOR it cannot tell that there was a tree: re-ingest those documents instead, or call `RaptorTreeRebuilder.RebuildAsync` after the re-index for a `Corpus` tree.
- **Re-indexing takes the document's lock.** `ReindexStaleAsync` holds the same per-`DocumentId` lock as `IngestAsync` and `DeleteAsync` from the chunk read to the stamp, so a delete of that document waits for the re-index and then removes what it stored, and an ingest of it runs before or after, never in between. A delete that finished after the run read the stamps but before it took the lock is caught too: under the lock the run reads the stamps again. A document whose chunks were removed with it fails on the chunk read and lands in `Failed`, as before; one whose chunks survive and whose stamp is gone is skipped and left out of the result. That check needs the ingestor to have the same `IEmbeddingVersionStore`, which `UseEmbeddingVersioning` arranges, and it covers stamped documents only: a document re-indexed through `IncludeUnstamped` has no stamp to check, so delete it through an ingestor that shares the run's `IRagDataManager`. The extra stamp read happens once per stale document that still has stored chunks. The lock is per process: a re-index and a delete in separate processes are not ordered, so a re-index can write back a document, RAPTOR summaries included, that another process deleted meanwhile. Without [`SearchActiveModelOnly`](#searching-only-the-active-model), search results can mix old- and new-model vectors while a run is in progress — prefer running `ReindexStaleAsync` while ingestion is paused.
- **Documents with no stamp.** Documents ingested before `UseEmbeddingVersioning` was registered have no stamp, so their vectors may come from any model. With an `IRagDataManager`, the run lists them in `Unstamped` and leaves them alone, because a first run on a large corpus would otherwise re-embed all of it. Set `o.IncludeUnstamped = true` in `UseEmbeddingVersioning` to re-index and stamp them in the same run. Without a data manager nothing lists the documents, so re-ingest them once. A document whose stamping failed is in the same state: the failure is logged as a warning and ingestion still succeeds, but until it is stamped it shows up as unstamped.
- The `ragnet reindex --stale` CLI command ships with the CLI tool (Milestone 3).

## Query and document embeddings

Asymmetric embedding models encode a search query and a stored document differently, and they retrieve worse when they cannot tell which one they get. Voyage and Cohere read an `input_type`, Gemini a `task_type`, and e5 and bge expect a prefix on the text itself. `IEmbeddingGenerator.GenerateAsync` has no field for this, so by default Rag.NET passes no options and every text embeds the same way.

`UseEmbeddingPurpose` lets you say how each purpose maps onto your provider. Every call Rag.NET makes to the dense embedder names an `EmbeddingPurpose`, and your hook turns it into the `EmbeddingGenerationOptions` passed with that call:

```csharp
services.AddRagNet(rag => rag.UseEmbeddingPurpose(
    "cohere-input-type",
    purpose => purpose == EmbeddingPurpose.Query ? queryOptions : documentOptions));
```

`queryOptions` and `documentOptions` are instances you build once. Rag.NET never changes them, so concurrent calls can share them. Without `UseEmbeddingPurpose` nothing changes: no options are passed and the calls are the same ones as before.

### Which calls are queries

| Purpose | Calls |
| --- | --- |
| `Query` | The search query in vector, hybrid, tag, GraphRAG local and global search; the recall query of persistent conversation memory; the query that extractive compression scores sentences against. |
| `Document` | Chunks at ingestion and re-indexing, tag values, RAPTOR summaries, GraphRAG entity descriptions and community reports, stored memory exchanges, the sentences semantic chunking and extractive compression compare, and results the redundancy filter compares with each other. |

Two retrieval calls embed as `Document`. HyDE's hypothetical answers are documents compared with stored documents, so both the averaged hypotheses and a single hypothesis embed as `Document`. MMR embeds the query as `Query` and the candidates as `Document`, so with a hook it makes two calls where it made one.

Two embedders get no options. A separate `SemanticChunkingOptions.ChunkingEmbedder` may be another provider, and its vectors never leave the chunker. The evaluators in `Rag.NET.Evaluation` and `Rag.NET.Evaluation.Ragas` compare like with like, so their scores stay comparable with earlier runs. A `RaptorOptions.SummaryEmbedder` does get the hook: its summaries are searched with query vectors from the main embedder.

### Mapping a purpose onto a provider

What the hook should return depends on what your `IEmbeddingGenerator` adapter reads, so check its source. An adapter that copies `AdditionalProperties` into the request takes the provider's field there. One that exposes its SDK's request type takes it through `RawRepresentationFactory`.

| Provider | Query | Document |
| --- | --- | --- |
| Cohere `input_type` | `search_query` | `search_document` |
| Gemini `task_type` | `RETRIEVAL_QUERY` | `RETRIEVAL_DOCUMENT` |
| Voyage `input_type` | `query` | `document` |

The two Voyage adapters for Microsoft.Extensions.AI do not read a per-call `input_type` (checked against their source on 2026-12-07). tryAGI's `VoyageAI` reads only `ModelId` and `Dimensions` from the options. `VoyageAI.Microsoft.Extensions.AI` takes an `InputType` per generator instance, which defaults to `document`, so it embeds queries as documents too. A hook has nothing to set on either. To get both input types from the second adapter, register a delegating generator that holds one instance per input type. Rag.NET passes the generator only the options your hook returns, not the purpose itself, so the hook has to mark the purpose in those options: `PrefixEmbeddingGenerator.PurposeHook` puts it under `PrefixEmbeddingGenerator.PurposeKey` in `AdditionalProperties`. The delegating generator reads that key, sends the call to the matching instance, and removes the key from a copy of the options before forwarding them.

### Prefix models: e5 and bge

Models such as e5 and bge expect the purpose as a prefix on the text. `PrefixEmbeddingGenerator` wraps any generator, including the bundled `OnnxEmbeddingGenerator` or a remote endpoint, and prepends the prefix for the call's purpose. Register its preset hook with it:

```csharp
services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
    new PrefixEmbeddingGenerator(e5Generator, queryPrefix: "query: ", documentPrefix: "passage: "));

services.AddRagNet(rag => rag.UseEmbeddingPurpose("e5-prefix", PrefixEmbeddingGenerator.PurposeHook));
```

The preset hook puts the purpose under `PrefixEmbeddingGenerator.PurposeKey` in `AdditionalProperties`. The decorator removes that key before the call goes on, so the provider never sees it. Register the preset hook only together with the decorator; without it, the key reaches your adapter as an unknown property. That includes a separate `RaptorOptions.SummaryEmbedder`: it gets the hook too, so wrap it in a `PrefixEmbeddingGenerator` with the same prefixes, or its summaries embed without `passage: ` while queries carry `query: `.

| Model | `queryPrefix` | `documentPrefix` |
| --- | --- | --- |
| e5 and multilingual e5, not the instruct models (`intfloat/e5-*`, `intfloat/multilingual-e5-*`) | `"query: "` | `"passage: "` |
| e5 instruct (`intfloat/e5-mistral-7b-instruct`) | `"Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery: "` | `""` |
| bge English v1.5 (`BAAI/bge-*-en-v1.5`) | `"Represent this sentence for searching relevant passages: "` | `""` |

The instruct models take a one-sentence task description instead of `query: `, and no prefix on documents. The task above is the one their model card uses for web search; write your own for another task. Check your model's card before you pick a prefix.

### Profiles and re-indexing

The first argument of `UseEmbeddingPurpose` is a profile name. It must be non-empty and must not contain `#`. With [embedding versioning](#embedding-versioning--re-indexing) on, the profile joins the stamped model identity as `#purpose=<profile>`, also when you set `EmbeddingVersioningOptions.ModelId`. Documents embedded before you registered the hook, or under another profile, then read as stale, and `ReindexStaleAsync` re-embeds them with the hook. Change the profile whenever documents would embed differently: a different hook, different options from it, or different prefixes on a `PrefixEmbeddingGenerator`. The preset hook returns the same options whatever the prefixes are, so a new `documentPrefix` alone leaves the identity unchanged, and `ReindexStaleAsync` keeps the vectors embedded with the old one. Identities without a hook do not change, so upgrading Rag.NET marks nothing stale.

`ReindexStaleAsync(serviceProvider)` uses the registered hook. The overload with explicit dependencies takes it as its `embeddingPurpose` argument.

`MmrSelector.SelectAsync`, `RedundancyFilter.FilterAsync`, `TagRetriever`, `ExtractiveCompressor`, `PersistentConversationMemory`, `SemanticChunkingStrategy`, `RaptorIngestionBehavior` and the GraphRAG search and ingestion classes each have an overload or constructor that takes `EmbeddingPurposeOptions`, for composition without `AddRagNet`. The builder extensions pass the registered hook to them.

The CLI builds its embedder from configuration and has no hook; it embeds without a purpose.

### What a hook cannot cover

- **Precomputed vectors.** Late chunking, and a parser that sets `TextChunk.Embedding`, produce vectors that never pass through the hook. With `UseEmbeddingPurpose` registered, a document with such chunks fails to ingest, rather than being stored and stamped as if its vectors carried the purpose.
