using HAMBOX.Application.Abstractions;
using HAMBOX.Application.PlatformSettings;
using HAMBOX.Modules.Identity.Application.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace HAMBOX.Modules.Identity.Infrastructure.Middleware;

/// <summary>
/// Blocks storefront API traffic when maintenance mode is enabled, except for allowed admin roles
/// or a request carrying a valid maintenance-bypass token (see <see cref="IMaintenanceBypassTokenIssuer"/>).
/// </summary>
public sealed class MaintenanceModeMiddleware(RequestDelegate next)
{
  private const string BypassHeaderName = "X-Maintenance-Bypass";

  public async Task InvokeAsync(
      HttpContext context,
      IPlatformSettingsProvider settingsProvider,
      IMaintenanceBypassTokenIssuer bypassTokenIssuer)
  {
    var path = context.Request.Path.Value ?? string.Empty;
    if (path.StartsWith("/api/v", StringComparison.OrdinalIgnoreCase)
        && !IsPaymentGatewayInbound(path)
        && !path.Contains("/settings", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/auth", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/health", StringComparison.OrdinalIgnoreCase)
        && !path.Contains("/platform-settings", StringComparison.OrdinalIgnoreCase)
        // The active theme is only the store's colours and fonts (public styling, no data): it loads even on a gated
        // store so the Coming soon page and an administrator's preview look like the real store.
        && !path.EndsWith("/themes/active", StringComparison.OrdinalIgnoreCase))
    {
      var maintenance = await settingsProvider.GetMaintenanceAsync(context.RequestAborted);

      // Maintenance mode (an operator-triggered outage message) takes precedence over the
      // General settings "Store Status" business toggle when both are somehow active at once.
      string? gateCode = null;
      var gateMessage = string.Empty;

      if (maintenance.Enabled)
      {
        gateCode = "MAINTENANCE";
        gateMessage = maintenance.Message;
      }
      else
      {
        var general = await settingsProvider.GetGeneralAsync(context.RequestAborted);
        if (string.Equals(general.StoreStatus, "Closed", StringComparison.OrdinalIgnoreCase))
        {
          gateCode = "STORE_CLOSED";
        }
        else if (string.Equals(general.StoreStatus, "ComingSoon", StringComparison.OrdinalIgnoreCase))
        {
          gateCode = "COMING_SOON";
        }
      }

      if (gateCode is not null)
      {
        // A user can hold several roles (e.g. Customer + DG); any one of them on the allowed list lets them through.
        var allowed = context.User
            .FindAll(c => c.Type is "role" or System.Security.Claims.ClaimTypes.Role)
            .Any(c => maintenance.AllowedRoleNames.Contains(c.Value, StringComparer.OrdinalIgnoreCase));

        if (!allowed && context.Request.Headers.TryGetValue(BypassHeaderName, out var bypassToken))
        {
          allowed = bypassTokenIssuer.TryValidate(bypassToken.ToString());
        }

        if (!allowed)
        {
          context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
          await context.Response.WriteAsJsonAsync(new
          {
            code = gateCode,
            message = gateMessage,
          });
          return;
        }
      }
    }

    await next(context);
  }

  /// <summary>
  /// Traffic that a payment provider sends — the customer's browser coming back from the hosted payment page
  /// (<c>/payments/dot/callback</c>) and the provider's server-to-server notifications (<c>notify</c> /
  /// <c>webhook</c>). It can carry neither a role nor the bypass header, so gating it would drop real payments
  /// that were already taken; the handlers verify the provider's own signature instead.
  /// </summary>
  private static bool IsPaymentGatewayInbound(string path)
  {
    var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
    var paymentsIndex = Array.FindIndex(segments, s => string.Equals(s, "payments", StringComparison.OrdinalIgnoreCase));
    if (paymentsIndex < 0 || segments.Length == 0)
    {
      return false;
    }

    var last = segments[^1];
    return string.Equals(last, "callback", StringComparison.OrdinalIgnoreCase)
        || string.Equals(last, "notify", StringComparison.OrdinalIgnoreCase)
        || string.Equals(last, "webhook", StringComparison.OrdinalIgnoreCase);
  }
}

public static class MaintenanceModeMiddlewareExtensions
{
  public static IApplicationBuilder UseMaintenanceMode(this IApplicationBuilder app) =>
      app.UseMiddleware<MaintenanceModeMiddleware>();
}
