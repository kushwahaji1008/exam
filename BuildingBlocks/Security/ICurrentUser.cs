using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace ExamPlatform.BuildingBlocks.Security;

public interface ICurrentUser
{
    string? UserId { get; }
    string? Email { get; }
    bool IsAuthenticated { get; }
    IReadOnlyCollection<string> Roles { get; }
    bool IsInRole(string role);
    bool IsStaff { get; }
    bool IsAdmin { get; }
    bool IsSuperAdmin { get; }
}

/// <summary>
/// Resolves authenticated user identity and non-numeric role names safely across all JWT claim formats.
/// </summary>
public sealed class HttpContextCurrentUser : ICurrentUser
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpContextCurrentUser(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    private ClaimsPrincipal? Principal => _httpContextAccessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string? UserId
    {
        get
        {
            var principal = Principal;
            if (principal is null) return null;
            return principal.FindFirst("userId")?.Value
                ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst("sub")?.Value;
        }
    }

    public string? Email =>
        Principal?.FindFirst(ClaimTypes.Email)?.Value
        ?? Principal?.FindFirst("email")?.Value;

    public IReadOnlyCollection<string> Roles
    {
        get
        {
            var principal = Principal;
            if (principal is null) return Array.Empty<string>();

            return principal.FindAll(ClaimTypes.Role)
                .Concat(principal.FindAll("role"))
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v) && !int.TryParse(v, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public bool IsInRole(string role)
    {
        if (string.IsNullOrWhiteSpace(role) || Principal is null) return false;
        return Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsSuperAdmin => IsInRole("SuperAdmin");
    public bool IsAdmin => IsInRole("Admin") || IsSuperAdmin;
    public bool IsStaff => IsInRole("Teacher") || IsAdmin;
}
