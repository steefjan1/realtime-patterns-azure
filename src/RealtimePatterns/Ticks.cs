using System.Collections.Concurrent;
using System.Threading.Channels;

namespace RealtimePatterns;

/// <summary>One event, delivered six different ways.</summary>
public sealed record Tick(long Id, string Symbol, decimal Price, DateTimeOffset At);

/// <summary>
/// The single event source behind every endpoint in this sample.
/// It produces one tick per second and fans it out to every subscriber.
/// A small replay buffer lets long polling and SSE resume without gaps.
/// </summary>
public sealed class TickBroadcaster : BackgroundService
{
    private const int ReplayBufferSize = 100;

    private readonly ConcurrentDictionary<Guid, Channel<Tick>> _subscribers = new();
    private readonly ConcurrentQueue<Tick> _replay = new();
    private readonly ILogger<TickBroadcaster> _logger;
    private long _sequence;

    public TickBroadcaster(ILogger<TickBroadcaster> logger) => _logger = logger;

    public int SubscriberCount => _subscribers.Count;

    public Tick? Latest { get; private set; }

    /// <summary>Returns every buffered tick newer than <paramref name="afterId"/>.</summary>
    public IReadOnlyList<Tick> Replay(long afterId) =>
        _replay.Where(tick => tick.Id > afterId).OrderBy(tick => tick.Id).ToArray();

    public (Guid Id, ChannelReader<Tick> Reader) Subscribe()
    {
        // Bounded and drop-oldest: a slow client must never stall the broadcaster.
        var channel = Channel.CreateBounded<Tick>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        var id = Guid.NewGuid();
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var random = new Random();
        var price = 100m;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                price = Math.Round(Math.Max(1m, price + (decimal)(random.NextDouble() - 0.5)), 2);

                var tick = new Tick(
                    Interlocked.Increment(ref _sequence),
                    "CONTOSO",
                    price,
                    DateTimeOffset.UtcNow);

                Latest = tick;

                _replay.Enqueue(tick);
                while (_replay.Count > ReplayBufferSize && _replay.TryDequeue(out _))
                {
                }

                foreach (var channel in _subscribers.Values)
                {
                    channel.Writer.TryWrite(tick);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Tick broadcaster stopping.");
        }
    }
}

/// <summary>Backs the polling sample. A job finishes after a few seconds.</summary>
public sealed class JobStore
{
    private readonly ConcurrentDictionary<Guid, JobState> _jobs = new();

    public JobState Start(TimeSpan duration)
    {
        var job = new JobState(Guid.NewGuid(), DateTimeOffset.UtcNow.Add(duration));
        _jobs[job.Id] = job;
        return job;
    }

    public bool TryGet(Guid id, out JobState job) => _jobs.TryGetValue(id, out job!);
}

public sealed record JobState(Guid Id, DateTimeOffset CompletesAt)
{
    private int _pollCount;

    public int Polls => _pollCount;

    public bool IsComplete => DateTimeOffset.UtcNow >= CompletesAt;

    public int RecordPoll() => Interlocked.Increment(ref _pollCount);
}
