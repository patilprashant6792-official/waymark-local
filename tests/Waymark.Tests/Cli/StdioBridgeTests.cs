using System.Net;
using System.Threading.Channels;
using ModelContextProtocol.Protocol;
using Waymark.Host.Cli;
using Waymark.Host.Edge;

namespace Waymark.Tests.Cli;

public sealed class StdioBridgeTests
{
    private static readonly EdgeOptions Edge = new(47100, 47101);

    private static JsonRpcRequest Request(long id, string method = "tools/list") => new() { Id = new RequestId(id), Method = method };

    private static JsonRpcResponse Response(long id) => new() { Id = new RequestId(id), Result = "ok" };

    private static Task<bool> RunAsync(FakeTransport client, FakeTransport waymark, string? refusal = null, TextWriter? error = null) =>
        new StdioBridge(client, waymark, refusal, failure => BridgeProgram.Explain(failure, Edge), error ?? TextWriter.Null)
            .RunAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    /// <summary>A client that ends the session once it has its answer.</summary>
    private static FakeTransport ClientThatLeavesAfterItsAnswer()
    {
        var client = new FakeTransport();
        client.OnSend = (_, _) =>
        {
            client.Close();
            return Task.CompletedTask;
        };
        return client;
    }

    [Fact]
    public async Task RequestsGoToWaymarkAndAnswersComeBack()
    {
        await using var client = ClientThatLeavesAfterItsAnswer();
        await using var waymark = new FakeTransport();
        waymark.OnSend = (message, _) =>
        {
            waymark.Receive(Response(message is JsonRpcRequest request ? (long)request.Id.Id! : 0));
            return Task.CompletedTask;
        };
        client.Receive(Request(7));

        Assert.True(await RunAsync(client, waymark));

        Assert.IsType<JsonRpcRequest>(Assert.Single(waymark.Sent));
        Assert.Equal(new RequestId(7), Assert.IsType<JsonRpcResponse>(Assert.Single(client.Sent)).Id);
    }

