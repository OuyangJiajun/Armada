using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Primitives;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using System.Collections.Concurrent;

// Keep this executable, configuration and device approvals outside the repository.
string site = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
string deviceStore = Path.Combine(site, "devices");
JsonSerializerOptions strict = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
Endpoint config = JsonSerializer.Deserialize<Endpoint>(File.ReadAllBytes(Path.Combine(site, "endpoint.json")), strict)
    ?? throw new InvalidDataException("Missing gateway configuration.");
IPAddress listen = PrivateAddress(config.Address);
HashSet<IPAddress> allowed = config.Allowed.Select(PrivateAddress).ToHashSet();
if (allowed.Count == 0 || config.Port is < 1024 or > 65535 || !Regex.IsMatch(config.Tenant, @"\A[A-Za-z0-9_.-]{1,128}\z"))
    throw new InvalidDataException("Check the port, allowed worker IPs and tenant.");

using X509Store store = new(StoreName.My, StoreLocation.CurrentUser);
store.Open(OpenFlags.ReadOnly);
using X509Certificate2 cert = store.Certificates.OfType<X509Certificate2>().Single(c =>
    c.HasPrivateKey && c.GetCertHashString(HashAlgorithmName.SHA256).Equals(config.CertificateSha256, StringComparison.OrdinalIgnoreCase));
if (cert.NotBefore > DateTime.Now || cert.NotAfter <= DateTime.Now || !cert.MatchesHostname(config.Address, false, false))
    throw new InvalidDataException("Check the gateway certificate's IP SAN and validity period.");

