using System.Globalization;
using System.Text;
using BepInEx.Logging;
using DigitalSun.Castle;
using DigitalSun.Castle.FSMBehaviours;
using DigitalSun.Castle.UI;
using HarmonyLib;
using UnityEngine;
using BlueprintPlacement = DigitalSun.Castle.BlueprintController._StartInstanceBluePrintAtFlow_d__95;
using BrushPlacement = DigitalSun.Castle.ConstructionManager._PlanSelectedPieceWithDelay_d__121;
using DeployState = DigitalSun.Castle.FSMBehaviours.HumanUnitFSMMind._TryDeployState_d__101;
using DeployerList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.PlayerDeployerComponent>;
using SelectableList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.ISelectable>;
using WorldEntityList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.WorldEntity>;
using OrderResultList = Il2CppSystem.Collections.Generic.List<DigitalSun.Castle.OrderResult>;

namespace CataclismoMP;

internal static partial class SkirmishOrders
{
    private const int MaxPendingBuilds = 256;
    private const int BuildsPerTick = 8;
    private static readonly Dictionary<int, string> receipts = new();
    private static readonly Queue<(int Id, string Type, Vector3 Position, Rotation Rotation, bool Improved)> pendingBuilds = new();
    private static ManualLogSource log;
    private static SteamLobby connection;
    private static string match;
    private static bool guest;
    private static bool controlsReady;
    private static int request;
    private static int highestRequest;
    private static string publishedStockpile;
    private static float nextStockpile;
    private static string pendingOutcome;
    private static float nextOutcomeSend;

