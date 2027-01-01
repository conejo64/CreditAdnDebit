using IsoSwitch.Application.Features.Issuer;

namespace IsoSwitch.Api.Endpoints;

/// <summary>Turns a refused issuer request into its HTTP answer.</summary>
public sealed class IssuerRequestFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (IssuerRequestException ex)
        {
            return Results.Json(new { message = ex.Message }, statusCode: ex.Refusal switch
            {
                IssuerRefusal.Invalid => StatusCodes.Status400BadRequest,
                IssuerRefusal.Conflict => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status503ServiceUnavailable
            });
        }
    }
}
