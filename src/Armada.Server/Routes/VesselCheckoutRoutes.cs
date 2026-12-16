namespace Armada.Server.Routes
{
    using System.Text.Json;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;

    /// <summary>Project directory checks and explicit checkout management.</summary>
    internal sealed class VesselCheckoutRoutes
    {
        private readonly VesselCheckoutService _Service;
        private static readonly JsonSerializerOptions _Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        internal VesselCheckoutRoutes(VesselCheckoutService service)
        {
            _Service = service;
        }

        internal void Register(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate, IAuthorizationService authz)
        {
            async Task<object> HandleAsync(ApiRequest req, bool bind)
            {
                AuthContext caller = await authenticate(req.Http).ConfigureAwait(false);
                if (!caller.IsAuthenticated) return Error(req, 401, ApiResultEnum.NotAuthorized, "Authentication required.");
                if (!authz.IsAuthorized(caller, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return Error(req, 403, ApiResultEnum.Forbidden, "Access denied.");
                try
                {
                    string json = req.Http.Request.DataAsString;
                    VesselCheckoutRequest request = String.IsNullOrWhiteSpace(json) ? new VesselCheckoutRequest()
                        : JsonSerializer.Deserialize<VesselCheckoutRequest>(json, _Json) ?? throw new JsonException();
                    string id = req.Parameters["id"];
                    object? result = bind
                        ? await _Service.BindAsync(caller, id, request).ConfigureAwait(false)
                        : await _Service.InspectAsync(caller, id, request.CheckRemote).ConfigureAwait(false);
                    return result ?? Error(req, 404, ApiResultEnum.NotFound, "Project or host not found.");
                }
                catch (UnauthorizedAccessException) { return Error(req, 403, ApiResultEnum.Forbidden, "Access denied."); }
                catch (JsonException) { return Error(req, 400, ApiResultEnum.BadRequest, "Invalid checkout request."); }
                catch (ArgumentException ex) { return Error(req, 400, ApiResultEnum.BadRequest, ex.Message); }
                catch (InvalidOperationException ex) { return Error(req, 409, ApiResultEnum.Conflict, ex.Message); }
            }

            app.Post("/api/v1/vessels/{id}/checkouts/inspect", (ApiRequest req) => HandleAsync(req, false),
                api => api.WithTag("Vessels").WithSummary("Inspect per-host repository bindings and optionally read origin")
                    .WithSecurity("ApiKey"));
            app.Put("/api/v1/vessels/{id}/checkouts", (ApiRequest req) => HandleAsync(req, true),
                api => api.WithTag("Vessels").WithSummary("Bind an existing primary checkout on the Admiral or one Harbor")
                    .WithSecurity("ApiKey"));
        }

        private static ApiErrorResponse Error(ApiRequest req, int status, ApiResultEnum error, string message)
        {
            req.Http.Response.StatusCode = status;
            return new ApiErrorResponse { Error = error, Message = message };
        }
    }
}
