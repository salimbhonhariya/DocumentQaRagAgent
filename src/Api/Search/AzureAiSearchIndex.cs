using System.Text.Json.Serialization;
using Azure;
using Azure.Core;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using DocQa.Api.Infrastructure;

namespace DocQa.Api.Search;

/// <summary>Hybrid (keyword + vector) search with semantic reranking on Azure AI Search, using managed identity.</summary>
public sealed class AzureAiSearchIndex : ISearchIndex
{
    private const string SemanticConfig = "default";
    private const string VectorProfile = "hnsw-profile";
    private const int BatchSize = 500;

    private readonly AppOptions _options;
    private readonly SearchIndexClient _indexClient;
    private readonly SearchClient _client;

    public AzureAiSearchIndex(AppOptions options, TokenCredential credential)
    {
        _options = options;
        var endpoint = new Uri(options.Search.Endpoint ?? throw new InvalidOperationException("Search:Endpoint must be set."));
        _indexClient = new SearchIndexClient(endpoint, credential);
        _client = _indexClient.GetSearchClient(options.Search.IndexName);
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        var index = new SearchIndex(_options.Search.IndexName)
        {
            Fields =
            [
                new SimpleField("chunkId", SearchFieldDataType.String) { IsKey = true },
                new SimpleField("tenantId", SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField("ownerId", SearchFieldDataType.String) { IsFilterable = true },
                new SimpleField("documentId", SearchFieldDataType.String) { IsFilterable = true, IsFacetable = true },
                new SimpleField("version", SearchFieldDataType.Int32) { IsFilterable = true },
                new SearchableField("fileName") { IsFilterable = true },
                new SimpleField("blobName", SearchFieldDataType.String),
                new SearchableField("tags", collection: true) { IsFilterable = true, IsFacetable = true },
                new SimpleField("page", SearchFieldDataType.Int32) { IsFilterable = true },
                new SearchableField("section"),
                new SimpleField("chunkIndex", SearchFieldDataType.Int32) { IsSortable = true },
                new SearchableField("content") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                new VectorSearchField("contentVector", _options.Ai.EmbeddingDimensions, VectorProfile),
            ],
            VectorSearch = new VectorSearch
            {
                Algorithms = { new HnswAlgorithmConfiguration("hnsw") },
                Profiles = { new VectorSearchProfile(VectorProfile, "hnsw") },
            },
            SemanticSearch = new SemanticSearch
            {
                Configurations =
                {
                    new SemanticConfiguration(SemanticConfig, new SemanticPrioritizedFields
                    {
                        TitleField = new SemanticField("section"),
                        ContentFields = { new SemanticField("content") },
                        KeywordsFields = { new SemanticField("fileName") },
                    }),
                },
            },
        };
        await _indexClient.CreateOrUpdateIndexAsync(index, cancellationToken: ct);
    }

    public async Task UpsertAsync(IReadOnlyList<ChunkDocument> chunks, CancellationToken ct)
    {
        foreach (var batch in chunks.Chunk(BatchSize))
            await _client.MergeOrUploadDocumentsAsync(batch.Select(IndexedChunk.From), new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
    }

    public async Task DeleteByDocumentAsync(string tenantId, string documentId, int? keepVersion, CancellationToken ct)
    {
        var filter = SearchFilter.Create($"tenantId eq {tenantId} and documentId eq {documentId}");
        if (keepVersion is int keep) filter += SearchFilter.Create($" and version ne {keep}");

        // Deletes take a moment to show in search results, so repeat until a query finds none.
        for (var round = 0; round < 40; round++)
        {
            var results = await _client.SearchAsync<IndexedChunk>("*", new SearchOptions { Filter = filter, Size = 1000, Select = { "chunkId" } }, ct);
            var ids = new List<string>();
            await foreach (var result in results.Value.GetResultsAsync().WithCancellation(ct)) ids.Add(result.Document.ChunkId);
            if (ids.Count == 0) return;
            await _client.DeleteDocumentsAsync("chunkId", ids, new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        throw new InvalidOperationException($"Chunks of document {documentId} are still searchable after repeated deletes.");
    }

    public async Task<long> CountAsync(string tenantId, string documentId, int version, CancellationToken ct)
    {
        var filter = SearchFilter.Create($"tenantId eq {tenantId} and documentId eq {documentId} and version eq {version}");
        var results = await _client.SearchAsync<IndexedChunk>("*", new SearchOptions { Filter = filter, Size = 0, IncludeTotalCount = true }, ct);
        return results.Value.TotalCount ?? 0;
    }

    public async Task<IReadOnlyList<RetrievedChunk>> SearchAsync(RetrievalQuery query, CancellationToken ct)
    {
        var retrieval = _options.Retrieval;
        // SearchFilter.Create escapes every value, so user input can't change the filter.
        var filter = SearchFilter.Create($"tenantId eq {query.TenantId} and search.in(documentId, {string.Join(',', query.DocumentIds)}, ',')");
        if (query.OwnerId is not null) filter += SearchFilter.Create($" and ownerId eq {query.OwnerId}");

        var options = new SearchOptions
        {
            Filter = filter,
            Size = retrieval.CandidateCount,
            QueryType = SearchQueryType.Semantic,
            SemanticSearch = new SemanticSearchOptions { SemanticConfigurationName = SemanticConfig },
            VectorSearch = new VectorSearchOptions
            {
                FilterMode = VectorFilterMode.PreFilter,
                Queries = { new VectorizedQuery(query.Vector) { KNearestNeighborsCount = retrieval.CandidateCount, Fields = { "contentVector" } } },
            },
            Select = { "chunkId", "documentId", "fileName", "blobName", "page", "section", "chunkIndex", "content" },
        };

        var response = await _client.SearchAsync<IndexedChunk>(query.Text, options, ct);
        var chunks = new List<RetrievedChunk>();
        await foreach (var result in response.Value.GetResultsAsync().WithCancellation(ct))
        {
            var score = result.SemanticSearch?.RerankerScore ?? 0;
            if (score < retrieval.MinRerankerScore) continue;
            var d = result.Document;
            chunks.Add(new RetrievedChunk(d.ChunkId, d.DocumentId!, d.FileName!, d.BlobName!, d.Page, d.Section, d.ChunkIndex, d.Content!, Math.Round(score, 3)));
        }
        return chunks.OrderByDescending(c => c.Score).Take(query.Top).ToList();
    }

    private sealed class IndexedChunk
    {
        [JsonPropertyName("chunkId")] public string ChunkId { get; set; } = "";
        [JsonPropertyName("tenantId")] public string? TenantId { get; set; }
        [JsonPropertyName("ownerId")] public string? OwnerId { get; set; }
        [JsonPropertyName("documentId")] public string? DocumentId { get; set; }
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("fileName")] public string? FileName { get; set; }
        [JsonPropertyName("blobName")] public string? BlobName { get; set; }
        [JsonPropertyName("tags")] public string[]? Tags { get; set; }
        [JsonPropertyName("page")] public int? Page { get; set; }
        [JsonPropertyName("section")] public string? Section { get; set; }
        [JsonPropertyName("chunkIndex")] public int ChunkIndex { get; set; }
        [JsonPropertyName("content")] public string? Content { get; set; }
        [JsonPropertyName("contentVector")] public float[]? ContentVector { get; set; }

        public static IndexedChunk From(ChunkDocument c) => new()
        {
            ChunkId = c.ChunkId, TenantId = c.TenantId, OwnerId = c.OwnerId, DocumentId = c.DocumentId, Version = c.Version,
            FileName = c.FileName, BlobName = c.BlobName, Tags = [.. c.Tags], Page = c.Page, Section = c.Section,
            ChunkIndex = c.ChunkIndex, Content = c.Content, ContentVector = c.Vector.ToArray(),
        };
    }
}
