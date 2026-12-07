using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace OpenMix.Board;

/// <summary>The board reached through a phone. The bridge page (wwwroot/bridge.html) connects to the board with
/// Web Bluetooth and relays GATT traffic over this WebSocket as JSON text messages. Bytes are hex, UUIDs are
/// full lowercase strings.
/// <para>Host → bridge: <c>{"t":"w","id":7,"c":"&lt;uuid&gt;","d":"A31F01"}</c> write;
/// <c>{"t":"r","id":8,"c":"&lt;uuid&gt;"}</c> read.</para>
/// <para>Bridge → host: <c>{"t":"hello","name":"DropMix M082C8","fw":"…"}</c> once the board is connected and
/// subscribed; <c>{"t":"ok","id":7}</c> / <c>{"t":"ok","id":8,"d":"64"}</c>; <c>{"t":"err","id":7,"e":"…"}</c>;
/// <c>{"t":"n","c":"&lt;uuid&gt;","d":"…"}</c> notification/indication; <c>{"t":"bye","e":"…"}</c> board lost.</para></summary>
public sealed class WebSocketBoardLink : IBoardLink
{
    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<byte[]>> _pending = new();
    private readonly TaskCompletionSource _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private int _nextId, _closed;

    /// <summary>How long a write or read may take on the phone (Bluetooth round trip included).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public Action<string>? Log { get; set; }

    public string? Name { get; private set; }
    public string? Firmware { get; private set; }
    public bool IsConnected => Volatile.Read(ref _closed) == 0 && _ws.State == WebSocketState.Open;

    public event Action<Guid, byte[]>? Received;
    public event Action? Closed;

    public WebSocketBoardLink(WebSocket ws) => _ws = ws;

    /// <summary>Completes when the bridge says the board is ready; throws <see cref="TimeoutException"/> otherwise.</summary>
    public async Task WaitForHelloAsync(TimeSpan timeout)
    {
        if (await Task.WhenAny(_hello.Task, Task.Delay(timeout)).ConfigureAwait(false) != _hello.Task)
            throw new TimeoutException("the bridge didn't report a board");
        await _hello.Task.ConfigureAwait(false);
    }

    /// <summary>Receive loop. Runs until the socket closes; keep the HTTP request open while it runs.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var buffer = new byte[16 * 1024];
        var message = new MemoryStream();
        string why = "the phone disconnected";
        try
        {
            while (_ws.State == WebSocketState.Open && !linked.IsCancellationRequested)
            {
                var r = await _ws.ReceiveAsync(buffer, linked.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    string? bye = Handle(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    if (bye != null) { why = "the phone lost the board: " + bye; break; }
                }
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { why = "bridge connection dropped: " + ex.Message; }
        finally { Close(why); }
    }

    /// <summary>Handle one message; returns the reason if the bridge said the board is gone.</summary>
    private string? Handle(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var m = doc.RootElement;
            switch (Str(m, "t"))
            {
                case "hello":
                    Name = Str(m, "name"); Firmware = Str(m, "fw");
                    _hello.TrySetResult();
                    break;
                case "ok":
                    if (_pending.TryRemove(m.GetProperty("id").GetInt32(), out var ok))
                        ok.TrySetResult(Str(m, "d") is { Length: > 0 } d ? Convert.FromHexString(d) : Array.Empty<byte>());
                    break;
                case "err":
                    if (_pending.TryRemove(m.GetProperty("id").GetInt32(), out var err))
                        err.TrySetException(new IOException("bridge: " + (Str(m, "e") ?? "failed")));
                    break;
                case "n":
                    if (Guid.TryParse(Str(m, "c"), out var c))
                        Received?.Invoke(c, Str(m, "d") is { Length: > 0 } nd ? Convert.FromHexString(nd) : Array.Empty<byte>());
                    break;
                case "bye":
                    return Str(m, "e") ?? "board disconnected";
                case "log":
                    Log?.Invoke("phone: " + Str(m, "e"));
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            Log?.Invoke($"bad bridge message ({ex.Message}): {(text.Length > 120 ? text[..120] + "…" : text)}");
        }
        return null;
    }

    private static string? Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async Task WriteAsync(Guid characteristic, byte[] data) =>
        await RequestAsync("w", characteristic, data).ConfigureAwait(false);

    public Task<byte[]> ReadAsync(Guid characteristic) => RequestAsync("r", characteristic, null);

    private async Task<byte[]> RequestAsync(string kind, Guid characteristic, byte[]? data)
    {
        if (!IsConnected) throw new IOException("bridge not connected");
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            string json = data == null
                ? JsonSerializer.Serialize(new { t = kind, id, c = characteristic.ToString() })
                : JsonSerializer.Serialize(new { t = kind, id, c = characteristic.ToString(), d = Convert.ToHexString(data) });
            await SendAsync(json).ConfigureAwait(false);
            if (await Task.WhenAny(tcs.Task, Task.Delay(RequestTimeout)).ConfigureAwait(false) != tcs.Task)
                throw new TimeoutException($"bridge didn't answer {(kind == "w" ? "write" : "read")} {characteristic.ToString()[..8]}");
            return await tcs.Task.ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task SendAsync(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try { await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        { throw new IOException("bridge connection dropped", ex); }
        finally { _sendLock.Release(); }
    }

    private void Close(string why)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Log?.Invoke(why);
        _hello.TrySetException(new IOException(why));
        _ = _hello.Task.Exception;   // observed
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var p)) p.TrySetException(new IOException(why));
        Closed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        Close("bridge closed by OpenMix");
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", t.Token).ConfigureAwait(false);
            }
        }
        catch { /* already gone */ }
        _cts.Cancel();
    }
}
