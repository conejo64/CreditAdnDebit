using CardVault.Api.Security;
using CardVault.Application.Contracts;
using CardVault.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace CardVault.Api.Controllers;

/// <summary>
/// The switch asks here for the operations of cards issued by CardVault. Service to service only:
/// no user, administrator or open-banking token is accepted.
/// </summary>
[ApiController]
[Route("api/internal")]
[Authorize(Policy = IssuerApiOptions.Policy)]
public sealed class InternalIssuerController(IssuerAuthorizationService service) : ControllerBase
{
    [HttpPost("token")]
    [AllowAnonymous]
    [EnableRateLimiting(IssuerApiOptions.TokenRateLimit)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Token([FromBody] InternalTokenRequest request, [FromServices] IOptions<IssuerApiOptions> options,
        [FromServices] TokenService tokens, [FromServices] ILogger<InternalIssuerController> logger)
    {
        if (!options.Value.Accepts(request.ClientId, request.ClientSecret))
        {
            logger.LogWarning("Internal token request rejected: unknown client or secret.");
            return Unauthorized();
        }

        return Ok(new InternalTokenResponse(tokens.CreateInternalToken(options.Value.ClientId), (int)TokenService.InternalTokenLifetime.TotalSeconds));
    }

    [HttpPost("issuer-authorizations/{id}")]
    public Task<IActionResult> Authorize(Guid id, [FromBody] IssuerAuthorizationRequest request, CancellationToken ct)
        => RunAsync(() => service.AuthorizeAsync(id, request, ct), id);

    [HttpPost("issuer-authorizations/{id}/void")]
    public Task<IActionResult> Void(Guid id, CancellationToken ct)
        => RunAsync(() => service.VoidAsync(id, ct), id);

    [HttpPost("issuer-authorizations/{id}/captures/{operationId}")]
    public Task<IActionResult> Capture(Guid id, Guid operationId, [FromBody] IssuerCaptureRequest request, CancellationToken ct)
        => RunAsync(() => service.CaptureAsync(id, operationId, request, ct), id, operationId);

    [HttpPost("issuer-authorizations/{id}/reversals/{operationId}")]
    public Task<IActionResult> Reverse(Guid id, Guid operationId, CancellationToken ct)
        => RunAsync(() => service.ReverseAsync(id, operationId, ct), id, operationId);

    private async Task<IActionResult> RunAsync<T>(Func<Task<T>> operation, params Guid[] ids)
    {
        // An empty id is a caller that forgot to set it: two of them would look like a repetition.
        if (ids.Contains(Guid.Empty)) return BadRequest();

        try
        {
            return Ok(await operation());
        }
        catch (IssuerOperationConflictException)
        {
            return Conflict();
        }
    }
}
