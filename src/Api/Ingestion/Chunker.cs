using System.Text.RegularExpressions;
using DocQa.Api.Infrastructure;

namespace DocQa.Api.Ingestion;

public sealed record TextChunk(int Index, int? Page, string? Section, string Text);

/// <summary>
/// Splits on paragraph, then sentence boundaries, with overlap. Chunks never cross a
/// page, so the page number in a citation is always exact. The nearest heading above
/// a chunk is kept as its section.
/// </summary>
public sealed partial class Chunker(ChunkingOptions options)
{
    [GeneratedRegex(@"^#{1,6}\s+(.+?)\s*#*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceEnd();

    public IReadOnlyList<TextChunk> Chunk(ExtractedDocument document)
    {
        var chunks = new List<TextChunk>();
        string? section = null;

        foreach (var page in document.Pages)
        {
            var current = "";
            string? currentSection = section;

            void Flush(bool keepOverlap)
            {
                var text = current.Trim();
                if (text.Length > 0) chunks.Add(new TextChunk(chunks.Count, page.Page, currentSection, text));
                current = keepOverlap ? Overlap(text) : "";
            }

            foreach (var block in Blocks(page.Text))
            {
                var heading = Heading().Match(block);
                if (heading.Success)
                {
                    // Start a new chunk per section, so a citation never mixes two sections.
                    Flush(keepOverlap: false);
                    section = currentSection = heading.Groups[1].Value;
                    current = section + "\n";
                    continue;
                }
                foreach (var piece in Split(block))
                {
                    if (current.Length > 0 && current.Length + piece.Length + 1 > options.MaxChars)
                        Flush(keepOverlap: true);
                    current += (current.Length == 0 || current.EndsWith('\n') ? "" : "\n") + piece;
                }
            }
            // A heading with no text under it isn't useful on its own.
            if (current.Trim() != currentSection) Flush(keepOverlap: false);
        }
        return chunks;
    }

    private static IEnumerable<string> Blocks(string text)
    {
        var paragraph = new List<string>();
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || Heading().IsMatch(line))
            {
                if (paragraph.Count > 0) yield return string.Join(' ', paragraph);
                paragraph.Clear();
                if (line.Length > 0) yield return line;
            }
            else paragraph.Add(line);
        }
        if (paragraph.Count > 0) yield return string.Join(' ', paragraph);
    }

    private IEnumerable<string> Split(string block)
    {
        if (block.Length <= options.MaxChars) return [block];
        return SentenceEnd().Split(block).SelectMany(s =>
            s.Length <= options.MaxChars ? [s] : s.Chunk(options.MaxChars).Select(c => new string(c)));
    }

    private string Overlap(string text)
    {
        if (options.OverlapChars <= 0 || text.Length <= options.OverlapChars) return "";
        var tail = text[^options.OverlapChars..];
        var space = tail.IndexOf(' ');
        return space < 0 ? tail : tail[(space + 1)..];
    }
}
