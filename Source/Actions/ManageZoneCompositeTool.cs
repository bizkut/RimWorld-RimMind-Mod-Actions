using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RimMind.Actions.Policies;
using RimMind.Application.Common.Models.Tools;
using RimMind.Domain.Agent.Policies;
using RimMind.Domain.Common;
using RimMind.Domain.ValueObjects;
#if !RIMMIND_ACTIONS_TESTS
using RimWorld;
#endif
using Verse;

namespace RimMind.Actions.Actions
{
    /// <summary>
    /// Composite tool that autonomously creates and configures colony zones
    /// (e.g. fertile Zone_Growing for crops or indoor Zone_Stockpile for storage)
    /// with fertility evaluation, obstacle avoidance, and leader governance.
    /// </summary>
    public sealed class ManageZoneCompositeTool : CompositeToolCallBase
    {
        public override string Id => "actions_manage_zone";

        private static readonly string[] Aliases = new[]
        {
            "manage_zone",
            "actions.manage_zone"
        };

        private static readonly string[] SummaryKeys = new[]
        {
            "zone_type",
            "crop_def"
        };

        protected override AutonomyDomain? DefaultAutonomyDomain => AutonomyDomain.ResourceMarking;
        protected override ToolScope? ToolScopes => ToolScope.ColonyManage;
        protected override IReadOnlyList<string> ToolAliases => Aliases;
        protected override bool IsSelfTargetedTool => false;
        protected override string? DisplayName => "Manage Zone";
        protected override IReadOnlyList<string> SummaryArgKeys => SummaryKeys;

        protected override ToolDefinition BuildDefinition() => new ToolDefinition
        {
            Id = Id,
            Category = "action",
            Description = "Autonomously designates or manages colony zones (e.g. creating fertile Zone_Growing for rice/healroot or sheltered Zone_Stockpile) with fertility evaluation and obstacle avoidance.",
            ParametersSchema = "{\"type\":\"object\",\"properties\":{\"zone_type\":{\"type\":\"string\",\"description\":\"Type of zone to create: 'Growing' or 'Stockpile'.\"},\"crop_def\":{\"type\":\"string\",\"description\":\"For growing zones: DefName of the plant to grow (e.g. 'Plant_Rice', 'Plant_Potato', 'Plant_Healroot'). Default: 'Plant_Rice'.\"},\"width\":{\"type\":\"integer\",\"description\":\"Desired width of the zone in tiles (default: 5, range: 2-15).\"},\"height\":{\"type\":\"integer\",\"description\":\"Desired height of the zone in tiles (default: 5, range: 2-15).\"},\"pawn_id\":{\"type\":\"integer\",\"description\":\"Optional colonist pawn ID to anchor search location and check autonomy permissions.\"}},\"required\":[\"zone_type\"]}"
        };

        public override IReadOnlyList<string> RequiredToolIds => Array.Empty<string>();

        public override Task<Result<ToolResult, RimMindError>> ExecuteAsync(
            ToolCallArgs args,
            CancellationToken ct)
        {
            return ExecuteDirectToolAsync(args, (argsRoot, effectiveArgs, _) =>
            {
                if (!TryGetArgument<string>(argsRoot, "zone_type", out var zoneTypeStr)
                    || string.IsNullOrWhiteSpace(zoneTypeStr))
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.InvalidAction(Id, "Missing required parameter 'zone_type' (Growing or Stockpile).") with { TraceId = effectiveArgs.TraceId }));
                }

                string zoneTypeLower = zoneTypeStr.Trim().ToLowerInvariant();
                bool isGrowing = zoneTypeLower.Contains("grow") || zoneTypeLower.Contains("farm") || zoneTypeLower.Contains("plant");
                bool isStockpile = zoneTypeLower.Contains("stockpile") || zoneTypeLower.Contains("storage") || zoneTypeLower.Contains("dump");
                if (!isGrowing && !isStockpile)
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.InvalidAction(Id, $"Unknown zone_type '{zoneTypeStr}'. Expected 'Growing' or 'Stockpile'.") with { TraceId = effectiveArgs.TraceId }));
                }

