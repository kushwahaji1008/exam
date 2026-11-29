using ExamPlatform.BuildingBlocks.Common;

namespace ExamPlatform.BuildingBlocks.Abstractions;

public interface IRequest<out TResponse>
{
}

public interface ICommand : IRequest<Result>
{
}

public interface ICommand<TResponse> : IRequest<TResponse>
{
}

public interface IQuery<out TResponse> : IRequest<TResponse>
{
}

public interface IIdempotentCommand
{
    string IdempotencyKey { get; }
}

public interface ICommandHandler<in TCommand> where TCommand : ICommand
{
    Task<Result> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
}

public interface ICommandHandler<in TCommand, TResponse> where TCommand : ICommand<TResponse>
{
    Task<TResponse> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
}

public interface IQueryHandler<in TQuery, TResponse> where TQuery : IQuery<TResponse>
{
    Task<TResponse> HandleAsync(TQuery query, CancellationToken cancellationToken = default);
}

public interface IPipelineBehavior<in TRequest, TResponse>
    where TRequest : notnull
{
    Task<TResponse> HandleAsync(
        TRequest request,
        Func<Task<TResponse>> next,
        CancellationToken cancellationToken = default);
}

public interface IValidator<in TRequest>
{
    Task<IReadOnlyDictionary<string, string[]>> ValidateAsync(
        TRequest request,
        CancellationToken cancellationToken = default);
}

public interface ICqrsDispatcher
{
    Task<Result> SendAsync(ICommand command, CancellationToken cancellationToken = default);
    Task<TResponse> SendAsync<TResponse>(ICommand<TResponse> command, CancellationToken cancellationToken = default);
    Task<TResponse> QueryAsync<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default);
}
