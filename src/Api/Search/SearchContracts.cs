namespace DocQa.Api.Search;

public sealed record ChunkDocument(
    string ChunkId, string TenantId, string OwnerId, string DocumentId, int Version, string FileName, string BlobName,
    IReadOnlyList<string> Tags, int? Page, string? Section, int ChunkIndex, string Content, ReadOnlyMemory<float> Vector);

public sealed record RetrievedChunk(
    string ChunkId, string DocumentId, string FileName, string BlobName, int? Page, string? Section,
    int ChunkIndex, string Content, double Score);

/// <summary>TenantId is always applied. OwnerId is applied when documents are private to each user.</summary>
public sealed record RetrievalQuery(
    string TenantId, string? OwnerId, IReadOnlyCollection<string> DocumentIds, string Text, ReadOnlyMemory<float> Vector, int Top);

public interface ISearchIndex
{
    Task InitializeAsync(CancellationToken ct);
    Task UpsertAsync(IReadOnlyList<ChunkDocument> chunks, CancellationToken ct);
    /// <summary>Deletes a document's chunks, except those of <paramref name="keepVersion"/> when given.</summary>
    Task DeleteByDocumentAsync(string tenantId, string documentId, int? keepVersion, CancellationToken ct);
    Task<long> CountAsync(string tenantId, string documentId, int version, CancellationToken ct);
    /// <summary>Returns only chunks relevant enough to count as evidence, best first.</summary>
    Task<IReadOnlyList<RetrievedChunk>> SearchAsync(RetrievalQuery query, CancellationToken ct);
}