    internal static void Install(Harmony harmony, ManualLogSource logger, bool trace)
    {
        log = logger;
        UnitAnimation.Install(harmony, logger, trace);
        Patch(typeof(RTSManager), nameof(RTSManager.MoveTo),
            [typeof(SelectableList), typeof(Vector3), typeof(bool)], typeof(void), nameof(CaptureMove));
        Patch(typeof(RTSManager), nameof(RTSManager.InteractWith),
            [typeof(SelectableList), typeof(ISelectable), typeof(InteractablesHandler), typeof(bool), typeof(bool), typeof(Vector3)],
            typeof(OrderResultList), nameof(CaptureRightClickAttack));
        Patch(typeof(RTSManager), nameof(RTSManager.TryToInteractWith),
            [typeof(SelectableList), typeof(InteractablesHandler), typeof(bool), typeof(CommandType), typeof(Vector3)],
            typeof(bool), nameof(CaptureAttackCapability));
        Patch(typeof(HumanUnitFSMMind), nameof(HumanUnitFSMMind.ReceiveInteractionOrder),
            [typeof(InteractablesHandler), typeof(Vector3), typeof(bool), typeof(CommandType)], typeof(OrderResult),
            after: nameof(TraceAttackOrder));
        Patch(typeof(RTSManager), nameof(RTSManager.StopCommandWorldEntities),
            [typeof(WorldEntityList)], typeof(void), nameof(CaptureStop));
        Patch(typeof(UnitEntity), nameof(UnitEntity.Dismiss),
            [], typeof(void), nameof(CaptureDismiss));
        foreach (var type in new[] { typeof(TheGirlShieldSkillLogic), typeof(TheGirlImpactSkillLogic),
            typeof(TheGirlSummonSkillLogic), typeof(CoreImpactsSkillLogic), typeof(CoreTeleportSkillLogic) })
            Patch(type, nameof(SkillLogic.Confirm), [], typeof(bool), nameof(CaptureAbility));
        Patch(typeof(DirectTwoStepsSkillLogic), nameof(DirectTwoStepsSkillLogic.TryGetTargetedVoxelAndCollider),
            [typeof(Vector3Int).MakeByRefType(), typeof(Collider).MakeByRefType()], typeof(bool), nameof(UseAbilityTarget));
        foreach (var type in new[] { typeof(TheGirlShieldSkillLogic._DoShieldAtCoroutine_d__18),
            typeof(TheGirlImpactSkillLogic._DoImpactsAtCoroutine_d__12), typeof(TheGirlSummonSkillLogic._DoSummonAtCoroutine_d__22),
            typeof(CoreTeleportSkillLogic._DoTeleportAtCoroutine_d__23) })
            Patch(type, "MoveNext", [], typeof(bool), nameof(HostCombatOnly));
        Patch(typeof(CoreTeleportSkillLogic._ApplyTeleport_d__24), "MoveNext",
            [], typeof(bool), nameof(BeginTeleportApplication), nameof(EndTeleportApplication));
        Patch(typeof(GameStateManager), nameof(GameStateManager.ChangeGameState),
            [typeof(GameState)], typeof(void), nameof(AllowTeleportUi));
        Patch(typeof(CursorGizmosController), nameof(CursorGizmosController.ShowDiscGizmo),
            [typeof(Il2CppSystem.Collections.Generic.Dictionary<string, Il2CppSystem.Object>)], typeof(void), nameof(AllowTeleportUi));
        Patch(typeof(CursorGizmosController), nameof(CursorGizmosController.HideDiscGizmo),
            [], typeof(void), nameof(AllowTeleportUi));
        Patch(typeof(ImpactsSkillAttack), nameof(ImpactsSkillAttack.DoDamage), [], typeof(void), nameof(HostCombatOnly));
        Patch(typeof(HumanUnitFSMMind), nameof(HumanUnitFSMMind.CanUseAutomaticSkill), [], typeof(bool), nameof(HostCombatOnly));
        foreach (var type in new[] { typeof(SkillLogic), typeof(CoreTeleportSkillLogic) })
            Patch(type, nameof(SkillLogic.CanUseSkill), [], typeof(bool), nameof(UseHostAbilityAvailability));
        Patch(typeof(SkillLogic), nameof(SkillLogic.IsValidEntityState),
            [], typeof(bool), nameof(UseHostAutomaticSkillState));
        Patch(typeof(SkillLogic), nameof(SkillLogic.GetRemainingCooldownSeconds),
            [], typeof(float), nameof(UseHostAbilityCooldown));
        Patch(typeof(SkillLogic), nameof(SkillLogic.GetSkillCooldown),
            [], typeof(float), nameof(UseHostAbilityTotalCooldown));
        var availabilityConditions = typeof(Il2CppSystem.Collections.Generic.List<AvailabilityCondition>).MakeByRefType();
        Patch(typeof(ImprovementAvailabilityManager), nameof(ImprovementAvailabilityManager.IsAvailable),
            [typeof(EntityType), availabilityConditions], typeof(bool), nameof(AllowCheatBuilding));
        Patch(typeof(ImprovementAvailabilityManager), nameof(ImprovementAvailabilityManager.IsAvailable),
            [typeof(RecipeType), availabilityConditions], typeof(bool), nameof(AllowCheatRecipe));
        Patch(typeof(ImprovementAvailabilityManager), nameof(ImprovementAvailabilityManager.IsVisible),
            [typeof(RecipeType)], typeof(bool), nameof(ShowCheatRecipe));
        Patch(typeof(ImprovementAvailabilityTree), nameof(ImprovementAvailabilityTree.IsCurrentlyVisible),
            [typeof(RecipeType)], typeof(bool), nameof(ShowCheatRecipe));
        Patch(typeof(LevelManager), nameof(LevelManager.IsPieceForbidden),
            [typeof(EntityType), typeof(bool)], typeof(bool), nameof(AllowCheatPiece));
        Patch(typeof(PieceSelectionSlot), nameof(PieceSelectionSlot.InitializeButtonStateAndVisuals),
            [], typeof(void), after: nameof(RefreshUnlockedCheatSlot));
        Patch(typeof(PieceSelectionSlot), nameof(PieceSelectionSlot.RefreshProsperityLockedTag),
            [], typeof(void), nameof(PresentProsperityLockTag));
        Patch(typeof(SkillLogic), nameof(SkillLogic.RefreshCurrentSkillLevel),
            [], typeof(void), nameof(RememberCheatBranch), after: nameof(RestoreCheatRank));
        Patch(typeof(GameplayInputController), nameof(GameplayInputController.Update),
            [], typeof(void), nameof(AllowGameplayInputOutsideCoopHud));
        Patch(typeof(PieceRobustness), nameof(PieceRobustness.PerformPieceRobustnessUpdate),
            [], typeof(void), nameof(AllowLocalWallState));
        Patch(typeof(PieceRobustness), nameof(PieceRobustness.ApplyRobustnessHealthModification),
            [], typeof(void), nameof(AllowLocalWallState));
        Patch(typeof(PieceRobustness), nameof(PieceRobustness.GetCurrentBuiltRobustnessStep),
            [], typeof(short), nameof(UseHostWallStep));
        Patch(typeof(GloryLevelController), nameof(GloryLevelController.TryBuyNextGloryResearch),
            [], typeof(bool), nameof(CaptureProsperityPurchase));
        Patch(typeof(TechnologyManager), nameof(TechnologyManager.ApplyTechnology),
            [typeof(TechType)], typeof(bool), after: nameof(RecordHostTechnology));
        Patch(typeof(GlobalAchievementsManager), nameof(GlobalAchievementsManager.OnGloryLevelChanged),
            [typeof(int), typeof(int)], typeof(void), nameof(AllowProsperityAchievement));
        Patch(typeof(DeployManager), nameof(DeployManager.DoGroupDeploy),
            [typeof(SelectableList), typeof(Vector3Int), typeof(bool)], typeof(void), nameof(CaptureGridMove));
        Patch(typeof(PlayerDeployerComponent), nameof(PlayerDeployerComponent.ReceiveDeployCommand),
            [typeof(Vector3Int), typeof(bool), typeof(bool)], typeof(void), nameof(AllowNativeDeployCommand));
        Patch(typeof(DeployManager), nameof(DeployManager.ConfirmSingleDeployPosition),
            [typeof(Vector3Int)], typeof(bool), nameof(BeginDeploymentInput), nameof(EndDeploymentInput));
        Patch(typeof(DeployManager), nameof(DeployManager.ConfirmDeployersBrush),
            [typeof(bool)], typeof(void), nameof(BeginDeploymentInput), nameof(EndDeploymentInput));
        Patch(typeof(DeployTwoStepsCapabilityLogic), nameof(DeployTwoStepsCapabilityLogic.Confirm),
            [typeof(Vector3), typeof(Collider)], typeof(bool), nameof(BeginDeploymentInput), nameof(EndDeploymentInput));
        Patch(typeof(UndeployCapabilityLogic), nameof(UndeployCapabilityLogic.StartLogic),
            [], typeof(void), nameof(BeginDeploymentInput), nameof(EndDeploymentInput));
        Patch(typeof(UndeployCapabilityLogic), nameof(UndeployCapabilityLogic.IsAvailable),
            [], typeof(bool), nameof(BeginDeploymentInput), nameof(EndDeploymentInput));
        Patch(typeof(PlayerDeployerComponent), nameof(PlayerDeployerComponent.StartUndeploy),
            [typeof(bool)], typeof(void), nameof(CaptureUndeploy));
        Patch(typeof(PlayerDeployerComponent), nameof(PlayerDeployerComponent.IsRelevantHoverNow),
            [], typeof(bool), nameof(UseHostDeploymentState));
        Patch(typeof(DeployState), "MoveNext", [], typeof(bool), nameof(BeginGridDeployCheck), nameof(EndGridDeployCheck));
        Patch(typeof(GroupDeployerController), nameof(GroupDeployerController.StartDeployBehaviour),
            [typeof(DeployerList), typeof(Vector3), typeof(bool), typeof(bool), typeof(bool)], typeof(void), nameof(AllowNativeGroupRetry));
        Patch(typeof(PlayerDeployerComponent), nameof(PlayerDeployerComponent.FinishDeploy),
            [], typeof(void), after: nameof(GridMoveArrived));
        Patch(typeof(PlayerDeployerComponent), nameof(PlayerDeployerComponent.OnDeployCommandInterrupted),
            [typeof(bool), typeof(bool)], typeof(void), nameof(GridMoveInterrupted));
        Patch(typeof(ConstructionManager), nameof(ConstructionManager.PlanSelectedPiece),
            [typeof(Vector3), typeof(Rotation), typeof(bool), typeof(bool), typeof(bool), typeof(int)],
            typeof(bool), nameof(CaptureBuild));
        Patch(typeof(BrushPlacement), "MoveNext", [], typeof(bool), nameof(CaptureBrush));
        Patch(typeof(BlueprintPlacement), "MoveNext", [], typeof(bool), nameof(BeginBlueprintStep), nameof(EndBlueprintStep));
        Patch(typeof(EntityInstancingManager), nameof(EntityInstancingManager.CreateNewDiscreteEntity),
            [typeof(EntityType), typeof(Vector3), typeof(Rotation), typeof(bool), typeof(Faction), typeof(DiscreteEntity).MakeByRefType()],
            typeof(bool), nameof(CaptureBlueprintPiece));
        Patch(typeof(GlobalRepairButtonController), nameof(GlobalRepairButtonController.GlobalRepairEvent),
            [], typeof(void), nameof(CaptureRepairAll));
        Patch(typeof(StructureRebuildingController), nameof(StructureRebuildingController.OnGameDayNightChanged),
            [typeof(DayNightPhase)], typeof(void), nameof(HostSimulationOnly), after: nameof(HostRebuildPhaseChanged));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.AddProduction),
            [typeof(RecipeType)], typeof(void), nameof(CaptureProduction));
        Patch(typeof(PlayerEntityInputHandler), "RtsInteraction",
            [typeof(Vector2), typeof(bool), typeof(bool)], typeof(void), nameof(BeginRallyInput), nameof(EndRallyInput));
        Patch(typeof(MoveProductionSpawnDestinationTwoStepsCapabilityLogic), nameof(MoveProductionSpawnDestinationTwoStepsCapabilityLogic.Confirm),
            [typeof(Vector3), typeof(Collider)], typeof(bool), nameof(BeginRallyInput), nameof(EndRallyInput));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.SetSpawnDestination),
            [typeof(Vector3)], typeof(void), nameof(CaptureRallyDestination));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.SetSpawnInteractor),
            [typeof(Collider)], typeof(void), nameof(CaptureRallyInteractor));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.ResetSpawnDestination),
            [], typeof(void), nameof(CaptureRallyReset));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.CompleteRecipe),
            [typeof(ProductionRecipe)], typeof(void), nameof(AllowNativeProduction));
        foreach (var method in new[] { nameof(ProductionComponent.Update), nameof(ProductionComponent.FinishFirstEntityProduction),
            nameof(ProductionComponent.CancelAllProduction) })
            Patch(typeof(ProductionComponent), method, [], typeof(void), nameof(AllowNativeProduction));
        Patch(typeof(ProductionComponent), nameof(ProductionComponent.CancelProduction),
            [typeof(int)], typeof(bool), nameof(CaptureProductionCancellation));
        Patch(typeof(ConstructionManager), nameof(ConstructionManager.DeplanizePlannedPiece),
            [typeof(AutomaticBuildableComponent)], typeof(void), nameof(CaptureRecycle));
        Patch(typeof(ConstructionManager), nameof(ConstructionManager.ForceDeplanizePiece),
            [typeof(AutomaticBuildableComponent)], typeof(void), nameof(CaptureRecycle));
        foreach (var method in new[] { nameof(AutomaticBuildableComponent.DeplanizePiece), nameof(AutomaticBuildableComponent.StartInstantDismantle),
            nameof(AutomaticBuildableComponent.RecoverAllBuiltPieceResources), nameof(AutomaticBuildableComponent.RecoverDismantleBuiltPieceResources) })
            Patch(typeof(AutomaticBuildableComponent), method, [], typeof(void), nameof(AllowNativeRecycle));
        Patch(typeof(AutomaticBuildableComponent), nameof(AutomaticBuildableComponent.DoDismantle),
            [typeof(long)], typeof(void), nameof(AllowNativeRecycle));
        Patch(typeof(StructureRebuildInputHandler), nameof(StructureRebuildInputHandler.EndStructureRebuildAreaSelection),
            [typeof(Vector2), typeof(bool), typeof(bool)], typeof(void), nameof(CaptureRebuild));
        Patch(typeof(StructureRebuildingController), nameof(StructureRebuildingController.OnEntityDeathTriggered),
            [typeof(WorldEntity)], typeof(void), nameof(HostSimulationOnly));
        Patch(typeof(StructureRebuildingController), nameof(StructureRebuildingController.OnEntityDeathTriggered),
            [typeof(WorldEntity), typeof(AttackInfo)], typeof(void), nameof(HostSimulationOnly));
        Patch(typeof(StructureRebuildingController), nameof(StructureRebuildingController._InstantiateSelectedPieces_b__52_0),
            [], typeof(void), after: nameof(CleanupRebuildPreview));
        Patch(typeof(WorldEntity), nameof(WorldEntity.Damage), [typeof(AttackInfo)], typeof(float), nameof(HostSimulationOnly));
        Patch(typeof(DiscreteEntity), nameof(DiscreteEntity.Damage), [typeof(AttackInfo)], typeof(float), nameof(HostSimulationOnly));
        Patch(typeof(UnitEntity), nameof(UnitEntity.Damage), [typeof(AttackInfo)], typeof(float), nameof(HostCombatOnly));
        Patch(typeof(AttackableComponent), nameof(AttackableComponent.ReceiveDamage),
            [typeof(AttackerComponent), typeof(AttackInfo)], typeof(void), nameof(BeginStructureHit), after: nameof(EndStructureHit));
        foreach (var method in new[] { nameof(EnemyEntityMind.StartWaveBehaviour), nameof(EnemyEntityMind.StartWanderBehaviour), nameof(EnemyEntityMind.ResumeBehaviour) })
            Patch(typeof(EnemyEntityMind), method, [], typeof(void), nameof(HostCombatOnly));
        Patch(typeof(GiantEnemyEntityMind), nameof(GiantEnemyEntityMind.StartWaveBehaviour), [], typeof(void), nameof(HostCombatOnly));
        Patch(typeof(MeleeEnemyEntityMind), nameof(MeleeEnemyEntityMind.RotateTowardsAttackTarget), [], typeof(void), nameof(HostCombatOnly));
        // Melee initialization starts this iterator directly, even when movement and resume are gated.
        Patch(typeof(MeleeEnemyEntityMind._TickLoop_d__19), nameof(MeleeEnemyEntityMind._TickLoop_d__19.MoveNext),
            [], typeof(bool), nameof(AllowMeleeTick));

        foreach (var type in new[] { typeof(WorldEntity), typeof(DiscreteEntity), typeof(UnitEntity) })
        {
            Patch(type, nameof(WorldEntity.Kill), [typeof(bool), typeof(bool), typeof(AttackInfo)], typeof(void), nameof(AllowReplicaDestruction));
            Patch(type, nameof(WorldEntity.DestroyWorldEntity), [], typeof(void), nameof(AllowReplicaDestruction));
        }
        Patch(typeof(WorldEntity), nameof(WorldEntity.GravityKill), [typeof(bool)], typeof(void), nameof(AllowReplicaDestruction));
        Patch(typeof(WorldEntity), nameof(WorldEntity.SetCurrentHealth), [typeof(float)], typeof(void), nameof(AllowReplicaHealthWrite));
        Patch(typeof(WorldEntity), nameof(WorldEntity.AddHealth), [typeof(float)], typeof(float), nameof(AllowReplicaHealthWrite));
        foreach (var method in new[] { nameof(BaseStressPiece.TriggerStressDeath), nameof(BaseStressPiece.TriggerStressDismantling), nameof(BaseStressPiece.TriggerStressDeprecate) })
            Patch(typeof(BaseStressPiece), method, [typeof(AutomaticBuildableComponent)], typeof(void), nameof(AllowStressTransition));
        foreach (var method in new[] { nameof(BaseStressPiece.TriggerStressResurrect), nameof(BaseStressPiece.OnStressDeath), nameof(BaseStressPiece.OnStressDismantle), nameof(BaseStressPiece.OnStressDeprecate) })
            Patch(typeof(BaseStressPiece), method, [], typeof(void), nameof(AllowStressTransition));
        Patch(typeof(AutomaticBuildableComponent), nameof(AutomaticBuildableComponent.CheckConstructionStateCoroutines),
            [], typeof(void), nameof(AllowConstructionCoroutines));
        foreach (var type in new[] { typeof(SupplyChainPawnsIncreaseCapabilityLogic), typeof(SupplyChainPawnsDecreaseCapabilityLogic) })
            Patch(type, nameof(SupplyChainPawnsCapabilityLogic.TryModifyPawnsAmount),
                [typeof(SupplyChainResourceGathererComponent)], typeof(bool), nameof(CaptureWorkerAssignment));
        Patch(typeof(AssignPawnsQuestController), "OnExtraPawnsAmountModified",
            [typeof(SupplyChainResourceGathererComponent), typeof(int)], typeof(void), nameof(AllowNativeProduction));
        Patch(typeof(SupplyChainResourceGathererComponent), nameof(SupplyChainResourceGathererComponent.CreateGathererPawn),
            [typeof(bool)], typeof(void), nameof(AllowNativeProduction));
        Patch(typeof(SupplyChainResourceGathererComponent), nameof(SupplyChainResourceGathererComponent.TrySendSupplyChainPawn),
            [], typeof(bool), nameof(AllowNativeProduction));
        Patch(typeof(SupplyChainResourceGathererComponent), nameof(SupplyChainResourceGathererComponent.SpawnReturningPawn),
            [typeof(Vector3)], typeof(bool), nameof(AllowNativeProduction));
        foreach (var method in new[] { nameof(SupplyChainResourceGathererComponent.RestoreSavedTravellingPawns),
            nameof(SupplyChainResourceGathererComponent.ConsumeExtraPawnsCaps), nameof(SupplyChainResourceGathererComponent.RefundExtraPawnsCaps) })
            Patch(typeof(SupplyChainResourceGathererComponent), method, [], typeof(void), nameof(AllowNativeProduction));
        Patch(typeof(EconomyManager), nameof(EconomyManager.Spend), [typeof(ResourceType), typeof(float)],
            typeof(float), nameof(SpendForConstruction));
        Patch(typeof(SkirmishScenarioVictoryHandler), "TriggerDefeat", [], typeof(void), nameof(HostDefeat));
        Patch(typeof(SkirmishScenarioVictoryHandler), "TriggerVictory", [], typeof(void), nameof(HostVictory));
        log.LogInfo("Co-op guest combat and structure authority hooks ready.");

        void Patch(Type type, string name, Type[] args, Type returns, string before = null, string finalizer = null, string after = null)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            if (method == null || method.IsStatic || method.ReturnType != returns)
                throw new MissingMethodException(type.FullName, name);
            harmony.Patch(method, before == null ? null : new HarmonyMethod(typeof(SkirmishOrders), before),
                postfix: after == null ? null : new HarmonyMethod(typeof(SkirmishOrders), after),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(SkirmishOrders), finalizer));
        }
    }

    internal static void Begin(string id, SteamLobby lobby, bool isGuest, bool awaitSnapshot = false)
    {
        if (match == id)
            return;
        match = id;
        guest = isGuest;
        connection = lobby;
        controlsReady = !guest && !awaitSnapshot;
        SkirmishWorld.Begin(id, lobby, isGuest, log);
        if (!controlsReady)
            return;
        SyncHostWorld();
        connection.Send($"match live {match}");
    }

    private static bool CanOrder => controlsReady && (!guest || GuestProgressionReady) && connection is { HasCompatiblePeer: true };

    internal static void End()
    {
        match = null;
        controlsReady = false;
        guest = false;
        request = highestRequest = 0;
        pendingBuilds.Clear();
        pendingBlueprintReceipts.Clear();
        pendingRecycleCancellations.Clear();
        ResetRebuilding();
        ResetRallyInput();
        ResetUpgradeSync();
        publishedStockpile = null;
        pendingOutcome = null;
        HostMatchEnded = false;
        nextOutcomeSend = 0f;
        nextStockpile = 0f;
        reportedGuestMeleeTick = false;
        receipts.Clear();
        guestTeleports.Clear();
        ClearHostCheats();
        SkirmishWorld.End();
    }

    private static bool HostSimulationOnly() => !SkirmishSync.IsGuestPlaying;

    private static bool AllowConstructionCoroutines(AutomaticBuildableComponent __instance) =>
        !SkirmishSync.IsGuestPlaying || (!SkirmishWorld.PresentingConstruction && !SkirmishWorld.IsReplica(__instance._myDiscreteEntity));

    private static bool SpendForConstruction(ResourceType __0, float __1, ref float __result)
    {
        if (!SkirmishWorld.PresentingConstruction)
            return true;
        // The authoritative stockpile already includes the cost of the replica.
        if (GameHooks.TraceGameplay && __1 != 0f)
            log.LogInfo(FormattableString.Invariant($"Co-op guest skipped replica spend {__0.name} {__1:R}."));
        __result = __1;
        return false;
    }

    private static void HostDefeat() => CloseHostOrders("defeat");

    private static void HostVictory() => CloseHostOrders("victory");

    private static void CloseHostOrders(string outcome)
    {
        if (guest || match == null)
            return;
        HostMatchEnded = true;
        connection.ExpectGuestDiagnostics(match);
        connection.ListLiveSkirmish(false);
        SkirmishObjective.Publish(connection, match, force: true);
        controlsReady = false;
        pendingOutcome = outcome;
        while (pendingBuilds.TryDequeue(out var pending))
            Record(pending.Id, false);
    }

    private static bool CaptureMove(SelectableList __0, Vector3 __1, bool __2)
    {
        if (!SkirmishSync.IsGuestPlaying)
        {
            SkirmishWorld.ClearUnitOrderTracking(__0);
            return true;
        }
        if (CanOrder && __0?.Count == 1 && SkirmishWorld.TryGetPlayerUnit(__0[0]?.TryCast<WorldEntity>(), out var id))
            SendRequest("move", id, __1);
        else if (CanOrder && __0?.Count > 1)
            SendGroupMove(__0, __1, __2);
        else
            connection?.SetStatus("Select shared units to move.");
        return false;
    }

    private static bool CaptureBuild(ConstructionManager __instance, Vector3 __0, Rotation __1,
        bool __2, bool __3, bool __4, ref bool __result)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        var data = __instance.SelectedPieceData;
        if (CanOrder && !__2 && !__3 && !__4
            && __instance.SelectedEntityType?.TryCast<DiscreteEntityType>() is { } type
            && !data.IsReinforcement)
            SendRequest("build", (int)__1, __0, type.name, data.IsImproved);
        else
            connection?.SetStatus("Guest construction requires a buildable catalog piece.");
        __result = false;
        return false;
    }

    private static bool CaptureBrush(BrushPlacement __instance, ref bool __result)
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        __result = false;
        if (__instance.__1__state != 0)
            return false;
        __instance.__1__state = -1;

        var manager = __instance.__4__this;
        var positions = __instance.positions;
        var rotations = __instance.rotations;
        if (manager == null || positions == null || rotations == null || positions.Count != rotations.Count)
            return false;
        var type = manager.SelectedEntityType;
        var allowed = CanOrder && type?.TryCast<DiscreteEntityType>() != null
            && !manager.SelectedPieceData.IsImproved && !manager.SelectedPieceData.IsReinforcement;
        var input = manager.constructionInputHandler;
        var count = positions.Count;
        var sent = 0;
        for (var i = 0; i < count; ++i)
        {
            var position = positions[i];
            if (allowed)
            {
                allowed = SendRequest("build", (int)rotations[i], position, type.name);
                if (allowed)
                    ++sent;
            }
            if (type != null)
                input?.RemovePiecePreview(type, position);
        }
        if (sent > 0)
            connection.SetStatus($"Guest brush sent {sent} of {count} placements. Waiting for host.");
        else if (count > 0)
            connection?.SetStatus("Guest brush could not send any standard placements.");
        return false;
    }

    private static bool SendRequest(string action, int argument, Vector3 position, string type = null, bool improved = false)
    {
        var arguments = FormattableString.Invariant($" {argument} {position.x:R} {position.y:R} {position.z:R}");
        if (type != null)
            arguments += " " + type;
        if (improved)
            arguments += " master";
        return SendRequest(action, arguments);
    }

    private static bool SendRequest(string action, string arguments = "")
    {
        var next = request + 1;
        var message = FormattableString.Invariant($"match {action} {match} {next}{arguments}");
        if (connection.Send(message))
        {
            request = next;
            connection.SetStatus($"Guest {action} {next} sent. Waiting for host.");
            return true;
        }
        connection.SetStatus($"Steam could not send guest {action} {next}.");
        return false;
    }

    internal static void Receive(string[] parts)
    {
        if (match == null)
            return;
        if (guest)
        {
            if (parts[1] == "live" && parts.Length == 3)
                EnableGuestOrders("Shared Skirmish ready. Select one unit to move.");
            else if (parts[1] == "receipt" && parts.Length is 5 or 6 && Integer(parts[3], out var sequence)
                && parts[4] is "accepted" or "rejected"
                && (parts.Length == 5 || (parts[4] == "rejected" && parts[5] == TileUnavailable)))
            {
                pendingBlueprintReceipts.Remove(sequence);
                connection.SetStatus(parts.Length == 6 ? "Requested tile unavailable." : $"Guest order {sequence} {parts[4]} by host.");
            }
            else if (parts[1] == "stock" && parts.Length % 2 == 1)
                ApplyStockpile(parts);
            else if (parts[1] is "researching" or "tech-done" or "prosperity" or "capacity")
                ReceiveUpgradeState(parts);
            else if (parts[1] == "cheat-unlock")
                ReceiveCheatUnlocks(parts);
            else if (parts[1] == "grid-result")
                ReceiveGridResult(parts);
            else if (parts[1] is "rebuild-add" or "rebuild-remove" or "rebuild-ready")
                ReceiveRebuildSite(parts);
            else if (parts[1] == "outcome" && parts.Length == 4 && parts[3] is "victory" or "defeat")
            {
                controlsReady = false;
                connection.SetStatus(parts[3] == "defeat" ? "Host lost the Skirmish." : "Host won the Skirmish.");
                connection.Send($"match outcome-ok {match} {parts[3]}");
                connection.FinishGuestDiagnostics(match);
            }
            else
                SkirmishWorld.Receive(parts);
            return;
        }

        if (parts[1] == "removed")
        {
            SkirmishWorld.AcknowledgeRemovals(parts);
            return;
        }
        if (parts[1] == "outcome-ok" && parts.Length == 4 && pendingOutcome == parts[3])
        {
            log.LogInfo($"Co-op guest confirmed host {pendingOutcome}.");
            pendingOutcome = null;
            return;
        }

        if (parts[1] == "repair")
        {
            if (parts.Length == 4 && AcceptRequest(parts[3], out var repairId))
                Record(repairId, ExecuteRepairAll(repairId));
            return;
        }
        if (parts[1] == "recycle")
        {
            if (parts.Length == 5 && Integer(parts[4], out var piece) && piece >= 0
                && AcceptRequest(parts[3], out var recycleId))
                Record(recycleId, ExecuteRecycle(recycleId, piece));
            return;
        }
        if (parts[1] is "recruit" or "upgrade")
        {
            if (parts.Length == 6 && Integer(parts[4], out var producer) && producer >= 0 && parts[5].Length is > 0 and <= 256
                && AcceptRequest(parts[3], out var orderId))
                Record(orderId, ExecuteProduction(orderId, producer, Uri.UnescapeDataString(parts[5]), parts[1]));
            return;
        }
        if (parts[1] == "workers")
        {
            if (parts.Length == 6 && Integer(parts[4], out var gatherer) && gatherer >= 0
                && parts[5] is "add" or "remove" && AcceptRequest(parts[3], out var workerOrder))
                Record(workerOrder, ExecuteWorkerAssignment(workerOrder, gatherer, parts[5] == "add"));
            return;
        }
        if (parts[1] == "buy-prosperity")
        {
            if (parts.Length == 5 && Integer(parts[4], out var tier) && tier > 0 && AcceptRequest(parts[3], out var orderId))
                Record(orderId, ExecuteProsperityPurchase(orderId, tier));
            return;
        }
        if (parts[1] == "stop")
        {
            if (parts.Length == 5 && Integer(parts[4], out var unit) && unit >= 0
                && AcceptRequest(parts[3], out var stopId))
                Record(stopId, ExecuteStop(stopId, unit));
            return;
        }
        if (parts[1] == "dismiss")
        {
            ReceiveDismiss(parts);
            return;
        }
        if (parts[1] == "ability")
        {
            ReceiveAbilityOrder(parts);
            return;
        }
        if (parts[1] == "attack")
        {
            ReceiveAttack(parts);
            return;
        }
        if (parts[1] == "grid-move")
        {
            ReceiveGridMove(parts);
            return;
        }
        if (parts[1] is "deploy" or "undeploy")
        {
            ReceiveDeploymentOrder(parts);
            return;
        }
        if (parts[1] == "rebuild")
        {
            if (parts.Length == 10 && TryPosition(parts, out var start, start: 4)
                && TryPosition(parts, out var end, start: 7) && AcceptRequest(parts[3], out var rebuildId))
                Record(rebuildId, ExecuteRebuild(rebuildId, start, end));
            return;
        }
        if (parts[1] == "group-move")
        {
            ReceiveGroupMove(parts);
            return;
        }
        if (parts[1] == "rally")
        {
            ReceiveRallyOrder(parts);
            return;
        }

        var build = parts[1] == "build";
        var improved = build && parts.Length == 10 && parts[9] == "master";
        if ((!build && parts[1] != "move") || (parts.Length != (build ? 9 : 8) && !improved)
            || !Integer(parts[4], out var argument) || !TryPosition(parts, out var destination)
            || !AcceptRequest(parts[3], out var number))
            return;
        if (!build)
        {
            var accepted = SkirmishWorld.FindHostPlayerUnit(argument) != null && GameHooks.TryMove(argument, destination, out _);
            if (accepted)
                log.LogInfo($"Co-op host dispatched guest unit {argument} to {destination} (focused={Application.isFocused})");
            Record(number, accepted);
        }
        else if (!Enum.IsDefined(typeof(Rotation), argument) || pendingBuilds.Count >= MaxPendingBuilds)
            Record(number, false);
        else
            pendingBuilds.Enqueue((number, parts[8], destination, (Rotation)argument, improved));
    }

    private static bool AcceptRequest(string value, out int number)
    {
        if (!Integer(value, out number) || number < 1)
            return false;
        if (receipts.TryGetValue(number, out var previous))
        {
            connection.Send($"match receipt {match} {number} {previous}");
            return false;
        }
        if (number <= highestRequest)
            return false;
        highestRequest = number;
        if (controlsReady)
            return true;
        Record(number, false);
        return false;
    }

    private static bool CaptureRepairAll()
    {
        if (!SkirmishSync.IsGuestPlaying)
            return true;
        if (CanOrder)
            SendRequest("repair");
        return false;
    }

    private static bool ExecuteRepairAll(int number)
    {
        try
        {
            var controller = UnityEngine.Object.FindFirstObjectByType<GlobalRepairButtonController>();
            if (controller == null || !controller.isActiveAndEnabled || controller._repairCoroutine != null
                || GameHooks.World is not { } world)
                return false;

            foreach (var structure in world.GetAlivePlayerStructures())
            {
                if (structure == null || !structure.IsDamaged()
                    || structure.SafeGetAutonomousComponent<AutomaticRepairableComponent>()?.CheckRepairableCondition()?.canBeRepaired != true)
                    continue;
                controller.GlobalRepairEvent();
                log.LogInfo($"Co-op host started Repair All for guest order {number}.");
                return true;
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest repair {number} could not start: {error.Message}");
        }
        return false;
    }

    private static void ExecuteBuild(int number, string type, Vector3 position, Rotation rotation, bool improved)
    {
        string result;
        try
        {
            var faction = GameHooks.World?.GetPlayerCoreEntity()?.GetFaction();
            result = faction != null ? GameHooks.BuildPiece(type, position, rotation, faction, improved) : "missing player faction";
        }
        catch (Exception error)
        {
            log.LogWarning($"Co-op guest build {number} {type} could not complete: {error}");
            Record(number, false);
            return;
        }
        log.LogInfo($"Co-op guest build {number} {type}: {result} at {position} rotation={rotation} improved={improved}");
        Record(number, result == "placed");
    }

    private static void Record(int id, bool accepted, string rejectionReason = null)
    {
        var result = accepted ? "accepted" : rejectionReason == null ? "rejected" : $"rejected {rejectionReason}";
        receipts.Add(id, result);
        if (receipts.Count > 256)
            receipts.Remove(receipts.Keys.Min());
        connection.Send($"match receipt {match} {id} {result}");
    }

    internal static void Tick()
    {
        if (match == null)
            return;
        if (guest)
            ApplyPendingGuestResearch();
        TickHostCheats();
        if (!guest && connection.HasCompatiblePeer && pendingOutcome != null && Time.realtimeSinceStartup >= nextOutcomeSend)
        {
            nextOutcomeSend = Time.realtimeSinceStartup + 1f;
            connection.Send($"match outcome {match} {pendingOutcome}");
        }
        if (guest || !SkirmishSync.HostCanPublish || SkirmishSync.HostResynchronizing)
            return;
        for (var i = 0; i < BuildsPerTick && !GameHooks.BuildInProgress && pendingBuilds.TryDequeue(out var pending); ++i)
            ExecuteBuild(pending.Id, pending.Type, pending.Position, pending.Rotation, pending.Improved);
        SyncHostWorld();
        SyncRebuildSites();
    }

    private static void SyncHostWorld()
    {
        AuditUpgradeCatalog();
        if (PublishUpgradeState() && SkirmishWorld.SendState())
        {
            SyncStockpile();
            PublishCapacities();
        }
    }

    private static void SyncStockpile()
    {
        if (GameHooks.Economy is not { } economy)
            return;
        var snapshot = new StringBuilder($"match stock {match}");
        foreach (var type in economy.GetAllAvailableConsumableResourceTypes())
            snapshot.Append(CultureInfo.InvariantCulture, $" {type.name} {economy.GetResourceAvailableAmount(type):R}");
        var message = snapshot.ToString();
        if (message == publishedStockpile && Time.realtimeSinceStartup < nextStockpile)
            return;
        if (connection.Send(message))
        {
            if (message != publishedStockpile)
                log.LogDebug($"Co-op host sent stockpile {message[(12 + match.Length)..]}.");
            publishedStockpile = message;
            nextStockpile = Time.realtimeSinceStartup + 2f;
        }
    }

    private static void ApplyStockpile(string[] parts)
    {
        if (GameHooks.Economy is not { } economy)
        {
            SkirmishSync.FailSnapshotRow("the guest economy is unavailable");
            return;
        }
        var matched = 0;
        foreach (var type in economy.GetAllAvailableConsumableResourceTypes())
        {
            for (var i = 3; i < parts.Length; i += 2)
            {
                if (parts[i] != type.name || !Scalar(parts[i + 1], out var amount) || amount < 0f)
                    continue;
                matched++;
                var before = economy.GetResourceAvailableAmount(type);
                if (before != amount)
                {
                    economy.SetConsumableResources(type, amount, true);
                    GameHooks.HostResourceUpdated();
                    var actual = economy.GetResourceAvailableAmount(type);
                    if (actual != amount)
                    {
                        SkirmishSync.FailSnapshotRow($"stockpile balance did not apply for {type.name}");
                        log.LogWarning($"Co-op stockpile {type.name}: expected {amount:R}, applied {actual:R}.");
                    }
                    else if (type.name == "Wood" || GameHooks.TraceGameplay)
                        log.LogInfo(FormattableString.Invariant($"Co-op guest {type.name.ToLowerInvariant()} {before:R} -> {actual:R}."));
                }
                break;
            }
        }
        if (matched != (parts.Length - 3) / 2)
            SkirmishSync.FailSnapshotRow("the guest stockpile catalog differs");
    }

    internal static bool Integer(string text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    internal static bool Counter(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    internal static bool Scalar(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    internal static bool Coordinate(string text, out float value) =>
        Scalar(text, out value) && WithinCoordinateLimit(value);

    private static bool WithinCoordinateLimit(float value) => MathF.Abs(value) <= 4096f;

    internal static bool TryPosition(string[] parts, out Vector3 value, int start = 5)
    {
        value = default;
        if (!Coordinate(parts[start], out var x) || !Coordinate(parts[start + 1], out var y)
            || !Coordinate(parts[start + 2], out var z))
            return false;
        value = new Vector3 { x = x, y = y, z = z };
        return true;
    }
}