#if RIMMIND_ACTIONS_TESTS
                var domain = ResolveAutonomyDomain(argsRoot, effectiveArgs)
                    ?? AutonomyDomain.ResourceMarking;
                if (TryGetArgument<int>(argsRoot, "pawn_id", out int testPawnId) && testPawnId > 0)
                {
                    var guard = GuardColonistTarget(testPawnId, domain, effectiveArgs);
                    if (guard.IsErr)
                    {
                        return Task.FromResult(Result<ToolResult, RimMindError>.Err(guard.Error));
                    }
                }
                return Task.FromResult(Result<ToolResult, RimMindError>.Ok(
                    ToolResult.Ok($"Zone {zoneTypeStr}", effectiveArgs.ToolCallId, Id)));
#else
                var actorResolution = ActionPermissionGuard.ResolveActorAndMap(effectiveArgs, "pawn_id", fallbackToAnyActiveColonist: true, parsedArgs: argsRoot);
                if (actorResolution.Error != null)
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.InvalidAction(Id, actorResolution.Error) with { TraceId = effectiveArgs.TraceId }));
                }

                var map = actorResolution.Map;
                if (map == null)
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.Internal("No active map available for zone management.") with { TraceId = effectiveArgs.TraceId }));
                }

                // 1. Resolve Anchor Colonist & Autonomy Permission Guard
                Pawn? pawn = actorResolution.Pawn;

                var domain = ResolveAutonomyDomain(argsRoot, effectiveArgs)
                    ?? AutonomyDomain.ResourceMarking;
                var permCheck = ActionPermissionGuard.CheckPermission(pawn, Id, domain, effectiveArgs);
                if (!permCheck.IsOk)
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(permCheck.Error));
                }

                // 2. Parse Dimensions
                TryGetArgument<int>(argsRoot, "width", out var width);
                if (width <= 0) width = 5;
                width = Math.Max(2, Math.Min(15, width));

                TryGetArgument<int>(argsRoot, "height", out var height);
                if (height <= 0) height = 5;
                height = Math.Max(2, Math.Min(15, height));

                IntVec3 origin = RimMind.Actions.Spatial.MapSpatialSnapshotBuilder.ResolvePlacementOrigin(map, pawn);

                // 3. Search for Best Rectangular Region (fallback from pawn position to map.Center)
                CellRect bestRect = default;
                int bestValidCells = SearchBestZoneRect(map, origin, width, height, isGrowing, out bestRect);
                if (bestValidCells < 4 && origin != map.Center)
                {
                    bestValidCells = SearchBestZoneRect(map, map.Center, width, height, isGrowing, out bestRect);
                }

                if (bestValidCells < 4)
                {
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.InvalidAction(Id,
                            ActionPermissionGuard.TranslateOrFallback(
                                "RimMind.Actions.Zone.NoOpenArea",
                                "[Planning Failed] No contiguous open flat area found nearby (requires >= 4 valid cells).")) with { TraceId = effectiveArgs.TraceId }));
                }

                // 4. Create and Register Zone
                Zone newZone;
                string details;

                if (isGrowing)
                {
                    TryGetArgument<string>(argsRoot, "crop_def", out var cropDefName);
                    if (string.IsNullOrWhiteSpace(cropDefName)) cropDefName = "Plant_Rice";

                    var trimmedCrop = cropDefName.Trim();
                    var plantDef = DefDatabase<ThingDef>.GetNamedSilentFail(trimmedCrop);
                    if (plantDef == null || plantDef.plant == null || !plantDef.plant.Sowable)
                    {
                        var riceFallback = DefDatabase<ThingDef>.GetNamedSilentFail("Plant_Rice");
                        if (riceFallback?.plant == null || !riceFallback.plant.Sowable)
                            riceFallback = null;

                        plantDef = DefDatabase<ThingDef>.AllDefsListForReading
                            .FirstOrDefault(d => d?.plant != null && d.plant.Sowable
                                              && (string.Equals(d.defName, trimmedCrop, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(d.defName, "Plant_" + trimmedCrop, StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(d.label, trimmedCrop, StringComparison.OrdinalIgnoreCase)))
                            ?? riceFallback
                            ?? DefDatabase<ThingDef>.AllDefsListForReading.FirstOrDefault(d => d?.plant != null && d.plant.Sowable);
                    }

                    if (plantDef == null)
                    {
                        return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                            RimMindErrors.InvalidDefName("No valid sowable plant def available.") with { TraceId = effectiveArgs.TraceId }));
                    }

                    var growZone = new Zone_Growing(map.zoneManager);
                    map.zoneManager.RegisterZone(growZone);

                    foreach (var cell in bestRect)
                    {
                        if (cell.InBounds(map) && !cell.Fogged(map) && map.zoneManager.ZoneAt(cell) == null)
                        {
                            if (cell.GetFertility(map) >= 0.6f)
                            {
                                var things = map.thingGrid.ThingsListAt(cell);
                                if (things == null || !things.Any(t => !t.def.CanOverlapZones))
                                {
                                    growZone.AddCell(cell);
                                }
                            }
                        }
                    }

                    growZone.SetPlantDefToGrow(plantDef);
                    newZone = growZone;
                    details = ActionPermissionGuard.TranslateOrFallback(
                        "RimMind.Actions.Zone.GrowZoneDetail",
                        "Growing Zone (crop: {0}, cells: {1})",
                        plantDef.label, growZone.cells.Count);
                    // Respect player work tab: colonists sow according to their existing Growing work priorities.
                }
                else
                {
                    var stockpileZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                    map.zoneManager.RegisterZone(stockpileZone);

                    foreach (var cell in bestRect)
                    {
                        if (cell.InBounds(map) && !cell.Fogged(map) && map.zoneManager.ZoneAt(cell) == null)
                        {
                            var things = map.thingGrid.ThingsListAt(cell);
                            if (things == null || !things.Any(t => !t.def.CanOverlapZones))
                            {
                                stockpileZone.AddCell(cell);
                            }
                        }
                    }

                    newZone = stockpileZone;
                    details = ActionPermissionGuard.TranslateOrFallback(
                        "RimMind.Actions.Zone.StockpileZoneDetail",
                        "Stockpile Zone (cells: {0})",
                        stockpileZone.cells.Count);
                }

                if (newZone.cells.Count == 0)
                {
                    newZone.Deregister();
                    return Task.FromResult(Result<ToolResult, RimMindError>.Err(
                        RimMindErrors.InvalidAction(Id,
                            ActionPermissionGuard.TranslateOrFallback(
                                "RimMind.Actions.Zone.NoValidCells",
                                "Failed to designate any valid zone cells.")) with { TraceId = effectiveArgs.TraceId }));
                }

                return Task.FromResult(Result<ToolResult, RimMindError>.Ok(
                    ToolResult.Ok(
                        ActionPermissionGuard.TranslateOrFallback(
                            "RimMind.Actions.Zone.DesignateSuccess",
                            "Successfully designated {2} centered at ({0}, {1}).",
                            bestRect.CenterCell.x, bestRect.CenterCell.z, details),
                        effectiveArgs.ToolCallId,
                        Id)));