    // A cancel notice is worthless when it waits behind the call it cancels.
    [Fact]
    public async Task ASlowCallDoesNotHoldTheNextMessage()
    {
        await using var client = new FakeTransport();
        await using var waymark = new FakeTransport();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waymark.OnSend = (message, _) =>
        {
            if (message is JsonRpcNotification)
            {
                cancelled.SetResult();
                client.Close();
                return Task.CompletedTask;
            }

            return cancelled.Task;
        };
        client.Receive(Request(1, "tools/call"));
        client.Receive(new JsonRpcNotification { Method = "notifications/cancelled" });

        await RunAsync(client, waymark);

        Assert.True(cancelled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AFailedCallIsAnsweredAndLogged()
    {
        await using var client = ClientThatLeavesAfterItsAnswer();
        await using var waymark = new FakeTransport { OnSend = (_, _) => throw new HttpRequestException("refused") };
        using var error = new StringWriter();
        client.Receive(Request(3));

        await RunAsync(client, waymark, error: error);

        var answer = Assert.IsType<JsonRpcError>(Assert.Single(client.Sent));
        Assert.Equal(new RequestId(3), answer.Id);
        Assert.Equal(StdioBridge.ErrorCode, answer.Error.Code);
        Assert.Contains("waymark start", answer.Error.Message, StringComparison.Ordinal);
        Assert.Contains("waymark start", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedNoticeHasNobodyToAnswer()
    {
        await using var client = new FakeTransport();
        await using var waymark = new FakeTransport
        {
            OnSend = (_, _) =>
            {
                client.Close();
                throw new HttpRequestException("refused");
            }
        };
        using var error = new StringWriter();
        client.Receive(new JsonRpcNotification { Method = "notifications/initialized" });

        await RunAsync(client, waymark, error: error);

        Assert.Empty(client.Sent);
        Assert.NotEmpty(error.ToString());
    }

    [Fact]
    public async Task WithoutAKeyNothingIsSentAndTheClientIsToldWhatToDo()
    {
        await using var client = ClientThatLeavesAfterItsAnswer();
        await using var waymark = new FakeTransport();
        client.Receive(Request(1, "initialize"));

        await RunAsync(client, waymark, BridgeProgram.MissingKey(Edge));

        Assert.Empty(waymark.Sent);
        var message = Assert.IsType<JsonRpcError>(Assert.Single(client.Sent)).Error.Message;
        Assert.Contains(BridgeProgram.KeyVariable, message, StringComparison.Ordinal);
        Assert.Contains("http://localhost:47100/access-keys", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledBridgeEndsWithoutAnError()
    {
        await using var client = new FakeTransport();
        await using var waymark = new FakeTransport { OnSend = (_, ct) => Task.Delay(Timeout.Infinite, ct) };
        client.Receive(Request(1));
        using var stop = new CancellationTokenSource();
        var bridge = new StdioBridge(client, waymark, null, _ => "failed", TextWriter.Null).RunAsync(stop.Token);

        await stop.CancelAsync();

        Assert.True(await bridge.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        Assert.Empty(client.Sent);
    }

    // Nobody reads an answer any more, so a call that still runs must not keep the process alive.
    [Fact]
    public async Task AClientThatLeavesEndsAnOpenCall()
    {
        await using var client = new FakeTransport();
        await using var waymark = new FakeTransport
        {
            OnSend = (_, ct) =>
            {
                client.Close();
                return Task.Delay(Timeout.Infinite, ct);
            }
        };
        client.Receive(Request(1));

        Assert.True(await RunAsync(client, waymark));
        Assert.Empty(client.Sent);
    }

    // The SDK's transport ends its messages with an exception when it is closed. The client must see the process end, not wait for a deaf one.
    [Fact]
    public async Task WhenWaymarksSideEndsTheBridgeEndsAsFailed()
    {
        await using var client = new FakeTransport();
        await using var waymark = new FakeTransport();
        using var error = new StringWriter();
        waymark.Close(new IOException("The transport was closed."));

        Assert.False(await RunAsync(client, waymark, error: error));
        Assert.Contains("connection to Waymark ended", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AClientThatIsGoneDoesNotBreakTheBridge()
    {
        await using var client = new FakeTransport();
        client.OnSend = (_, _) =>
        {
            client.Close();
            throw new IOException("broken pipe");
        };
        await using var waymark = new FakeTransport();
        waymark.OnSend = (_, _) =>
        {
            waymark.Receive(Response(1));
            return Task.CompletedTask;
        };
        using var error = new StringWriter();
        client.Receive(Request(1));

        await RunAsync(client, waymark, error: error);

        Assert.Contains("client is gone", error.ToString(), StringComparison.Ordinal);
    }

    // ---------- what a failure means for the reader ----------

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "access key")]
    [InlineData(HttpStatusCode.Forbidden, "access key")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    [InlineData(null, "not running")]
    public void AnHttpFailureSaysWhatToDo(HttpStatusCode? status, string expected) =>
        Assert.Contains(expected, BridgeProgram.Explain(new HttpRequestException("x", null, status), Edge), StringComparison.Ordinal);

    [Fact]
    public void OtherFailuresAreNamedWithoutTheirText()
    {
        Assert.Contains("in time", BridgeProgram.Explain(new TaskCanceledException(), Edge), StringComparison.Ordinal);
        var other = BridgeProgram.Explain(new FormatException("holds the key"), Edge);
        Assert.Contains(nameof(FormatException), other, StringComparison.Ordinal);
        Assert.DoesNotContain("holds the key", other, StringComparison.Ordinal);
    }

    private sealed class FakeTransport : ITransport
    {
        private readonly Channel<JsonRpcMessage> _incoming = Channel.CreateUnbounded<JsonRpcMessage>();
        private readonly Lock _gate = new();
        private readonly List<JsonRpcMessage> _sent = [];

        public Func<JsonRpcMessage, CancellationToken, Task>? OnSend { get; set; }

        public IReadOnlyList<JsonRpcMessage> Sent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _sent];
                }
            }
        }

        public string? SessionId => null;

        public ChannelReader<JsonRpcMessage> MessageReader => _incoming.Reader;

        public void Receive(JsonRpcMessage message) => Assert.True(_incoming.Writer.TryWrite(message));

        public void Close(Exception? reason = null) => _incoming.Writer.TryComplete(reason);

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _sent.Add(message);
            }

            if (OnSend is { } send)
            {
                await send(message, cancellationToken);
            }
        }

        public ValueTask DisposeAsync()
        {
            Close();
            return ValueTask.CompletedTask;
        }
    }
}
