using System.Text.Json;
using BanteraApi.Gemini;
using BanteraApi.Videos;
using Xunit;

namespace BanteraApi.Tests;

public class DialogueTurnsTests
{
    private static readonly DialogueLine[] Script =
    [
        new("Speaker2", "I need coffee before work."),
        new("Speaker1", "I'm Maya, by the way."),
        new("Speaker1", "I work at the book shop across the street."),
        new("Speaker2", "Nice to meet you, Maya."),
    ];

    private static VideoTranscriptCueRecord[] Track(params string[] texts) =>
        texts.Select((text, i) => new VideoTranscriptCueRecord(i, i * 1000, i * 1000 + 800, text)).ToArray();

    [Fact]
    public void StoredCuesKeepSpeakerAndTurnThroughApiNormalizationAndTimingChanges()
    {
        var cues = Track(Script.Select(l => l.Text).ToArray());
        var stored = DialogueTurns.ForStorage(Script, cues);
        var json = JsonSerializer.Serialize(stored, JsonSerializerOptions.Web);
        Assert.Contains("\"speakerId\":2", json);
        Assert.Contains("\"turnId\":3", json);
        var parsed = VideoService.ParseTranscriptCues(json);
        Assert.Equal(stored, parsed);
        var adjusted = CueTimingSettingsService.StartAtPreviousCueEnd(parsed);
        Assert.Equal(new int?[] { 2, 1, 1, 2 }, adjusted.Select(c => c.SpeakerId));
        Assert.Equal(new int?[] { 1, 2, 2, 3 }, adjusted.Select(c => c.TurnId));
        Assert.Equal(cues.Select(c => c.Text), adjusted.Select(c => c.Text));
    }

    [Fact]
    public void SplitShortCuesKeepTheirOriginalTurnIncludingRepeatedPhrases()
    {
        DialogueLine[] lines = [new("Speaker1", "Yes. Yes."), new("Speaker2", "Yes."), new("Speaker1", "再见！")];
        var cues = DialogueTurns.ForStorage(lines, Track("Yes.", "Yes.", "Yes.", "再", "见！"));
        Assert.Equal(new int?[] { 1, 1, 2, 1, 1 }, cues.Select(c => c.SpeakerId));
        Assert.Equal(new int?[] { 1, 1, 2, 3, 3 }, cues.Select(c => c.TurnId));
    }

    [Fact]
    public void VerbatimSentenceSplitsUseTheScriptEvenIfVoiceTagsAreWrongOrAbsent()
    {
        DialogueLine[] lines = [Script[0], new("Speaker1", Script[1].Text + " " + Script[2].Text), Script[3]];
        var words = Script.Select((line, i) => new TranscribedWord(line.Text, i * 1200, i * 1200 + 1000,
            i == 2 ? "wrong" : null)).ToArray();
        var labeled = DialogueTurns.LabelWords(lines, words);
        Assert.NotNull(labeled);
        var timing = TranscriptionTimingBuilder.Build(labeled, 5000);
        Assert.NotNull(timing);
        var cues = DialogueTurns.ForStorage(timing.DisplayLines, timing.Cues);
        Assert.Equal(new int?[] { 2, 1, 1, 2 }, cues.Select(c => c.SpeakerId));
        Assert.Equal(new int?[] { 1, 2, 2, 3 }, cues.Select(c => c.TurnId));
    }

    [Fact]
    public void VerbatimChangesInWordingRequireCompleteVoiceBoundaries()
    {
        DialogueLine[] lines = [new("Speaker2", "7."), new("Speaker1", "8."), new("Speaker2", "9.")];
        TranscribedWord[] words = [new("Seven.", 0, 500, "A"), new("Eight.", 500, 900, "B"), new("Nine.", 900, 1200, "A")];
        var labeled = DialogueTurns.LabelWords(lines, words);
        Assert.NotNull(labeled);
        Assert.Equal(lines.Select(l => l.Speaker), labeled.Select(w => w.Speaker));
        Assert.Null(DialogueTurns.LabelWords(lines, words[..2]));
        Assert.Null(DialogueTurns.LabelWords(lines, [words[0], words[1], words[2] with { Speaker = "C" }]));
        Assert.Null(DialogueTurns.LabelWords(lines, [words[0], words[1] with { Speaker = null }, words[2]]));
    }

    [Fact]
    public void RetimingPreservesKnownSpeakersWithoutLabelingOldLessons()
    {
        var stored = DialogueTurns.ForStorage(Script, Track(Script.Select(l => l.Text).ToArray()));
        VideoTranscriptCue[] retimed =
        [
            new(0, 0, 900, Script[0].Text),
            new(1, 900, 2700, Script[1].Text + " " + Script[2].Text),
            new(2, 2700, 3600, Script[3].Text),
        ];
        var result = DialogueTurns.Retimed(stored, retimed);
        Assert.Equal(new int?[] { 2, 1, 2 }, result.Select(c => c.SpeakerId));
        Assert.Equal(new int?[] { 1, 2, 3 }, result.Select(c => c.TurnId));
        Assert.Equal(2700, result[1].EndMs);
        Assert.Same(retimed, DialogueTurns.Retimed(retimed, retimed));
    }

    [Fact]
    public void ExactTranscriptCannotMovePartOfAReplyIntoThePreviousTurn()
    {
        DialogueLine[] lines = [new("Speaker1", "Hello."), new("Speaker2", "Hi there.")];
        TranscribedWord[] words = [new("Hello. Hi", 0, 600, "A"), new("there.", 600, 900, "B")];
        Assert.Null(DialogueTurns.LabelWords(lines, words));
    }

    [Fact]
    public void EditingAcrossTurnsDropsStaleClientLabels()
    {
        var stored = DialogueTurns.ForStorage(Script, Track(Script.Select(l => l.Text).ToArray()));
        VideoTranscriptCue[] edited = [stored[0] with { Text = Script[0].Text + " " + Script[1].Text },
            stored[2], stored[3]];
        foreach (var previous in new[] { stored, Array.Empty<VideoTranscriptCue>() })
        {
            var result = DialogueTurns.Retimed(previous, edited);
            Assert.Equal(edited.Select(c => c.Text), result.Select(c => c.Text));
            Assert.All(result, c => { Assert.Null(c.SpeakerId); Assert.Null(c.TurnId); });
        }
    }

    [Fact]
    public void OldRowsAndUnmatchedTracksDoNotGainInventedSpeakers()
    {
        const string json = """[{"index":0,"startMs":0,"endMs":500,"text":"Hello"}]""";
        Assert.Equal(json, JsonSerializer.Serialize(VideoService.ParseTranscriptCues(json), JsonSerializerOptions.Web));
        DialogueLine[] lines = [new("Speaker1", "One."), new("Speaker2", "Two. Three.")];
        var crossed = DialogueTurns.ForStorage(lines, Track("One. Two.", "Three."));
        Assert.All(crossed, c => { Assert.Null(c.SpeakerId); Assert.Null(c.TurnId); });
    }
}
