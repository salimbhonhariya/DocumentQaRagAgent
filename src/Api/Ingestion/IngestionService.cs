using System.Threading.Channels;
using DocQa.Api.Ai;
using DocQa.Api.Documents;
using DocQa.Api.Infrastructure;
using DocQa.Api.Search;

namespace DocQa.Api.Ingestion;

public sealed record IngestionJob(string TenantId, string DocumentId, int Version);

public sealed class IngestionQueue
{
    private readonly Channel<IngestionJob> _channel = Channel.CreateUnbounded<IngestionJob>();
    public ValueTask EnqueueAsync(IngestionJob job, CancellationToken ct) => _channel.Writer.WriteAsync(job, ct);
    public IAsyncEnumerable<IngestionJob> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>Waits for Microsoft Defender for Storage to scan a new blob, and fails closed if there's no clean result.</summary>
public sealed class MalwareScanGate(UploadOptions options, IDocumentBlobStore blobs)
{
    private const string ResultTag = "Malware Scanning scan result";

    public async Task EnsureCleanAsync(string blobName, CancellationToken ct)
    {
        if (options.MalwareScan == MalwareScanMode.None) return;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(options.MalwareScanTimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if ((await blobs.GetTagsAsync(blobName, ct)).TryGetValue(ResultTag, out var result))
            {
                if (result == "No threats found") return;
                throw new IngestionException("The malware scan didn't clear this file, so it wasn't processed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        throw new IngestionException("The malware scan didn't finish in time. Try re-indexing later.");
    }
}

/// <summary>Turns one stored document into searchable chunks, recording status at each step.</summary>
public sealed class IngestionPipeline(
    IDocumentRepository repository, IDocumentBlobStore blobs, ITextExtractor extractor, Chunker chunker,
    IEmbeddingService embeddings, ISearchIndex index, MalwareScanGate malwareScan, ILogger<IngestionPipeline> logger)
{
    private sealed class SupersededException : Exception;

    public async Task RunAsync(IngestionJob job, CancellationToken ct)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["DocumentId"] = job.DocumentId, ["Version"] = job.Version });
        var doc = await repository.GetAsync(job.TenantId, job.DocumentId, ct);
        if (doc is null || doc.Version != job.Version || !doc.IsInProgress) return;

        async Task Advance(DocumentRecord next)
        {
            doc = next with { UpdatedAt = DateTimeOffset.UtcNow };
            if (!await repository.UpdateAsync(doc, ct)) throw new SupersededException();
            logger.LogInformation("Document {DocumentId} is {Status}", doc.DocumentId, doc.Status);
        }

        try
        {
            await malwareScan.EnsureCleanAsync(doc.BlobName, ct);

            await Advance(doc with { Status = DocumentStatus.Processing, Error = null });
            ExtractedDocument extracted;
            await using (var stream = await blobs.OpenReadAsync(doc.BlobName, ct))
                extracted = await extractor.ExtractAsync(stream, doc.FileName, ct);

            await Advance(doc with { Status = DocumentStatus.Chunking, PageCount = extracted.PageCount, Extractor = extracted.Extractor });
            var chunks = chunker.Chunk(extracted);
            if (chunks.Count == 0) throw new IngestionException("The document has no usable text.");
            // The file name and section are embedded with the text, so titles help matching.
            var vectors = await embeddings.EmbedAsync(chunks.Select(c => $"{doc.FileName}\n{c.Section}\n{c.Text}").ToList(), ct);
            var documents = chunks.Select((c, i) => new ChunkDocument(
                $"{doc.DocumentId}-v{doc.Version}-{c.Index:D5}", doc.TenantId, doc.OwnerId, doc.DocumentId, doc.Version,
                doc.FileName, doc.BlobName, doc.Tags, c.Page, c.Section, c.Index, c.Text, vectors[i])).ToList();

            await index.UpsertAsync(documents, ct);
            await Advance(doc with { Status = DocumentStatus.Indexed, ChunkCount = documents.Count });

            await index.DeleteByDocumentAsync(doc.TenantId, doc.DocumentId, keepVersion: doc.Version, ct);
            await WaitUntilSearchableAsync(doc, documents.Count, ct);
            await Advance(doc with { Status = DocumentStatus.Ready, ReadyAt = DateTimeOffset.UtcNow });
        }
        catch (SupersededException)
        {
            // Deleted while processing: remove whatever was indexed.
            await index.DeleteByDocumentAsync(job.TenantId, job.DocumentId, keepVersion: null, ct);
            logger.LogInformation("Document {DocumentId} was deleted during ingestion", job.DocumentId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Ingestion failed for document {DocumentId}", job.DocumentId);
            var message = ex is IngestionException ? ex.Message : "Something went wrong while processing. Try re-indexing.";
            await repository.UpdateAsync(doc with { Status = DocumentStatus.Failed, Error = message, UpdatedAt = DateTimeOffset.UtcNow }, ct);
        }
    }

    /// <summary>Search indexing is eventually consistent, so a document is only Ready once queries can see all its chunks.</summary>
    private async Task WaitUntilSearchableAsync(DocumentRecord doc, int expected, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (await index.CountAsync(doc.TenantId, doc.DocumentId, doc.Version, ct) >= expected) return;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        throw new IngestionException("The chunks didn't become searchable in time. Try re-indexing.");
    }
}

/// <summary>
/// Runs ingestion in the background. The queue is in memory, so a sweep also re-queues
/// documents left in progress by a replica that stopped. Steps are idempotent (chunk IDs
/// are fixed per version), so running one twice is safe. For heavy loads, replace the
/// queue with Azure Storage Queues or Service Bus and run the workers as their own app.
/// </summary>
public sealed class IngestionWorker(
    IngestionQueue queue, IngestionPipeline pipeline, IDocumentRepository repository, IDocumentBlobStore blobs,
    ISearchIndex index, AppOptions options, Readiness readiness, ILogger<IngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await InitializeAsync(ct);
        var workers = Enumerable.Range(0, Math.Max(1, options.Ingestion.Workers)).Select(_ => WorkAsync(ct));
        await Task.WhenAll(workers.Append(SweepAsync(ct)));
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await blobs.InitializeAsync(ct);
                await repository.InitializeAsync(ct);
                await index.InitializeAsync(ct);
                if (options.Search.Provider == SearchProvider.InMemory) await RebuildLocalIndexAsync(ct);
                readiness.IsReady = true;
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // New role assignments can take several minutes to apply, so keep trying.
                logger.LogWarning(ex, "Startup attempt {Attempt} failed; retrying", attempt);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, attempt * 5)), ct);
            }
        }
    }

    /// <summary>The local index is empty after a restart, but stored documents aren't, so process them again.</summary>
    private async Task RebuildLocalIndexAsync(CancellationToken ct)
    {
        foreach (var doc in (await repository.ListAllAsync(ct)).Where(d => d.Status != DocumentStatus.Failed))
        {
            await repository.UpdateAsync(doc with { Status = DocumentStatus.Uploaded, UpdatedAt = DateTimeOffset.UtcNow }, ct);
            await queue.EnqueueAsync(new IngestionJob(doc.TenantId, doc.DocumentId, doc.Version), ct);
        }
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        await foreach (var job in queue.ReadAllAsync(ct))
        {
            try { await pipeline.RunAsync(job, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Ingestion job for {DocumentId} could not be recorded; the sweep will retry it", job.DocumentId);
            }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-options.Ingestion.StaleAfterMinutes);
                foreach (var doc in await repository.ListStaleAsync(cutoff, ct))
                {
                    logger.LogInformation("Re-queueing stale document {DocumentId}", doc.DocumentId);
                    await queue.EnqueueAsync(new IngestionJob(doc.TenantId, doc.DocumentId, doc.Version), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Sweep failed"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

public sealed class Readiness { public volatile bool IsReady; }
