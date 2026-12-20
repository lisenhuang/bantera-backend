using BanteraApi.Videos;

namespace BanteraApi.Gemini;

/// <summary>Speaker IDs come from the script. Each change of speaker starts a new turn.</summary>
internal static class DialogueTurns
{
    private readonly record struct Turn(int SpeakerId, int TurnId);

    private static Turn[]? LineTurns(IReadOnlyList<DialogueLine> lines)
    {
        var turns = new Turn[lines.Count];
        var id = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var speaker = lines[i].Speaker switch { "Speaker1" => 1, "Speaker2" => 2, _ => 0 };
            if (speaker == 0) return null;
            if (i == 0 || turns[i - 1].SpeakerId != speaker) id++;
            turns[i] = new Turn(speaker, id);
        }
        return id >= 2 ? turns : null;
    }

    // Match all fragments in order. Never search for repeated text out of order
    // or assign a fragment that crosses a change of speaker.
    private static Turn[]? Match(IReadOnlyList<DialogueLine> lines, Turn[] turns, IEnumerable<string> fragments)
    {
        var script = lines.Select((line, i) => (Turn: turns[i], line.Text))
            .GroupBy(l => l.Turn)
            .Select(g => (Turn: g.Key, Text: string.Concat(g.Select(l => WordTimingAligner.NormalizeKey(l.Text)))))
            .ToArray();
        if (script.Any(t => t.Text.Length == 0)) return null;

        var result = new List<Turn>();
        var index = 0;
        var offset = 0;
        foreach (var fragment in fragments)
        {
            var key = WordTimingAligner.NormalizeKey(fragment);
            if (key.Length == 0)
            {
                // Standalone punctuation belongs to its preceding word.
                result.Add(result.Count == 0 ? turns[0] : result[^1]);
                continue;
            }
            if (index >= script.Length || !script[index].Text.AsSpan(offset).StartsWith(key, StringComparison.Ordinal))
                return null;
            result.Add(script[index].Turn);
            offset += key.Length;
            if (offset == script[index].Text.Length)
            {
                index++;
                offset = 0;
            }
        }
        return index == script.Length ? result.ToArray() : null;
    }

    public static VideoTranscriptCue[] ForStorage(IReadOnlyList<DialogueLine> lines, IReadOnlyList<VideoTranscriptCueRecord> cues)
    {
        // Main cues correspond to display lines directly. Short cues can split a line.
        var turns = LineTurns(lines);
        if (turns is not null && !lines.Select(l => l.Text).SequenceEqual(cues.Select(c => c.Text)))
            turns = Match(lines, turns, cues.Select(c => c.Text));

        return cues.Select((c, i) => new VideoTranscriptCue(c.Index, c.StartMs, c.EndMs, c.Text)
        {
            SpeakerId = turns?[i].SpeakerId,
            TurnId = turns?[i].TurnId,
        }).ToArray();
    }

    // A phone or an editor may retime a generated lesson without sending IDs.
    // Only carry over known identities when the new track still fits every turn.
    public static IReadOnlyList<VideoTranscriptCue> Retimed(
        IReadOnlyList<VideoTranscriptCue> previous, IReadOnlyList<VideoTranscriptCue> cues)
    {
        // The client may echo IDs from before a merge or split. Only trust IDs
        // reconstructed from the stored track, even for an older lesson.
        IReadOnlyList<VideoTranscriptCue> WithoutLabels() =>
            cues.Any(c => c.SpeakerId != null || c.TurnId != null)
                ? cues.Select(c => c with { SpeakerId = null, TurnId = null }).ToArray()
                : cues;
        if (previous.Count == 0 || previous.Any(c => c.SpeakerId is not (1 or 2))) return WithoutLabels();
        var lines = previous.Select(c => new DialogueLine($"Speaker{c.SpeakerId}", c.Text)).ToArray();
        var turns = LineTurns(lines);
        if (turns is null || (previous.Any(c => c.TurnId != null) &&
            previous.Where((c, i) => c.TurnId != turns[i].TurnId).Any())) return WithoutLabels();
        var matched = Match(lines, turns, cues.Select(c => c.Text));
        return matched is null ? WithoutLabels() : cues.Select((c, i) => c with
        {
            SpeakerId = matched[i].SpeakerId,
            TurnId = matched[i].TurnId,
        }).ToArray();
    }

    // Verbatim mode can split a script line into several sentences. Apply the
    // original identities before splitting, even if the voice tags are absent.
    public static IReadOnlyList<TranscribedWord>? LabelWords(
        IReadOnlyList<DialogueLine> lines, IReadOnlyList<TranscribedWord> words)
    {
        var turns = LineTurns(lines);
        if (turns is null) return null;
        var matched = Match(lines, turns, words.Select(w => w.Text));
        if (matched is not null)
            return words.Select((w, i) => w with { Speaker = $"Speaker{matched[i].SpeakerId}" }).ToArray();

        // With identical text, failure means a timestamp spans a speaker change.
        // Voice tags cannot split that timestamp safely.
        if (string.Concat(lines.Select(l => WordTimingAligner.NormalizeKey(l.Text))) ==
            string.Concat(words.Select(w => WordTimingAligner.NormalizeKey(w.Text)))) return null;

        // Spoken wording can differ (e.g. "7" vs "seven"). The transcriber uses
        // arbitrary voice names. Require two voices and the same sequence of changes.
        var script = turns.Distinct().ToArray();
        var voices = new Dictionary<string, int>();
        var result = new List<TranscribedWord>(words.Count);
        var index = 0;
        string? previous = null;
        foreach (var word in words)
        {
            if (WordTimingAligner.Tokenize([word.Text]).Count > 0)
            {
                if (string.IsNullOrWhiteSpace(word.Speaker)) return null;
                if (previous != null && previous != word.Speaker) index++;
                if (index >= script.Length) return null;
                var speaker = script[index].SpeakerId;
                if (voices.TryGetValue(word.Speaker, out var existing) && existing != speaker) return null;
                voices[word.Speaker] = speaker;
                previous = word.Speaker;
            }
            result.Add(word with { Speaker = $"Speaker{script[index].SpeakerId}" });
        }
        return voices.Count == 2 && index == script.Length - 1 ? result : null;
    }
}
