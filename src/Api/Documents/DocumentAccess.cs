using DocQa.Api.Infrastructure;

namespace DocQa.Api.Documents;

/// <summary>The one place that decides which documents a user may see. Every endpoint goes through it.</summary>
public sealed class DocumentAccess(IDocumentRepository repository, AppOptions options)
{
    /// <summary>Owner to filter by, or null when the whole tenant shares documents.</summary>
    public string? OwnerFilter(UserContext user) => options.Access.Scope == AccessScope.User ? user.UserId : null;

    public async Task<IReadOnlyList<DocumentRecord>> ListAsync(UserContext user, CancellationToken ct)
    {
        var owner = OwnerFilter(user);
        return (await repository.ListAsync(user.TenantId, ct)).Where(d => owner is null || d.OwnerId == owner)
            .OrderByDescending(d => d.UploadedAt).ToList();
    }

    /// <summary>Returns null both when the document doesn't exist and when it belongs to someone else.</summary>
    public async Task<DocumentRecord?> FindAsync(UserContext user, string id, CancellationToken ct)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var doc = await repository.GetAsync(user.TenantId, id, ct);
        var owner = OwnerFilter(user);
        return doc is not null && (owner is null || doc.OwnerId == owner) ? doc : null;
    }
}
