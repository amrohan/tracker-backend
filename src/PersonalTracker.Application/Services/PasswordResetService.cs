using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using PersonalTracker.Application.Email;

namespace PersonalTracker.Application.Services;

internal static class PasswordComplexityRules
{
    public static void Validate(string password, string key, ErrorBag errors)
    {
        if (string.IsNullOrEmpty(password))
        {
            errors.Add(key, "Password is required.");
            return;
        }

        if (password.Length < 8)
            errors.Add(key, "Password must be at least 8 characters.");
        if (password.Length > 128)
            errors.Add(key, "Password must be at most 128 characters.");

        if (!password.Any(char.IsUpper))
            errors.Add(key, "Password must include at least one uppercase letter.");
        if (!password.Any(char.IsLower))
            errors.Add(key, "Password must include at least one lowercase letter.");
        if (!password.Any(char.IsDigit))
            errors.Add(key, "Password must include at least one number.");
        if (!password.Any(c => !char.IsLetterOrDigit(c)))
            errors.Add(key, "Password must include at least one special character.");
    }
}

public sealed class PasswordResetService(
    IUserRepository users,
    IPasswordResetTokenRepository resetTokens,
    IRefreshTokenRepository refreshTokens,
    IPasswordService passwords,
    IEmailService emailService,
    IPasswordResetEmailTemplate emailTemplate,
    EmailSettings emailSettings,
    PasswordResetSettings resetSettings,
    IUnitOfWork uow,
    TimeProvider clock,
    ILogger<PasswordResetService> logger) : IPasswordResetService
{
    public const string GenericForgotPasswordMessage =
        "If an account exists with this email address, you will receive a password reset link.";

    public const string InvalidOrExpiredTokenMessage =
        "This password reset link is invalid or has expired. Please request a new one.";

    public async Task<MessageResponse> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct)
    {
        var errors = new ErrorBag();
        var email = (request.Email ?? string.Empty).Trim();
        if (email.Length == 0 || !EmailRules.IsValid(email))
            errors.Add("email", "Enter a valid email address.");
        errors.ThrowIfAny();

        var correlationId = Guid.NewGuid().ToString("N")[..12];
        var normalized = email.ToLowerInvariant();
        var user = await users.GetByNormalizedEmailAsync(normalized, ct);

        if (user is null)
        {
            logger.LogInformation(
                "Password reset requested for unregistered email address. CorrelationId={CorrelationId}",
                correlationId);
            return new MessageResponse(GenericForgotPasswordMessage);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var expiryMinutes = Math.Clamp(resetSettings.TokenExpiryMinutes, 5, 1440);
        var expiresIn = TimeSpan.FromMinutes(expiryMinutes);

        // Clean up stale records and invalidate any prior active reset tokens for this user.
        await resetTokens.RemoveExpiredAsync(user.Id, now.AddDays(-7), ct);
        foreach (var existing in await resetTokens.GetActiveForUserAsync(user.Id, now, ct))
        {
            existing.UsedAt = now;
        }

        var rawToken = GenerateSecureToken();
        var tokenHash = HashToken(rawToken);
        var entity = new PasswordResetToken
        {
            UserId = user.Id,
            TokenHash = tokenHash,
            CreatedAt = now,
            ExpiresAt = now + expiresIn
        };

        await resetTokens.AddAsync(entity, ct);
        await uow.SaveChangesAsync(ct);

        var resetUrl = BuildRecoveryLink(rawToken);
        var message = emailTemplate.CreatePasswordResetEmail(
            user.Email,
            user.DisplayName,
            resetUrl,
            expiresIn,
            correlationId);

        try
        {
            await emailService.SendAsync(message, ct);
            logger.LogInformation(
                "Password reset email dispatched. UserId={UserId} CorrelationId={CorrelationId} Provider={Provider}",
                user.Id, correlationId, emailSettings.Provider);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep provider outages invisible to the caller so account existence is never leaked.
            logger.LogError(
                ex,
                "Failed to deliver password reset email. UserId={UserId} CorrelationId={CorrelationId} Provider={Provider}",
                user.Id, correlationId, emailSettings.Provider);

            // Invalidate the undelivered token so an orphaned token does not remain active.
            try
            {
                entity.UsedAt = clock.GetUtcNow().UtcDateTime;
                await uow.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                logger.LogWarning(
                    cleanupEx,
                    "Could not invalidate undelivered password reset token. TokenId={TokenId} CorrelationId={CorrelationId}",
                    entity.Id, correlationId);
            }
        }

        return new MessageResponse(GenericForgotPasswordMessage);
    }

    public async Task<MessageResponse> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct)
    {
        var errors = new ErrorBag();
        var rawToken = (request.Token ?? string.Empty).Trim();
        if (rawToken.Length == 0)
            errors.Add("token", InvalidOrExpiredTokenMessage);

        var newPassword = request.NewPassword ?? string.Empty;
        PasswordComplexityRules.Validate(newPassword, "newPassword", errors);
        errors.ThrowIfAny();

        var tokenHash = HashToken(rawToken);
        var stored = await resetTokens.GetByHashAsync(tokenHash, ct);
        var now = clock.GetUtcNow().UtcDateTime;

        if (stored is null || stored.UsedAt is not null || stored.ExpiresAt <= now)
            throw InvalidTokenException();

        var user = await users.GetByIdAsync(stored.UserId, ct);
        if (user is null)
            throw InvalidTokenException();

        user.PasswordHash = passwords.Hash(newPassword);
        stored.UsedAt = now;

        // Invalidate any remaining active reset tokens for this user.
        foreach (var activeToken in await resetTokens.GetActiveForUserAsync(user.Id, now, ct))
        {
            if (activeToken.Id != stored.Id)
                activeToken.UsedAt = now;
        }

        // Revoke all active refresh sessions so stolen sessions cannot mint new access tokens.
        var activeRefreshTokens = await refreshTokens.GetActiveForUserAsync(user.Id, now, ct);
        foreach (var rt in activeRefreshTokens)
        {
            rt.RevokedAt = now;
        }

        try
        {
            await uow.SaveChangesAsync(ct);
        }
        catch (ConflictException)
        {
            // Concurrency guard on UsedAt prevented concurrent replay of the same single-use token.
            throw InvalidTokenException();
        }

        logger.LogInformation(
            "Password reset completed. UserId={UserId} RevokedSessions={RevokedCount}",
            user.Id, activeRefreshTokens.Count);

        return new MessageResponse("Your password has been reset successfully. You can now sign in with your new password.");
    }

    public string BuildRecoveryLink(string rawToken)
    {
        var baseUrl = (emailSettings.FrontendBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Email:FrontendBaseUrl must be a valid absolute URL.");

        if (emailSettings.RequireHttpsLinks && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Email:FrontendBaseUrl must use HTTPS when Email:RequireHttpsLinks is enabled.");

        var path = (resetSettings.ResetPath ?? "/reset-password").Trim();
        if (!path.StartsWith('/')) path = "/" + path;

        return $"{uri.GetLeftPart(UriPartial.Authority)}{path}?token={Uri.EscapeDataString(rawToken)}";
    }

    public static string GenerateSecureToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    public static string HashToken(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    private static RequestValidationException InvalidTokenException() =>
        new(new Dictionary<string, string[]> { ["token"] = [InvalidOrExpiredTokenMessage] });
}
