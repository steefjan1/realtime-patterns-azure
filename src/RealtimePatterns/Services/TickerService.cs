using Grpc.Core;
using RealtimePatterns.Grpc;

namespace RealtimePatterns.Services;

public sealed class TickerService : Ticker.TickerBase
{
    private readonly TickBroadcaster _bus;
    private readonly ILogger<TickerService> _logger;

    public TickerService(TickBroadcaster bus, ILogger<TickerService> logger)
    {
        _bus = bus;
        _logger = logger;
    }

    /// <summary>Server streaming. The client asks once, then listens.</summary>
    public override async Task Subscribe(
        SubscribeRequest request,
        IServerStreamWriter<TickMessage> responseStream,
        ServerCallContext context)
    {
        var (id, reader) = _bus.Subscribe();

        try
        {
            foreach (var missed in _bus.Replay(request.AfterId))
            {
                await responseStream.WriteAsync(Map(missed));
            }

            await foreach (var tick in reader.ReadAllAsync(context.CancellationToken))
            {
                await responseStream.WriteAsync(Map(tick));
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("gRPC subscriber disconnected.");
        }
        finally
        {
            _bus.Unsubscribe(id);
        }
    }

    /// <summary>Bidirectional streaming. Both sides talk whenever they want.</summary>
    public override async Task SubscribeInteractive(
        IAsyncStreamReader<FilterMessage> requestStream,
        IServerStreamWriter<TickMessage> responseStream,
        ServerCallContext context)
    {
        var minPrice = 0d;
        var (id, reader) = _bus.Subscribe();

        var filterLoop = Task.Run(async () =>
        {
            try
            {
                await foreach (var filter in requestStream.ReadAllAsync(context.CancellationToken))
                {
                    minPrice = filter.MinPrice;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, context.CancellationToken);

        try
        {
            await foreach (var tick in reader.ReadAllAsync(context.CancellationToken))
            {
                if ((double)tick.Price < minPrice)
                {
                    continue;
                }

                await responseStream.WriteAsync(Map(tick));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _bus.Unsubscribe(id);
            await filterLoop.ConfigureAwait(false);
        }
    }

    private static TickMessage Map(Tick tick) => new()
    {
        Id = tick.Id,
        Symbol = tick.Symbol,
        Price = (double)tick.Price,
        At = tick.At.ToString("O")
    };
}
