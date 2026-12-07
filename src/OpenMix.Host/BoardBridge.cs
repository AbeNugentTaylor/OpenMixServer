using System.Threading.Channels;
using OpenMix.Board;

/// <summary>The phone bridge (<c>--bridge</c>): instead of this PC's Bluetooth, a phone opens /bridge.html, connects
/// to the board with Web Bluetooth and relays its traffic over the <c>/bridge/ws</c> WebSocket. The board loop takes
/// each ready bridge from <see cref="NextAsync"/>; the newest bridge replaces an older one.</summary>
static class BoardBridge
{
    static readonly Channel<WebSocketBoardLink> Ready = Channel.CreateUnbounded<WebSocketBoardLink>();
    static WebSocketBoardLink? _current;

    /// <summary>Wait for a phone with a connected board.</summary>
    public static async Task<WebSocketBoardLink> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            var link = await Ready.Reader.ReadAsync(ct);
            if (link.IsConnected) return link;          // skip bridges that left while queued
        }
    }

    /// <summary>Same site as the request (Tailscale Serve may pass the original host as X-Forwarded-Host), or a
    /// Tailscale HTTPS name of this tailnet.</summary>
    static bool OriginAllowed(string origin, HttpRequest req)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        string fwd = req.Headers["X-Forwarded-Host"].ToString();
        return string.Equals(o.Authority, req.Host.Value, StringComparison.OrdinalIgnoreCase)
            || (fwd.Length > 0 && string.Equals(o.Authority, fwd, StringComparison.OrdinalIgnoreCase))
            || o.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
            || o.IsLoopback;
    }

    public static void Map(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        app.Map("/bridge/ws", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            // only the bridge page from this server (directly or through Tailscale) may connect, not another site's page
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !OriginAllowed(origin, ctx.Request))
            {
                Console.WriteLine($"bridge: refused a connection from {origin}");
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var link = new WebSocketBoardLink(ws) { Log = m => Console.WriteLine($"bridge: {m}") };
            Console.WriteLine($"bridge: phone connected from {ctx.Connection.RemoteIpAddress}");
            var run = link.RunAsync(ctx.RequestAborted);
            try
            {
                await link.WaitForHelloAsync(TimeSpan.FromSeconds(15));
                Console.WriteLine($"bridge: board '{link.Name}' ready (fw {link.Firmware ?? "?"})");
                var old = Interlocked.Exchange(ref _current, link);
                if (old != null) { Console.WriteLine("bridge: replacing the previous phone"); await old.DisposeAsync(); }
                Ready.Writer.TryWrite(link);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                Console.WriteLine($"bridge: {ex.Message}");
                await link.DisposeAsync();
            }
            await run;                                   // keep the request (and socket) open until it closes
            Interlocked.CompareExchange(ref _current, null, link);
        });
    }
}
