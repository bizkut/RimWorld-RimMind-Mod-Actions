using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RimMind.Application.Common.Models.Tools;
using RimMind.Domain.Agent.Policies;
using RimMind.Domain.ValueObjects;

namespace RimMind.Actions.Actions
{
    public sealed class StabilizeRestCompositeTool : CompositeToolCallBase
    {
        public override string Id => "actions.stabilize_rest";

        private static readonly string[] RequiredTools = new[]
        {
            "pawn.draft.toggle",
            "pawn.job.set"
        };

        private static readonly string[] Aliases = new[]
        {
            "stabilize_rest",
            "actions_stabilize_rest"
        };

        private static readonly string[] SummaryKeys = new[]
        {
            "reason"
        };

        protected override AutonomyDomain? DefaultAutonomyDomain => AutonomyDomain.EmergencySurvival;
        protected override ToolScope? ToolScopes => ToolScope.ColonistSelf;
        protected override IReadOnlyList<string> ToolAliases => Aliases;
        protected override bool IsSelfTargetedTool => true;
        protected override string? DisplayName => "Force Rest";
        protected override IReadOnlyList<string> SummaryArgKeys => SummaryKeys;

        protected override ToolDefinition BuildDefinition() => new ToolDefinition
        {
            Id = Id,
            Category = "composite",
            Description = "Undraft pawn if possible, then force rest.",
            ParametersSchema =
                "{\"type\":\"object\",\"properties\":{\"pawn_id\":{\"type\":\"integer\"},\"reason\":{\"type\":\"string\"}},\"required\":[\"pawn_id\"]}"
        };

        public override IReadOnlyList<string> RequiredToolIds => RequiredTools;

        public override async Task<Result<ToolResult, RimMindError>> ExecuteAsync(
            ToolCallArgs args,
            CancellationToken ct)
        {
            var argsRoot = TryParseArgumentsObject(args.ArgumentsJson);
            var pawnIdResult = TryGetPawnIdOrError(argsRoot, args, "pawn_id");
            if (pawnIdResult.IsErr)
            {
                return Result<ToolResult, RimMindError>.Err(pawnIdResult.Error);
            }
            int pawnId = pawnIdResult.Value;

            var domain = ResolveAutonomyDomain(argsRoot, args)
                ?? AutonomyDomain.EmergencySurvival;
            var guard = GuardColonistTarget(pawnId, domain, args);
            if (guard.IsErr)
            {
                return Result<ToolResult, RimMindError>.Err(guard.Error);
            }

            var undraftArgs = BuildArgumentsJson(("pawn_id", pawnId), ("action", "undraft"));
            var undraft = await ExecuteAtomicAsync("pawn.draft.toggle", undraftArgs, args, ct);
            ct.ThrowIfCancellationRequested();

            // A hungry colonist (< 30% food) eats instead of resting: rest only delays eating.
            float? food = FoodLevel(pawnId);
            bool hungry = food.HasValue && food.Value < HungryFood;
            var stepArgs = BuildArgumentsJson(("pawn_id", pawnId), ("action", hungry ? "eat_food" : "force_rest"));
            var step = await ExecuteAtomicAsync("pawn.job.set", stepArgs, args, ct);

            // "Undraft pawn if possible" — undraft is best-effort: its failure does NOT fail
            // the composite. The rest (or eat) step is authoritative; IsError follows it.
            var summary = BuildStepSummary(("undraft", undraft), (hungry ? "eat" : "forceRest", step));

            return Result<ToolResult, RimMindError>.Ok(new ToolResult
            {
                ToolCallId = args.ToolCallId,
                ToolName = Id,
                Content = WithNote(summary, hungry ? $"rest refused: food is {food!.Value:P0}, eating first" : null),
                IsError = step.IsError
            });
        }
    }
}
