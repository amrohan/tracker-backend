using System.Net;

namespace PersonalTracker.Application.Email;

public sealed class PasswordResetEmailTemplate : IPasswordResetEmailTemplate
{
    public EmailMessage CreatePasswordResetEmail(
        string toEmail,
        string displayName,
        string resetUrl,
        TimeSpan expiresIn,
        string correlationId)
    {
        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? "there"
            : WebUtility.HtmlEncode(displayName.Trim());
        var safeUrl = WebUtility.HtmlEncode(resetUrl);
        var expiryText = FormatExpiry(expiresIn);

        var subject = "Reset your Personal Tracker password";

        var htmlBody = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>{{subject}}</title>
            </head>
            <body style="margin:0;padding:0;background-color:#f4f6f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#111827;">
              <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f4f6f9;padding:32px 16px;">
                <tr>
                  <td align="center">
                    <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="max-width:560px;background-color:#ffffff;border:1px solid #e5e7eb;border-radius:16px;overflow:hidden;box-shadow:0 4px 16px rgba(0,0,0,0.06);">
                      <tr>
                        <td style="background:linear-gradient(135deg,#0d1117 0%,#161b22 100%);padding:28px 32px;">
                          <table role="presentation" cellspacing="0" cellpadding="0">
                            <tr>
                              <td style="width:36px;height:36px;background-color:#1890ff;border-radius:10px;text-align:center;vertical-align:middle;color:#ffffff;font-weight:700;font-size:18px;">
                                &#9636;
                              </td>
                              <td style="padding-left:12px;color:#ffffff;font-size:20px;font-weight:700;letter-spacing:-0.02em;">
                                Personal Tracker
                              </td>
                            </tr>
                          </table>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:32px;">
                          <h1 style="margin:0 0 12px;font-size:22px;line-height:1.3;font-weight:700;color:#111827;">
                            Reset your password
                          </h1>
                          <p style="margin:0 0 16px;font-size:15px;line-height:1.6;color:#374151;">
                            Hi {{safeName}},
                          </p>
                          <p style="margin:0 0 24px;font-size:15px;line-height:1.6;color:#374151;">
                            We received a request to reset the password for your Personal Tracker account. Click the button below to choose a new password.
                          </p>
                          <table role="presentation" cellspacing="0" cellpadding="0" style="margin:0 0 24px;">
                            <tr>
                              <td style="border-radius:10px;background-color:#1890ff;">
                                <a href="{{safeUrl}}" target="_blank" rel="noopener noreferrer"
                                   style="display:inline-block;padding:13px 24px;font-size:15px;font-weight:600;color:#ffffff;text-decoration:none;border-radius:10px;">
                                  Reset Password
                                </a>
                              </td>
                            </tr>
                          </table>
                          <div style="margin:0 0 20px;padding:14px 16px;background-color:#f9fafb;border:1px solid #e5e7eb;border-radius:10px;">
                            <p style="margin:0;font-size:13px;line-height:1.5;color:#4b5563;">
                              <strong>Expiration notice:</strong> For your security, this password reset link will expire in <strong>{{expiryText}}</strong> and can only be used once.
                            </p>
                          </div>
                          <p style="margin:0 0 16px;font-size:13px;line-height:1.6;color:#6b7280;">
                            If you didn't request a password reset, you can safely ignore this email. Your password will remain unchanged, and you may want to review your account security if this happens repeatedly.
                          </p>
                          <hr style="border:none;border-top:1px solid #e5e7eb;margin:24px 0 16px;" />
                          <p style="margin:0 0 6px;font-size:12px;line-height:1.5;color:#6b7280;">
                            If the button above doesn't work, copy and paste this link into your browser:
                          </p>
                          <p style="margin:0;font-size:12px;line-height:1.5;color:#1890ff;word-break:break-all;">
                            {{safeUrl}}
                          </p>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:16px 32px;background-color:#f9fafb;border-top:1px solid #e5e7eb;">
                          <p style="margin:0;font-size:12px;color:#9ca3af;">
                            Personal Tracker Security Notification &middot; Ref: {{WebUtility.HtmlEncode(correlationId)}}
                          </p>
                        </td>
                      </tr>
                    </table>
                  </td>
                </tr>
              </table>
            </body>
            </html>
            """;

        var textBody = $"""
            Personal Tracker — Password Reset

            Hi {(string.IsNullOrWhiteSpace(displayName) ? "there" : displayName.Trim())},

            We received a request to reset the password for your Personal Tracker account.
            Open the following link to choose a new password:

            {resetUrl}

            This link will expire in {expiryText} and can only be used once.

            If you didn't request a password reset, you can safely ignore this email. Your password will not be changed.
            """;

        return new EmailMessage(
            To: toEmail,
            Subject: subject,
            HtmlBody: htmlBody,
            TextBody: textBody,
            CorrelationId: correlationId);
    }

    private static string FormatExpiry(TimeSpan expiresIn)
    {
        var totalMinutes = (int)Math.Round(expiresIn.TotalMinutes);
        if (totalMinutes == 60) return "1 hour";
        if (totalMinutes > 60 && totalMinutes % 60 == 0) return $"{totalMinutes / 60} hours";
        if (totalMinutes == 1) return "1 minute";
        return $"{totalMinutes} minutes";
    }
}
