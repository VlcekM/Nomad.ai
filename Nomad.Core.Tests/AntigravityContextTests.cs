using Nomad.Core.Antigravity;
using Xunit;

namespace Nomad.Core.Tests;

public class AntigravityContextTests
{
    private const string Reply1 = """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","input_tokens":26258,"cache_read_tokens":0,"output_tokens":1174,"content":"Hello"}""";
    private const string Reply2 = """{"step_index":5,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","input_tokens":"9159","cache_read_tokens":"433705","content":"x"}""";
    private const string User = """{"step_index":6,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"<USER_REQUEST>/compact</USER_REQUEST>"}""";
    private const string Checkpoint = """{"step_index":8,"source":"SYSTEM","type":"CHECKPOINT","status":"DONE","input_tokens":"2443","cache_read_tokens":"298353","content":"# Resuming from a compaction"}""";
    private const string After = """{"step_index":10,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","input_tokens":"31727","cache_read_tokens":"0","content":"Back"}""";

    [Fact]
    public void SumsNewAndReusedTokensOfTheLatestReply()
    {
        Assert.Equal((442864L, false), AntigravityContext.Parse(string.Join('\n', Reply1, Reply2, User)));
    }

    [Fact]
    public void ACompactionAfterTheLatestReplyReadsAsCompacted()
    {
        Assert.Equal((0L, true), AntigravityContext.Parse(string.Join('\n', Reply1, Reply2, User, Checkpoint)));
    }

    [Fact]
    public void TheFirstReplyAfterACompactionGivesTheNewSize()
    {
        Assert.Equal((31727L, false), AntigravityContext.Parse(string.Join('\n', Reply2, Checkpoint, User, After)));
    }

    [Fact]
    public void AHalfWrittenLastLineIsSkipped()
    {
        Assert.Equal((26258L, false), AntigravityContext.Parse(Reply1 + "\n{\"type\":\"PLANNER_RESPONSE\",\"input_tok"));
    }

    [Fact]
    public void NoReplyYetAndAMissingFileGiveNothing()
    {
        Assert.Null(AntigravityContext.Parse(User));
        Assert.Null(AntigravityContext.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "transcript.jsonl")));
    }

    [Fact]
    public void ReadsTheEndOfALongFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllText(path, string.Concat(Enumerable.Repeat(Reply1 + "\n", 8000)) + Reply2 + "\n");
            Assert.Equal((442864L, false), AntigravityContext.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
