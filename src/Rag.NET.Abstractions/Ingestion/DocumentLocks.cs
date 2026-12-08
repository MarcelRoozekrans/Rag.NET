namespace Rag.NET.Ingestion;

/// <summary>One async lock per document id, held while a document is ingested, deleted or re-indexed (#1129, #1132).</summary>
/// <remarks>
/// <para>
/// An ingest writes to several stores over minutes of parse, embed and model calls. A delete of the
/// same document that ran in between removed only what was written so far, and whatever the ingest
/// wrote afterwards stayed searchable: vectors, postings, graph rows and graph chunks. Holding one
/// lock per document across both makes a delete wait for the ingest and then remove all of it, and
/// makes two ingests of one document run one after the other.
/// </para>
/// <para>
/// An entry lives only while someone holds or waits for it, so the table does not grow with the
/// corpus.
/// </para>
/// <para>
/// <see cref="Shared"/> is the one table every <see cref="PipelineIngestor"/> and every
/// <c>ReindexStaleAsync</c> in the process uses. The re-index runs outside <see cref="IIngestor"/>,
/// so it could not take a lock owned by one ingestor instance: it read a document's chunks, embedded
/// them for as long as the model took, then stored the vectors and stamped the document, and a
/// delete landing in between made the deleted document searchable again (#1132). Ordering stops at
/// the process: separate processes writing one document still need ordering outside the library.
/// </para>
/// </remarks>
internal sealed class DocumentLocks
{
    /// <summary>The table shared by every ingestor and re-index in this process.</summary>
    internal static DocumentLocks Shared { get; } = new();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Waits until no one else holds the document, then holds it.</summary>
    /// <param name="documentId">The document.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>Releases the document when disposed.</returns>
    internal async ValueTask<Releaser> AcquireAsync(string documentId, CancellationToken ct)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(documentId, out entry!))
            {
                entry = new Entry();
                _entries[documentId] = entry;
            }

            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Leave(documentId, entry);
            throw;
        }

        return new Releaser(this, documentId, entry);
    }

    private void Leave(string documentId, Entry entry)
    {
        lock (_gate)
        {
            if (--entry.Users == 0)
            {
                _ = _entries.Remove(documentId);
                entry.Semaphore.Dispose();
            }
        }
    }

    /// <summary>Releases a held document.</summary>
    internal readonly struct Releaser : IDisposable
    {
        private readonly DocumentLocks _owner;
        private readonly string _documentId;
        private readonly Entry _entry;

        internal Releaser(DocumentLocks owner, string documentId, Entry entry)
        {
            _owner = owner;
            _documentId = documentId;
            _entry = entry;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _ = _entry.Semaphore.Release();
            _owner.Leave(_documentId, _entry);
        }
    }

    /// <summary>A document's lock and how many hold or wait for it.</summary>
    internal sealed class Entry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>Holders and waiters; guarded by the owner's gate.</summary>
        internal int Users { get; set; }
    }
}
