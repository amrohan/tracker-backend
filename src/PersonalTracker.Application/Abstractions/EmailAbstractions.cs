namespace PersonalTracker.Application.Abstractions;

public sealed class EmailSettings
{
    public const string SectionName = "Email";

    /// <summary>Active email provider name (e.g. "Resend", or future "Brevo", "AmazonSes").</summary>
    public string Provider { get; set; } = "Resend";
    public string FromEmail { get; set; } = string.Empty;
    public string FromName { get; set; } = "Personal Tracker";
    public string FrontendBaseUrl { get; set; } = string.Empty;
    public bool RequireHttpsLinks { get; set; } = true;
    public int MaxRetries { get; set; } = 3;
    public int RetryBaseDelayMs { get; set; } = 500;
    public ResendSettings Resend { get; set; } = new();
}

public sealed class ResendSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.resend.com";
}

public sealed class PasswordResetSettings
{
    public const string SectionName = "PasswordReset";

    public int TokenExpiryMinutes { get; set; } = 60;
    public string ResetPath { get; set; } = "/reset-password";
}

public sealed record EmailMessage(
    string To,
    string Subject,
    string HtmlBody,
    string? TextBody = null,
    string? CorrelationId = null);

public interface IEmailService
{
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

public interface IPasswordResetEmailTemplate
{
    EmailMessage CreatePasswordResetEmail(
        string toEmail,
        string displayName,
        string resetUrl,
        TimeSpan expiresIn,
        string correlationId);
}
