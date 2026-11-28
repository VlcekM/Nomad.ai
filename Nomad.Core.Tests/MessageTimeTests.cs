using Nomad.Core.Sessions;

namespace Nomad.Core.Tests;

/// <summary>
/// The times a chat shows beside its prompts and replies, as a stored transcript gives them.
/// </summary>
public class MessageTimeTests
{
    [Fact]
    public void ARepliesTextCarriesWhenItsRecordWasWritten()
    {
        string[] lines =
        [
            """{"type":"user","uuid":"u1","parentUuid":null,"sessionId":"s","timestamp":"2026-11-21T10:00:00.000Z","message":{"role":"user","content":"Hi"}}""",
            """{"type":"assistant","uuid":"a1","parentUuid":"u1","sessionId":"s","timestamp":"2026-11-21T10:00:07.000Z","message":{"id":"m1","role":"assistant","content":[{"type":"text","text":"Hello."}]}}""",
            """{"type":"assistant","uuid":"a2","parentUuid":"a1","sessionId":"s","message":{"id":"m2","role":"assistant","content":[{"type":"text","text":"No time here."}]}}""",
        ];

        var history = SessionHistory.FromRecords([.. lines.Select(l => TranscriptRecord.Parse(l)!)], truncated: false, "s");

        var replies = history.Items.OfType<HistoryAssistantText>().ToList();
        Assert.Equal(new DateTime(2026, 11, 21, 10, 0, 7, DateTimeKind.Utc), replies[0].TimestampUtc);
        Assert.Null(replies[1].TimestampUtc);
    }
}
