# Rag.NET.VectorStores.PgVector

[![NuGet](https://img.shields.io/nuget/v/Rag.NET.VectorStores.PgVector.svg?logo=nuget&label=Rag.NET.VectorStores.PgVector)](https://www.nuget.org/packages/Rag.NET.VectorStores.PgVector)
[![Downloads](https://img.shields.io/nuget/dt/Rag.NET.VectorStores.PgVector.svg?logo=nuget&label=downloads)](https://www.nuget.org/packages/Rag.NET.VectorStores.PgVector)
[![Docs](https://img.shields.io/badge/docs-website-blue)](https://marcelroozekrans.github.io/Rag.NET/)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License](https://img.shields.io/github/license/MarcelRoozekrans/Rag.NET)](https://github.com/MarcelRoozekrans/Rag.NET/blob/main/LICENSE)
[![GitHub Sponsors](https://img.shields.io/github/sponsors/MarcelRoozekrans?logo=githubsponsors&color=ea4aaa&label=Sponsor)](https://github.com/sponsors/MarcelRoozekrans)

> Part of **[Rag.NET](https://github.com/MarcelRoozekrans/Rag.NET)** — a modular RAG pipeline for .NET built on
> Microsoft.Extensions.AI. Ships as **74 packages**; install only what you call.
> **[Documentation](https://marcelroozekrans.github.io/Rag.NET/)** · **[Choosing packages](https://marcelroozekrans.github.io/Rag.NET/guide/choosing-packages)**

PostgreSQL + pgvector vector store for Rag.NET: dense cosine search over a `vector`
column, with optional learned sparse vectors (SPLADE-style) for hybrid retrieval — your
RAG index lives in the database you already run.

## Install

```bash
dotnet add package Rag.NET.VectorStores.PgVector
```

Install alongside the core pipeline package (`dotnet add package Rag.NET`), which supplies
the `AddRagNet(...)` builder the store registers into.

## Setup

Inside your `AddRagNet(...)` builder callback:

```csharp
using Rag.NET.PgVector;

rag.UsePgVector(
    connectionString: "Host=localhost;Database=ragdb;Username=postgres;Password=secret",
    vectorDimensions: 1536);
```

On .NET 11 the package uses Npgsql 11, which no longer accepts the `Multiplexing` and
`Write Coalescing Buffer Threshold Bytes` keys. Remove them from the connection string, even
when they are set to `false`. Otherwise `UsePgVector` throws `ArgumentException` naming the key.
On .NET 10 the package stays on Npgsql 10, and both keys still work.

## Example

Create the table and indexes once at startup, then ingest as usual:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.PgVector;

var store = provider.GetRequiredService<IVectorStore>() as PgVectorStore;
await store!.InitializeAsync();
```

Hybrid dense + learned-sparse search stores both vector kinds side by side:

```csharp
rag.UsePgVector(
    connectionString:     "Host=localhost;Database=ragdb;Username=postgres;Password=secret",
    vectorDimensions:     1536,
    enableSparseVectors:  true,
    sparseVocabularySize: PgVectorSparseVectorStore.DefaultSparseVocabularySize); // 30522
```

## Full guide

- [Vector stores](https://github.com/MarcelRoozekrans/Rag.NET/blob/main/docs/guide/vector-stores.md)
