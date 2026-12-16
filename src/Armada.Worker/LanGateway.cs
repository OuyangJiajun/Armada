namespace Armada.Worker
{
    using System.Net;
    using System.Net.Security;
    using System.Security.Cryptography;
    using System.Security.Cryptography.X509Certificates;
    using System.Text;
    using System.Text.Json;
    using Armada.Harbor;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.Hosting;
    using Microsoft.AspNetCore.Http;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Primitives;

    /// <summary>Process-local bridge for clients that require a plain loopback MCP URL.</summary>
    internal sealed class LanGateway : IAsyncDisposable
    {
        private readonly WebApplication _Relay;
        private readonly Uri _GatewayMcp;
        private readonly string _AccessKey;
        private static readonly string[] AuthHeaders = ["Authorization", "X-Token", "X-Api-Key"];
        private static readonly string[] RequestHeaders = ["Accept", "Mcp-Protocol-Version", "Mcp-Session-Id", "Last-Event-ID", "User-Agent"];
        private static readonly string[] ResponseHeaders = ["Mcp-Protocol-Version", "Mcp-Session-Id", "Cache-Control", "Retry-After", "WWW-Authenticate"];

        internal HttpMessageInvoker Invoker { get; }
        internal string LocalMcpUrl => _Relay.Urls.Single() + "/mcp";

        internal static async Task<LanGateway?> StartIfConfiguredAsync(HarborAppSettings settings, CancellationToken token)
        {
            string file = Path.Combine(HarborAppSettings.SettingsDirectory(), "lan.json");
            string raw;
            try { raw = await File.ReadAllTextAsync(file, token).ConfigureAwait(false); }
            catch (FileNotFoundException) { return null; }

            Dictionary<string, string> config = JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? throw new InvalidDataException();
            Uri origin = new(config["BaseUrl"], UriKind.Absolute);
            Uri link = new(settings.ServerLinkUrl, UriKind.Absolute);
            if (origin.Scheme != Uri.UriSchemeHttps || origin.PathAndQuery != "/" || origin.Fragment != "" || origin.UserInfo != "" ||
                link.Scheme != Uri.UriSchemeWss || link.Host != origin.Host || link.Port != origin.Port ||
                link.PathAndQuery != "/v1.0/harbor/connect" || link.Fragment != "" || link.UserInfo != "")
                throw new InvalidDataException("Gateway and Harbor endpoint mismatch.");

            byte[] pin = Convert.FromHexString(config["CertificateSha256"]);
            if (pin.Length != SHA256.HashSizeInBytes || settings.AccessKey.Length != 64 || !settings.AccessKey.All(Char.IsAsciiHexDigitUpper))
                throw new InvalidDataException("Invalid LAN configuration.");
            string deviceId = "hbr_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(settings.AccessKey)))[..20];
            if (deviceId != settings.HarborId) throw new InvalidDataException("Device identity mismatch.");

            LanGateway gateway = new(origin, pin, settings.AccessKey);
            try
            {
                await gateway._Relay.StartAsync(token).ConfigureAwait(false);
                return gateway;
            }
            catch
            {
                await gateway.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private LanGateway(Uri origin, byte[] pin, string key)
        {
            _GatewayMcp = new Uri(origin, "/mcp");
            _AccessKey = key;
            // Both WSS and MCP trust just the paired leaf. Never alter system or agent trust/proxy settings.
            Invoker = new HttpMessageInvoker(new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    {
                        if (certificate is not X509Certificate2 leaf ||
                            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                        DateTime now = DateTime.UtcNow;
                        return now >= leaf.NotBefore.ToUniversalTime() && now <= leaf.NotAfter.ToUniversalTime() &&
                            CryptographicOperations.FixedTimeEquals(leaf.GetCertHash(HashAlgorithmName.SHA256), pin);
                    }
                }
            });

            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Listen(IPAddress.Loopback, 0);
            });
            _Relay = builder.Build();
            _Relay.Run(ForwardAsync);
        }

        private async Task ForwardAsync(HttpContext context)
        {
            HttpRequest incoming = context.Request;
            HttpResponse outgoing = context.Response;
            if (incoming.Host.Host != "127.0.0.1" || incoming.Host.Port != context.Connection.LocalPort ||
                incoming.Headers.ContainsKey("Origin") || incoming.Path.Value is not ("/mcp" or "/mcp/") || incoming.QueryString.HasValue)
            {
                outgoing.StatusCode = 404;
                return;
            }
            if (incoming.Method is not ("POST" or "GET" or "DELETE"))
            {
                outgoing.StatusCode = 405;
                return;
            }

            // The device credential identifies the tunnel, never the caller. Require an independent MCP credential.
            string[] auth = AuthHeaders.Where(incoming.Headers.ContainsKey).ToArray();
            if (auth.Length != 1 || incoming.Headers[auth[0]].Count != 1 || StringValues.IsNullOrEmpty(incoming.Headers[auth[0]]))
            {
                outgoing.StatusCode = 401;
                return;
            }
            using HttpRequestMessage request = new(new HttpMethod(incoming.Method), _GatewayMcp);
            request.Headers.Add("X-Armada-Device", _AccessKey);
            request.Headers.TryAddWithoutValidation(auth[0], incoming.Headers[auth[0]].ToString());
            foreach (string name in RequestHeaders)
                if (incoming.Headers.TryGetValue(name, out StringValues values))
                    request.Headers.TryAddWithoutValidation(name, values.ToArray());
            if (incoming.Method == "POST")
            {
                request.Content = new StreamContent(incoming.Body);
                request.Content.Headers.ContentLength = incoming.ContentLength;
                if (incoming.ContentType != null)
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", incoming.ContentType);
            }
            try
            {
                using HttpResponseMessage response = await Invoker.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    outgoing.StatusCode = 502;
                    return;
                }
                outgoing.StatusCode = (int)response.StatusCode;
                outgoing.ContentType = response.Content.Headers.ContentType?.ToString();
                foreach (string name in ResponseHeaders)
                    if (response.Headers.TryGetValues(name, out IEnumerable<string>? values))
                        outgoing.Headers[name] = values.ToArray();
                await outgoing.StartAsync(context.RequestAborted).ConfigureAwait(false);
                await response.Content.CopyToAsync(outgoing.Body, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
            {
                if (!outgoing.HasStarted) outgoing.StatusCode = 502;
                else context.Abort();
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            Invoker.Dispose();
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(3));
            try { await _Relay.StopAsync(deadline.Token).ConfigureAwait(false); }
            finally { await _Relay.DisposeAsync().ConfigureAwait(false); }
        }
    }
}
