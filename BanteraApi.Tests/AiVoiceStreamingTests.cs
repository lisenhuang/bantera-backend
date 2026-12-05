using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BanteraApi.Chat.Ai;
using Xunit;

namespace BanteraApi.Tests;

public class AiVoiceStreamingTests
{
    [Fact]
    public async Task BeginnerJapaneseVoiceKeepsLearnerInputAndAudioWhileBufferingModelKana()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var captions = new List<(string Role, string Text)>();
        var replyTask = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token,
            transcript: (role, text) => { captions.Add((role, text)); return Task.CompletedTask; }, kana: true);
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"inputTranscription":{"text":"今日は？"},"outputTranscription":{"text":"今"}}}""");
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"outputTranscription":{"text":"日はコーヒーを飲みます。"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQIDBA=="}}]},"turnComplete":true}}""");
        var reply = await replyTask;
        Assert.Equal(("user", "今日は？"), Assert.Single(captions));
        Assert.Equal("今日は？", reply.InputText);
        Assert.Equal("きょうはコーヒーをのみます。", reply.OutputText);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reply.Pcm);
    }

    [Fact]
    public async Task LiveUploadReportsPcmSentBeforeCommitAndSeparatesReplyWait()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new AiVoiceInput();
        var clock = new WatchdogClock();
        var timing = new AiVoiceTiming(clock);
        timing.ClientReady();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        timing.ClientPcm();
        input.Add(new byte[640]);
        timing.BeginAttempt();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        timing.ProviderReady("pcm");
        var upload = GeminiLiveService.UploadVoiceAsync(socket, input, timeout.Token, timing: timing);
        Assert.Contains("activityStart", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.Contains("audio/pcm", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.False(upload.IsCompleted);
        Assert.False(input.Committed.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(2));
        timing.ClientCommit();
        input.Commit(Metadata);
        await upload;
        timing.ProviderInputEnd();
        clock.Advance(TimeSpan.FromMilliseconds(300));
        timing.ToolRoundStarted();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        timing.ToolRoundFinished();
        clock.Advance(TimeSpan.FromMilliseconds(500));
        timing.ProviderAudio();
        clock.Advance(TimeSpan.FromMilliseconds(50));
        timing.ClientAudio();

        var snapshot = JsonSerializer.SerializeToElement(timing.Snapshot());
        Assert.Equal(1250, snapshot.GetProperty("commitToFirstAudioMs").GetInt64());
        var attempt = snapshot.GetProperty("latestAttempt");
        Assert.Equal(640, attempt.GetProperty("pcmBytesSentBeforeCommit").GetInt32());
        Assert.Equal(1200, attempt.GetProperty("inputEndToFirstAudioMs").GetInt64());
        Assert.Equal(400, attempt.GetProperty("toolMs").GetInt64());

        timing.BeginAttempt();
        timing.ProviderReady("transcript_recovery");
        snapshot = JsonSerializer.SerializeToElement(timing.Snapshot());
        Assert.Equal(2, snapshot.GetProperty("providerAttempts").GetInt32());
        Assert.Equal(1250, snapshot.GetProperty("commitToFirstAudioMs").GetInt64());
        attempt = snapshot.GetProperty("latestAttempt");
        Assert.Equal("transcript_recovery", attempt.GetProperty("inputMode").GetString());
        Assert.Equal(0, attempt.GetProperty("pcmBytesSentBeforeCommit").GetInt32());
        Assert.Equal(JsonValueKind.Null, attempt.GetProperty("inputEndToFirstAudioMs").ValueKind);
    }

    [Fact]
    public async Task ExplicitTextTurnCommitsTextWithoutMicrophoneFrames()
    {
        using var socket = new Socket();
        var input = new AiVoiceInput(textOnly: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const string text = "Explain 行 in 銀行在哪裡？";
        Assert.False(input.SpeechDetected.IsCompleted);
        input.Commit(Metadata, text);
        Assert.True(await input.SpeechDetected);
        Assert.Equal(0, input.ByteCount);
        Assert.Equal(text, input.Text);
        await GeminiLiveService.UploadTranscriptAsync(socket, input, input.Text!, timeout.Token);
        using var frame = JsonDocument.Parse(await socket.Sent.Reader.ReadAsync(timeout.Token));
        var content = frame.RootElement.GetProperty("clientContent");
        Assert.True(content.GetProperty("turnComplete").GetBoolean());
        var parts = content.GetProperty("turns")[0].GetProperty("parts");
        Assert.Contains("user sent the text", parts[0].GetProperty("text").GetString());
        Assert.Equal(text, parts[1].GetProperty("text").GetString());
        Assert.False(socket.Sent.Reader.TryRead(out _));
        var chunks = new List<byte[]>();
        await foreach (var chunk in input.ReadAsync(timeout.Token)) chunks.Add(chunk);
        Assert.Empty(chunks);
    }

    [Fact]
    public async Task VoiceSilenceCannotBeBypassedBySupplyingText()
    {
        var voice = new AiVoiceInput();
        Assert.Throws<InvalidDataException>(() => voice.Commit(Metadata, "invented transcript"));
        voice.Commit(Metadata);
        Assert.False(await voice.SpeechDetected);
        Assert.Null(voice.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TextRequiresNonemptyBoundedInput(string? text)
    {
        var input = new AiVoiceInput(textOnly: true);
        Assert.Throws<InvalidDataException>(() => input.Commit(Metadata, text));
        Assert.Throws<InvalidDataException>(() => input.Commit(Metadata, new string('a', AiVoiceInput.MaxTextLength + 1)));
        Assert.Throws<InvalidDataException>(() => input.Add(new byte[320]));
        Assert.False(input.Committed.IsCompleted);
        Assert.False(input.SpeechDetected.IsCompleted);
        Assert.Throws<InvalidDataException>(() => new AiVoiceInput([new("image/png", "a")], textOnly: true));
    }

    [Fact]
    public async Task ImagesArePacedWhileAudioStreamsAndCommitWaitsForAllImages()
    {
        using var socket = new Socket();
        var input = new AiVoiceInput([new("image/png", "image1"), new("image/jpeg", "image2"), new("image/png", "image3"), new("image/png", "image4")]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var upload = GeminiLiveService.UploadVoiceAsync(socket, input, timeout.Token);
        Assert.Contains("activityStart", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.Contains("image1", await socket.Sent.Reader.ReadAsync(timeout.Token));
        input.Add(new byte[320]);
        Assert.Contains("audio/pcm", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.True(clock.ElapsedMilliseconds < 900); // Voice is not waiting for remaining images.
        input.Commit(Metadata);
        long previous = 0;
        for (var index = 2; index <= 4; index++) {
            Assert.Contains("image" + index, await socket.Sent.Reader.ReadAsync(timeout.Token));
            Assert.True(clock.ElapsedMilliseconds - previous >= 900);
            previous = clock.ElapsedMilliseconds;
        }
        Assert.Contains("attached 4 images", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.Contains("activityEnd", await socket.Sent.Reader.ReadAsync(timeout.Token));
        await upload;
    }

    [Fact]
    public async Task SilentVoiceRecoveryCommitsItsTranscriptWithoutReplayingMicrophoneAudio()
    {
        using var socket = new Socket();
        var input = new AiVoiceInput();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var upload = GeminiLiveService.UploadTranscriptAsync(socket, input, "Could you help me practise?", timeout.Token, [new("model", "Hello", DateTimeOffset.UtcNow.AddDays(-3))]);
        Assert.False(upload.IsCompleted);
        input.Add(new byte[320]);
        input.Commit(Metadata);
        await upload;
        var frame = await socket.Sent.Reader.ReadAsync(timeout.Token);
        Assert.Contains("Could you help me practise?", frame);
        Assert.Contains("returning_after_days", frame);
        Assert.Contains("Pacific/Auckland", frame);
        Assert.Contains("clientContent", frame);
        Assert.Contains("\"turnComplete\":true", frame);
        Assert.DoesNotContain("realtimeInput", frame);
        Assert.False(socket.Sent.Reader.TryRead(out _));
    }
    [Fact]
    public async Task AudioFreeCompletionDoesNotDiscardTheFollowingSpokenReply()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var replyTask = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token);
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"inputTranscription":{"text":"Hello"},"outputTranscription":{"text":"Hi there"},"turnComplete":true}}""");
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQIDBA=="}}]},"turnComplete":true}}""");
        var reply = await replyTask;
        Assert.Equal("Hi there", reply.OutputText);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reply.Pcm);
    }
    [Fact]
    public async Task RecoveryCommitWaitsForReplacementTurnAfterProviderInterruption()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resets = 0;
        var captions = new List<string>();
        var task = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token,
            stream: bytes => { if (bytes is null) { resets++; captions.Clear(); } return Task.CompletedTask; },
            transcript: (role, text) => { captions.Add(role + ":" + text); return Task.CompletedTask; });
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"inputTranscription":{"text":"Hello"},"outputTranscription":{"text":"Discarded"}}}""");
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"interrupted":true,"turnComplete":true}}""");
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"outputTranscription":{"text":"Hi there"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQIDBA=="}}]},"turnComplete":true}}""");
        var reply = await task;
        Assert.Equal(1, resets);
        Assert.Equal("Hello", reply.InputText);
        Assert.Equal("Hi there", reply.OutputText);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reply.Pcm);
        Assert.Equal(new[] { "user:Hello", "model:Hi there" }, captions);
    }
    [Fact]
    public async Task RecoveryCommitsOnlyAfterRecordingWasSent()
    {
        using var socket = new Socket();
        var input = new AiVoiceInput();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upload = GeminiLiveService.UploadVoiceAsync(socket, input, timeout.Token, requireReply: true);
        Assert.Contains("activityStart", await socket.Sent.Reader.ReadAsync(timeout.Token));
        input.Add(new byte[320]);
        Assert.Contains("audio/pcm", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.False(upload.IsCompleted);
        input.Commit(Metadata);
        await upload;
        Assert.Contains("Time context", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.Contains("activityEnd", await socket.Sent.Reader.ReadAsync(timeout.Token));
        using var commit = JsonDocument.Parse(await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.True(commit.RootElement.GetProperty("clientContent").GetProperty("turnComplete").GetBoolean());
        Assert.Contains("finished recording", commit.RootElement.ToString());
    }
    [Fact]
    public async Task TimeoutAfterAudioStartedNeverReplaysTheHeardReply()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<AiLiveResponseTimeoutException>(() => GeminiLiveService.TryKeysAsync<int>(["a", "b"], (_, _) => {
            attempts++; throw new AiLiveResponseTimeoutException(canReplay: false);
        }, _ => Assert.Fail("Timeout is not quota"), default));
        Assert.Equal(1, attempts);
    }
    [Fact]
    public async Task ExplicitQuotaMessageCoolsKeyAndUsesNextServerKey()
    {
        var attempts = new List<string>();
        var cooled = new List<string>();
        var result = await GeminiLiveService.TryKeysAsync(["a", "b"], async (key, ct) => {
            attempts.Add(key);
            if (key == "a") {
                using var socket = new Socket("""{"error":{"code":400,"message":"You exceeded your current quota."}}""");
                using var response = await GeminiLiveService.ReceiveJsonAsync(socket, ct);
            }
            return "audio";
        }, key => cooled.Add(key), default);
        Assert.Equal("audio", result);
        Assert.Equal(new[] { "a", "b" }, attempts);
        Assert.Equal(new[] { "a" }, cooled);
    }
    [Fact]
    public async Task InterruptionFollowsTheFinalAudioAndTranscriptInTheSameProviderFrame()
    {
        using var socket = new Socket();
        using var frame = JsonDocument.Parse("""{"interrupted":true,"outputTranscription":{"text":"Here is my unfinished"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQIDBA=="}}]}}""");
        Assert.True(await BanteraAiEndpoints.ForwardCallContentAsync(socket, frame.RootElement, CancellationToken.None));
        var sent = new List<string>();
        while (socket.Sent.Reader.TryRead(out var item)) sent.Add(item);
        Assert.Equal(3, sent.Count);
        Assert.Contains("Here is my unfinished", sent[0]);
        Assert.Equal("interrupted", JsonDocument.Parse(sent[2]).RootElement.GetProperty("type").GetString());
    }
    [Theory]
    [InlineData("gemini-2.0-flash-live-001", null)]
    [InlineData("gemini-2.5-flash-native-audio-latest", null)]
    [InlineData("gemini-2.5-flash-native-audio-preview-12-2025", null)]
    [InlineData("gemini-3.1-flash-live-preview", null)]
    [InlineData("gemini-3.8-live", "BLOCKING")]
    [InlineData("gemini-3.8-live-extended-thinking", "NON_BLOCKING")]
    [InlineData("future-live-model", null)]
    public void ModelSetupUsesSharedNoiseSettingsAndOnlyCompatibleOptionalFields(string model, string? behavior)
    {
        foreach (var voiceMessage in new[] { false, true }) {
            var setup = JsonSerializer.SerializeToElement(GeminiLiveService.Setup(model, "prompt", voiceMessage)).GetProperty("setup");
            Assert.False(setup.TryGetProperty("proactivity", out _));
            Assert.False(setup.TryGetProperty("enableAffectiveDialog", out _));
            var extended = model == "gemini-3.8-live-extended-thinking";
            Assert.Equal(extended, setup.GetProperty("generationConfig").TryGetProperty("thinkingConfig", out var thinking));
            if (extended) Assert.Equal("low", thinking.GetProperty("thinkingLevel").GetString());
            Assert.Equal(voiceMessage, setup.GetProperty("realtimeInputConfig").GetProperty("automaticActivityDetection").GetProperty("disabled").GetBoolean());
            foreach (var tool in setup.GetProperty("tools")[0].GetProperty("functionDeclarations").EnumerateArray()) {
                Assert.Equal(behavior is not null, tool.TryGetProperty("behavior", out var actual));
                if (behavior is not null) Assert.Equal(behavior, actual.GetString());
            }
        }
    }

    [Fact]
    public async Task ExtendedThinkingKeepsReceivingAudioAfterTurnCompleteUntilStandaloneIdle()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token, requiresInteractionIdle: true);
        socket.Incoming.Writer.TryWrite("""{"interactionStatus":"IN_PROGRESS","serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQI="}}]},"turnComplete":true}}""");
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"outputTranscription":{"text":"Still here"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AwQ="}}]},"turnComplete":true}}""");
        socket.Incoming.Writer.TryWrite("""{"interaction_status":"IDLE"}""");
        var reply = await task;
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reply.Pcm);
        Assert.Equal("Still here", reply.OutputText);
    }

    [Fact]
    public void CompletionAdaptsToStatusAndDoesNotRepeatIdleOnKeepalive()
    {
        var completion = new AiLiveCompletion(false);
        bool Observe(string value) { using var json = JsonDocument.Parse(value); return completion.Observe(json.RootElement); }
        Assert.True(Observe("""{"serverContent":{"turnComplete":true}}"""));
        Assert.False(Observe("""{"serverContent":{"interactionStatus":"IN_PROGRESS"}}"""));
        Assert.False(Observe("""{"serverContent":{"turnComplete":true}}"""));
        Assert.True(Observe("""{"serverContent":{"interactionStatus":"IDLE"}}"""));
        Assert.False(Observe("{}"));
    }

    private static readonly AiClientMetadata Metadata = new(new("Pacific/Auckland", 780), null);
    [Fact]
    public async Task StreamsWhileRecordingButEndsActivityOnlyAfterSendAndCanReplay()
    {
        var input = new AiVoiceInput();
        input.Add(new byte[320]);
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upload = GeminiLiveService.UploadVoiceAsync(socket, input, timeout.Token, history: [new("user", "Earlier message", DateTimeOffset.UtcNow.AddHours(-4))]);
        Assert.Contains("activityStart", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.Contains("audio/pcm;rate=16000", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.False(upload.IsCompleted);
        Assert.False(input.Committed.IsCompleted);
        input.Add(new byte[640]);
        Assert.Contains("audio/pcm;rate=16000", await socket.Sent.Reader.ReadAsync(timeout.Token));
        input.Commit(Metadata);
        await upload;
        var clock = await socket.Sent.Reader.ReadAsync(timeout.Token);
        Assert.Contains("Pacific/Auckland", clock);
        Assert.Contains("returning_after_hours", clock);
        Assert.Contains("realtimeInput", clock);
        Assert.DoesNotContain("clientContent", clock);
        Assert.Contains("activityEnd", await socket.Sent.Reader.ReadAsync(timeout.Token));
        var replay = new List<int>();
        await foreach (var chunk in input.ReadAsync(timeout.Token)) replay.Add(chunk.Length);
        Assert.Equal(new[] { 320, 640 }, replay);
    }
    [Fact]
    public async Task CancellationDoesNotSendActivityEndOrCommit()
    {
        var input = new AiVoiceInput();
        using var socket = new Socket();
        using var stop = new CancellationTokenSource();
        var upload = GeminiLiveService.UploadVoiceAsync(socket, input, stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        Assert.False(input.Committed.IsCompleted);
        Assert.True(socket.Sent.Reader.TryRead(out var start));
        Assert.Contains("activityStart", start);
        Assert.False(socket.Sent.Reader.TryRead(out _));
    }
    [Fact]
    public void InputRejectsOversizeOddEmptyAndPostCommitAudio()
    {
        var input = new AiVoiceInput();
        Assert.Throws<InvalidDataException>(() => input.Add([]));
        Assert.Throws<InvalidDataException>(() => input.Add(new byte[3]));
        Assert.Throws<InvalidDataException>(() => input.Add(new byte[32002]));
        for (var i = 0; i < 180; i++) input.Add(new byte[32000]);
        Assert.Throws<InvalidDataException>(() => input.Add(new byte[2]));
        input.Commit(Metadata);
        Assert.Throws<InvalidDataException>(() => input.Commit(Metadata));
        Assert.Throws<InvalidDataException>(() => input.Add(new byte[320]));
    }
    [Fact]
    public async Task QuotaRetriesNextUniqueKeyButExpiryRenewsSameKey()
    {
        var attempts = new List<string>(); var cooled = new List<string>();
        var result = await GeminiLiveService.TryKeysAsync(new[] { "a", "a", "b" }, (key, _) => {
            attempts.Add(key);
            if (attempts.Count == 1) throw new AiLiveSessionExpiredException();
            if (key == "a") throw new HttpRequestException("quota", null, HttpStatusCode.TooManyRequests);
            return Task.FromResult("reply");
        }, cooled.Add, default);
        Assert.Equal("reply", result);
        Assert.Equal(new[] { "a", "a", "b" }, attempts);
        Assert.Equal(new[] { "a" }, cooled);
    }
    [Fact]
    public async Task ExpiryIsBoundedAndDoesNotCoolDownKeys()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<AiLiveSessionExpiredException>(() => GeminiLiveService.TryKeysAsync<int>(["a", "b"], (_, _) => {
            attempts++; throw new AiLiveSessionExpiredException();
        }, _ => Assert.Fail("Expiry is not quota"), default));
        Assert.Equal(3, attempts);
    }
    [Fact]
    public async Task GenericFailureAndCancellationDoNotRotateKeys()
    {
        var count = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => GeminiLiveService.TryKeysAsync<int>(["a", "b"], (_, _) => {
            count++; throw new InvalidDataException();
        }, _ => Assert.Fail("Not quota"), default));
        Assert.Equal(1, count);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GeminiLiveService.TryKeysAsync<int>(["a", "b"], (_, _) => {
            Assert.Fail("Cancelled"); return Task.FromResult(0);
        }, _ => Assert.Fail("Not quota"), cts.Token));
    }
    [Theory]
    [InlineData("{\"error\":{\"code\":429}}", true)]
    [InlineData("{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\"}}", true)]
    [InlineData("{\"error\":{\"code\":500}}", false)]
    public async Task StructuredQuotaIsDistinctFromOtherFailures(string json, bool quota)
    {
        using var socket = new Socket(json);
        if (quota) {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => GeminiLiveService.ReceiveJsonAsync(socket, default));
            Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        } else await Assert.ThrowsAsync<InvalidDataException>(() => GeminiLiveService.ReceiveJsonAsync(socket, default));
    }
    [Theory]
    [InlineData("{\"goAway\":{\"timeLeft\":\"50s\"}}")]
    [InlineData("{\"error\":{\"status\":\"DEADLINE_EXCEEDED\"}}")]
    public async Task ExpiryHasItsOwnStatus(string json)
    {
        using var socket = new Socket(json);
        await Assert.ThrowsAsync<AiLiveSessionExpiredException>(() => GeminiLiveService.ReceiveJsonAsync(socket, default));
    }
    [Theory]
    [InlineData(false, "schedule_callback")]
    [InlineData(true, "schedule_callback")]
    [InlineData(false, "send_emojis")]
    [InlineData(true, "send_emojis")]
    [InlineData(false, "display_formatted_text")]
    [InlineData(true, "display_formatted_text")]
    public async Task ToolTurnCompletionWaitsForSpokenConfirmation(bool preamble, string toolName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new Socket();
        const string audio = "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"mimeType\":\"audio/pcm;rate=24000\",\"data\":\"AQI=\"}}]}}}";
        if (preamble) socket.Incoming.Writer.TryWrite(audio);
        socket.Incoming.Writer.TryWrite(JsonSerializer.Serialize(new { toolCall = new { functionCalls = new[] { new { id = "tool", name = toolName, args = new { } } } } }));
        socket.Incoming.Writer.TryWrite("{\"serverContent\":{\"turnComplete\":true}}");
        var invoked = 0;
        var task = GeminiLiveService.ReadReplyAsync(socket, default, _ => {
            invoked++; return Task.FromResult<object>(new {status = "scheduled", delivered = true});
        }, timeout.Token);
        Assert.Contains("functionResponses", await socket.Sent.Reader.ReadAsync(timeout.Token));
        Assert.False(task.IsCompleted);
        socket.Incoming.Writer.TryWrite(audio);
        socket.Incoming.Writer.TryWrite("{\"serverContent\":{\"outputTranscription\":{\"text\":\"I will call you back.\"},\"turnComplete\":true}}");
        var reply = await task;
        Assert.Equal(1, invoked);
        Assert.Equal(preamble ? 4 : 2, reply.Pcm.Length);
        Assert.Equal("I will call you back.", reply.OutputText);
    }
    [Fact]
    public async Task StalledReplyRenewsOnceWithoutCoolingOrRotatingKey()
    {
        var attempts = new List<string>();
        var result = await GeminiLiveService.TryKeysAsync(["a", "b"], (string key, CancellationToken _) => {
            attempts.Add(key);
            if (attempts.Count == 1) throw new AiLiveResponseTimeoutException();
            return Task.FromResult("audio");
        }, _ => Assert.Fail("A stalled reply is not quota"), default);
        Assert.Equal("audio", result);
        Assert.Equal(new[] { "a", "a" }, attempts);
        var count = 0;
        await Assert.ThrowsAsync<AiLiveResponseTimeoutException>(() => GeminiLiveService.TryKeysAsync<int>(["a", "b"], (_, _) => {
            count++; throw new AiLiveResponseTimeoutException();
        }, _ => Assert.Fail("Not quota"), default));
        Assert.Equal(2, count);
    }
    [Fact]
    public async Task ReplyDeadlineStartsAtCommitAndAudioProgressExtendsIt()
    {
        var clock = new WatchdogClock();
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var watchdog = new AiReplyWatchdog(commit.Task, default, TimeSpan.FromMilliseconds(200), clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(watchdog.Token.IsCancellationRequested);
        commit.SetResult();
        await clock.FirstArmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        watchdog.Progress();
        clock.Advance(TimeSpan.FromMilliseconds(130));
        Assert.False(watchdog.Token.IsCancellationRequested);
        clock.Advance(TimeSpan.FromMilliseconds(69));
        Assert.False(watchdog.TimedOut);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.TimedOut);
    }
    [Fact]
    public async Task BufferedSpeechDoesNotTripIdleDeadlineWhileWaitingForTurnCompletion()
    {
        var clock = new WatchdogClock();
        await using var watchdog = new AiReplyWatchdog(Task.CompletedTask, default, TimeSpan.FromMilliseconds(100), clock);
        watchdog.AudioProgress(48000); // One second of audio delivered instantly.
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.False(watchdog.TimedOut);
        watchdog.Progress(); // A tool response must not shorten the playback allowance.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.False(watchdog.TimedOut);
        clock.Advance(TimeSpan.FromMilliseconds(649));
        Assert.False(watchdog.TimedOut);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.TimedOut); // A genuinely missing completion remains bounded.
    }

    [Fact]
    public async Task PlaybackAllowanceResetsBetweenAttemptsAndParentCancellationStillWins()
    {
        using var parent = new CancellationTokenSource();
        var clock = new WatchdogClock();
        await using var watchdog = new AiReplyWatchdog(Task.CompletedTask, parent.Token, TimeSpan.FromMilliseconds(100), clock);
        watchdog.AudioProgress(48000 * 60);
        watchdog.ResetAudio();
        clock.Advance(TimeSpan.FromMilliseconds(99));
        Assert.False(watchdog.TimedOut);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.TimedOut);
        await using var second = new AiReplyWatchdog(Task.CompletedTask, parent.Token, timeProvider: clock);
        second.AudioProgress(48000 * 60);
        await parent.CancelAsync();
        Assert.True(second.Token.IsCancellationRequested);
        Assert.False(second.TimedOut);
    }

    [Fact]
    public async Task ParentCancellationIsNotAStalledProvider()
    {
        using var parent = new CancellationTokenSource();
        await using var watchdog = new AiReplyWatchdog(Task.CompletedTask, parent.Token);
        await parent.CancelAsync();
        Assert.False(watchdog.TimedOut);
    }

    [Fact]
    public async Task DefaultDeadlineAndTinyKeepalivesRetainTheTwentySecondLimit()
    {
        var clock = new WatchdogClock();
        await using var watchdog = new AiReplyWatchdog(Task.CompletedTask, default, timeProvider: clock);
        clock.Advance(TimeSpan.FromMilliseconds(19999));
        watchdog.AudioProgress(2);
        Assert.False(watchdog.TimedOut);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(watchdog.TimedOut);
    }

    [Fact]
    public async Task DisposingBeforeSendDisarmsTheTimerAndDoesNotWaitForRecording()
    {
        var clock = new WatchdogClock();
        var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdog = new AiReplyWatchdog(recording.Task, default, timeProvider: clock);
        await watchdog.DisposeAsync();
        recording.SetResult();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(clock.FirstArmed.Task.IsCompleted);
    }

    // Advance elapsed time and deadlines together. Real 100 ms sleeps on a busy
    // runner can overshoot by a second and falsely report a watchdog regression.
    private sealed class WatchdogClock : TimeProvider
    {
        private long ticks;
        private readonly List<Deadline> timers = [];
        public TaskCompletionSource FirstArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Deadline(this, callback, state);
            timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(TimeSpan elapsed)
        {
            var target = checked(ticks + elapsed.Ticks);
            while (timers.Where(t => t.Due <= target).OrderBy(t => t.Due).FirstOrDefault() is { } next) {
                ticks = next.Due;
                next.Due = long.MaxValue;
                next.Fire();
            }
            ticks = target;
        }
        private sealed class Deadline(WatchdogClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; set; } = long.MaxValue;
            private bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed) return false;
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.ticks + dueTime.Ticks;
                if (dueTime != Timeout.InfiniteTimeSpan) clock.FirstArmed.TrySetResult();
                return true;
            }
            public void Fire() { if (!disposed) callback(state); }
            public void Dispose() { disposed = true; Due = long.MaxValue; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    [Theory]
    [InlineData("Resource exhausted. Please try again later.", true)]
    [InlineData("Quota exceeded for concurrent sessions", true)]
    [InlineData("Rate limit exceeded", true)]
    [InlineData("RESOURCE_EXHAUSTED", true)]
    [InlineData("Deadline expired before operation could complete", false)]
    [InlineData("Internal server error", false)]
    public void CloseReasonsDistinguishQuotaFromSessionOrServiceErrors(string reason, bool quota) =>
        Assert.Equal(quota, GeminiLiveService.IsQuotaCloseReason(reason));

    [Fact]
    public async Task TranscriptFragmentsArriveBeforeCompletionAndFinalTextMatches()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fragments = new List<(string Role, string Text)>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token, transcript: (role, text) => {
            fragments.Add((role, text)); first.TrySetResult(); return Task.CompletedTask;
        });
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"outputTranscription":{"text":"Hello "}}}""");
        await first.Task.WaitAsync(timeout.Token);
        Assert.False(task.IsCompleted);
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"inputTranscription":{"text":"Hi"},"outputTranscription":{"text":"there"},"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQI="}}]},"turnComplete":true}}""");
        var reply = await task;
        Assert.Equal("Hello there", reply.OutputText);
        Assert.Equal(new[] { ("model", "Hello "), ("user", "Hi"), ("model", "there") }, fragments);
    }
    [Fact]
    public async Task PreCommitTranscriptsStayBufferedWithoutBlockingQuotaDetection()
    {
        using var socket = new Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = GeminiLiveService.ReadReplyAsync(socket, default, null, timeout.Token,
            uploaded: upload.Task, transcript: (_, _) => { Assert.Fail("Not committed"); return Task.CompletedTask; });
        socket.Incoming.Writer.TryWrite("""{"serverContent":{"inputTranscription":{"text":"private unfinished recording"}}}""");
        socket.Incoming.Writer.TryWrite("""{"error":{"code":429}}""");
        await Assert.ThrowsAsync<HttpRequestException>(() => task);
    }
    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"streamTranscripts\":false}", false)]
    [InlineData("{\"streamTranscripts\":true}", true)]
    [InlineData("{\"streamTranscripts\":\"true\"}", false)]
    public void TranscriptFramesRequireExplicitClientSupport(string start, bool expected)
    {
        using var json = JsonDocument.Parse(start);
        Assert.Equal(expected, AiVoiceMessageEndpoint.WantsTranscripts(json.RootElement));
    }

    private sealed class Socket(string? incoming = null) : WebSocket
    {
        public Channel<string> Incoming { get; } = Channel.CreateUnbounded<string>();
        public Channel<string> Sent { get; } = Channel.CreateUnbounded<string>();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public override Task SendAsync(ArraySegment<byte> bytes, WebSocketMessageType t, bool e, CancellationToken ct) {
            Sent.Writer.TryWrite(Encoding.UTF8.GetString(bytes)); return Task.CompletedTask;
        }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) {
            var bytes = Encoding.UTF8.GetBytes(incoming ?? await Incoming.Reader.ReadAsync(ct)); bytes.AsSpan().CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }
    }
}
