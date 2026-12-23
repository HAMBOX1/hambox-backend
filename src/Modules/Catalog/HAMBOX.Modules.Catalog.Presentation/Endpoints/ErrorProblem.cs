using HAMBOX.Infrastructure.Localization;
using HAMBOX.SharedKernel.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace HAMBOX.Modules.Catalog.Presentation.Endpoints;

/// <summary>A refused request (400) that says why in the admin's language.</summary>
internal sealed class ErrorProblem(Error error) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext) =>
        Results.BadRequest(new ProblemDetails
        {
            Title = "Bad Request",
            Detail = httpContext.RequestServices.GetRequiredService<ILocalizedErrorService>().Localize(error),
            Type = error.Code,
            Status = StatusCodes.Status400BadRequest,
        }).ExecuteAsync(httpContext);
}
