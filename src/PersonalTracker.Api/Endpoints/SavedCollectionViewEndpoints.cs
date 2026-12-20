namespace PersonalTracker.Api.Endpoints;

public static class SavedCollectionViewEndpoints
{
    public static void MapSavedCollectionViewEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/collections/{collectionId:guid}/saved-views")
            .WithTags("SavedViews")
            .RequireAuthorization();

        group.MapGet("/", (Guid collectionId, ISavedCollectionViewService service, CancellationToken ct) =>
            service.ListAsync(collectionId, ct));

        group.MapPost("/", async (
            Guid collectionId, SavedCollectionViewRequest request, ISavedCollectionViewService service,
            CancellationToken ct) =>
        {
            var created = await service.CreateAsync(collectionId, request, ct);
            return Results.Created($"/api/collections/{collectionId}/saved-views/{created.Id}", created);
        });

        group.MapPut("/{id:guid}", (
            Guid collectionId, Guid id, SavedCollectionViewRequest request, ISavedCollectionViewService service,
            CancellationToken ct) => service.UpdateAsync(collectionId, id, request, ct));

        group.MapDelete("/{id:guid}", async (
            Guid collectionId, Guid id, ISavedCollectionViewService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(collectionId, id, ct);
            return Results.NoContent();
        });
    }
}
