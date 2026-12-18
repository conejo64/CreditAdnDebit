using IsoSwitch.Domain;
using Microsoft.EntityFrameworkCore;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.Persistence.IsoAudit;
using System.Text.Json;

namespace IsoSwitch.Infrastructure.Messaging;

/// <summary>
/// Persists one <see cref="IsoMessageLogEntity"/> per message direction. Card data is masked through
/// <see cref="CardDataMasking"/> before anything is written; the log is read back by operators via
/// <c>/api/iso/logs/{traceId}</c>, so whatever lands here is effectively displayed.
/// </summary>
public sealed class IsoAuditService : IIsoAuditService, ILinkedReversalAudit
{
    private readonly IsoSwitchDbContext _db;

    public IsoAuditService(IsoSwitchDbContext db)
    {
        _db = db;
    }

    private static string SerializeMasked(IsoMessage msg)
    {
        var masked = CardDataMasking.MaskFields(msg.Fields);

        return JsonSerializer.Serialize(new
        {
            mti = msg.Mti,
            fields = masked.OrderBy(k => k.Key).ToDictionary(k => k.Key.ToString(), v => v.Value)
        });
    }

    public async Task LogReversalAsync(string traceId, Guid reversalId, IsoMessage msg, CancellationToken ct)
    {
        if (reversalId == Guid.Empty)
            throw new ArgumentException("A reversal identity is required.", nameof(reversalId));

        var json = SerializeMasked(msg);
        var inserted = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO iso_message_logs ("Id", "TraceId", "Direction", "ReversalId", "Mti", "FieldsJson", "CreatedOn")
            VALUES ({Guid.NewGuid()}, {traceId}, 'IN', {reversalId}, {msg.Mti}, {json}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("TraceId", "Direction", "ReversalId") WHERE "ReversalId" IS NOT NULL DO NOTHING
            """, ct);

        if (inserted == 0)
        {
            var same = await _db.IsoMessageLogs.AsNoTracking().AnyAsync(row =>
                row.TraceId == traceId && row.Direction == "IN" && row.ReversalId == reversalId &&
                row.Mti == msg.Mti && row.FieldsJson == json, ct);
            if (!same)
                throw new ReversalEvidenceConflictException();
        }
    }

    public async Task LogAsync(string traceId, string direction, IsoMessage msg, CancellationToken ct)
    {
        var json = SerializeMasked(msg);
        _db.IsoMessageLogs.Add(new IsoMessageLogEntity
        {
            TraceId = traceId,
            Direction = direction,
            Mti = msg.Mti,
            FieldsJson = json
        });

        await _db.SaveChangesAsync(ct);
    }
}
