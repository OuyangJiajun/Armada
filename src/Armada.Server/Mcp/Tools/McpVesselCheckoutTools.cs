namespace Armada.Server.Mcp.Tools
{
    using System.Text.Json;
    using Armada.Core.Models;

    /// <summary>Read-only preflight for the coordinator. There is no MCP checkout write operation.</summary>
    internal static class McpVesselCheckoutTools
    {
        internal static void Register(RegisterToolDelegate register, VesselCheckoutService? service)
        {
            JsonSerializerOptions options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            register("inspect_vessel_checkouts",
                "Before dispatch, inspect existing project directories, connected hosts, assigned captains and local Git heads. Set checkRemote=true to read the current origin default branch on each host. Does not clone, fetch, write, launch or change a checkout.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        vesselId = new { type = "string", description = "Vessel ID" },
                        checkRemote = new { type = "boolean", description = "Check origin access and compare the remote default branch" }
                    },
                    required = new[] { "vesselId" },
                    additionalProperties = false
                },
                async args =>
                {
                    if (service == null) return (object)McpToolError.Unavailable("Checkout checks unavailable.");
                    VesselCheckoutRequest? request = args.HasValue ? JsonSerializer.Deserialize<VesselCheckoutRequest>(args.Value, options) : null;
                    if (String.IsNullOrWhiteSpace(request?.VesselId)) return (object)McpToolError.InvalidArgument("vesselId is required.");
                    return await service.InspectAsync(McpToolHelpers.ResolveCallerContext(), request.VesselId, request.CheckRemote).ConfigureAwait(false)
                        ?? McpToolError.NotFound("Vessel not found.");
                });
        }
    }
}
