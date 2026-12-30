using System.Threading;
using System.Threading.Tasks;
using IsoSwitch.Domain;

namespace IsoSwitch.Application.Ports;

public sealed class ReversalEvidenceConflictException : Exception
{
    public ReversalEvidenceConflictException() : base("Conflicting reversal audit evidence.") { }
}

public interface ILinkedReversalAudit
{
    Task LogReversalAsync(string traceId, Guid reversalId, IsoMessage msg, CancellationToken ct);
}

public interface IIsoAuditService
{
    Task LogAsync(string traceId, string direction, IsoMessage msg, CancellationToken ct);
}
