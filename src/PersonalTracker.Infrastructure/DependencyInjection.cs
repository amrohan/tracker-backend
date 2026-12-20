using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PersonalTracker.Infrastructure.Email;
using PersonalTracker.Infrastructure.Persistence;
using PersonalTracker.Infrastructure.Persistence.Repositories;
using PersonalTracker.Infrastructure.Security;
using PersonalTracker.Infrastructure.Storage;

namespace PersonalTracker.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
                               ?? throw new InvalidOperationException("Connection string 'Default' was not found.");

        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));

        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<AppDbContext>());

        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<IPasswordResetTokenRepository, PasswordResetTokenRepository>();
        services.AddScoped<ICollectionRepository, CollectionRepository>();
        services.AddScoped<IFieldRepository, FieldRepository>();
        services.AddScoped<IRecordRepository, RecordRepository>();
        services.AddScoped<IRecordPageRepository, RecordPageRepository>();
        services.AddScoped<ISavedFilterRepository, SavedFilterRepository>();
        services.AddScoped<ISavedCollectionViewRepository, SavedCollectionViewRepository>();
        services.AddScoped<IShareLinkRepository, ShareLinkRepository>();
        services.AddScoped<ICollaboratorRepository, CollaboratorRepository>();

        var jwt = configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
        if (string.IsNullOrWhiteSpace(jwt.SigningKey) || jwt.SigningKey.Length < 32)
            throw new InvalidOperationException(
                "Configure Jwt:SigningKey with at least 32 characters (environment variable Jwt__SigningKey).");
        services.AddSingleton(jwt);

        var storage = configuration.GetSection("Storage").Get<StorageOptions>() ?? new StorageOptions();
        services.AddSingleton(storage);

        var emailSettings = configuration.GetSection(EmailSettings.SectionName).Get<EmailSettings>() ?? new EmailSettings();
        services.AddSingleton(emailSettings);

        var passwordResetSettings = configuration.GetSection(PasswordResetSettings.SectionName).Get<PasswordResetSettings>()
                                    ?? new PasswordResetSettings();
        services.AddSingleton(passwordResetSettings);

        RegisterEmailProvider(services, emailSettings);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddSingleton<IFileStorage, LocalFileStorage>();

        return services;
    }

    private static void RegisterEmailProvider(IServiceCollection services, EmailSettings emailSettings)
    {
        var provider = (emailSettings.Provider ?? "Resend").Trim();

        switch (provider.ToLowerInvariant())
        {
            case "resend":
                var resendBaseUrl = string.IsNullOrWhiteSpace(emailSettings.Resend.BaseUrl)
                    ? "https://api.resend.com"
                    : emailSettings.Resend.BaseUrl.Trim().TrimEnd('/');

                services.AddHttpClient<ResendEmailService>(client =>
                {
                    client.BaseAddress = new Uri(resendBaseUrl + "/");
                    client.Timeout = TimeSpan.FromSeconds(15);
                });
                services.AddTransient<IEmailService>(sp => sp.GetRequiredService<ResendEmailService>());
                break;

            // Future providers plug in here without changing application business logic:
            // case "brevo":
            //     services.AddHttpClient<BrevoEmailService>(...);
            //     services.AddTransient<IEmailService>(sp => sp.GetRequiredService<BrevoEmailService>());
            //     break;
            // case "amazonses":
            //     services.AddTransient<IEmailService, AmazonSesEmailService>();
            //     break;

            default:
                throw new InvalidOperationException(
                    $"Unsupported Email:Provider '{emailSettings.Provider}'. Currently supported providers: Resend.");
        }
    }

    /// <summary>Applies migrations when using Npgsql with migrations, otherwise creates the schema directly.</summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (db.Database.IsNpgsql() && db.Database.GetMigrations().Any())
            await db.Database.MigrateAsync(ct);
        else
            await db.Database.EnsureCreatedAsync(ct);
    }
}