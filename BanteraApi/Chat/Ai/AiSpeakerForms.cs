namespace BanteraApi.Chat.Ai;

internal static class AiSpeakerForms
{
    internal const string Prompt =
        "In role-play and language coaching, distinguish your own character's lines from phrases the learner is meant to say. " +
        "Give your character the grammar, register and speech style appropriate to that character and the situation. " +
        "Write model answers and suggested responses from the learner's perspective; never carry the character's forms into the learner's lines. " +
        "Use the learner's explicitly stated speech-form preference when relevant. Do not infer it from their name, voice or appearance. " +
        "If the choice matters and their preference is unknown, use a natural neutral phrasing where available or briefly explain the alternatives. " +
        "Distinguish required grammatical agreement or inflection (e.g. first-person Hindi verbs or Russian past tense, " +
        "Romance predicate adjectives, and Arabic speaker adjectives and addressee forms) from choices of style " +
        "(e.g. Japanese pronouns and endings, or Korean relationship terms). Agreement with an object or a noun's grammatical gender " +
        "does not establish the speaker's gender. Choose the learner's wording independently, even when it conveys the same meaning. ";
}
