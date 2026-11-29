using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Driver;

namespace ExamPlatform.BuildingBlocks.Persistence;

public sealed class MongoTransactionalScope : ITransactionalScope
{
    private readonly IClientSessionHandle _session;
    private bool _completed;

    public IClientSessionHandle Session => _session;

    public MongoTransactionalScope(IClientSessionHandle session)
    {
        _session = session;
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_completed) return;
        await _session.CommitTransactionAsync(cancellationToken);
        _completed = true;
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_completed) return;
        if (_session.IsInTransaction)
        {
            await _session.AbortTransactionAsync(cancellationToken);
        }
        _completed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_completed && _session.IsInTransaction)
        {
            await _session.AbortTransactionAsync();
        }
        _session.Dispose();
    }
}

public sealed class MongoUnitOfWork : IUnitOfWork
{
    private readonly IMongoClient _client;
    private static readonly AsyncLocal<IClientSessionHandle?> CurrentSessionHolder = new();

    public static IClientSessionHandle? CurrentSession => CurrentSessionHolder.Value;

    public MongoUnitOfWork(IMongoClient client)
    {
        _client = client;
    }

    public async Task<ITransactionalScope> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
        session.StartTransaction(new TransactionOptions(
            readConcern: ReadConcern.Majority,
            writeConcern: WriteConcern.WMajority));
        return new MongoTransactionalScope(session);
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        using var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
        CurrentSessionHolder.Value = session;
        try
        {
            await session.WithTransactionAsync<object?>(
                async (_, ct) =>
                {
                    await action(ct);
                    return null;
                },
                new TransactionOptions(readConcern: ReadConcern.Majority, writeConcern: WriteConcern.WMajority),
                cancellationToken);
        }
        finally
        {
            CurrentSessionHolder.Value = null;
        }
    }

    public async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        using var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
        CurrentSessionHolder.Value = session;
        try
        {
            return await session.WithTransactionAsync(
                async (_, ct) => await action(ct),
                new TransactionOptions(readConcern: ReadConcern.Majority, writeConcern: WriteConcern.WMajority),
                cancellationToken);
        }
        finally
        {
            CurrentSessionHolder.Value = null;
        }
    }
}