// Read only the existing loopback Admiral's settings. Never copy its key into the worker package.
JsonNode admiral = JsonNode.Parse(File.ReadAllBytes(Path.Combine(config.AdmiralHome, "settings.json")),
    new JsonNodeOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException();
int restPort = admiral["admiralPort"]!.GetValue<int>();
int mcpPort = admiral["mcpPort"]!.GetValue<int>();
if (admiral["rest"]?["hostname"]?.GetValue<string>() != IPAddress.Loopback.ToString()
    || admiral["harbor"]?["requireAuth"]?.GetValue<bool>() != true
    || admiral["mcp"]?["allowUnauthenticatedLoopback"]?.GetValue<bool>() != false
    || restPort is < 1 or > 65535 || mcpPort is < 1 or > 65535 || restPort == mcpPort)
    throw new InvalidDataException("Unexpected backend binding or authentication.");
string localCredential = admiral["apiKey"]?.GetValue<string>() ?? throw new InvalidDataException("Missing API key.");
if (string.IsNullOrWhiteSpace(localCredential)) throw new InvalidDataException("Empty API key.");
foreach (string dir in new[] { "requests", "approved" }) Directory.CreateDirectory(Path.Combine(deviceStore, dir));
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = site });
builder.Logging.ClearProviders();
builder.Configuration.Sources.Clear();
builder.WebHost.ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 16 * 1024 * 1024;
    server.Limits.MaxConcurrentConnections = 72;
    server.Limits.MaxConcurrentUpgradedConnections = 16;
    server.Listen(listen, config.Port, o => { o.Protocols = HttpProtocols.Http1; o.UseHttps(cert); });
});
WebApplication app = builder.Build();
ConcurrentDictionary<string, byte> active = new();
object enrollLock = new();
using HttpClient mcp = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
{ Timeout = Timeout.InfiniteTimeSpan };
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.Run(async ctx =>
{
    IPAddress? ip = ctx.Connection.RemoteIpAddress?.MapToIPv4();
    HttpRequest req = ctx.Request;
    HttpResponse res = ctx.Response;
    void Fail(int code) { if (!res.HasStarted) res.StatusCode = code; else ctx.Abort(); }
    if (ip == null || !allowed.Contains(ip) || !req.IsHttps || req.Headers.ContainsKey("Origin")
        || !req.Host.Host.Equals(config.Address, StringComparison.Ordinal) || req.Host.Port != config.Port)
    { Fail(403); return; }
    res.Headers.CacheControl = "no-store";
    try
    {
        string path = req.Path.Value ?? "";
        if (req.Method == "GET" && path == "/health") { await res.WriteAsync("Armada LAN v1"); return; }
        const string link = "/v1.0/harbor/connect";
        if (path is not (link or "/mcp" or "/mcp/" or "/device")) { Fail(404); return; }
        bool connect = path == link;
        if (connect && !ctx.WebSockets.IsWebSocketRequest) { Fail(400); return; }
        string key = req.Headers[connect ? "X-Access-Key" : "X-Armada-Device"].ToString();
        if (key.Length != 64 || !key.All(Char.IsAsciiHexDigitUpper)) { Fail(401); return; }
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
        string id = "hbr_" + digest[..20].ToLowerInvariant();
        string grant = Path.Combine(deviceStore, "approved", id + ".json");
        string pending = Path.Combine(deviceStore, "requests", id + ".json");
        string name = connect ? Uri.UnescapeDataString(req.Headers["X-Armada-Name"].ToString()) : "";
        if (connect && (req.Headers["X-Armada-Harbor-Id"].ToString() != id || !Regex.IsMatch(name, @"\A[\p{L}\p{N}._-]{1,64}\z")))
        { Fail(400); return; }
        if (!File.Exists(grant))
        {
            if (connect)
            {
                lock (enrollLock)
                {
                    if (!File.Exists(pending) && !File.Exists(grant) && Directory.EnumerateFiles(Path.GetDirectoryName(pending)!, "*.json").Take(32).Count() < 32)
                    {
                        Device info = new(id, name, ip.ToString(), digest, DateTime.UtcNow);
                        File.WriteAllText(pending, JsonSerializer.Serialize(info));
                        Console.WriteLine($"{DateTime.Now:s} pairing request {name} {ip} {id}");
                    }
                }
            }
            Fail(403); return;
        }
        Device? device = JsonSerializer.Deserialize<Device>(await File.ReadAllTextAsync(grant));
        if (device == null || device.Digest != digest || device.Ip != ip.ToString() || device.Id != id || (connect && device.Name != name))
        { Fail(403); return; }
        bool connected = active.TryGetValue(id, out byte state) && state == 1;
        if (path == "/device") { await res.WriteAsync(connected ? "online" : "approved"); return; }
        if (!connect)
        {
            if (!connected) { Fail(403); return; }
            await ForwardMcp(ctx, mcp, mcpPort);
            return;
        }
        if (!active.TryAdd(id, 0)) { Fail(409); return; }
        try { await ForwardHost(ctx, device, grant, localCredential, config.Tenant, restPort, strict, active); }
        finally { active.TryRemove(id, out _); }
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
        Console.WriteLine($"{DateTime.Now:s} {ip} {error.GetType().Name}");
        Fail(502);
    }
});
Console.WriteLine($"{DateTime.Now:s} LAN gateway {listen}:{config.Port}");
await app.RunAsync();

static IPAddress PrivateAddress(string value)
{
    IPAddress ip = IPAddress.Parse(value);
    byte[] bytes = ip.GetAddressBytes();
    if (bytes.Length != 4 || ip.ToString() != value ||
        !(bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168)))
        throw new InvalidDataException("Use private IPv4 addresses only.");
    return ip;
}

