using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Application.Services;
using PersonalTracker.Domain.Exceptions;
using PersonalTracker.Infrastructure.Persistence;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class AuthAndPasswordResetIntegrationTests
{
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class SpyEmailService : IEmailService
    {
        public List<EmailMessage> Sent { get; } = [];
        public bool ShouldFail { get; set; }

        public Task SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            if (ShouldFail)
                throw new EmailDeliveryException("Simulated provider outage.");

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-test-{Guid.NewGuid():N}";
        public SpyEmailService EmailSpy { get; } = new();
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public int ResetRateLimitPermits { get; init; } = 50;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("Jwt:SigningKey", "integration-test-signing-key-at-least-32-chars");
            builder.UseSetting("Email:Provider", "Resend");
            builder.UseSetting("Email:FromEmail", "noreply@tracker.example.com");
            builder.UseSetting("Email:FrontendBaseUrl", "https://tracker.example.com");
            builder.UseSetting("Email:RequireHttpsLinks", "true");
            builder.UseSetting("PasswordReset:TokenExpiryMinutes", "60");
            builder.UseSetting("RateLimiting:PasswordResetPermitLimit", ResetRateLimitPermits.ToString());
            builder.UseSetting("RateLimiting:PasswordResetWindowMinutes", "15");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName));

                services.RemoveAll<IEmailService>();
                services.AddSingleton<IEmailService>(EmailSpy);

                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
            });
        }
    }

    private static async Task<AuthResponse> RegisterUserAsync(HttpClient client, string email, string password, string name = "Test User")
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, password, name));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static string ExtractTokenFromEmail(EmailMessage email)
    {
        var match = Regex.Match(email.TextBody ?? email.HtmlBody, @"https://tracker\.example\.com/reset-password\?token=([A-Za-z0-9\-_%.]+)");
        Assert.True(match.Success, "Expected HTTPS reset link in email.");
        return Uri.UnescapeDataString(match.Groups[1].Value);
    }

    [Fact]
    public async Task Existing_Login_And_Jwt_Authentication_Still_Work()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        await RegisterUserAsync(client, "alice@example.com", "OldPassword1!");

        var loginResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("alice@example.com", "OldPassword1!"));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var auth = await loginResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        Assert.False(string.IsNullOrWhiteSpace(auth!.AccessToken));

        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        var meResp = await client.SendAsync(meReq);
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        var user = await meResp.Content.ReadFromJsonAsync<UserDto>();
        Assert.Equal("alice@example.com", user!.Email);
    }

    [Fact]
    public async Task ForgotPassword_With_Existing_And_Unknown_Email_Returns_Identical_Generic_Response()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();

        await RegisterUserAsync(client, "bob@example.com", "InitialPass1!");

        var existingResp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("bob@example.com"));
        var unknownResp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("nobody@example.com"));

        Assert.Equal(HttpStatusCode.OK, existingResp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknownResp.StatusCode);

        var body1 = await existingResp.Content.ReadFromJsonAsync<MessageResponse>();
        var body2 = await unknownResp.Content.ReadFromJsonAsync<MessageResponse>();
        Assert.Equal(body1!.Message, body2!.Message);
        Assert.Equal(PasswordResetService.GenericForgotPasswordMessage, body1.Message);

        Assert.Single(factory.EmailSpy.Sent);
        var rawToken = ExtractTokenFromEmail(factory.EmailSpy.Sent[0]);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.PasswordResetTokens.SingleAsync();
        Assert.NotEqual(rawToken, stored.TokenHash);
        Assert.Equal(PasswordResetService.HashToken(rawToken), stored.TokenHash);
    }

    [Fact]
    public async Task Successful_Password_Reset_Updates_Password_Invalidates_Token_And_Revokes_Refresh_Tokens()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        await RegisterUserAsync(client, "carol@example.com", "OldSecret1!");

        // Forgot password twice to verify first token gets invalidated when a new one is issued.
        await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("carol@example.com"));
        await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("carol@example.com"));
        Assert.Equal(2, factory.EmailSpy.Sent.Count);

        var firstToken = ExtractTokenFromEmail(factory.EmailSpy.Sent[0]);
        var latestToken = ExtractTokenFromEmail(factory.EmailSpy.Sent[1]);

        // Superseded token must fail.
        var supersededResp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest(firstToken, "NewSecret9!"));
        Assert.Equal(HttpStatusCode.BadRequest, supersededResp.StatusCode);

        // Latest token succeeds.
        var resetResp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest(latestToken, "NewSecret9!"));
        Assert.Equal(HttpStatusCode.OK, resetResp.StatusCode);

        // Reusing the token must fail.
        var reuseResp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest(latestToken, "AnotherPass9!"));
        Assert.Equal(HttpStatusCode.BadRequest, reuseResp.StatusCode);

        // Existing refresh session must have been revoked (401).
        var refreshResp = await client.PostAsync("/api/auth/refresh", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshResp.StatusCode);

        // Old password must fail, new password must log in and issue valid JWT.
        var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("carol@example.com", "OldSecret1!"));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var newLogin = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("carol@example.com", "NewSecret9!"));
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
        var auth = await newLogin.Content.ReadFromJsonAsync<AuthResponse>();

        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        var meResp = await client.SendAsync(meReq);
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
    }

    [Fact]
    public async Task ResetPassword_Rejects_Expired_And_Invalid_Tokens()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();

        await RegisterUserAsync(client, "dave@example.com", "ValidPass1!");
        await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("dave@example.com"));
        var token = ExtractTokenFromEmail(factory.EmailSpy.Sent[0]);

        // Random invalid token.
        var invalidResp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest("not-a-real-token", "NewPass9!"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);

        // Advance past the 60-minute expiration.
        factory.Clock.Advance(TimeSpan.FromMinutes(61));
        var expiredResp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest(token, "NewPass9!"));
        Assert.Equal(HttpStatusCode.BadRequest, expiredResp.StatusCode);

        // Verify original password still works.
        var loginResp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("dave@example.com", "ValidPass1!"));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
    }

    [Theory]
    [InlineData("Sh1!a")]
    [InlineData("lowercase1!")]
    [InlineData("UPPERCASE1!")]
    [InlineData("NoNumberHere!")]
    [InlineData("NoSpecialChar1")]
    public async Task ResetPassword_Enforces_Password_Complexity(string weakPassword)
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();

        await RegisterUserAsync(client, "eve@example.com", "StrongPass1!");
        await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("eve@example.com"));
        var token = ExtractTokenFromEmail(factory.EmailSpy.Sent[0]);

        var resp = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordRequest(token, weakPassword));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task ForgotPassword_Handles_Email_Provider_Failure_Gracefully_Without_Leaking_Account()
    {
        await using var factory = new TestAppFactory();
        factory.EmailSpy.ShouldFail = true;
        using var client = factory.CreateClient();

        await RegisterUserAsync(client, "frank@example.com", "StrongPass1!");

        var resp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("frank@example.com"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<MessageResponse>();
        Assert.Equal(PasswordResetService.GenericForgotPasswordMessage, body!.Message);

        // Undelivered token must have been marked used so it cannot be redeemed later.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.PasswordResetTokens.SingleAsync();
        Assert.NotNull(stored.UsedAt);
    }

    [Fact]
    public async Task ForgotPassword_Rate_Limiting_Returns_429()
    {
        await using var factory = new TestAppFactory { ResetRateLimitPermits = 3 };
        using var client = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            var ok = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("rate@example.com"));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var throttled = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("rate@example.com"));
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }
}
