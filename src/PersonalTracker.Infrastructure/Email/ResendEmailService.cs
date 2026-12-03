using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace PersonalTracker.Infrastructure.Email;

public sealed class ResendEmailService(
    HttpClient httpClient,
    EmailSettings settings,
    ILogger<ResendEmailService> logger) : IEmailService
{
    private const string ProviderName = "Resend";

    private sealed record ResendSendRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("text")] string? Text);

    private sealed record ResendSendResponse(
        [property: JsonPropertyName("id")] string? Id);

    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.Resend.ApiKey))
            throw new EmailDeliveryException("Resend API key is not configured (Email:Resend:ApiKey).");

        if (string.IsNullOrWhiteSpace(settings.FromEmail))
            throw new EmailDeliveryException("Sender email address is not configured (Email:FromEmail).");

        var fromHeader = string.IsNullOrWhiteSpace(settings.FromName)
            ? settings.FromEmail.Trim()
            : $"{settings.FromName.Trim()} <{settings.FromEmail.Trim()}>";

        var payload = new ResendSendRequest(
            From: fromHeader,
            To: [message.To],
            Subject: message.Subject,
            Html: message.HtmlBody,
            Text: message.TextBody);

        var maxRetries = Math.Clamp(settings.MaxRetries, 0, 5);
        var baseDelayMs = Math.Clamp(settings.RetryBaseDelayMs, 0, 10_000);
        var maskedRecipient = MaskEmail(message.To);

        Exception? lastException = null;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt > 0)
            {
                var delayMs = baseDelayMs * (1 << (attempt - 1));
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "emails")
                {
                    Content = JsonContent.Create(payload)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Resend.ApiKey.Trim());

                using var response = await httpClient.SendAsync(request, ct);

                if (response.IsSuccessStatusCode)
                {
                    ResendSendResponse? body = null;
                    try
                    {
                        body = await response.Content.ReadFromJsonAsync<ResendSendResponse>(ct);
                    }
                    catch
                    {
                        // Successful HTTP response without readable JSON id is still delivered.
                    }

                    logger.LogInformation(
                        "Email delivered via {Provider}. Recipient={Recipient} CorrelationId={CorrelationId} MessageId={MessageId} Attempt={Attempt}",
                        ProviderName, maskedRecipient, message.CorrelationId, body?.Id, attempt + 1);
                    return;
                }

                var statusCode = (int)response.StatusCode;
                var errorBody = await SafeReadErrorSnippetAsync(response, ct);

                if (!IsTransientStatusCode(response.StatusCode))
                {
                    logger.LogError(
                        "Permanent email delivery failure via {Provider}. StatusCode={StatusCode} Recipient={Recipient} CorrelationId={CorrelationId} Response={Response}",
                        ProviderName, statusCode, maskedRecipient, message.CorrelationId, errorBody);
                    throw new EmailDeliveryException(
                        $"Email provider {ProviderName} rejected the message with status code {statusCode}.");
                }

                lastException = new EmailDeliveryException(
                    $"Email provider {ProviderName} returned transient status code {statusCode}.");

                logger.LogWarning(
                    "Transient email delivery failure via {Provider}. StatusCode={StatusCode} Attempt={Attempt}/{MaxAttempts} Recipient={Recipient} CorrelationId={CorrelationId}",
                    ProviderName, statusCode, attempt + 1, maxRetries + 1, maskedRecipient, message.CorrelationId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (EmailDeliveryException) when (lastException is null)
            {
                // Non-transient failure thrown directly above.
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastException = ex;
                logger.LogWarning(
                    ex,
                    "Transient transport error sending email via {Provider}. Attempt={Attempt}/{MaxAttempts} Recipient={Recipient} CorrelationId={CorrelationId}",
                    ProviderName, attempt + 1, maxRetries + 1, maskedRecipient, message.CorrelationId);
            }
        }

        logger.LogError(
            lastException,
            "Exhausted email delivery retries via {Provider}. Attempts={Attempts} Recipient={Recipient} CorrelationId={CorrelationId}",
            ProviderName, maxRetries + 1, maskedRecipient, message.CorrelationId);

        throw lastException as EmailDeliveryException
            ?? new EmailDeliveryException($"Failed to send email via {ProviderName} after {maxRetries + 1} attempts.", lastException);
    }

    private static bool IsTransientStatusCode(HttpStatusCode code) =>
        code == HttpStatusCode.RequestTimeout ||
        code == HttpStatusCode.TooManyRequests ||
        (int)code >= 500;

    private static async Task<string> SafeReadErrorSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length > 256 ? text[..256] : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string MaskEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "***";
        var at = email.IndexOf('@');
        if (at <= 1) return "***";
        return $"{email[0]}***{email[at..]}";
    }
}