#endif
            }, ct);
        }

#if !RIMMIND_ACTIONS_TESTS
        private static int SearchBestZoneRect(Map map, IntVec3 origin, int width, int height, bool isGrowing, out CellRect bestRect)
        {
            bestRect = default;
            int bestValidCells = 0;

            foreach (var offset in GenRadial.RadialCellsAround(origin, 25f, true))
            {
                var testRect = new CellRect(offset.x, offset.z, width, height);
                if (!testRect.FullyContainedWithin(new CellRect(0, 0, map.Size.x, map.Size.z))) continue;

                int validCells = 0;
                foreach (var cell in testRect)
                {
                    if (cell.Fogged(map)) continue;
                    if (map.zoneManager.ZoneAt(cell) != null) continue;

                    var things = map.thingGrid.ThingsListAt(cell);
                    if (things != null && things.Any(t => !t.def.CanOverlapZones)) continue;

                    if (isGrowing)
                    {
                        if (cell.GetFertility(map) < 0.6f) continue;
                    }

                    validCells++;
                }

                if (validCells > bestValidCells)
                {
                    bestValidCells = validCells;
                    bestRect = testRect;
                    if (bestValidCells >= width * height * 0.8f) break;
                }
            }

            return bestValidCells;
        }
#endif
    }
}
