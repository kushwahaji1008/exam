namespace NotificationService.Services;

public sealed record NotificationRecipientInfo(
    string UserId,
    string Email,
    string Role,
    bool IsDeleted);

/// <summary>
/// Port decoupling NotificationService from AuthService's internal database.
/// </summary>
public interface INotificationRecipientDirectory
{
    Task<NotificationRecipientInfo?> ResolveByUserIdAsync(string userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NotificationRecipientInfo>> ResolveByRoleAsync(string role, CancellationToken cancellationToken = default);
}
