using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using PersonalTracker.Api.Endpoints;
using PersonalTracker.Api.Infrastructure;
using PersonalTracker.Infrastructure.Security;

namespace PersonalTracker.Api;

public static class ApiExtensions
{
    public static IServiceCollection AddApi(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, CurrentUser>();

        services.ConfigureHttpJsonOptions(o => JsonDefaults.Configure(o.SerializerOptions));
        services.AddProblemDetails();
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddOpenApi();
        services.AddHealthChecks();

        services.AddCors(options =>
        {
            options.AddPolicy(
                "Frontend",
                policy =>
                {
                    policy
                        .WithOrigins(
                            "http://localhost:4200",
                            "https://trackoo.pages.dev",
                            "https://tracker.amrohan.in"
                        )
                        .AllowAnyHeader()
                        .AllowAnyMethod()
                        .AllowCredentials();
                }
            );
        });

        var jwt = configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(jwt.SigningKey)
                    ),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "name",
                };
            });
        services.AddAuthorization();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many attempts. Please wait a moment and try again.",
                };
                problem.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.HttpContext.Response.WriteAsJsonAsync(
                    problem,
                    options: null,
                    contentType: "application/problem+json",
                    cancellationToken: token
                );
            };
            options.AddPolicy(
                "auth",
                context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0,
                        }
                    )
            );
            var resetPermitLimit = configuration.GetValue(
                "RateLimiting:PasswordResetPermitLimit",
                5
            );
            var resetWindowMinutes = configuration.GetValue(
                "RateLimiting:PasswordResetWindowMinutes",
                15
            );
            options.AddPolicy(
                "password-reset",
                context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = Math.Max(1, resetPermitLimit),
                            Window = TimeSpan.FromMinutes(Math.Max(1, resetWindowMinutes)),
                            QueueLimit = 0,
                        }
                    )
            );
        });

        return services;
    }

    public static WebApplication UseApi(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.UseCors("Frontend");
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }

    public static WebApplication MapApi(this WebApplication app)
    {
        app.MapHealthChecks("/health").AllowAnonymous();
        if (app.Environment.IsDevelopment())
            app.MapOpenApi().AllowAnonymous();

        app.MapMetaEndpoints();
        app.MapAuthEndpoints();
        app.MapCollectionEndpoints();
        app.MapFieldEndpoints();
        app.MapRecordEndpoints();
        app.MapImportEndpoints();
        app.MapSavedFilterEndpoints();
        app.MapSharingEndpoints();

        // Unknown /api routes are real 404s; every other unknown route is the Angular SPA.
        app.MapFallback(
                "/api/{**path}",
                () => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found")
            )
            .AllowAnonymous();
        app.MapFallbackToFile("index.html").AllowAnonymous();
        return app;
    }
}
