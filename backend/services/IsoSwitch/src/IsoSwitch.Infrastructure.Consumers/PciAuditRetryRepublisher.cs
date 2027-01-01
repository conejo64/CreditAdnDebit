using BuildingBlocks.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IsoSwitch.Infrastructure.Consumers;

/// <summary>Sends the messages that <see cref="PciAuditConsumer"/> put in its retry topic back to the original topic.</summary>
public static class PciAuditRetryRepublisher
{
    public static KafkaRetryRepublisherWorker Create(IConfiguration cfg, ILogger<KafkaRetryRepublisherWorker> logger) =>
        new(
            bootstrapServers: cfg["Kafka:BootstrapServers"] ?? "localhost:9092",
            groupId: cfg["Kafka:RetryRepublisher:GroupId"] ?? "isoswitch-retry-republisher",
            clientId: cfg["Kafka:ClientId"] ?? "IsoSwitch.Api",
            retryTopic: (cfg["Kafka:Topics:PciAudit"] ?? "sw.audit.pci") + (cfg["Kafka:Retry:Suffix"] ?? ".retry"),
            logger: logger,
            signingSecret: cfg["Kafka:SigningSecret"],
            baseDelayMs: int.TryParse(cfg["Kafka:RetryRepublisher:BaseDelayMs"], out var bd) ? bd : 500,
            maxDelayMs: int.TryParse(cfg["Kafka:RetryRepublisher:MaxDelayMs"], out var md) ? md : 30000);
}
