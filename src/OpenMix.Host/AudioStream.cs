using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

/// <summary>The mix as a network stream (<c>--ipad</c>): instead of the PC's speakers, a real-time pump pulls the
/// mix and sends it over the <c>/audio/ws</c> WebSocket to the iPad page (play.html), which plays it. The pump
/// keeps running with nobody listening, because the mix's beat clock (game timing, lights) advances as audio is
/// pulled, exactly as it did with the speakers.
/// <para>Wire format: one text message <c>{"rate":24000,"channels":2,"format":"s16"}</c>, then binary messages
/// of interleaved little-endian 16-bit stereo, 20 ms each.</para></summary>
sealed class AudioStream
{
    readonly Action<float[], int, int> _read;
    readonly ConcurrentDictionary<int, Channel<byte[]>> _clients = new();
    int _nextId;
    public int SampleRate { get; }
    public int ChunkFrames { get; }
    public int Listeners => _clients.Count;

    public AudioStream(Action<float[], int, int> read, int sampleRate)
    {
        _read = read; SampleRate = sampleRate; ChunkFrames = sampleRate / 50;   // 20 ms
    }

    public void Start(CancellationToken ct) =>
        new Thread(() => Pump(ct)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "audio-stream" }.Start();

    void Pump(CancellationToken ct)
    {
        var buf = new float[ChunkFrames * 2];
        var sw = Stopwatch.StartNew();
        long produced = 0;
        while (!ct.IsCancellationRequested)
        {
            long due = (long)(sw.Elapsed.TotalSeconds * SampleRate);
            if (due - produced > SampleRate) produced = due - ChunkFrames;    // stalled > 1 s (sleep, debugger): skip ahead
            while (produced + ChunkFrames <= due)
            {
                try { _read(buf, 0, buf.Length); }
                catch (Exception ex) { Array.Clear(buf); Console.WriteLine("audio stream: " + ex.Message); }
                var pcm = ToPcm16(buf);
                foreach (var c in _clients.Values) c.Writer.TryWrite(pcm);
                produced += ChunkFrames;
            }
            Thread.Sleep(4);
        }
    }

    public static byte[] ToPcm16(float[] f)
    {
        var b = new byte[f.Length * 2];
        for (int i = 0; i < f.Length; i++)
        {
            float v = f[i];
            int s = float.IsNaN(v) ? 0 : (int)MathF.Round(Math.Clamp(v, -1f, 1f) * 32767f);
            b[i * 2] = (byte)s; b[i * 2 + 1] = (byte)(s >> 8);
        }
        return b;
    }

    public void Map(WebApplication app)
    {
        app.Map("/audio/ws", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !BoardBridge.OriginAllowed(origin, ctx.Request))
            { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var ch = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50)                // 1 s of slack
                { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
            int id = Interlocked.Increment(ref _nextId);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            _clients[id] = ch;
            Console.WriteLine($"audio: streaming to {ctx.Connection.RemoteIpAddress} ({_clients.Count} listening)");
            var watch = Task.Run(async () =>
            {   // the page never sends audio; reading only notices when it leaves
                var tmp = new byte[256];
                try { while (ws.State == WebSocketState.Open) { var r = await ws.ReceiveAsync(tmp, cts.Token); if (r.MessageType == WebSocketMessageType.Close) break; } }
                catch { }
                cts.Cancel();
            });
            try
            {
                var hello = Encoding.UTF8.GetBytes($"{{\"rate\":{SampleRate},\"channels\":2,\"format\":\"s16\",\"chunk\":{ChunkFrames}}}");
                await ws.SendAsync(hello, WebSocketMessageType.Text, true, cts.Token);
                await foreach (var pcm in ch.Reader.ReadAllAsync(cts.Token))
                    await ws.SendAsync(pcm, WebSocketMessageType.Binary, true, cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
            finally
            {
                _clients.TryRemove(id, out _);
                Console.WriteLine($"audio: listener left ({_clients.Count} listening)");
                try { if (ws.State == WebSocketState.Open) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
                await watch;
            }
        });
    }
}
