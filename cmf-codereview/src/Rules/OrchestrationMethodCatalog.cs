namespace Cmf.Cli.Plugin.CodeReview.Rules;

/// <summary>
/// Method-name mappings used by orchestration loop rules.
/// BulkSiblingBySingular supplies the suggested alternative; NoBulkMethodNames limits guidance
/// to reviewing iteration counts. Matching also requires an orchestration-shaped receiver name.
/// </summary>
public static class OrchestrationMethodCatalog
{
    /// <summary>Singular method -> its confirmed bulk sibling on the same orchestration interface.</summary>
    public static readonly IReadOnlyDictionary<string, string> BulkSiblingBySingular = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // IMaterialOrchestration -- command/write pairs
        ["ProcessDispensedMaterial"] = "ProcessDispensedMaterials",
        ["ChangeMaterialProduct"] = "ChangeMaterialsProduct",
        ["SpecialChangeMaterialProduct"] = "SpecialChangeMaterialsProduct",
        ["ChangeMaterialFlowAndStep"] = "ChangeMaterialsFlowAndStep",
        ["ChangeMaterialQuantity"] = "ChangeMaterialsQuantity",
        ["ChangeMaterialType"] = "ChangeMaterialsType",
        ["DispatchMaterial"] = "DispatchMaterials",
        ["TrackInMaterial"] = "TrackInMaterials",
        ["TrackOutMaterial"] = "TrackOutMaterials",
        ["AbortMaterialProcess"] = "AbortMaterialsProcess",
        ["UndispatchMaterial"] = "UndispatchMaterials",
        ["MoveMaterialToNextStep"] = "MoveMaterialsToNextStep",
        ["ComplexMoveMaterialToNextStep"] = "ComplexMoveMaterialsToNextStep",
        ["ComplexTrackInMaterial"] = "ComplexTrackInMaterials",
        ["ComplexTrackOutMaterial"] = "ComplexTrackOutMaterials",
        ["ComplexTrackOutAndMoveMaterialToNextStep"] = "ComplexTrackOutAndMoveMaterialsToNextStep",
        ["ComplexDispatchAndTrackInMaterial"] = "ComplexDispatchAndTrackInMaterials",
        ["ReworkMaterial"] = "ReworkMaterials",
        ["ComplexReworkMaterial"] = "ComplexReworkMaterials",
        ["SetOrUnSetMaterialDispatchable"] = "SetOrUnSetMaterialsDispatchable",
        ["PerformMaterialChecklistItem"] = "PerformMaterialChecklistItems",
        ["CreateMaterial"] = "CreateMaterials",
        ["TerminateMaterial"] = "TerminateMaterials",
        ["HoldMaterial"] = "HoldMaterials",
        ["ReleaseMaterial"] = "ReleaseMaterials",
        ["StoreMaterial"] = "StoreMaterials",
        ["RetrieveMaterial"] = "RetrieveMaterials",
        ["RecordMaterialLoss"] = "RecordMaterialsLoss",
        ["RecordMaterialBonus"] = "RecordMaterialsBonus",

        // IMaterialOrchestration -- read/query pairs (same per-call service cost, bulk read exists)
        ["LoadContainersForMaterial"] = "LoadContainersForMaterials",
        ["GetNextStepsForMaterialInFacility"] = "GetNextStepsForMaterialsInFacility",
        ["GetMaterialBasicInformation"] = "GetMaterialsBasicInformation",
        ["LoadMaterialTopMostMaterial"] = "LoadMaterialsTopMostMaterial",

        // IContainerOrchestration
        ["CreateContainer"] = "CreateContainers",
        ["StoreContainer"] = "StoreContainers",
        ["RetrieveContainer"] = "RetrieveContainers",

        // IResourceOrchestration
        ["CreateResource"] = "CreateResources",
        ["AdjustResourceState"] = "AdjustResourcesState",
        ["AttachConsumableToResource"] = "AttachConsumablesToResource",
        ["DetachConsumableFromResource"] = "DetachConsumablesFromResource",
    };

    /// <summary>Orchestration methods with confirmed per-call cost and confirmed NO bulk alternative on their interface.</summary>
    public static readonly HashSet<string> NoBulkMethodNames = new(StringComparer.Ordinal)
    {
        // IMaterialOrchestration
        "MoveMaterialToStep",
        "ComplexMoveMaterialToStep",
        "GradeMaterial",
        "UnterminateMaterial", // asymmetric: TerminateMaterial HAS a bulk sibling, Unterminate doesn't
        "UpdateMaterial",
        // IContainerOrchestration
        "TerminateContainer",
        "UnterminateContainer",
        "DockContainer",
        "UndockContainer",
        "EmptyContainer",
        "UpdateContainer",
        // IResourceOrchestration
        "CreateResourceJob",
        "UpdateResource",
        "TerminateResource",
        "UnterminateResource",
        // IProductOrchestration
        "BlockProduct",
        "UnblockProduct",
    };

    /// <summary>True when the receiver expression text looks like an orchestration proxy (_materialOrchestration, ContainerOrchestration, ...).</summary>
    public static bool IsOrchestrationReceiver(string? receiverText) =>
        receiverText?.Contains("rchestration", StringComparison.OrdinalIgnoreCase) == true;
}
