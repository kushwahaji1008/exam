using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ExamPlatform.BuildingBlocks.Abstractions;

namespace ExamPlatform.BuildingBlocks.Messaging;

/// <summary>
/// Non-blocking bounded channel signal per consumer group ("outbox", "jobs", etc.).
/// Producers call Signal without awaiting I/O so HTTP request threads stay fast.
/// </summary>
public sealed class ChannelOutboxWakeupSignal : IOutboxWakeupSignal
{
    private readonly ConcurrentDictionary<string, Channel<string>> _channels = new(StringComparer.OrdinalIgnoreCase);

    private Channel<string> GetOrCreateChannel(string channel) =>
        _channels.GetOrAdd(
            string.IsNullOrWhiteSpace(channel) ? "default" : channel.Trim(),
            _ => Channel.CreateBounded<string>(new BoundedChannelOptions(1000)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite
            }));

    public void Signal(string channel = "default")
    {
        var key = string.IsNullOrWhiteSpace(channel) ? "default" : channel.Trim();
        GetOrCreateChannel(key).Writer.TryWrite(key);
    }

    public async IAsyncEnumerable<string> WaitForSignalsAsync(
        string channel = "default",
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reader = GetOrCreateChannel(channel).Reader;
        await foreach (var item in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }
    }
}
