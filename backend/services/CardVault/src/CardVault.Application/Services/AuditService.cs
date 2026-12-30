using System.Security.Cryptography;
using System.Text;
using CardVault.Infrastructure.Persistence;
using CardVault.Infrastructure.Persistence.Audit;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Application.Services;

public sealed class AuditService
{
    /// <summary>Width of the AuditEvents.TraceId column.</summary>
    private const int MaxTraceIdLength = 64;

    private readonly CardVaultDbContext _db;

    public AuditService(CardVaultDbContext db) => _db = db;

    public async Task WriteAsync(string eventType, object payload, string? correlationId, string? traceId, CancellationToken ct)
    {
        _db.AuditEvents.Add(CreateEvent(eventType, payload, correlationId, traceId));
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Builds an event without saving it, for callers that must commit it together with the audited change.
    /// </summary>
    public static AuditEventEntity CreateEvent(string eventType, object payload, string? correlationId, string? traceId)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();

        return new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            Service = "CardVault",
            EventType = eventType,
            CorrelationId = correlationId,
            // Callers can choose the trace id (X-Request-Id); an oversized one must not fail the audited operation.
            TraceId = traceId?.Length > MaxTraceIdLength ? traceId[..MaxTraceIdLength] : traceId,
            OccurredOn = DateTimeOffset.UtcNow,
            PayloadJson = json,
            PayloadSha256 = sha
        };
    }

    public Task<List<AuditEventEntity>> LatestAsync(int take, CancellationToken ct) =>
        LatestAsync(take, null, ct);

    /// <summary>Latest events, newest first. The limit applies after the optional event type prefix.</summary>
    public Task<List<AuditEventEntity>> LatestAsync(int take, string? eventTypePrefix, CancellationToken ct) =>
        _db.AuditEvents.AsNoTracking()
            .Where(x => string.IsNullOrEmpty(eventTypePrefix) || x.EventType.StartsWith(eventTypePrefix))
            .OrderByDescending(x => x.OccurredOn).Take(take).ToListAsync(ct);
}
