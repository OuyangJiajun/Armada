namespace Armada.Worker
{
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using Armada.Core.Harbor;
    using Armada.Core.Hosting;
    using Armada.Harbor;

    /// <summary>Persists a validated mapping without replacing credentials, other repositories or extension settings.</summary>
    internal sealed class WorkerCheckoutStore
    {
        private readonly HarborAppSettings _Settings;
        private readonly string _Path;
        private readonly object _Sync = new object();

        internal WorkerCheckoutStore(HarborAppSettings settings, string path)
        {
            _Settings = settings;
            _Path = path;
        }

        internal void Save(HarborRepositoryMapping mapping)
        {
            lock (_Sync)
            {
                JsonNodeOptions options = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
                JsonObject root = JsonNode.Parse(File.ReadAllText(_Path), options)?.AsObject()
                    ?? throw new InvalidDataException("Worker settings unavailable.");
                if (root["HarborId"]?.GetValue<string>() != _Settings.HarborId)
                    throw new InvalidDataException("Worker identity changed. Restart before binding.");
                JsonArray items = root["Repositories"]?.AsArray() ?? new JsonArray();
                if (items.Parent == null) root["Repositories"] = items;
                JsonObject? entry = null;
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if (!String.Equals(items[i]?["Vessel"]?.GetValue<string>()?.Trim(), mapping.Vessel, StringComparison.OrdinalIgnoreCase)) continue;
                    entry = items[i]!.AsObject();
                    items.RemoveAt(i);
                }
                entry ??= new JsonObject();
                entry["Vessel"] = mapping.Vessel;
                entry["Path"] = mapping.Path;
                entry["RequireFreshOrigin"] = true;
                items.Insert(0, entry);

                JsonSerializerOptions json = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
                List<HarborRepositoryMapping> updated = items.Deserialize<List<HarborRepositoryMapping>>(json)
                    ?? throw new InvalidDataException("Invalid checkout mappings.");
                SettingsFileStore.Save(_Path, root.ToJsonString(json), 3);
                _Settings.Repositories = updated;
            }
        }
    }
}
