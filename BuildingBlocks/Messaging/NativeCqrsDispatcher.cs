using System.Collections.Concurrent;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.Extensions.DependencyInjection;

namespace ExamPlatform.BuildingBlocks.Messaging;

/// <summary>
/// Lightweight strongly-typed in-process CQRS dispatcher with ordered pipeline behavior support.
/// Avoids runtime dynamic dispatch overhead and heavy external reflection frameworks.
/// </summary>
public sealed class NativeCqrsDispatcher : ICqrsDispatcher
{
    private static readonly ConcurrentDictionary<(Type RequestType, Type ResponseType, int Kind), object> WrapperCache = new();
    private readonly IServiceProvider _serviceProvider;

    public NativeCqrsDispatcher(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public Task<Result> SendAsync(ICommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var wrapper = (CommandHandlerWrapper)WrapperCache.GetOrAdd(
            (command.GetType(), typeof(Result), 0),
            static key => Activator.CreateInstance(typeof(CommandHandlerWrapperImpl<>).MakeGenericType(key.RequestType))!);

        return wrapper.HandleAsync(command, _serviceProvider, cancellationToken);
    }

    public Task<TResponse> SendAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var wrapper = (RequestHandlerWrapper<TResponse>)WrapperCache.GetOrAdd(
            (command.GetType(), typeof(TResponse), 1),
            static key => Activator.CreateInstance(typeof(CommandHandlerWrapperImpl<,>).MakeGenericType(key.RequestType, key.ResponseType))!);

        return wrapper.HandleAsync(command, _serviceProvider, cancellationToken);
    }

    public Task<TResponse> QueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var wrapper = (RequestHandlerWrapper<TResponse>)WrapperCache.GetOrAdd(
            (query.GetType(), typeof(TResponse), 2),
            static key => Activator.CreateInstance(typeof(QueryHandlerWrapperImpl<,>).MakeGenericType(key.RequestType, key.ResponseType))!);

        return wrapper.HandleAsync(query, _serviceProvider, cancellationToken);
    }

    private abstract class CommandHandlerWrapper
    {
        public abstract Task<Result> HandleAsync(ICommand command, IServiceProvider sp, CancellationToken ct);
    }

    private sealed class CommandHandlerWrapperImpl<TCommand> : CommandHandlerWrapper where TCommand : ICommand
    {
        public override Task<Result> HandleAsync(ICommand command, IServiceProvider sp, CancellationToken ct)
        {
            var typed = (TCommand)command;
            var handler = sp.GetRequiredService<ICommandHandler<TCommand>>();
            var behaviors = sp.GetServices<IPipelineBehavior<TCommand, Result>>().Reverse();

            Func<Task<Result>> next = () => handler.HandleAsync(typed, ct);
            foreach (var behavior in behaviors)
            {
                var currentNext = next;
                next = () => behavior.HandleAsync(typed, currentNext, ct);
            }
            return next();
        }
    }

    private abstract class RequestHandlerWrapper<TResponse>
    {
        public abstract Task<TResponse> HandleAsync(object request, IServiceProvider sp, CancellationToken ct);
    }

    private sealed class CommandHandlerWrapperImpl<TCommand, TResponse> : RequestHandlerWrapper<TResponse>
        where TCommand : ICommand<TResponse>
    {
        public override Task<TResponse> HandleAsync(object request, IServiceProvider sp, CancellationToken ct)
        {
            var typed = (TCommand)request;
            var handler = sp.GetRequiredService<ICommandHandler<TCommand, TResponse>>();
            var behaviors = sp.GetServices<IPipelineBehavior<TCommand, TResponse>>().Reverse();

            Func<Task<TResponse>> next = () => handler.HandleAsync(typed, ct);
            foreach (var behavior in behaviors)
            {
                var currentNext = next;
                next = () => behavior.HandleAsync(typed, currentNext, ct);
            }
            return next();
        }
    }

    private sealed class QueryHandlerWrapperImpl<TQuery, TResponse> : RequestHandlerWrapper<TResponse>
        where TQuery : IQuery<TResponse>
    {
        public override Task<TResponse> HandleAsync(object request, IServiceProvider sp, CancellationToken ct)
        {
            var typed = (TQuery)request;
            var handler = sp.GetRequiredService<IQueryHandler<TQuery, TResponse>>();
            var behaviors = sp.GetServices<IPipelineBehavior<TQuery, TResponse>>().Reverse();

            Func<Task<TResponse>> next = () => handler.HandleAsync(typed, ct);
            foreach (var behavior in behaviors)
            {
                var currentNext = next;
                next = () => behavior.HandleAsync(typed, currentNext, ct);
            }
            return next();
        }
    }
}

public sealed class ValidationPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private readonly IEnumerable<IValidator<TRequest>> _validators;

    public ValidationPipelineBehavior(IEnumerable<IValidator<TRequest>> validators)
    {
        _validators = validators;
    }

    public async Task<TResponse> HandleAsync(
        TRequest request,
        Func<Task<TResponse>> next,
        CancellationToken cancellationToken = default)
    {
        var allErrors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var validator in _validators)
        {
            var errors = await validator.ValidateAsync(request, cancellationToken);
            foreach (var kvp in errors)
            {
                if (kvp.Value.Length == 0) continue;
                allErrors[kvp.Key] = allErrors.TryGetValue(kvp.Key, out var existing)
                    ? existing.Concat(kvp.Value).Distinct().ToArray()
                    : kvp.Value;
            }
        }

        if (allErrors.Count > 0)
            throw new ValidationException("One or more validation errors occurred.", allErrors);

        return await next();
    }
}
