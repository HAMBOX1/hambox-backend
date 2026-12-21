using System.Security.Claims;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.PlatformSettings;
using HAMBOX.Modules.Identity.Application.Abstractions;
using HAMBOX.Modules.Identity.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;

namespace HAMBOX.UnitTests.Identity;

public sealed class MaintenanceModeMiddlewareTests
{
    private static readonly string[] AllowedRoles = ["Owner", "SuperAdmin", "Administrator", "DG"];

    [Fact]
    public async Task Allows_user_whose_allowed_role_is_not_the_first_role_claim()
    {
        var (status, nextCalled) = await RunAsync("role", "Customer", "DG");

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, status);
    }

    [Fact]
    public async Task Allows_user_with_allowed_role_in_standard_role_claim_type()
    {
        var (status, nextCalled) = await RunAsync(ClaimTypes.Role, "Customer", "Owner");

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, status);
    }

    [Fact]
    public async Task Blocks_user_with_no_allowed_role()
    {
        var (status, nextCalled) = await RunAsync("role", "Customer");

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
    }

    private static async Task<(int Status, bool NextCalled)> RunAsync(string claimType, params string[] roles)
    {
        var nextCalled = false;
        var middleware = new MaintenanceModeMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/v1/dashboard";
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            roles.Select(r => new Claim(claimType, r)), "test"));

        await middleware.InvokeAsync(context, new MaintenanceOnSettings(), new RejectingBypassIssuer());

        return (context.Response.StatusCode, nextCalled);
    }

    private sealed class RejectingBypassIssuer : IMaintenanceBypassTokenIssuer
    {
        public (string Token, DateTimeOffset ExpiresOnUtc) Issue(TimeSpan validFor) => throw new NotSupportedException();
        public bool TryValidate(string token) => false;
    }

    private sealed class MaintenanceOnSettings : IPlatformSettingsProvider
    {
        private static NotSupportedException NotNeeded() => new("Not needed by these tests.");

        public Task<MaintenanceSettingsPayload> GetMaintenanceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MaintenanceSettingsPayload(true, "Down", AllowedRoles, null, false));

        public Task<T> GetAsync<T>(string categoryKey, CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<GeneralSettingsPayload> GetGeneralAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<BrandingSettingsPayload> GetBrandingAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<EmailSettingsPayload> GetEmailAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<AuthenticationSettingsPayload> GetAuthenticationAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<SecuritySettingsPayload> GetSecurityAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<OtpSettingsPayload> GetOtpAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<CurrencySettingsPayload> GetCurrencyAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<MediaSettingsPayload> GetMediaAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<InventorySettingsPayload> GetInventoryAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<bool> VerifyMaintenanceBypassPasswordAsync(string password, CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<StorefrontContentSettingsPayload> GetStorefrontAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public Task<PublicPlatformSettingsDto> GetPublicSettingsAsync(CancellationToken cancellationToken = default) => throw NotNeeded();
        public void InvalidateCache(string? categoryKey = null) => throw NotNeeded();
    }
}
