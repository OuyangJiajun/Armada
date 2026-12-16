using Armada.Harbor;
using Armada.Worker;
using SyslogLogging;

string path = HarborAppSettings.DefaultPath();
HarborAppSettings? config = HarborAppSettings.TryLoadFile(path, out _);
if (config == null)
{
    Console.Error.WriteLine("Create a Harbor configuration before connecting: " + path);
    return 1;
}
HarborAppSettings settings = HarborAppSettings.Load();
if (OperatingSystem.IsWindows())
{
    string search = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
    if (!search.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, "codex.exe"))) && Directory.Exists(root))
    {
        FileInfo? cli = new DirectoryInfo(root).EnumerateFiles("codex.exe", SearchOption.AllDirectories)
            .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
        if (cli != null) Environment.SetEnvironmentVariable("PATH", cli.DirectoryName + Path.PathSeparator + search);
    }
}
List<string> errors = settings.Validate();
if (errors.Count > 0)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, errors));
    return 1;
}
if (string.IsNullOrWhiteSpace(config.HarborId) && !settings.TrySave(out _))
{
    Console.Error.WriteLine("Cannot persist Harbor identity in " + path);
    return 1;
}
Console.WriteLine("Harbor " + settings.Name + " / " + settings.HarborId);

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
LanGateway? gateway;
try { gateway = await LanGateway.StartIfConfiguredAsync(settings, stop.Token); }
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Console.Error.WriteLine("Cannot initialize the LAN gateway. Check lan.json, ServerLinkUrl, AccessKey and the certificate fingerprint. " + ex.GetType().Name);
    return 1;
}
await using LanGateway? ownedGateway = gateway;
HarborLinkHost host = new(settings, new LoggingModule())
{
    GatewayInvoker = gateway?.Invoker,
    SaveCheckout = new WorkerCheckoutStore(settings, path).Save,
    LocalMcpUrl = gateway?.LocalMcpUrl
};
host.OnLinkState = state => Console.WriteLine("Harbor " + state);
try { await host.RunAsync(stop.Token); }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
return 0;
