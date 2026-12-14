namespace OmlMemory.Extraction;

/// <summary>
/// Deterministic preference-question detection (Phase 4, no LLM): does the query ask what someone likes, prefers,
/// loves, hates or wants? Mirrors <see cref="TimeIntent"/>'s contract: when nothing matches, scoring is exactly as
/// before. Strong nouns ("favorite", "preference") count anywhere; preference verbs ("like", "prefer", ...) and
/// advice requests ("recommend", "suggest", "tips", ...) count only in a question shape, so statements such as
/// "it looks like the deploy failed" or "the docs suggest restarting" never trigger.
/// </summary>
public static class PreferenceIntent
{
    private static readonly HashSet<string> StrongWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "favorite", "favorites", "favourite", "favourites", "preference", "preferences",
    };

    private static readonly HashSet<string> VerbWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "like", "likes", "liked", "love", "loves", "loved", "prefer", "prefers", "preferred",
        "hate", "hates", "hated", "dislike", "dislikes", "enjoy", "enjoys", "enjoyed", "want", "wants",
    };

    // Advice-request shapes ("Can you recommend ...", "Any tips for ...") are how LongMemEval phrases its
    // single-session-preference questions: the answer lives in the user's own preference statements.
    private static readonly HashSet<string> AdviceWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "recommend", "recommends", "recommendation", "recommendations", "suggest", "suggests",
        "suggestion", "suggestions", "tip", "tips", "advice", "idea", "ideas",
    };

    private static readonly HashSet<string> QuestionStarters = new(StringComparer.OrdinalIgnoreCase)
    {
        "what", "which", "who", "whom", "whose", "does", "do", "did", "is", "are", "was", "were",
        "would", "should", "can", "could", "any",
    };

    /// <summary>Words that state a preference inside a record's text (the record-side half of the boost).</summary>
    private static readonly HashSet<string> TextWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "like", "likes", "liked", "love", "loves", "loved", "prefer", "prefers", "preferred", "favorite",
        "favourite", "hate", "hates", "dislike", "dislikes", "enjoy", "enjoys", "wants", "choose", "chose",
        "picks", "picked",
    };

    /// <summary>True when <paramref name="query"/> is shaped like a preference question.</summary>
    public static bool Detect(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var words = Split(query);
        foreach (var w in words)
        {
            if (StrongWords.Contains(w)) return true;
        }

        if (words.Length == 0) return false;
        if (!query.Contains('?') && !QuestionStarters.Contains(words[0])) return false;
        foreach (var w in words)
        {
            if (VerbWords.Contains(w) || AdviceWords.Contains(w)) return true;
        }

        return false;
    }

    /// <summary>True when <paramref name="text"/> states a preference (used to boost the record, not the
    /// query).</summary>
    public static bool TextStatesPreference(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var w in Split(text))
        {
            if (TextWords.Contains(w)) return true;
        }

        return false;
    }

    private static string[] Split(string s) =>
        s.ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(static w => w.Trim('.', ',', ':', ';', '!', '?', '(', ')', '[', ']', '"', '\''))
            .Where(static w => w.Length > 0)
            .ToArray();
}
