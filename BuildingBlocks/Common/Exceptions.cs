namespace ExamPlatform.BuildingBlocks.Common;

public class DomainException : Exception
{
    public string Code { get; }

    public DomainException(string message, string code = "domain_rule_violation")
        : base(message)
    {
        Code = code;
    }
}

public sealed class ValidationException : DomainException
{
    public IReadOnlyDictionary<string, string[]> Errors { get; }

    public ValidationException(string message, IDictionary<string, string[]>? errors = null)
        : base(message, "validation_failed")
    {
        Errors = errors is not null
            ? new Dictionary<string, string[]>(errors)
            : new Dictionary<string, string[]>();
    }
}

public sealed class ResourceNotFoundException : DomainException
{
    public ResourceNotFoundException(string resourceName, string key)
        : base($"{resourceName} '{key}' was not found.", "resource_not_found")
    {
    }

    public ResourceNotFoundException(string message)
        : base(message, "resource_not_found")
    {
    }
}

public sealed class ForbiddenAccessException : DomainException
{
    public ForbiddenAccessException(string message = "You do not have permission to perform this action.")
        : base(message, "forbidden")
    {
    }
}

public sealed class ConflictException : DomainException
{
    public ConflictException(string message, string code = "conflict")
        : base(message, code)
    {
    }
}

public sealed class ConcurrencyException : DomainException
{
    public ConcurrencyException(string resourceName, string key)
        : base($"Concurrent modification conflict detected for {resourceName} '{key}'. Please retry.", "concurrency_conflict")
    {
    }
}