static async Task ForwardHost(HttpContext context, Device host, string grant, string localCredential, string tenant,
    int port, JsonSerializerOptions strict, ConcurrentDictionary<string, byte> active)
{
    using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    cts.CancelAfter(TimeSpan.FromSeconds(15));
    using WebSocket incoming = await context.WebSockets.AcceptWebSocketAsync();
    using ClientWebSocket upstream = new();
    upstream.Options.Proxy = null;
    upstream.Options.SetRequestHeader("x-access-key", localCredential);
    // Register this LAN installation in the same tenant as its dashboard and projects.
    upstream.Options.SetRequestHeader("x-tenant-guid", tenant);
    // Validate the identity in the initial Harbor frame before contacting the private server.
    byte[] frame = new byte[128 * 1024];
    int count = 0;
    WebSocketReceiveResult part;
    do
    {
        if (count >= frame.Length) return;
        part = await incoming.ReceiveAsync(new ArraySegment<byte>(frame, count, frame.Length - count), cts.Token);
        if (part.MessageType != WebSocketMessageType.Text) return;
        count += part.Count;
    } while (!part.EndOfMessage);
    Handshake? hello = JsonSerializer.Deserialize<Handshake>(frame.AsSpan(0, count), strict);
    if (hello?.Type != "handshake" || hello.HarborId != host.Id || hello.Name != host.Name || !File.Exists(grant)) return;
    await upstream.ConnectAsync(new Uri($"ws://{IPAddress.Loopback}:{port}/v1.0/harbor/connect"), cts.Token);
    await upstream.SendAsync(frame.AsMemory(0, count), WebSocketMessageType.Text, true, cts.Token);
    active[host.Id] = 1;
    cts.CancelAfter(Timeout.InfiniteTimeSpan);
    Console.WriteLine($"{DateTime.Now:s} connected {host.Name} {host.Ip} {host.Id}");
    async Task Watch()
    {
        while (File.Exists(grant)) await Task.Delay(2500, cts.Token);
    }
    Task[] tasks = [Pump(incoming, upstream, cts.Token), Pump(upstream, incoming, cts.Token), Watch()];
    await Task.WhenAny(tasks);
    cts.Cancel();
    incoming.Abort(); upstream.Abort();
    try { await Task.WhenAll(tasks); } catch (Exception) when (cts.IsCancellationRequested) { }
    Console.WriteLine($"{DateTime.Now:s} disconnected {host.Id}");
}

static async Task Pump(WebSocket from, WebSocket to, CancellationToken token)
{
    byte[] buffer = new byte[65536];
    while (!token.IsCancellationRequested)
    {
        ValueWebSocketReceiveResult part = await from.ReceiveAsync(buffer.AsMemory(), token);
        if (part.MessageType != WebSocketMessageType.Text) break;
        await to.SendAsync(buffer.AsMemory(0, part.Count), part.MessageType, part.EndOfMessage, token);
    }
}

static async Task ForwardMcp(HttpContext ctx, HttpClient client, int port)
{
    HttpRequest req = ctx.Request;
    if (req.Method is not ("GET" or "POST" or "DELETE")) { ctx.Response.StatusCode = 405; return; }
    if (!new[] { "X-Token", "Authorization", "X-Api-Key" }.Any(h => !string.IsNullOrWhiteSpace(req.Headers[h])))
    { ctx.Response.StatusCode = 401; return; }
    // Never supply local credentials for MCP. The Admiral validates the original session token.
    using HttpRequestMessage msg = new(new HttpMethod(req.Method), $"http://{IPAddress.Loopback}:{port}/mcp");
    if (req.Method == "POST")
    {
        using MemoryStream body = new();
        await req.Body.CopyToAsync(body, ctx.RequestAborted);
        msg.Content = new ByteArrayContent(body.ToArray());
        msg.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType ?? "application/json");
    }
    foreach (string h in new[] { "Accept", "Authorization", "X-Token", "X-Api-Key", "Mcp-Session-Id", "Mcp-Protocol-Version", "Last-Event-ID" })
        if (req.Headers.TryGetValue(h, out StringValues value)) msg.Headers.TryAddWithoutValidation(h, value.ToArray());
    using HttpResponseMessage reply = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
    ctx.Response.StatusCode = (int)reply.StatusCode;
    ctx.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
    foreach (string h in new[] { "Mcp-Session-Id", "Mcp-Protocol-Version", "Allow", "Retry-After" })
        if (reply.Headers.TryGetValues(h, out IEnumerable<string>? values)) ctx.Response.Headers[h] = values.ToArray();
    await ctx.Response.StartAsync(ctx.RequestAborted);
    await reply.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
}
