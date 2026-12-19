using System.Text;
using System.Text.Json;

namespace DocQa.Api.Infrastructure;

public sealed record UserContext(string TenantId, string UserId, string? Name);

public interface IUserContextProvider
{
    /// <summary>Returns null when the caller isn't signed in.</summary>
    UserContext? Get(HttpContext http);
}

/// <summary>
/// Reads the identity that Container Apps built-in authentication puts in
/// X-MS-CLIENT-PRINCIPAL. The platform removes that header from outside requests, so it
/// can be trusted only while built-in auth is on and ingress is the only way in.
/// </summary>
public sealed class EasyAuthUserContextProvider : IUserContextProvider
{
    private static readonly string[] TenantClaims = ["tid", "http://schemas.microsoft.com/identity/claims/tenantid"];
    private static readonly string[] UserClaims = ["oid", "http://schemas.microsoft.com/identity/claims/objectidentifier"];

    private sealed record Principal(List<PrincipalClaim>? Claims);
    private sealed record PrincipalClaim(string Typ, string Val);

    public UserContext? Get(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("X-MS-CLIENT-PRINCIPAL", out var header)) return null;
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(header.ToString()));
            var claims = JsonSerializer.Deserialize<Principal>(json, JsonSerializerOptions.Web)?.Claims ?? [];
            string? Find(string[] types) => claims.FirstOrDefault(c => types.Contains(c.Typ))?.Val;
            // Both IDs go into storage paths and filters, so accept only GUIDs.
            return Guid.TryParse(Find(TenantClaims), out var tenant) && Guid.TryParse(Find(UserClaims), out var user)
                ? new UserContext(tenant.ToString(), user.ToString(), Find(["name", "preferred_username"]))
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }
}

/// <summary>Local development only. X-Dev-Tenant and X-Dev-User switch identity, to try tenant isolation.</summary>
public sealed class DevelopmentUserContextProvider : IUserContextProvider
{
    public UserContext Get(HttpContext http) => new(Read(http, "X-Dev-Tenant", "dev-tenant"), Read(http, "X-Dev-User", "dev-user"), "Developer");

    private static string Read(HttpContext http, string header, string fallback)
    {
        var value = http.Request.Headers[header].ToString();
        return value.Length is > 0 and <= 40 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? value : fallback;
    }
}
