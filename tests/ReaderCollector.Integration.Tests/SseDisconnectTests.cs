using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReaderCollector.Application.Models;
using ReaderCollector.Application.Services;
using Xunit;

namespace ReaderCollector.Integration.Tests;

public sealed class SseDisconnectTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamLogs_AwaitsOutstandingReadBeforeDisposal(bool stopHost)
    {
        var broadcaster = new ControlledBroadcaster();
        await using var host = await TestHostHarness.StartAsync(builder =>
        {
            builder.Services.RemoveAll<IRealtimeLogBroadcaster>();
            builder.Services.AddSingleton<IRealtimeLogBroadcaster>(broadcaster);
        });

        // Invoke the real mapped handler directly so Kestrel cannot absorb a disposal exception.
        var routes = ((IEndpointRouteBuilder)host.App).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        var endpoint = Assert.Single(routes, route => route.RoutePattern.RawText == "/api/logs/stream");
        var stream = endpoint.RequestDelegate;
        Assert.NotNull(stream);
        await using var scope = host.App.Services.CreateAsyncScope();
        using var disconnect = new CancellationTokenSource();
        using var output = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            RequestAborted = disconnect.Token
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/logs/stream";
        context.Response.Body = output;

        var request = stream(context);
        try
        {
            await broadcaster.ReadStarted.Task.WaitAsync(Timeout);
            Assert.Equal(1, broadcaster.ActiveSubscriberCount);
            if (stopHost)
            {
                host.App.Lifetime.StopApplication();
            }
            else
            {
                await disconnect.CancelAsync().WaitAsync(Timeout);
            }

            await broadcaster.CancellationSeen.Task.WaitAsync(Timeout);
            // Give the cancellation continuation a chance to run while MoveNextAsync
            // is still blocked. The read can only finish once the test releases it.
            await Task.WhenAny(request, broadcaster.Disposed.Task, Task.Delay(100));
            Assert.False(broadcaster.Disposed.Task.IsCompleted);
            Assert.False(request.IsCompleted);
        }
        finally
        {
            broadcaster.FinishRead.TrySetResult();
            await request.WaitAsync(Timeout);
        }

        Assert.True(await broadcaster.Disposed.Task.WaitAsync(Timeout));
        Assert.Equal(0, broadcaster.ActiveSubscriberCount);
    }

    private sealed class ControlledBroadcaster :
        IRealtimeLogBroadcaster, IAsyncEnumerable<RealtimeLogEvent>, IAsyncEnumerator<RealtimeLogEvent>
    {
        private CancellationToken _token;
        private Task<bool>? _pending;

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActiveSubscriberCount => ReadStarted.Task.IsCompleted && !Disposed.Task.IsCompleted ? 1 : 0;
        public RealtimeLogEvent Current => throw new InvalidOperationException("No event was produced.");

        public void Publish(RealtimeLogEvent evt) { }

        public IAsyncEnumerable<RealtimeLogEvent> SubscribeAsync(string? deviceId, CancellationToken ct)
        {
            _token = ct;
            return this;
        }

        public IAsyncEnumerator<RealtimeLogEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.CanBeCanceled)
            {
                _token = cancellationToken;
            }
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            if (_pending is not null)
            {
                throw new InvalidOperationException("Overlapping reads on a single subscription.");
            }
            _pending = ReadAsync();
            return new ValueTask<bool>(_pending);
        }

        private async Task<bool> ReadAsync()
        {
            using var registration = _token.Register(() => CancellationSeen.TrySetResult());
            ReadStarted.TrySetResult();
            await FinishRead.Task;
            _token.ThrowIfCancellationRequested();
            return false;
        }

        public ValueTask DisposeAsync()
        {
            var readFinished = _pending is { IsCompleted: true };
            if (!Disposed.TrySetResult(readFinished) || !readFinished)
            {
                throw new NotSupportedException("Subscription disposed twice or during MoveNextAsync.");
            }
            return ValueTask.CompletedTask;
        }
    }
}
