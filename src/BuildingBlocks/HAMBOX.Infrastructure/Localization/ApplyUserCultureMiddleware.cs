using System.Globalization;
using HAMBOX.Application.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;

namespace HAMBOX.Infrastructure.Localization;

/// <summary>
/// Applies authenticated user language preference after JWT authentication.
/// An administrator reads texts in the language of the screen, which the dashboard sends with every request: nothing saves
/// a dashboard language to the account. Their numbers and dates keep following the account.
/// </summary>
public sealed class ApplyUserCultureMiddleware(RequestDelegate next)
{
    /// <summary>
    /// Invokes the middleware.
    /// </summary>
    public async Task InvokeAsync(HttpContext context, IUserLanguagePreferenceResolver resolver, ICurrentUserService user)
    {
        var screen = CultureInfo.CurrentUICulture;
        var preferredLanguage = await resolver.GetPreferredLanguageAsync(context.RequestAborted);
        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            var cultureCode = preferredLanguage.Split('-')[0].ToLowerInvariant();
            if (cultureCode is "en" or "ar")
            {
                var culture = new CultureInfo(cultureCode);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
                context.Response.Headers.ContentLanguage = cultureCode;
            }
        }

        if (user.IsAdminContext && context.Features.Get<IRequestCultureFeature>()?.Provider is not null)
        {
            CultureInfo.CurrentUICulture = screen;
            context.Response.Headers.ContentLanguage = screen.TwoLetterISOLanguageName;
        }

        await next(context);
    }
}

/// <summary>
/// Extension methods for user culture middleware.
/// </summary>
public static class ApplyUserCultureMiddlewareExtensions
{
    /// <summary>
    /// Applies saved user culture after authentication when available.
    /// </summary>
    public static IApplicationBuilder UseApplyUserCulture(this IApplicationBuilder app) =>
        app.UseMiddleware<ApplyUserCultureMiddleware>();
}
