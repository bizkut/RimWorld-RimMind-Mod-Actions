using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RimMind.Actions.Actions;
using RimMind.Application.Common.Interfaces.Tools;
using RimMind.Application.Common.Models.Tools;
using RimMind.Domain.ValueObjects;
using RimMind.Presentation.Api;
using Xunit;
using CompositeToolCallBase = RimMind.Actions.Actions.CompositeToolCallBase;

namespace RimMind.Actions.Tests
{
    public class EatAndRecreationCompositeToolTests : IDisposable
    {
        private readonly IToolRegistry? _originalTools;

        public EatAndRecreationCompositeToolTests()
        {
            _originalTools = RimMindAPI.Tools;
        }

        public void Dispose()
        {
            RimMindAPI.Tools = _originalTools!;
            CompositeToolCallBase.TestFoodLevel = null;
        }

        [Fact]
        public async Task ExecuteAsync_RestRequestedWhileHungry_EatsInsteadAndSaysWhy()
        {
            var registry = new FakeToolRegistry();
            var job = new RecordingHandler("pawn.job.set", ToolResult.Ok("ok"));
            registry.Register(job);
            RimMindAPI.Tools = registry;
            CompositeToolCallBase.TestFoodLevel = _ => 0.10f;

            var result = await new EatAndRecreationCompositeTool().ExecuteAsync(
                new ToolCallArgs
                {
                    ToolCallId = "parent-eat-hungry",
                    ToolName = "actions.eat_and_recreation",
                    ArgumentsJson = "{\"pawn_id\":100,\"mode\":\"rest\"}"
                },
                CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Equal("eat_food", JObject.Parse(job.ReceivedArgs!.ArgumentsJson)["action"]?.Value<string>());
            var content = JObject.Parse(result.Value.Content);
            Assert.Contains("rest refused", content["note"]?.Value<string>());
            Assert.Null(content["rechargeRest"]);
        }

        [Fact]
        public async Task ExecuteAsync_EatFails_ReportsFailureInsteadOfResting()
        {
            var registry = new FakeToolRegistry();
            var job = new RecordingHandler("pawn.job.set", ToolResult.Fail("eat_food: no available food found"));
            registry.Register(job);
            RimMindAPI.Tools = registry;
            CompositeToolCallBase.TestFoodLevel = _ => 0.05f;

            var result = await new EatAndRecreationCompositeTool().ExecuteAsync(
                new ToolCallArgs
                {
                    ToolCallId = "parent-eat-fail",
                    ToolName = "actions.eat_and_recreation",
                    ArgumentsJson = "{\"pawn_id\":100}"
                },
                CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.True(result.Value.IsError);
            var content = JObject.Parse(result.Value.Content);
            Assert.False((bool)content["eat"]!["ok"]!);
            Assert.Null(content["rechargeRest"]);
        }

        [Fact]
        public async Task ExecuteAsync_InvalidPawnId_Returns_Err_Result()
        {
            var tool = new EatAndRecreationCompositeTool();

            var result = await tool.ExecuteAsync(
                new ToolCallArgs
                {
                    ToolCallId = "parent-eat-1",
                    ToolName = "actions.eat_and_recreation",
                    ArgumentsJson = "{}"
                },
                CancellationToken.None);

            Assert.True(result.IsErr);
            Assert.Equal(RimMindErrorCode.MechanismInvalidAction, result.Error.Code);
        }

        [Fact]
        public async Task ExecuteAsync_SchedulesRest_And_Relief_Successfully()
        {
            var registry = new FakeToolRegistry();
            var job = new RecordingHandler("pawn.job.set", ToolResult.Ok("ok"));
            var thought = new RecordingHandler("pawn.thought.add", ToolResult.Ok("thought_added"));
            registry.Register(job);
            registry.Register(thought);
            RimMindAPI.Tools = registry;

            var tool = new EatAndRecreationCompositeTool();

            var result = await tool.ExecuteAsync(
                new ToolCallArgs
                {
                    ToolCallId = "parent-eat-2",
                    ToolName = "actions.eat_and_recreation",
                    ArgumentsJson = "{\"pawn_id\":100,\"priority\":\"High\"}"
                },
                CancellationToken.None);

            Assert.True(result.IsOk);
            var parsed = JObject.Parse(result.Value.Content);
            Assert.True((bool)parsed["interruptJob"]!["ok"]!);
            Assert.True((bool)parsed["rechargeRest"]!["ok"]!);
            Assert.Null(parsed["applyRelief"]);
            Assert.Null(thought.ReceivedArgs); // no Catharsis mood buff injection
        }

        [Theory]
        [InlineData("eat", "eat_food")]
        [InlineData("rest", "force_rest")]
        public async Task ExecuteAsync_ExplicitMode_Selects_Eat_Or_Rest_Job(string mode, string expectedAction)
        {
            var registry = new FakeToolRegistry();
            var job = new RecordingHandler("pawn.job.set", ToolResult.Ok("ok"));
            registry.Register(job);
            RimMindAPI.Tools = registry;

            var tool = new EatAndRecreationCompositeTool();
            var result = await tool.ExecuteAsync(
                new ToolCallArgs
                {
                    ToolCallId = "parent-eat-mode",
                    ToolName = "actions.eat_and_recreation",
                    ArgumentsJson = $"{{\"pawn_id\":100,\"mode\":\"{mode}\",\"reason\":\"localized-text\"}}"
                },
                CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.NotNull(job.ReceivedArgs);
            var jobArgs = JObject.Parse(job.ReceivedArgs!.ArgumentsJson);
            Assert.Equal(expectedAction, jobArgs["action"]?.Value<string>());
        }

        [Fact]
        public void Definition_And_RequiredToolIds_AreAccurate()
        {
            var tool = new EatAndRecreationCompositeTool();
            Assert.Equal("actions.eat_and_recreation", tool.Id);
            Assert.Equal("composite", tool.Definition.Category);
            Assert.Contains("pawn.job.set", tool.RequiredToolIds);
            Assert.DoesNotContain("pawn.thought.add", tool.RequiredToolIds);
        }
    }
}
