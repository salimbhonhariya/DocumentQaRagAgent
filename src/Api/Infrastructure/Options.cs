namespace DocQa.Api.Infrastructure;

public enum StorageProvider { Azure, Azurite, InMemory }
public enum SearchProvider { Azure, InMemory }
public enum AiProvider { AzureOpenAI, Fake }
public enum AuthMode { EasyAuth, Development }
public enum AccessScope { User, Tenant }
public enum MalwareScanMode { None, DefenderForStorage }

public sealed class AppOptions
{
    public StorageOptions Storage { get; set; } = new();
    public SearchIndexOptions Search { get; set; } = new();
    public AiOptions Ai { get; set; } = new();
    public DocumentIntelligenceOptions DocumentIntelligence { get; set; } = new();
    public UploadOptions Upload { get; set; } = new();
    public ChunkingOptions Chunking { get; set; } = new();
    public RetrievalOptions Retrieval { get; set; } = new();
    public AccessOptions Access { get; set; } = new();
    public IngestionOptions Ingestion { get; set; } = new();
}

public sealed class StorageOptions
{
    public StorageProvider Provider { get; set; } = StorageProvider.Azure;
    public string? BlobEndpoint { get; set; }
    public string? TableEndpoint { get; set; }
    /// <summary>Only used with the Azurite emulator. Azure always uses managed identity.</summary>
    public string? AzuriteConnectionString { get; set; }
    public string Container { get; set; } = "documents";
    public string Table { get; set; } = "documents";
}

public sealed class SearchIndexOptions
{
    public SearchProvider Provider { get; set; } = SearchProvider.Azure;
    public string? Endpoint { get; set; }
    public string IndexName { get; set; } = "docqa-chunks";
}

public sealed class AiOptions
{
    public AiProvider Provider { get; set; } = AiProvider.AzureOpenAI;
    /// <summary>Azure OpenAI / Foundry resource endpoint, e.g. https://name.openai.azure.com/</summary>
    public string? Endpoint { get; set; }
    public string ChatDeployment { get; set; } = "chat";
    public string EmbeddingDeployment { get; set; } = "embedding";
    public int EmbeddingDimensions { get; set; } = 1536;
    public int MaxOutputTokens { get; set; } = 900;
}

public sealed class DocumentIntelligenceOptions
{
    /// <summary>When on, PDFs use Document Intelligence (layout + OCR) instead of the built-in text extractor.</summary>
    public bool Enabled { get; set; }
    public string? Endpoint { get; set; }
}

public sealed class UploadOptions
{
    public long MaxBytes { get; set; } = 20 * 1024 * 1024;
    public MalwareScanMode MalwareScan { get; set; } = MalwareScanMode.None;
    public int MalwareScanTimeoutSeconds { get; set; } = 180;
}

public sealed class ChunkingOptions
{
    public int MaxChars { get; set; } = 1400;
    public int OverlapChars { get; set; } = 200;
}

public sealed class RetrievalOptions
{
    public int CandidateCount { get; set; } = 50;
    public int TopK { get; set; } = 6;
    /// <summary>Semantic reranker scores run from 0 to 4. Below this a chunk isn't evidence. Tune with the eval set.</summary>
    public double MinRerankerScore { get; set; } = 1.8;
    /// <summary>In-memory search only: share of question keywords a chunk must contain.</summary>
    public double MinKeywordCoverage { get; set; } = 0.5;
}

public sealed class AccessOptions
{
    /// <summary>EasyAuth trusts the X-MS-CLIENT-PRINCIPAL header, which Container Apps built-in auth sets and strips from callers.</summary>
    public AuthMode Mode { get; set; } = AuthMode.EasyAuth;
    /// <summary>User: people see only their own documents. Tenant: everyone in the Entra tenant shares them.</summary>
    public AccessScope Scope { get; set; } = AccessScope.User;
}

public sealed class IngestionOptions
{
    public int Workers { get; set; } = 2;
    /// <summary>Documents stuck in progress longer than this are queued again (e.g. after a replica restart).</summary>
    public int StaleAfterMinutes { get; set; } = 15;
}
