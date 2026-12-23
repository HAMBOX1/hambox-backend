using System.Globalization;
using HAMBOX.Application.Abstractions;
using HAMBOX.Infrastructure.Localization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Xunit;

namespace HAMBOX.UnitTests.Infrastructure;

/// <summary>An administrator reads messages in the language of the screen, whatever the account has saved.</summary>
public sealed class ApplyUserCultureMiddlewareTests
{
    [Theory]
    [InlineData("admin", "en", "ar", "ar")]
    [InlineData("admin", "ar", "en", "en")]
    [InlineData("admin", null, "ar", "ar")]
    [InlineData("admin", "ar", null, "ar")]
    [InlineData("customer", "en", "ar", "en")]
    [InlineData("customer", "ar", "en", "ar")]
    public async Task TheLanguageOfTexts(string context, string? saved, string? screen, string expected)
    {
        var (_, texts, header) = await RunAsync(context, saved, screen);

        Assert.Equal(expected, texts);
        Assert.Equal(expected, header);
    }

    [Theory]
    [InlineData("en", "ar", "en")]
    [InlineData("ar", "en", "ar")]
    public async Task AnAdministratorsNumbersAndDates_StillFollowTheAccount(string saved, string screen, string expected) =>
        Assert.Equal(expected, (await RunAsync("admin", saved, screen)).Formats);

    private static async Task<(string Formats, string Texts, string Header)> RunAsync(string authContext, string? saved, string? screen)
    {
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            // What the request localization middleware leaves behind; without a usable header there is no provider.
            var requested = new CultureInfo(screen ?? "en");
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (requested, requested);
            var http = new DefaultHttpContext();
            http.Features.Set<IRequestCultureFeature>(new RequestCultureFeature(
                new RequestCulture(requested), screen is null ? null : new AcceptLanguageHeaderRequestCultureProvider()));

            (string, string) seen = default;
            await new ApplyUserCultureMiddleware(_ =>
            {
                seen = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name);
                return Task.CompletedTask;
            }).InvokeAsync(http, new Saved(saved), new User(authContext == "admin"));
            return (seen.Item1, seen.Item2, http.Response.Headers.ContentLanguage.ToString() is { Length: > 0 } sent ? sent : seen.Item2);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = before;
        }
    }

    private sealed class Saved(string? language) : IUserLanguagePreferenceResolver
    {
        public Task<string?> GetPreferredLanguageAsync(CancellationToken cancellationToken = default) => Task.FromResult(language);
    }

    private sealed class User(bool admin) : ICurrentUserService
    {
        public string? UserId => "someone";
        public string? DisplayName => null;
        public Guid? SessionId => null;
        public bool IsAuthenticated => true;
        public bool IsAdminContext => admin;
        public string? IpAddress => null;
        public string? UserAgent => null;
    }
}
