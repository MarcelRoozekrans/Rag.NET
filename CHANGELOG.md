# Changelog

## [3.18.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.18.2...v3.18.3) (2027-01-02)


### Bug Fixes

* **deps:** update dependency pillow to v13.1.0 [security] ([#1408](https://github.com/MarcelRoozekrans/Rag.NET/issues/1408)) ([b55bc68](https://github.com/MarcelRoozekrans/Rag.NET/commit/b55bc6807eadc9b1d487cee4711fb8e342f63b9c))

## [3.18.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.18.1...v3.18.2) (2027-01-01)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.8 ([#1403](https://github.com/MarcelRoozekrans/Rag.NET/issues/1403)) ([831bc02](https://github.com/MarcelRoozekrans/Rag.NET/commit/831bc028d0b2e57d930260265e0f6610cdcec458))

## [3.18.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.18.0...v3.18.1) (2027-01-01)


### Bug Fixes

* **deps:** update dependency numpy to v2.6.0 ([#1402](https://github.com/MarcelRoozekrans/Rag.NET/issues/1402)) ([40ef6c5](https://github.com/MarcelRoozekrans/Rag.NET/commit/40ef6c59d4f4f8a04f60e50f6367abf53989df0a))

## [3.18.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.17.0...v3.18.0) (2026-12-30)


### Features

* add time weighting that keeps the reranker's order ([#1396](https://github.com/MarcelRoozekrans/Rag.NET/issues/1396)) ([b748641](https://github.com/MarcelRoozekrans/Rag.NET/commit/b7486413cc89940423ffd5e5cdb4577372fad59b)), refs [#1105](https://github.com/MarcelRoozekrans/Rag.NET/issues/1105)
* put the reranker's relevance on search results ([#1392](https://github.com/MarcelRoozekrans/Rag.NET/issues/1392)) ([6e88af4](https://github.com/MarcelRoozekrans/Rag.NET/commit/6e88af424957f95e65239dee828fe850332d468e)), refs [#1105](https://github.com/MarcelRoozekrans/Rag.NET/issues/1105)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.7 ([#1395](https://github.com/MarcelRoozekrans/Rag.NET/issues/1395)) ([25bc5b7](https://github.com/MarcelRoozekrans/Rag.NET/commit/25bc5b7ca9479505f07746ee7ea7170dfd59929a))
* keep the reranker's order through parent documents, FLARE, RAPTOR and CRAG ([#1389](https://github.com/MarcelRoozekrans/Rag.NET/issues/1389)) ([2d35792](https://github.com/MarcelRoozekrans/Rag.NET/commit/2d35792a0d16985ad3fe21482a5078eebd2d77b7)), refs [#1105](https://github.com/MarcelRoozekrans/Rag.NET/issues/1105)

## [3.17.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.16.1...v3.17.0) (2026-12-29)


### Features

* search only chunks of the active embedding model, and report re-index progress ([#1380](https://github.com/MarcelRoozekrans/Rag.NET/issues/1380)) ([e84c58e](https://github.com/MarcelRoozekrans/Rag.NET/commit/e84c58ef2e4a3693675405848ffe8a40465febc3)), refs [#1104](https://github.com/MarcelRoozekrans/Rag.NET/issues/1104)


### Bug Fixes

* keep a half-written re-index stale for every embedding model ([#1385](https://github.com/MarcelRoozekrans/Rag.NET/issues/1385)) ([b4a617b](https://github.com/MarcelRoozekrans/Rag.NET/commit/b4a617b6447a36a3983152ef6c223a71feb52ee7)), refs [#1367](https://github.com/MarcelRoozekrans/Rag.NET/issues/1367)
* refuse to re-index a document whose RAPTOR summaries a store would delete first ([#1387](https://github.com/MarcelRoozekrans/Rag.NET/issues/1387)) ([25bc150](https://github.com/MarcelRoozekrans/Rag.NET/commit/25bc150f8af68e5e2a3881d5a430079ffb5c61dd)), refs [#1386](https://github.com/MarcelRoozekrans/Rag.NET/issues/1386)

## [3.16.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.16.0...v3.16.1) (2026-12-29)


### Bug Fixes

* key the retrieval caches on every option, and skip the result cache with guards ([#1381](https://github.com/MarcelRoozekrans/Rag.NET/issues/1381)) ([29b24d3](https://github.com/MarcelRoozekrans/Rag.NET/commit/29b24d3d1f94a420faada5959fa85d6ab7d1cca8))

## [3.16.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.15.0...v3.16.0) (2026-12-29)


### Features

* re-embed the corpus RAPTOR tree and its leaves in ReindexStaleAsync ([#1377](https://github.com/MarcelRoozekrans/Rag.NET/issues/1377)) ([3cca401](https://github.com/MarcelRoozekrans/Rag.NET/commit/3cca40185d39c58747d72d19261077e7461ace87)), refs [#1104](https://github.com/MarcelRoozekrans/Rag.NET/issues/1104)

## [3.15.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.14.2...v3.15.0) (2026-12-28)


### Features

* stamp every stored chunk with its embedding model ([#1375](https://github.com/MarcelRoozekrans/Rag.NET/issues/1375)) ([c7b3c80](https://github.com/MarcelRoozekrans/Rag.NET/commit/c7b3c8096e3ebd32ccc2d4524ae49757ea55fea3)), refs [#1104](https://github.com/MarcelRoozekrans/Rag.NET/issues/1104)

## [3.14.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.14.1...v3.14.2) (2026-12-28)


### Bug Fixes

* remove a document's surplus chunks when it is ingested again ([#1371](https://github.com/MarcelRoozekrans/Rag.NET/issues/1371)) ([8ebce46](https://github.com/MarcelRoozekrans/Rag.NET/commit/8ebce46fac22603fcfd553aed5c96cd00542d4d8))

## [3.14.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.14.0...v3.14.1) (2026-12-27)


### Bug Fixes

* **deps:** update dependency tokenizers to v1.0.1 ([#1370](https://github.com/MarcelRoozekrans/Rag.NET/issues/1370)) ([433096e](https://github.com/MarcelRoozekrans/Rag.NET/commit/433096e1834df9da55aa3cdd976ec9271a430ffc))
* keep RAPTOR's per-document summaries in ReindexStaleAsync ([#1366](https://github.com/MarcelRoozekrans/Rag.NET/issues/1366)) ([733d87a](https://github.com/MarcelRoozekrans/Rag.NET/commit/733d87a339a9705a18ac9e1133b516926250af0a)), refs [#1104](https://github.com/MarcelRoozekrans/Rag.NET/issues/1104)

## [3.14.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.13.2...v3.14.0) (2026-12-26)


### Features

* add FailOnTimeout to PII detection ([#1363](https://github.com/MarcelRoozekrans/Rag.NET/issues/1363)) ([da2ed7b](https://github.com/MarcelRoozekrans/Rag.NET/commit/da2ed7baa09caf69f057c34ae2ff012f46758e0a)), refs [#1359](https://github.com/MarcelRoozekrans/Rag.NET/issues/1359)

## [3.13.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.13.1...v3.13.2) (2026-12-26)


### Bug Fixes

* redact PII and injection text when a regex would have timed out ([#1361](https://github.com/MarcelRoozekrans/Rag.NET/issues/1361)) ([5829baa](https://github.com/MarcelRoozekrans/Rag.NET/commit/5829baa34f0b95c61e59d4ad0a7a7722f9043446)), refs [#1359](https://github.com/MarcelRoozekrans/Rag.NET/issues/1359)

## [3.13.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.13.0...v3.13.1) (2026-12-26)


### Bug Fixes

* match book, legal and hierarchical headings without a time limit ([#1358](https://github.com/MarcelRoozekrans/Rag.NET/issues/1358)) ([c72a69b](https://github.com/MarcelRoozekrans/Rag.NET/commit/c72a69baa5b1d23ffa9b1aad27ac58bf09904310)), refs [#1350](https://github.com/MarcelRoozekrans/Rag.NET/issues/1350)

## [3.13.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.12.0...v3.13.0) (2026-12-26)


### Features

* emit the OpenTelemetry GenAI spans and prefix every attribute ([#1355](https://github.com/MarcelRoozekrans/Rag.NET/issues/1355)) ([322d489](https://github.com/MarcelRoozekrans/Rag.NET/commit/322d4891ee9fabec61a49ba7205de9b8e154657e)), refs [#1072](https://github.com/MarcelRoozekrans/Rag.NET/issues/1072)

## [3.12.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.11.2...v3.12.0) (2026-12-26)


### Features

* publish the telemetry source and meter names ([#1346](https://github.com/MarcelRoozekrans/Rag.NET/issues/1346)) ([3455a9c](https://github.com/MarcelRoozekrans/Rag.NET/commit/3455a9cb5aa98eac9aedc16323fd4f61c667d4e0))

## [3.11.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.11.1...v3.11.2) (2026-12-25)


### Bug Fixes

* **deps:** take ModelContextProtocol 2.5, MsgReader 6.2.2 and Whisper.net 1.9.6 on net11.0 only ([#1339](https://github.com/MarcelRoozekrans/Rag.NET/issues/1339)) ([f56ca2a](https://github.com/MarcelRoozekrans/Rag.NET/commit/f56ca2ac417889f12630cc2c8ebcc3e3cae30a8c))
* read and write the REST connectors' JSON without reflection ([a81f50a](https://github.com/MarcelRoozekrans/Rag.NET/commit/a81f50a43a0f77be69cbb7a302cf66d668838aa6)), refs [#1298](https://github.com/MarcelRoozekrans/Rag.NET/issues/1298)
* record every usage report of a streamed chat call in the cost ledger ([#1341](https://github.com/MarcelRoozekrans/Rag.NET/issues/1341)) ([1509554](https://github.com/MarcelRoozekrans/Rag.NET/commit/1509554d31df65ad6f48e135ed703a8fcd665135)), refs [#1255](https://github.com/MarcelRoozekrans/Rag.NET/issues/1255)

## [3.11.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.11.0...v3.11.1) (2026-12-24)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.6 ([#1332](https://github.com/MarcelRoozekrans/Rag.NET/issues/1332)) ([a7d75c0](https://github.com/MarcelRoozekrans/Rag.NET/commit/a7d75c0f79c3413206a390b7458dcfebba005ab2))

## [3.11.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.10.2...v3.11.0) (2026-12-18)


### Features

* carry the failed URL in RagError.HttpFailed.RequestUri ([c602bc4](https://github.com/MarcelRoozekrans/Rag.NET/commit/c602bc460f4a5299e451d247dd3d2ec12027160a)), refs [#1299](https://github.com/MarcelRoozekrans/Rag.NET/issues/1299)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.6.0 ([#1285](https://github.com/MarcelRoozekrans/Rag.NET/issues/1285)) ([325bcdc](https://github.com/MarcelRoozekrans/Rag.NET/commit/325bcdc243c336de81135e998ea89a9da6e869be))
* **deps:** update dependency langchain-core to v1.9.4 ([#1290](https://github.com/MarcelRoozekrans/Rag.NET/issues/1290)) ([1daf953](https://github.com/MarcelRoozekrans/Rag.NET/commit/1daf953e67c0fa7193e46e6d5c7d88810477d557))
* **deps:** update dependency langchain-core to v1.9.5 ([6681815](https://github.com/MarcelRoozekrans/Rag.NET/commit/6681815924663a2d692a02352ccceee153e057a0))
* **deps:** update dependency langchain-core to v1.9.5 ([#1304](https://github.com/MarcelRoozekrans/Rag.NET/issues/1304)) ([6681815](https://github.com/MarcelRoozekrans/Rag.NET/commit/6681815924663a2d692a02352ccceee153e057a0))
* mark 61 libraries Native AOT compatible and record the AOT and resilience exceptions ([1befa7d](https://github.com/MarcelRoozekrans/Rag.NET/commit/1befa7db15d42ca343670b2014d0fc2e2a766e0e)), refs [#1277](https://github.com/MarcelRoozekrans/Rag.NET/issues/1277) [#1277](https://github.com/MarcelRoozekrans/Rag.NET/issues/1277)

## [3.10.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.10.1...v3.10.2) (2026-12-12)


### Bug Fixes

* check composition claims per service provider ([ea68b2a](https://github.com/MarcelRoozekrans/Rag.NET/commit/ea68b2af97e70e0e788e59f4bfa905e319fe8bc6)), closes [#1253](https://github.com/MarcelRoozekrans/Rag.NET/issues/1253)
* **deps:** update dependency langchain-core to v1.9.3 ([#1272](https://github.com/MarcelRoozekrans/Rag.NET/issues/1272)) ([008bc44](https://github.com/MarcelRoozekrans/Rag.NET/commit/008bc4455043fceb0468967f842113391bf6caac))

## [3.10.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.10.0...v3.10.1) (2026-12-12)


### Bug Fixes

* **api:** return server errors from the remote clients as a RagError ([#1266](https://github.com/MarcelRoozekrans/Rag.NET/issues/1266)) ([dc62578](https://github.com/MarcelRoozekrans/Rag.NET/commit/dc625785543fb8450c3ad048df7779cf024f38b2))

## [3.10.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.9.0...v3.10.0) (2026-12-11)


### Features

* **budgets:** per-operation LLM call budgets ([#1252](https://github.com/MarcelRoozekrans/Rag.NET/issues/1252)) ([9158b3a](https://github.com/MarcelRoozekrans/Rag.NET/commit/9158b3aa6946b9514acf600aa49e973a44220d0f)), closes [#1106](https://github.com/MarcelRoozekrans/Rag.NET/issues/1106)


### Bug Fixes

* **api:** carry IngestionOptions over the HTTP and gRPC ingest calls ([#1259](https://github.com/MarcelRoozekrans/Rag.NET/issues/1259)) ([339befa](https://github.com/MarcelRoozekrans/Rag.NET/commit/339befaa80f02af5fcac07d717d4b891ffcbf1cb)), closes [#1254](https://github.com/MarcelRoozekrans/Rag.NET/issues/1254)
* **graphrag:** fail a re-index of a document whose entities were merged into another's ([#1250](https://github.com/MarcelRoozekrans/Rag.NET/issues/1250)) ([c0cbf3d](https://github.com/MarcelRoozekrans/Rag.NET/commit/c0cbf3d6715fc15eecb39519e3249e54336e821b)), closes [#1197](https://github.com/MarcelRoozekrans/Rag.NET/issues/1197)
* **raptor:** serialise a corpus tree rebuild with ingest-time builds ([#1247](https://github.com/MarcelRoozekrans/Rag.NET/issues/1247)) ([c86c788](https://github.com/MarcelRoozekrans/Rag.NET/commit/c86c788dab00a6e2caad186eec8d8110f16e2f69)), closes [#1243](https://github.com/MarcelRoozekrans/Rag.NET/issues/1243)
* **raptor:** write a rebuilt corpus tree's sparse vectors ([#1242](https://github.com/MarcelRoozekrans/Rag.NET/issues/1242)) ([91a68b0](https://github.com/MarcelRoozekrans/Rag.NET/commit/91a68b0c68002a480bed7acc4ae6d15197693dc6)), closes [#1229](https://github.com/MarcelRoozekrans/Rag.NET/issues/1229)

## [3.9.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.8.0...v3.9.0) (2026-12-10)


### Features

* **qdrant:** clear a range's sparse vectors so replacements write first ([f6e7ba4](https://github.com/MarcelRoozekrans/Rag.NET/commit/f6e7ba4ad389ca66928e44b36cc99de7856cfc0b)), closes [#1230](https://github.com/MarcelRoozekrans/Rag.NET/issues/1230)
* **vectorstores:** write first without a clear where a dense write replaces sparse vectors ([9ffbd49](https://github.com/MarcelRoozekrans/Rag.NET/commit/9ffbd49aacaec76b46c4bf7ff29ed3497dcfc957)), closes [#1230](https://github.com/MarcelRoozekrans/Rag.NET/issues/1230)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.2 ([#1226](https://github.com/MarcelRoozekrans/Rag.NET/issues/1226)) ([e3f842f](https://github.com/MarcelRoozekrans/Rag.NET/commit/e3f842fdf46383957d8b3840cdea75bba1dec6bf))

## [3.8.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.7.0...v3.8.0) (2026-12-10)


### Features

* **vectorstores:** replace graph chunks without a window where they are absent ([8fc0609](https://github.com/MarcelRoozekrans/Rag.NET/commit/8fc0609187a24d6124059556f0d4c60073683349)), closes [#1213](https://github.com/MarcelRoozekrans/Rag.NET/issues/1213)
* **vectorstores:** write replaced documents first on sparse stores that can clear ([8b2238f](https://github.com/MarcelRoozekrans/Rag.NET/commit/8b2238f0d2ddddccba20ea351967cdd1b08826d3)), closes [#1215](https://github.com/MarcelRoozekrans/Rag.NET/issues/1215)

## [3.7.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.6.0...v3.7.0) (2026-12-09)


### Features

* **raptor:** skip summaries on a model failure with OnModelFailure ([#1209](https://github.com/MarcelRoozekrans/Rag.NET/issues/1209)) ([ee231c5](https://github.com/MarcelRoozekrans/Rag.NET/commit/ee231c5a6204e4e61bb9a8825fbd677b178af34d)), closes [#1103](https://github.com/MarcelRoozekrans/Rag.NET/issues/1103) [#1103](https://github.com/MarcelRoozekrans/Rag.NET/issues/1103)
* **reindex:** re-embed GraphRAG's chunk store with the documents ([70a523b](https://github.com/MarcelRoozekrans/Rag.NET/commit/70a523bded83cd4e707fca02b48472732812b2c4)), closes [#1189](https://github.com/MarcelRoozekrans/Rag.NET/issues/1189)
* **vectorstores:** replace a document without a window where it is absent ([5822562](https://github.com/MarcelRoozekrans/Rag.NET/commit/582256221ac1442bf5f60b157c98b76e31f4d472))


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.1 ([#1194](https://github.com/MarcelRoozekrans/Rag.NET/issues/1194)) ([4d570a4](https://github.com/MarcelRoozekrans/Rag.NET/commit/4d570a40ba5d9f6ff169136de28c1bf5c2ea485b))
* **qdrant:** derive dense point ids from the chunk key ([b633590](https://github.com/MarcelRoozekrans/Rag.NET/commit/b633590cedafe141ea6f0c16ca2c1454d5bbbb5a)), closes [#1196](https://github.com/MarcelRoozekrans/Rag.NET/issues/1196)

## [3.6.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.5.1...v3.6.0) (2026-12-08)


### Features

* **embeddings:** tell the embedder whether it embeds a query or a document ([#1186](https://github.com/MarcelRoozekrans/Rag.NET/issues/1186)) ([4cb97e5](https://github.com/MarcelRoozekrans/Rag.NET/commit/4cb97e5ef8b3cc85f1402b89d3c8d80736795841)), closes [#888](https://github.com/MarcelRoozekrans/Rag.NET/issues/888)

## [3.5.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.5.0...v3.5.1) (2026-12-07)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.9.0 ([#1182](https://github.com/MarcelRoozekrans/Rag.NET/issues/1182)) ([899d149](https://github.com/MarcelRoozekrans/Rag.NET/commit/899d1496543283aea7abd18dee735b2de83b776d))

## [3.5.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.4.0...v3.5.0) (2026-12-05)


### Features

* **storage:** tag the BM25 keyword index with the vector store ([#1176](https://github.com/MarcelRoozekrans/Rag.NET/issues/1176)) ([45daf6d](https://github.com/MarcelRoozekrans/Rag.NET/commit/45daf6d4c7f1d9d4603300bd1c42850df3af6f21)), closes [#1166](https://github.com/MarcelRoozekrans/Rag.NET/issues/1166)

## [3.4.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.3.0...v3.4.0) (2026-12-05)


### Features

* **vectorstores:** metadata count and write on Qdrant, count on Azure AI Search ([e2345c1](https://github.com/MarcelRoozekrans/Rag.NET/commit/e2345c1c31636670624be679fe750d6f2f51c1df)), closes [#1162](https://github.com/MarcelRoozekrans/Rag.NET/issues/1162)
* **vectorstores:** metadata counts on Weaviate, Chroma, Redis and Pinecone ([#1173](https://github.com/MarcelRoozekrans/Rag.NET/issues/1173)) ([e99c5ad](https://github.com/MarcelRoozekrans/Rag.NET/commit/e99c5ad4df971d5e27723ef3ab96ccd5ddb20e33)), closes [#1162](https://github.com/MarcelRoozekrans/Rag.NET/issues/1162)


### Bug Fixes

* **deps:** update dependency filelock to v4.3.0 [security] ([#1175](https://github.com/MarcelRoozekrans/Rag.NET/issues/1175)) ([1b680f3](https://github.com/MarcelRoozekrans/Rag.NET/commit/1b680f394da100149773bf6e70c10ff75e63ac57))

## [3.3.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.2.0...v3.3.0) (2026-12-05)


### Features

* **cli:** tag stored chunks in place for deny-by-default ([a41b69d](https://github.com/MarcelRoozekrans/Rag.NET/commit/a41b69ddba5dbd72aff77fb4963027edbfdf7fdd)), closes [#1071](https://github.com/MarcelRoozekrans/Rag.NET/issues/1071)
* **security:** opt-in deny-by-default for untagged chunks, with a startup count ([c1ca14b](https://github.com/MarcelRoozekrans/Rag.NET/commit/c1ca14b3cb7a29b19db01d27578b160dc1ab4010))

## [3.2.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.1.1...v3.2.0) (2026-12-04)


### Features

* **pipeline:** hooks that see the final chain, Move, TryAdd and TryReplace ([bf5188a](https://github.com/MarcelRoozekrans/Rag.NET/commit/bf5188ad87e774ca59854ee000a6d8454d9cd832)), closes [#1102](https://github.com/MarcelRoozekrans/Rag.NET/issues/1102)

## [3.1.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.1.0...v3.1.1) (2026-12-03)


### Bug Fixes

* **ingestion:** skip a document deleted before re-index takes its lock ([#1150](https://github.com/MarcelRoozekrans/Rag.NET/issues/1150)) ([ce1dc22](https://github.com/MarcelRoozekrans/Rag.NET/commit/ce1dc227d1a8d6eb2f8da3806489e0a87658745c))

## [3.1.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.0.3...v3.1.0) (2026-12-02)


### Features

* **ingestion:** report documents with no embedding stamp on re-index ([2b949fa](https://github.com/MarcelRoozekrans/Rag.NET/commit/2b949faedfc4909598a2dfdd7b3c6187b28d68fa))


### Bug Fixes

* **storage:** skip in-memory entries whose width differs from the query ([bf416e7](https://github.com/MarcelRoozekrans/Rag.NET/commit/bf416e7de2154ed4db8ec020332aa3ee48c8b965))
* time weighting zones, HyDE default count and metadata scalars ([9f70250](https://github.com/MarcelRoozekrans/Rag.NET/commit/9f702508af6eb84f7e3304e123a62081fc1e13c6))

## [3.0.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.0.2...v3.0.3) (2026-12-02)


### Bug Fixes

* **graphrag:** warn when a persisted graph gets the in-memory chunk store ([7e56984](https://github.com/MarcelRoozekrans/Rag.NET/commit/7e5698489da13ccb4fe8d0cc8e32f6f11f6629e6))
* **graph:** serialise access to the SqliteGraphStore connection ([6b059ae](https://github.com/MarcelRoozekrans/Rag.NET/commit/6b059ae1af999284f5a592a63cfaf0c59ab78ebb))

## [3.0.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.0.1...v3.0.2) (2026-12-02)


### Bug Fixes

* **ingestion:** order a re-index against a delete of the same document ([d28fe17](https://github.com/MarcelRoozekrans/Rag.NET/commit/d28fe1718af086d42f488015a084f465e416a673)), closes [#1132](https://github.com/MarcelRoozekrans/Rag.NET/issues/1132)

## [3.0.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v3.0.0...v3.0.1) (2026-12-01)


### Bug Fixes

* **graphrag:** order report publications by graph version and generation ([7d03893](https://github.com/MarcelRoozekrans/Rag.NET/commit/7d0389376ee414719eea833aa960a82b1505e9ad)), closes [#1129](https://github.com/MarcelRoozekrans/Rag.NET/issues/1129)
* **ingestion:** order an ingest and a delete of one document ([8ee6732](https://github.com/MarcelRoozekrans/Rag.NET/commit/8ee6732fc7978460b31b1d79f3a9fe74324cca83))

## [3.0.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v2.0.4...v3.0.0) (2026-11-30)


### ⚠ BREAKING CHANGES

* **graphrag:** GraphGlobalSearchBehavior's constructor without guards now takes the IGraphStore as a fifth argument: chatClient, options, chunkStore, embedder, graphStore. The four-argument constructor is gone. Resolving the behaviour from UseGraphRag needs no change.

### Bug Fixes

* **graphrag:** remove a document's graph data on delete and re-ingest ([fd7b877](https://github.com/MarcelRoozekrans/Rag.NET/commit/fd7b877560009f095e042f5f5ac176d258badf3e))

## [2.0.4](https://github.com/MarcelRoozekrans/Rag.NET/compare/v2.0.3...v2.0.4) (2026-11-30)


### Bug Fixes

* **graphrag:** check graph context against the retrieval guards and sanitise graph text ([ae01997](https://github.com/MarcelRoozekrans/Rag.NET/commit/ae01997ef18282ed207cd1b68abdc9b51ea1aba7)), closes [#1111](https://github.com/MarcelRoozekrans/Rag.NET/issues/1111)

## [2.0.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v2.0.2...v2.0.3) (2026-11-29)


### Bug Fixes

* **deps:** take Npgsql 11 on net11.0 only, and guard the net10.0 runtime line ([b6ee975](https://github.com/MarcelRoozekrans/Rag.NET/commit/b6ee975923e4e47fccc625d111b8f086934e6a64))
* **ingestion:** stop extracted metadata overriding host and reserved keys ([6e1a991](https://github.com/MarcelRoozekrans/Rag.NET/commit/6e1a99106fae01009555b2958597fff63869644f))

## [2.0.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v2.0.1...v2.0.2) (2026-11-29)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.8.5 ([#1100](https://github.com/MarcelRoozekrans/Rag.NET/issues/1100)) ([3ec8915](https://github.com/MarcelRoozekrans/Rag.NET/commit/3ec8915a2e57427bec922e753d3322d909194a33))

## [2.0.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v2.0.0...v2.0.1) (2026-11-26)


### Bug Fixes

* **deps:** update dependency langchain-text-splitters to v1.2.0 ([#1094](https://github.com/MarcelRoozekrans/Rag.NET/issues/1094)) ([aa4b1a1](https://github.com/MarcelRoozekrans/Rag.NET/commit/aa4b1a16cfe947b88d3c52181180bd11e6805151))

## [2.0.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.10.4...v2.0.0) (2026-11-24)


### ⚠ BREAKING CHANGES

* RagError has a new case, RagError.CallRefused. An exhaustive switch over RagError needs an arm for it. Code that checked StorageFailed.Inner is CallRefusedException must match RagError.CallRefused instead; a refusal is no longer reported as StorageFailed.

### Features

* RagError.CallRefused and full RagOptions over the remote clients ([#1081](https://github.com/MarcelRoozekrans/Rag.NET/issues/1081)) ([fb79a12](https://github.com/MarcelRoozekrans/Rag.NET/commit/fb79a1243014aa43f8f9f66657233315c5bfb8d2))


### Bug Fixes

* **deps:** update dependency langchain-core to v1.8.3 ([#1076](https://github.com/MarcelRoozekrans/Rag.NET/issues/1076)) ([f46f379](https://github.com/MarcelRoozekrans/Rag.NET/commit/f46f379364b42aff01990e16f6d8a8aed9c47c4c))
* **deps:** update dependency langchain-core to v1.8.4 ([#1086](https://github.com/MarcelRoozekrans/Rag.NET/issues/1086)) ([6467469](https://github.com/MarcelRoozekrans/Rag.NET/commit/646746988504f1095619e7e195fa626dea85ee36))

## [1.10.4](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.10.3...v1.10.4) (2026-11-21)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.8.2 ([#1065](https://github.com/MarcelRoozekrans/Rag.NET/issues/1065)) ([13895ba](https://github.com/MarcelRoozekrans/Rag.NET/commit/13895baed1e33c2b9fb591a75f3a2f8345f19a88))

## [1.10.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.10.2...v1.10.3) (2026-11-19)


### Bug Fixes

* **deps:** update dependency numpy to v2.5.5 ([#1060](https://github.com/MarcelRoozekrans/Rag.NET/issues/1060)) ([984e657](https://github.com/MarcelRoozekrans/Rag.NET/commit/984e6571d2e6c1aaf1f169744eb5a89de8ae37b5))

## [1.10.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.10.1...v1.10.2) (2026-11-18)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.8.1 ([#1058](https://github.com/MarcelRoozekrans/Rag.NET/issues/1058)) ([eb4ce9a](https://github.com/MarcelRoozekrans/Rag.NET/commit/eb4ce9a0c32eba6d7bffb35eb2ecac732aab3f8f))

## [1.10.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.10.0...v1.10.1) (2026-11-18)


### Bug Fixes

* **build:** embed PDBs in each DLL instead of shipping .snupkg ([#1030](https://github.com/MarcelRoozekrans/Rag.NET/issues/1030)) ([#1041](https://github.com/MarcelRoozekrans/Rag.NET/issues/1041)) ([355518b](https://github.com/MarcelRoozekrans/Rag.NET/commit/355518b20a2f60f3dcd10a654ba894cd2d980ca1))

## [1.10.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.9.2...v1.10.0) (2026-11-18)


### Features

* **ci:** check the public API of every package before it ships ([#1040](https://github.com/MarcelRoozekrans/Rag.NET/issues/1040)) ([2dc18b1](https://github.com/MarcelRoozekrans/Rag.NET/commit/2dc18b119ab6d141c107924170db0254c754c674))


### Bug Fixes

* **deps:** update dependency llama-index-core to v0.14.26 ([#1051](https://github.com/MarcelRoozekrans/Rag.NET/issues/1051)) ([caee90e](https://github.com/MarcelRoozekrans/Rag.NET/commit/caee90eaeba569a835df76a77c2c324dc375dd69))

## [1.9.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.9.1...v1.9.2) (2026-11-16)


### Bug Fixes

* **deps:** make the net10.0 Renovate pins match NuGet versions ([#1034](https://github.com/MarcelRoozekrans/Rag.NET/issues/1034)) ([8472528](https://github.com/MarcelRoozekrans/Rag.NET/commit/84725287f226f0423f4affe32106d7f5035594e1))
* **deps:** update dependency onnxruntime to v1.32.0 ([#1035](https://github.com/MarcelRoozekrans/Rag.NET/issues/1035)) ([13618a3](https://github.com/MarcelRoozekrans/Rag.NET/commit/13618a37e51180ba5f737e9f0905962aa3c73060))

## [1.9.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.9.0...v1.9.1) (2026-11-15)


### Bug Fixes

* bound a stalled Airtable or Bitbucket content stream by HttpClient.Timeout per read ([#1020](https://github.com/MarcelRoozekrans/Rag.NET/issues/1020)) ([39346b5](https://github.com/MarcelRoozekrans/Rag.NET/commit/39346b5d41f0abbde63ab510cc255249bb482a28))
* **ingestion:** report a store timeout during provider ingestion as StorageFailed ([#1024](https://github.com/MarcelRoozekrans/Rag.NET/issues/1024)) ([114f7d7](https://github.com/MarcelRoozekrans/Rag.NET/commit/114f7d77eec38c931f2a859386208784ee36c0d1))

## [1.9.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.8.4...v1.9.0) (2026-11-15)


### Features

* **reranking:** load SentencePiece cross-encoders such as bge-reranker-v2-m3 ([#1007](https://github.com/MarcelRoozekrans/Rag.NET/issues/1007)) ([81adcd9](https://github.com/MarcelRoozekrans/Rag.NET/commit/81adcd92144e87071368361a79dc7c333cc0038f)), closes [#926](https://github.com/MarcelRoozekrans/Rag.NET/issues/926)


### Bug Fixes

* **web:** bound a response body that stalls after its headers by HttpClient.Timeout ([#1016](https://github.com/MarcelRoozekrans/Rag.NET/issues/1016)) ([23966ba](https://github.com/MarcelRoozekrans/Rag.NET/commit/23966ba0ed0a7e3b0149dd93307dcb43dccceb6b)), closes [#1009](https://github.com/MarcelRoozekrans/Rag.NET/issues/1009)

## [1.8.4](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.8.3...v1.8.4) (2026-11-15)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.5.0 ([#990](https://github.com/MarcelRoozekrans/Rag.NET/issues/990)) ([ed74afa](https://github.com/MarcelRoozekrans/Rag.NET/commit/ed74afa289e9b439febe099a50bbeb90bfe252c8))
* **web:** disallow a host whose robots.txt is unreachable, and report it, per RFC 9309 2.3 ([#1010](https://github.com/MarcelRoozekrans/Rag.NET/issues/1010)) ([cd6f05a](https://github.com/MarcelRoozekrans/Rag.NET/commit/cd6f05aada88888239e778f8a3c3def45728bed4))

## [1.8.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.8.2...v1.8.3) (2026-11-15)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.8.0 ([#1011](https://github.com/MarcelRoozekrans/Rag.NET/issues/1011)) ([e314f8b](https://github.com/MarcelRoozekrans/Rag.NET/commit/e314f8b42d304096c80d29295281f84e69016726))

## [1.8.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.8.1...v1.8.2) (2026-11-14)


### Bug Fixes

* **web:** read robots.txt per RFC 9309 section 2.2 and honour Crawl-delay ([#999](https://github.com/MarcelRoozekrans/Rag.NET/issues/999)) ([ffa4f24](https://github.com/MarcelRoozekrans/Rag.NET/commit/ffa4f24d4cc15f667697c03815d8fb0c1e2cd563))

## [1.8.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.8.0...v1.8.1) (2026-11-14)


### Bug Fixes

* **deps:** update Microsoft.ML.Tokenizers to 3.0.0 and lift the 2.x hold ([#994](https://github.com/MarcelRoozekrans/Rag.NET/issues/994)) ([d98e80d](https://github.com/MarcelRoozekrans/Rag.NET/commit/d98e80d451ee8500dd7e3773c00b60a5c92145cf))

## [1.8.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.7.0...v1.8.0) (2026-11-14)


### Features

* **azureaisearch:** support TokenCredential authentication ([#973](https://github.com/MarcelRoozekrans/Rag.NET/issues/973)) ([f1ab2c4](https://github.com/MarcelRoozekrans/Rag.NET/commit/f1ab2c4f4bb65307a2b390b97ea09474afdd7d16))


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.7 ([#986](https://github.com/MarcelRoozekrans/Rag.NET/issues/986)) ([ddcda7a](https://github.com/MarcelRoozekrans/Rag.NET/commit/ddcda7a704cca7271cf53120132f8533d83a66f0))
* **retrieval:** fail a query when a call is refused, instead of answering it degraded ([#983](https://github.com/MarcelRoozekrans/Rag.NET/issues/983)) ([1923f5d](https://github.com/MarcelRoozekrans/Rag.NET/commit/1923f5d1745d760c5575594fb753c64eba891132))
* **security:** keep every RagOptions property through prompt hardening ([#985](https://github.com/MarcelRoozekrans/Rag.NET/issues/985)) ([13ea324](https://github.com/MarcelRoozekrans/Rag.NET/commit/13ea32479d43e6ddff375a5d85562bc2566ba3be)), closes [#945](https://github.com/MarcelRoozekrans/Rag.NET/issues/945)
* **security:** stop shipping a vulnerable WebUtilities with Security.AspNetCore ([#976](https://github.com/MarcelRoozekrans/Rag.NET/issues/976)) ([1c304fc](https://github.com/MarcelRoozekrans/Rag.NET/commit/1c304fc224cb765709884fae881a06966e1921fb))

## [1.7.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.6.0...v1.7.0) (2026-11-11)


### Features

* add net11.0 target ([#961](https://github.com/MarcelRoozekrans/Rag.NET/issues/961)) ([5a6d1d6](https://github.com/MarcelRoozekrans/Rag.NET/commit/5a6d1d654a3c976594f95da8df5da631f0badad7))

## [1.6.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.5.0...v1.6.0) (2026-11-10)


### Features

* **core:** let AskAsync take full RetrievalOptions through RagOptions.Retrieval ([#946](https://github.com/MarcelRoozekrans/Rag.NET/issues/946)) ([0ce125a](https://github.com/MarcelRoozekrans/Rag.NET/commit/0ce125a64f372f9a87d8526f8cde2ad922f327f9))


### Bug Fixes

* **ingestion:** stop a document when a call is refused, instead of ingesting it degraded ([#950](https://github.com/MarcelRoozekrans/Rag.NET/issues/950)) ([68a00b2](https://github.com/MarcelRoozekrans/Rag.NET/commit/68a00b2f041c391feca3c7c923e9cb77adab15f1))

## [1.5.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.4.1...v1.5.0) (2026-11-09)


### Features

* **core:** mark deliberate refusals so model-call failures stop reporting as StorageFailed ([#941](https://github.com/MarcelRoozekrans/Rag.NET/issues/941)) ([a4229da](https://github.com/MarcelRoozekrans/Rag.NET/commit/a4229dac755bba9bbdf9e9140bb72386566a1243))

## [1.4.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.4.0...v1.4.1) (2026-11-09)


### Bug Fixes

* **data-providers:** report a failed provider entry with its real error, not StorageFailed ([#936](https://github.com/MarcelRoozekrans/Rag.NET/issues/936)) ([6e0f132](https://github.com/MarcelRoozekrans/Rag.NET/commit/6e0f13240d968f395372d298d716a630db660e27)), closes [#930](https://github.com/MarcelRoozekrans/Rag.NET/issues/930)

## [1.4.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.10...v1.4.0) (2026-11-08)


### Features

* **web:** scope sitemap and crawler walks, plus a rijksoverheid.nl demo ([#925](https://github.com/MarcelRoozekrans/Rag.NET/issues/925)) ([5cd298e](https://github.com/MarcelRoozekrans/Rag.NET/commit/5cd298e5df340b5f589436cb95aec251782b13a4))

## [1.3.10](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.9...v1.3.10) (2026-11-08)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.6 ([#923](https://github.com/MarcelRoozekrans/Rag.NET/issues/923)) ([ed6c4df](https://github.com/MarcelRoozekrans/Rag.NET/commit/ed6c4dfa1b17528adf608e0cd36300ba761bbe24))

## [1.3.9](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.8...v1.3.9) (2026-11-07)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.5 ([#921](https://github.com/MarcelRoozekrans/Rag.NET/issues/921)) ([ac4ce33](https://github.com/MarcelRoozekrans/Rag.NET/commit/ac4ce33c4d702714b3016758a3de30067c0f3000))

## [1.3.8](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.7...v1.3.8) (2026-11-06)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.4 ([#913](https://github.com/MarcelRoozekrans/Rag.NET/issues/913)) ([ea3b68c](https://github.com/MarcelRoozekrans/Rag.NET/commit/ea3b68c3e0b6cab82ec6df4e616fbf80913c832e))

## [1.3.7](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.6...v1.3.7) (2026-11-02)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.3 ([#906](https://github.com/MarcelRoozekrans/Rag.NET/issues/906)) ([f878464](https://github.com/MarcelRoozekrans/Rag.NET/commit/f87846481f90224cba57c66d971f6a1b59502ec3))

## [1.3.6](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.5...v1.3.6) (2026-11-01)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.2 ([#904](https://github.com/MarcelRoozekrans/Rag.NET/issues/904)) ([00cc0e0](https://github.com/MarcelRoozekrans/Rag.NET/commit/00cc0e0902c13a103c7ef1a15f73b48f06e4315d))

## [1.3.5](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.4...v1.3.5) (2026-11-01)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.1 ([#897](https://github.com/MarcelRoozekrans/Rag.NET/issues/897)) ([8b514fd](https://github.com/MarcelRoozekrans/Rag.NET/commit/8b514fd23cc48cda1f6c7e927cac16a507fd7fff))

## [1.3.4](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.3...v1.3.4) (2026-10-30)


### Bug Fixes

* avoid boxing and loop LINQ flagged by ZeroAlloc.Analyzers 1.12 ([#893](https://github.com/MarcelRoozekrans/Rag.NET/issues/893)) ([56f6f58](https://github.com/MarcelRoozekrans/Rag.NET/commit/56f6f588526b1e267b27ffb8d7d58d2a5d2803c3))

## [1.3.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.2...v1.3.3) (2026-10-30)


### Bug Fixes

* **deps:** update dependency onnxruntime to v1.31.1 ([#890](https://github.com/MarcelRoozekrans/Rag.NET/issues/890)) ([b11e2e4](https://github.com/MarcelRoozekrans/Rag.NET/commit/b11e2e4e80242dcd465464f9d7e3eeabf449a08a))

## [1.3.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.1...v1.3.2) (2026-10-25)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.7.0 ([#870](https://github.com/MarcelRoozekrans/Rag.NET/issues/870)) ([f8f3bf8](https://github.com/MarcelRoozekrans/Rag.NET/commit/f8f3bf884979105c5f4e8579bac87766d37e9eda))

## [1.3.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.3.0...v1.3.1) (2026-10-24)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.4.1 ([#859](https://github.com/MarcelRoozekrans/Rag.NET/issues/859)) ([c307ace](https://github.com/MarcelRoozekrans/Rag.NET/commit/c307aceebf061cd1b8d9a01d2e09f7155175ee46))
* **deps:** update dependency langchain-core to v1.6.13 ([#860](https://github.com/MarcelRoozekrans/Rag.NET/issues/860)) ([1efd7dd](https://github.com/MarcelRoozekrans/Rag.NET/commit/1efd7dd0a48707d582d1e7e929ff421a8a957bfb))

## [1.3.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.2.0...v1.3.0) (2026-10-22)


### Features

* **parsers:** make factory-registered parsers replaceable and let the Azure parser take formats over ([#847](https://github.com/MarcelRoozekrans/Rag.NET/issues/847)) ([2aeb2b0](https://github.com/MarcelRoozekrans/Rag.NET/commit/2aeb2b0b42e272c21006efae5a292cfd88141044))

## [1.2.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.1.3...v1.2.0) (2026-10-22)


### Features

* **parsers:** add an Azure Document Intelligence parser for non-PDF formats ([#839](https://github.com/MarcelRoozekrans/Rag.NET/issues/839)) ([227c422](https://github.com/MarcelRoozekrans/Rag.NET/commit/227c42257c78863f72d549e5d7d7a4c6aaf09c6f))

## [1.1.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.1.2...v1.1.3) (2026-10-20)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.12 ([#825](https://github.com/MarcelRoozekrans/Rag.NET/issues/825)) ([4d0ad52](https://github.com/MarcelRoozekrans/Rag.NET/commit/4d0ad52661bc51e778aea2dc154fd910f8d08b61))

## [1.1.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.1.1...v1.1.2) (2026-10-18)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.11 ([#822](https://github.com/MarcelRoozekrans/Rag.NET/issues/822)) ([af4dd09](https://github.com/MarcelRoozekrans/Rag.NET/commit/af4dd090b6b56335b90fb105fa17d2a116260c5a))

## [1.1.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.1.0...v1.1.1) (2026-10-18)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.4.0 ([#817](https://github.com/MarcelRoozekrans/Rag.NET/issues/817)) ([72600a4](https://github.com/MarcelRoozekrans/Rag.NET/commit/72600a47d1734f3e8eb21b622a6aa74836dd671d))

## [1.1.0](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.13...v1.1.0) (2026-10-16)


### Features

* **brand:** add the Rag.NET brand mark, a sibling of Minos.NET ([#798](https://github.com/MarcelRoozekrans/Rag.NET/issues/798)) ([93c6241](https://github.com/MarcelRoozekrans/Rag.NET/commit/93c62412b1f6e7d8eb3bcbc3ec9078199804d3ac))


### Bug Fixes

* **release:** derive the tag's version when the publish checks out the tag ([#801](https://github.com/MarcelRoozekrans/Rag.NET/issues/801)) ([6e55122](https://github.com/MarcelRoozekrans/Rag.NET/commit/6e551226053e0e1ab72d96eee8cdd0b76967744f))

## [1.0.13](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.12...v1.0.13) (2026-10-16)


### Bug Fixes

* **deps:** lift System.Security.Cryptography.Pkcs to the patched 10.0.13 ([#796](https://github.com/MarcelRoozekrans/Rag.NET/issues/796)) ([b823092](https://github.com/MarcelRoozekrans/Rag.NET/commit/b823092d7f37d86696edbfea83e55857ee3a293d))
* **deps:** update dependency langchain-core to v1.6.10 ([#787](https://github.com/MarcelRoozekrans/Rag.NET/issues/787)) ([0519e9a](https://github.com/MarcelRoozekrans/Rag.NET/commit/0519e9af16476284845362bf4a060d6fae158aaa))

## [1.0.12](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.11...v1.0.12) (2026-10-15)


### Bug Fixes

* **deps:** update dependency numpy to v2.5.4 ([#786](https://github.com/MarcelRoozekrans/Rag.NET/issues/786)) ([49ef9fe](https://github.com/MarcelRoozekrans/Rag.NET/commit/49ef9fe66f75552014bc7bcefcee67784a5c82ed))

## [1.0.11](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.10...v1.0.11) (2026-10-12)


### Bug Fixes

* **deps:** update dependency tokenizers to v0.23.3 ([#780](https://github.com/MarcelRoozekrans/Rag.NET/issues/780)) ([7bf8073](https://github.com/MarcelRoozekrans/Rag.NET/commit/7bf8073ad07cb5cc772e85d338867c491940320b))

## [1.0.10](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.9...v1.0.10) (2026-10-12)


### Bug Fixes

* **deps:** update dependency onnxruntime to v1.31.0 ([#778](https://github.com/MarcelRoozekrans/Rag.NET/issues/778)) ([c0fa757](https://github.com/MarcelRoozekrans/Rag.NET/commit/c0fa7578b8b5ef27e8a8e5b76c4ff1019cdd57e4))

## [1.0.9](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.8...v1.0.9) (2026-10-11)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.8 ([#771](https://github.com/MarcelRoozekrans/Rag.NET/issues/771)) ([cfc8ce6](https://github.com/MarcelRoozekrans/Rag.NET/commit/cfc8ce68d6ac79f4e30c97610c0470aff6142de4))
* **deps:** update dependency langchain-core to v1.6.9 ([#775](https://github.com/MarcelRoozekrans/Rag.NET/issues/775)) ([2f96810](https://github.com/MarcelRoozekrans/Rag.NET/commit/2f96810d859d2d72b481fdf495e3d54894e8bac3))

## [1.0.8](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.7...v1.0.8) (2026-10-09)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.7 ([#753](https://github.com/MarcelRoozekrans/Rag.NET/issues/753)) ([07e823a](https://github.com/MarcelRoozekrans/Rag.NET/commit/07e823ad7b27a0a1a47c72a16acdcb9f5c857899))

## [1.0.7](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.6...v1.0.7) (2026-10-07)


### Bug Fixes

* **deps:** update dependency langchain-text-splitters to v1.1.3 ([#740](https://github.com/MarcelRoozekrans/Rag.NET/issues/740)) ([a3e022a](https://github.com/MarcelRoozekrans/Rag.NET/commit/a3e022a76f9f8a310e39351355e9538a6100b7a8))

## [1.0.6](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.5...v1.0.6) (2026-10-04)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.3.0 ([#736](https://github.com/MarcelRoozekrans/Rag.NET/issues/736)) ([0399fb1](https://github.com/MarcelRoozekrans/Rag.NET/commit/0399fb1806f90b7ceb9ccbe5bab35737ff964ce8))

## [1.0.5](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.4...v1.0.5) (2026-10-02)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.6 ([#726](https://github.com/MarcelRoozekrans/Rag.NET/issues/726)) ([6f85f35](https://github.com/MarcelRoozekrans/Rag.NET/commit/6f85f35e7a67acf0760c651248d95700fe08e7d0))

## [1.0.4](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.3...v1.0.4) (2026-09-29)


### Bug Fixes

* **deps:** update dependency langchain-core to v1.6.5 ([#700](https://github.com/MarcelRoozekrans/Rag.NET/issues/700)) ([e222f18](https://github.com/MarcelRoozekrans/Rag.NET/commit/e222f18a071c206aa6e911152425a4d352a0c03b))

## [1.0.3](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.2...v1.0.3) (2026-09-29)


### Bug Fixes

* **deps:** update dependency haystack-ai to v3.2.0 ([#718](https://github.com/MarcelRoozekrans/Rag.NET/issues/718)) ([573f839](https://github.com/MarcelRoozekrans/Rag.NET/commit/573f839a171bbe17a3524715ec0a42ff9ad38b78))
* **deps:** update dependency llama-index-core to v0.14.25 ([#701](https://github.com/MarcelRoozekrans/Rag.NET/issues/701)) ([b679d64](https://github.com/MarcelRoozekrans/Rag.NET/commit/b679d642383a5142e1af3d66200c2ef1e2551568))

## [1.0.2](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.1...v1.0.2) (2026-09-16)


### Bug Fixes

* **docs:** the front page listed 18 of 36 pages, and published the backlog ([#652](https://github.com/MarcelRoozekrans/Rag.NET/issues/652)) ([b0dcdd3](https://github.com/MarcelRoozekrans/Rag.NET/commit/b0dcdd3e70fe4859ca20800b125c6d61c6828027))

## [1.0.1](https://github.com/MarcelRoozekrans/Rag.NET/compare/v1.0.0...v1.0.1) (2026-09-16)


### Bug Fixes

* **docs:** the package catalogue named eight packages that do not exist ([#648](https://github.com/MarcelRoozekrans/Rag.NET/issues/648)) ([dea654a](https://github.com/MarcelRoozekrans/Rag.NET/commit/dea654a6baa418446bda2e2ea82bbf479efa8f93))
* **docs:** thirteen pages published to live URLs the sidebar never named ([#647](https://github.com/MarcelRoozekrans/Rag.NET/issues/647)) ([c38a471](https://github.com/MarcelRoozekrans/Rag.NET/commit/c38a4711212876e2c7e3596d2182f57e5bce2925))

## 1.0.0 (2026-09-15)


### ⚠ BREAKING CHANGES

* **websearch:** TavilyWebSearch's constructor no longer takes an API key, and TavilySearchRequest no longer has an ApiKey property. Callers using AddTavilyWebSearch are unaffected.
* **abstractions:** let a native hybrid declare its fused score scale ([#530](https://github.com/MarcelRoozekrans/Rag.NET/issues/530)) (#531)
* **metadata:** throw on a corrupt metadata blob instead of reading it as empty ([#521](https://github.com/MarcelRoozekrans/Rag.NET/issues/521)) (#527)
* **redis:** store, return and filter on chunk metadata ([#513](https://github.com/MarcelRoozekrans/Rag.NET/issues/513)) (#522)
* **azureaisearch:** derive the document key, fixing duplicate writes and enabling keyed reads ([#518](https://github.com/MarcelRoozekrans/Rag.NET/issues/518))
* **core:** report a failed model call as ModelCallFailed, not StorageFailed ([#508](https://github.com/MarcelRoozekrans/Rag.NET/issues/508))
* **graphrag:** delete the PageRank-blend local search, keep its figures reproducible ([#408](https://github.com/MarcelRoozekrans/Rag.NET/issues/408))
* **dataproviders:** `ProviderIngestionResult.Ingested`, `.Skipped`, `.Failed` and `.Deleted` are now `IReadOnlyList<ProviderEntryOutcome>` instead of `int`. The counts are available unchanged as `IngestedCount`, `SkippedCount`, `FailedCount` and `DeletedCount`. Every call site fails to compile rather than changing meaning silently.
* **vectorstores:** IVectorStore declares InitializeAsync. It has a default no-op body, so existing external implementations keep compiling and behaving identically, and the five in-repo stores that already had the method matched its signature exactly.
* **di:** named pipelines — one container, several isolated RAG pipelines ([#342](https://github.com/MarcelRoozekrans/Rag.NET/issues/342)) (#381)
* **security:** split SQLite audit logging into its own package ([#339](https://github.com/MarcelRoozekrans/Rag.NET/issues/339)) (#376)
* **retrieval:** apply MetadataFilter to the BM25 arm of client-side hybrid ([#350](https://github.com/MarcelRoozekrans/Rag.NET/issues/350)) (#372)
* **raptor:** floor the cluster count on level size ([#345](https://github.com/MarcelRoozekrans/Rag.NET/issues/345)) (#351)
* **raptor:** RaptorRetrievalMode.Boost and RaptorRetrievalMode.Filter now issue their vector-store query at CandidateMultiplier x TopK (default 3x) instead of TopK. Retrieval cost for those two modes rises accordingly, and both can now return results they previously could not. Blend, the default, is unaffected. Set RaptorRetrievalOptions.CandidateMultiplier = 1.0 to restore the previous behaviour exactly.
* **raptor:** RaptorOptions.TreeScope defaults to Corpus instead of PerDocument. Corpus scope requires a leaf store: any existing UseRaptor(...) call that does not pass leafStorePath now throws ArgumentException at registration. Fix by either passing leafStorePath (and referencing Rag.NET.Raptor.Store) to adopt the new default, or by setting TreeScope = RaptorTreeScope.PerDocument explicitly to keep the previous behaviour unchanged.
* **graphrag:** finish Microsoft's local search — retire the blend, add conversation history ([#323](https://github.com/MarcelRoozekrans/Rag.NET/issues/323))
* **graphrag:** give the graph's chunks their own store ([#312](https://github.com/MarcelRoozekrans/Rag.NET/issues/312))
* **graph:** fold entity keys in .NET, and index the relationship lookups ([#304](https://github.com/MarcelRoozekrans/Rag.NET/issues/304))
* **graphrag:** debounce community detection, and add an explicit rebuild ([#302](https://github.com/MarcelRoozekrans/Rag.NET/issues/302))
* **graphrag:** default PageRankWeight to 0, which the measurement says costs nothing ([#296](https://github.com/MarcelRoozekrans/Rag.NET/issues/296))
* **graphrag:** GraphLocalSearchBehavior returns the candidates it previously discarded. Local search over a multi-document corpus now returns substantially more results -- three times as many over the measured slice -- and the ranking below the top changes, since chunks that were dropped now take their place by score. A caller that sized anything on the shortened list, or pinned retrieval output from UseGraphRag(), will see both move.
* **graphrag:** UseAuditLog and AddRagDiagnostics no longer register IAnswerEngine, and UseAuditLog no longer registers ChatAnswerEngine or AuditAnswerEngineDecorator by their concrete types. Resolving IAnswerEngine yields the registered engine, undecorated; resolve ComposedAnswerEngine for the engine the pipeline answers with. Compositions in which ConfigureResilience, UseCostBudgeting, UseRateLimiting or UseFallbackChain decorated nothing used to run with the feature quietly absent and now throw when the pipeline is resolved.
* **builder:** UseAuditLog and AddRagDiagnostics no longer register IAnswerEngine, and UseAuditLog no longer registers ChatAnswerEngine or AuditAnswerEngineDecorator by their concrete types. Resolving IAnswerEngine yields the registered engine, undecorated; resolve ComposedAnswerEngine for the engine the pipeline answers with. Compositions in which ConfigureResilience, UseCostBudgeting, UseRateLimiting or UseFallbackChain decorated nothing used to run with the feature quietly absent and now throw when the pipeline is resolved.
* **builder:** UseRaptor, UseGraphRag and UseMindMapExtraction place their behaviours ([#221](https://github.com/MarcelRoozekrans/Rag.NET/issues/221))
* **retrieval:** `RagBuilder.UseMmr()` is removed. Drop the call — `new RetrievalOptions { UseMmr = true }` is and always was what activates MMR.
* **graph:** community detection returns a different partition for a given seed. The refinement is randomised, so `RandomSeed` still fixes the result exactly, but a partition recorded against an earlier version will not reproduce.
* **graph:** `Rag.NET.Graph.Algorithms.Leiden` is renamed to `LouvainWithRefinement` and `LeidenOptions` to `LouvainWithRefinementOptions`; `Rag.NET.GraphRag.GraphRagOptions.Leiden` is renamed to `CommunityDetection`. The old names remain as `[Obsolete]` forwarders that delegate to the new ones, so existing code compiles with a deprecation warning rather than breaking.
* **quality:** MultiHop-RAG, and the six shipping defects that running it found ([#168](https://github.com/MarcelRoozekrans/Rag.NET/issues/168))
* **ci:** publish to nuget.org with Trusted Publishing instead of a stored key ([#148](https://github.com/MarcelRoozekrans/Rag.NET/issues/148))
* **options:** make every configure callback able to configure something ([#144](https://github.com/MarcelRoozekrans/Rag.NET/issues/144))
* **reranking:** stop the reranker silently deciding how many chunks an answer uses ([#145](https://github.com/MarcelRoozekrans/Rag.NET/issues/145))
* **gmail:** the query was never applied, and the options could not be set at all ([#141](https://github.com/MarcelRoozekrans/Rag.NET/issues/141))
* **mcp:** the HTTP transport served everything unauthenticated by default ([#131](https://github.com/MarcelRoozekrans/Rag.NET/issues/131))
* **graphrag:** delete Mode, a public setting nothing ever read ([#125](https://github.com/MarcelRoozekrans/Rag.NET/issues/125))
* **chunking:** fold TokenAware and Semantic into Rag.NET.Chunking
* **dataproviders:** merge the four Graph connectors into Rag.NET.DataProviders.Microsoft365

### Features

* **ablation:** hold the hybrid cell's RRF to the library's, and find the weights differed ([#463](https://github.com/MarcelRoozekrans/Rag.NET/issues/463)) ([3b77fc9](https://github.com/MarcelRoozekrans/Rag.NET/commit/3b77fc9a25da35e2862271b4a8509e577d097209))
* **ablation:** measure ArguAna HyDE at 0.45506, falsifying a prediction made before the run ([#443](https://github.com/MarcelRoozekrans/Rag.NET/issues/443)) ([d4d4d39](https://github.com/MarcelRoozekrans/Rag.NET/commit/d4d4d39829f58d1708fbb52a9bb2320bd417646f))
* **ablation:** measure ArguAna reranking at 0.40621, retiring "parity predicts the sign" ([#446](https://github.com/MarcelRoozekrans/Rag.NET/issues/446)) ([9313487](https://github.com/MarcelRoozekrans/Rag.NET/commit/931348721e5d54db67c9f6bd8df2d132b1adc04b))
* **ablation:** measure FiQA HyDE at 0.34683, and correct what SciFact's cell was read to mean ([#442](https://github.com/MarcelRoozekrans/Rag.NET/issues/442)) ([05943ff](https://github.com/MarcelRoozekrans/Rag.NET/commit/05943fff9a1cf4e83ae9c33edbcf0c5172b8c809))
* **ablation:** measure hybrid BM25 on three corpora, refuting the ArguAna fragmentation explanation ([#451](https://github.com/MarcelRoozekrans/Rag.NET/issues/451)) ([b3e7473](https://github.com/MarcelRoozekrans/Rag.NET/commit/b3e7473bfcd93dd108d68abbbecbd2eb87ab2ea3))
* **ablation:** measure HyDE and reranking over Rag.NET's own chunking ([#433](https://github.com/MarcelRoozekrans/Rag.NET/issues/433)) ([e492334](https://github.com/MarcelRoozekrans/Rag.NET/commit/e4923341851de044a1d16171a9ca332011fb95ec))
* **ablation:** measure late chunking on three corpora, and fix the MaxTokens defect it exposed ([#452](https://github.com/MarcelRoozekrans/Rag.NET/issues/452)) ([d7d2066](https://github.com/MarcelRoozekrans/Rag.NET/commit/d7d206666c18ab256eda41610ba0c1f3a13551ef))
* **ablation:** measure self-query with a real model, and be wrong about which half wins ([#469](https://github.com/MarcelRoozekrans/Rag.NET/issues/469)) ([518e1cf](https://github.com/MarcelRoozekrans/Rag.NET/commit/518e1cf76b53f90a60ba85dd6fd6ef9784ed4a89))
* **ablation:** measure SPLADE on three corpora — the technique sweep is complete ([#461](https://github.com/MarcelRoozekrans/Rag.NET/issues/461)) ([bca0154](https://github.com/MarcelRoozekrans/Rag.NET/commit/bca015449c099176a9f9c56ed0c893a1dea827ad))
* **ablation:** measure tag-filtered retrieval, and give the cell a target instead of a score ([#466](https://github.com/MarcelRoozekrans/Rag.NET/issues/466)) ([e576a9a](https://github.com/MarcelRoozekrans/Rag.NET/commit/e576a9a695c15d375e57244cef38485e8ca9e3de))
* **ablation:** wire the SPLADE cell and pin its model; measurement postponed ([#458](https://github.com/MarcelRoozekrans/Rag.NET/issues/458)) ([55fffda](https://github.com/MarcelRoozekrans/Rag.NET/commit/55fffdafab05c9aada3fd71de4cbce46a93612bc))
* **abstractions:** IGuidProvider, so minted identifiers can be asserted ([#386](https://github.com/MarcelRoozekrans/Rag.NET/issues/386)) ([b81063f](https://github.com/MarcelRoozekrans/Rag.NET/commit/b81063f737eff3db5aac4b8bd4ea9b22aa7ac23b))
* **abstractions:** let a native hybrid declare its fused score scale ([#530](https://github.com/MarcelRoozekrans/Rag.NET/issues/530)) ([#531](https://github.com/MarcelRoozekrans/Rag.NET/issues/531)) ([5d62f58](https://github.com/MarcelRoozekrans/Rag.NET/commit/5d62f58b05cac56b4f8171c727329f0494e72ff0))
* **arms:** make the engine arms comparable, and measure them ([#429](https://github.com/MarcelRoozekrans/Rag.NET/issues/429)) ([1a4d536](https://github.com/MarcelRoozekrans/Rag.NET/commit/1a4d53649bef55baf6ced5f50b3984db7116a06c))
* **arms:** pin mapreduce at 0.6483 -- a null result, and the clause closes ([#431](https://github.com/MarcelRoozekrans/Rag.NET/issues/431)) ([8b2e012](https://github.com/MarcelRoozekrans/Rag.NET/commit/8b2e0124e7266ea40906f58d62e270cf739b33e1))
* **azureaisearch:** add Azure AI Search semantic ranking ([#328](https://github.com/MarcelRoozekrans/Rag.NET/issues/328)) ([#536](https://github.com/MarcelRoozekrans/Rag.NET/issues/536)) ([f5870bd](https://github.com/MarcelRoozekrans/Rag.NET/commit/f5870bdfac2fa0d4b37522a489781cb87a189efc))
* **azureaisearch:** derive the document key, fixing duplicate writes and enabling keyed reads ([#518](https://github.com/MarcelRoozekrans/Rag.NET/issues/518)) ([526380c](https://github.com/MarcelRoozekrans/Rag.NET/commit/526380cf62106eb533509848ecd500c32dbef50f))
* **benchmarks:** cache and replay real GraphRAG community reports ([#172](https://github.com/MarcelRoozekrans/Rag.NET/issues/172)) ([#225](https://github.com/MarcelRoozekrans/Rag.NET/issues/225)) ([a6af1e5](https://github.com/MarcelRoozekrans/Rag.NET/commit/a6af1e55d47db286d51e9ffb434ac136606acf78))
* **benchmarks:** exercise mind-map and conversation memory, emptying 6.2.1's allowlist ([#481](https://github.com/MarcelRoozekrans/Rag.NET/issues/481)) ([c04d19d](https://github.com/MarcelRoozekrans/Rag.NET/commit/c04d19d24e3e9e32d7c980b21f4f9c29471e15cb))
* **benchmarks:** let the extraction tool walk the whole corpus, not just the slice ([#206](https://github.com/MarcelRoozekrans/Rag.NET/issues/206)) ([83c3141](https://github.com/MarcelRoozekrans/Rag.NET/commit/83c31416dec67c502481721ad8fee117f5c42742))
* **benchmarks:** local-search ablations — the blend is the whole cost, the walk adds no recall ([#242](https://github.com/MarcelRoozekrans/Rag.NET/issues/242)) ([61fbce8](https://github.com/MarcelRoozekrans/Rag.NET/commit/61fbce80f44bdf9e22d47baf25ed6416dd44013c))
* **benchmarks:** measure deep research, after its first run measured nothing and looked clean ([#476](https://github.com/MarcelRoozekrans/Rag.NET/issues/476)) ([2342df3](https://github.com/MarcelRoozekrans/Rag.NET/commit/2342df318270770cc30d584e675c770e481dac78))
* **benchmarks:** measure metadata extraction on two corpora, and find the run already paid for ([#471](https://github.com/MarcelRoozekrans/Rag.NET/issues/471)) ([b014217](https://github.com/MarcelRoozekrans/Rag.NET/commit/b014217d3f61898703de72549d2e11082b279cd6))
* **benchmarks:** measure what the gleaning pass adds, and find it earns its call ([#618](https://github.com/MarcelRoozekrans/Rag.NET/issues/618)) ([19ec2a9](https://github.com/MarcelRoozekrans/Rag.NET/commit/19ec2a9d4937e4cbe0816d8dddb53d1e283e5124))
* **benchmarks:** Phase 5.2.2 — does GraphRAG help answers? Local hurts, global helps on entity questions ([#241](https://github.com/MarcelRoozekrans/Rag.NET/issues/241) fixed on the way) ([#245](https://github.com/MarcelRoozekrans/Rag.NET/issues/245)) ([2ae5ccc](https://github.com/MarcelRoozekrans/Rag.NET/commit/2ae5ccc808c547fd20b3e4255933416039fba0a8))
* **benchmarks:** pilot metadata extraction, and find a silent coverage gap before funding it ([#470](https://github.com/MarcelRoozekrans/Rag.NET/issues/470)) ([e2d5f39](https://github.com/MarcelRoozekrans/Rag.NET/commit/e2d5f39cff64929c446dba13b51f8d94ed8db6f9))
* **benchmarks:** price the five LLM features by counting calls, and fix a defect it found ([#467](https://github.com/MarcelRoozekrans/Rag.NET/issues/467)) ([232f201](https://github.com/MarcelRoozekrans/Rag.NET/commit/232f20195812010e3572e1b06da5013dc3416eac))
* **benchmarks:** record ChatResponse.Usage, so a paid run can say what it cost ([#200](https://github.com/MarcelRoozekrans/Rag.NET/issues/200)) ([#273](https://github.com/MarcelRoozekrans/Rag.NET/issues/273)) ([aa082cd](https://github.com/MarcelRoozekrans/Rag.NET/commit/aa082cd5f0074d63dd489eea381e529fe15a6682))
* **benchmarks:** run the self-query pilot against a real model, and correct two of my claims ([#468](https://github.com/MarcelRoozekrans/Rag.NET/issues/468)) ([f95455d](https://github.com/MarcelRoozekrans/Rag.NET/commit/f95455d560f627a7afb433b5829c9d3a7c189a70))
* **benchmarks:** the depth-matched dense control, and depth costs nothing ([#232](https://github.com/MarcelRoozekrans/Rag.NET/issues/232)) ([#234](https://github.com/MarcelRoozekrans/Rag.NET/issues/234)) ([36888d9](https://github.com/MarcelRoozekrans/Rag.NET/commit/36888d9ac13e64d7c4711c17e0636e97c86f53af))
* **benchmarks:** the whole-corpus GraphRAG comparative run, and GraphRAG does not help ([#173](https://github.com/MarcelRoozekrans/Rag.NET/issues/173)) ([#229](https://github.com/MarcelRoozekrans/Rag.NET/issues/229)) ([9ce35f3](https://github.com/MarcelRoozekrans/Rag.NET/commit/9ce35f375e81e827d0c1a3f91f199ee3dfe540f2))
* **bench:** scope RAGNET_BEIR_LONG_RUNS to named datasets ([#439](https://github.com/MarcelRoozekrans/Rag.NET/issues/439)) ([f66b167](https://github.com/MarcelRoozekrans/Rag.NET/commit/f66b16778ee5557629cee38e1704e455de93120f))
* **box:** migrate Box connector from Box.V2 3.26.0 to Box.V2.Core 10.16.0 ([#70](https://github.com/MarcelRoozekrans/Rag.NET/issues/70)) ([8032b88](https://github.com/MarcelRoozekrans/Rag.NET/commit/8032b88e2403f9b9da2b881e32680901d73ddfcf))
* **build:** refuse a VSTest filter that Microsoft.Testing.Platform will ignore ([#529](https://github.com/MarcelRoozekrans/Rag.NET/issues/529)) ([#540](https://github.com/MarcelRoozekrans/Rag.NET/issues/540)) ([08f39f9](https://github.com/MarcelRoozekrans/Rag.NET/commit/08f39f9fe8b13b8d012abe88b785f07a255e1f3c))
* **chroma:** read chunks by key, adding the /get endpoint that made it possible ([#516](https://github.com/MarcelRoozekrans/Rag.NET/issues/516)) ([0e7bf93](https://github.com/MarcelRoozekrans/Rag.NET/commit/0e7bf93a5cfd5755d320e3fba9d6df6cb4447def))
* **chunking:** exercise the templates on a real document; discharge three allowlist entries ([#462](https://github.com/MarcelRoozekrans/Rag.NET/issues/462)) ([1f00770](https://github.com/MarcelRoozekrans/Rag.NET/commit/1f0077019d59ce351b6549e5d95c1da2265065da))
* **ci:** configure Renovate to batch non-major bumps and split majors ([bcf7eb8](https://github.com/MarcelRoozekrans/Rag.NET/commit/bcf7eb8a1c74a26fa5c87bdb6c62d0f413e0487c))
* **ci:** publish to nuget.org with Trusted Publishing instead of a stored key ([#148](https://github.com/MarcelRoozekrans/Rag.NET/issues/148)) ([0302a73](https://github.com/MarcelRoozekrans/Rag.NET/commit/0302a739adc4c158bc3aaadab81908aada1ede0f))
* **conventions:** Milestone 6.0 — the inventory: every package and every Done feature names what exercises it, or its owner ([#251](https://github.com/MarcelRoozekrans/Rag.NET/issues/251)) ([e44f309](https://github.com/MarcelRoozekrans/Rag.NET/commit/e44f3090db7b9e68d319a4421bb7337e94f42944))
* **conventions:** the ledger gains `integration`, and 25 packages leave the allowlist ([#266](https://github.com/MarcelRoozekrans/Rag.NET/issues/266)) ([0b23135](https://github.com/MarcelRoozekrans/Rag.NET/commit/0b23135c948e8ffaee75470f2c84955385e002ef))
* **core:** report a failed model call as ModelCallFailed, not StorageFailed ([#508](https://github.com/MarcelRoozekrans/Rag.NET/issues/508)) ([cba4c2b](https://github.com/MarcelRoozekrans/Rag.NET/commit/cba4c2b45cfbd3cd18223153bdd56339bf48bc04))
* **dataproviders:** name the entries an ingestion run touched, not just how many ([#395](https://github.com/MarcelRoozekrans/Rag.NET/issues/395)) ([#399](https://github.com/MarcelRoozekrans/Rag.NET/issues/399)) ([d9bc4af](https://github.com/MarcelRoozekrans/Rag.NET/commit/d9bc4af2d4c1637f4562cafe6392a25d263884c9))
* **dataproviders:** stop at the first error when asked to ([#388](https://github.com/MarcelRoozekrans/Rag.NET/issues/388)) ([91feacf](https://github.com/MarcelRoozekrans/Rag.NET/commit/91feacf99fa3d7ee2fca0e545fd9f536490f6abe))
* **di:** named pipelines — one container, several isolated RAG pipelines ([#342](https://github.com/MarcelRoozekrans/Rag.NET/issues/342)) ([#381](https://github.com/MarcelRoozekrans/Rag.NET/issues/381)) ([15dd2b6](https://github.com/MarcelRoozekrans/Rag.NET/commit/15dd2b662d05562017b817e964e12ad7a8431775))
* **docs:** publish the documentation site, and fix four links that pointed at an empty org ([#628](https://github.com/MarcelRoozekrans/Rag.NET/issues/628)) ([4137a96](https://github.com/MarcelRoozekrans/Rag.NET/commit/4137a96ef933eb5ea74c86db210705826b38ea3c))
* **docs:** say what exercises all 29 remaining Done features, including where nothing does ([#635](https://github.com/MarcelRoozekrans/Rag.NET/issues/635)) ([b9868d0](https://github.com/MarcelRoozekrans/Rag.NET/commit/b9868d026481f8d4c6b8bd97c3f950371a01768d))
* **dx:** three requested papercuts — heading-only chunks, tool-result sources, Failed count ([#378](https://github.com/MarcelRoozekrans/Rag.NET/issues/378)) ([4c97933](https://github.com/MarcelRoozekrans/Rag.NET/commit/4c97933cb6e003ce45acf166c24a6753d1ce7503))
* **graph:** batch reads and relationship provenance for local search ([#320](https://github.com/MarcelRoozekrans/Rag.NET/issues/320)) ([9cf1228](https://github.com/MarcelRoozekrans/Rag.NET/commit/9cf1228cc781e375a90690357f008560fbf5b161))
* **graph:** implement Leiden's refinement, and name it Leiden again ([#186](https://github.com/MarcelRoozekrans/Rag.NET/issues/186)) ([55e735d](https://github.com/MarcelRoozekrans/Rag.NET/commit/55e735d5eaf35c122852a0b241df4a4564c628b2))
* **graphrag:** debounce community detection, and add an explicit rebuild ([#302](https://github.com/MarcelRoozekrans/Rag.NET/issues/302)) ([e7a6cb7](https://github.com/MarcelRoozekrans/Rag.NET/commit/e7a6cb7c1022c30f88958c4b9bf021c2ad638454))
* **graphrag:** delete the PageRank-blend local search, keep its figures reproducible ([#408](https://github.com/MarcelRoozekrans/Rag.NET/issues/408)) ([c3e4aa9](https://github.com/MarcelRoozekrans/Rag.NET/commit/c3e4aa943c65e6e5ca23b5f1486a61432f147c38))
* **graphrag:** finish Microsoft's local search — retire the blend, add conversation history ([#323](https://github.com/MarcelRoozekrans/Rag.NET/issues/323)) ([ad8586f](https://github.com/MarcelRoozekrans/Rag.NET/commit/ad8586f0c9d11b970ce5d4b05036ffa65b00fc75))
* **graphrag:** generate community reports in parallel, bounded and deterministic ([#226](https://github.com/MarcelRoozekrans/Rag.NET/issues/226)) ([#235](https://github.com/MarcelRoozekrans/Rag.NET/issues/235)) ([ac0d450](https://github.com/MarcelRoozekrans/Rag.NET/commit/ac0d450c745088f3b6767c3aa7f60393d235cd61))
* **graphrag:** give the graph's chunks their own store ([#312](https://github.com/MarcelRoozekrans/Rag.NET/issues/312)) ([6c6572a](https://github.com/MarcelRoozekrans/Rag.NET/commit/6c6572a1eb88439675dcf38a518e0748f552eac1))
* **graphrag:** IGraphRagSearch — local search as a search, not a re-ranker ([#321](https://github.com/MarcelRoozekrans/Rag.NET/issues/321)) ([90b2417](https://github.com/MarcelRoozekrans/Rag.NET/commit/90b24176b21e458c3dc37fc5bcd1dbab4781541b))
* **graphrag:** the local search context builder — the step that was never written ([#317](https://github.com/MarcelRoozekrans/Rag.NET/issues/317)) ([170f912](https://github.com/MarcelRoozekrans/Rag.NET/commit/170f91280d792a1e27109b7f20c90d7f023f4ea2))
* **ledger:** state what seventeen live-service packages leave unverified ([#631](https://github.com/MarcelRoozekrans/Rag.NET/issues/631)) ([6b76386](https://github.com/MarcelRoozekrans/Rag.NET/commit/6b7638610906109450588899fbb84715a83db232)), closes [#283](https://github.com/MarcelRoozekrans/Rag.NET/issues/283)
* **mcp:** close the unauthenticated write surface with a guard that cannot be forgotten ([#484](https://github.com/MarcelRoozekrans/Rag.NET/issues/484)) ([cf6a2d8](https://github.com/MarcelRoozekrans/Rag.NET/commit/cf6a2d88f4410247bed8d73cec78391e2eda2c4d))
* **mcp:** minScore on rag_retrieve and rag_ask, and a rule for what the tool surface exposes ([#161](https://github.com/MarcelRoozekrans/Rag.NET/issues/161)) ([#279](https://github.com/MarcelRoozekrans/Rag.NET/issues/279)) ([0746aea](https://github.com/MarcelRoozekrans/Rag.NET/commit/0746aea79e0488b05ccbea68fd811573d49ed947))
* **metadata:** throw on a corrupt metadata blob instead of reading it as empty ([#521](https://github.com/MarcelRoozekrans/Rag.NET/issues/521)) ([#527](https://github.com/MarcelRoozekrans/Rag.NET/issues/527)) ([f9ad2f0](https://github.com/MarcelRoozekrans/Rag.NET/commit/f9ad2f0452aeca16247e3412ca52ef88084df22d))
* **notion:** scope ingestion to a database, the last unread property from [#108](https://github.com/MarcelRoozekrans/Rag.NET/issues/108) ([#155](https://github.com/MarcelRoozekrans/Rag.NET/issues/155)) ([a324ce1](https://github.com/MarcelRoozekrans/Rag.NET/commit/a324ce1f6d2c4102e3bcc9b9063d5aa69042092a))
* **options:** implement eleven settings that documented behaviour they never had ([#112](https://github.com/MarcelRoozekrans/Rag.NET/issues/112)) ([65d354c](https://github.com/MarcelRoozekrans/Rag.NET/commit/65d354cbbc3622f852c5ce43e09c463d70b06e9b))
* **options:** validate the five builders that validated nothing ([#103](https://github.com/MarcelRoozekrans/Rag.NET/issues/103)) ([e07a81b](https://github.com/MarcelRoozekrans/Rag.NET/commit/e07a81b785390c5f1b189fee13587d03e304b23f))
* **parity:** hold the shipped HyDE path to the harness row, and discharge QueryTechniques ([#449](https://github.com/MarcelRoozekrans/Rag.NET/issues/449)) ([9ed26ff](https://github.com/MarcelRoozekrans/Rag.NET/commit/9ed26ff80676fe6b37b07aa8cb45eeec8bed04f9))
* **pgvector:** read chunks by key, so GraphRAG local search has Sources ([#510](https://github.com/MarcelRoozekrans/Rag.NET/issues/510)) ([492d8a2](https://github.com/MarcelRoozekrans/Rag.NET/commit/492d8a204e5505614f97ece08edc31656a75e2bd))
* **pinecone:** read chunks by key, constructing record ids but never parsing them ([#515](https://github.com/MarcelRoozekrans/Rag.NET/issues/515)) ([7aafc02](https://github.com/MarcelRoozekrans/Rag.NET/commit/7aafc02f8d55296d182259c1c901485c52172402))
* **providers:** record that an unchanged entry was checked, which nothing could observe ([#485](https://github.com/MarcelRoozekrans/Rag.NET/issues/485)) ([c285f1c](https://github.com/MarcelRoozekrans/Rag.NET/commit/c285f1c5a116c39c6a4296dd173355549853cf75))
* **qdrant:** read chunks by key, through the payload rather than the point id ([#511](https://github.com/MarcelRoozekrans/Rag.NET/issues/511)) ([2bd6f90](https://github.com/MarcelRoozekrans/Rag.NET/commit/2bd6f9020057a5537c9836bdb199ca1a2ea96cab))
* **quality:** MultiHop-RAG, and the six shipping defects that running it found ([#168](https://github.com/MarcelRoozekrans/Rag.NET/issues/168)) ([3b9a610](https://github.com/MarcelRoozekrans/Rag.NET/commit/3b9a61092e3ea5a7ae9e902a38bbd5ba606824ac))
* **quality:** TREC-COVID, and the single-session cost sweep that was owed ([#164](https://github.com/MarcelRoozekrans/Rag.NET/issues/164)) ([ac09061](https://github.com/MarcelRoozekrans/Rag.NET/commit/ac09061b47cfbe1bee934f953f9e3120f0da0ce2))
* **raptor:** cluster over the corpus, not one document at a time ([#331](https://github.com/MarcelRoozekrans/Rag.NET/issues/331), [#332](https://github.com/MarcelRoozekrans/Rag.NET/issues/332), [#333](https://github.com/MarcelRoozekrans/Rag.NET/issues/333)) ([#340](https://github.com/MarcelRoozekrans/Rag.NET/issues/340)) ([c461475](https://github.com/MarcelRoozekrans/Rag.NET/commit/c461475d7168341b33d6a20d9e9bc37656be19b4))
* **raptor:** make deletion reach the leaves, so deleted content stops coming back ([#486](https://github.com/MarcelRoozekrans/Rag.NET/issues/486)) ([bc56507](https://github.com/MarcelRoozekrans/Rag.NET/commit/bc56507371365e1e61c5da8d3fb68a4c273b6c31))
* **raptor:** stop the corpus tree accumulating a fresh copy of its postings every rebuild ([#488](https://github.com/MarcelRoozekrans/Rag.NET/issues/488)) ([9835bdc](https://github.com/MarcelRoozekrans/Rag.NET/commit/9835bdc4be30b9d8cbd4c37364e4a79c5b84b15e))
* **redis:** read chunks by key, straight from the hash ([#512](https://github.com/MarcelRoozekrans/Rag.NET/issues/512)) ([72f9667](https://github.com/MarcelRoozekrans/Rag.NET/commit/72f966771a1de86021d4350fe569b561c17f9f79))
* **redis:** store, return and filter on chunk metadata ([#513](https://github.com/MarcelRoozekrans/Rag.NET/issues/513)) ([#522](https://github.com/MarcelRoozekrans/Rag.NET/issues/522)) ([6480fd0](https://github.com/MarcelRoozekrans/Rag.NET/commit/6480fd07262a4806716a81e40560f9b832dd7ce6))
* **retrieval:** bound retrieved context by length, not just by chunk count ([#151](https://github.com/MarcelRoozekrans/Rag.NET/issues/151)) ([c9e9f80](https://github.com/MarcelRoozekrans/Rag.NET/commit/c9e9f8019f8417a78e35aafb1efe3ac76e3658a0))
* **storage:** IChunkLookup — read chunks by identity, not by similarity ([#319](https://github.com/MarcelRoozekrans/Rag.NET/issues/319)) ([3a9a85c](https://github.com/MarcelRoozekrans/Rag.NET/commit/3a9a85cb304fe73442fe2be6d343809d8eefb222))
* **vectorstores:** add a Redis (RediSearch) vector store ([#152](https://github.com/MarcelRoozekrans/Rag.NET/issues/152)) ([21fb4ee](https://github.com/MarcelRoozekrans/Rag.NET/commit/21fb4ee6b8e4b5d9369d6c55d53c1055307de86d))
* **vectorstores:** create the collection on first use ([#353](https://github.com/MarcelRoozekrans/Rag.NET/issues/353)) ([#384](https://github.com/MarcelRoozekrans/Rag.NET/issues/384)) ([865f28b](https://github.com/MarcelRoozekrans/Rag.NET/commit/865f28b4ab24a861b0c5d73eecc9ad7b326c1bc0))
* **weaviate:** read chunks by key, and add the escaping guard a mutation exposed ([#514](https://github.com/MarcelRoozekrans/Rag.NET/issues/514)) ([f59a866](https://github.com/MarcelRoozekrans/Rag.NET/commit/f59a866630bf7d46ae370e92bf65bf28eaf57138))
* **web:** SitemapDataProvider can skip URLs by prefix or regex ([#252](https://github.com/MarcelRoozekrans/Rag.NET/issues/252)) ([#271](https://github.com/MarcelRoozekrans/Rag.NET/issues/271)) ([66328de](https://github.com/MarcelRoozekrans/Rag.NET/commit/66328de159edc47de5803364a890c19379c0b12e))


### Bug Fixes

* **answer-engines:** make MapReduce's refusal sentinel a token, not an English phrase ([#596](https://github.com/MarcelRoozekrans/Rag.NET/issues/596)) ([#597](https://github.com/MarcelRoozekrans/Rag.NET/issues/597)) ([f1879f8](https://github.com/MarcelRoozekrans/Rag.NET/commit/f1879f809c44e0861be01a79e8c2d0462fc278db))
* **api:** refuse to map endpoints when the authentication middleware is missing ([#210](https://github.com/MarcelRoozekrans/Rag.NET/issues/210)) ([c54d978](https://github.com/MarcelRoozekrans/Rag.NET/commit/c54d978de4e50c6c1a1f46c92a5d2ed1fb33d32d))
* **arms:** give every engine arm the judge's extraction contract ([#418](https://github.com/MarcelRoozekrans/Rag.NET/issues/418)) ([e756387](https://github.com/MarcelRoozekrans/Rag.NET/commit/e7563873cd2aab50327dc9ef95a1e8dbfdb730e3))
* **azure-search:** move the semantic ranker to the path that carries text ([#539](https://github.com/MarcelRoozekrans/Rag.NET/issues/539)) ([#545](https://github.com/MarcelRoozekrans/Rag.NET/issues/545)) ([9ba598c](https://github.com/MarcelRoozekrans/Rag.NET/commit/9ba598ca7bbfa42ce9d8a59c9eab5b726609765d))
* **azureaisearch:** stop narrowing vector recall below Azure's own default ([#328](https://github.com/MarcelRoozekrans/Rag.NET/issues/328)) ([#374](https://github.com/MarcelRoozekrans/Rag.NET/issues/374)) ([8e28b46](https://github.com/MarcelRoozekrans/Rag.NET/commit/8e28b46f9f5069855179840575efd04994149b86))
* **beir:** print a command the build will actually run ([#601](https://github.com/MarcelRoozekrans/Rag.NET/issues/601)) ([be10bb7](https://github.com/MarcelRoozekrans/Rag.NET/commit/be10bb72d91b427c23def5c7cf374ae50723eb0a))
* **benchmarks:** key the embedding cache on the model revision, not just the model name ([#613](https://github.com/MarcelRoozekrans/Rag.NET/issues/613)) ([e7d7ed5](https://github.com/MarcelRoozekrans/Rag.NET/commit/e7d7ed5b624ec8082e1e304ac16f836b160ee6bc)), closes [#607](https://github.com/MarcelRoozekrans/Rag.NET/issues/607)
* **benchmarks:** the GraphRag cell printed a --filter matching zero tests ([#228](https://github.com/MarcelRoozekrans/Rag.NET/issues/228)) ([cc1a737](https://github.com/MarcelRoozekrans/Rag.NET/commit/cc1a7374b8c1ce015903fc708e1d2e93de0834e4))
* **bm25:** let the index assign its own doc ids, which was three silent failures ([#491](https://github.com/MarcelRoozekrans/Rag.NET/issues/491)) ([94a3d86](https://github.com/MarcelRoozekrans/Rag.NET/commit/94a3d86dd4e0badd1264eca38f2fbc49bf802461))
* **builder:** decorations stop depending on registration order ([#195](https://github.com/MarcelRoozekrans/Rag.NET/issues/195)) ([#222](https://github.com/MarcelRoozekrans/Rag.NET/issues/222)) ([c7a1ceb](https://github.com/MarcelRoozekrans/Rag.NET/commit/c7a1ceb2f8aaba56a1adedda75d429e56c0a140d))
* **builder:** let UseShadow chain, make AddFirst idempotent, finish two doc notes ([#219](https://github.com/MarcelRoozekrans/Rag.NET/issues/219)) ([eaba6e5](https://github.com/MarcelRoozekrans/Rag.NET/commit/eaba6e569c816e80ef689606a76bb6cb02e6246b))
* **builder:** UseRaptor, UseGraphRag and UseMindMapExtraction place their behaviours ([#221](https://github.com/MarcelRoozekrans/Rag.NET/issues/221)) ([5a9ee7d](https://github.com/MarcelRoozekrans/Rag.NET/commit/5a9ee7da3dcadb671331ca69d42daf4e89d56c86))
* **core:** reject an explicitly configured CostBudgetOptions.DatabasePath ([7512a3b](https://github.com/MarcelRoozekrans/Rag.NET/commit/7512a3b2b03a4025696ba26167eac8e3ee43528e))
* **dataproviders:** say when Full cleanup was asked for and cannot run ([#394](https://github.com/MarcelRoozekrans/Rag.NET/issues/394)) ([#398](https://github.com/MarcelRoozekrans/Rag.NET/issues/398)) ([6180ab1](https://github.com/MarcelRoozekrans/Rag.NET/commit/6180ab198d28020991bc1b7b7de8039fd9b39cdd))
* **dataproviders:** stop cleanup deleting documents the provider failed to list ([#400](https://github.com/MarcelRoozekrans/Rag.NET/issues/400)) ([#402](https://github.com/MarcelRoozekrans/Rag.NET/issues/402)) ([af0bf5d](https://github.com/MarcelRoozekrans/Rag.NET/commit/af0bf5d37c04c8b3fcb7468f26157325c3f7f51a))
* **deps:** pin Semantic Kernel below 1.79.0, and publish the Phase 5.1 cost matrix ([#135](https://github.com/MarcelRoozekrans/Rag.NET/issues/135)) ([9e8c710](https://github.com/MarcelRoozekrans/Rag.NET/commit/9e8c7105e4a5084f43c00b35d128862d292d9041))
* **deps:** pin SSH.NET past GHSA-q939-rpr3-3284 ([#183](https://github.com/MarcelRoozekrans/Rag.NET/issues/183)) ([c7f0cb7](https://github.com/MarcelRoozekrans/Rag.NET/commit/c7f0cb74c6cd971df474f9d98bd63acfd77ffcf5))
* **deps:** update dependency haystack-ai to v3.1.0 ([#411](https://github.com/MarcelRoozekrans/Rag.NET/issues/411)) ([3a982d5](https://github.com/MarcelRoozekrans/Rag.NET/commit/3a982d59a54b2c4f1b5d183a3c5b35187571317c))
* **deps:** update dependency haystack-ai to v3.1.1 ([#479](https://github.com/MarcelRoozekrans/Rag.NET/issues/479)) ([111a605](https://github.com/MarcelRoozekrans/Rag.NET/commit/111a605f2a0943024277f88acadfbfd6adb705e5))
* **deps:** update dependency langchain-core to v1.5.4 ([#227](https://github.com/MarcelRoozekrans/Rag.NET/issues/227)) ([9f3605c](https://github.com/MarcelRoozekrans/Rag.NET/commit/9f3605ca79fec42c189a90d9035614c2e3c571a4))
* **deps:** update dependency langchain-core to v1.5.5 ([#303](https://github.com/MarcelRoozekrans/Rag.NET/issues/303)) ([a322258](https://github.com/MarcelRoozekrans/Rag.NET/commit/a322258185fc4ec75b055a7444bb32ddcc148c52))
* **deps:** update dependency langchain-core to v1.5.6 ([#334](https://github.com/MarcelRoozekrans/Rag.NET/issues/334)) ([c36b49d](https://github.com/MarcelRoozekrans/Rag.NET/commit/c36b49d3f079c19a97530040028a1e941317dc5c))
* **deps:** update dependency langchain-core to v1.6.0 ([#357](https://github.com/MarcelRoozekrans/Rag.NET/issues/357)) ([9d7a78a](https://github.com/MarcelRoozekrans/Rag.NET/commit/9d7a78a323bb8862836b653bfc508e7d97a0793d))
* **deps:** update dependency langchain-core to v1.6.1 ([#428](https://github.com/MarcelRoozekrans/Rag.NET/issues/428)) ([a5bdf3f](https://github.com/MarcelRoozekrans/Rag.NET/commit/a5bdf3f23a4601d639ee18e2ff0ec5a073aac071))
* **deps:** update dependency langchain-core to v1.6.2 ([#500](https://github.com/MarcelRoozekrans/Rag.NET/issues/500)) ([9baeb01](https://github.com/MarcelRoozekrans/Rag.NET/commit/9baeb01e4ff58e0f10ea079e899d3e8d18ce9b0a))
* **deps:** update dependency langchain-core to v1.6.3 ([#623](https://github.com/MarcelRoozekrans/Rag.NET/issues/623)) ([46a803d](https://github.com/MarcelRoozekrans/Rag.NET/commit/46a803d59e0d06d4b501341ac1e4031f84a192d2))
* **deps:** update dependency llama-index-core to v0.14.24 ([#358](https://github.com/MarcelRoozekrans/Rag.NET/issues/358)) ([dacec25](https://github.com/MarcelRoozekrans/Rag.NET/commit/dacec256b129e957cae56dedb18535cbbd420fc6))
* **deps:** update dependency numpy to v2.5.2 ([#167](https://github.com/MarcelRoozekrans/Rag.NET/issues/167)) ([a0e21c9](https://github.com/MarcelRoozekrans/Rag.NET/commit/a0e21c9225d4ce9f0b132fc2d983e3ee84fecc33))
* **deps:** update dependency numpy to v2.5.3 ([#532](https://github.com/MarcelRoozekrans/Rag.NET/issues/532)) ([fe2514d](https://github.com/MarcelRoozekrans/Rag.NET/commit/fe2514d7a0e6ea75e565cc126fe70c6fe15c9288))
* **deps:** update dependency onnxruntime to v1.29.0 ([#335](https://github.com/MarcelRoozekrans/Rag.NET/issues/335)) ([0e9d124](https://github.com/MarcelRoozekrans/Rag.NET/commit/0e9d12431041aa43dd874005f23aad58e1f228a7))
* **deps:** update dependency onnxruntime to v1.30.0 ([#595](https://github.com/MarcelRoozekrans/Rag.NET/issues/595)) ([0ff4009](https://github.com/MarcelRoozekrans/Rag.NET/commit/0ff4009bdbcffe8b5048799fe19d8cb0e4917bc1))
* **deps:** update dependency tokenizers to v0.23.2 ([#480](https://github.com/MarcelRoozekrans/Rag.NET/issues/480)) ([0fa65a4](https://github.com/MarcelRoozekrans/Rag.NET/commit/0fa65a4e48accb3f071d776ca807dbb53dfd7323))
* **deps:** update react monorepo to v19 ([#50](https://github.com/MarcelRoozekrans/Rag.NET/issues/50)) ([fc5e653](https://github.com/MarcelRoozekrans/Rag.NET/commit/fc5e653b322765d7ffacd348e360f3d1cafab686))
* **di:** a named pipeline inherits the host's root singletons ([#390](https://github.com/MarcelRoozekrans/Rag.NET/issues/390)) ([#391](https://github.com/MarcelRoozekrans/Rag.NET/issues/391)) ([2c63d48](https://github.com/MarcelRoozekrans/Rag.NET/commit/2c63d48a67c88802f8965c06383ec61befe4d631))
* **di:** forward on first Get, not while the factory is being built ([#397](https://github.com/MarcelRoozekrans/Rag.NET/issues/397)) ([29a7cdc](https://github.com/MarcelRoozekrans/Rag.NET/commit/29a7cdcf8a5f66866790643d20e388d6cefda1a6))
* **di:** forward the host's root singletons lazily, not on first Get ([#400](https://github.com/MarcelRoozekrans/Rag.NET/issues/400)) ([#403](https://github.com/MarcelRoozekrans/Rag.NET/issues/403)) ([82257da](https://github.com/MarcelRoozekrans/Rag.NET/commit/82257da05c2c1d518315c79e98734f9e6b1bccbe))
* **docs:** normalise nine `Delivered` sections so the exercise guard can see them ([#450](https://github.com/MarcelRoozekrans/Rag.NET/issues/450)) ([784d3b5](https://github.com/MarcelRoozekrans/Rag.NET/commit/784d3b5c6010b3118048decdd47071f5a381db8b))
* **docs:** RagResponse exposes Answer, not Text ([#84](https://github.com/MarcelRoozekrans/Rag.NET/issues/84)) ([1bf6146](https://github.com/MarcelRoozekrans/Rag.NET/commit/1bf6146da612bbd0d3c231b4c4495bf274c534c1))
* **flare:** stop a terminal system prompt from making FLARE loop, and re-arm the harness guard ([#419](https://github.com/MarcelRoozekrans/Rag.NET/issues/419)) ([5022181](https://github.com/MarcelRoozekrans/Rag.NET/commit/50221812e4ff6fcf52ac17a3f26f82e96dcd2a69))
* **gmail:** the query was never applied, and the options could not be set at all ([#141](https://github.com/MarcelRoozekrans/Rag.NET/issues/141)) ([95354d9](https://github.com/MarcelRoozekrans/Rag.NET/commit/95354d9fc2292d680bcc6719cc2a1c9b5dccd30d)), closes [#108](https://github.com/MarcelRoozekrans/Rag.NET/issues/108)
* **graph:** fold entity keys in .NET, and index the relationship lookups ([#304](https://github.com/MarcelRoozekrans/Rag.NET/issues/304)) ([0c0727e](https://github.com/MarcelRoozekrans/Rag.NET/commit/0c0727e7e268979eab8a43ca37ec8eb31c2c7ffb))
* **graphrag:** bound the relationship weight the model returns ([#209](https://github.com/MarcelRoozekrans/Rag.NET/issues/209)) ([#223](https://github.com/MarcelRoozekrans/Rag.NET/issues/223)) ([02a4475](https://github.com/MarcelRoozekrans/Rag.NET/commit/02a4475e4ed92c09be19d36fe49a38fb0be854b5))
* **graphrag:** default PageRankWeight to 0, which the measurement says costs nothing ([#296](https://github.com/MarcelRoozekrans/Rag.NET/issues/296)) ([d3e5ef3](https://github.com/MarcelRoozekrans/Rag.NET/commit/d3e5ef3e5abf11bba629178869a19b485c3b18ce))
* **graphrag:** extract the JSON models actually return, not only the fenced form ([#121](https://github.com/MarcelRoozekrans/Rag.NET/issues/121)) ([c8593e2](https://github.com/MarcelRoozekrans/Rag.NET/commit/c8593e2234c8d3e8eb921f2328fa166b1d363543))
* **graphrag:** local search deduplicates on (DocumentId, ChunkIndex), not the index alone ([#231](https://github.com/MarcelRoozekrans/Rag.NET/issues/231)) ([90c2f61](https://github.com/MarcelRoozekrans/Rag.NET/commit/90c2f6140665ca758e80f137c6e372e838b40a5f)), closes [#230](https://github.com/MarcelRoozekrans/Rag.NET/issues/230)
* **graphrag:** stop the in-memory graph default from being silent ([#298](https://github.com/MarcelRoozekrans/Rag.NET/issues/298)) ([#599](https://github.com/MarcelRoozekrans/Rag.NET/issues/599)) ([e0f3bfd](https://github.com/MarcelRoozekrans/Rag.NET/commit/e0f3bfd9303415b314c15f15abf4841ac94965d2))
* **html:** document-order sections, and href handling options ([#375](https://github.com/MarcelRoozekrans/Rag.NET/issues/375), [#371](https://github.com/MarcelRoozekrans/Rag.NET/issues/371)) ([#385](https://github.com/MarcelRoozekrans/Rag.NET/issues/385)) ([8349b77](https://github.com/MarcelRoozekrans/Rag.NET/commit/8349b77a47b6acb884189e4b9a8d82cd311b89f7))
* **ingestion:** infer the content type from the filename before assuming text ([#132](https://github.com/MarcelRoozekrans/Rag.NET/issues/132)) ([738bc7a](https://github.com/MarcelRoozekrans/Rag.NET/commit/738bc7a30ab506d4b74cd79f3748a2507a87f911))
* **ingestion:** make ChunkIndex unique within a document ([#52](https://github.com/MarcelRoozekrans/Rag.NET/issues/52)) ([d3447be](https://github.com/MarcelRoozekrans/Rag.NET/commit/d3447be847e1e13a802b9ee0a77f7af4f1a8e35d))
* **mapreduce:** stop a caller's system prompt reshaping the refusal sentinel ([#430](https://github.com/MarcelRoozekrans/Rag.NET/issues/430)) ([ced43ab](https://github.com/MarcelRoozekrans/Rag.NET/commit/ced43abb331310280cfa8c3687c15c9f02364536))
* **mcp:** the HTTP transport served everything unauthenticated by default ([#131](https://github.com/MarcelRoozekrans/Rag.NET/issues/131)) ([4c4aab8](https://github.com/MarcelRoozekrans/Rag.NET/commit/4c4aab8416c498b7e8b5e4a00be0a43de9ef8546))
* **metadata:** write created_at and updated_at as typed dates, not formatted strings ([#456](https://github.com/MarcelRoozekrans/Rag.NET/issues/456)) ([0e1e33f](https://github.com/MarcelRoozekrans/Rag.NET/commit/0e1e33fca630fedeac91acc941582fc294f19a48))
* **options:** make every configure callback able to configure something ([#144](https://github.com/MarcelRoozekrans/Rag.NET/issues/144)) ([2dac0ec](https://github.com/MarcelRoozekrans/Rag.NET/commit/2dac0ec9a8a75504b3b73f44dbca17c92ba3c56c))
* **packaging:** repair pack-validate after Phase 4.6 ([#67](https://github.com/MarcelRoozekrans/Rag.NET/issues/67)) ([91d339b](https://github.com/MarcelRoozekrans/Rag.NET/commit/91d339bf9dff2c65dadeab0329d11840d0e5897e))
* **qdrant:** migrate dense search to QueryAsync — main is red ([fd49796](https://github.com/MarcelRoozekrans/Rag.NET/commit/fd49796db54dce8c09b768cc351d7ddb6d055f6b))
* **qdrant:** migrate the dense search to QueryAsync ([18fec71](https://github.com/MarcelRoozekrans/Rag.NET/commit/18fec71d5051c5fc4fcc087a1f39c5e0a8920266))
* **raptor:** floor the cluster count on level size ([#345](https://github.com/MarcelRoozekrans/Rag.NET/issues/345)) ([#351](https://github.com/MarcelRoozekrans/Rag.NET/issues/351)) ([bb4c11c](https://github.com/MarcelRoozekrans/Rag.NET/commit/bb4c11c7d2282acee1df45bdcf457f7f4c0f53a0))
* **raptor:** over-fetch before Boost and Filter, and schedule phase 6.2.4 ([#344](https://github.com/MarcelRoozekrans/Rag.NET/issues/344)) ([4164ab9](https://github.com/MarcelRoozekrans/Rag.NET/commit/4164ab974e10a951540aabecc7dc47a960a0e655))
* **raptor:** reject a fit that comes apart, and be wrong about why it came apart ([#499](https://github.com/MarcelRoozekrans/Rag.NET/issues/499)) ([c452ef1](https://github.com/MarcelRoozekrans/Rag.NET/commit/c452ef1d669ab4ab23b2bc1753920e98b14b4c22))
* **raptor:** scale the GMM variance floor to the data, and record what that does not fix ([#489](https://github.com/MarcelRoozekrans/Rag.NET/issues/489)) ([863238d](https://github.com/MarcelRoozekrans/Rag.NET/commit/863238dc8033a5acab6a98ac19ba17f93b624192))
* **release:** state the version rules, and record that the release PR arrives unchecked ([#149](https://github.com/MarcelRoozekrans/Rag.NET/issues/149)) ([05caa1b](https://github.com/MarcelRoozekrans/Rag.NET/commit/05caa1be8f2d7040d14041080bda91a2bd6ccd84))
* **reranking:** stop the reranker silently deciding how many chunks an answer uses ([#145](https://github.com/MarcelRoozekrans/Rag.NET/issues/145)) ([32e3962](https://github.com/MarcelRoozekrans/Rag.NET/commit/32e3962a7eaf40bd1d6e5ffc4fe47682bc7b2a58))
* **resilience:** a TimeProvider seam, and the shipped default's back-off finally runs ([#263](https://github.com/MarcelRoozekrans/Rag.NET/issues/263)) ([#267](https://github.com/MarcelRoozekrans/Rag.NET/issues/267)) ([dd46d14](https://github.com/MarcelRoozekrans/Rag.NET/commit/dd46d1443866845acc86b411a1f6f3414e8800a2))
* **resilience:** forward IHybridSearchable so decoration stops hiding it ([#544](https://github.com/MarcelRoozekrans/Rag.NET/issues/544)) ([#549](https://github.com/MarcelRoozekrans/Rag.NET/issues/549)) ([9b28309](https://github.com/MarcelRoozekrans/Rag.NET/commit/9b283096a1134b02d8ef6bd17a821f424bdc4aa9))
* **resilience:** treat a provider error response as the provider failing, not the caller ([#147](https://github.com/MarcelRoozekrans/Rag.NET/issues/147)) ([5a1addc](https://github.com/MarcelRoozekrans/Rag.NET/commit/5a1addc1f6bc15647a41cd00a75e31c49f06285b))
* **retrieval:** apply MetadataFilter to the BM25 arm of client-side hybrid ([#350](https://github.com/MarcelRoozekrans/Rag.NET/issues/350)) ([#372](https://github.com/MarcelRoozekrans/Rag.NET/issues/372)) ([7dd9381](https://github.com/MarcelRoozekrans/Rag.NET/commit/7dd9381232ec71ff5847e156c0dfca7e6fed04d1))
* **retrieval:** cap the deep research page at TopK, by rank rather than by score ([#494](https://github.com/MarcelRoozekrans/Rag.NET/issues/494)) ([0b08187](https://github.com/MarcelRoozekrans/Rag.NET/commit/0b08187b9317d73f6e147a8eace97f7fd656509c))
* **retrieval:** delete UseMmr(), which gated nothing, and correct the docs ([#218](https://github.com/MarcelRoozekrans/Rag.NET/issues/218)) ([c073994](https://github.com/MarcelRoozekrans/Rag.NET/commit/c0739946837ab3fb51d5db44e7ca4d1230fdea31)), closes [#190](https://github.com/MarcelRoozekrans/Rag.NET/issues/190)
* satisfy MA0002/MA0074 introduced by Meziantou.Analyzer 3.0.139 ([#109](https://github.com/MarcelRoozekrans/Rag.NET/issues/109)) ([022c645](https://github.com/MarcelRoozekrans/Rag.NET/commit/022c6452b46f03b0adfa7128d9ba0d848a48ce5d))
* **search,vision:** CJK bigram tokenisation and a configurable OCR language ([#299](https://github.com/MarcelRoozekrans/Rag.NET/issues/299)) ([#305](https://github.com/MarcelRoozekrans/Rag.NET/issues/305)) ([f9842c1](https://github.com/MarcelRoozekrans/Rag.NET/commit/f9842c1dd5e179c0287d26b6ace866bcae80e86f))
* **storage:** SQLite's busy timeout is 0, so concurrent writers spun instead of queueing ([#641](https://github.com/MarcelRoozekrans/Rag.NET/issues/641)) ([14be59f](https://github.com/MarcelRoozekrans/Rag.NET/commit/14be59f88570ffca120811eea8111bcdaa19f297))
* **templates:** make Legal and Book chunk real documents, and take the last package off bare unit ([#637](https://github.com/MarcelRoozekrans/Rag.NET/issues/637)) ([7508355](https://github.com/MarcelRoozekrans/Rag.NET/commit/7508355f6e2e4d7c082b432020b5265de656fbb8)), closes [#636](https://github.com/MarcelRoozekrans/Rag.NET/issues/636)
* **testing:** keep Azure keys out of recorded cassettes, and capture what a proxy cannot ([#352](https://github.com/MarcelRoozekrans/Rag.NET/issues/352)) ([dc41aba](https://github.com/MarcelRoozekrans/Rag.NET/commit/dc41aba897106026547bd495c8d6efb4f31e9747)), closes [#283](https://github.com/MarcelRoozekrans/Rag.NET/issues/283)
* **vision:** translate provider failures into an exception a caller can catch ([#505](https://github.com/MarcelRoozekrans/Rag.NET/issues/505)) ([4792175](https://github.com/MarcelRoozekrans/Rag.NET/commit/4792175089050842d84a54edbc70625bf8dad558))
* **web:** normalise the crawl seed, so the seed page is not crawled twice ([#288](https://github.com/MarcelRoozekrans/Rag.NET/issues/288)) ([#292](https://github.com/MarcelRoozekrans/Rag.NET/issues/292)) ([e0b7f36](https://github.com/MarcelRoozekrans/Rag.NET/commit/e0b7f364db19349931216a7d2a334037dd4cb53d))
* **websearch:** send the Tavily key as a Bearer header, not an api_key body field ([#626](https://github.com/MarcelRoozekrans/Rag.NET/issues/626)) ([70524ae](https://github.com/MarcelRoozekrans/Rag.NET/commit/70524ae024f1b587aac303982d293d096aeafbe4)), closes [#625](https://github.com/MarcelRoozekrans/Rag.NET/issues/625)


### Performance Improvements

* **azureaisearch:** stop sleeping a second on every write ([#401](https://github.com/MarcelRoozekrans/Rag.NET/issues/401)) ([3b79e11](https://github.com/MarcelRoozekrans/Rag.NET/commit/3b79e11ced23b630ecf983260f68754330b41f70))
* **graphrag:** stop issuing two graph queries whose results were discarded ([#291](https://github.com/MarcelRoozekrans/Rag.NET/issues/291)) ([08aa53a](https://github.com/MarcelRoozekrans/Rag.NET/commit/08aa53aac6b329a91634fd45f614aac41d2efe04))
* **raptor:** select the k nearest instead of sorting every distance ([#348](https://github.com/MarcelRoozekrans/Rag.NET/issues/348)) ([#382](https://github.com/MarcelRoozekrans/Rag.NET/issues/382)) ([685ca03](https://github.com/MarcelRoozekrans/Rag.NET/commit/685ca0373fee167ccc25cc8c4986c3d34fbb9adc))
* **retrieval:** only hash the query when something will read the hash ([#211](https://github.com/MarcelRoozekrans/Rag.NET/issues/211)) ([e6b3e05](https://github.com/MarcelRoozekrans/Rag.NET/commit/e6b3e0586ca30a92f2a26cc4f1765dc057d43e30))
* **storage:** make dense search 2.5–4.3× faster, and publish the numbers ([#140](https://github.com/MarcelRoozekrans/Rag.NET/issues/140)) ([b9cb127](https://github.com/MarcelRoozekrans/Rag.NET/commit/b9cb12701ff67bd0ef1764770537a58c660931b6))
* **storage:** stop allocating the whole corpus on every dense search ([#137](https://github.com/MarcelRoozekrans/Rag.NET/issues/137)) ([53eb6bc](https://github.com/MarcelRoozekrans/Rag.NET/commit/53eb6bce7425b459b735a106daa37425eb54b2ef))


### Reverts

* **deps:** xunit v4 back to v3 — it breaks every test project on the .NET 10 SDK ([#313](https://github.com/MarcelRoozekrans/Rag.NET/issues/313)) ([d696d31](https://github.com/MarcelRoozekrans/Rag.NET/commit/d696d31b39d1db4fc9a4d19e7531d8b89ac27104))


### Miscellaneous Chores

* release 0.1.0 ([ccbdec0](https://github.com/MarcelRoozekrans/Rag.NET/commit/ccbdec0909144f3d948cf6ce00b23be881c38a81))
* set the release version to 1.0.0 ([#638](https://github.com/MarcelRoozekrans/Rag.NET/issues/638)) ([2ee8640](https://github.com/MarcelRoozekrans/Rag.NET/commit/2ee8640c3dc96d97899b7b440abc6e5c68b83ec4))


### Code Refactoring

* **chunking:** fold TokenAware and Semantic into Rag.NET.Chunking ([4aa28f6](https://github.com/MarcelRoozekrans/Rag.NET/commit/4aa28f64e9aebd51d0cf07f79022bdd3857c4f3a))
* **dataproviders:** merge the four Graph connectors into Rag.NET.DataProviders.Microsoft365 ([fc4bf77](https://github.com/MarcelRoozekrans/Rag.NET/commit/fc4bf77f6f7c4172fe388622b95fffc25220bef8))
* **graph:** Leiden is not Leiden — rename it, and fix a latent index confusion ([#181](https://github.com/MarcelRoozekrans/Rag.NET/issues/181)) ([7dfdf08](https://github.com/MarcelRoozekrans/Rag.NET/commit/7dfdf0844552be2813b515b2a98ef8d081ec2e24))
* **graphrag:** delete Mode, a public setting nothing ever read ([#125](https://github.com/MarcelRoozekrans/Rag.NET/issues/125)) ([1681edd](https://github.com/MarcelRoozekrans/Rag.NET/commit/1681eddef21467b6acad37d5e3ac284d56b3df2f))
* **security:** split SQLite audit logging into its own package ([#339](https://github.com/MarcelRoozekrans/Rag.NET/issues/339)) ([#376](https://github.com/MarcelRoozekrans/Rag.NET/issues/376)) ([f69cfc8](https://github.com/MarcelRoozekrans/Rag.NET/commit/f69cfc833fbec566cf0a9ed66784054056be8c23))

## 0.1.0 (2026-08-11)


### ⚠ BREAKING CHANGES

* **ci:** publish to nuget.org with Trusted Publishing instead of a stored key ([#148](https://github.com/MarcelRoozekrans/Rag.NET/issues/148))
* **options:** make every configure callback able to configure something ([#144](https://github.com/MarcelRoozekrans/Rag.NET/issues/144))
* **reranking:** stop the reranker silently deciding how many chunks an answer uses ([#145](https://github.com/MarcelRoozekrans/Rag.NET/issues/145))
* **gmail:** the query was never applied, and the options could not be set at all ([#141](https://github.com/MarcelRoozekrans/Rag.NET/issues/141))
* **mcp:** the HTTP transport served everything unauthenticated by default ([#131](https://github.com/MarcelRoozekrans/Rag.NET/issues/131))
* **graphrag:** delete Mode, a public setting nothing ever read ([#125](https://github.com/MarcelRoozekrans/Rag.NET/issues/125))
* **chunking:** fold TokenAware and Semantic into Rag.NET.Chunking
* **dataproviders:** merge the four Graph connectors into Rag.NET.DataProviders.Microsoft365
* **parsers:** merge Word, Excel and PowerPoint into Rag.NET.Parsers.Office
* **resilience:** extract the resilience cluster into Rag.NET.Resilience
* **storage:** extract SQLite persistence into Rag.NET.Storage.Sqlite
* **templates:** EmailChunkingOptions.RegisterParser and QAPairsChunkingOptions.RegisterParser are gone. Use UseEmailChunking(registerParser: false) and UseQAPairsChunking(registerParser: false).
* **templates:** Rag.NET.Chunking.Templates.EmailDocumentParser is now EmailTemplateDocumentParser. Free before 4.1 ships packages, expensive after.

### Features

* **abstractions:** let CostEntry represent per-page costs ([bcea8ec](https://github.com/MarcelRoozekrans/Rag.NET/commit/bcea8ecad9775a0936e86118045124846c22ab2c))
* **archive:** a read-limiting stream that bounds decompression ([e938bf3](https://github.com/MarcelRoozekrans/Rag.NET/commit/e938bf3fd47a6199ac05b139fdb8d9ea367471bb))
* **archive:** archive parser options with bomb ceilings ([f233c29](https://github.com/MarcelRoozekrans/Rag.NET/commit/f233c29b161d5e698a8b69bdf10f10016bb043c4))
* **archive:** parse zip entries through the registered parsers ([5db26d0](https://github.com/MarcelRoozekrans/Rag.NET/commit/5db26d0c7703cb4f223e0065c7f433d4c137b510))
* **box:** migrate Box connector from Box.V2 3.26.0 to Box.V2.Core 10.16.0 ([#70](https://github.com/MarcelRoozekrans/Rag.NET/issues/70)) ([8032b88](https://github.com/MarcelRoozekrans/Rag.NET/commit/8032b88e2403f9b9da2b881e32680901d73ddfcf))
* **ci:** configure Renovate to batch non-major bumps and split majors ([bcf7eb8](https://github.com/MarcelRoozekrans/Rag.NET/commit/bcf7eb8a1c74a26fa5c87bdb6c62d0f413e0487c))
* **ci:** publish to nuget.org with Trusted Publishing instead of a stored key ([#148](https://github.com/MarcelRoozekrans/Rag.NET/issues/148)) ([0302a73](https://github.com/MarcelRoozekrans/Rag.NET/commit/0302a739adc4c158bc3aaadab81908aada1ede0f))
* **data-providers:** emit metadata from the record and document connectors ([f0374db](https://github.com/MarcelRoozekrans/Rag.NET/commit/f0374db5c45567d0f815645928e7ad4d803b66f8))
* **data-providers:** phase 2.2 - connector metadata consistency ([70d7723](https://github.com/MarcelRoozekrans/Rag.NET/commit/70d7723251b1c1d6f0901199196acb008f4180f5))
* **diagnostics:** bounded trace ring buffer ([b4205a6](https://github.com/MarcelRoozekrans/Rag.NET/commit/b4205a6edb2ccac5bc601073173996a7207017e9))
* **diagnostics:** capture retrieval results and generated answers ([3c2db20](https://github.com/MarcelRoozekrans/Rag.NET/commit/3c2db201fedac357053204dd745902b16bff1729))
* **diagnostics:** collect stage timings from the existing spans ([1a405cb](https://github.com/MarcelRoozekrans/Rag.NET/commit/1a405cb5851643dd844fab0c6a254894f92178eb))
* **diagnostics:** correlate a whole query and commit its trace ([30d0e54](https://github.com/MarcelRoozekrans/Rag.NET/commit/30d0e542320357855043539219fbc2fef247302e))
* **diagnostics:** observe the assembled prompt ([22993ca](https://github.com/MarcelRoozekrans/Rag.NET/commit/22993ca824f7aa56d1cde84dd4cd022a283ae899))
* **diagnostics:** opt-in trace endpoint behind the API key ([377e222](https://github.com/MarcelRoozekrans/Rag.NET/commit/377e22261e061c910463940405cbbf476dd57902))
* **diagnostics:** record what guards and sanitisers removed ([31e161c](https://github.com/MarcelRoozekrans/Rag.NET/commit/31e161c0519d90252f1931acfb3814685ac74f1e))
* **diagnostics:** registration that decorates existing guards and sanitisers ([21d8861](https://github.com/MarcelRoozekrans/Rag.NET/commit/21d88619d437ffd8107b33266b3fc2d2f0dc61fc))
* **diagnostics:** trace collector with a single content gate ([881a326](https://github.com/MarcelRoozekrans/Rag.NET/commit/881a3264363415218dce686004de4201dc6356a5))
* **diagnostics:** trace model and capture options ([cb46bda](https://github.com/MarcelRoozekrans/Rag.NET/commit/cb46bda2bd936069c5e7230125df1acccf274455))
* **email:** depth-first traversal driver over an explicit stack ([48bedda](https://github.com/MarcelRoozekrans/Rag.NET/commit/48bedda19ead5e41e5c27ed4c12d9f5c57bf5cf5))
* **evaluation:** a shadow queue that drops rather than blocking ([ddecc9c](https://github.com/MarcelRoozekrans/Rag.NET/commit/ddecc9c33781fe6609576a7b3b493f80dcf70c6e))
* **evaluation:** A/B shadow mode (Phase 3.8) ([06c0ffe](https://github.com/MarcelRoozekrans/Rag.NET/commit/06c0ffeb6b8731a027e12956974502ea317c9542))
* **evaluation:** alternating-order A/B runner with per-variant timing ([89547f3](https://github.com/MarcelRoozekrans/Rag.NET/commit/89547f3e34a906570aab0a7afed724d153159b70))
* **evaluation:** drain shadow captures on shutdown, and report what is lost ([851d009](https://github.com/MarcelRoozekrans/Rag.NET/commit/851d009650bf2fcf4c822d0f7a2c2fe9f9fff2f0))
* **evaluation:** paired-delta arithmetic for A/B comparison ([7c8ba8b](https://github.com/MarcelRoozekrans/Rag.NET/commit/7c8ba8b2d6a7dbd71ce1eb970574cd97c1d5ac75))
* **evaluation:** per-sample RAGAS results and a shared concurrency ceiling ([201a6bf](https://github.com/MarcelRoozekrans/Rag.NET/commit/201a6bf0de98b106496453026c945487b3a8b885))
* **evaluation:** RagAbTester with paired reporting ([88791b6](https://github.com/MarcelRoozekrans/Rag.NET/commit/88791b6a259802db09f3c5d7b4018f492670cca2))
* **evaluation:** RagasJudge owns prompting, parsing, throttling and cost ([0c246eb](https://github.com/MarcelRoozekrans/Rag.NET/commit/0c246ebbb2d464ab66580ce0e25f742b5f1092f2))
* **evaluation:** rank-aware RAGAS arithmetic as pure functions ([c8593cd](https://github.com/MarcelRoozekrans/Rag.NET/commit/c8593cdcec4cfa7ab1cdd3144070bd2563f6b58f))
* **evaluation:** record RAGAS embedding spend to the cost ledger ([2458541](https://github.com/MarcelRoozekrans/Rag.NET/commit/245854106fb434b3affcc31684e355801654eda8))
* **evaluation:** replay captured pairs into the offline scorer ([5144e21](https://github.com/MarcelRoozekrans/Rag.NET/commit/5144e21eeffbe26c9f2033b95185f14d2a13feff))
* **evaluation:** report which sampled chunks produced no usable sample ([a1afe62](https://github.com/MarcelRoozekrans/Rag.NET/commit/a1afe6207d52b748f5faf80e177db76deb46d44d))
* **evaluation:** seeded bootstrap confidence interval on the mean delta ([6d809fa](https://github.com/MarcelRoozekrans/Rag.NET/commit/6d809fae8040b5dd53f9c8c2b18e4cf03d93623d))
* **evaluation:** seeded reservoir sampling ([d0a888d](https://github.com/MarcelRoozekrans/Rag.NET/commit/d0a888d430d7df13f453575dac3fed5b56c5a8a4))
* **evaluation:** shadow counters and a sanitiser seam for captured payloads ([29b3d35](https://github.com/MarcelRoozekrans/Rag.NET/commit/29b3d350b5057d848fdf88dfce3ffff1e325981c))
* **evaluation:** shadow sampling, off unless asked for ([87fb28f](https://github.com/MarcelRoozekrans/Rag.NET/commit/87fb28fae36ea3bb215e64bbf0f1c2271b8c5f6b))
* **evaluation:** shadow the secondary without coupling it to the primary ([f268535](https://github.com/MarcelRoozekrans/Rag.NET/commit/f268535c389f059819fdb62c813e18a579fb6acb))
* **evaluation:** the captured shadow pair and its store seam ([8bd8e20](https://github.com/MarcelRoozekrans/Rag.NET/commit/8bd8e20c9eb2a98c23326a62fa6b0e142461a34e))
* **evaluation:** tri-state verdict and RAGAS run options ([fe81dad](https://github.com/MarcelRoozekrans/Rag.NET/commit/fe81dadaec43eadc24d1df573a1365aa9e7c8b69))
* **ingestion:** Azure Service Bus ingestion trigger ([a6532ca](https://github.com/MarcelRoozekrans/Rag.NET/commit/a6532ca07fb54ff06abc8b98a16b2e5214ec0f40))
* **ingestion:** Service Bus message translation and settle policy ([30d725e](https://github.com/MarcelRoozekrans/Rag.NET/commit/30d725ee1dae5b21415587fc1e539d9a782674d2))
* **notion:** scope ingestion to a database, the last unread property from [#108](https://github.com/MarcelRoozekrans/Rag.NET/issues/108) ([#155](https://github.com/MarcelRoozekrans/Rag.NET/issues/155)) ([a324ce1](https://github.com/MarcelRoozekrans/Rag.NET/commit/a324ce1f6d2c4102e3bcc9b9063d5aa69042092a))
* **onnx:** a local dense embedding generator ([0bf5bc5](https://github.com/MarcelRoozekrans/Rag.NET/commit/0bf5bc5e3037febf2c084593e142f895a39b4e99))
* **options:** implement eleven settings that documented behaviour they never had ([#112](https://github.com/MarcelRoozekrans/Rag.NET/issues/112)) ([65d354c](https://github.com/MarcelRoozekrans/Rag.NET/commit/65d354cbbc3622f852c5ce43e09c463d70b06e9b))
* **options:** validate the five builders that validated nothing ([#103](https://github.com/MarcelRoozekrans/Rag.NET/issues/103)) ([e07a81b](https://github.com/MarcelRoozekrans/Rag.NET/commit/e07a81b785390c5f1b189fee13587d03e304b23f))
* **parsers:** Azure Document Intelligence OCR engine ([9fefe23](https://github.com/MarcelRoozekrans/Rag.NET/commit/9fefe232de49df966b06943e33f427655adc756c))
* **parsers:** document-level OCR seam for whole-PDF engines ([5854c9a](https://github.com/MarcelRoozekrans/Rag.NET/commit/5854c9ad6649cf2cba873ce3919b1b4b865f09dd))
* **parsers:** phase 2.4 - Azure Document Intelligence OCR ([db37fed](https://github.com/MarcelRoozekrans/Rag.NET/commit/db37fedac7642b1979555656f11a0c00dd4b1222))
* **parsers:** route whole-PDF OCR through the document-level engine ([c2d5c08](https://github.com/MarcelRoozekrans/Rag.NET/commit/c2d5c08b30402b9ad43e8ac6758ce4af1f280df3))
* **quality:** a content-addressed embedding cache keyed on model and text ([481ac20](https://github.com/MarcelRoozekrans/Rag.NET/commit/481ac208336ccf5d759ab54cbf327aa7de8e5817))
* **quality:** a content-addressed hypothetical cache ([585457f](https://github.com/MarcelRoozekrans/Rag.NET/commit/585457f806ea1063442d5e3002a2d98a78f7846d))
* **quality:** a one-time hypothetical generation tool ([1d269ac](https://github.com/MarcelRoozekrans/Rag.NET/commit/1d269ac0e0c719caf223517e001c7d8f7daa038f))
* **quality:** a pinned Python harness that emits run files ([fe11cfb](https://github.com/MarcelRoozekrans/Rag.NET/commit/fe11cfb1c638d7ac4fff9dd0f736edbfac77137c))
* **quality:** BEIR corpus, queries and qrels loaders ([e69c26d](https://github.com/MarcelRoozekrans/Rag.NET/commit/e69c26d3525b45894e4add42ea2b7cadc62a25a9))
* **quality:** chunk-to-document max-pooling before top-k ([2cb54fc](https://github.com/MarcelRoozekrans/Rag.NET/commit/2cb54fcbfb4a81a15ed32d2e3bfb9e341e5326e8))
* **quality:** FiQA and ArguAna dataset descriptors ([9dc846d](https://github.com/MarcelRoozekrans/Rag.NET/commit/9dc846d23a6bac17aaf5564fac3caeb30b897d06))
* **quality:** IR metrics pinned to hand-computed values ([b1876c4](https://github.com/MarcelRoozekrans/Rag.NET/commit/b1876c4c1e1dc42e454a1f1e42a69ac442b6f90c))
* **quality:** library comparison at defaults (Phase 3.14) ([b254f9e](https://github.com/MarcelRoozekrans/Rag.NET/commit/b254f9e4b39db52ac6db792957a894df523b359b))
* **quality:** pin the nine ablation figures and record FiQA's measured real leg ([899f4b2](https://github.com/MarcelRoozekrans/Rag.NET/commit/899f4b214c0e346bf7ab28d8640507f5274cac8d))
* **quality:** slice the hypothetical run by dataset ([76eeadb](https://github.com/MarcelRoozekrans/Rag.NET/commit/76eeadb9026c3f945c5978c435d456d228c0a3a9))
* **quality:** the BM25 hybrid ablation row ([db986e4](https://github.com/MarcelRoozekrans/Rag.NET/commit/db986e49f55b9e86b4e69d4ede6b634c2bbb9cc1))
* **quality:** the cached-HyDE ablation row ([09974ec](https://github.com/MarcelRoozekrans/Rag.NET/commit/09974ecd5c51b87260c314ab29204445fb28bded))
* **quality:** the cross-encoder reranker ablation row ([7de97a2](https://github.com/MarcelRoozekrans/Rag.NET/commit/7de97a2ef7891d32b2f635f2ba3c8e64462efcc6))
* **quality:** the retrieval ablation table, and two library defects it found (Phase 3.15) ([9e24746](https://github.com/MarcelRoozekrans/Rag.NET/commit/9e24746f06e6351fada17894db575518d7fe97ed))
* **quality:** TREC run files as the comparison boundary ([87aa5d1](https://github.com/MarcelRoozekrans/Rag.NET/commit/87aa5d12ed00658d6fe2d288760d4dcfd22255d0))
* **rag:** fail at startup when two parsers claim one content type ([f339b44](https://github.com/MarcelRoozekrans/Rag.NET/commit/f339b44995f69a907ca9a0f0f2304c44d9bb3b5e))
* **resilience:** extract the resilience cluster into Rag.NET.Resilience ([1c6bf88](https://github.com/MarcelRoozekrans/Rag.NET/commit/1c6bf88c8b1e224022ff62ad2250b7c1b0214bd1))
* **retrieval:** bound retrieved context by length, not just by chunk count ([#151](https://github.com/MarcelRoozekrans/Rag.NET/issues/151)) ([c9e9f80](https://github.com/MarcelRoozekrans/Rag.NET/commit/c9e9f8019f8417a78e35aafb1efe3ac76e3658a0))
* **storage:** extract SQLite persistence into Rag.NET.Storage.Sqlite ([7f829e6](https://github.com/MarcelRoozekrans/Rag.NET/commit/7f829e6e2bb3b026a253706516f27eec5c5db54e))
* **vector-stores:** build the HNSW index PgVector already claimed to have ([2a53d8d](https://github.com/MarcelRoozekrans/Rag.NET/commit/2a53d8d98ba55c99bf2c99a6dcf75b63a7788b5a))
* **vector-stores:** PgVector sparse store type split ([d81a378](https://github.com/MarcelRoozekrans/Rag.NET/commit/d81a37829ae24887f3c70ed2d90ba9769a26d5ab))
* **vector-stores:** phase 2.3 - PgVector sparse storage ([5f8a318](https://github.com/MarcelRoozekrans/Rag.NET/commit/5f8a318b125e95818279a8979414eb95aaa9e6da))
* **vector-stores:** sparse search over pgvector sparsevec ([704ba80](https://github.com/MarcelRoozekrans/Rag.NET/commit/704ba807f7da9d5dbf4dade57447b90d0fc2bec7))
* **vector-stores:** store SPLADE vectors in a pgvector sparsevec column ([926d12a](https://github.com/MarcelRoozekrans/Rag.NET/commit/926d12a764de7506842a8c3c06210bccf20666f0))
* **vectorstores:** add a Redis (RediSearch) vector store ([#152](https://github.com/MarcelRoozekrans/Rag.NET/issues/152)) ([21fb4ee](https://github.com/MarcelRoozekrans/Rag.NET/commit/21fb4ee6b8e4b5d9369d6c55d53c1055307de86d))


### Bug Fixes

* **archive:** a ratio breach refuses the archive, not just the entry ([73e1dee](https://github.com/MarcelRoozekrans/Rag.NET/commit/73e1deea4fca5d73c4b09c985b8751cae3a4850b))
* **archive:** one byte total across the document, not one per archive ([3231e39](https://github.com/MarcelRoozekrans/Rag.NET/commit/3231e39942eed286ed8c2cd6aba6c25b7bb7b9cc))
* **audio:** stop embedding Whisper natives; deliver them via the dependency ([4093bf8](https://github.com/MarcelRoozekrans/Rag.NET/commit/4093bf8efd0559f6738749bc3a97476c84c3a820))
* **build:** stop samples and benchmarks packing into every solution pack ([618206b](https://github.com/MarcelRoozekrans/Rag.NET/commit/618206bb3cc7528ddbddb0e5e1b543a266876e6e))
* **chunking:** a chunk is an exact substring of the text it came from ([6f374ed](https://github.com/MarcelRoozekrans/Rag.NET/commit/6f374ed8012f6fc6c0c9e6ff299acf4e45d3e8e7))
* **chunking:** a chunk position can no longer be silently wrong ([a06d4ae](https://github.com/MarcelRoozekrans/Rag.NET/commit/a06d4aeaf829f8d9982f673b231d79357f91eba9))
* **chunking:** consult MaxChunkSize before splitting at all ([670ab17](https://github.com/MarcelRoozekrans/Rag.NET/commit/670ab179862d0b01ac4bb7ff7658de429c6094ee))
* **chunking:** pack split parts back towards MaxChunkSize ([f1922ca](https://github.com/MarcelRoozekrans/Rag.NET/commit/f1922ca26c138075dd4320b256a11e56e9716c5f))
* **chunking:** pack split parts back towards MaxChunkSize (Phase 3.16) ([d5ec21f](https://github.com/MarcelRoozekrans/Rag.NET/commit/d5ec21f8b2ada9ddc8beed046d20002153975e92))
* **ci:** provision what the env-gated job was only pretending to supply ([9fad736](https://github.com/MarcelRoozekrans/Rag.NET/commit/9fad73617d2c43d526da881a591dc1df72f70407))
* **ci:** run the test project that was never in the solution, and stop the silent pass ([ad6262b](https://github.com/MarcelRoozekrans/Rag.NET/commit/ad6262b976fb48aaa6686a0d67c63aa0661d1dbb))
* close Milestone 3's last two blockers ([06cd1a6](https://github.com/MarcelRoozekrans/Rag.NET/commit/06cd1a64d7c8b6af015ffe07f9f900d870120216))
* **connector-metadata:** close Phase 2.2 review findings ([c2cbfcd](https://github.com/MarcelRoozekrans/Rag.NET/commit/c2cbfcdee438174a165e8fb45af13b367c5bd3d2))
* **core:** reject an explicitly configured CostBudgetOptions.DatabasePath ([7512a3b](https://github.com/MarcelRoozekrans/Rag.NET/commit/7512a3b2b03a4025696ba26167eac8e3ee43528e))
* **deps:** pin Semantic Kernel below 1.79.0, and publish the Phase 5.1 cost matrix ([#135](https://github.com/MarcelRoozekrans/Rag.NET/issues/135)) ([9e8c710](https://github.com/MarcelRoozekrans/Rag.NET/commit/9e8c7105e4a5084f43c00b35d128862d292d9041))
* **deps:** update react monorepo to v19 ([#50](https://github.com/MarcelRoozekrans/Rag.NET/issues/50)) ([fc5e653](https://github.com/MarcelRoozekrans/Rag.NET/commit/fc5e653b322765d7ffacd348e360f3d1cafab686))
* **diagnostics:** a fan-out trace reports the question the user asked ([429274e](https://github.com/MarcelRoozekrans/Rag.NET/commit/429274ef99509e0bbca31ac3c7856837e8cdc51f))
* **diagnostics:** one trace per query, whatever decorates the retriever ([704d516](https://github.com/MarcelRoozekrans/Rag.NET/commit/704d5164d5c712092c03418a9178e241823e79f1))
* **docs:** RagResponse exposes Answer, not Text ([#84](https://github.com/MarcelRoozekrans/Rag.NET/issues/84)) ([1bf6146](https://github.com/MarcelRoozekrans/Rag.NET/commit/1bf6146da612bbd0d3c231b4c4495bf274c534c1))
* **email:** contain a failing attachment parser to its own attachment ([55e8894](https://github.com/MarcelRoozekrans/Rag.NET/commit/55e8894b8222f891e9a1d91642b71f8c1d58fcbb))
* **evaluation:** Answer Relevance penalises evasion and clamps its score ([1448c15](https://github.com/MarcelRoozekrans/Rag.NET/commit/1448c154e3fe8a05c57957f90cf06ce85f36115f))
* **evaluation:** bound dataset generation concurrency and record its cost ([2b314db](https://github.com/MarcelRoozekrans/Rag.NET/commit/2b314db6d2f39f5a6bcf1239072d351086163721))
* **evaluation:** close the remaining ways RagasJudge fabricates a score ([903c179](https://github.com/MarcelRoozekrans/Rag.NET/commit/903c179cca20265fcfbe0e9e8f44cd2e38bf0091))
* **evaluation:** Context Precision is rank-aware average precision ([5c6ca07](https://github.com/MarcelRoozekrans/Rag.NET/commit/5c6ca07744f892eb0c1dd4f0fcc9a1b2a00913e9))
* **evaluation:** Context Recall no longer scores 1.0 on a parse failure ([4e721cb](https://github.com/MarcelRoozekrans/Rag.NET/commit/4e721cb2c862a962c9b4a9a44cadaca04d75dd80))
* **evaluation:** count the capture lost when shutdown outruns the drain ([bb6c1c4](https://github.com/MarcelRoozekrans/Rag.NET/commit/bb6c1c4f98303e94472f03e6aa44ad1504df01c4))
* **evaluation:** drop a rolled-over cost window and pin the percentile rank ([9bcde63](https://github.com/MarcelRoozekrans/Rag.NET/commit/9bcde63ef6f5511b81afcd2fdf6407917a8f3a79))
* **evaluation:** drop generations the model returned nothing for ([50552ed](https://github.com/MarcelRoozekrans/Rag.NET/commit/50552ed40d07ac1a6cae83ec1ab69ee31439c26e))
* **evaluation:** Faithfulness no longer scores 1.0 on a parse failure ([293ad77](https://github.com/MarcelRoozekrans/Rag.NET/commit/293ad77d45b930229c284442ae1aa3e5f1e09380))
* **evaluation:** pin the A/B interval's width and refuse degenerate inputs ([7ebfd41](https://github.com/MarcelRoozekrans/Rag.NET/commit/7ebfd41c50f5164d4e05188364b0e4d3752431b4))
* **evaluation:** repair dead crefs, the memory claim, an inert price and an eager allocation ([08ff35b](https://github.com/MarcelRoozekrans/Rag.NET/commit/08ff35b6d82d13640f86c268c9541d041bed224d))
* **evaluation:** trust a token count only when the provider reports it ([1d6a0ad](https://github.com/MarcelRoozekrans/Rag.NET/commit/1d6a0ad5468732c7256ee67f054d9fbea057fb61))
* **evaluation:** validate AbOptions where the caller writes them ([21ead06](https://github.com/MarcelRoozekrans/Rag.NET/commit/21ead066084faab017394823aee371a2ea9c3f6c))
* **gmail:** the query was never applied, and the options could not be set at all ([#141](https://github.com/MarcelRoozekrans/Rag.NET/issues/141)) ([95354d9](https://github.com/MarcelRoozekrans/Rag.NET/commit/95354d9fc2292d680bcc6719cc2a1c9b5dccd30d)), closes [#108](https://github.com/MarcelRoozekrans/Rag.NET/issues/108)
* **graphrag:** extract the JSON models actually return, not only the fenced form ([#121](https://github.com/MarcelRoozekrans/Rag.NET/issues/121)) ([c8593e2](https://github.com/MarcelRoozekrans/Rag.NET/commit/c8593e2234c8d3e8eb921f2328fa166b1d363543))
* **ingestion:** infer the content type from the filename before assuming text ([#132](https://github.com/MarcelRoozekrans/Rag.NET/issues/132)) ([738bc7a](https://github.com/MarcelRoozekrans/Rag.NET/commit/738bc7a30ab506d4b74cd79f3748a2507a87f911))
* **ingestion:** make ChunkIndex unique within a document ([#52](https://github.com/MarcelRoozekrans/Rag.NET/issues/52)) ([d3447be](https://github.com/MarcelRoozekrans/Rag.NET/commit/d3447be847e1e13a802b9ee0a77f7af4f1a8e35d))
* **ingestion:** make re-ingest replace BM25 postings instead of appending ([bce5344](https://github.com/MarcelRoozekrans/Rag.NET/commit/bce5344ea748380214b550f5a3f2fbdcfc099dc2))
* **ingestion:** make the Service Bus success path and shutdown provable ([d95971e](https://github.com/MarcelRoozekrans/Rag.NET/commit/d95971ec6e8fefe67ac92875dc66742b7e0a5434))
* **mcp-tool:** declare IsPackable so the configured dotnet tool can ship ([a74e55e](https://github.com/MarcelRoozekrans/Rag.NET/commit/a74e55ebf733846bf8abbd16b6d55cb432da6e05))
* **mcp:** the HTTP transport served everything unauthenticated by default ([#131](https://github.com/MarcelRoozekrans/Rag.NET/issues/131)) ([4c4aab8](https://github.com/MarcelRoozekrans/Rag.NET/commit/4c4aab8416c498b7e8b5e4a00be0a43de9ef8546))
* **onnx:** substitute a space for newlines rather than deleting them ([2e77a79](https://github.com/MarcelRoozekrans/Rag.NET/commit/2e77a797e2af9a0becfcd3a97fd408729a4a909d))
* **onnx:** the normalization guard names what changed the length ([dbc8520](https://github.com/MarcelRoozekrans/Rag.NET/commit/dbc852055c480802abf0f87b333007259e6f1dc6))
* **options:** make every configure callback able to configure something ([#144](https://github.com/MarcelRoozekrans/Rag.NET/issues/144)) ([2dac0ec](https://github.com/MarcelRoozekrans/Rag.NET/commit/2dac0ec9a8a75504b3b73f44dbca17c92ba3c56c))
* **packaging:** repair pack-validate after Phase 4.6 ([#67](https://github.com/MarcelRoozekrans/Rag.NET/issues/67)) ([91d339b](https://github.com/MarcelRoozekrans/Rag.NET/commit/91d339bf9dff2c65dadeab0329d11840d0e5897e))
* **parsers:** fail configuration fast and stop the Azure OCR suite flaking ([c98a417](https://github.com/MarcelRoozekrans/Rag.NET/commit/c98a417af5712d3ab67778aefe762716c225a652))
* **parsers:** honest billed-page reporting and guarded document OCR result ([846fe1b](https://github.com/MarcelRoozekrans/Rag.NET/commit/846fe1b18b1f2a6ef2f6029fe21436b2fbecdd12))
* **pdf:** decide ENABLE_OCR — the package ships without Tesseract, stated plainly ([107e3e9](https://github.com/MarcelRoozekrans/Rag.NET/commit/107e3e9064b8564ae795f2ccfe192f48204acc13))
* **qdrant:** migrate dense search to QueryAsync — main is red ([fd49796](https://github.com/MarcelRoozekrans/Rag.NET/commit/fd49796db54dce8c09b768cc351d7ddb6d055f6b))
* **qdrant:** migrate the dense search to QueryAsync ([18fec71](https://github.com/MarcelRoozekrans/Rag.NET/commit/18fec71d5051c5fc4fcc087a1f39c5e0a8920266))
* **quality:** count a pooled query after the self-exclusion, not before ([851e93d](https://github.com/MarcelRoozekrans/Rag.NET/commit/851e93d76a34463c8567c8cc6137e47f01777ae1))
* **quality:** gate the BEIR runs the nightly cannot afford ([f11bffc](https://github.com/MarcelRoozekrans/Rag.NET/commit/f11bffc00ea9c58915528944e058abebe7558d53))
* **quality:** give each BEIR archive download its own partial file ([50a80cd](https://github.com/MarcelRoozekrans/Rag.NET/commit/50a80cdff80fe60228631d1c038614a857ce4e6d))
* **quality:** make publish-by-rename reliable on Windows ([7d229b5](https://github.com/MarcelRoozekrans/Rag.NET/commit/7d229b5b16adc73d71793e6c4becc1f677c32781))
* **quality:** make staged extraction publish reliably on Windows ([55978b6](https://github.com/MarcelRoozekrans/Rag.NET/commit/55978b66168e485e9861f654f9ee5227e1bad39b))
* **quality:** publish the SK ArguAna spread and commit the identity dump tool ([2740252](https://github.com/MarcelRoozekrans/Rag.NET/commit/2740252708f1a2aa5a308ea2250c844e314f739b))
* **quality:** retrieve only judged queries in the BEIR harness ([339f3d6](https://github.com/MarcelRoozekrans/Rag.NET/commit/339f3d6c9d55968c18bc03f7e08e8f18d0dc28d3))
* **quality:** sample hypotheticals at the library's temperature, and key on it ([4de1853](https://github.com/MarcelRoozekrans/Rag.NET/commit/4de1853bf7a49405ec701f7dd8ee9c2ec24bb7c7))
* **quality:** stage BEIR archive extraction so parallel callers cannot collide ([335710c](https://github.com/MarcelRoozekrans/Rag.NET/commit/335710c52f63db3cb9b3a9bdfa48970ba5599da5))
* **release:** state the version rules, and record that the release PR arrives unchecked ([#149](https://github.com/MarcelRoozekrans/Rag.NET/issues/149)) ([05caa1b](https://github.com/MarcelRoozekrans/Rag.NET/commit/05caa1be8f2d7040d14041080bda91a2bd6ccd84))
* **reranking:** stop the reranker silently deciding how many chunks an answer uses ([#145](https://github.com/MarcelRoozekrans/Rag.NET/issues/145)) ([32e3962](https://github.com/MarcelRoozekrans/Rag.NET/commit/32e3962a7eaf40bd1d6e5ffc4fe47682bc7b2a58))
* **reranking:** tokenize cross-encoder pairs with WordPiece, not a word lookup ([a912187](https://github.com/MarcelRoozekrans/Rag.NET/commit/a912187b48b09ea2474ea3b5d1ed105ef9d54c63))
* **resilience:** treat a provider error response as the provider failing, not the caller ([#147](https://github.com/MarcelRoozekrans/Rag.NET/issues/147)) ([5a1addc](https://github.com/MarcelRoozekrans/Rag.NET/commit/5a1addc1f6bc15647a41cd00a75e31c49f06285b))
* satisfy MA0002/MA0074 introduced by Meziantou.Analyzer 3.0.139 ([#109](https://github.com/MarcelRoozekrans/Rag.NET/issues/109)) ([022c645](https://github.com/MarcelRoozekrans/Rag.NET/commit/022c6452b46f03b0adfa7128d9ba0d848a48ce5d))
* **storage:** make the cost_ledger pages migration concurrency-safe ([299f6c0](https://github.com/MarcelRoozekrans/Rag.NET/commit/299f6c0ee42acb693ce15637fb13ced0f08efcb7))
* **templates:** stop claiming application/octet-stream ([75d4960](https://github.com/MarcelRoozekrans/Rag.NET/commit/75d4960cf21d5d3cc7d9f89849bcaec98b67b47f))
* **vector-stores:** fail fast on a sparsevec column of the wrong dimension ([869c4a7](https://github.com/MarcelRoozekrans/Rag.NET/commit/869c4a77d24484f9bd4289d2647974da3a435349))
* **vector-stores:** gate the dense dimension, guarantee search ordering ([3783922](https://github.com/MarcelRoozekrans/Rag.NET/commit/37839223ff66364275356e3fa5824ea2040cbc0c))
* **vector-stores:** key PgVector chunks by (document_id, chunk_index) ([ad5412b](https://github.com/MarcelRoozekrans/Rag.NET/commit/ad5412bcc8165f64c42f51476be8b6873266c805))
* **vector-stores:** make the PgVector HNSW index safe for real workloads ([2af6e7b](https://github.com/MarcelRoozekrans/Rag.NET/commit/2af6e7b4653ba38dcf9fc4a2d1012ae117d11d4f))
* **vector-stores:** point the sparsevec dimension error at re-ingestion ([5b1d8ed](https://github.com/MarcelRoozekrans/Rag.NET/commit/5b1d8ed7cec4d1d4c918bf4af6eaa186ff200873))


### Performance Improvements

* **evaluation:** sample the corpus by streaming rather than materialising it ([344683c](https://github.com/MarcelRoozekrans/Rag.NET/commit/344683c3695f5faeb80c8f1dafc75145428c3c9e))
* **search:** give Bm25Index.Remove an O(1) miss path, correct Overwrite docs ([37410ff](https://github.com/MarcelRoozekrans/Rag.NET/commit/37410fff4201b86c5e8716234b28425cc264d4c1))
* **storage:** make dense search 2.5–4.3× faster, and publish the numbers ([#140](https://github.com/MarcelRoozekrans/Rag.NET/issues/140)) ([b9cb127](https://github.com/MarcelRoozekrans/Rag.NET/commit/b9cb12701ff67bd0ef1764770537a58c660931b6))
* **storage:** stop allocating the whole corpus on every dense search ([#137](https://github.com/MarcelRoozekrans/Rag.NET/issues/137)) ([53eb6bc](https://github.com/MarcelRoozekrans/Rag.NET/commit/53eb6bce7425b459b735a106daa37425eb54b2ef))


### Miscellaneous Chores

* release 0.1.0 ([ccbdec0](https://github.com/MarcelRoozekrans/Rag.NET/commit/ccbdec0909144f3d948cf6ce00b23be881c38a81))


### Code Refactoring

* **chunking:** fold TokenAware and Semantic into Rag.NET.Chunking ([4aa28f6](https://github.com/MarcelRoozekrans/Rag.NET/commit/4aa28f64e9aebd51d0cf07f79022bdd3857c4f3a))
* **dataproviders:** merge the four Graph connectors into Rag.NET.DataProviders.Microsoft365 ([fc4bf77](https://github.com/MarcelRoozekrans/Rag.NET/commit/fc4bf77f6f7c4172fe388622b95fffc25220bef8))
* **graphrag:** delete Mode, a public setting nothing ever read ([#125](https://github.com/MarcelRoozekrans/Rag.NET/issues/125)) ([1681edd](https://github.com/MarcelRoozekrans/Rag.NET/commit/1681eddef21467b6acad37d5e3ac284d56b3df2f))
* **parsers:** merge Word, Excel and PowerPoint into Rag.NET.Parsers.Office ([f14fa48](https://github.com/MarcelRoozekrans/Rag.NET/commit/f14fa48d148818ba1fec5a8ec93257bfc2e3eb48))
* **templates:** move RegisterParser from the options object to the call ([94af794](https://github.com/MarcelRoozekrans/Rag.NET/commit/94af794af314a38e8029fdda0069daed2fa9c6e6))
* **templates:** rename EmailDocumentParser to EmailTemplateDocumentParser ([2e60b9f](https://github.com/MarcelRoozekrans/Rag.NET/commit/2e60b9f15a98b8383b1e43c189778351d7208c6e))
