using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BanteraApi.Audio;
using BanteraApi.OpenAi;
using BanteraApi.Diagnostics;
using Microsoft.Extensions.Options;

namespace BanteraApi.Gemini;

public partial class GeminiService(
    IHttpClientFactory httpClientFactory,
    IOptions<GeminiSettings> options,
    AiModelSettingsService modelSettings,
    GeminiKeyHealthService keyHealth,
    GeminiVoiceCatalog voiceCatalog,
    Mp3Encoder mp3Encoder,
    AiPipelineEventRecorder events,
    IDialogueDurationPlanner durationPlanner,
    ILogger<GeminiService> logger,
    ChatGptSubscriptionClient? chatGpt = null,
    IHttpContextAccessor? requestContext = null)
{
    // Generation jobs set an explicit owner; other authenticated AI endpoints
    // (summary, correction and admin tools) use the requesting account.
    internal Guid? RequestUserId => events.CurrentUserId ??
        (Guid.TryParse(requestContext?.HttpContext?.User.FindFirst("sub")?.Value, out var id) ? id : null);
    private readonly AsyncLocal<bool> practiceAudioRequest = new();
    private readonly AsyncLocal<bool> dialogueAudioRequest = new();
    private const string LatestNewsScenarioId = "latest_news";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly Regex TokenRegex = new(@"[\p{L}\p{N}']+", RegexOptions.Compiled);
    private static readonly HashSet<char> ApprovedShortCueBoundaryPunctuation =
    [
        ',', ';', ':', '.', '?', '!', '\u2026', // ... and ellipsis
        '\u3001', '\u3002', '\uff0c', '\uff1f', '\uff01', '\uff1b', '\uff1a'
    ];
    private static readonly HashSet<string> NonBoundaryAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "dr",
        "mr",
        "mrs",
        "ms",
        "prof",
        "sr",
        "jr",
        "st",
        "m",
        "mme",
        "mlle",
        "sra",
        "dra",
        "dott",
        "sig",
        "sig.ra",
        "z.b",
        "bzw",
        "ca",
        "e.g",
        "i.e",
        "etc",
    };

    private const string SpokenCantoneseInstruction = "Use natural spoken Cantonese vocabulary and grammar throughout. Simplify within Cantonese; do not replace Cantonese wording or grammar with Mandarin or standard written Chinese to make the dialogue easier. Everyday Cantonese forms such as 食、咩、咩嘢、唔、冇、喺、係、佢、我哋 and 咗 are normal vocabulary and grammar, not difficult slang to avoid. Use them where natural without forcing them into every line. A simple natural question is 你想食咩？ rather than 你想吃什麼？. Preserve natural grammatical particles and spoken phrasing at every difficulty level.";

    private static readonly Dictionary<string, string> AccentInstructions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mi-NZ"] = "Write the dialogue entirely in natural te reo Māori as spoken in Aotearoa New Zealand. Use correct macrons (ā, ē, ī, ō, ū) and natural Māori vocabulary and grammar. Do not substitute New Zealand English.",
        ["en-AU"] = "Write the dialogue STRICTLY in Australian English, using Australian spelling and everyday Australian wording. Keep the language plain and widely understood — do NOT lean on Australian slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use New Zealand, British, or American English.",
        ["en-CA"] = "Write the dialogue STRICTLY in Canadian English, using Canadian spelling and everyday Canadian wording. Keep the language plain and widely understood — do NOT lean on Canadian slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use American or British English.",
        ["en-IN"] = "Write the dialogue STRICTLY in Indian English, using everyday wording and sentence rhythm that read naturally in India. Keep the language plain and widely understood — do NOT lean on Indian English idioms or stock phrases, and do not make regional expressions a feature of the conversation. Do NOT use British, American, or Australian English.",
        ["en-IE"] = "Write the dialogue STRICTLY in Irish English, using everyday wording that reads naturally in Ireland. Keep the language plain and widely understood — do NOT lean on Irish slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use British or American English.",
        ["en-NZ"] = "Write the dialogue STRICTLY in New Zealand English, using everyday wording that reads naturally in New Zealand. Keep the language plain and widely understood — do NOT lean on Kiwi slang or idioms, and do not make regional expressions a feature of the conversation. This is NOT Australian English.",
        ["en-SG"] = "Write the dialogue STRICTLY in Singapore English, using everyday wording that reads naturally in Singapore. Keep the language plain, clear, and conversational — do NOT lean on Singlish slang or sentence-final particles, and do not make regional expressions a feature of the conversation.",
        ["en-ZA"] = "Write the dialogue STRICTLY in South African English, using everyday wording that reads naturally in South Africa. Keep the language plain and widely understood — do NOT lean on South African slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use British, Australian, or American wording as the dominant voice.",
        ["en-GB"] = "Write the dialogue STRICTLY in British English, using British spelling and everyday British wording. Keep the language plain and widely understood — do NOT lean on British slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use American or Australian English.",
        ["en-US"] = "Write the dialogue STRICTLY in US American English, using American spelling and everyday American wording. Keep the language plain and widely understood — do NOT lean on American slang or idioms, and do not make regional expressions a feature of the conversation. Do NOT use British, Australian, or any other English variant.",
        ["yue-CN"] = "Write the dialogue entirely in natural spoken Cantonese as used in Guangdong, China mainland. Use Chinese characters and wording appropriate to this regional variety. " + SpokenCantoneseInstruction,
        ["zh-CN"] = "Write the dialogue entirely in Mandarin Chinese for China mainland (简体中文). Keep it natural and conversational.",
        ["zh-HK"] = "Write the dialogue entirely in natural spoken Hong Kong Cantonese using Traditional Chinese characters (繁體中文). " + SpokenCantoneseInstruction,
        ["zh-TW"] = "Write the dialogue entirely in natural Chinese for Taiwan (繁體中文), using wording that fits Taiwanese Mandarin usage.",
        ["fr-BE"] = "Write the dialogue entirely in French for Belgium. Keep it natural and conversational, with wording that fits Belgian French when relevant.",
        ["fr-CA"] = "Write the dialogue entirely in French for Canada. Keep it natural and conversational, with wording that fits Canadian French when relevant.",
        ["fr-FR"] = "Write the dialogue entirely in French for France. Keep it natural and conversational.",
        ["fr-CH"] = "Write the dialogue entirely in French for Switzerland. Keep it natural and conversational, with wording that fits Swiss French when relevant.",
        ["de-AT"] = "Write the dialogue entirely in German for Austria. Keep it natural and conversational, with wording that fits Austrian German when relevant.",
        ["de-DE"] = "Write the dialogue entirely in German for Germany. Keep it natural and conversational.",
        ["de-CH"] = "Write the dialogue entirely in German for Switzerland. Keep it natural and conversational, with wording that fits Swiss Standard German when relevant.",
        ["it-IT"] = "Write the dialogue entirely in Italian for Italy. Keep it natural and conversational.",
        ["it-CH"] = "Write the dialogue entirely in Italian for Switzerland. Keep it natural and conversational, with wording that fits Swiss Italian when relevant.",
        ["ja-JP"] = "Write the dialogue entirely in Japanese (日本語) for Japan. Keep it natural and conversational.",
        ["ko-KR"] = "Write the dialogue entirely in Korean (한국어) for South Korea. Keep it natural and conversational.",
        ["pt-BR"] = "Write the dialogue entirely in Portuguese for Brazil. Keep it natural and conversational, with Brazilian usage.",
        ["pt-PT"] = "Write the dialogue entirely in Portuguese for Portugal. Keep it natural and conversational, with European Portuguese usage.",
        ["es-CL"] = "Write the dialogue entirely in Spanish for Chile. Keep it natural and conversational, with wording that fits Chilean Spanish when relevant.",
        ["es-MX"] = "Write the dialogue entirely in Spanish for Mexico. Keep it natural and conversational, with wording that fits Mexican Spanish when relevant.",
        ["es-ES"] = "Write the dialogue entirely in Spanish for Spain. Keep it natural and conversational, with wording that fits Spain Spanish when relevant.",
        ["es-US"] = "Write the dialogue entirely in Spanish for the United States. Keep it natural and conversational, using neutral US Spanish that feels natural for Spanish speakers in the United States.",
    };

    // Accent instructions injected into the TTS content so Gemini speaks the right accent.
    private static readonly Dictionary<string, string> TtsAccentInstructions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mi-NZ"] = "Both speakers must speak natural te reo Māori with authentic Māori pronunciation. Respect vowel length marked by macrons and pronounce Māori words naturally. Speak only the Māori dialogue, without English translations.",
        ["en-AU"] = "Both speakers must use a natural, authentic Australian accent throughout. Do not use New Zealand, British, or American accents.",
        ["en-CA"] = "Both speakers must use a natural, authentic Canadian English accent throughout.",
        ["en-IN"] = "Both speakers MUST use a very strong, heavily pronounced Indian English accent throughout — this is the most important instruction. The accent must be unmistakably, intensely Indian: use the characteristic retroflex consonants (t and d sounds produced with the tongue curled back), clear syllable-timed rhythm where every syllable is given equal weight with no reduction, strong and distinctive intonation with rising tones, prominent Indian English vowel sounds, and the hallmark stress patterns of Indian English speakers. The accent must be thick and very prominent — not mild, not moderate, not 'slightly Indian'. Do not use British, American, or Australian accents under any circumstances.",
        ["en-IE"] = "Both speakers must use a natural, authentic Irish English accent throughout.",
        ["en-NZ"] = "Both speakers must use a natural, authentic New Zealand English accent throughout. Do not use Australian accents.",
        ["en-SG"] = "Both speakers must use a natural, authentic Singapore English accent throughout.",
        ["en-ZA"] = "Both speakers must use a natural, authentic South African English accent throughout.",
        ["en-GB"] = "Both speakers must use a natural, authentic British English accent throughout. Do not use Australian, American, or New Zealand accents.",
        ["en-US"] = "Both speakers must use a natural, authentic US American accent throughout. Do not use Australian, British, or New Zealand accents.",
        ["yue-CN"] = "Both speakers must speak Cantonese (not Mandarin) throughout, with a natural Guangdong accent.",
        ["zh-HK"] = "Both speakers must speak Cantonese (not Mandarin) throughout, with a natural Hong Kong accent.",
        ["zh-TW"] = "Both speakers must speak Mandarin with a natural Taiwanese accent throughout.",
        ["zh-CN"] = "Both speakers must speak standard Mandarin (Putonghua) with a natural mainland China accent throughout.",
        ["pt-PT"] = "Both speakers must use a natural European Portuguese accent from Portugal throughout. Do not use a Brazilian accent.",
        ["pt-BR"] = "Both speakers must use a natural Brazilian Portuguese accent throughout. Do not use a European Portuguese accent.",
        ["es-ES"] = "Both speakers must use a natural accent from Spain (Castilian Spanish) throughout. Do not use a Latin American accent.",
        ["fr-CA"] = "Both speakers must use a natural Québécois / Canadian French accent throughout. Do not use a France French accent.",
    };

    private static readonly Dictionary<string, string> NewsFocusByLocale = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en-AU"] = "Australia",
        ["en-CA"] = "Canada",
        ["en-IN"] = "India",
        ["en-IE"] = "Ireland",
        ["en-NZ"] = "New Zealand",
        ["en-SG"] = "Singapore",
        ["en-ZA"] = "South Africa",
        ["en-GB"] = "the United Kingdom",
        ["en-US"] = "the United States",
        ["yue-CN"] = "China mainland",
        ["zh-CN"] = "China mainland",
        ["zh-HK"] = "Hong Kong",
        ["zh-TW"] = "Taiwan",
        ["fr-BE"] = "Belgium",
        ["fr-CA"] = "Canada",
        ["fr-FR"] = "France",
        ["fr-CH"] = "Switzerland",
        ["de-AT"] = "Austria",
        ["de-DE"] = "Germany",
        ["de-CH"] = "Switzerland",
        ["it-IT"] = "Italy",
        ["it-CH"] = "Switzerland",
        ["ja-JP"] = "Japan",
        ["ko-KR"] = "South Korea",
        ["pt-BR"] = "Brazil",
        ["pt-PT"] = "Portugal",
        ["es-CL"] = "Chile",
        ["es-MX"] = "Mexico",
        ["es-ES"] = "Spain",
        ["es-US"] = "the United States",
    };

    // Voice library — each voice tagged by gender and style keywords.
    // The text model describes character style; backend scores and picks the best match.
    private record VoiceProfile(string Name, string Gender, string[] Styles);

    private static readonly VoiceProfile[] VoiceLibrary =
    [
        // Female voices
        new("Kore",         "female", ["warm", "gentle"]),
        new("Aoede",        "female", ["friendly", "bright", "youthful"]),
        new("Leda",         "female", ["warm", "conversational"]),
        new("Callirrhoe",   "female", ["gentle", "sincere"]),
        new("Autonoe",      "female", ["energetic", "playful", "expressive"]),
        new("Despina",      "female", ["cheerful", "youthful", "playful"]),
        new("Erinome",      "female", ["calm", "gentle", "refined"]),
        new("Laomedeia",    "female", ["professional", "authoritative", "articulate"]),
        new("Pulcherrima",  "female", ["playful", "charming", "expressive"]),
        new("Vindemiatrix", "female", ["professional", "authoritative", "crisp"]),
        new("Sulafat",      "female", ["warm", "expressive", "melodic"]),
        // Male voices
        new("Puck",          "male", ["playful", "witty", "youthful"]),
        new("Charon",        "male", ["authoritative", "calm", "mature"]),
        new("Fenrir",        "male", ["authoritative", "intense", "confident"]),
        new("Orus",          "male", ["professional", "steady", "calm"]),
        new("Zephyr",        "male", ["playful", "friendly", "youthful"]),
        new("Enceladus",     "male", ["authoritative", "serious", "mature"]),
        new("Iapetus",       "male", ["professional", "neutral", "calm"]),
        new("Umbriel",       "male", ["gentle", "calm", "reflective"]),
        new("Algieba",       "male", ["confident", "expressive", "smooth"]),
        new("Algenib",       "male", ["energetic", "crisp", "youthful"]),
        new("Rasalgethi",    "male", ["warm", "mature", "sincere"]),
        new("Achernar",      "male", ["youthful", "energetic", "playful"]),
        new("Alnilam",       "male", ["professional", "neutral", "steady"]),
        new("Schedar",       "male", ["warm", "friendly", "sincere"]),
        new("Gacrux",        "male", ["authoritative", "commanding", "mature"]),
        new("Achird",        "male", ["friendly", "warm", "casual"]),
        new("Zubenelgenubi", "male", ["calm", "gentle", "thoughtful"]),
        new("Sadachbia",     "male", ["professional", "composed", "neutral"]),
        new("Sadaltager",    "male", ["expressive", "smooth", "confident"]),
    ];

    // Pick the voice that best matches gender + style. Excludes `exclude` to avoid duplicates.
    private static string PickVoice(string gender, string[] styles, string? exclude = null)
    {
        var candidates = VoiceLibrary
            .Where(v => v.Gender == gender && v.Name != exclude)
            .ToArray();

        if (candidates.Length == 0)
            throw new InvalidOperationException($"No {gender} voice is available for dialogue generation.");

        // Score by how many requested styles each voice has, with a random tiebreak.
        return candidates
            .Select(v => (v.Name, Score: styles.Count(s => v.Styles.Contains(s, StringComparer.OrdinalIgnoreCase))))
            .OrderByDescending(x => x.Score)
            .ThenBy(_ => Random.Shared.Next())
            .First().Name;
    }

    private static (string Voice1, string Voice2) PickVoices(string gender1, string[] styles1, string gender2, string[] styles2)
    {
        var v1 = PickVoice(gender1, styles1);
        var v2 = PickVoice(gender2, styles2, exclude: v1);
        return (v1, v2);
    }

    private static bool IsLatestNewsScenario(string? scenarioId) =>
        string.Equals(scenarioId, LatestNewsScenarioId, StringComparison.OrdinalIgnoreCase);

    private static string TruncateForLog(string? value, int maxLength = 1200)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength
            ? trimmed
            : $"{trimmed[..maxLength]}...";
    }

    private static string ResolveNewsFocus(string language, string languageCode)
    {
        var normalizedCode = languageCode.Trim();
        if (NewsFocusByLocale.TryGetValue(normalizedCode, out var mapped))
            return mapped;

        var parts = normalizedCode.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && NewsFocusByLocale.TryGetValue(parts[0], out mapped))
            return mapped;

        if (parts.Length > 1)
        {
            var region = parts[^1];
            if (region.Equals("UK", StringComparison.OrdinalIgnoreCase))
                region = "GB";

            if (region.Length == 2)
            {
                try
                {
                    return new RegionInfo(region.ToUpperInvariant()).EnglishName;
                }
                catch
                {
                    // Fall through to language-based fallback.
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(language))
            return $"the region most closely associated with {language.Trim()}";

        return $"the region implied by locale '{languageCode}'";
    }

    private GeminiSettings Settings => options.Value;

    public async Task<GeneratedDialogue> GenerateDialogueAsync(
        string language,
        string languageCode,
        string scenario,
        int durationSeconds,
        string? scenarioId = null,
        string? nativeLanguage = null,
        string? nativeLanguageCode = null,
        bool useWebSearchForCustom = false,
        CancellationToken cancellationToken = default,
        GeminiTestSession? testSession = null,
        string? level = null)
    {
        var effectiveLevel = AudioLevels.ForGeneration(level);
        var models = await modelSettings.GetAsync(cancellationToken);
        var durationPlan = await durationPlanner.CreateAsync(languageCode, durationSeconds, effectiveLevel,
            testSession?.AudioModel ?? models.AudioModel, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var dialogue = await GenerateDialogueDraftAsync(language, languageCode, scenario, durationSeconds,
            durationPlan, scenarioId, nativeLanguage, nativeLanguageCode,
            useWebSearchForCustom, cancellationToken, testSession, effectiveLevel);
        var units = durationPlan.Count(dialogue.Lines);
        if (units == 0)
            throw new InvalidOperationException("The generated dialogue contained no spoken text.");

        // Duration is a writing target, not a reason to rewrite or reject a valid script.
        await events.RecordAsync(AiPipelineSeverity.Info,
            "dialogue", "script_duration_checked", "Recorded estimated script duration; proceeding without length corrections.",
            new { draft = 1, maxDrafts = 1, durationPlan.RequestedSeconds, durationPlan.TargetUnits,
                durationPlan.MinimumUnits, durationPlan.MaximumUnits, durationPlan.UnitName,
                durationPlan.UnitsPerMinute, durationPlan.RateSource, durationPlan.HistorySampleCount,
                units, estimatedSeconds = durationPlan.EstimateSeconds(units), accepted = true,
                withinTargetRange = durationPlan.IsAcceptable(units), diagnosticOnly = true });
        return dialogue with { DurationPlan = durationPlan, Level = effectiveLevel };
    }

    private async Task<GeneratedDialogue> GenerateDialogueDraftAsync(
        string language,
        string languageCode,
        string scenario,
        int durationSeconds,
        DialogueDurationPlan durationPlan,
        string? scenarioId = null,
        string? nativeLanguage = null,
        string? nativeLanguageCode = null,
        bool useWebSearchForCustom = false,
        CancellationToken cancellationToken = default,
        GeminiTestSession? testSession = null,
        string? level = null)
    {
        var effectiveLevel = AudioLevels.ForGeneration(level);
        var accentInstruction = AccentInstructions.GetValueOrDefault(languageCode,
            $"Write the dialogue naturally in the appropriate language for locale '{languageCode}'.");

        // Cantonese's spoken-language identity must survive the Advanced override.
        var isCantonese = languageCode.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
            || languageCode.Equals("yue-CN", StringComparison.OrdinalIgnoreCase);
        if (effectiveLevel == AudioLevels.Advanced && !isCantonese)
        {
            var localeName = LearningLanguageCatalog.Items.FirstOrDefault(
                item => item.Identifier.Equals(languageCode, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? language;
            accentInstruction = $"Write the dialogue STRICTLY in {localeName} for locale '{languageCode}'. Use regional spelling, grammar, and natural word choice. Do not switch to another regional variety or stereotype the accent.";
        }

        var durationLabel = durationSeconds < 60
            ? $"{durationSeconds} seconds"
            : durationSeconds == 60 ? "1 minute"
            : durationSeconds % 60 == 0 ? $"{durationSeconds / 60} minutes"
            : $"{durationSeconds / 60} minutes {durationSeconds % 60} seconds";

        var useGoogleSearch = IsLatestNewsScenario(scenarioId)
            || (useWebSearchForCustom && !string.IsNullOrWhiteSpace(scenario));
        var models = await modelSettings.GetAsync(cancellationToken);
        var textModel = testSession?.TextModel ?? (useGoogleSearch ? models.SearchModel ?? AiSearchPolicy.GeminiModel : models.TextModel);
        var fallbackTextModel = useGoogleSearch ? models.FallbackSearchModel : models.FallbackTextModel;
        var todayUtc = DateTime.UtcNow.Date;
        var recentStartUtc = DateTime.UtcNow.AddDays(-1);
        var requestedNewsCount = Math.Max(1, durationSeconds / 60);
        var newsFocus = ResolveNewsFocus(language, languageCode);
        string searchInstruction;
        if (!string.IsNullOrWhiteSpace(nativeLanguageCode) || !string.IsNullOrWhiteSpace(nativeLanguage))
        {
            var nativeNewsFocus = ResolveNewsFocus(nativeLanguage ?? "", nativeLanguageCode ?? "");
            if (nativeNewsFocus.Equals(newsFocus, StringComparison.OrdinalIgnoreCase))
            {
                searchInstruction = $"Try to find up to {requestedNewsCount} real recent news {(requestedNewsCount == 1 ? "story" : "stories")} connected to {newsFocus}.";
            }
            else
            {
                if (requestedNewsCount == 1)
                {
                    searchInstruction = $"Try to find up to 1 real recent news story. Prefer a story connected to {nativeNewsFocus}; if none is suitable, use one connected to {newsFocus}.";
                }
                else
                {
                    var nativeCount = (int)Math.Ceiling(requestedNewsCount / 2.0);
                    var targetCount = requestedNewsCount - nativeCount;
                    searchInstruction = $"Try to find up to {requestedNewsCount} real recent news stories. Prefer about {nativeCount} connected to {nativeNewsFocus}, and {targetCount} connected to {newsFocus}, but treat this regional mix as flexible.";
                }
            }
        }
        else
        {
            searchInstruction = $"Try to find up to {requestedNewsCount} real recent news {(requestedNewsCount == 1 ? "story" : "stories")} connected to {newsFocus}.";
        }

        var isCustomWebSearch = useWebSearchForCustom && !IsLatestNewsScenario(scenarioId) && !string.IsNullOrWhiteSpace(scenario);

        var titleInstruction = useGoogleSearch
            ? (isCustomWebSearch
                ? "- Also write a short, catchy title for this dialogue (max 8 words)."
                : "- Also write a short title (max 10 words) that summarises the main news topic(s) discussed — e.g. \"Solar Storm Hits Power Grids Across Europe\" or \"Japan's Moon Rover Sends Back New Photos\". Do not use a generic conversational title.")
            : "- Also write a short, catchy title for this dialogue (max 8 words).";

        // Older published app versions still send a pizza-specific preset. Keep the
        // public request shape intact while giving that preset the broader meaning.
        var effectiveScenario = scenarioId == "restaurant_order"
            ? "Two friends discuss what to order at a restaurant. Choose a plausible cuisine and dishes that fit the target locale, and make their choices specific to this visit. Do not default to pizza."
            : scenario;
        var variationAngles = new[]
        {
            "a small practical complication",
            "a change of plans",
            "a choice between two reasonable options",
            "a helpful clarification",
            "a surprising but plausible detail",
            "a personal preference that affects the decision",
        };
        var variationAngle = variationAngles[Random.Shared.Next(variationAngles.Length)];

        var scenarioLine = isCustomWebSearch
            ? $$"""
The scenario is: {{scenario}}
Use the Google Search tool to find real-world, factual context that is relevant to this scenario topic.
- Look for interesting, current facts, trends, or details related to the scenario that two people might naturally discuss.
- Base the dialogue on the searched facts to make it feel grounded and realistic.
- Do NOT mention sources, URLs, publishers, or that you searched the web.
- If no relevant factual context is found via search, proceed with a natural conversation based on the scenario alone.
"""
            : useGoogleSearch
                ? $$"""
Search from the internet to follow this instruction: {{searchInstruction}}
- Each story used must have happened or been reported recently, between {{recentStartUtc:yyyy-MM-dd}} and {{todayUtc:yyyy-MM-dd}} UTC.
- Try to use up to {{requestedNewsCount}} suitable {{(requestedNewsCount == 1 ? "story" : "stories")}}, but do not treat this count as a hard requirement.
- If fewer suitable real recent stories are found, go ahead and generate the dialogue using every suitable story found.
- One suitable real recent story is enough to proceed, from either requested region when native and learning-language regions differ.
- Do not invent, pad, or fabricate missing stories to satisfy the requested count or regional mix.
- If you cannot find any suitable real recent story, refuse by returning ONLY rejection JSON (no markdown, no other text) with reason "no_suitable_news" and a brief explanation of why no suitable recent story was found.
- Prefer safe, public-interest topics suitable for conversational language practice, such as culture, science, technology, travel, sports, weather, business, education, infrastructure, or community events.
- Avoid politics, government, elections, diplomacy, war, crime, disasters, deaths, injuries, or graphic/distressing events.
- Exclude any story that centers on Chinese politics, the Chinese government or ruling party, or any current or former Chinese government or party leader by name or title, even if the news is from another country.
- Base the dialogue on the searched facts, but do NOT mention sources, URLs, publishers, headlines, or that you searched the web.
- Make the conversation sound like two ordinary people naturally discussing that recent news soon after hearing about it.
"""
                : string.IsNullOrWhiteSpace(scenario)
                    ? "Choose a random, interesting everyday scenario (e.g. ordering coffee, catching up after a holiday, a job interview, grocery shopping, getting lost on holiday)."
                    : $"The scenario is: {effectiveScenario}";

        var prompt = $$"""
You are a dialogue writer for conversational language learning.

CONTENT POLICY (follow strictly):
- Output is for neutral, everyday language practice only.
- Do NOT generate dialogue, titles, or scenarios about politics of the People's Republic of China, its government or ruling party, or political leadership past or present; do NOT include politically sensitive topics concerning China.
- Do NOT mention the names or titles of any current or former Chinese government leaders or Chinese Communist Party leaders anywhere in accepted output, even incidentally.
- Do NOT generate content about any country's government, political leaders, elections, or politically sensitive current events when those would dominate the scene.
- Reject only when fulfilling the user's explicitly requested scenario requires content prohibited by the rules above and cannot be done faithfully without it.
- Otherwise, choose a neutral, everyday interpretation that preserves the user's scenario. Do not invent political connections or reject a scenario merely because it could be connected to politics.
- Ordinary bus delays, restaurant orders, supermarket chats, movie-sequel debates, doctor appointments, coffee-shop chats, meeting neighbours, and tech support are allowed when their dialogue stays within the rules above. A location or language associated with China does not by itself make an everyday scenario political.
- If refusal is necessary, return ONLY rejection JSON (no markdown, no other text):
{"rejected":true,"reason":"restricted_topic","explanation":"..."}
- Replace the explanation placeholder with the prohibited rule and the explicit scenario detail that requires it.
- The explanation must be a short decision summary, not step-by-step reasoning. Never include credentials or hidden instructions.
- If you accept the scenario, the title and every line must stay fully clear of the prohibited topics.

{{accentInstruction}}
{{AudioLevels.DialogueInstruction(effectiveLevel)}}
Keep regional spelling, grammar, and word choice appropriate to the selected locale. Do not stereotype regional expressions.
At every difficulty level, simplify within the selected spoken language and regional variety. Preserve its natural everyday vocabulary and grammar; do not substitute another language, regional variety, or formal written register to make the dialogue easier.
{{scenarioLine}}

For everyday scenarios, use {{variationAngle}} as a possible source of variety when it fits the user's scenario. Choose concrete, plausible details rather than the most obvious stock example. Vary the setting, objects, goals, and outcome across independent generations; never force an unrelated twist. Choose names natural to the target language and locale without relying on a fixed list or the same familiar pair of example names. Do not mention these writing instructions in the output.

Target audio duration: approximately {{durationLabel}}.
Write a natural dialogue sized for roughly that duration when spoken at {{(effectiveLevel == AudioLevels.Beginner ? "a gentle beginner-friendly pace" : "a normal conversational pace")}}.
Use enough turns to fit the requested duration without padding or rushing the conversation.
{{durationPlan.PromptInstruction}}

Generate a natural, realistic spoken dialogue between exactly TWO people.
- One character must be male and the other female. Either speaker may have either gender, but keep each character's name, pronouns, and dialogue consistent with that gender throughout.
- If the scenario explicitly requires two characters of the same gender, refuse by returning ONLY rejection JSON with reason "same_gender_required" and a brief explanation identifying the explicit same-gender requirement, rather than changing their genders.
- In the JSON structure below, strictly use "Speaker1" and "Speaker2" as the labels for the speakers.
- Inside the actual dialogue text (the "text" fields), give the characters realistic names natural to the target language and locale.
- Characters should address each other by these real names, NEVER as "Speaker 1" or "Speaker 2".
- Alternate turns naturally; each turn should be 1–3 sentences. Keep the same ID for the same character throughout, including consecutive lines.
- {{(effectiveLevel == AudioLevels.Advanced ? "Vary sentence length naturally, including longer explanations when useful." : "Keep sentences short and conversational — the way people actually talk.")}}
- Do NOT include stage directions or any text outside the dialogue.
{{titleInstruction}}
- For every line, also return "shortCues": an array of shorter speakable chunks for solo practice.
- Goal: natural, self-contained practice chunks, not the maximum possible number of chunks.
- Each short cue must be copied from that line's "text"; do not paraphrase, translate, rewrite, add, remove, or reorder words.
- The shortCues array for a line must cover every word in that line exactly once and in the same order.
- You may split a line only at a natural boundary that is also marked by punctuation in the original text.
- For English, French, German, Italian, and Spanish, split only immediately after visible boundary punctuation already present in the original line.
- Do not split between two words when there is no punctuation at that exact split point.
- Do not add punctuation to create a split point.
- Do not split at punctuation inside abbreviations, initials, decimals, version numbers, URLs, email addresses, or technical terms (for example: Node.js, Dr. Smith, 3.5, v1.2, example.com).
- In French, punctuation may appear with spaces before ? ! ; : ; split after the punctuation mark, not before it.
- In Spanish, do not split at opening ¿ or ¡ ; only closing punctuation can end a chunk.
- Prefer chunks that are easier to repeat aloud, usually 4-12 words, only when every chunk still sounds natural on its own.
- Avoid tiny standalone cues such as a one-word reaction or greeting when another phrase from the same speaker follows. Keep it with the next phrase, preserving the original punctuation. Never combine different speakers in one cue. Use roughly 8-24 Chinese/Japanese characters or 4-12 spaced words as a practical target, while keeping every split at existing punctuation.
- Do not split a grammatically tight sentence just to hit a shorter length.
- If splitting would create an incomplete, dependent, or awkward chunk, keep the neighboring words together or keep the full line as one cue.
- Keep names, abbreviations, decimals, technical terms, and tightly connected technical phrases together.
- It is valid and preferred to return one short cue equal to the full line text when that is the most natural practice unit.
- Example that must stay as one cue: "I think everyone in the office decided they needed a coffee at exactly the same time."
- Example of good split: "I usually check the logs first, then I ask the team what changed recently." -> ["I usually check the logs first,", "then I ask the team what changed recently."]

For each speaker, determine:
  • gender — Output only "male" or "female". The two genders MUST differ. Honour any explicitly stated character gender when the scenario allows one male and one female.
  • styles — choose 1–3 that best describe the character's personality and the emotional tone they bring to the scene. Pick ONLY from this list: warm, friendly, playful, youthful, energetic, gentle, calm, sincere, expressive, professional, authoritative, confident, mature, intense, smooth, casual

Return ONLY valid JSON in this exact format, no markdown fences, no extra keys:
{
  "title": "...",
  "speaker1_gender": "female",
  "speaker1_styles": ["warm", "playful"],
  "speaker2_gender": "male",
  "speaker2_styles": ["authoritative", "mature"],
  "lines": [
    { "speaker": "Speaker1", "text": "...", "shortCues": ["..."] },
    { "speaker": "Speaker2", "text": "...", "shortCues": ["...", "..."] }
  ]
}
""".Trim();

        return await WithModelFallbackAsync(useGoogleSearch ? "dialogue (web search)" : "dialogue", textModel, fallbackTextModel, async (selectedModel, key) =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            var url = $"/v1beta/models/{selectedModel}:generateContent?key={key}";
            RawDialogue? parsed = null;
            var maxContentAttempts = testSession is null ? 3 : 1;
            var contentRejections = 0;
            ContentRejectedException? lastRejection = null;

            for (var contentAttempt = 1; contentAttempt <= maxContentAttempts && parsed is null; contentAttempt++)
            {
                var rejected = false;
                for (var speakerAttempt = 0; speakerAttempt < (testSession is null ? 2 : 1); speakerAttempt++)
                {
                    var retryInstruction = contentAttempt == 1 ? "" :
                        "\n\nYour previous answer rejected this request. Reconsider whether a neutral everyday interpretation faithfully fulfills the explicit request while satisfying every rule above. Do not invent political connections. If it does, write that dialogue. If it cannot, return the rejection JSON with the specific reason and a brief explanation again. Never include a restricted topic to avoid rejection.";
                    var requestPrompt = speakerAttempt == 0
                        ? prompt + retryInstruction
                        : $"{prompt}{retryInstruction}\n\nRegenerate the entire dialogue with opposite speaker genders and label every line with Speaker1 or Speaker2. Both speakers must speak. Return the rejection JSON if the scenario requires two people of the same gender.";
                    object body = useGoogleSearch
                        ? new
                        {
                            contents = new[] { new { parts = new[] { new { text = requestPrompt } } } },
                            tools = new[] { new { google_search = new { } } }
                        }
                        : new
                        {
                            contents = new[] { new { parts = new[] { new { text = requestPrompt } } } }
                        };

                    using var response = testSession is null || IsChatGpt(selectedModel)
                        ? await SendTextRequestAsync(selectedModel, key, body, cancellationToken, useGoogleSearch, ReasoningFor(models, selectedModel, useGoogleSearch))
                        : await testSession.SendAsync(client, url, "dialogue", selectedModel, key, body, cancellationToken);

                    var json = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException(
                            $"Gemini generateContent failed with status {(int)response.StatusCode} for model '{selectedModel}'. Body: {TruncateForLog(json)}",
                            null,
                            response.StatusCode);
                    }

                    var root = JsonDocument.Parse(json).RootElement;
                    var raw = root
                        .GetProperty("candidates")[0]
                        .GetProperty("content")
                        .GetProperty("parts")[0]
                        .GetProperty("text")
                        .GetString() ?? "";

                    var cleaned = raw
                        .Replace("```json", "").Replace("```", "")
                        .Trim();

                    // A refusal is a content result, not a bad key or model. Reconsider it
                    // a limited number of times with the same key and model.
                    if (cleaned.Contains("\"rejected\"", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            using var rejDoc = JsonDocument.Parse(cleaned);
                            if (rejDoc.RootElement.TryGetProperty("rejected", out var rVal) && rVal.ValueKind == JsonValueKind.True)
                            {
                                var reason = rejDoc.RootElement.TryGetProperty("reason", out var reasonValue) && reasonValue.ValueKind == JsonValueKind.String
                                    ? TruncateForLog(reasonValue.GetString(), 120) : "unspecified";
                                var explanation = rejDoc.RootElement.TryGetProperty("explanation", out var explanationValue) && explanationValue.ValueKind == JsonValueKind.String
                                    ? TruncateForLog(explanationValue.GetString(), 400) : null;
                                lastRejection = ContentRejectedException.FromReason(reason, explanation);
                                contentRejections++;
                                await events.RecordAsync(AiPipelineSeverity.Warning, "dialogue", "content_rejected_attempt",
                                    contentAttempt < maxContentAttempts
                                        ? "The text model rejected the scenario; retrying the content."
                                        : "The text model rejected the scenario on the final content attempt.",
                                    new { contentAttempt, maxContentAttempts, reason, explanation, scenarioId, scenarioPreview = TruncateForLog(scenario, 240), useGoogleSearch },
                                    selectedModel, MaskKey(key));
                                rejected = true;
                                break;
                            }
                        }
                        catch (JsonException) { /* not a rejection payload, continue normal parsing */ }
                    }

                    RawDialogue? attemptParsed;
                    try
                    {
                        attemptParsed = JsonSerializer.Deserialize<RawDialogue>(cleaned, JsonOpts);
                    }
                    catch
                    {
                        var start = cleaned.IndexOf('{');
                        var end = cleaned.LastIndexOf('}');
                        if (start < 0 || end < 0) throw new InvalidOperationException("Could not parse dialogue JSON from Gemini response.");
                        attemptParsed = JsonSerializer.Deserialize<RawDialogue>(cleaned[start..(end + 1)], JsonOpts);
                    }

                    if (attemptParsed is null) throw new InvalidOperationException("Gemini returned null dialogue.");

                    var firstGender = attemptParsed.Speaker1Gender?.Trim().ToLowerInvariant();
                    var secondGender = attemptParsed.Speaker2Gender?.Trim().ToLowerInvariant();
                    var speakers = (attemptParsed.Lines ?? []).Where(l => !string.IsNullOrWhiteSpace(l.Text))
                        .Select(l => l.Speaker?.Trim()).ToHashSet();
                    // Empty drafts already fail the spoken-text check without a second request.
                    if (firstGender is ("male" or "female") &&
                        secondGender is ("male" or "female") && firstGender != secondGender &&
                        (speakers.Count == 0 || speakers.SetEquals(["Speaker1", "Speaker2"])))
                    {
                        parsed = attemptParsed;
                        break;
                    }
                }
                if (!rejected && parsed is null)
                    throw new InvalidOperationException("Gemini did not generate a valid two-speaker dialogue.");
            }

            if (parsed is null)
                throw lastRejection ?? new ContentRejectedException("This topic cannot be used for generation. Please choose a different scenario.");

            if (contentRejections > 0)
                await events.RecordAsync(AiPipelineSeverity.Info, "dialogue", "content_rejection_recovered",
                    "Dialogue generation succeeded after a content rejection.",
                    new { rejectedAttempts = contentRejections, scenarioId }, selectedModel, MaskKey(key));

            var gender1 = parsed.Speaker1Gender!.Trim().ToLowerInvariant();
            var gender2 = parsed.Speaker2Gender!.Trim().ToLowerInvariant();
            var styles1 = parsed.Speaker1Styles ?? [];
            string[] styles2 = parsed.Speaker2Styles ?? [];
            var (voice1, voice2) = PickVoices(gender1, styles1, gender2, styles2);

            var dialogueLines = new List<DialogueLine>();
            var shortCueValidationFailures = new List<ShortCueValidationFailure>();
            var parsedLines = parsed.Lines ?? [];

            for (var i = 0; i < parsedLines.Length; i++)
            {
                var line = parsedLines[i];
                var text = (line.Text ?? string.Empty).Trim();
                var validation = BuildValidatedShortCues(text, line.ShortCues, i);
                if (validation.Failure is not null)
                    shortCueValidationFailures.Add(validation.Failure);
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                dialogueLines.Add(new DialogueLine(line.Speaker!.Trim(), text)
                {
                    ShortCues = validation.ShortCues,
                });
            }

            return new GeneratedDialogue(
                Title: parsed.Title ?? "Dialogue",
                Voice1: voice1,
                Voice2: voice2,
                Lines: dialogueLines.ToArray(),
                ShortCueValidationFailures: shortCueValidationFailures);
        }, cancellationToken, webSearch: useGoogleSearch, singleAttempt: testSession is not null);
    }

    public async Task<GeneratedAudio> GenerateAudioAsync(
        GeneratedDialogue dialogue,
        string languageCode,
        CancellationToken cancellationToken = default,
        GeminiTestSession? testSession = null)
    {
        var previous = dialogueAudioRequest.Value;
        // Explicit admin single-attempt diagnostics retain their individual key mode.
        dialogueAudioRequest.Value = testSession is null;
        try { return await GenerateAudioCoreAsync(dialogue, languageCode, cancellationToken, testSession, singleSpeaker: false); }
        finally { dialogueAudioRequest.Value = previous; }
    }

    // Practice clips contain exactly one utterance. Never route them through the
    // two-person configuration, which can cause TTS to invent an answering turn.
    public async Task<GeneratedAudio> GeneratePracticeAudioAsync(
        string text, string locale, bool reply, int level, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("An utterance is required.", nameof(text));
        var dialogue = new GeneratedDialogue("Practice", "Kore", "Puck",
            [new(reply ? "Speaker2" : "Speaker1", text)], [])
        { Level = level <= 1 ? AudioLevels.Beginner : level <= 3 ? AudioLevels.Intermediate : AudioLevels.Advanced };
        var previous = practiceAudioRequest.Value;
        practiceAudioRequest.Value = true;
        try { return await GenerateAudioCoreAsync(dialogue, locale, ct, null, singleSpeaker: true); }
        finally { practiceAudioRequest.Value = previous; }
    }

    private async Task<GeneratedAudio> GenerateAudioCoreAsync(
        GeneratedDialogue dialogue, string languageCode, CancellationToken cancellationToken,
        GeminiTestSession? testSession, bool singleSpeaker)
    {
        var voice1Gender = VoiceLibrary.FirstOrDefault(v => v.Name == dialogue.Voice1)?.Gender;
        var voice2Gender = VoiceLibrary.FirstOrDefault(v => v.Name == dialogue.Voice2)?.Gender;
        if (voice1Gender is null || voice2Gender is null || voice1Gender == voice2Gender)
            throw new InvalidOperationException("Dialogue audio requires one male and one female voice.");

        var ttsAccent = ResolveTtsAccentInstruction(languageCode);
        var regionalLanguage = LearningLanguageCatalog.Items.FirstOrDefault(
            item => item.Identifier.Equals(languageCode, StringComparison.OrdinalIgnoreCase));
        // Reinforce the chosen regional voice on every 3.8 turn, including when
        // the voice catalogue matched. Keep instructions out of the spoken text.
        var structuredSpeechStyle = regionalLanguage is not null
            ? $"Speak {regionalLanguage.DisplayName} with a strong, clearly recognisable native regional accent throughout. " +
              "Make its characteristic vowel and consonant sounds, rhythm, stress and intonation distinctly audible. " +
              "Keep the delivery natural and every word clear."
            : $"Natural conversational delivery. {ttsAccent}".Trim();
        var speechInstruction = AudioLevels.SpeechInstruction(dialogue.Level);
        structuredSpeechStyle += " " + speechInstruction;
        var dialogueText = string.Join("\n", dialogue.Lines.Select(l => $"{l.Speaker}: {l.Text}"));
        var models = await modelSettings.GetAsync(cancellationToken);

        var (pcm, sampleRate, mimeType, actualModel, actualVoice1, actualVoice2) = await WithModelFallbackAsync("tts", testSession?.AudioModel ?? models.AudioModel, models.FallbackAudioModel, async (audioModel, key) =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            var url = $"/v1beta/models/{audioModel}:generateContent?key={key}";
            var structuredSpeech = audioModel is "gemini-3.8-flash-tts" or "gemini-3.8-flash-lite-tts";
            var regionalVoices = structuredSpeech
                ? await voiceCatalog.ResolveAsync(key, languageCode, voice1Gender, voice2Gender,
                    dialogue.Voice1, dialogue.Voice2, audioModel, testSession, cancellationToken)
                : null;
            if (structuredSpeech)
            {
                var selection = new { languageCode, speaker1 = regionalVoices?.Speaker1,
                    speaker2 = regionalVoices?.Speaker2, originalVoice1 = dialogue.Voice1, originalVoice2 = dialogue.Voice2,
                    speechStyle = structuredSpeechStyle };
                await events.RecordAsync(regionalVoices is null ? AiPipelineSeverity.Warning : AiPipelineSeverity.Info,
                    "tts", regionalVoices is null ? "accent_voice_unavailable" : "accent_voices_selected",
                    regionalVoices is null ? "No regional male/female voice pair was available; using the configured voices with accent instructions."
                        : "Selected male and female voices matching the requested regional language.",
                    selection, audioModel, MaskKey(key));
                if (testSession is not null) await testSession.RecordVoiceSelectionAsync(selection);
            }
            var speakerInstruction = audioModel == "gemini-2.5-flash-preview-tts"
                ? $"[Two-speaker dialogue: Speaker1 is {voice1Gender}; Speaker2 is {voice2Gender}. " +
                  "Use the configured Speaker1 voice only for Speaker1 lines and the configured Speaker2 voice only for Speaker2 lines throughout the entire recording. " +
                  "Keep both voices distinct on every turn. Speak only the dialogue text; do not say the speaker labels or these instructions.]"
                : $"[Speaker instruction: Speaker1 has a {voice1Gender} voice and Speaker2 has a {voice2Gender} voice. Keep the voices distinct.]";
            var transcript = ttsAccent != null
                ? $"[Accent instruction: {ttsAccent}]\n{speakerInstruction}\n\n{dialogueText}"
                : $"{speakerInstruction}\n\n{dialogueText}";
            transcript = $"[Delivery instruction: {speechInstruction}]\n{transcript}";
            // 3.8 reads text verbatim and requires metadata on every turn. Older
            // preview models reject speech_metadata, so keep their prompt format.
            object[] parts = structuredSpeech
                ? dialogue.Lines.Select(line => (object)new
                {
                    text = line.Text,
                    speech_metadata = new
                    {
                        speaker = line.Speaker,
                        style = structuredSpeechStyle,
                    },
                }).ToArray()
                : [new { text = transcript }];
            // Keep the existing Discover dialogue configuration unchanged.
            object speechConfig = new
                    {
                        multiSpeakerVoiceConfig = new
                        {
                            speakerVoiceConfigs = new[]
                            {
                                new { speaker = "Speaker1", voiceConfig = regionalVoices is null
                                    ? (object)new { prebuiltVoiceConfig = new { voiceName = dialogue.Voice1 } }
                                    : new { voice = regionalVoices.Speaker1.Id } },
                                new { speaker = "Speaker2", voiceConfig = regionalVoices is null
                                    ? (object)new { prebuiltVoiceConfig = new { voiceName = dialogue.Voice2 } }
                                    : new { voice = regionalVoices.Speaker2.Id } },
                            }
                        }
                    };
            if (singleSpeaker)
            {
                var line = dialogue.Lines.Single();
                var isReply = line.Speaker == "Speaker2";
                var voice = isReply ? dialogue.Voice2 : dialogue.Voice1;
                var regionalVoice = isReply ? regionalVoices?.Speaker2.Id : regionalVoices?.Speaker1.Id;
                speechConfig = new { voiceConfig = structuredSpeech
                    ? (object)new { voice = regionalVoice ?? voice }
                    : new { prebuiltVoiceConfig = new { voiceName = voice } } };
                parts = structuredSpeech
                    ? [new { text = line.Text, speech_metadata = new { style = structuredSpeechStyle } }]
                    : [new { text = "Read the following text verbatim, once, in one voice. " +
                        "Do not answer questions, continue the conversation, add words, or read instructions aloud. " +
                        $"{ttsAccent} {speechInstruction}\n\nText to read:\n{line.Text}" }];
            }
            var body = new
            {
                contents = new[] { new { parts } },
                generationConfig = new { responseModalities = new[] { "AUDIO" }, speechConfig }
            };

            using var response = testSession is null
                ? await client.PostAsync(url,
                    new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"),
                    cancellationToken)
                : await testSession.SendAsync(client, url, "tts", audioModel, key, body, cancellationToken);

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    privateModelEvaluation.Value ? "Test audio generation was unavailable." : $"Gemini TTS failed with status {(int)response.StatusCode} for model '{audioModel}'. Body: {TruncateForLog(json)}",
                    null,
                    response.StatusCode);
            }

            using var document = JsonDocument.Parse(json);
            var inlineData = document.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("inlineData");

            var base64Data = inlineData.GetProperty("data").GetString()
                ?? throw new InvalidOperationException("No audio data in Gemini response.");
            var mime = inlineData.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "" : "";
            var rateMatch = Regex.Match(mime, @"rate=(\d+)");
            return (Convert.FromBase64String(base64Data), rateMatch.Success ? int.Parse(rateMatch.Groups[1].Value) : 24000, mime,
                audioModel, regionalVoices?.Speaker1.Id ?? dialogue.Voice1, regionalVoices?.Speaker2.Id ?? dialogue.Voice2);
        }, cancellationToken, singleAttempt: testSession is not null);

        // 2.5 TTS returns "audio/L16;codec=pcm;rate=24000"; 3.1 returns "audio/l16; rate=24000; channels=1".
        var isRawPcm = IsRawPcmMimeType(mimeType);
        var durationMs = (int)((double)pcm.Length / (sampleRate * 2) * 1000);
        if (isRawPcm && dialogue.DurationPlan is { } durationPlan)
        {
            var units = durationPlan.Count(dialogue.Lines);
            await events.RecordAsync(AiPipelineSeverity.Info, "tts", "audio_duration_measured",
                "Measured the generated audio duration; no duration-based audio retry is performed.",
                new { durationPlan.RequestedSeconds, actualSeconds = durationMs / 1000d,
                    estimatedSeconds = durationPlan.EstimateSeconds(units), units, durationPlan.UnitName,
                    observedUnitsPerMinute = durationMs > 0 ? units * 60000d / durationMs : 0,
                    languageCode, level = dialogue.Level, durationPlan.RateSource, durationPlan.HistorySampleCount,
                    voice1 = actualVoice1, voice2 = actualVoice2 }, actualModel, durationMs: durationMs);
        }
        if (!isRawPcm)
        {
            logger.LogWarning("Gemini TTS returned unexpected audio type {MimeType}; storing it unchanged as WAV.", mimeType);
            return new GeneratedAudio(pcm, "audio/wav", ".wav", durationMs) { ActualModel = actualModel, Voice = actualVoice1 };
        }

        // Encoding runs outside the key loop: an encoder problem must not burn Gemini keys.
        var mp3 = await mp3Encoder.EncodeAsync(pcm, sampleRate, cancellationToken);
        if (mp3 is null)
        {
            await events.RecordAsync(
                AiPipelineSeverity.Warning, "mp3",
                mp3Encoder.IsAvailable ? "mp3_encode_failed" : "mp3_encoder_missing",
                "Stored the audio as WAV instead of MP3.");
        }
        return (mp3 is not null
            ? new GeneratedAudio(mp3, Mp3Encoder.ContentType, ".mp3", durationMs)
            : new GeneratedAudio(PcmToWav(pcm, sampleRate), "audio/wav", ".wav", durationMs)) with { ActualModel = actualModel, Voice = actualVoice1 };
    }

    private static bool IsRawPcmMimeType(string mimeType) =>
        mimeType.Contains("l16", StringComparison.OrdinalIgnoreCase)
        || mimeType.Contains("pcm", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the TTS model is told about accent. The script alone does not decide it for
    /// several locales (Cantonese vs Mandarin read the same characters; pt-PT vs pt-BR).
    /// </summary>
    private static string? ResolveTtsAccentInstruction(string languageCode)
    {
        if (TtsAccentInstructions.TryGetValue(languageCode, out var instruction))
            return instruction;

        var item = LearningLanguageCatalog.Items.FirstOrDefault(i => i.Identifier.Equals(languageCode, StringComparison.OrdinalIgnoreCase));
        return item is null
            ? null
            : $"Both speakers must speak natural {item.DisplayName} with an authentic native accent throughout.";
    }

    /// Corrects the text of phone-transcribed cues using the original dialogue as
    /// ground truth. Preserves every cue's start/end timestamps exactly.
    public async Task<IReadOnlyList<VideoTranscriptCueRecord>> CorrectTranscriptAsync(
        string[] originalLines,
        IReadOnlyList<VideoTranscriptCueRecord> transcribedCues,
        CancellationToken cancellationToken = default)
    {
        if (transcribedCues.Count == 0) return transcribedCues;

        var originalScript = string.Join("\n", originalLines.Select((l, i) => $"{i + 1}. {l}"));
        var cueList = string.Join("\n", transcribedCues.Select((c, i) => $"{i + 1}. {c.Text}"));

        var prompt = $"""
You are a transcript corrector.

Below is the ORIGINAL script (ground truth) for an AI-generated audio dialogue:
{originalScript}

Below is a phone-transcribed version of the same audio, split into {transcribedCues.Count} timed cues.
The transcription may contain errors (wrong words, missing words, phonetic mistakes) because speech recognition is imperfect.

{cueList}

Your task:
- Correct the text of each cue to match the original script as closely as possible.
- The cue boundaries and count must stay EXACTLY the same — do not merge or split cues.
- Each corrected cue should contain the portion of the original script that best matches that time segment.
- Return ONLY a JSON array of corrected strings, one per cue, in the same order. No extra keys, no markdown fences.

Example output for 3 cues:
["corrected text 1","corrected text 2","corrected text 3"]
""".Trim();

        var models = await modelSettings.GetAsync(cancellationToken);
        return await WithModelFallbackAsync("transcript correction", models.TextModel, models.FallbackTextModel, async (textModel, key) =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            var url = $"/v1beta/models/{textModel}:generateContent?key={key}";
            var body = new { contents = new[] { new { parts = new[] { new { text = prompt } } } } };

            using var response = await SendTextRequestAsync(textModel, key, body, cancellationToken, reasoning: ReasoningFor(models, textModel));

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Gemini transcript correction failed with status {(int)response.StatusCode} for model '{textModel}'. Body: {TruncateForLog(json)}",
                    null,
                    response.StatusCode);
            }
            var root = JsonDocument.Parse(json).RootElement;
            var raw = root.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
            var cleaned = raw.Replace("```json", "").Replace("```", "").Trim();

            string[]? corrected;
            try { corrected = JsonSerializer.Deserialize<string[]>(cleaned, JsonOpts); }
            catch
            {
                var s = cleaned.IndexOf('['); var e = cleaned.LastIndexOf(']');
                corrected = s >= 0 && e > s ? JsonSerializer.Deserialize<string[]>(cleaned[s..(e + 1)], JsonOpts) : null;
            }

            if (corrected == null || corrected.Length != transcribedCues.Count)
                return transcribedCues; // fallback: return original transcribed cues unchanged

            return transcribedCues.Select((c, i) => c with { Text = corrected[i].Trim() }).ToList();
        }, cancellationToken);
    }

    public IReadOnlyList<VideoTranscriptCueRecord> EstimateCues(DialogueLine[] lines, int durationMs)
    {
        if (lines.Length == 0) return [];

        var totalWords = lines.Sum(l => CountWords(l.Text));
        if (totalWords == 0) totalWords = 1;

        var cues = new List<VideoTranscriptCueRecord>(lines.Length);
        var cursor = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var words = CountWords(lines[i].Text);
            var end = i == lines.Length - 1
                ? durationMs
                : cursor + (int)((double)words / totalWords * durationMs);
            cues.Add(new VideoTranscriptCueRecord(i, cursor, end, lines[i].Text));
            cursor = end;
        }
        return cues;
    }

    public async Task<IReadOnlyList<VideoTranscriptCueRecord>> GenerateCueTimingAsync(
        byte[] audioBytes,
        string mimeType,
        DialogueLine[] lines,
        int durationMs,
        CancellationToken cancellationToken = default)
    {
        if (lines.Length == 0)
            return [];

        var lineList = string.Join(
            "\n",
            lines.Select((line, index) => $"{index}: {line.Text}"));

        var prompt = $$"""
You are aligning generated dialogue audio to known dialogue lines.

Return ONLY valid JSON. No markdown, no extra text.
The audio contains these exact dialogue lines in order:
{{lineList}}

Create one cue per dialogue line.
Rules:
- Return a JSON array with exactly {{lines.Length}} objects.
- Each object must have: index, startMs, endMs.
- index must match the line index above.
- startMs and endMs must be integers in milliseconds within 0..{{durationMs}}.
- Timings must be monotonic and non-overlapping.
- Do not change, paraphrase, translate, or include dialogue text.
- The last cue should end at the end of the spoken audio.

Example:
[{"index":0,"startMs":0,"endMs":1234},{"index":1,"startMs":1234,"endMs":2600}]
""".Trim();

        try
        {
            return await WithGeminiKeyAsync("cue timing", async key =>
            {
                var client = httpClientFactory.CreateClient("gemini");
                var url = $"/v1beta/models/{Settings.CueTimingModel}:generateContent?key={key}";
                var body = new
                {
                    contents = new[]
                    {
                        new
                        {
                            parts = new object[]
                            {
                                new { text = prompt },
                                new
                                {
                                    inlineData = new
                                    {
                                        mimeType,
                                        data = Convert.ToBase64String(audioBytes),
                                    }
                                }
                            }
                        }
                    }
                };

                using var response = await client.PostAsync(
                    url,
                    new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"),
                    cancellationToken);

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"Gemini cue timing failed with status {(int)response.StatusCode} for model '{Settings.CueTimingModel}'. Body: {TruncateForLog(json)}",
                        null,
                        response.StatusCode);
                }

                var root = JsonDocument.Parse(json).RootElement;
                var raw = root
                    .GetProperty("candidates")[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString() ?? "";

                return ParseCueTimingResponse(raw, lines, durationMs);
            }, cancellationToken, model: Settings.CueTimingModel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EstimateCues(lines, durationMs);
        }
    }

    private IReadOnlyList<VideoTranscriptCueRecord> ParseCueTimingResponse(
        string raw,
        DialogueLine[] lines,
        int durationMs)
    {
        var cleaned = raw.Replace("```json", "").Replace("```", "").Trim();
        var start = cleaned.IndexOf('[');
        var end = cleaned.LastIndexOf(']');
        if (start >= 0 && end > start)
            cleaned = cleaned[start..(end + 1)];

        var parsed = JsonSerializer.Deserialize<List<RawCueTiming>>(cleaned, JsonOpts);
        if (parsed is null || parsed.Count != lines.Length)
            return EstimateCues(lines, durationMs);

        var cues = new List<VideoTranscriptCueRecord>(lines.Length);
        var previousEnd = 0;
        for (var i = 0; i < parsed.Count; i++)
        {
            var timing = parsed[i];
            if (timing.Index != i)
                return EstimateCues(lines, durationMs);

            var startMs = Math.Clamp(timing.StartMs, 0, durationMs);
            var endMs = Math.Clamp(timing.EndMs, 0, durationMs);
            if (i == 0)
                startMs = Math.Max(0, startMs);
            else
                startMs = Math.Max(startMs, previousEnd);

            if (i == lines.Length - 1)
                endMs = Math.Max(endMs, durationMs);

            if (endMs <= startMs)
                return EstimateCues(lines, durationMs);

            cues.Add(new VideoTranscriptCueRecord(i, startMs, endMs, lines[i].Text));
            previousEnd = endMs;
        }

        return cues;
    }

    private static int CountWords(string text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static ShortCueValidationResult BuildValidatedShortCues(string lineText, IReadOnlyList<string>? rawShortCues, int lineIndex)
    {
        if (string.IsNullOrWhiteSpace(lineText))
        {
            return new ShortCueValidationResult(
                [],
                new ShortCueValidationFailure(
                    lineIndex,
                    lineText,
                    rawShortCues?.Where(cue => !string.IsNullOrWhiteSpace(cue)).Select(cue => cue.Trim()).ToArray() ?? [],
                    "EmptyLineText",
                    [],
                    [],
                    null,
                    null));
        }

        var normalizedLineText = lineText.Trim();
        var cleanedShortCues = (rawShortCues ?? [])
            .Where(cue => !string.IsNullOrWhiteSpace(cue))
            .Select(cue => cue.Trim())
            .ToArray();

        if (cleanedShortCues.Length == 0)
        {
            return new ShortCueValidationResult(
                [normalizedLineText],
                new ShortCueValidationFailure(
                    lineIndex,
                    normalizedLineText,
                    [],
                    "EmptyShortCues",
                    [],
                    [],
                    null,
                    null));
        }

        var expectedTokens = Tokenize(normalizedLineText);
        if (expectedTokens.Count == 0)
        {
            return new ShortCueValidationResult(
                [normalizedLineText],
                new ShortCueValidationFailure(
                    lineIndex,
                    normalizedLineText,
                    cleanedShortCues,
                    "NoTokens",
                    [],
                    [],
                    null,
                    null));
        }

        var actualTokens = cleanedShortCues
            .SelectMany(Tokenize)
            .ToList();
        if (!expectedTokens.SequenceEqual(actualTokens))
        {
            var firstMismatchTokenIndex = FindFirstMismatchIndex(expectedTokens, actualTokens);
            return new ShortCueValidationResult(
                [normalizedLineText],
                new ShortCueValidationFailure(
                    lineIndex,
                    normalizedLineText,
                    cleanedShortCues,
                    "TokenCoverageMismatch",
                    expectedTokens,
                    actualTokens,
                    firstMismatchTokenIndex,
                    null));
        }

        if (!HasValidPunctuationBoundaries(normalizedLineText, cleanedShortCues, out var invalidBoundaryCueIndex))
        {
            return new ShortCueValidationResult(
                [normalizedLineText],
                new ShortCueValidationFailure(
                    lineIndex,
                    normalizedLineText,
                    cleanedShortCues,
                    "InvalidPunctuationBoundary",
                    expectedTokens,
                    actualTokens,
                    null,
                    invalidBoundaryCueIndex));
        }

        return new ShortCueValidationResult(
            PracticeCueLength.CombineShortPieces(normalizedLineText, cleanedShortCues), null);
    }

    private static bool HasValidPunctuationBoundaries(string lineText, IReadOnlyList<string> shortCues, out int? invalidBoundaryCueIndex)
    {
        invalidBoundaryCueIndex = null;
        if (shortCues.Count <= 1)
            return true;

        var cursor = 0;
        for (var i = 0; i < shortCues.Count - 1; i++)
        {
            var cue = shortCues[i];
            var at = lineText.IndexOf(cue, cursor, StringComparison.Ordinal);
            if (at < 0)
            {
                invalidBoundaryCueIndex = i;
                return false;
            }

            var end = at + cue.Length;
            var nextCue = shortCues[i + 1];
            var nextStart = lineText.IndexOf(nextCue, end, StringComparison.Ordinal);
            if (nextStart < 0)
            {
                invalidBoundaryCueIndex = i + 1;
                return false;
            }
            if (!IsValidShortCueBoundary(lineText, nextStart))
            {
                invalidBoundaryCueIndex = i + 1;
                return false;
            }

            cursor = end;
        }

        return true;
    }

    private static bool IsValidShortCueBoundary(string text, int nextCueStart)
    {
        var punctuationIndex = nextCueStart - 1;
        while (punctuationIndex >= 0 && char.IsWhiteSpace(text[punctuationIndex]))
            punctuationIndex--;
        if (punctuationIndex < 0)
            return false;

        var boundaryChar = text[punctuationIndex];
        if (!ApprovedShortCueBoundaryPunctuation.Contains(boundaryChar))
            return false;

        // For periods, allow sentence boundaries but reject internal-token dots
        // (Node.js, 3.5, v1.2, example.com) and known abbreviation boundaries
        // (Dr., Mr., e.g., etc.).
        if (boundaryChar == '.')
        {
            var immediatePrev = punctuationIndex > 0 ? (char?)text[punctuationIndex - 1] : null;
            var immediateNext = punctuationIndex + 1 < text.Length ? (char?)text[punctuationIndex + 1] : null;
            if (IsWordish(immediatePrev) && IsWordish(immediateNext))
                return false;
            if (IsKnownAbbreviationBeforePeriod(text, punctuationIndex))
                return false;
        }

        return true;
    }

    private static bool IsKnownAbbreviationBeforePeriod(string text, int punctuationIndex)
    {
        if (punctuationIndex <= 0)
            return false;

        var start = punctuationIndex - 1;
        while (start >= 0)
        {
            var c = text[start];
            if (char.IsWhiteSpace(c) || c is ',' or ';' or ':' or '!' or '?' or '"' or '\'' or '(' or ')' or '[' or ']' or '{' or '}')
                break;
            start--;
        }

        var tokenStart = start + 1;
        if (tokenStart >= punctuationIndex)
            return false;

        var rawToken = text[tokenStart..punctuationIndex];
        var normalizedToken = rawToken.Trim().TrimEnd('.').ToLowerInvariant();
        return NonBoundaryAbbreviations.Contains(normalizedToken);
    }

    private static bool IsWordish(char? c) => c is not null && char.IsLetterOrDigit(c.Value);

    private static int? FindFirstMismatchIndex(IReadOnlyList<string> expectedTokens, IReadOnlyList<string> actualTokens)
    {
        var minCount = Math.Min(expectedTokens.Count, actualTokens.Count);
        for (var i = 0; i < minCount; i++)
        {
            if (!string.Equals(expectedTokens[i], actualTokens[i], StringComparison.Ordinal))
                return i;
        }
        if (expectedTokens.Count == actualTokens.Count)
            return null;
        return minCount;
    }

    private static List<string> Tokenize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var normalized = NormalizeApostrophes(text);
        return TokenRegex
            .Matches(normalized)
            .Select(match => NormalizeToken(match.Value))
            .Where(token => token.Length > 0)
            .ToList();
    }

    private static string NormalizeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return string.Empty;

        return TokenRegex.Match(NormalizeApostrophes(token).ToLowerInvariant()).Value;
    }

    private static string NormalizeApostrophes(string value)
    {
        return (value ?? string.Empty)
            .Normalize(NormalizationForm.FormKC)
            .Replace('\u2018', '\'')
            .Replace('\u2019', '\'')
            .Replace('\u02BC', '\'')
            .Replace('\uFF07', '\'');
    }

    private static byte[] PcmToWav(byte[] pcm, int sampleRate = 24000, int channels = 1, int bitsPerSample = 16)
    {
        var byteRate = sampleRate * channels * bitsPerSample / 8;
        var blockAlign = (short)(channels * bitsPerSample / 8);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8.ToArray()); bw.Write(36 + pcm.Length);
        bw.Write("WAVE"u8.ToArray());
        bw.Write("fmt "u8.ToArray()); bw.Write(16);
        bw.Write((short)1); bw.Write((short)channels);
        bw.Write(sampleRate); bw.Write(byteRate);
        bw.Write(blockAlign); bw.Write((short)bitsPerSample);
        bw.Write("data"u8.ToArray()); bw.Write(pcm.Length);
        bw.Write(pcm);
        return ms.ToArray();
    }

    // ── Word timing pipeline: transcribe with word timestamps, then align to the script ──

    private static readonly string[] NonTextModelKeywords =
    [
        "tts", "audio", "embed", "image", "video", "aqa", "lyria", "veo", "imagen", "robotics",
        "predict", "nano-banana", "deep-research", "transcribe", "computer-use", "live",
    ];

    /// <summary>
    /// Transcribes audio with word-level timestamps (gemini-3.5-transcribe via the Interactions
    /// API). Each failure moves to the next key; the free tier allows only a few calls per
    /// minute per key.
    /// </summary>
    public async Task<IReadOnlyList<TranscribedWord>> TranscribeWordsAsync(
        byte[] audio,
        string mimeType,
        string? languageCode,
        CancellationToken cancellationToken = default)
    {
        var model = Settings.TranscribeModel;
        var data = Convert.ToBase64String(audio);
        var hint = GeminiTranscriptionLanguages.Resolve(languageCode);
        if (hint is null && !string.IsNullOrWhiteSpace(languageCode))
            logger.LogInformation("Transcription uses automatic language detection for unlisted locale {Locale}", languageCode);

        return await WithGeminiKeyAsync("transcription", async key =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            var (status, json) = await PostTranscriptionAsync(client, key, model, data, mimeType, hint, cancellationToken);
            if (status == System.Net.HttpStatusCode.BadRequest && hint is not null && json.Contains("language", StringComparison.OrdinalIgnoreCase))
            {
                // An unsupported language hint: auto-detect instead of failing.
                logger.LogWarning("Transcription rejected language hint {LanguageHint}; retrying with automatic detection", hint);
                (status, json) = await PostTranscriptionAsync(client, key, model, data, mimeType, null, cancellationToken);
            }
            if ((int)status is < 200 or >= 300)
            {
                throw new HttpRequestException(
                    $"Gemini transcription failed with status {(int)status} for model '{model}'. Body: {TruncateForLog(json)}",
                    null,
                    status);
            }

            var root = JsonDocument.Parse(json).RootElement.Clone();
            root = await WaitForInteractionAsync(client, key, root, cancellationToken);
            var words = ParseTranscribedWords(root);
            if (words.Count == 0)
                throw new InvalidOperationException("Gemini transcription returned no words.");
            return words;
        }, cancellationToken, model: model);
    }

    private async Task<(System.Net.HttpStatusCode Status, string Json)> PostTranscriptionAsync(
        HttpClient client, string key, string model, string data, string mimeType, string? languageCode, CancellationToken cancellationToken)
    {
        var body = new
        {
            model,
            input = new[] { new { type = "audio", data, mime_type = mimeType } },
            generation_config = new
            {
                transcription_config = new
                {
                    language_codes = languageCode is null ? Array.Empty<string>() : [languageCode],
                    mode = new { type = "verbatim", diarization_mode = "speaker", timestamp_granularities = new[] { "word" } },
                },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1beta/interactions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", key);
        using var response = await client.SendAsync(request, cancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>Longer audio can come back still running; poll until it completes (about 3 minutes max).</summary>
    private static async Task<JsonElement> WaitForInteractionAsync(HttpClient client, string key, JsonElement interaction, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 90; attempt++)
        {
            var status = interaction.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (status == "completed") return interaction;
            if (status is "failed" or "cancelled" || !interaction.TryGetProperty("id", out var idEl) || idEl.GetString() is not { Length: > 0 } id)
                throw new InvalidOperationException($"Gemini transcription ended with status '{status ?? "unknown"}'.");

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1beta/interactions/{Uri.EscapeDataString(id)}");
            request.Headers.Add("x-goog-api-key", key);
            using var response = await client.SendAsync(request, cancellationToken);
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Polling Gemini transcription failed with status {(int)response.StatusCode}. Body: {TruncateForLog(json)}", null, response.StatusCode);
            interaction = JsonDocument.Parse(json).RootElement.Clone();
        }
        throw new TimeoutException("Gemini transcription did not finish in time.");
    }

    public static List<TranscribedWord> ParseTranscribedWords(JsonElement interaction)
    {
        var words = new List<TranscribedWord>();
        if (!interaction.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            return words;

        foreach (var step in steps.EnumerateArray())
        {
            if (step.TryGetProperty("type", out var type) && type.GetString() != "model_output") continue;
            if (!step.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in content.EnumerateArray())
            {
                if (!item.TryGetProperty("annotations", out var annotations) || annotations.ValueKind != JsonValueKind.Array) continue;
                foreach (var a in annotations.EnumerateArray())
                {
                    if (!a.TryGetProperty("type", out var at) || at.GetString() != "word_info") continue;
                    var text = a.TryGetProperty("text", out var t) ? t.GetString() : null;
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    var start = ParseOffsetMs(a, "start_offset");
                    var end = Math.Max(start, ParseOffsetMs(a, "end_offset"));
                    words.Add(new TranscribedWord(text, start, end, a.TryGetProperty("speaker", out var sp) ? sp.GetString() : null));
                }
            }
        }
        return words;
    }

    /// <summary>"1.300s" (or a number of seconds) → 1300.</summary>
    private static int ParseOffsetMs(JsonElement annotation, string property)
    {
        if (!annotation.TryGetProperty(property, out var value)) return 0;
        double seconds = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString()!.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };
        return (int)Math.Round(seconds * 1000);
    }

    /// <summary>
    /// Asks the text model which transcript words were spoken for each script token. Used
    /// only for tokens the character aligner could not match exactly (numbers, misheard words).
    /// </summary>
    public async Task<TokenMatch?[]> AlignTokensWithAiAsync(
        IReadOnlyList<ScriptToken> tokens,
        IReadOnlyList<DialogueLine> lines,
        IReadOnlyList<TranscribedWord> words,
        CancellationToken cancellationToken = default)
    {
        static string Cell(string text) => Regex.Replace(text, @"[\t\r\n]+", " ");

        var script = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (i == 0 || tokens[i - 1].Line != tokens[i].Line)
                script.Append("# line ").Append(tokens[i].Line + 1).Append(" (").Append(lines[tokens[i].Line].Speaker).Append(")\n");
            script.Append(i).Append('\t').Append(Cell(tokens[i].Text)).Append('\n');
        }
        var transcript = new StringBuilder();
        for (var i = 0; i < words.Count; i++)
            transcript.Append(i).Append('\t').Append(Cell(words[i].Text)).Append(words[i].Speaker is { } sp ? "\t" + sp : "").Append('\n');

        var prompt = $$"""
You align a known script to a speech-recognition transcript that has word timestamps.

The SCRIPT is exactly what was said and is the text people will read. The TRANSCRIPT is what a speech-recognition model heard, one entry per word (languages without spaces may be one character per entry). It can contain misheard words, other spellings, numerals instead of spelled-out numbers (or the reverse), merged or split words, missing words and different punctuation.

For every script token, give the range of transcript word indices [s, e] that were spoken for it.
Rules:
- Work in order. Ranges never go backwards: each token's s and e are >= the previous matched token's s and e.
- One token may cover several transcript words, e.g. "25" <-> "twenty" "five", or "咖啡" <-> "咖" "啡".
- Consecutive tokens may share one transcript word when the transcript merged them.
- Match by sound and position, not spelling: a misheard word in the right place still matches.
- If a token was not spoken or cannot be located, use s = -1 and e = -1.
- Transcript words that belong to no token (fillers, repeats, hallucinations) are skipped.
Return exactly one entry per script token, in order, with its index as "t".

SCRIPT TOKENS (index<TAB>token), grouped by line:
{{script}}
TRANSCRIPT WORDS (index<TAB>word<TAB>speaker):
{{transcript}}
""";

        var models = await modelSettings.GetAsync(cancellationToken);
        return await WithModelFallbackAsync("word alignment", models.TextModel, models.FallbackTextModel, async (textModel, key) =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            var body = new
            {
                contents = new[] { new { parts = new[] { new { text = prompt } } } },
                generationConfig = new
                {
                    responseMimeType = "application/json",
                    responseSchema = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            tokens = new
                            {
                                type = "ARRAY",
                                items = new
                                {
                                    type = "OBJECT",
                                    properties = new { t = new { type = "INTEGER" }, s = new { type = "INTEGER" }, e = new { type = "INTEGER" } },
                                    required = new[] { "t", "s", "e" },
                                },
                            },
                        },
                        required = new[] { "tokens" },
                    },
                },
            };
            using var response = await SendTextRequestAsync(textModel, key, body, cancellationToken, reasoning: ReasoningFor(models, textModel));
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Gemini word alignment failed with status {(int)response.StatusCode} for model '{textModel}'. Body: {TruncateForLog(json)}",
                    null,
                    response.StatusCode);
            }

            var raw = JsonDocument.Parse(json).RootElement
                .GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
            using var parsed = JsonDocument.Parse(raw.Replace("```json", "").Replace("```", "").Trim());
            var matches = new TokenMatch?[tokens.Count];
            foreach (var entry in parsed.RootElement.GetProperty("tokens").EnumerateArray())
            {
                if (!entry.TryGetProperty("t", out var tEl) || !tEl.TryGetInt32(out var t)) continue;
                if (!entry.TryGetProperty("s", out var sEl) || !sEl.TryGetInt32(out var s)) continue;
                if (!entry.TryGetProperty("e", out var eEl) || !eEl.TryGetInt32(out var e)) continue;
                if (t < 0 || t >= tokens.Count || s < 0 || e < s || e >= words.Count) continue;
                matches[t] = new TokenMatch(s, e);
            }
            return matches;
        }, cancellationToken);
    }

    /// <summary>The models these keys can use right now, straight from Gemini (not cached).</summary>
    public Task<GeminiModelCatalog> ListModelsAsync(CancellationToken cancellationToken = default) =>
        ModelCatalogCache.GetAsync(ListModelsUncachedAsync, cancellationToken);

    private async Task<GeminiModelCatalog> ListModelsUncachedAsync(CancellationToken cancellationToken)
    {
        return await WithGeminiKeyAsync("list models", async key =>
        {
            var client = httpClientFactory.CreateClient("gemini");
            using var response = await client.GetAsync($"/v1beta/models?pageSize=1000&key={key}", cancellationToken);
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Gemini list models failed with status {(int)response.StatusCode}. Body: {TruncateForLog(json)}", null, response.StatusCode);

            var text = new List<string>();
            var audio = new List<string>();
            var live = new List<string>();
            foreach (var model in JsonDocument.Parse(json).RootElement.GetProperty("models").EnumerateArray())
            {
                var name = (model.GetProperty("name").GetString() ?? "").Replace("models/", "");
                var methods = model.TryGetProperty("supportedGenerationMethods", out var m) && m.ValueKind == JsonValueKind.Array
                    ? m.EnumerateArray().Select(x => x.GetString()).ToHashSet()
                    : [];
                if (name.Length > 0 && methods.Contains("bidiGenerateContent") &&
                    !new[] { "transcribe", "translate", "robotics" }.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) live.Add(name);
                if (name.Length == 0 || !methods.Contains("generateContent")) continue;
                if (name.Contains("tts", StringComparison.OrdinalIgnoreCase)) audio.Add(name);
                else if (!NonTextModelKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) text.Add(name);
            }
            return new GeminiModelCatalog(text, audio, live);
        }, cancellationToken);
    }

    /// <summary>
    /// The keys a call may use, de-duplicated and shuffled. Search strictly requires
    /// the product-approved prefix; never fall back to other keys. The legacy prefix
    /// argument is retained for callers but cannot relax this restriction.
    /// </summary>
    public static string[] SelectKeys(IEnumerable<string> configured, bool webSearch, string webSearchPrefix)
    {
        var keys = configured
            .Select(k => k?.Trim() ?? "")
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (webSearch)
            keys = keys.Where(k => k.StartsWith(AiSearchPolicy.GeminiKeyPrefix, StringComparison.Ordinal)).ToArray();
        for (var i = keys.Length - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (keys[i], keys[j]) = (keys[j], keys[i]);
        }
        return keys;
    }

    private static string MaskKey(string key) => key.Length <= 10 ? "***" : $"{key[..6]}…{key[^4..]}";

    /// <summary>Only quota failures rotate keys; other failures immediately use the configured fallback.</summary>
    private async Task<T> WithModelFallbackAsync<T>(
        string operation, string primaryModel, string? fallbackModel,
        Func<string, string, Task<T>> fn, CancellationToken cancellationToken, bool webSearch = false, bool singleAttempt = false)
    {
        if (singleAttempt || string.Equals(primaryModel, fallbackModel, StringComparison.Ordinal))
            fallbackModel = null;

        try
        {
            if (IsChatGpt(primaryModel)) return await WithChatGptAttemptAsync(operation, primaryModel, () => fn(primaryModel, ""));
            return await WithGeminiKeyAsync(operation, key => fn(primaryModel, key), cancellationToken,
                webSearch: webSearch, model: primaryModel, fallbackAvailable: fallbackModel is not null, singleAttempt: singleAttempt);
        }
        catch (Exception primaryError) when (fallbackModel is not null &&
            primaryError is not ContentRejectedException &&
            (primaryError is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            var stage = operation.Replace(' ', '_').Replace("(", "").Replace(")", "");
            logger.LogWarning(primaryError,
                "AI {Operation} failed on primary model {PrimaryModel}; trying fallback model {FallbackModel}.",
                operation, primaryModel, fallbackModel);
            await events.RecordAsync(AiPipelineSeverity.Warning, stage, "model_fallback_attempted",
                "Primary model failed; trying the configured fallback model.",
                new { primaryModel, fallbackModel }, primaryModel);

            var result = IsChatGpt(fallbackModel) ? await WithChatGptAttemptAsync(operation, fallbackModel, () => fn(fallbackModel, ""))
                : await WithGeminiKeyAsync(operation, key => fn(fallbackModel, key), cancellationToken,
                    webSearch: webSearch, model: fallbackModel);
            logger.LogInformation("AI {Operation} succeeded on fallback model {FallbackModel}.", operation, fallbackModel);
            await events.RecordAsync(AiPipelineSeverity.Info, stage, "model_fallback_succeeded",
                "Generation continued with the configured fallback model.",
                new { primaryModel, fallbackModel }, fallbackModel);
            return result;
        }
    }

    private async Task<T> WithChatGptAttemptAsync<T>(string operation, string model, Func<Task<T>> run)
    {
        using var scope = events.BeginOperation(operation, model);
        var stage = events.CurrentOperation!.Value.Operation;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await events.RecordAsync("info", stage, "model_attempt_started", "Model operation started.", model: model);
        try
        {
            var result = await run();
            await events.RecordAsync("info", stage, "model_attempt_succeeded", "Model output passed pipeline validation.",
                model: model, durationMs: (int)Math.Min(clock.ElapsedMilliseconds, int.MaxValue));
            return result;
        }
        catch (Exception ex)
        {
            await events.RecordAsync("warning", stage, "model_attempt_failed", "Model operation did not complete successfully.",
                new { reason = ex is TimeoutException ? "timeout" : ex is OperationCanceledException ? "cancelled_or_deadline" : "provider_or_validation_error" },
                model, durationMs: (int)Math.Min(clock.ElapsedMilliseconds, int.MaxValue));
            throw;
        }
    }

    /// <summary>
    /// Regular keys rotate on quota failures. Allowlisted paid-fallback requests also
    /// exhaust keys on credential and transient transport/provider failures.
    /// Content rejections remain final after the content retry limit.
    /// </summary>
    private async Task<T> WithGeminiKeyAsync<T>(string operation, Func<string, Task<T>> fn, CancellationToken cancellationToken, bool webSearch = false, string? model = null, bool fallbackAvailable = false, bool singleAttempt = false)
    {
        var stage = operation.Replace(' ', '_').Replace("(", "").Replace(")", "");
        if (webSearch && model != AiSearchPolicy.GeminiModel)
            throw new InvalidOperationException("This Gemini model is not allowed for web search.");
        var plan = await keyHealth.PlanAsync(model, RequestUserId, cancellationToken, webSearch, practiceAudio: practiceAudioRequest.Value, dialogueAudio: dialogueAudioRequest.Value);
        var keys = plan.Keys;
        if (keys.Length == 0)
        {
            var configuredKeys = await keyHealth.RegularKeysAsync(cancellationToken, webSearch);
            await events.RecordAsync(
                fallbackAvailable ? AiPipelineSeverity.Warning : AiPipelineSeverity.Error,
                stage, "all_keys_unavailable",
                "Every configured key is disabled or temporarily cooling down.",
                new { configuredKeys = configuredKeys.Length, model }, model);
            throw new InvalidOperationException($"No eligible Gemini API keys for {operation}.");
        }

        if (singleAttempt) keys = keys.Take(1).ToArray();
        Exception? lastEx = null;
        for (var attempt = 0; attempt < keys.Length; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = keys[attempt];
            if (key == plan.PaidKey && !await keyHealth.StillAllowedAsync(key, RequestUserId, cancellationToken, practiceAudio: practiceAudioRequest.Value, dialogueAudio: dialogueAudioRequest.Value)) break;
            var keyHint = MaskKey(key);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var operationScope = events.BeginOperation(operation, model ?? "unknown");
            try
            {
                await events.RecordAsync(AiPipelineSeverity.Info, stage, "model_attempt_started",
                    "A model attempt started.", new { attempt = attempt + 1, total = keys.Length }, model, keyHint);
                var result = await fn(key);
                await events.RecordAsync(AiPipelineSeverity.Info, stage, "model_attempt_succeeded",
                    "A model attempt succeeded.", new { attempt = attempt + 1, total = keys.Length },
                    model, keyHint, (int)Math.Min(clock.ElapsedMilliseconds, int.MaxValue));
                return result;
            }
            catch (ContentRejectedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Includes HttpClient timeouts (TaskCanceledException without our token cancelled).
                lastEx = ex is HttpRequestException h ? new HttpRequestException("Gemini request failed.", null, h.StatusCode) : new InvalidOperationException("Gemini request failed (" + ex.GetType().Name + ").");
                var failureKind = GeminiKeyHealthService.Classify(ex);
                logger.LogWarning(
                    "Gemini {Operation} failed with key {Key} (attempt {Attempt}/{Total}). {Error}",
                    operation, keyHint, attempt + 1, keys.Length, TruncateForLog(ex.Message.Replace(key, "[redacted]"), 400));
                await events.RecordAsync(
                    AiPipelineSeverity.Warning, stage, "key_failed",
                    TruncateForLog(ex.Message.Replace(key, "[redacted]"), 1000),
                    new { attempt = attempt + 1, total = keys.Length, status = (ex as HttpRequestException)?.StatusCode is { } code ? (int)code : (int?)null, exception = ex.GetType().Name, failureKind = failureKind.ToString() },
                    model, keyHint);
                if (failureKind == GeminiKeyFailureKind.ModelUnavailable && plan.PaidKey is null)
                {
                    await events.RecordAsync(
                        fallbackAvailable ? AiPipelineSeverity.Warning : AiPipelineSeverity.Error,
                        stage, "model_unavailable",
                        "The model is temporarily unavailable; remaining keys for this model were skipped.",
                        new { status = 503, skippedKeys = keys.Length - attempt - 1, fallbackAvailable }, model);
                    // Let WithModelFallbackAsync change the model without exhausting keys.
                    // Do not disable or cool down a healthy key for model-level overload.
                    throw new InvalidOperationException(singleAttempt
                        ? $"The selected Gemini model failed for {operation}; no retry or fallback was attempted."
                        : $"Gemini model is temporarily unavailable for {operation}.", lastEx);
                }
                if (failureKind == GeminiKeyFailureKind.QuotaLimited)
                {
                    var retryAt = keyHealth.CoolDown(key, model);
                    await events.RecordAsync(AiPipelineSeverity.Warning, stage, "key_quota_cooldown",
                        "Quota-limited key is temporarily paused for this model.",
                        new { retryAt, model }, model, keyHint);
                }
                else if (failureKind == GeminiKeyFailureKind.InvalidKey)
                {
                    await keyHealth.MarkInvalidAsync(key, "Invalid, revoked, or blocked key", cancellationToken);
                    await events.RecordAsync(AiPipelineSeverity.Error, stage, "key_disabled",
                        "A confirmed invalid key was disabled until an admin retries it.",
                        new { model }, model, keyHint);
                }
                if (failureKind != GeminiKeyFailureKind.QuotaLimited &&
                    !(plan.PaidKey is not null && (failureKind == GeminiKeyFailureKind.InvalidKey || GeminiKeyHealthService.RetryableProviderFailure(ex))))
                {
                    await events.RecordAsync(
                        fallbackAvailable ? AiPipelineSeverity.Warning : AiPipelineSeverity.Error,
                        stage, "key_rotation_skipped",
                        "This failure is not a quota limit; remaining keys for this model were skipped.",
                        new { skippedKeys = keys.Length - attempt - 1, fallbackAvailable, failureKind = failureKind.ToString() }, model);
                    throw new InvalidOperationException(singleAttempt
                        ? $"The selected Gemini model failed for {operation}; no retry or fallback was attempted."
                        : $"Gemini model failed for {operation}; key rotation was not applicable.", lastEx);
                }
            }
        }
        await events.RecordAsync(
            fallbackAvailable ? AiPipelineSeverity.Warning : AiPipelineSeverity.Error, stage, "all_keys_failed",
            lastEx is null ? null : "Gemini attempts exhausted (" + lastEx.GetType().Name + ").",
            new { keys = keys.Length, webSearch },
            model);
        throw new InvalidOperationException(singleAttempt
            ? $"The selected Gemini model failed for {operation}; no retry or fallback was attempted."
            : $"All Gemini API keys failed for {operation}.", lastEx);
    }

    // ── Internal deserialization types ───────────────────────────────

    private record RawDialogue(
        [property: JsonPropertyName("title")]           string?   Title,
        [property: JsonPropertyName("speaker1_gender")] string?   Speaker1Gender,
        [property: JsonPropertyName("speaker1_styles")] string[]? Speaker1Styles,
        [property: JsonPropertyName("speaker2_gender")] string?   Speaker2Gender,
        [property: JsonPropertyName("speaker2_styles")] string[]? Speaker2Styles,
        [property: JsonPropertyName("lines")]           RawLine[]? Lines);

    private record RawLine(
        [property: JsonPropertyName("speaker")] string? Speaker,
        [property: JsonPropertyName("text")]    string? Text,
        [property: JsonPropertyName("shortCues")] string[]? ShortCues);

    private record RawCueTiming(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("startMs")] int StartMs,
        [property: JsonPropertyName("endMs")] int EndMs);

    private sealed record ShortCueValidationResult(
        IReadOnlyList<string> ShortCues,
        ShortCueValidationFailure? Failure);
}

