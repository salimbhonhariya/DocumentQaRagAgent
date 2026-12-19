using System.Security.Cryptography;
using DocQa.Api.Infrastructure;
using DocQa.Api.Ingestion;
using DocQa.Api.Search;
using Microsoft.AspNetCore.Mvc;

namespace DocQa.Api.Documents;

public static class DocumentEndpoints
{
    public static void MapDocuments(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/documents");
        group.MapPost("/", UploadAsync).DisableAntiforgery().RequireRateLimiting("upload");
        group.MapGet("/", async (UserContext user, DocumentAccess access, CancellationToken ct) =>
            (await access.ListAsync(user, ct)).Select(DocumentDto.From));
        group.MapGet("/{id}", async (string id, UserContext user, DocumentAccess access, CancellationToken ct) =>
            await access.FindAsync(user, id, ct) is { } doc ? Results.Ok(DocumentDto.From(doc)) : NotFound());
        group.MapGet("/{id}/content", ContentAsync);
        group.MapPost("/{id}/reindex", ReindexAsync).RequireRateLimiting("upload");
        group.MapDelete("/{id}", DeleteAsync);
    }

    private static async Task<IResult> UploadAsync(
        [FromForm] IFormFile file, [FromForm] string? tags, UserContext user, UploadValidator validator, UploadOptions options,
        IDocumentBlobStore blobs, IDocumentRepository repository, IngestionQueue queue, ILoggerFactory loggers, CancellationToken ct)
    {
        if (file.Length > options.MaxBytes)
            return Problem(413, "too_large", $"The file is larger than the {options.MaxBytes / (1024 * 1024)} MB limit.");

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();

        ValidatedUpload upload;
        IReadOnlyList<string> tagList;
        try
        {
            upload = validator.Validate(file.FileName, file.ContentType, bytes);
            tagList = ParseTags(tags);
        }
        catch (UploadRejectedException ex)
        {
            return Problem(ex.Code == "too_large" ? 413 : ex.Code is "unsupported_type" or "mime_mismatch" ? 415 : 400, ex.Code, ex.Message);
        }

        var id = Guid.NewGuid().ToString("N");
        var record = new DocumentRecord
        {
            TenantId = user.TenantId, OwnerId = user.UserId, DocumentId = id, FileName = upload.FileName, ContentType = upload.ContentType,
            SizeBytes = bytes.LongLength, BlobName = $"{user.TenantId}/{user.UserId}/{id}/source{upload.Extension}",
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), Tags = tagList,
        };

        // Blob first, then the record: a record always points to a file that exists.
        await blobs.UploadAsync(record.BlobName, new MemoryStream(bytes, writable: false), upload.ContentType,
            new Dictionary<string, string> { ["documentId"] = id, ["sha256"] = record.Sha256 }, ct);
        try
        {
            await repository.AddAsync(record, ct);
        }
        catch
        {
            await blobs.DeleteAsync(record.BlobName, CancellationToken.None);
            throw;
        }
        await queue.EnqueueAsync(new IngestionJob(user.TenantId, id, record.Version), ct);
        loggers.CreateLogger("Documents").LogInformation("Stored document {DocumentId} ({SizeBytes} bytes, {ContentType})", id, record.SizeBytes, record.ContentType);
        return Results.Accepted($"/api/documents/{id}", DocumentDto.From(record));
    }

    private static async Task<IResult> ContentAsync(string id, UserContext user, DocumentAccess access, IDocumentBlobStore blobs, CancellationToken ct)
    {
        if (await access.FindAsync(user, id, ct) is not { } doc) return NotFound();
        // Always a download, never shown inline, so an uploaded file can't run in this site's origin.
        return Results.File(await blobs.OpenReadAsync(doc.BlobName, ct), "application/octet-stream", doc.FileName);
    }

    private static async Task<IResult> ReindexAsync(string id, UserContext user, DocumentAccess access, IDocumentRepository repository, IngestionQueue queue, CancellationToken ct)
    {
        if (await access.FindAsync(user, id, ct) is not { } doc) return NotFound();
        if (doc.IsInProgress) return Problem(409, "already_processing", "This document is already being processed.");
        var next = doc with { Status = DocumentStatus.Uploaded, Error = null, ChunkCount = null, ReadyAt = null, Version = doc.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
        if (!await repository.UpdateAsync(next, ct)) return NotFound();
        await queue.EnqueueAsync(new IngestionJob(doc.TenantId, id, next.Version), ct);
        return Results.Accepted($"/api/documents/{id}", DocumentDto.From(next));
    }

    private static async Task<IResult> DeleteAsync(string id, UserContext user, DocumentAccess access, IDocumentRepository repository, IDocumentBlobStore blobs, ISearchIndex index, CancellationToken ct)
    {
        if (await access.FindAsync(user, id, ct) is not { } doc) return NotFound();
        // Chunks first, so the text stops being searchable at once. The record goes last, so a
        // failed delete can be repeated. If ingestion is running, it sees the missing record and cleans up.
        await index.DeleteByDocumentAsync(doc.TenantId, id, keepVersion: null, ct);
        await blobs.DeleteAsync(doc.BlobName, ct);
        await repository.DeleteAsync(doc.TenantId, id, ct);
        return Results.NoContent();
    }

    internal static IReadOnlyList<string> ParseTags(string? tags)
    {
        var list = (tags ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.ToLowerInvariant()).Distinct().ToList();
        if (list.Count > 10 || list.Any(t => t.Length > 40))
            throw new UploadRejectedException("invalid_tags", "Use at most 10 tags of up to 40 characters.");
        return list;
    }

    private static IResult NotFound() => Problem(404, "not_found", "That document doesn't exist.");

    public static IResult Problem(int status, string code, string detail, object? documents = null) =>
        Results.Problem(detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code, ["documents"] = documents });
}
