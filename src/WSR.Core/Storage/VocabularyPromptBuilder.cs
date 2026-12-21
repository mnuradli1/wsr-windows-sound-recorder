namespace WSR.Core.Storage;

/// <summary>
/// Normalizes user-maintained domain glossaries (people, company names, acronyms,
/// Indonesian-English technical terms) for both Whisper initial_prompt biasing and
/// LLM summarization/title spelling consistency.
/// </summary>
public static class VocabularyPromptBuilder
{
    public static IReadOnlyList<string> ParseTerms(string? rawVocabulary)
    {
        if (string.IsNullOrWhiteSpace(rawVocabulary))
        {
            return [];
        }

        return rawVocabulary
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();
    }

    public static string? BuildWhisperInitialPrompt(string? rawVocabulary, int maxChars = 480)
    {
        var terms = ParseTerms(rawVocabulary);
        if (terms.Count == 0)
        {
            return null;
        }

        var joined = string.Join(", ", terms);
        var prompt = $"Glossary and names: {joined}.";
        return prompt.Length <= maxChars ? prompt : prompt[..maxChars].TrimEnd(',', ' ') + ".";
    }

    public static string? BuildLlmVocabularyContext(string? rawVocabulary)
    {
        var terms = ParseTerms(rawVocabulary);
        if (terms.Count == 0)
        {
            return null;
        }

        return "Use these exact spellings for names and domain terms whenever mentioned: " + string.Join(", ", terms) + ".";
    }
}