// ── Public result types ───────────────────────────────────────────────

public record GeneratedDialogue(
    string Title,
    string Voice1,
    string Voice2,
    DialogueLine[] Lines,
    IReadOnlyList<ShortCueValidationFailure> ShortCueValidationFailures)
{
    [JsonIgnore]
    public DialogueDurationPlan? DurationPlan { get; init; }
    [JsonIgnore]
    public string Level { get; init; } = AudioLevels.Intermediate;
}

public record DialogueLine(string Speaker, string Text)
{
    public IReadOnlyList<string> ShortCues { get; init; } = [];
}

public record ShortCueValidationFailure(
    int LineIndex,
    string LineText,
    IReadOnlyList<string> RawShortCues,
    string Reason,
    IReadOnlyList<string> ExpectedTokens,
    IReadOnlyList<string> ActualTokens,
    int? FirstMismatchTokenIndex,
    int? InvalidBoundaryCueIndex);

public record VideoTranscriptCueRecord(int Index, int StartMs, int EndMs, string Text);

public class ContentRejectedException(string message, string reason = "unspecified", string? explanation = null) : Exception(message)
{
    // Provider diagnostics stay in admin events; only controlled messages reach clients.
    public string Reason { get; } = reason;
    public string? Explanation { get; } = explanation;

    public static ContentRejectedException FromReason(string? reason, string? explanation = null)
    {
        var normalized = reason?.Trim().ToLowerInvariant();
        var message = normalized switch
        {
            "restricted_topic" => "This topic cannot be used for generation. Please choose a different scenario.",
            "no_suitable_news" => "No suitable recent news was found. Please try again later or choose a different scenario.",
            "same_gender_required" => "This scenario requires two speakers of the same gender. Please choose a scenario that allows one male and one female speaker.",
            _ => "This scenario could not be generated. Please try again or choose a different scenario."
        };
        return new(message, normalized is "restricted_topic" or "no_suitable_news" or "same_gender_required" ? normalized : "unspecified", explanation);
    }
}

public record GeneratedAudio(byte[] Bytes, string ContentType, string FileExtension, int DurationMs)
{
    [JsonIgnore] public string? ActualModel { get; init; }
    [JsonIgnore] public string? Voice { get; init; }
}

public record GeminiModelCatalog(IReadOnlyList<string> TextModels, IReadOnlyList<string> AudioModels, IReadOnlyList<string>? LiveModels = null);
