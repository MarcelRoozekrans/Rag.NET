# ADR-273: Rag.NET does not aim for Native AOT yet, and keeps Polly for resilience

## Status

accepted (2026-12-15), amended (2026-12-25): the 11 REST connectors left the exception list

## Context

Product-line ADR-222 asks libraries to set `IsAotCompatible` and applications and CLIs to ship as Native AOT, or to say in a product ADR why not yet. ADR-263 left the question open for Rag.NET. ADR-220 makes ZeroAlloc libraries the default and asks for a recorded reason when one fits and is not used; for retries and circuit breakers that is ZeroAlloc.Resilience. A conformance check on 2026-12-13 found that none of the library projects set `IsAotCompatible`, that `Rag.NET.Cli` and `Rag.NET.Mcp.Tool` are framework-dependent tools ([#1277](https://github.com/MarcelRoozekrans/Rag.NET/issues/1277)), and that resilience is built on Polly through Microsoft.Extensions.Resilience with no recorded reason ([#1279](https://github.com/MarcelRoozekrans/Rag.NET/issues/1279)).

A build of every `src` project with `IsAotCompatible` on 2026-12-15 gave this result:

* 61 packable libraries build clean, among them Abstractions, Chunking, Graph, Memory, Resilience, Security, Telemetry and every parser, reranker, vector store except Azure AI Search, and every data provider except Airtable.
* 11 of those 61 still serialized by reflection without a warning: the Asana, Bitbucket, Confluence, Jira, Linear, Notion, Slack and Zendesk data providers, the Chroma and Weaviate vector stores and the Tavily web search used ZeroAlloc.Rest.SystemTextJson 1.3.4's `SystemTextJsonSerializer` without a `JsonSerializerContext`. That version has no trim annotations on it, so the analyzers cannot see it, and an app that trims these assemblies can lose response members the connector code never names. ZeroAlloc.Rest 4 marks the constructor without a context `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, and takes a `JsonSerializerContext`.
* 12 projects have trim or AOT warnings in their own code:
  * `Rag.NET`: `MakeGenericMethod` in `DependencyInjection/RagBuilder.cs`, `GetServices(Type)` in `DependencyInjection/ServiceCollectionExtensions.cs`, and reflection-based JSON in `Parsers/JsonDocumentParser.cs` and `Retrieval/DeepResearchRetriever.cs`.
  * `Rag.NET.Api` and `Rag.NET.Diagnostics.AspNetCore`: minimal API routes mapped with `Delegate` handlers.
  * `Rag.NET.Api.Client`: `PostAsJsonAsync`, `ReadFromJsonAsync` and `JsonContent.Create` without type info.
  * `Rag.NET.Hosting`: `ConfigurationBinder.Bind`.
  * `Rag.NET.Evaluation`: reflection-based JSON in `LlmJudgeEvaluator.cs` and a generic decoration in `Shadow/RagBuilderExtensions.cs`.
  * `Rag.NET.GraphRag`, `Rag.NET.Mcp`, `Rag.NET.Cli`, `Rag.NET.DataProviders.Airtable` and `Rag.NET.Security.Audit.Sqlite`: reflection-based JSON.
  * `Rag.NET.VectorStores.AzureAISearch`: `SearchClient.SearchAsync<T>`, which the Azure SDK marks as needing unreferenced code.
* `ActivatorUtilities.CreateInstance` in the decoration helpers and the expression trees in `Retrieval/Specifications/AllOfSpec.cs` and `SelfQuery/SelfQueryBehavior.cs` raise no warning but are runtime reflection under ADR-221. Under Native AOT the expression trees run interpreted.

## Decision

* Rag.NET does not aim for Native AOT yet. This is an exception to ADR-222 for the 12 projects with warnings and `Rag.NET.Mcp.Tool`.
* The other 61 libraries set `IsAotCompatible` now, so the trim and AOT analyzers keep their own code clean with warnings as errors. The mark covers each package's own code. Thirteen of them reference `Rag.NET`, so an app that publishes one of those as Native AOT still gets the core's warnings.
* `Rag.NET.Cli` and `Rag.NET.Mcp.Tool` stay framework-dependent `dotnet tool`s on net10.0 and net11.0, as product-line ADR-251 (amended in product-line#22) allows. They cannot publish as Native AOT before the core can.
* What Native AOT would take, in this order:
  1. `Rag.NET.Abstractions` is already clean.
  2. The core: replace `MakeGenericMethod` and `GetServices(Type)` in the builder with generic or generated registration, move the JSON in `JsonDocumentParser` and `DeepResearchRetriever` to source-generated contexts, and replace `ActivatorUtilities.CreateInstance` in the decoration helpers with factories.
  3. `Rag.NET.Mcp`: register tools explicitly and serialize through a source-generated context, including the anonymous type in `RagMcpTools`.
  4. The CLI and the MCP tool: source-generated JSON in `CliOutput`, then `PublishAot` with a native distribution.
  5. The 11 connectors ([#1298](https://github.com/MarcelRoozekrans/Rag.NET/issues/1298)): done on 2026-12-25. Each one serializes through its own source-generated `JsonSerializerContext`. They stay on ZeroAlloc.Rest 1.3.4 until 4.0.0 ([#1157](https://github.com/MarcelRoozekrans/Rag.NET/issues/1157)): later versions make the generated clients internal, and those are public in the 3.x packages. On net10.0 the generated JSON code replaces the default of an `init` member the response leaves out with `null`, so response types coalesce in the accessor; `JsonContextParity` in the tests compares each context with reflection.
  6. The rest as they are needed: the request delegate generator for the two ASP.NET Core packages, source-generated JSON for the API client, Evaluation, GraphRag, Airtable and the Sqlite audit log, a configuration binding generator for Hosting, and a typed search call for Azure AI Search.
* Resilience stays on Polly through Microsoft.Extensions.Resilience, as an exception to ADR-220. ZeroAlloc.Resilience generates a proxy from attributes on an interface at compile time and has no `HttpClient` handler. Rag.NET needs both things it lacks:
  * The data providers, vector stores and web search clients put resilience in their `HttpClient` pipeline, for example `AddStandardResilienceHandler()` in Confluence and Tavily. That needs a `DelegatingHandler`.
  * `ConfigureResilience` wraps whatever `IVectorStore` and `IEmbeddingGenerator` the app registered, with a pipeline the app configures at run time through `Action<ResiliencePipelineBuilder>`. The policy is not known when Rag.NET compiles, and `IEmbeddingGenerator` belongs to Microsoft.Extensions.AI, so Rag.NET cannot put attributes on it.

## Consequences

* A new library must build with `IsAotCompatible`, unless this ADR is amended to list it.
* Work on the steps above can go one package at a time. Each package that becomes clean sets `IsAotCompatible` and leaves the list here.
* `ConfigureResilience` keeps Polly's `ResiliencePipelineBuilder` in the public API. Moving to ZeroAlloc.Resilience would be a breaking change and would first need an `HttpClient` handler and run-time configuration in that library.
