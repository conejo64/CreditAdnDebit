using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CardVault.Api.Security;
using CardVault.Application.Contracts;
using CardVault.Infrastructure.Identity.Auth;
using CardVault.Tests.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CardVault.Tests.Features.Admin;

/// <summary>
/// Blocking a user or resetting a password from the admin API ends that user's sessions.
/// </summary>
public sealed class AdminSessionRevocationHttpTests : IDisposable
{
    private const string StrongPassword = "Str0ng-Admin-Passw0rd!";

    private readonly CardVaultWebApplicationFactory _factory = new();
    private readonly HttpClient _client;

    public AdminSessionRevocationHttpTests()
    {
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.GenerateJwt(["Admin"], [("uid", "admin-actor")]));
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<(string UserId, string[] Tokens)> SeedUserWithSessionsAsync(string email, int sessions)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = email, Email = email, EmailConfirmed = true };
        (await users.CreateAsync(user, StrongPassword)).Succeeded.Should().BeTrue();

        var idDb = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        var tokens = Enumerable.Range(0, sessions).Select(_ => TokenService.GenerateRefreshToken()).ToArray();
        foreach (var token in tokens)
            idDb.RefreshTokens.Add(new RefreshToken
            {
                UserId = user.Id,
                TokenHash = TokenService.HashRefreshToken(token),
                FamilyId = Guid.NewGuid(),
                ExpiresOn = DateTimeOffset.UtcNow.AddDays(7)
            });
        await idDb.SaveChangesAsync();
        return (user.Id, tokens);
    }

    private async Task<int> ActiveSessionsAsync(string userId)
    {
        using var scope = _factory.Services.CreateScope();
        var idDb = scope.ServiceProvider.GetRequiredService<IdentityAppDbContext>();
        return await idDb.RefreshTokens.CountAsync(t => t.UserId == userId && t.RevokedOn == null);
    }

    [Fact]
    public async Task BlockUser_RevokesEverySessionOfThatUserOnly_AndUnblockDoesNotRestoreThem()
    {
        var (userId, tokens) = await SeedUserWithSessionsAsync("blocked@example.com", 2);
        var (otherId, _) = await SeedUserWithSessionsAsync("other@example.com", 1);

        (await _client.PostAsync($"/api/admin/users/{userId}/block", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await ActiveSessionsAsync(userId)).Should().Be(0);
        (await ActiveSessionsAsync(otherId)).Should().Be(1);

        (await _client.PostAsync($"/api/admin/users/{userId}/unblock", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(tokens[0])))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("N3w-Reset-Passw0rd!", HttpStatusCode.NoContent, 0)]
    [InlineData("weakpw", HttpStatusCode.BadRequest, 2)]
    public async Task ResetPassword_RevokesSessionsOnlyWhenThePasswordChanged(
        string newPassword, HttpStatusCode expectedStatus, int expectedActive)
    {
        var (userId, _) = await SeedUserWithSessionsAsync("reset@example.com", 2);

        var response = await _client.PostAsJsonAsync($"/api/admin/users/{userId}/reset-password",
            new ResetPasswordRequest(newPassword));

        response.StatusCode.Should().Be(expectedStatus);
        (await ActiveSessionsAsync(userId)).Should().Be(expectedActive);
    }
}
