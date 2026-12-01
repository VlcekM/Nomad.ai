using Nomad.Core.Sessions;

namespace Nomad.Core.Tests;

public class TaskNotificationTests
{
    [Fact]
    public void ANotificationGivesItsSummary()
    {
        const string text = "<task-notification>\n<task-id>a0aa</task-id>\n<status>completed</status>\n<summary>Agent \"Find it\" finished</summary>\n<result>Long report…</result>\n</task-notification>";

        Assert.True(TaskNotification.TryParse(text, out var summary));
        Assert.Equal("Agent \"Find it\" finished", summary);
    }

    [Fact]
    public void ABackgroundCommandsNotificationGivesItsIdsAndStatus()
    {
        const string text = "<task-notification>\n<task-id>b7k2p9</task-id>\n<tool-use-id>toolu_01AB</tool-use-id>\n<status>Failed</status>\n<summary>Background command \"Build\" failed with exit code 1</summary>\n</task-notification>";

        Assert.Equal("b7k2p9", TaskNotification.TaskId(text));
        Assert.Equal("toolu_01AB", TaskNotification.ToolUseId(text));
        Assert.Equal("failed", TaskNotification.Status(text));
    }

    [Fact]
    public void ALaunchedCommandNamesItsTask() =>
        Assert.Equal("b7k2p9", TaskNotification.LaunchedTaskId("Command running in background with ID: b7k2p9. Output is being written to: C:\\Temp\\b7k2p9.output"));

    [Fact]
    public void ACommandMovedToTheBackgroundNamesItsTask() =>
        Assert.Equal("bn6me1e8n", TaskNotification.LaunchedTaskId("Command was manually backgrounded by user with ID: bn6me1e8n. Output is being written to: C:\\Temp\\bn6me1e8n.output"));

    [Fact]
    public void AMonitorStartResultNamesItsTask() =>
        Assert.Equal("b59u05kxk", TaskNotification.LaunchedTaskId("Monitor started (task b59u05kxk, expires in 5m unless the source ends first)."));

    [Fact]
    public void AnInterimMonitorEventIsNotATerminalNotification()
    {
        const string interim = "<task-notification>\n<task-id>b59u05kxk</task-id>\n<summary>Monitor event: \"watch for expired certs\"</summary>\n<event>step 1 done</event>\n</task-notification>";
        const string expired = "<task-notification>\n<task-id>bbzvxjpvk</task-id>\n<summary>Monitor event: \"watch build\"</summary>\n<event>[Monitor expired after 5m with no events delivered.]</event>\n</task-notification>";
        const string completed = "<task-notification>\n<task-id>b59u05kxk</task-id>\n<tool-use-id>toolu_01Lf</tool-use-id>\n<status>completed</status>\n<summary>Monitor \"watch build\" stream ended</summary>\n</task-notification>";

        Assert.True(TaskNotification.IsInterimMonitorEvent(interim));
        Assert.False(TaskNotification.IsInterimMonitorEvent(expired));
        Assert.False(TaskNotification.IsInterimMonitorEvent(completed));
    }

    [Theory]
    [InlineData("Fix the <task-notification> parser")]
    [InlineData("Run the tests")]
    [InlineData(null)]
    public void APromptIsNotOne(string? text) => Assert.False(TaskNotification.TryParse(text, out _));
}
