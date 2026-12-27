using Microsoft.Extensions.DependencyInjection;
using PersonalTracker.Application.Email;

namespace PersonalTracker.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // One handler per field type. To add a new type, add a handler here.
        services.AddSingleton<IFieldTypeHandler>(new TextFieldHandler(FieldType.Text, "Text", 500));
        services.AddSingleton<IFieldTypeHandler>(new TextFieldHandler(FieldType.LongText, "Long text", 20_000));
        services.AddSingleton<IFieldTypeHandler, RichTextFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, ChecklistFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, UrlFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, FormulaFieldHandler>();
        services.AddSingleton<IFieldTypeHandler>(new NumberFieldHandler(FieldType.Number, "Number", isCurrency: false));
        services.AddSingleton<IFieldTypeHandler>(new NumberFieldHandler(FieldType.Currency, "Currency",
            isCurrency: true));
        services.AddSingleton<IFieldTypeHandler, RatingFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, DateFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, DateTimeFieldHandler>();
        services.AddSingleton<IFieldTypeHandler, BooleanFieldHandler>();
        services.AddSingleton<IFieldTypeHandler>(new SelectFieldHandler(multiple: false));
        services.AddSingleton<IFieldTypeHandler>(new SelectFieldHandler(multiple: true));
        services.AddSingleton<IFieldTypeHandler>(new ReferenceFieldHandler(multiple: false));
        services.AddSingleton<IFieldTypeHandler>(new ReferenceFieldHandler(multiple: true));
        services.AddSingleton<IFieldTypeHandler>(new RelationComputedFieldHandler(isRollup: false));
        services.AddSingleton<IFieldTypeHandler>(new RelationComputedFieldHandler(isRollup: true));
        services.AddSingleton<IFieldTypeRegistry, FieldTypeRegistry>();

        services.AddScoped<FieldBuilder>();
        services.AddScoped<RelationFieldConfigValidator>();
        services.AddScoped<IReferenceResolver, ReferenceResolver>();
        services.AddScoped<IRecordValueValidator, RecordValueValidator>();
        services.AddScoped<IRelationFieldEvaluator, RelationFieldEvaluator>();
        services.AddScoped<IRecordQueryEngine, RecordQueryEngine>();

        services.AddSingleton<IPasswordResetEmailTemplate, PasswordResetEmailTemplate>();

        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IPasswordResetService, PasswordResetService>();
        services.AddScoped<ICollectionService, CollectionService>();
        services.AddScoped<IFieldService, FieldService>();
        services.AddScoped<ICoverService, CoverService>();
        services.AddScoped<IRecordService, RecordService>();
        services.AddScoped<IGlobalSearchService, GlobalSearchService>();
        services.AddScoped<IImportService, ImportService>();
        services.AddScoped<ISavedFilterService, SavedFilterService>();
        services.AddScoped<ISavedCollectionViewService, SavedCollectionViewService>();
        services.AddScoped<IShareLinkService, ShareLinkService>();
        services.AddScoped<ICollaboratorService, CollaboratorService>();
        return services;
    }
}