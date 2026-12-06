# Personal Tracker — Backend API

ASP.NET Core Minimal API backend for Personal Tracker, built on .NET 10 with Clean Architecture layering, PostgreSQL persistence via Entity Framework Core, custom JWT + HTTP-only refresh-token authentication, and a provider-independent email infrastructure.

## Tech Stack

- **Runtime & Framework:** .NET 10 (`net10.0`), ASP.NET Core Minimal APIs
- **Database & ORM:** PostgreSQL (Supabase compatible) with Entity Framework Core 10 (`Npgsql.EntityFrameworkCore.PostgreSQL`)
- **Authentication:** Custom JWT Bearer access tokens and rotating HTTP-only refresh cookies (`pt_refresh`, `SameSite=Strict`)
- **Email Delivery:** Provider-independent `IEmailService` abstraction with Resend HTTP API implementation
- **API Documentation:** ASP.NET Core OpenAPI (`Microsoft.AspNetCore.OpenApi`)

## Architecture & Solution Structure

```text
backend/
├── Directory.Build.props                     # Shared target framework (net10.0), nullable & implicit usings
├── PersonalTracker.slnx                      # Visual Studio / .NET solution file
├── src/
│   ├── PersonalTracker.Domain/               # Core entities, enums, field value objects, domain exceptions
│   ├── PersonalTracker.Application/          # Business services, contracts, query/filter/aggregation engine, email templates
│   ├── PersonalTracker.Infrastructure/       # EF Core AppDbContext, migrations, repositories, JWT/password security, email providers, local storage
│   └── PersonalTracker.Api/                  # Program.cs, DI/CORS/rate-limiting setup, Minimal API endpoints, problem-details handler
└── tests/
    └── PersonalTracker.Tests/                # Integration and email infrastructure test suites
```

### Layer Responsibilities

- **Domain:** `User`, `Collection`, `Field`, `TrackerRecord`, `RefreshToken`, `PasswordResetToken`, `SavedFilter`, `ShareLink`, `CollectionCollaborator`, field type/operator enums, and domain validation rules.
- **Application:** Request/response contracts, collection/field/record services, in-memory & PostgreSQL query evaluation (`RecordQueryEngine`, `FilterEvaluator`, `AggregationCalculator`), CSV/tabular import coercion, password recovery orchestration (`PasswordResetService`), `IEmailService` abstraction, and `PasswordResetEmailTemplate`.
- **Infrastructure:** PostgreSQL `AppDbContext` and migrations, repository implementations, PBKDF2 password hashing (`PasswordService`), HS256 JWT generation (`JwtTokenService`), local cover-image file storage (`LocalFileStorage`), and HTTP client email provider registration (`ResendEmailService`).
- **Api:** Minimal API route groups, bearer authentication, IP-based rate limiting (`auth` and `password-reset` policies), RFC 7807 `ProblemDetails` global exception handling, CORS policy, static file hosting, and `/health` check.

## Prerequisites

- .NET 10 SDK
- PostgreSQL 15+ (local instance or Supabase PostgreSQL)

## Configuration

Sensitive configuration files (`appsettings.json` and `appsettings.Development.json`) are excluded from source control. Copy the provided templates before running the API:

```bash
cp src/PersonalTracker.Api/appsettings.example.json src/PersonalTracker.Api/appsettings.json
cp src/PersonalTracker.Api/appsettings.Development.example.json src/PersonalTracker.Api/appsettings.Development.json
```

Alternatively, supply values via environment variables (using `__` as the section separator) or .NET User Secrets.

### Key Configuration Sections

