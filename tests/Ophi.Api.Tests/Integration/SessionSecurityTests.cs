using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ophi.Api.Common.Auth;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Tests.Integration;

/// <summary>
/// End-to-end coverage for security-stamp session invalidation: a session cookie issued
/// before a stamp rotation (password change / reset) must stop working.
/// </summary>
public class SessionSecurityTests(OphiWebApplicationFactory factory) : IsolatedIntegrationTest(factory), IClassFixture<OphiWebApplicationFactory>, IDisposable
{
    private readonly OphiWebApplicationFactory _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AuthenticatedRequest_WithCurrentStamp_Succeeds()
    {
        await RegisterAsync("current@example.com");

        var response = await _client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AuthenticatedRequest_AfterStampRotation_Returns401()
    {
        var userId = await RegisterAsync("rotated@example.com");

        // Establish the session (and the guard's cache), then rotate the stamp out from
        // under it — what ChangePassword will do in UX-5.2.
        var before = await _client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);
        before.StatusCode.Should().Be(HttpStatusCode.OK);

        await RotateStampAsync(userId);

        var after = await _client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignOutEverywhere_EndsOtherSessionsAndStreams_AndKeysWhenAsked(bool revokeApiKeys)
    {
        var ct = TestContext.Current.CancellationToken;
        var email = $"everywhere-{(revokeApiKeys ? 1 : 0)}@example.com";
        var userId = await RegisterAsync(email);
        using var other = _factory.CreateClient();
        other.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        (await other.PostAsJsonAsync("/api/v1/auth/login", new { email, password = "Password123!" }, ct)).EnsureSuccessStatusCode();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
            db.ApiKeys.Add(new Ophi.Domain.Entities.ApiKey { Id = Guid.NewGuid(), UserId = userId, Name = "k", KeyHash = $"h{revokeApiKeys}", Scopes = ["read"] });
            await db.SaveChangesAsync(ct);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stream = await other.GetAsync("/api/v1/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(timeout.Token));
        await reader.ReadLineAsync(timeout.Token);

        var response = await _client.PostAsJsonAsync("/api/v1/account/sign-out-everywhere", new { revokeApiKeys }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync("/api/v1/auth/me", ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await other.GetAsync("/api/v1/auth/me", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
            (await db.ApiKeys.AnyAsync(k => k.UserId == userId, ct)).Should().Be(!revokeApiKeys);
            // Wakes the stream, which then asks whether its session still stands.
            await scope.ServiceProvider.GetRequiredService<Wolverine.IMessageBus>().PublishAsync(
                new Ophi.Domain.Messages.Events.LiveUpdate(userId, Ophi.Domain.Messages.Events.LiveUpdate.Notification));
        }
        await reader.ReadToEndAsync(timeout.Token); // ends, or the timeout throws
    }

    [Fact]
    public async Task PasswordReset_InvalidatesExistingSession()
    {
        var userId = await RegisterAsync("reset-victim@example.com");
        var sessionCheck = await _client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);
        sessionCheck.StatusCode.Should().Be(HttpStatusCode.OK);

        var rawToken = await SeedResetTokenAsync(userId);
        using var anonymousClient = _factory.CreateClient();
        var resetResponse = await anonymousClient.PostAsJsonAsync(
            "/api/v1/auth/reset-password",
            new { Token = rawToken, NewPassword = "BrandNewPassword1" },
            cancellationToken: TestContext.Current.CancellationToken);
        resetResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await _client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<Guid> RegisterAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            Email = email,
            Password = "Password123!",
            Name = "Session Test User"
        }, cancellationToken: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
        return await db.Users
            .Where(u => u.Email == email)
            .Select(u => u.Id)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task RotateStampAsync(Guid userId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId, TestContext.Current.CancellationToken);
        user.ChangePassword("rotated-hash");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Mirror what production rotation paths do: prime the guard's cache with the new
        // stamp so the old session dies immediately rather than after the cache TTL.
        _factory.Services.GetRequiredService<SecurityStampGuard>().Refresh(userId, user.SecurityStamp);
    }

    private async Task<string> SeedResetTokenAsync(Guid userId)
    {
        var rawToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId, TestContext.Current.CancellationToken);
        user.PasswordResetTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
        user.PasswordResetTokenExpiresAt = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return rawToken;
    }
}
