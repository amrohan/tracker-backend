namespace PersonalTracker.Api.Endpoints;

public static class SharingEndpoints
{
    public static void MapSharingEndpoints(this IEndpointRouteBuilder app)
    {
        // ─── Share Links (owner-only, requires auth) ──────────────────────────────
        var links = app.MapGroup("/api/collections/{collectionId:guid}/share-links")
            .WithTags("Sharing")
            .RequireAuthorization();

        links.MapGet("/", (Guid collectionId, IShareLinkService s, CancellationToken ct) =>
            s.ListAsync(collectionId, ct));

        links.MapPost("/", async (Guid collectionId, CreateShareLinkRequest request, IShareLinkService s, CancellationToken ct) =>
        {
            var dto = await s.CreateAsync(collectionId, request, ct);
            return Results.Created($"/api/collections/{collectionId}/share-links/{dto.Id}", dto);
        });

        links.MapPatch("/{linkId:guid}/revoke", (Guid collectionId, Guid linkId, IShareLinkService s, CancellationToken ct) =>
            s.RevokeAsync(linkId, ct));

        links.MapDelete("/{linkId:guid}", async (Guid collectionId, Guid linkId, IShareLinkService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(linkId, ct);
            return Results.NoContent();
        });

        var recordLinks = app.MapGroup("/api/records/{recordId:guid}/share-links")
            .WithTags("Sharing")
            .RequireAuthorization();

        recordLinks.MapGet("/", (Guid recordId, IShareLinkService s, CancellationToken ct) =>
            s.ListRecordLinksAsync(recordId, ct));

        recordLinks.MapPost("/", (
            Guid recordId,
            CreateRecordShareLinkRequest request,
            IShareLinkService s,
            CancellationToken ct) => s.CreateRecordLinkAsync(recordId, request, ct));

        recordLinks.MapDelete("/{linkId:guid}", async (
            Guid recordId,
            Guid linkId,
            IShareLinkService s,
            CancellationToken ct) =>
        {
            await s.DeleteRecordLinkAsync(recordId, linkId, ct);
            return Results.NoContent();
        });

        // ─── Public view (no auth) ────────────────────────────────────────────────
        var pub = app.MapGroup("/api/public").WithTags("Public");

        pub.MapGet("/share/{token}", (string token, IShareLinkService s, CancellationToken ct) =>
            s.GetPublicCollectionAsync(token, ct)).AllowAnonymous();

        pub.MapGet("/share/{token}/records", (
            string token, int? page, int? pageSize, IShareLinkService s, CancellationToken ct) =>
            s.GetPublicRecordsAsync(token, page ?? 1, pageSize ?? 50, ct)).AllowAnonymous();

        pub.MapGet("/record-share/{token}", (
            string token, IShareLinkService s, CancellationToken ct) =>
            s.GetSharedRecordAsync(token, isAuthenticated: false, ct)).AllowAnonymous();

        app.MapGet("/api/record-share/{token}", (
                string token, IShareLinkService s, CancellationToken ct) =>
                s.GetSharedRecordAsync(token, isAuthenticated: true, ct))
            .WithTags("Sharing")
            .RequireAuthorization();

        // ─── Collaborators (owner-only, requires auth) ────────────────────────────
        var collabs = app.MapGroup("/api/collections/{collectionId:guid}/collaborators")
            .WithTags("Sharing")
            .RequireAuthorization();

        collabs.MapGet("/", (Guid collectionId, ICollaboratorService s, CancellationToken ct) =>
            s.ListAsync(collectionId, ct));

        collabs.MapPost("/", async (Guid collectionId, InviteCollaboratorRequest request, ICollaboratorService s, CancellationToken ct) =>
        {
            var dto = await s.InviteAsync(collectionId, request, ct);
            return Results.Created($"/api/collections/{collectionId}/collaborators/{dto.Id}", dto);
        });

        collabs.MapPatch("/{collaboratorId:guid}/role", (
            Guid collectionId, Guid collaboratorId, RoleUpdateRequest request, ICollaboratorService s, CancellationToken ct) =>
            s.UpdateRoleAsync(collaboratorId, request.Role, ct));

        collabs.MapDelete("/{collaboratorId:guid}", async (
            Guid collectionId, Guid collaboratorId, ICollaboratorService s, CancellationToken ct) =>
        {
            await s.RemoveAsync(collaboratorId, ct);
            return Results.NoContent();
        });

        // Accept invite (the logged-in user clicks their invite link)
        app.MapPost("/api/invites/{inviteToken}/accept",
            (string inviteToken, ICollaboratorService s, CancellationToken ct) =>
                s.AcceptAsync(inviteToken, ct))
            .WithTags("Sharing")
            .RequireAuthorization();
    }
}

public sealed record RoleUpdateRequest(string Role);
