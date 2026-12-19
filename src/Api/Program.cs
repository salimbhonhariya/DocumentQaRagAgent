using System.Threading.RateLimiting;
using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using DocQa.Api.Ai;
using DocQa.Api.Chat;
using DocQa.Api.Documents;
using DocQa.Api.Infrastructure;
using DocQa.Api.Ingestion;
using DocQa.Api.Search;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.Get<AppOptions>() ?? new AppOptions();
StartupChecks.Validate(options, builder.Environment);

var services = builder.Services;
services.AddSingleton(options).AddSingleton(options.Upload).AddSingleton(options.Chunking).AddSingleton(options.Retrieval);
services.AddProblemDetails();
services.ConfigureHttpJsonOptions(o => AppJson.Configure(o.SerializerOptions));

// Leave room for the multipart envelope around the file itself.
var maxRequest = options.Upload.MaxBytes + 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = maxRequest; k.AddServerHeader = false; });
services.Configure<FormOptions>(f => f.MultipartBodyLengthLimit = maxRequest);

if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    services.AddOpenTelemetry().UseAzureMonitor();

// One credential for every Azure service: managed identity in Azure (AZURE_CLIENT_ID picks the
// user-assigned identity), your 'az login' on a developer machine. There are no keys anywhere.
services.AddSingleton<TokenCredential>(_ => builder.Environment.IsProduction()
    ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(
        builder.Configuration["AZURE_CLIENT_ID"] ?? throw new InvalidOperationException("AZURE_CLIENT_ID must be set.")))
    : new DefaultAzureCredential());

if (options.Storage.Provider == StorageProvider.InMemory)
    services.AddSingleton<IDocumentBlobStore, InMemoryBlobStore>().AddSingleton<IDocumentRepository, InMemoryDocumentRepository>();
else
    services.AddSingleton<StorageClients>().AddSingleton<IDocumentBlobStore, AzureBlobStore>().AddSingleton<IDocumentRepository, TableDocumentRepository>();

if (options.Search.Provider == SearchProvider.InMemory) services.AddSingleton<ISearchIndex, InMemorySearchIndex>();
else services.AddSingleton<ISearchIndex, AzureAiSearchIndex>();

if (options.Ai.Provider == AiProvider.Fake)
{
    services.AddSingleton<FakeAiServices>();
    services.AddSingleton<IEmbeddingService>(sp => sp.GetRequiredService<FakeAiServices>());
    services.AddSingleton<IChatModel>(sp => sp.GetRequiredService<FakeAiServices>());
}
else
{
    services.AddSingleton<AzureOpenAiServices>();
    services.AddSingleton<IEmbeddingService>(sp => sp.GetRequiredService<AzureOpenAiServices>());
    services.AddSingleton<IChatModel>(sp => sp.GetRequiredService<AzureOpenAiServices>());
}

if (options.Access.Mode == AuthMode.Development) services.AddSingleton<IUserContextProvider, DevelopmentUserContextProvider>();
else services.AddSingleton<IUserContextProvider, EasyAuthUserContextProvider>();
services.AddHttpContextAccessor();
services.AddScoped(sp => (UserContext)sp.GetRequiredService<IHttpContextAccessor>().HttpContext!.Items[nameof(UserContext)]!);

services.AddSingleton<UploadValidator>().AddSingleton<DocumentAccess>().AddSingleton<Chunker>().AddSingleton<ITextExtractor, TextExtractor>();
services.AddSingleton<IngestionQueue>().AddSingleton<MalwareScanGate>().AddSingleton<IngestionPipeline>().AddSingleton<Readiness>();
services.AddSingleton<RagService>();
services.AddHostedService<IngestionWorker>();

services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    void PerUser(string policy, int perMinute) => limiter.AddPolicy(policy, http =>
    {
        var user = http.Items[nameof(UserContext)] as UserContext;
        return RateLimitPartition.GetFixedWindowLimiter($"{user?.TenantId}/{user?.UserId}",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) });
    });
    PerUser("chat", 30);
    PerUser("upload", 60);
});

var app = builder.Build();

app.UseExceptionHandler();
app.Use(async (http, next) =>
{
    var headers = http.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    // Not "no-referrer": built-in auth rejects changes (403) when the browser leaves out the Referer.
    headers["Referrer-Policy"] = "same-origin";
    headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/readyz", (Readiness r) => r.IsReady ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));

app.Use(async (http, next) =>
{
    if (!http.Request.Path.StartsWithSegments("/api")) { await next(); return; }
    if (http.RequestServices.GetRequiredService<IUserContextProvider>().Get(http) is not { } user)
    {
        await DocumentEndpoints.Problem(401, "not_signed_in", "Sign in to continue.").ExecuteAsync(http);
        return;
    }
    // Built-in auth uses cookies, so a malicious site could otherwise send requests as the user.
    // Browsers won't let other sites add this custom header.
    if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey("X-DocQa-Request"))
    {
        await DocumentEndpoints.Problem(400, "missing_header", "The X-DocQa-Request header is required.").ExecuteAsync(http);
        return;
    }
    http.Items[nameof(UserContext)] = user;
    await next();
});
app.UseRateLimiter();

var api = app.MapGroup("/api");
api.MapDocuments();
api.MapGet("/config", (UserContext user, UploadOptions upload) => new
{
    maxUploadBytes = upload.MaxBytes,
    allowedExtensions = UploadValidator.AllowedExtensions,
    user = user.Name,
    demoMode = options.Ai.Provider == AiProvider.Fake,
});
api.MapPost("/chat", async (ChatRequest request, UserContext user, RagService rag, CancellationToken ct) =>
{
    try
    {
        var prepared = await rag.PrepareAsync(user, request, ct);
        return TypedResults.ServerSentEvents(rag.StreamAsync(prepared, ct)) as IResult;
    }
    catch (ChatRejectedException ex)
    {
        return DocumentEndpoints.Problem(ex.StatusCode, ex.Code, ex.Message, ex.Documents);
    }
}).RequireRateLimiting("chat");
api.MapFallback(() => DocumentEndpoints.Problem(404, "not_found", "No such API endpoint."));

app.MapFallbackToFile("index.html");
app.Run();

public partial class Program;

/// <summary>Stops a production deployment from starting with development shortcuts.</summary>
internal static class StartupChecks
{
    public static void Validate(AppOptions o, IHostEnvironment env)
    {
        if (!env.IsProduction()) return;
        var problems = new List<string>();
        if (o.Access.Mode == AuthMode.Development) problems.Add("Access:Mode=Development");
        if (o.Storage.Provider != StorageProvider.Azure) problems.Add($"Storage:Provider={o.Storage.Provider}");
        if (o.Search.Provider != SearchProvider.Azure) problems.Add($"Search:Provider={o.Search.Provider}");
        if (o.Ai.Provider != AiProvider.AzureOpenAI) problems.Add($"Ai:Provider={o.Ai.Provider}");
        if (problems.Count > 0) throw new InvalidOperationException($"Not allowed in Production: {string.Join(", ", problems)}.");
    }
}
