namespace DocQa.Api.Documents;

/// <summary>
/// Uploaded (blob stored) -> Processing (text extraction) -> Chunking (chunk + embed)
/// -> Indexed (chunks sent to search) -> Ready (chunks confirmed searchable), or Failed.
/// Only Ready documents can be queried.
/// </summary>
public enum DocumentStatus { Uploaded, Processing, Chunking, Indexed, Ready, Failed }

public sealed record DocumentRecord
{
    public required string TenantId { get; init; }
    public required string OwnerId { get; init; }
    public required string DocumentId { get; init; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required long SizeBytes { get; init; }
    public required string BlobName { get; init; }
    public required string Sha256 { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DocumentStatus Status { get; init; } = DocumentStatus.Uploaded;
    public string? Error { get; init; }
    public int? PageCount { get; init; }
    public int? ChunkCount { get; init; }
    public string? Extractor { get; init; }
    /// <summary>Goes up on each re-index, so old chunks can be told apart from new ones.</summary>
    public int Version { get; init; } = 1;
    public DateTimeOffset UploadedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReadyAt { get; init; }

    public bool IsInProgress => Status is DocumentStatus.Uploaded or DocumentStatus.Processing
        or DocumentStatus.Chunking or DocumentStatus.Indexed;
}

/// <summary>What the API returns. Leaves out tenant and owner IDs and the content hash.</summary>
public sealed record DocumentDto(
    string Id, string FileName, string ContentType, long SizeBytes, IReadOnlyList<string> Tags,
    DocumentStatus Status, string? Error, int? PageCount, int? ChunkCount, string? Extractor,
    int Version, string BlobName, DateTimeOffset UploadedAt, DateTimeOffset UpdatedAt, DateTimeOffset? ReadyAt)
{
    public static DocumentDto From(DocumentRecord d) => new(
        d.DocumentId, d.FileName, d.ContentType, d.SizeBytes, d.Tags, d.Status, d.Error, d.PageCount,
        d.ChunkCount, d.Extractor, d.Version, d.BlobName, d.UploadedAt, d.UpdatedAt, d.ReadyAt);
}

/// <summary>Document metadata and status. Azure: Table Storage, partitioned by tenant.</summary>
public interface IDocumentRepository
{
    Task InitializeAsync(CancellationToken ct);
    Task<DocumentRecord?> GetAsync(string tenantId, string documentId, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ListAsync(string tenantId, CancellationToken ct);
    Task AddAsync(DocumentRecord document, CancellationToken ct);
    /// <summary>Updates an existing record. Returns false if it was deleted meanwhile.</summary>
    Task<bool> UpdateAsync(DocumentRecord document, CancellationToken ct);
    Task DeleteAsync(string tenantId, string documentId, CancellationToken ct);
    /// <summary>Every tenant's documents. Only for rebuilding the local in-memory search index.</summary>
    Task<IReadOnlyList<DocumentRecord>> ListAllAsync(CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ListStaleAsync(DateTimeOffset notUpdatedSince, CancellationToken ct);
}

/// <summary>Original files. Azure: Blob Storage.</summary>
public interface IDocumentBlobStore
{
    Task InitializeAsync(CancellationToken ct);
    Task UploadAsync(string blobName, Stream content, string contentType, IReadOnlyDictionary<string, string> metadata, CancellationToken ct);
    Task<Stream> OpenReadAsync(string blobName, CancellationToken ct);
    Task DeleteAsync(string blobName, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string blobName, CancellationToken ct);
}
