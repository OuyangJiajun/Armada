namespace Armada.Server
{
    /// <summary>One host's project checkout, with no credentials or raw Git diagnostics.</summary>
    internal sealed class VesselCheckoutHost
    {
        /// <summary>Harbor identifier, or null on the Admiral.</summary>
        public string? HarborId { get; init; }

        /// <summary>Display name.</summary>
        public string HostName { get; init; } = String.Empty;

        /// <summary>Visible captains configured to launch on this host.</summary>
        public List<string> CaptainNames { get; init; } = new List<string>();

        /// <summary>Whether the host is currently connected.</summary>
        public bool Connected { get; init; }

        /// <summary>Whether this caller may bind an existing checkout on this host.</summary>
        public bool CanBind { get; init; }

        /// <summary>How the repository was located.</summary>
        public string Source { get; set; } = "Unbound";

        /// <summary>Existing checkout root.</summary>
        public string? Path { get; set; }

        /// <summary>Current primary checkout branch.</summary>
        public string? Branch { get; set; }

        /// <summary>Local commit.</summary>
        public string? Head { get; set; }

        /// <summary>Default branch commit read directly from origin.</summary>
        public string? RemoteHead { get; set; }

        /// <summary>Whether the remote read was attempted.</summary>
        public bool RemoteChecked { get; set; }

        /// <summary>Whether an explicit binding passed the requested checks.</summary>
        public bool Ready { get; set; }

        /// <summary>Short diagnostic or next action.</summary>
        public string? Message { get; set; }
    }
}
