using System.Collections.Concurrent;
using DocQa.Api.Infrastructure;

namespace DocQa.Api.Search;

/// <summary>
/// Local development and tests only (Azure AI Search has no emulator). Combines keyword
/// coverage with vector similarity, and applies the same filters as the Azure version.
/// </summary>
public sealed class InMemorySearchIndex(RetrievalOptions options) : ISearchIndex
{
    private readonly ConcurrentDictionary<string, ChunkDocument> _chunks = new();

    // Vectors are normalised, so the dot product is the cosine similarity.
    private static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public Task UpsertAsync(IReadOnlyList<ChunkDocument> chunks, CancellationToken ct)
    {
        foreach (var chunk in chunks) _chunks[chunk.ChunkId] = chunk;
        return Task.CompletedTask;
    }

    public Task DeleteByDocumentAsync(string tenantId, string documentId, int? keepVersion, CancellationToken ct)
    {
        foreach (var c in _chunks.Values.Where(c => c.TenantId == tenantId && c.DocumentId == documentId && c.Version != keepVersion))
            _chunks.TryRemove(c.ChunkId, out _);
        return Task.CompletedTask;
    }

    public Task<long> CountAsync(string tenantId, string documentId, int version, CancellationToken ct) =>
        Task.FromResult(_chunks.Values.LongCount(c => c.TenantId == tenantId && c.DocumentId == documentId && c.Version == version));

    public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(RetrievalQuery query, CancellationToken ct)
    {
        var ids = query.DocumentIds.ToHashSet();
        var keywords = Tokenizer.Keywords(query.Text);
        if (keywords.Count == 0) return Task.FromResult<IReadOnlyList<RetrievedChunk>>([]);

        var results = _chunks.Values
            .Where(c => c.TenantId == query.TenantId && (query.OwnerId is null || c.OwnerId == query.OwnerId) && ids.Contains(c.DocumentId))
            .Select(c =>
            {
                var words = Tokenizer.Keywords(c.Content + " " + c.Section);
                var coverage = keywords.Count(words.Contains) / (double)keywords.Count;
                return (Chunk: c, Coverage: coverage, Score: coverage + Dot(query.Vector.Span, c.Vector.Span));
            })
            .Where(x => x.Coverage >= options.MinKeywordCoverage)
            .OrderByDescending(x => x.Score)
            .Take(query.Top)
            .Select(x => new RetrievedChunk(x.Chunk.ChunkId, x.Chunk.DocumentId, x.Chunk.FileName, x.Chunk.BlobName,
                x.Chunk.Page, x.Chunk.Section, x.Chunk.ChunkIndex, x.Chunk.Content, Math.Round(x.Score, 3)))
            .ToList();
        return Task.FromResult<IReadOnlyList<RetrievedChunk>>(results);
    }
}
