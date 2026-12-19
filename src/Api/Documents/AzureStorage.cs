using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DocQa.Api.Infrastructure;

namespace DocQa.Api.Documents;

/// <summary>Creates storage clients: managed identity in Azure, connection string only for the Azurite emulator.</summary>
public sealed class StorageClients
{
    public BlobContainerClient Container { get; }
    public TableClient Table { get; }

    public StorageClients(AppOptions options, TokenCredential credential)
    {
        var s = options.Storage;
        if (s.Provider == StorageProvider.Azurite)
        {
            var connection = s.AzuriteConnectionString ?? "UseDevelopmentStorage=true";
            Container = new BlobContainerClient(connection, s.Container);
            Table = new TableClient(connection, s.Table);
        }
        else
        {
            Container = new BlobServiceClient(new Uri(Required(s.BlobEndpoint, "Storage:BlobEndpoint")), credential).GetBlobContainerClient(s.Container);
            Table = new TableClient(new Uri(Required(s.TableEndpoint, "Storage:TableEndpoint")), s.Table, credential);
        }
    }

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{name} must be set.") : value;
}

public sealed class AzureBlobStore(StorageClients clients) : IDocumentBlobStore
{
    public async Task InitializeAsync(CancellationToken ct) =>
        await clients.Container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);

    public async Task UploadAsync(string blobName, Stream content, string contentType, IReadOnlyDictionary<string, string> metadata, CancellationToken ct) =>
        await clients.Container.GetBlobClient(blobName).UploadAsync(content, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
            Metadata = metadata.ToDictionary(),
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }, // never overwrite
        }, ct);

    public Task<Stream> OpenReadAsync(string blobName, CancellationToken ct) =>
        clients.Container.GetBlobClient(blobName).OpenReadAsync(cancellationToken: ct);

    public async Task DeleteAsync(string blobName, CancellationToken ct) =>
        await clients.Container.GetBlobClient(blobName).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string blobName, CancellationToken ct) =>
        new Dictionary<string, string>((await clients.Container.GetBlobClient(blobName).GetTagsAsync(cancellationToken: ct)).Value.Tags);
}

public sealed class TableDocumentRepository(StorageClients clients) : IDocumentRepository
{
    public async Task InitializeAsync(CancellationToken ct) => await clients.Table.CreateIfNotExistsAsync(ct);

    public async Task<DocumentRecord?> GetAsync(string tenantId, string documentId, CancellationToken ct)
    {
        var response = await clients.Table.GetEntityIfExistsAsync<TableEntity>(tenantId, documentId, cancellationToken: ct);
        return response.HasValue ? FromEntity(response.Value!) : null;
    }

    public async Task<IReadOnlyList<DocumentRecord>> ListAsync(string tenantId, CancellationToken ct) =>
        await QueryAsync(TableClient.CreateQueryFilter($"PartitionKey eq {tenantId}"), ct);

    public async Task AddAsync(DocumentRecord document, CancellationToken ct) =>
        await clients.Table.AddEntityAsync(ToEntity(document), ct);

    public async Task<bool> UpdateAsync(DocumentRecord document, CancellationToken ct)
    {
        try
        {
            await clients.Table.UpdateEntityAsync(ToEntity(document), ETag.All, TableUpdateMode.Replace, ct);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { return false; }
    }

    public async Task DeleteAsync(string tenantId, string documentId, CancellationToken ct) =>
        await clients.Table.DeleteEntityAsync(tenantId, documentId, ETag.All, ct);

    public async Task<IReadOnlyList<DocumentRecord>> ListStaleAsync(DateTimeOffset notUpdatedSince, CancellationToken ct) =>
        (await QueryAsync(TableClient.CreateQueryFilter($"InProgress eq true and UpdatedAt lt {notUpdatedSince}"), ct)).ToList();

    public Task<IReadOnlyList<DocumentRecord>> ListAllAsync(CancellationToken ct) => QueryAsync("", ct);

    private async Task<IReadOnlyList<DocumentRecord>> QueryAsync(string filter, CancellationToken ct)
    {
        var results = new List<DocumentRecord>();
        await foreach (var entity in clients.Table.QueryAsync<TableEntity>(filter, cancellationToken: ct))
            results.Add(FromEntity(entity));
        return results;
    }

    private static TableEntity ToEntity(DocumentRecord d) => new(d.TenantId, d.DocumentId)
    {
        ["InProgress"] = d.IsInProgress,
        ["UpdatedAt"] = d.UpdatedAt,
        ["Json"] = JsonSerializer.Serialize(d),
    };

    private static DocumentRecord FromEntity(TableEntity e) => JsonSerializer.Deserialize<DocumentRecord>(e.GetString("Json"))!;
}
