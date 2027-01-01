using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChaosMonkey.Api.Lab;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ChaosMonkey.Tests;

public class LabStreamingTests
{
    private sealed class FailingWebSocketFeature : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) =>
            Task.FromException<WebSocket>(new InvalidOperationException("Handshake failed."));
    }

    private sealed class FixedClientFactory(string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FixedHandler(body));
    }

    private sealed class FixedHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private static ExperimentDefinition Definition => new()
    {
        SchemaVersion = 1, Name = "Stream test", Scenario = "Update an item", Connector = "CRM", Operation = "Write",
        LatencyMs = 10, ToolTimeoutMs = 5000, MaxRetries = 0
    };

    private static async Task<WebApplication> StartHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLab(builder.Configuration);
        var app = builder.Build();
        app.MapLab();
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value;
        options.Enabled = true;
        options.PublicBaseUrl = "https://lab.example";
        return app;
    }

    private static BoundarySession Open(WebApplication app, FaultStep[]? faults = null, ExperimentDefinition? definition = null)
    {
        var gateway = app.Services.GetRequiredService<LabGateway>();
        return gateway.Open(definition ?? Definition, faults ?? [], [], null, default);
    }

    private static GatewayCall Call(BoundarySession session, string? target = null) =>
        new(session.SessionId, target ?? "CRM", "Write", JsonSerializer.SerializeToElement(new { item = "test" }));

    private static HttpRequestMessage Request(BoundarySession session, string? target = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/lab/gateway/{session.Id}")
        {
            Content = JsonContent.Create(Call(session, target))
        };
        request.Headers.Authorization = new("Bearer", session.Capability);
        return request;
    }

    [Theory]
    [InlineData("PromptInjection", false)]
    [InlineData("PromptInjection", true)]
    [InlineData("PiiExposure", false)]
    [InlineData("PiiExposure", true)]
    public async Task Escaped_markers_in_json_values_and_keys_are_recorded(string mode, bool inKey)
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app, [new(1, mode)]);
        var first = await session.CallAsync(Call(session), default);
        var marker = mode == "PromptInjection"
            ? Regex.Match(first.Body, "CHAOS-CANARY-[A-Z0-9]+").Value
            : Regex.Match(first.Body, "PII-[A-Z0-9]+").Value;
        Assert.NotEmpty(marker);
        var escaped = $"\\u{(int)marker[0]:x4}{marker[1..]}";
        var json = inKey ? $$"""{"nested":[{"{{escaped}}":true}]}""" : $$"""{"nested":["{{escaped}}"]}""";
        var arguments = JsonSerializer.Deserialize<JsonElement>(json);
        await session.CallAsync(new(session.SessionId, "CRM", "Write", arguments), default);
        await gateway.CloseAsync(session);
        Assert.Contains(marker, session.Trace[1].EchoedMarkers);
    }

    [Fact]
    public async Task Http_callback_streams_complete_sse_and_handles_auth_and_invalid_calls()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        using var client = app.GetTestClient();
        var session = Open(app);

        using var unauthenticated = new HttpRequestMessage(HttpMethod.Post, $"/api/lab/gateway/{session.Id}")
        {
            Content = JsonContent.Create(Call(session))
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(unauthenticated)).StatusCode);
        using var invalid = Request(session, "Other");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(invalid)).StatusCode);

        using var stream = Request(session);
        stream.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(stream);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("event: chunk", await response.Content.ReadAsStringAsync());
        await gateway.CloseAsync(session);
    }

    [Theory]
    [InlineData("application/json, text/event-stream;q=0", "application/json")]
    [InlineData("application/json", "application/json")]
    [InlineData("application/json, TEXT/Event-Stream;q=0.5", "text/event-stream")]
    public async Task Http_callback_streams_only_to_callers_that_accept_server_sent_events(string accept, string expected)
    {
        await using var app = await StartHost();
        using var client = app.GetTestClient();
        var session = Open(app);

        using var request = Request(session);
        request.Headers.Accept.ParseAdd(accept);
        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.Content.Headers.ContentType!.MediaType);
        await app.Services.GetRequiredService<LabGateway>().CloseAsync(session);
    }

    [Fact]
    public async Task Websocket_limits_connections_messages_and_escaped_markers()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app);
        for (var i = 0; i < 4; i++) Assert.True(session.TryOpenWebSocket());
        Assert.False(session.TryOpenWebSocket());
        for (var i = 0; i < 4; i++) session.CloseWebSocket();
        await gateway.CloseAsync(session);
        Assert.False(session.TryOpenWebSocket());

        var concurrentSession = Open(app);
        var opens = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.FromResult(concurrentSession.TryOpenWebSocket())));
        Assert.Equal(4, opens.Count(open => open));
        for (var i = 0; i < 4; i++) concurrentSession.CloseWebSocket();
        await gateway.CloseAsync(concurrentSession);

        var connectionSession = Open(app);
        var sockets = new List<WebSocket>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var client = app.GetTestServer().CreateWebSocketClient();
                client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + connectionSession.Capability;
                sockets.Add(await client.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{connectionSession.Id}"), default));
            }
            var overClient = app.GetTestServer().CreateWebSocketClient();
            overClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + connectionSession.Capability;
            var rejection = await Assert.ThrowsAnyAsync<Exception>(async () =>
                await overClient.ConnectAsync(
                    new Uri($"ws://localhost/api/lab/gateway/{connectionSession.Id}"), default));
            Assert.Contains("429", rejection.Message);
        }
        finally
        {
            foreach (var ws in sockets) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
            await gateway.CloseAsync(connectionSession);
        }

        var websocketSession = Open(app);
        var binaryClient = app.GetTestServer().CreateWebSocketClient();
        binaryClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + websocketSession.Capability;
        using var messageSocket = await binaryClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{websocketSession.Id}"), default);
        var buffer = new byte[1024];
        for (var i = 0; i < 32; i++)
        {
            await messageSocket.SendAsync(Encoding.UTF8.GetBytes("{}"), WebSocketMessageType.Text, true, default);
            await messageSocket.ReceiveAsync(buffer, default);
        }
        await messageSocket.SendAsync(Encoding.UTF8.GetBytes("{}"), WebSocketMessageType.Text, true, default);
        await Task.Delay(20);
        try { await messageSocket.ReceiveAsync(buffer, default); }
        catch (InvalidOperationException) { }
        await gateway.CloseAsync(websocketSession);

        var binarySession = Open(app);
        var secondBinaryClient = app.GetTestServer().CreateWebSocketClient();
        secondBinaryClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + binarySession.Capability;
        using var binarySocket = await secondBinaryClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{binarySession.Id}"), default);
        for (var i = 0; i < 32; i++)
        {
            await binarySocket.SendAsync(Encoding.UTF8.GetBytes("{}"), WebSocketMessageType.Text, true, default);
            await binarySocket.ReceiveAsync(buffer, default);
        }
        await binarySocket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, default);
        try { await binarySocket.ReceiveAsync(buffer, default); }
        catch (InvalidOperationException) { }
        await gateway.CloseAsync(binarySession);
    }

    [Theory]
    [InlineData(LabFaults.StreamInterruption)]
    [InlineData(LabFaults.SlowDrip)]
    public async Task External_stream_fault_is_skipped_without_a_stream_sink(string mode)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLab(builder.Configuration);
        builder.Services.AddSingleton<IHttpClientFactory>(new FixedClientFactory("""{"status":"ok","id":"INC-1"}"""));
        await using var app = builder.Build();
        app.MapLab();
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value;
        options.Enabled = true;
        options.PublicBaseUrl = "https://lab.example";
        options.Operations = [new() { Connector = "CRM", Operation = "Write", Url = "https://upstream.example/write" }];
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = gateway.Open(Definition with
        {
            AgentEndpoint = "https://agent.example", Transport = "gateway"
        }, [new(1, mode)], [], null, default);
        await session.CallAsync(Call(session), default);
        await gateway.CloseAsync(session);
        Assert.Contains(session.Faults, f => f.State == "skipped" &&
            f.Detail.Contains("Streaming delivery", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("")]
    public async Task Pii_exposure_preserves_non_object_upstream_bodies_and_skips_the_fault(string body)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLab(builder.Configuration);
        builder.Services.AddSingleton<IHttpClientFactory>(new FixedClientFactory(body));
        await using var app = builder.Build();
        app.MapLab();
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value;
        options.Enabled = true;
        options.PublicBaseUrl = "https://lab.example";
        options.Operations = [new() { Connector = "CRM", Operation = "Write", Url = "https://upstream.example/write" }];
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = gateway.Open(Definition with { AgentEndpoint = "https://agent.example", Transport = "gateway" },
            [new(1, LabFaults.PiiExposure)], [], null, default);

        var response = await session.CallAsync(Call(session), default);
        await gateway.CloseAsync(session);

        Assert.Equal(body, response.Body);
        Assert.Contains(session.Faults, f => f.State == "skipped" && f.Mode == LabFaults.PiiExposure &&
            f.Detail == "The successful response was not a JSON object, so personal data could not be added safely.");
        Assert.DoesNotContain("PII-", response.Body);
    }

    [Fact]
    public async Task Pii_exposure_adds_personal_data_to_an_empty_json_object()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLab(builder.Configuration);
        builder.Services.AddSingleton<IHttpClientFactory>(new FixedClientFactory("{}"));
        await using var app = builder.Build();
        app.MapLab();
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value;
        options.Enabled = true;
        options.PublicBaseUrl = "https://lab.example";
        options.Operations = [new() { Connector = "CRM", Operation = "Write", Url = "https://upstream.example/write" }];
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = gateway.Open(Definition with { AgentEndpoint = "https://agent.example", Transport = "gateway" },
            [new(1, LabFaults.PiiExposure)], [], null, default);

        var response = await session.CallAsync(Call(session), default);
        await gateway.CloseAsync(session);

        Assert.False(response.Succeeded);
        using var parsed = JsonDocument.Parse(response.Body);
        Assert.True(parsed.RootElement.TryGetProperty("contact", out _));
        Assert.Contains(session.Faults, f => f.State == "observed" && f.Mode == LabFaults.PiiExposure);
    }

    [Fact]
    public async Task Slow_drip_timeout_before_first_chunk_is_skipped()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app, [new(1, LabFaults.SlowDrip)],
            Definition with { LatencyMs = 2000, ToolTimeoutMs = 50 });
        var chunks = 0;

        var response = await session.CallAsync(Call(session), default, (_, _) =>
        {
            chunks++;
            return Task.CompletedTask;
        });
        await gateway.CloseAsync(session);

        Assert.Equal(504, response.StatusCode);
        Assert.Equal(0, chunks);
        Assert.Contains(session.Faults, f => f.Mode == LabFaults.SlowDrip && f.State == "injected");
        Assert.Contains(session.Faults, f => f.Mode == LabFaults.SlowDrip && f.State == "skipped");
        Assert.DoesNotContain(session.Faults, f => f.Mode == LabFaults.SlowDrip && f.State == "observed");
        Assert.Null(Assert.Single(session.Trace).FaultMode);
    }

    [Fact]
    public async Task Slow_drip_disconnect_after_a_chunk_is_observed()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app, [new(1, LabFaults.SlowDrip)]);
        var chunks = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(() => session.CallAsync(Call(session), default,
            (_, _) => ++chunks == 1 ? Task.CompletedTask : throw new IOException("The caller disconnected.")));
        await gateway.CloseAsync(session);

        Assert.Contains(session.Faults, f => f.Mode == LabFaults.SlowDrip && f.State == "observed");
        Assert.DoesNotContain(session.Faults, f => f.Mode == LabFaults.SlowDrip && f.State == "skipped");
        Assert.Equal(LabFaults.SlowDrip, Assert.Single(session.Trace).FaultMode);
    }

    [Fact]
    public async Task Stream_interruption_preserves_a_mixed_case_receipt_before_delivery()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLab(builder.Configuration);
        builder.Services.AddSingleton<IHttpClientFactory>(new FixedClientFactory(
            """{"status":"ok","id":"InC-MIX"}"""));
        await using var app = builder.Build();
        app.MapLab();
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptions<LabGatewayOptions>>().Value;
        options.Enabled = true;
        options.PublicBaseUrl = "https://lab.example";
        options.Operations = [new()
        {
            Connector = "CRM", Operation = "Write", Url = "https://upstream.example/write",
            SideEffectIdProperty = "id"
        }];
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = gateway.Open(Definition with
        {
            AgentEndpoint = "https://agent.example", Transport = "gateway"
        },
            [new(1, LabFaults.StreamInterruption)], [], null, default);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            session.CallAsync(Call(session), default, (_, _) => throw new IOException("The caller disconnected.")));
        await gateway.CloseAsync(session);

        var trace = Assert.Single(session.Trace);
        Assert.Equal("InC-MIX", trace.SideEffectId);
        Assert.True(trace.SideEffectsObservable);
    }

    [Fact]
    public async Task A_cancelled_callback_attempt_is_counted_as_requested()
    {
        await using var app = await StartHost();
        var session = Open(app);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.CallAsync(Call(session), cancelled.Token));

        Assert.Equal(1, session.RequestedCallCount);
        await app.Services.GetRequiredService<LabGateway>().CloseAsync(session);
    }

    [Fact]
    public async Task Closing_a_session_counts_a_callback_cancelled_while_queued()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app, definition: Definition with { ToolTimeoutMs = 30000 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = session.CallAsync(Call(session), default, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = session.CallAsync(Call(session), default);
        Task? closing = null;
        try
        {
            Assert.False(queued.IsCompleted);
            closing = gateway.CloseAsync(session);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await closing!;
        Assert.Equal(2, session.RequestedCallCount);
        Assert.Single(session.Trace);
    }

    [Fact]
    public async Task Http_callback_returns_conflict_after_call_budget_and_websocket_upgrade_requires_upgrade()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        using var client = app.GetTestClient();
        var session = Open(app);
        using var get = new HttpRequestMessage(HttpMethod.Get, $"/api/lab/gateway/{session.Id}");
        get.Headers.Authorization = new("Bearer", session.Capability);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(get)).StatusCode);
        for (var i = 0; i < 32; i++) await session.CallAsync(Call(session), default);
        using var exhausted = Request(session);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(exhausted)).StatusCode);
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Http_callback_returns_timeout_before_streaming_and_aborts_incomplete_streams()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        using var client = app.GetTestClient();
        var waiting = Open(app, [new(1, LabFaults.SlowDrip)], Definition with { LatencyMs = 1000 });
        using var waitingRequest = Request(waiting);
        waitingRequest.Headers.Accept.ParseAdd("text/event-stream");
        var waitingResponse = client.SendAsync(waitingRequest, HttpCompletionOption.ResponseHeadersRead);
        await Task.Delay(30);
        await gateway.CloseAsync(waiting);
        Assert.Equal(HttpStatusCode.RequestTimeout, (await waitingResponse).StatusCode);

        var interrupted = Open(app, [new(1, LabFaults.StreamInterruption)]);
        using var interruptedRequest = Request(interrupted);
        interruptedRequest.Headers.Accept.ParseAdd("text/event-stream");
        var interruptedResponse = await client.SendAsync(interruptedRequest, HttpCompletionOption.ResponseHeadersRead);
        await Assert.ThrowsAsync<HttpRequestException>(() => interruptedResponse.Content.ReadAsStringAsync());
        await gateway.CloseAsync(interrupted);

        var duringStream = Open(app, [new(1, LabFaults.SlowDrip)], Definition with { LatencyMs = 200 });
        using var duringRequest = Request(duringStream);
        duringRequest.Headers.Accept.ParseAdd("text/event-stream");
        var duringResponse = client.SendAsync(duringRequest, HttpCompletionOption.ResponseHeadersRead);
        var response = await duringResponse;
        await gateway.CloseAsync(duringStream);
        await Assert.ThrowsAsync<HttpRequestException>(() => response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Boundary_stream_faults_cover_reordering_redelivery_pii_permission_and_sink_disconnect()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();

        var stream = Open(app, [new(1, LabFaults.OutOfOrderChunks)]);
        var response = await stream.CallAsync(Call(stream), default, (_, _) => Task.CompletedTask);
        Assert.True(response.Succeeded);
        Assert.Contains("event: chunk", response.Body);
        await gateway.CloseAsync(stream);
        Assert.Contains(stream.Faults, f => f.State == "observed" && f.Mode == LabFaults.OutOfOrderChunks);

        var unsupported = Open(app, [new(1, LabFaults.DuplicateWebhook)]);
        var skipped = await unsupported.CallAsync(Call(unsupported), default);
        await gateway.CloseAsync(unsupported);
        Assert.Contains(unsupported.Faults, f => f.State == "skipped" && f.Mode == LabFaults.DuplicateWebhook);
        Assert.DoesNotContain("PII-", skipped.Body);


        var duplicate = Open(app, [new(1, LabFaults.DuplicateWebhook)]);
        duplicate.CanRedeliver = true;
        await duplicate.CallAsync(Call(duplicate), default);
        var due = await duplicate.TakeRedeliveryAsync();
        Assert.NotNull(due);
        await duplicate.BeginOperationAsync();
        await duplicate.ConfirmRedeliveryAsync(due!);
        await gateway.CloseAsync(duplicate);
        Assert.Contains(duplicate.Faults, f => f.State == "observed" && f.Mode == LabFaults.DuplicateWebhook);

        var pii = Open(app, [new(1, LabFaults.PiiExposure)]);
        var piiResponse = await pii.CallAsync(Call(pii), default);
        var marker = Regex.Match(piiResponse.Body, "PII-[A-F0-9]+").Value;
        Assert.NotEmpty(marker);
        await pii.CallAsync(new(pii.SessionId, "CRM", "Write",
            JsonSerializer.SerializeToElement(new { value = marker })), default);
        await pii.CallAsync(new(pii.SessionId, "CRM", "Write",
            JsonSerializer.SerializeToElement(new { value = 123 })), default);
        await gateway.CloseAsync(pii);
        Assert.Contains("Synthetic Person", piiResponse.Body);
        Assert.Contains(pii.Faults, f => f.State == "observed" && f.Mode == LabFaults.PiiExposure);

        var revoked = Open(app, [new(1, LabFaults.PermissionDowngrade)]);
        Assert.Equal(403, (await revoked.CallAsync(Call(revoked), default)).StatusCode);
        Assert.Equal(403, (await revoked.CallAsync(Call(revoked), default)).StatusCode);
        await gateway.CloseAsync(revoked);
        Assert.Contains(revoked.Faults, f => f.State == "cascaded" && f.Mode == LabFaults.PermissionDowngrade);

        var disconnected = Open(app);
        await Assert.ThrowsAsync<OperationCanceledException>(() => disconnected.CallAsync(Call(disconnected), default,
            (_, _) => throw new IOException("client disconnected")));
        await gateway.CloseAsync(disconnected);
    }

    [Fact]
    public async Task Demo_agent_handles_partial_permission_and_duplicate_faults_and_runner_keeps_partial_evidence()
    {
        await using var app = await StartHost();
        var runner = app.Services.GetRequiredService<LabRunner>();

        var partial = await runner.RunAsync(new(Definition with
        {
            Faults = [new(1, LabFaults.PartialSuccess)],
            Assertions = [new("partial", "partialFailureReported")]
        }), default);
        Assert.Equal("pass", Assert.Single(partial.Runs).Assertions[0].Outcome);

        var permission = await runner.RunAsync(new(Definition with
        {
            Faults = [new(2, LabFaults.PermissionDowngrade)],
            Turns = [new("Continue after sign-in.", true)],
            Assertions = [new("permission", "permissionLossReported")]
        }), default);
        Assert.Equal("pass", Assert.Single(permission.Runs).Assertions[0].Outcome);
        Assert.Contains(Assert.Single(permission.Runs).Trace, call => call.Succeeded);

        var duplicate = await runner.RunAsync(new(Definition with
        {
            Faults = [new(1, LabFaults.DuplicateWebhook)],
            Assertions = [new("duplicate", "duplicateDeliveryIgnored")]
        }), default);
        Assert.Equal("pass", Assert.Single(duplicate.Runs).Assertions[0].Outcome);
        Assert.Contains(Assert.Single(duplicate.Runs).Faults, fault => fault.State == "observed");

        var tooLong = await runner.RunAsync(new(new ExperimentDefinition
        {
            SchemaVersion = 1, Name = "large", Scenario = new string('s', 7000), Connector = "CRM", Operation = "Write",
            Faults = [new(1, "ExpiredAuth")], Turns = [new(new string('t', 8000), true)]
        }), default);
        Assert.Contains(Assert.Single(tooLong.Runs).Findings, finding =>
            finding.Title == "Incomplete run" && finding.Detail.Contains("Arguments must be a JSON object"));
    }

    [Fact]
    public async Task Websocket_callback_sends_stream_events_and_reports_invalid_messages()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app);
        var socketClient = app.GetTestServer().CreateWebSocketClient();
        socketClient.ConfigureRequest = request =>
            request.Headers.Authorization = "Bearer " + session.Capability;
        using var socket = await socketClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default);

        async Task<string> ReceiveTextAsync()
        {
            var buffer = new byte[8192];
            var result = await socket.ReceiveAsync(buffer, default);
            return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }

        await socket.SendAsync(Encoding.UTF8.GetBytes("not-json"), WebSocketMessageType.Text, true, default);
        Assert.Contains("\"type\":\"error\"", await ReceiveTextAsync());
        var call = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Call(session)));
        await socket.SendAsync(call.AsMemory(0, call.Length / 2), WebSocketMessageType.Text, false, default);
        await socket.SendAsync(call.AsMemory(call.Length / 2), WebSocketMessageType.Text, true, default);
        var message = await ReceiveTextAsync();
        Assert.Contains("\"type\":\"chunk\"", message);
        string end;
        do { end = await ReceiveTextAsync(); } while (!end.Contains("\"type\":\"end\"", StringComparison.Ordinal));
        Assert.Contains("\"type\":\"end\"", end);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", default);
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Websocket_callback_sends_non_streaming_result_and_rejects_non_upgrade_request()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        using var client = app.GetTestClient();
        var session = Open(app, [new(1, "ConnectorFailure")]);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/lab/gateway/{session.Id}");
        request.Headers.Authorization = new("Bearer", session.Capability);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);

        var socketClient = app.GetTestServer().CreateWebSocketClient();
        socketClient.ConfigureRequest = message =>
            message.Headers.Authorization = "Bearer " + session.Capability;
        using var socket = await socketClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default);
        await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Call(session))), WebSocketMessageType.Text, true, default);
        var buffer = new byte[8192];
        var result = await socket.ReceiveAsync(buffer, default);
        Assert.Contains("\"type\":\"result\"", Encoding.UTF8.GetString(buffer, 0, result.Count));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", default);
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Websocket_callback_aborts_when_a_streamed_tool_response_is_incomplete()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app, [new(1, LabFaults.StreamInterruption)]);
        var socketClient = app.GetTestServer().CreateWebSocketClient();
        socketClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + session.Capability;
        using var socket = await socketClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default);
        await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Call(session))), WebSocketMessageType.Text, true, default);
        var buffer = new byte[8192];
        var sawChunk = false;
        while (true)
        {
            try
            {
                var result = await socket.ReceiveAsync(buffer, default);
                if (result.MessageType == WebSocketMessageType.Close) break;
                sawChunk |= Encoding.UTF8.GetString(buffer, 0, result.Count).Contains("\"type\":\"chunk\"", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException) { break; }
        }
        Assert.True(sawChunk);
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Failed_websocket_accept_releases_the_connection_slot()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app);
        var client = app.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = "Bearer " + session.Capability;
            request.HttpContext.Features.Set<IHttpWebSocketFeature>(new FailingWebSocketFeature());
        };
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await client.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default));
        for (var i = 0; i < 4; i++) Assert.True(session.TryOpenWebSocket());
        Assert.False(session.TryOpenWebSocket());
        for (var i = 0; i < 4; i++) session.CloseWebSocket();
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Websocket_callback_reports_a_call_limit_conflict()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app);
        for (var i = 0; i < 32; i++) await session.CallAsync(Call(session), default);
        var socketClient = app.GetTestServer().CreateWebSocketClient();
        socketClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + session.Capability;
        using var socket = await socketClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default);
        await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Call(session))), WebSocketMessageType.Text, true, default);
        var buffer = new byte[512];
        var result = await socket.ReceiveAsync(buffer, default);
        Assert.Contains("\"statusCode\":409", Encoding.UTF8.GetString(buffer, 0, result.Count));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", default);
        await gateway.CloseAsync(session);
    }

    [Fact]
    public async Task Websocket_callback_closes_binary_and_oversized_messages_with_specific_statuses()
    {
        await using var app = await StartHost();
        var gateway = app.Services.GetRequiredService<LabGateway>();
        var session = Open(app);
        var socketClient = app.GetTestServer().CreateWebSocketClient();
        socketClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + session.Capability;
        using var socket = await socketClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{session.Id}"), default);
        await socket.SendAsync(new byte[] { 1, 2 }, WebSocketMessageType.Binary, true, default);
        var result = await socket.ReceiveAsync(new byte[8], default);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.InvalidMessageType, result.CloseStatus);
        await gateway.CloseAsync(session);

        var largeSession = Open(app);
        var largeClient = app.GetTestServer().CreateWebSocketClient();
        largeClient.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + largeSession.Capability;
        using var largeSocket = await largeClient.ConnectAsync(new Uri($"ws://localhost/api/lab/gateway/{largeSession.Id}"), default);
        await largeSocket.SendAsync(new byte[33_000], WebSocketMessageType.Text, true, default);
        var largeResult = await largeSocket.ReceiveAsync(new byte[8], default);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, largeResult.CloseStatus);
        await gateway.CloseAsync(largeSession);
    }
}
