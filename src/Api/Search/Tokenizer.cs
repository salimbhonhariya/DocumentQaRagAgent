using System.Text.RegularExpressions;

namespace DocQa.Api.Search;

/// <summary>Minimal keyword extraction for the local search and fake AI providers.</summary>
internal static partial class Tokenizer
{
    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "have", "how", "i", "in",
        "is", "it", "many", "much", "must", "of", "on", "or", "our", "should", "that", "the", "their", "there", "this",
        "to", "was", "we", "what", "when", "where", "which", "who", "why", "will", "with", "you", "your", "about", "any",
    ];

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    public static HashSet<string> Keywords(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => Stem(m.Value)).Where(w => !StopWords.Contains(w)).ToHashSet();

    private static string Stem(string word) =>
        word.Length > 4 && word.EndsWith("ies") ? word[..^3] + "y"
        : word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss") ? word[..^1]
        : word;
}
