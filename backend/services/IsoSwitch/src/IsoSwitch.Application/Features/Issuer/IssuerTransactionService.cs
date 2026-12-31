using System.Globalization;
using System.Text.Json;
using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Transactions.Commands.AuthorizeTransaction;
using IsoSwitch.Application.Features.Transactions.Commands.CaptureTransaction;
using IsoSwitch.Infrastructure.Persistence.Transactions;
using IsoSwitch.Infrastructure.SwitchIso8583.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IsoSwitch.Application.Features.Issuer;

/// <summary>
/// Transactions of the cards CardVault issues. Handlers ask here before they touch the connector
/// registry, which could answer with the simulator.
/// </summary>
public sealed class IssuerTransactionService(
    IssuerOperationStore store,
    IssuerOperationProcessor processor,
    IRoutingEngineV2 router,
    IOptions<IssuerAuthorizationOptions> options,
    ILogger<IssuerTransactionService> logger)
{
    public const string ConnectorId = "CARDVAULT";

    private readonly IssuerAuthorizationOptions _options = options.Value;

    public static bool IsIssuer(string? connectorId) =>
        string.Equals(connectorId, ConnectorId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Handles the authorization of an own card; null when it belongs to another route.</summary>
    public async Task<AuthorizeTransactionResult?> TryAuthorizeAsync(AuthorizeTransactionCommand request, CancellationToken ct)
    {
        if (!ClaimsOwnCard(request.CardToken, request.Bin) && !await IsIssuerKeyAsync(request.IdempotencyKey, ct))
            return null;
        return await GuardAsync(() => AuthorizeAsync(request, ct));
    }

    /// <summary>Handles the capture of an own card; null when it belongs to another route.</summary>
    public async Task<CaptureTransactionResult?> TryCaptureAsync(CaptureTransactionCommand request, CancellationToken ct)
    {
        if (await IsIssuerKeyAsync(request.IdempotencyKey, ct))
            throw IssuerRequestException.Conflict("Idempotency-Key was already used by another operation.");
        var original = string.IsNullOrWhiteSpace(request.OriginalTraceId) ? null
            : await store.FindTransactionAsync(request.OriginalTraceId, ct);
        if (IsIssuer(original?.ConnectorId) || ClaimsOwnCard(request.CardToken, request.Bin))
            throw IssuerRequestException.Invalid("Captures of own cards are not available.");
        return null;
    }

    private async Task<AuthorizeTransactionResult> AuthorizeAsync(AuthorizeTransactionCommand request, CancellationToken ct)
    {
        var id = IssuerRequestRules.ParseKey(request.IdempotencyKey);
        var fingerprint = IssuerRequestRules.Fingerprint(request);
        var repeated = await FindRepeatedAsync(id, fingerprint, ct);
        IssuerRequestRules.Validate(request);
        if (repeated is not null) return await StoredAuthorizationAsync(repeated, ct);

        if (await store.IsKeyUsedAsync(id, ct)) throw KeyConflict();
        if (!await RoutesToIssuerAsync(request.Bin, ct))
            throw IssuerRequestException.Invalid("The card has no issuer route.");

        var operation = new IssuerOperation
        {
            OperationId = id, AuthorizationId = id, TraceId = request.TraceId, Fingerprint = fingerprint,
            Type = IssuerOperationTypes.Authorize,
            State = _options.Enabled ? IssuerOperationStates.Armed : IssuerOperationStates.Settled,
            NextAttemptOn = _options.Enabled ? DateTimeOffset.UtcNow.AddMilliseconds(_options.VoidDeadlineMs) : null
        };
        if (!await store.TryCreateAsync(operation, NewAuthorization(request, id)))
        {
            // The same request won the race, or the trace belongs to another transaction.
            repeated = await FindRepeatedAsync(id, fingerprint, ct)
                ?? throw IssuerRequestException.Conflict("traceId was already used by another transaction.");
            return await StoredAuthorizationAsync(repeated, ct);
        }

        // From here on the caller leaving must not stop the operation, so its cancellation is ignored.
        if (_options.Enabled)
            await processor.AuthorizeAsync(operation, new IssuerAuthorizationRequest(
                request.CardToken!.Trim(), request.Bin.ToString(CultureInfo.InvariantCulture), request.Amount, request.Mcc!.Trim(),
                IssuerRequestRules.Country(request.CountryCode)!, request.MerchantId.Trim(), request.TerminalId.Trim(), request.Stan.Trim()));
        else
            await processor.PublishAsync(operation.TraceId);
        return await StoredAuthorizationAsync(operation, CancellationToken.None);
    }

    private TransactionEntity NewAuthorization(AuthorizeTransactionCommand request, Guid id)
    {
        var fields = new Dictionary<int, string>
        {
            [3] = "000000", [4] = IssuerRequestRules.MinorUnits(request.Amount), [11] = request.Stan.Trim(), [18] = request.Mcc!.Trim(),
            [41] = request.TerminalId.Trim(), [42] = request.MerchantId.Trim(), [49] = "840"
        };
        return new TransactionEntity
        {
            TraceId = request.TraceId, CorrelationId = request.TraceId, IdempotencyKey = id.ToString(), ConnectorId = ConnectorId,
            RequestMti = "0100", TxType = TransactionTypes.Auth, ReversalStatus = "N/A", UpdatedOn = DateTimeOffset.UtcNow,
            ProcessingCode = fields[3], Amount12 = fields[4], Stan = fields[11], TerminalId = fields[41], MerchantId = fields[42],
            Currency = fields[49],
            Status = _options.Enabled ? TransactionStatuses.Pending : TransactionStatuses.Declined,
            Decision = _options.Enabled ? "UNKNOWN" : "DECLINED",
            ResponseCode = _options.Enabled ? null : IssuerOperationProcessor.NoAnswerCode,
            // Never the card token. The BIN is kept to check later captures.
            RequestJson = JsonSerializer.Serialize(new
            {
                mti = "0100", fields, bin = request.Bin, countryCode = IssuerRequestRules.Country(request.CountryCode)
            })
        };
    }

    private async Task<AuthorizeTransactionResult> StoredAuthorizationAsync(IssuerOperation operation, CancellationToken ct)
    {
        var tx = await store.FindTransactionAsync(operation.TraceId, ct);
        return new(tx!.TraceId, tx.Status, tx.Decision!, tx.ResponseCode ?? "XX", tx.ConnectorId, tx.IdempotencyKey);
    }

    private async Task<IssuerOperation?> FindRepeatedAsync(Guid id, string fingerprint, CancellationToken ct)
    {
        var existing = await store.FindAsync(id, ct);
        return existing is null || existing.Fingerprint == fingerprint ? existing : throw KeyConflict();
    }

    private bool ClaimsOwnCard(string? cardToken, int bin) => !string.IsNullOrWhiteSpace(cardToken) || _options.IsOwnBin(bin);

    private async Task<bool> IsIssuerKeyAsync(string? key, CancellationToken ct) =>
        IssuerRequestRules.TryParseKey(key) is { } id && await store.FindAsync(id, ct) is not null;

    private async Task<bool> RoutesToIssuerAsync(int bin, CancellationToken ct)
    {
        try
        {
            return IsIssuer((await router.ResolveAsync(bin, null, null, "AUTH", ct)).ConnectorId);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is null)
        {
            return false; // Commercial mode throws when no rule matches; database failures carry an inner exception.
        }
    }

    private static IssuerRequestException KeyConflict() =>
        IssuerRequestException.Conflict("Idempotency-Key was already used by another operation.");

    /// <summary>A failure on the issuer route is neither an approval nor a decline: the caller must ask again.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not (IssuerRequestException or OperationCanceledException))
        {
            logger.LogError(ex, "An issuer request ended without a known result");
            throw IssuerRequestException.Unavailable();
        }
    }
}
