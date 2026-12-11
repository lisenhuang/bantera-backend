using System.Text.Json;
using BanteraApi.Chat.Ai;
using BanteraApi.Database.Entities;
using BanteraApi.Languages;
using BanteraApi.Practice;
using BanteraApi.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BanteraApi.Tests;

public class JapaneseKanaTests
{
    [Theory]
    [InlineData("ja-JP", "A0", true)]
    [InlineData("ja_JP", "A1", true)]
    [InlineData("ja", "A2", true)]
    [InlineData("ja-JP", "B1", false)]
    [InlineData("ja-JP", null, false)]
    [InlineData("zh-CN", "A0", false)]
    public void ConversationPromptUsesEffectiveLevelForJapaneseOnly(string locale, string? level, bool applies)
    {
        var metadata = new AiClientMetadata(new("UTC", 0), null) {
            PracticeLevel = level == null ? null : new("B1", level)
        };
        var setup = GeminiLiveService.SessionSetup("gemini-3.8-live", new User { LearningLanguage = locale },
            true, [], metadata, "Puck", null, null, null);
        var prompt = setup["setup"]!["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Equal(applies, prompt.Contains(JapaneseKana.Instruction));
        Assert.Contains("from the learner's perspective", prompt);
        Assert.Contains("briefly explain the alternatives", prompt);
    }

    [Fact]
    public void ContextualReadingsKeepKanaAndPunctuationWithoutLeakingUnknownHan()
    {
        Assert.Equal("きょうはコーヒーをのみます。", JapaneseKana.Display("今日はコーヒーを飲みます。"));
        Assert.Equal("**ぎんこう**、ありがとう！", JapaneseKana.Display("**銀行**、ありがとう！"));
        Assert.Equal("…です。", JapaneseKana.Display("𠮷です。"));
        Assert.Null(JapaneseKana.Reading("𠮷です。"));
        Assert.False(JapaneseKana.IsKanaText("時々"));
        Assert.False(JapaneseKana.IsKanaText("コーヒー 1つ"));
        Assert.True(JapaneseKana.IsKanaText("コーヒー ひとつ。"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void JapanesePracticeRejectsNewKanjiAndPresentsLegacyContentInKana(int level)
    {
        var draft = new PracticeDraft("food", "ordering a drink", "飲みますか？", "水です。", "おちゃです。", "水です。");
        Assert.False(PracticeRules.ValidForLevel(draft, "ja-JP", level));
        Assert.True(PracticeRules.ValidForLevel(draft, "ja-JP", 2));
        Assert.True(PracticeRules.ValidForLevel(draft with {
            Cue = "のみますか？", Reply = "みずです。", Explanation = "みずです。"
        }, "ja-JP", level));

        var dialogue = new PracticeDialogue { Level = level, Locale = "ja-JP", Cue = draft.Cue, Reply = draft.Reply,
            Distractor = draft.Distractor, Explanation = draft.Explanation, CueAudio = "previous/cue.mp3",
            ReplyAudio = "previous/reply.mp3", DistractorAudio = "previous/distractor.mp3" };
        var exposure = new PracticeExposure { Dialogue = dialogue, Swap = true };
        var storage = new R2StorageService(Options.Create(new R2Settings {
            AccountId = "test", BucketName = "test", AccessKeyId = "test", SecretAccessKey = "test"
        }), NullLogger<R2StorageService>.Instance);
        var response = JsonSerializer.SerializeToElement(PracticeEndpoints.Present(exposure, storage, new() { Level = level }, true, true));
        Assert.Equal(exposure.Id, response.GetProperty("id").GetGuid());
        Assert.Equal("のみますか？", response.GetProperty("cue").GetString());
        Assert.Equal("みずです。", response.GetProperty("choices")[1].GetProperty("text").GetString());
        Assert.Contains("previous/reply.mp3", response.GetProperty("choices")[1].GetProperty("audioUrl").GetString());
        var feedback = JsonSerializer.SerializeToElement(PracticeEndpoints.Feedback(new() { Outcome = "correct", Choice = 1 }, exposure, "みずです"));
        Assert.Equal("みずです。", feedback.GetProperty("explanation").GetString());
        Assert.True(feedback.GetProperty("textEquivalent").GetBoolean());
        Assert.Equal("水です。", dialogue.Reply);
    }

    [Fact]
    public void KanaChoiceAcceptsKanjiRecognitionOnlyWithAnUnambiguousReading()
    {
        var dialogue = new PracticeDialogue { Locale = "ja-JP", Level = 0, Reply = "ぎんこうです", Distractor = "おみせです" };
        Assert.Equal("correct", PracticeAnswerMatcher.Judge(dialogue, false, "銀行です", null).Outcome);
        Assert.Equal("unclear", PracticeAnswerMatcher.Judge(dialogue, false, "銀行です", "Uncertain words: 銀行").Outcome);
        dialogue.Distractor = "ギンコウです";
        Assert.Equal("unclear", PracticeAnswerMatcher.Judge(dialogue, false, "銀行です", null).Outcome);
    }

    [Fact]
    public void LegacyHomophonesRemainAmbiguousEvenWhenAsrSpellingFavorsOneChoice()
    {
        var dialogue = new PracticeDialogue { Locale = "ja-JP", Level = 0, Reply = "銀行です", Distractor = "ぎんこうです" };
        Assert.Equal("unclear", PracticeAnswerMatcher.Judge(dialogue, false, "ぎんこうです", null).Outcome);
        Assert.Equal("unclear", PracticeAnswerMatcher.Judge(dialogue, true, "銀行です", null).Outcome);
        dialogue.Level = 2;
        Assert.Equal("correct", PracticeAnswerMatcher.Judge(dialogue, true, "銀行です", null).Outcome);
    }

    [Fact]
    public void ExactReadingOutranksPartialSpellingMatchAndRespectsLengthLimit()
    {
        var dialogue = new PracticeDialogue { Locale = "ja-JP", Level = 1, Reply = "きょうは銀行です", Distractor = "きょうはぎんこうですか" };
        Assert.Equal("correct", PracticeAnswerMatcher.Judge(dialogue, true, "きょうはぎんこうです", null).Outcome);
        Assert.Equal("unclear", PracticeAnswerMatcher.Judge(dialogue, false, new string(' ', 1201) + "きょうはぎんこうです", null).Outcome);
    }

    [Fact]
    public void KanaConversionPreservesEmojiAndRejectsPunctuationOnly()
    {
        Assert.Equal("ぎんこう❤️", JapaneseKana.Display("銀行❤️"));
        Assert.False(JapaneseKana.IsKanaText("・。"));
    }
}
