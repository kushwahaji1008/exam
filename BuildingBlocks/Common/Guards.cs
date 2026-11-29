using System.Runtime.CompilerServices;

namespace ExamPlatform.BuildingBlocks.Common;

public static class Guard
{
    public static T NotNull<T>(T? value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : class
    {
        if (value is null)
            throw new DomainException($"{paramName} is required.", "required_value");
        return value;
    }

    public static string NotNullOrWhiteSpace(
        string? value,
        [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException($"{paramName} must not be empty.", "required_string");
        return value.Trim();
    }

    public static int Positive(int value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (value <= 0)
            throw new DomainException($"{paramName} must be greater than zero.", "invalid_range");
        return value;
    }

    public static decimal NonNegative(decimal value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (value < 0)
            throw new DomainException($"{paramName} cannot be negative.", "invalid_range");
        return value;
    }

    public static double InRange(double value, double min, double max, [CallerArgumentExpression(nameof(value))] string? paramName = null)
    {
        if (value < min || value > max)
            throw new DomainException($"{paramName} must be between {min} and {max}.", "invalid_range");
        return value;
    }
}
