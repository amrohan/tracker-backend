using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Domain.Exceptions;
using PersonalTracker.Infrastructure;
using PersonalTracker.Infrastructure.Email;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class EmailInfrastructureTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = [];
        public List<string?> AuthHeaders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            AuthHeaders.Add(request.Headers.Authorization?.ToString());
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return responder(request, Calls);
        }
    }

    private static EmailSettings CreateSettings(int maxRetries = 2) => new()
    {
        Provider = "Resend",
        FromEmail = "noreply@tracker.example.com",
        FromName = "Personal Tracker",
        FrontendBaseUrl = "https://tracker.example.com",
        MaxRetries = maxRetries,
        RetryBaseDelayMs = 1,
        Resend = new ResendSettings
        {
            ApiKey = "re_test_123456",
            BaseUrl = "https://api.resend.com"
        }
    };

    [Fact]
    public async Task ResendEmailService_Sends_Expected_Http_Request_Successfully()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"email_123"}""", Encoding.UTF8, "application/json")
            });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") };
        var sut = new ResendEmailService(client, CreateSettings(), NullLogger<ResendEmailService>.Instance);

        await sut.SendAsync(new EmailMessage("user@example.com", "Subject", "<p>Hello</p>", "Hello", "corr-1"));

        Assert.Equal(1, handler.Calls);
        Assert.Equal("Bearer re_test_123456", handler.AuthHeaders[0]);
        var payload = JsonSerializer.Deserialize<JsonElement>(handler.Bodies[0]);
        Assert.Equal("Personal Tracker <noreply@tracker.example.com>", payload.GetProperty("from").GetString());
        Assert.Equal("user@example.com", payload.GetProperty("to")[0].GetString());
    }

    [Fact]
    public async Task ResendEmailService_Retries_Transient_500_And_Succeeds()
    {
        var handler = new StubHttpMessageHandler((_, call) =>
            call < 3
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"ok"}""") });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") };
        var sut = new ResendEmailService(client, CreateSettings(maxRetries: 2), NullLogger<ResendEmailService>.Instance);

        await sut.SendAsync(new EmailMessage("user@example.com", "Reset", "<p>Body</p>"));

        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ResendEmailService_Throws_EmailDeliveryException_After_Exhausting_Retries()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("rate limited") });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") };
        var sut = new ResendEmailService(client, CreateSettings(maxRetries: 2), NullLogger<ResendEmailService>.Instance);

        await Assert.ThrowsAsync<EmailDeliveryException>(() =>
            sut.SendAsync(new EmailMessage("user@example.com", "Reset", "<p>Body</p>")));

        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ResendEmailService_Does_Not_Retry_Permanent_400_Failure()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("invalid domain") });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.resend.com/") };
        var sut = new ResendEmailService(client, CreateSettings(maxRetries: 3), NullLogger<ResendEmailService>.Instance);

        await Assert.ThrowsAsync<EmailDeliveryException>(() =>
            sut.SendAsync(new EmailMessage("user@example.com", "Reset", "<p>Body</p>")));

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void Infrastructure_DI_Selects_Resend_And_Rejects_Unimplemented_Providers()
    {
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["Jwt:SigningKey"] = "test-signing-key-with-more-than-32-characters",
                ["Email:Provider"] = "Resend"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(validConfig);
        using var provider = services.BuildServiceProvider();
        var emailService = provider.GetRequiredService<IEmailService>();
        Assert.IsType<ResendEmailService>(emailService);

        var unsupportedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["Jwt:SigningKey"] = "test-signing-key-with-more-than-32-characters",
                ["Email:Provider"] = "UnknownProvider"
            })
            .Build();

        var badServices = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => badServices.AddInfrastructure(unsupportedConfig));
    }

    [Fact]
    public void BuildRecoveryLink_Enforces_Https_When_Required()
    {
        var sut = new PersonalTracker.Application.Services.PasswordResetService(
            users: null!,
            resetTokens: null!,
            refreshTokens: null!,
            passwords: null!,
            emailService: null!,
            emailTemplate: null!,
            emailSettings: new EmailSettings
            {
                FrontendBaseUrl = "http://insecure.example.com",
                RequireHttpsLinks = true
            },
            resetSettings: new PasswordResetSettings(),
            uow: null!,
            clock: TimeProvider.System,
            logger: NullLogger<PersonalTracker.Application.Services.PasswordResetService>.Instance);

        Assert.Throws<InvalidOperationException>(() => sut.BuildRecoveryLink("abc123"));
    }
}
