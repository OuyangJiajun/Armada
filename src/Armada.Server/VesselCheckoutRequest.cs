namespace Armada.Server
{
    /// <summary>Parameters for a checkout inspection or an explicit dashboard binding.</summary>
    internal sealed class VesselCheckoutRequest
    {
        /// <summary>Vessel identifier used by the read-only MCP tool.</summary>
        public string? VesselId { get; set; }

        /// <summary>Read the configured remote branch in addition to local metadata.</summary>
        public bool CheckRemote { get; set; }

        /// <summary>Target Harbor when saving a binding. Null selects the Admiral.</summary>
        public string? HarborId { get; set; }

        /// <summary>Existing primary checkout to bind.</summary>
        public string? Path { get; set; }
    }
}
