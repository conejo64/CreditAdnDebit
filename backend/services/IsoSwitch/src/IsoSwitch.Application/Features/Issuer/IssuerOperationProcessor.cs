using System.Diagnostics.Metrics;
using System.Globalization;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using Microsoft.Extensions.Logging;

namespace IsoSwitch.Application.Features.Issuer;

/// <summary>Asks CardVault and stores what it answered, for the request handlers and for the worker.</summary>
public sealed class IssuerOperationProcessor(
    IssuerOperationStore store,
    IIssuerAuthorizationClient client,
    ISwitchEventPublisher publisher,
    ILogger<IssuerOperationProcessor> logger)
{
    public const string NoAnswerCode = "91";
    private const string RejectedCode = "96";
    private const int AlertAfterAttempts = 10;

    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(1);
    private static readonly Meter Meter = new("IsoSwitch.Metrics", "1.0.0");
    private static readonly Counter<long> Alerts = Meter.CreateCounter<long>(
        "issuer_operation_alerts_total", description: "Issuer operations that need an operator");

    /// <summary>Returns once an outcome is stored; throws when the database cannot tell.</summary>
    public async Task AuthorizeAsync(IssuerOperation operation, IssuerAuthorizationRequest request)
    {
        var answer = await client.AuthorizeAsync(operation.AuthorizationId, request, CancellationToken.None);
        if (answer.Outcome == IssuerOutcome.Rejected)
            logger.LogError("CardVault rejected issuer authorization {OperationId}: {Error}", operation.OperationId, answer.Error);

        bool moved;
        try
        {
            moved = answer.Outcome switch
            {
                IssuerOutcome.Accepted => await store.SettleAuthorizationAsync(operation, true, answer.ResponseCode!),
                IssuerOutcome.Declined => await store.SettleAuthorizationAsync(operation, false, answer.ResponseCode!),
                IssuerOutcome.Rejected => await store.BeginVoidAsync(operation, RejectedCode, answer.Error),
                _ => await store.BeginVoidAsync(operation, NoAnswerCode, answer.Error)
            };
        }
        catch (Exception ex)
        {
            // The commit may still have happened. If it did, this changes nothing and the stored outcome stands.
            logger.LogWarning(ex, "The outcome of issuer authorization {OperationId} was not confirmed", operation.OperationId);
            moved = await store.BeginVoidAsync(operation, NoAnswerCode, "SAVE_FAILED");
        }

        if (moved) await PublishAsync(operation.TraceId);
    }

    /// <summary>
    /// Sends a capture or reversal. Without a definite answer, or if this fails, it stays pending and
    /// the worker sends it again with the same id.
    /// </summary>
    public async Task SendAsync(IssuerOperation operation, CancellationToken ct)
    {
        var isCapture = operation.Type == IssuerOperationTypes.Capture;
        var answer = isCapture
            ? await CaptureAsync(operation, ct)
            : await client.ReverseAsync(operation.AuthorizationId, operation.OperationId, ct);

        switch (answer.Outcome)
        {
            case IssuerOutcome.Accepted or IssuerOutcome.Declined:
                var approved = answer.Outcome == IssuerOutcome.Accepted;
                var settled = isCapture
                    ? await store.SettleCaptureAsync(operation, approved, answer.ResponseCode!)
                    : await store.SettleReversalAsync(operation, approved, answer.ResponseCode!);
                // A declined reversal does not change the transaction.
                if (settled && (isCapture || approved)) await PublishAsync(operation.TraceId);
                break;
            case IssuerOutcome.Rejected:
                if (!await store.FailAsync(operation, answer.Error)) break;
                Alert(operation, operation.Attempts + 1, answer.Error);
                await PublishAsync(operation.TraceId);
                break;
            default:
                await RetryAsync(operation, IssuerOperationStates.Sending, answer);
                break;
        }
    }

    /// <summary>Runs one operation claimed by the worker.</summary>
    public async Task ResumeAsync(IssuerOperation operation, CancellationToken ct)
    {
        if (operation.State == IssuerOperationStates.Sending)
        {
            await SendAsync(operation, ct);
            return;
        }

        if (operation.State == IssuerOperationStates.Armed)
        {
            // Lost to the request handler: its outcome stands and there is nothing to void.
            if (!await store.BeginVoidAsync(operation, NoAnswerCode, "DEADLINE")) return;
            await PublishAsync(operation.TraceId);
        }

        await VoidAsync(operation, ct);
    }

    public async Task PublishAsync(string traceId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(PublishTimeout);
            var tx = await store.FindTransactionAsync(traceId, timeout.Token);
            await publisher.PublishTxAsync(traceId, new
            {
                type = "sw.tx.updated", traceId, status = tx!.Status, decision = tx.Decision, responseCode = tx.ResponseCode,
                connectorId = tx.ConnectorId, updatedOn = tx.UpdatedOn, idempotencyKey = tx.IdempotencyKey
            }, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            // Informational event: the stored outcome does not depend on it.
            logger.LogWarning("The status event of {TraceId} was not published: {Error}", traceId, ex.GetType().Name);
        }
    }

    private async Task<IssuerAnswer> CaptureAsync(IssuerOperation operation, CancellationToken ct)
    {
        // Read back, so every retry sends exactly what was stored.
        var capture = await store.FindTransactionAsync(operation.TraceId, CancellationToken.None);
        var amount = long.Parse(capture!.Amount12!, CultureInfo.InvariantCulture) / 100m;
        return await client.CaptureAsync(operation.AuthorizationId, operation.OperationId, amount, capture.Stan, ct);
    }

    private async Task VoidAsync(IssuerOperation operation, CancellationToken ct)
    {
        var answer = await client.VoidAsync(operation.AuthorizationId, ct);
        if (answer.Outcome == IssuerOutcome.Accepted)
            await store.CompleteVoidAsync(operation);
        else
            await RetryAsync(operation, IssuerOperationStates.Voiding, answer);
    }

    private async Task RetryAsync(IssuerOperation operation, string state, IssuerAnswer answer)
    {
        var attempts = operation.Attempts + 1;
        await store.RetryAsync(operation, state, DateTimeOffset.UtcNow + Backoff(attempts), answer.Error);
        if (answer.Outcome == IssuerOutcome.Rejected || attempts >= AlertAfterAttempts)
            Alert(operation, attempts, answer.Error);
    }

    private void Alert(IssuerOperation operation, int attempts, string? error)
    {
        Alerts.Add(1, new KeyValuePair<string, object?>("type", operation.Type));
        logger.LogError("Issuer operation {OperationId} ({Type}) needs attention after {Attempts} attempts: {Error}",
            operation.OperationId, operation.Type, attempts, error);
    }

    private static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempts)));
}
