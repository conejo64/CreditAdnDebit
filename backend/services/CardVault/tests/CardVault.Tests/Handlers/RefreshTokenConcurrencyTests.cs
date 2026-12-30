using CardVault.Api.Security;
using CardVault.Application.Contracts;
using CardVault.Application.Features.Auth.Commands;
using CardVault.Application.Ports;
using CardVault.Application.Services;
using CardVault.Infrastructure.Identity.Auth;
using CardVault.Infrastructure.Persistence;
using CardVault.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CardVault.Tests.Handlers;

/// <summary>
/// A rotation and a revocation of the same refresh token never both succeed. Each test commits
/// the competing operation between the read and the save of the operation under test.
/// </summary>
public sealed class RefreshTokenConcurrencyTests : IDisposable
{
    private readonly string _database = Guid.NewGuid().ToString();
    private readonly CardVaultDbContext _db = TestDbContextFactory.Create();
    private readonly UserManager<AppUser> _users;
    private readonly AppUser _user = new() { Id = "u-race", UserName = "race@demo.com", Email = "race@demo.com" };
    private readonly string _raw = TokenService.GenerateRefreshToken();
    private readonly Guid _family = Guid.NewGuid();

    public RefreshTokenConcurrencyTests()
    {
        _users = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null);
        _users.FindByIdAsync(_user.Id).Returns(_user);
        _users.GeneratePasswordResetTokenAsync(_user).Returns("identity-token");
        _users.ResetPasswordAsync(_user, Arg.Any<string>(), Arg.Any<string>()).Returns(IdentityResult.Success);

        using var seed = NewContext();
        seed.RefreshTokens.Add(NewToken(_raw));
        seed.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private IdentityAppDbContext NewContext(Action? beforeFirstSave = null)
    {
        var options = new DbContextOptionsBuilder<IdentityAppDbContext>().UseInMemoryDatabase(_database);
        if (beforeFirstSave is not null)
            options.AddInterceptors(new BeforeFirstSave(beforeFirstSave));
        return new IdentityAppDbContext(options.Options);
    }

    private RefreshToken NewToken(string raw) => new()
    {
        UserId = _user.Id,
        TokenHash = TokenService.HashRefreshToken(raw),
        FamilyId = _family,
        ExpiresOn = DateTimeOffset.UtcNow.AddDays(7)
    };

    private void CompetingRevocation()
    {
        using var db = NewContext();
        db.RefreshTokens.Single(t => t.RevokedOn == null).RevokedOn = DateTimeOffset.UtcNow;
        db.SaveChanges();
    }

    private void CompetingRotation()
    {
        using var db = NewContext();
        db.RefreshTokens.Single(t => t.RevokedOn == null).RevokedOn = DateTimeOffset.UtcNow;
        db.RefreshTokens.Add(NewToken(TokenService.GenerateRefreshToken()));
        db.SaveChanges();
    }

    private async Task<int> ActiveTokensAsync()
    {
        await using var db = NewContext();
        return await db.RefreshTokens.CountAsync(t => t.RevokedOn == null);
    }

    private static IUserTokenService Tokens()
    {
        var tokens = Substitute.For<IUserTokenService>();
        tokens.HashRefreshToken(Arg.Any<string>()).Returns(ci => TokenService.HashRefreshToken(ci.Arg<string>()));
        tokens.GenerateRefreshToken().Returns(_ => TokenService.GenerateRefreshToken());
        return tokens;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_LosingToARevocationOrAnotherRotation_IsRejected_AndLeavesNoLiveSession(bool rotation)
    {
        await using var idDb = NewContext(rotation ? CompetingRotation : CompetingRevocation);
        var handler = new RefreshTokenCommandHandler(idDb, _users, Tokens(), null!, new AuditService(_db));

        var result = await handler.Handle(new RefreshTokenCommand(new RefreshRequest(_raw)), CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(401);
        (await ActiveTokensAsync()).Should().Be(0);
        _db.AuditEvents.Should().ContainSingle(e => e.EventType == RefreshTokenCommandHandler.ReuseDetectedEventType);
    }

    [Fact]
    public async Task PasswordReset_RacingWithARotation_AlsoRevokesTheSuccessor_AndConsumesTheResetToken()
    {
        const string resetToken = "reset-token";
        using (var seed = NewContext())
        {
            seed.PasswordResetTokens.Add(new PasswordResetToken
            {
                UserId = _user.Id,
                TokenHash = PasswordResetService.ComputeHash(resetToken),
                ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(10)
            });
            seed.SaveChanges();
        }
        await using var idDb = NewContext(CompetingRotation);
        var service = new PasswordResetService(idDb, _users, NullLogger<PasswordResetService>.Instance);

        (await service.ResetPasswordAsync(resetToken, "N3w-Reset-Passw0rd!", CancellationToken.None)).Should().BeTrue();

        (await ActiveTokensAsync()).Should().Be(0);
        await using var check = NewContext();
        (await check.PasswordResetTokens.SingleAsync()).UsedOn.Should().NotBeNull();
    }

    [Fact]
    public async Task Logout_RacingWithARotation_AlsoRevokesTheSuccessor()
    {
        await using var idDb = NewContext(CompetingRotation);

        var result = await new LogoutCommandHandler(idDb, Tokens())
            .Handle(new LogoutCommand(_raw), CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(204);
        (await ActiveTokensAsync()).Should().Be(0);
    }

    /// <summary>
    /// SQL Server's locking reads can return the rotated token as revoked and miss the successor
    /// inserted by the same transaction, so one empty read does not prove that no session is left.
    /// </summary>
    [Fact]
    public async Task Revocation_WhoseFirstReadMissedTheSuccessor_StillRevokesIt()
    {
        CompetingRevocation();
        await using var idDb = NewContext(() =>
        {
            using var db = NewContext();
            db.RefreshTokens.Add(NewToken(TokenService.GenerateRefreshToken()));
            db.SaveChanges();
        });

        await idDb.RevokeActiveAsync(t => t.UserId == _user.Id, CancellationToken.None);

        (await ActiveTokensAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Logout_WithATokenThatWasJustRotated_RevokesTheSuccessor_ButNotOtherFamilies()
    {
        CompetingRotation();
        using (var seed = NewContext())
        {
            var other = NewToken(TokenService.GenerateRefreshToken());
            other.FamilyId = Guid.NewGuid();
            seed.RefreshTokens.Add(other);
            seed.SaveChanges();
        }
        await using var idDb = NewContext();

        await new LogoutCommandHandler(idDb, Tokens()).Handle(new LogoutCommand(_raw), CancellationToken.None);

        await using var check = NewContext();
        (await check.RefreshTokens.SingleAsync(t => t.RevokedOn == null)).FamilyId.Should().NotBe(_family);
    }

    private sealed class BeforeFirstSave(Action action) : SaveChangesInterceptor
    {
        private Action? _pending = action;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _pending, null)?.Invoke();
            return ValueTask.FromResult(result);
        }
    }
}
