using System.Globalization;
using System.Text;
using BanteraApi.Chat;
using Lucene.Net.Analysis.Ja;
using Lucene.Net.Analysis.Ja.TokenAttributes;
using Lucene.Net.Analysis.TokenAttributes;

namespace BanteraApi.Languages;

internal static class JapaneseKana
{
    internal const string Instruction =
        "Write all Japanese replies, examples and suggested learner phrases in hiragana and katakana, with normal punctuation. " +
        "Spell Japanese numbers and names in kana. Never echo kanji from the learner, history, or a tool in your written answer. " +
        "For example: きょうはコーヒーをのみます。 Keep spoken Japanese natural, with the same words and pronunciation. ";

    internal static bool Applies(string? locale, string? level) =>
        level is "A0" or "A1" or "A2" && ChatLanguageResolver.Resolve(locale)?.MatchKey == "ja";

    internal static bool HasKanji(string text) => text.EnumerateRunes().Any(IsKanji);

    internal static bool IsKanaText(string text) =>
        text.EnumerateRunes().Any(r => IsKana(r) && Rune.GetUnicodeCategory(r) == UnicodeCategory.OtherLetter) &&
        text.EnumerateRunes().All(r => IsKana(r) || Rune.IsWhiteSpace(r) || Rune.IsPunctuation(r));

    private static bool IsKana(Rune r) => r.Value is >= 0x3041 and <= 0x309f or >= 0x30a1 and <= 0x30ff
        or >= 0x31f0 and <= 0x31ff or >= 0xff66 and <= 0xff9f;

    private static bool IsKanji(Rune r) => r.Value is 0x3005 or 0x3007 or 0x303b
        or >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af;

    private static bool IsVariationSelector(Rune r) => r.Value is >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef;

    // A full sentence gives the dictionary context. Reuse its reading only for tokens
    // containing kanji, preserving existing kana, markup, spaces and punctuation.
    internal static string Display(string text) => Rewrite(text, out _);

    internal static string? Reading(string text)
    {
        var result = Rewrite(text, out var complete);
        // This is a spelling fallback. The normal matcher owns numeric notation
        // and confidence checks, including decimals and counters.
        if (!complete || result.EnumerateRunes().Any(Rune.IsNumber)) return null;
        return string.Concat(result.Normalize(NormalizationForm.FormKC).EnumerateRunes()
            .Where(r => Rune.IsLetter(r) || Rune.GetUnicodeCategory(r) == UnicodeCategory.NonSpacingMark)
            .Select(r => ToHiragana(r).ToString()));
    }

    // Project saved pronunciation boundaries through the same whole-sentence
    // conversion as Display. An isolated word can have a different reading.
    internal static string[] DisplayParts(string[] parts)
    {
        var text = string.Concat(parts);
        if (!HasKanji(text)) return parts;
        var replacements = new List<(int Start, int End, int DisplayEnd)>();
        var display = Rewrite(text, out var complete, replacements);
        if (!complete) return parts.Select(Display).ToArray();

        var result = new string[parts.Length];
        int sourceEnd = 0, displayStart = 0, next = 0, delta = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            sourceEnd += RemoveIdeographicVariants(parts[i]).Length;
            while (next < replacements.Count && replacements[next].End <= sourceEnd)
            {
                var change = replacements[next++];
                delta = change.DisplayEnd - change.End;
            }
            // Never guess where to divide a dictionary reading. The caller
            // accepts the old per-part mapping only if it reconstructs Display.
            if (next < replacements.Count && replacements[next].Start < sourceEnd)
                return parts.Select(Display).ToArray();
            var displayEnd = sourceEnd + delta;
            result[i] = display[displayStart..displayEnd];
            displayStart = displayEnd;
        }
        return result;
    }

    private static string RemoveIdeographicVariants(string text)
    {
        if (!text.EnumerateRunes().Any(IsVariationSelector)) return text;
        var cleaned = new StringBuilder(text.Length);
        var afterKanji = false;
        foreach (var rune in text.EnumerateRunes())
        {
            // Remove ideographic variants for lookup, preserving emoji presentation.
            if (!afterKanji || !IsVariationSelector(rune)) cleaned.Append(rune);
            afterKanji = IsKanji(rune);
        }
        return cleaned.ToString();
    }

    private static string Rewrite(string text, out bool complete,
        List<(int Start, int End, int DisplayEnd)>? replacements = null)
    {
        complete = true;
        if (!HasKanji(text)) return text;

        var source = RemoveIdeographicVariants(text);
        using var tokenizer = new JapaneseTokenizer(new StringReader(source), null, false, JapaneseTokenizerMode.NORMAL);
        var offsets = tokenizer.AddAttribute<IOffsetAttribute>();
        var reading = tokenizer.AddAttribute<IReadingAttribute>();
        var result = new StringBuilder();
        var end = 0;
        tokenizer.Reset();
        while (tokenizer.IncrementToken())
        {
            var start = offsets.StartOffset;
            AppendUnknown(result, source[end..start], ref complete);
            end = offsets.EndOffset;
            var token = source[start..end];
            if (!HasKanji(token)) result.Append(token);
            else if (reading.GetReading() is { Length: > 0 } kana && IsKanaText(kana))
            {
                foreach (var rune in kana.EnumerateRunes()) result.Append(ToHiragana(rune));
                replacements?.Add((start, end, result.Length));
            }
            else AppendUnknown(result, token, ref complete);
        }
        tokenizer.End();
        AppendUnknown(result, source[end..], ref complete);
        return result.ToString();
    }

    private static Rune ToHiragana(Rune r) =>
        r.Value is >= 0x30a1 and <= 0x30f6 or 0x30fd or 0x30fe ? new Rune(r.Value - 0x60) : r;

    private static void AppendUnknown(StringBuilder result, string text, ref bool complete)
    {
        var replacing = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsKanji(rune))
            {
                if (!replacing) result.Append('…');
                complete = false;
                replacing = true;
            }
            else
            {
                result.Append(rune);
                replacing = false;
            }
        }
    }
}
