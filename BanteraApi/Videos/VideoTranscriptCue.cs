using System.Text.Json.Serialization;

namespace BanteraApi.Videos;

public sealed record VideoTranscriptCue(
    int Index,
    int StartMs,
    int EndMs,
    string Text)
{
    // Optional for existing recordings. A turn spans consecutive cues by the same speaker.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SpeakerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TurnId { get; init; }
}
