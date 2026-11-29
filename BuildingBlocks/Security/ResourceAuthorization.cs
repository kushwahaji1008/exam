using ExamPlatform.BuildingBlocks.Common;

namespace ExamPlatform.BuildingBlocks.Security;

public interface IOwnedResource
{
    string? OwnerId { get; }
    bool IsAccessibleTo(string userId) =>
        !string.IsNullOrWhiteSpace(userId) &&
        !string.IsNullOrWhiteSpace(OwnerId) &&
        string.Equals(OwnerId, userId, StringComparison.Ordinal);
}

public interface IResourceAuthorizationService
{
    bool CanAccess(IOwnedResource resource, bool allowStaffOverride = false);
    void EnsureCanAccess(IOwnedResource resource, string actionDescription = "access this resource", bool allowStaffOverride = false);
}

public sealed class ResourceOwnershipAuthorizationService : IResourceAuthorizationService
{
    private readonly ICurrentUser _currentUser;

    public ResourceOwnershipAuthorizationService(ICurrentUser currentUser)
    {
        _currentUser = currentUser;
    }

    public bool CanAccess(IOwnedResource resource, bool allowStaffOverride = false)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (!_currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(_currentUser.UserId))
            return false;

        if (_currentUser.IsAdmin)
            return true;

        if (allowStaffOverride && _currentUser.IsStaff)
            return true;

        return resource.IsAccessibleTo(_currentUser.UserId);
    }

    public void EnsureCanAccess(
        IOwnedResource resource,
        string actionDescription = "access this resource",
        bool allowStaffOverride = false)
    {
        if (!CanAccess(resource, allowStaffOverride))
            throw new ForbiddenAccessException($"You are not authorized to {actionDescription}.");
    }
}
