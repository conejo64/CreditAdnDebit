using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Issuer;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using Microsoft.Extensions.Options;

namespace IsoSwitch.Api.Background;

/// <summary>
/// Finishes what request handlers could not: voids and retries. It runs even while the feature is
/// off, so a rollback leaves no open voids, and any number of instances can run at once.
/// </summary>
public sealed class IssuerOperationWorker(
    IServiceScopeFactory scopes,
    IOptions<IssuerAuthorizationOptions> options,
    ILogger<IssuerOperationWorker> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ErrorDelay = TimeSpan.FromSeconds(5);

    // One call to CardVault plus ample time to store its answer.
    private readonly TimeSpan _lease = TimeSpan.FromMilliseconds(options.Value.RequestTimeoutMs) + TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = PollInterval;
            try
            {
                List<IssuerOperation> due;
                await using (var scope = scopes.CreateAsyncScope())
                    due = await scope.ServiceProvider.GetRequiredService<IssuerOperationStore>()
                        .ClaimDueAsync(BatchSize, DateTimeOffset.UtcNow + _lease, stoppingToken);

                await Task.WhenAll(due.Select(operation => ResumeAsync(operation, stoppingToken)));
                if (due.Count == BatchSize) delay = TimeSpan.Zero;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Issuer operations could not be read; retrying");
                delay = ErrorDelay;
            }

            await Task.Delay(delay, stoppingToken);
        }
    }

    private async Task ResumeAsync(IssuerOperation operation, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IssuerOperationProcessor>().ResumeAsync(operation, ct);
        }
        catch (Exception ex)
        {
            // The lease expires and the operation is taken again.
            logger.LogError(ex, "Issuer operation {OperationId} was not completed; it will be retried", operation.OperationId);
        }
    }
}
