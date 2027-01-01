using BuildingBlocks.Kafka;
using FluentAssertions;
using IsoSwitch.Infrastructure.Consumers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace IsoSwitch.Tests.Infrastructure;

public sealed class PciAuditRetryRepublisherTests
{
    [Theory(DisplayName = "It reads the retry topic, never the topic it publishes to")]
    [InlineData(null, null, "sw.audit.pci.retry")]
    [InlineData("sw.audit.pci", null, "sw.audit.pci.retry")]
    [InlineData("other.audit", ".again", "other.audit.again")]
    public void Reads_the_retry_topic(string? topic, string? suffix, string expected)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kafka:Topics:PciAudit"] = topic,
            ["Kafka:Retry:Suffix"] = suffix
        }).Build();

        using var worker = PciAuditRetryRepublisher.Create(cfg, NullLogger<KafkaRetryRepublisherWorker>.Instance);

        worker.RetryTopic.Should().Be(expected);
    }
}
