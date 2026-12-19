using System.Collections.Concurrent;

namespace DocQa.Api.Documents;

/// <summary>Tests only: nothing survives a restart.</summary>
public sealed class InMemoryBlobStore : IDocumentBlobStore
{
    private readonly ConcurrentDictionary<string, byte[]> _blobs = new();

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task UploadAsync(string blobName, Stream content, string contentType, IReadOnlyDictionary<string, string> metadata, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        if (!_blobs.TryAdd(blobName, buffer.ToArray())) throw new InvalidOperationException("Blob already exists.");
    }

    public Task<Stream> OpenReadAsync(string blobName, CancellationToken ct) =>
        Task.FromResult<Stream>(_blobs.TryGetValue(blobName, out var bytes)
            ? new MemoryStream(bytes, writable: false)
            : throw new FileNotFoundException("Blob not found.", blobName));

    public Task DeleteAsync(string blobName, CancellationToken ct) { _blobs.TryRemove(blobName, out _); return Task.CompletedTask; }

    public Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string blobName, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    public bool Exists(string blobName) => _blobs.ContainsKey(blobName);
}

public sealed class InMemoryDocumentRepository : IDocumentRepository
{
    private readonly ConcurrentDictionary<(string Tenant, string Id), DocumentRecord> _docs = new();

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<DocumentRecord?> GetAsync(string tenantId, string documentId, CancellationToken ct) =>
        Task.FromResult(_docs.GetValueOrDefault((tenantId, documentId)));
    public Task<IReadOnlyList<DocumentRecord>> ListAsync(string tenantId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DocumentRecord>>(_docs.Values.Where(d => d.TenantId == tenantId).ToList());
    public Task AddAsync(DocumentRecord d, CancellationToken ct) { _docs[(d.TenantId, d.DocumentId)] = d; return Task.CompletedTask; }

    public Task<bool> UpdateAsync(DocumentRecord d, CancellationToken ct)
    {
        var key = (d.TenantId, d.DocumentId);
        while (_docs.TryGetValue(key, out var current))
            if (_docs.TryUpdate(key, d, current)) return Task.FromResult(true);
        return Task.FromResult(false);
    }

    public Task DeleteAsync(string tenantId, string documentId, CancellationToken ct) { _docs.TryRemove((tenantId, documentId), out _); return Task.CompletedTask; }
    public Task<IReadOnlyList<DocumentRecord>> ListAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DocumentRecord>>(_docs.Values.ToList());
    public Task<IReadOnlyList<DocumentRecord>> ListStaleAsync(DateTimeOffset notUpdatedSince, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DocumentRecord>>(_docs.Values.Where(d => d.IsInProgress && d.UpdatedAt < notUpdatedSince).ToList());
}