| Section / Key | Description | Default / Notes |
| :--- | :--- | :--- |
| `ConnectionStrings:Default` | PostgreSQL / Supabase connection string | Required (`Host=...;Port=5432;Database=...;SSL Mode=Require`) |
| `Jwt:Issuer` | Token issuer claim | `PersonalTracker` |
| `Jwt:Audience` | Token audience claim | `PersonalTracker.Web` |
| `Jwt:SigningKey` | Symmetric HMAC signing key | Required; minimum 32 characters (`Jwt__SigningKey`) |
| `Jwt:AccessTokenMinutes` | Access token lifetime in minutes | `15` |
| `Jwt:RefreshTokenDays` | Refresh token lifetime in days | `30` |
| `Storage:RootPath` | Directory for uploaded collection cover images | `App_Data/storage` |
| `Email:Provider` | Active `IEmailService` provider (`Resend`) | `Resend` |
| `Email:FromEmail` | Sender address for outbound emails | Required for password recovery emails |
| `Email:FromName` | Sender display name | `Personal Tracker` |
| `Email:FrontendBaseUrl` | Base URL used when building password-reset links | e.g. `http://localhost:4200` |
| `Email:RequireHttpsLinks` | Enforces HTTPS links in emails (`false` for local dev) | `true` (prod) / `false` (dev) |
| `Email:MaxRetries` | Transient send retry attempts | `3` |
| `Email:RetryBaseDelayMs` | Base retry backoff in milliseconds | `500` |
| `Email:Resend:ApiKey` | Resend API key (`Email__Resend__ApiKey`) | Kept strictly server-side |
| `Email:Resend:BaseUrl` | Resend API base URL | `https://api.resend.com` |
| `PasswordReset:TokenExpiryMinutes` | Single-use password reset token lifetime | `60` |
| `PasswordReset:ResetPath` | Frontend route appended to `FrontendBaseUrl` | `/reset-password` |
| `RateLimiting:PasswordResetPermitLimit` | Max forgot/reset requests per IP window | `5` |
| `RateLimiting:PasswordResetWindowMinutes` | Password-reset rate-limit window in minutes | `15` |

## Getting Started

1. Restore NuGet packages:

   ```bash
   dotnet restore
   ```

2. Configure `src/PersonalTracker.Api/appsettings.Development.json` with your PostgreSQL connection string, JWT signing key, and Resend credentials (if testing password reset emails).

3. Run the API:

   ```bash
   dotnet run --project src/PersonalTracker.Api
   ```

   On startup, `InitializeDatabaseAsync()` automatically applies pending Entity Framework Core migrations when running against PostgreSQL (`Npgsql`). By default (`launchSettings.json`), the development server listens on `http://localhost:5080`.

4. OpenAPI specification (Development environment only):

   ```text
   GET http://localhost:5080/openapi/v1.json
   ```

## Testing

Run all unit and integration tests:

```bash
dotnet test
```

Test coverage includes:
- `AuthAndPasswordResetIntegrationTests`: Registration, login, refresh rotation, logout, forgot-password enumeration safety, single-use/expiring hashed reset tokens, token invalidation on password change, and rate limiting.
- `EmailInfrastructureTests`: Email provider configuration validation, Resend HTTP API client behavior, cancellation handling, and template rendering.

## API Surface Overview

| Area | Route Prefix | Auth Required | Highlights |
| :--- | :--- | :--- | :--- |
| Health & OpenAPI | `/health`, `/openapi/v1.json` | No | Service health check; OpenAPI document in Development |
| Metadata | `/api/meta/field-types` | No | Supported field types, operators, and aggregations |
| Authentication | `/api/auth/*` | Mixed | `POST /register`, `/login`, `/refresh`, `/logout`, `/forgot-password`, `/reset-password`; `GET /me` |
| Collections & Fields | `/api/collections/*`, `/api/fields/*` | Yes | Tracker CRUD, cover presets & image upload/retrieval, field creation, update, deletion, and reordering |
| Records & Export | `/api/collections/{id}/records*`, `/api/records/*` | Yes | Paginated/filtered/sorted records, summary aggregations, lookup, CRUD, CSV export |
| Bulk Import | `/api/collections/{id}/import` | Yes | Batch record import with field mapping |
| Saved Filters | `/api/collections/{id}/saved-filters/*` | Yes | Named filter preset CRUD |
| Sharing & Collaboration | `/api/collections/{id}/share-links/*`, `/collaborators/*`, `/api/invites/*` | Yes | Public link creation/revocation, collaborator invites/role changes, invite acceptance |
| Public Share | `/api/public/share/{token}*` | No | Anonymous read-only access to shared collection metadata and records |

## Security & Email Design Notes

- **Password Reset Tokens:** Raw recovery tokens are generated with cryptographic randomness and sent only in the recovery URL; only SHA-256 hashes are persisted in `PasswordResetTokens`. Issuing a new token or completing a reset invalidates prior tokens and revokes active refresh sessions.
- **Rate Limiting:** `/api/auth/login` and `/api/auth/register` enforce an IP fixed-window policy (`20` requests/minute); `/api/auth/forgot-password` and `/api/auth/reset-password` enforce a configurable stricter window (`5` requests/15 minutes by default).
- **Email Provider Extensibility:** Business logic depends exclusively on `IEmailService`. Additional providers (such as Brevo or Amazon SES) can be registered in `PersonalTracker.Infrastructure/DependencyInjection.cs` without modifying application services.

## Build & Publish

```bash
dotnet build -c Release
dotnet publish src/PersonalTracker.Api -c Release -o ./publish
```
