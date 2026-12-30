using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 防死循环兜底:不因长任务的正常步数中断;只有连续同参同果的非轮询调用才先提醒、极高分才停。
/// </summary>
public class StepLoopGuardTests
{
    private static ToolCall Call(string name, string args) => new()
    {
        Id = "t1",
        Function = new FunctionCall { Name = name, Arguments = args },
    };

    [Fact]
    public void DifferentArgumentsOrToolsDoNotAccumulateRepeats()
    {
        var guard = new StepLoopGuard();
        for (var i = 0; i < 40; i++)
        {
            var decision = guard.Observe(
                [Call("run_command", $$"""{"command":"echo {{i}}"}""")],
                [$"out {{i}}"]);
            Assert.Equal(StepLoopAction.None, decision);
        }

        var other = new StepLoopGuard();
        for (var i = 0; i < 20; i++)
        {
            var decision = other.Observe(
                [Call(i % 2 == 0 ? "sftp_read" : "list_hosts", "{}")],
                ["ok"]);
            Assert.Equal(StepLoopAction.None, decision);
        }
    }

    [Fact]
    public void RepeatedIdenticalCallsNudgeOnceWithoutStopping()
    {
        var guard = new StepLoopGuard();
        var calls = new[] { Call("run_command", """{"command":"ls"}""") };

        for (var i = 0; i < StepLoopGuard.NudgeAfterRepeats - 1; i++)
            Assert.Equal(StepLoopAction.None, guard.Observe(calls, ["same output"]));

        Assert.Equal(StepLoopAction.Nudge, guard.Observe(calls, ["same output"]));

        // 提醒后短时间内继续重复不刷屏;只有到达极高阈值才停。
        for (var i = 0; i < 5; i++)
            Assert.Equal(StepLoopAction.None, guard.Observe(calls, ["same output"]));
    }

    [Fact]
    public void LongTaskWithChangingCallsNeverStopsRegardlessOfStepCount()
    {
        var guard = new StepLoopGuard();
        for (var i = 0; i < 500; i++)
        {
            Assert.Equal(StepLoopAction.None, guard.Observe(
                [Call("run_command", $$"""{"command":"step-{{i}}"}""")], [$"result {i}"]));
        }
    }

    [Fact]
    public void NonPollingSameCallWithSameResultStopsOnlyAtVeryHighThreshold()
    {
        var guard = new StepLoopGuard();
        var calls = new[] { Call("run_command", """{"command":"bad-cmd"}""") };

        for (var i = 0; i < StepLoopGuard.StopAfterRepeats - 1; i++)
            Assert.NotEqual(StepLoopAction.Stop, guard.Observe(calls, ["identical error"]));

        Assert.Equal(StepLoopAction.Stop, guard.Observe(calls, ["identical error"]));
    }

    [Fact]
    public void PollingReadTerminalWithSameArgsNeverTriggersNudgeOrStop()
    {
        var guard = new StepLoopGuard();
        var calls = new[] { Call("read_terminal", """{"lines":20}""") };

        for (var i = 0; i < StepLoopGuard.StopAfterRepeats + 10; i++)
            Assert.Equal(StepLoopAction.None, guard.Observe(calls, ["waiting..."]));
    }
}
