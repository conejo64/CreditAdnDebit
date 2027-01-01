using IsoSwitch.Application.Config;
using IsoSwitch.Application.Features.Issuer;
using IsoSwitch.Application.Ports;
using IsoSwitch.Infrastructure.Persistence;
using IsoSwitch.Infrastructure.SwitchIso8583.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace IsoSwitch.IntegrationTests.Infrastructure;

/// <summary>The issuer route for handler tests of the other routes: feature off, no own BINs.</summary>
public static class IssuerServices
{
    public static IssuerTransactionService Create(IsoSwitchDbContext db, IRoutingEngineV2 router)
    {
        var store = new IssuerOperationStore(db);
        var processor = new IssuerOperationProcessor(store, Substitute.For<IIssuerAuthorizationClient>(),
            Substitute.For<ISwitchEventPublisher>(), NullLogger<IssuerOperationProcessor>.Instance);
        return new IssuerTransactionService(store, processor, router, Options.Create(new IssuerAuthorizationOptions()),
            NullLogger<IssuerTransactionService>.Instance);
    }
}
