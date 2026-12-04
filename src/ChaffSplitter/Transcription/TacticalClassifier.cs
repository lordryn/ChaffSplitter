using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ChaffSplitter.Transcription;

public static class TacticalClassifier
{
    private static readonly string[] HallucinationPhrases =
    {
        "[BLANK_AUDIO]",
        "(blank audio)",
        "[ Silence ]",
        "[SILENCE]",
        "[Music]",
        "(music)",
        "[Static]",
        "(static)",
        "[Radio static]",
        "Thank you for watching",
        "Thanks for watching",
        "Thank you",
        "Subscribe to",
        "Subtitles by",
        "Amara.org",
        "Star Citizen SRS fleet comms",
        "you"
    };

    public static bool IsLikelyHallucination(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return true;

        var trimmed = rawText.Trim();

        if ((trimmed.StartsWith('[') && trimmed.EndsWith(']')) ||
            (trimmed.StartsWith('(') && trimmed.EndsWith(')')) ||
            (trimmed.StartsWith('*') && trimmed.EndsWith('*')))
        {
            return true;
        }

        var alphaNum = Regex.Replace(trimmed, @"[^a-zA-Z0-9]", "");
        if (alphaNum.Length <= 1)
            return true;

        foreach (var phrase in HallucinationPhrases)
        {
            if (string.Equals(trimmed.TrimEnd('.', '!', '?', ','), phrase, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Reject if Whisper merely echoed a chunk of the vocabulary prompt verbatim
        if (trimmed.StartsWith("Quantum drive, QT, OM-1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("OM-1, OM-2, OM-3, OM-4", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static string CleanTranscript(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        // Strip inline [static] / (radio click) tags
        var cleaned = Regex.Replace(rawText, @"\[[^\]]*\]|\([^\)]*\)", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();

        // Collapse runaway Whisper n-gram repetition loops (e.g. "copy that copy that copy that" -> "copy that")
        cleaned = CollapseRepetitionLoops(cleaned);
        return cleaned;
    }

    /// <summary>
    /// Detects and collapses consecutive repeated 1-to-6 word sequences caused by Whisper decoder loops,
    /// while preserving intentional tactical doubles like "Break break!".
    /// </summary>
    public static string CollapseRepetitionLoops(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3)
            return text;

        // Pass 1: collapse phrases of length N (from 6 words down to 1 word) repeated >= 3 times
        // (or >= 2 times when phrase length >= 2 words and isn't "break break")
        for (int n = Math.Min(6, words.Length / 2); n >= 1; n--)
        {
            var result = new List<string>(words.Length);
            int i = 0;
            while (i < words.Length)
            {
                if (i + n <= words.Length)
                {
                    int reps = 1;
                    while (i + (reps + 1) * n <= words.Length &&
                           PhraseEquals(words, i, i + reps * n, n))
                    {
                        reps++;
                    }

                    bool isIntentionalDouble = (n == 1 && reps == 2 &&
                        (NormalizeWord(words[i]) is "break" or "mayday" or "pan" or "no" or "go"));

                    int minCollapseReps = n >= 2 ? 2 : 3;
                    if (reps >= minCollapseReps && !isIntentionalDouble)
                    {
                        for (int k = 0; k < n; k++)
                            result.Add(words[i + k]);
                        i += reps * n;
                        continue;
                    }
                }

                result.Add(words[i]);
                i++;
            }

            words = result.ToArray();
        }

        return string.Join(' ', words);
    }

    private static bool PhraseEquals(string[] words, int startA, int startB, int len)
    {
        for (int k = 0; k < len; k++)
        {
            if (!string.Equals(NormalizeWord(words[startA + k]), NormalizeWord(words[startB + k]), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string NormalizeWord(string w) =>
        w.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '-').ToLowerInvariant();

    public static (bool IsPriority, string MatchedKeyword) CheckPriority(string text, IEnumerable<string> priorityKeywords)
    {
        if (string.IsNullOrWhiteSpace(text))
            return (false, string.Empty);

        foreach (var kw in priorityKeywords)
        {
            var token = kw?.Trim();
            if (string.IsNullOrEmpty(token))
                continue;

            var pattern = $@"\b{Regex.Escape(token)}";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
            {
                return (true, token.ToUpperInvariant());
            }
        }

        return (false, string.Empty);
    }
}
