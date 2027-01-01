using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace ChaosMonkey.Api.Lab;

/// <summary>
/// The tool boundary as an agent under test reaches it. One URL and one capability serve plain JSON, server-sent events
/// and WebSockets, so a streaming agent meets its faults on the transport it really uses.
/// </summary>
internal static class LabCallback
{
    private const string Route = "/api/lab/gateway/{runId}";
    private const string EventStream = "text/event-stream";
    private const int MaxMessageBytes = 32768;
    private const string InvalidCall = "Invalid session, target or arguments.";
    private const string RunEnded = "Run ended or tool call limit reached.";

    public static void MapLabCallback(this WebApplication app)
    {
        app.UseWebSockets();
        app.MapPost(Route, PostAsync).WithMetadata(new RequestSizeLimitAttribute(MaxMessageBytes));
        // HTTP/2 opens a WebSocket with CONNECT instead of GET.
        app.MapMethods(Route, ["GET", "CONNECT"], ConnectAsync);
    }

    private static async Task<IResult> PostAsync(string runId, GatewayCall call, HttpContext http, LabGateway gateway)
    {
        if (Authenticate(http, runId, gateway) is not { } session) return Results.Unauthorized();
        var response = http.Response;
        var chunks = 0;
        async Task SendAsync(string frame, CancellationToken token)
        {
            await response.WriteAsync(frame, token);
            await response.Body.FlushAsync(token);
        }
        async Task StreamAsync(StreamChunk chunk, CancellationToken token)
        {
            if (chunks++ == 0)
            {
                response.ContentType = EventStream;
                response.Headers.CacheControl = "no-store";
            }
            await SendAsync(LabFaults.Frame(chunk), token);
        }
        // A quality of zero refuses a media type, so naming it is not enough.
        var streams = http.Request.GetTypedHeaders().Accept.Any(accept =>
            accept.MediaType.Equals(EventStream, StringComparison.OrdinalIgnoreCase) && accept.Quality is null or > 0);
        try
        {
            var result = await session.CallAsync(call, http.RequestAborted, streams ? StreamAsync : null);
            // The envelope is stable even when the injected body is empty or malformed.
            if (chunks == 0)
                return Results.Json(new
                {
                    result.StatusCode, result.Body, result.Succeeded, session.Simulation, session.SessionId
                }, statusCode: result.StatusCode);
            if (result.Succeeded)
                await SendAsync(LabFaults.EndFrame(new
                {
                    chunks, result.StatusCode, result.Succeeded, session.Simulation, session.SessionId
                }), http.RequestAborted);
            // A broken stream really breaks: ending the response normally would hide the interruption.
            else http.Abort();
        }
        catch (ArgumentException) { return Results.BadRequest(new { error = InvalidCall }); }
        catch (InvalidOperationException) { return Results.Conflict(new { error = RunEnded }); }
        catch (OperationCanceledException)
        {
            if (chunks == 0) return Results.StatusCode(408);
            http.Abort();
        }
        return Results.Empty;
    }

    private static async Task<IResult> ConnectAsync(string runId, HttpContext http, LabGateway gateway)
    {
        if (Authenticate(http, runId, gateway) is not { } session) return Results.Unauthorized();
        if (!http.WebSockets.IsWebSocketRequest)
            return Results.BadRequest(new { error = "Call this URL with POST or open it as a WebSocket." });
        if (!session.TryOpenWebSocket())
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        WebSocket? socket = null;
        try
        {
            socket = await http.WebSockets.AcceptWebSocketAsync();
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, session.Token);
            Task SendAsync(object message, CancellationToken token) =>
                socket!.SendAsync(Encoding.UTF8.GetBytes(LabFaults.Serialize(message)), WebSocketMessageType.Text, true, token);
            while (await ReceiveAsync(socket, session, ended.Token) is { } message)
            {
                var chunks = 0;
                try
                {
                    var call = JsonSerializer.Deserialize<GatewayCall>(message, JsonSerializerOptions.Web) ?? throw new JsonException();
                    var result = await session.CallAsync(call, ended.Token, (chunk, token) =>
                    {
                        chunks++;
                        return SendAsync(new { type = "chunk", chunk.Sequence, chunk.Delta }, token);
                    });
                    if (chunks == 0)
                        await SendAsync(new
                        {
                            type = "result", result.StatusCode, result.Body, result.Succeeded, session.Simulation, session.SessionId
                        }, ended.Token);
                    else if (result.Succeeded)
                        await SendAsync(new
                        {
                            type = "end", chunks, result.StatusCode, result.Succeeded, session.Simulation, session.SessionId
                        }, ended.Token);
                    else
                    {
                        socket.Abort();
                        break;
                    }
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    await SendAsync(new { type = "error", statusCode = 400, error = InvalidCall }, ended.Token);
                }
                catch (InvalidOperationException)
                {
                    await SendAsync(new { type = "error", statusCode = 409, error = RunEnded }, ended.Token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { socket?.Abort(); }
        finally
        {
            socket?.Dispose();
            session.CloseWebSocket();
        }
        return Results.Empty;
    }

    /// <summary>The next text message, or null once the socket is closed.</summary>
    private static async Task<string?> ReceiveAsync(WebSocket socket, BoundarySession session, CancellationToken token)
    {
        var buffer = new byte[MaxMessageBytes];
        var length = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), token);
            length += part.Count;
            if (part.MessageType == WebSocketMessageType.Text)
            {
                if (part.EndOfMessage)
                {
                    if (!session.CountWebSocketMessage())
                    { await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message budget reached.", token); return null; }
                    return Encoding.UTF8.GetString(buffer, 0, length);
                }
                if (length < buffer.Length) continue;
            }
            if (!session.CountWebSocketMessage())
            { await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message budget reached.", token); return null; }
            await socket.CloseAsync(part.MessageType switch
            {
                WebSocketMessageType.Close => WebSocketCloseStatus.NormalClosure,
                WebSocketMessageType.Binary => WebSocketCloseStatus.InvalidMessageType,
                _ => WebSocketCloseStatus.MessageTooBig
            }, null, token);
            return null;
        }
    }

    private static BoundarySession? Authenticate(HttpContext http, string runId, LabGateway gateway)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        return gateway.Authenticate(runId, auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null);
    }
}
