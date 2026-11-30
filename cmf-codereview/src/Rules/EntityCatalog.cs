namespace Cmf.Cli.Plugin.CodeReview.Rules;

/// <summary>Bulk-operation categories used to select conservative rule guidance.</summary>
public enum EntityBulkCategory
{
    /// <summary>Supports standard collection-operation guidance.</summary>
    Standard,

    /// <summary>Requires relation-specific creation guidance.</summary>
    Relation,

    /// <summary>Requires parent-scoped creation guidance.</summary>
    ChildScoped,

    /// <summary>Receives no bulk-operation recommendation.</summary>
    NoBulk
}

/// <summary>Repository entity types and compatibility exclusions used by entity-aware rules.</summary>
public sealed class EntityCatalog
{
    /// <summary>Supported platform types for the scalar Name recommendation.</summary>
    public static readonly IReadOnlySet<string> NativeNameWrapperTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Cmf.Navigo.BusinessObjects.Material", "Cmf.Navigo.BusinessObjects.Product", "Cmf.Navigo.BusinessObjects.Resource",
        "Cmf.Navigo.BusinessObjects.Abstractions.IMaterial", "Cmf.Navigo.BusinessObjects.Abstractions.IProduct",
        "Cmf.Navigo.BusinessObjects.Abstractions.IResource"
    };

    /// <summary>Types excluded from bulk-creation recommendations.</summary>
    public static readonly HashSet<string> CreateDisabled = new(StringComparer.Ordinal)
        { "MaterialDeviation", "RecipeBody", "RecipeInstance", "ScheduleScenarioMessage", "MaterialLineStep" };

    /// <summary>Types excluded from all bulk-operation recommendations.</summary>
    public static readonly HashSet<string> AllBulkDisabled = new(StringComparer.Ordinal) { "MaterialLineStep" };

    /// <summary>Reference names excluded from lazy-loading recommendations.</summary>
    public static readonly HashSet<string> NonLazyLoadedReferenceNames = new(StringComparer.Ordinal)
        { "EntityType", "EntityTypeProperty", "GenericTableProperty", "SmartTableProperty", "ScalarType" };

    /// <summary>Entity-shaped types whose direct construction is idiomatic, not a DirectEntityInstantiation smell.</summary>
    public static readonly HashSet<string> IdiomaticDirectInstantiationNames = new(StringComparer.Ordinal) { "QueryObject" };

    /// <summary>An empty catalog -- used when no entity assemblies could be resolved (entity-aware rules degrade to not firing / generic fix text).</summary>
    public static readonly EntityCatalog Empty = new(new Dictionary<string, EntityBulkCategory>(StringComparer.Ordinal));

    public IReadOnlyDictionary<string, EntityBulkCategory> Categories { get; }
    public IReadOnlySet<string> Names { get; }

    public EntityCatalog(IReadOnlyDictionary<string, EntityBulkCategory> categories)
    {
        Categories = categories;
        Names = categories.Keys.ToHashSet(StringComparer.Ordinal);
    }
}
