namespace PersonalTracker.Application.Abstractions;

public interface IAuthService
{
    Task<AuthResult> RegisterAsync(RegisterRequest request, string? ip, CancellationToken ct);
    Task<AuthResult> LoginAsync(LoginRequest request, string? ip, CancellationToken ct);
    Task<AuthResult> RefreshAsync(string? refreshToken, string? ip, CancellationToken ct);
    Task LogoutAsync(string? refreshToken, CancellationToken ct);
    Task<UserDto> GetCurrentUserAsync(CancellationToken ct);
}

public interface IPasswordResetService
{
    Task<MessageResponse> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct);
    Task<MessageResponse> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct);
}

public interface ICollectionService
{
    Task<IReadOnlyList<CollectionSummaryDto>> ListAsync(CancellationToken ct);
    Task<CollectionDetailDto> GetAsync(Guid id, CancellationToken ct);
    Task<CollectionDetailDto> CreateAsync(CreateCollectionRequest request, CancellationToken ct);
    Task<CollectionDetailDto> UpdateAsync(Guid id, UpdateCollectionRequest request, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

public interface IFieldService
{
    Task<FieldDto> AddAsync(Guid collectionId, FieldInput input, CancellationToken ct);
    Task<FieldDto> UpdateAsync(Guid fieldId, UpdateFieldRequest request, CancellationToken ct);
    Task DeleteAsync(Guid fieldId, CancellationToken ct);
    Task<IReadOnlyList<FieldDto>> ReorderAsync(Guid collectionId, ReorderFieldsRequest request, CancellationToken ct);
}

public interface ICoverService
{
    Task<CoverDto> SetAsync(Guid collectionId, CoverInput input, CancellationToken ct);
    Task<CoverDto> SetImageAsync(Guid collectionId, Stream content, long length, CancellationToken ct);
    Task<CoverImage> GetImageAsync(Guid collectionId, CancellationToken ct);
}

public interface IRecordService
{
    Task<RecordListResult> ListAsync(Guid collectionId, RecordQuery query, CancellationToken ct);
    Task<SummaryReportDto> SummarizeAsync(Guid collectionId, RecordQuery query, CancellationToken ct);
    Task<IReadOnlyList<LookupItem>> LookupAsync(Guid collectionId, string? search, int limit, CancellationToken ct);
    Task<CsvExport> ExportCsvAsync(Guid collectionId, RecordQuery query, CancellationToken ct);
    Task<RecordDetailResult> GetAsync(Guid id, CancellationToken ct);
    Task<RecordDetailResult> CreateAsync(Guid collectionId, SaveRecordRequest request, CancellationToken ct);
    Task<RecordDetailResult> UpdateAsync(Guid id, SaveRecordRequest request, CancellationToken ct);
    Task DeleteAsync(Guid id, bool force, CancellationToken ct);
}

public interface IGlobalSearchService
{
    Task<GlobalSearchResultDto> SearchAsync(string? query, CancellationToken ct);
}

/// <summary>Turns record ids into human readable labels using each target collection's title field.</summary>
public interface IReferenceResolver
{
    Task<Dictionary<Guid, RecordReferenceDto>> ResolveAsync(Guid userId, IEnumerable<Guid> ids, CancellationToken ct);
}

public interface IRecordValueValidator
{
    Task<Dictionary<string, object?>> ValidateAsync(
        Guid userId, IReadOnlyList<Field> fields,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyDictionary<string, JsonElement>? existing,
        IEnumerable<string> submittedKeys, CancellationToken ct,
        bool verifyReferences = true);
}
public interface ISavedFilterService
{
    Task<IReadOnlyList<SavedFilterDto>> ListAsync(Guid collectionId, CancellationToken ct);
    Task<SavedFilterDto> CreateAsync(Guid collectionId, SavedFilterRequest request, CancellationToken ct);
    Task<SavedFilterDto> UpdateAsync(Guid id, SavedFilterRequest request, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

public interface ISavedCollectionViewService
{
    Task<IReadOnlyList<SavedCollectionViewDto>> ListAsync(Guid collectionId, CancellationToken ct);
    Task<SavedCollectionViewDto> CreateAsync(Guid collectionId, SavedCollectionViewRequest request, CancellationToken ct);
    Task<SavedCollectionViewDto> UpdateAsync(Guid collectionId, Guid id, SavedCollectionViewRequest request, CancellationToken ct);
    Task DeleteAsync(Guid collectionId, Guid id, CancellationToken ct);
}

public interface IShareLinkService
{
    Task<IReadOnlyList<ShareLinkDto>> ListAsync(Guid collectionId, CancellationToken ct);
    Task<ShareLinkDto> CreateAsync(Guid collectionId, CreateShareLinkRequest request, CancellationToken ct);
    Task<ShareLinkDto> RevokeAsync(Guid linkId, CancellationToken ct);
    Task DeleteAsync(Guid linkId, CancellationToken ct);
    Task<IReadOnlyList<RecordShareLinkDto>> ListRecordLinksAsync(Guid recordId, CancellationToken ct);
    Task<RecordShareLinkDto> CreateRecordLinkAsync(
        Guid recordId, CreateRecordShareLinkRequest request, CancellationToken ct);
    Task DeleteRecordLinkAsync(Guid recordId, Guid linkId, CancellationToken ct);
    /// <summary>Resolves token → collection (public, no auth).</summary>
    Task<PublicCollectionDto> GetPublicCollectionAsync(string token, CancellationToken ct);
    Task<PublicRecordListDto> GetPublicRecordsAsync(string token, int page, int pageSize, CancellationToken ct);
    Task<PublicRecordShareDto> GetSharedRecordAsync(
        string token, bool isAuthenticated, CancellationToken ct);
}

public interface ICollaboratorService
{
    Task<IReadOnlyList<CollaboratorDto>> ListAsync(Guid collectionId, CancellationToken ct);
    Task<CollaboratorDto> InviteAsync(Guid collectionId, InviteCollaboratorRequest request, CancellationToken ct);
    Task RemoveAsync(Guid collaboratorId, CancellationToken ct);
    Task<CollaboratorDto> UpdateRoleAsync(Guid collaboratorId, string role, CancellationToken ct);
    /// <summary>Called by invitee when they click the invite link.</summary>
    Task<CollaboratorDto> AcceptAsync(string inviteToken, CancellationToken ct);
}
