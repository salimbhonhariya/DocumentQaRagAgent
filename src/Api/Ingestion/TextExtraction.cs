using System.Text;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Core;
using DocQa.Api.Infrastructure;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocQa.Api.Ingestion;

/// <summary>Page is null for formats without fixed pages (Word, text, Markdown).</summary>
public sealed record PageText(int? Page, string Text);

public sealed record ExtractedDocument(IReadOnlyList<PageText> Pages, string Extractor, int? PageCount);

/// <summary>An expected failure whose message is safe to show to the user.</summary>
public sealed class IngestionException(string message) : Exception(message);

public interface ITextExtractor
{
    Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct);
}

public sealed class TextExtractor(AppOptions options, IServiceProvider services) : ITextExtractor
{
    public async Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();

        var result = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".txt" or ".md" => new ExtractedDocument([new PageText(null, Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'))], "text", null),
            ".docx" => ExtractDocx(bytes),
            ".pdf" when options.DocumentIntelligence.Enabled => await ExtractWithDocumentIntelligence(bytes, ct),
            ".pdf" => ExtractPdf(bytes),
            var ext => throw new IngestionException($"No text extractor for '{ext}' files."),
        };

        if (result.Pages.All(p => string.IsNullOrWhiteSpace(p.Text)))
            throw new IngestionException(options.DocumentIntelligence.Enabled
                ? "No text was found in the document."
                : "No text was found. If this is a scanned PDF, turn on Document Intelligence (OCR) and re-index.");
        return result;
    }

    private static ExtractedDocument ExtractPdf(byte[] bytes)
    {
        try
        {
            using var pdf = PdfDocument.Open(bytes);
            var pages = pdf.GetPages().Select(p => new PageText(p.Number, ContentOrderTextExtractor.GetText(p))).ToList();
            return new ExtractedDocument(pages, "pdfpig", pages.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IngestionException("The PDF couldn't be read. It may be damaged or password-protected.");
        }
    }

    /// <summary>Headings become Markdown headings, so the chunker can record the section.</summary>
    private static ExtractedDocument ExtractDocx(byte[] bytes)
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(bytes, writable: false), false);
        var body = doc.MainDocumentPart?.Document?.Body ?? throw new IngestionException("The Word document has no content.");
        var text = new StringBuilder();
        foreach (var element in body.ChildElements)
        {
            switch (element)
            {
                case Paragraph paragraph:
                    var style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
                    var line = paragraph.InnerText.Trim();
                    if (line.Length == 0) continue;
                    text.Append(style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) || style == "Title" ? "# " : "");
                    text.Append(line).Append("\n\n");
                    break;
                case Table table:
                    foreach (var row in table.Elements<TableRow>())
                        text.AppendLine(string.Join(" | ", row.Elements<TableCell>().Select(c => c.InnerText.Trim())));
                    text.AppendLine();
                    break;
            }
        }
        return new ExtractedDocument([new PageText(null, text.ToString())], "openxml", null);
    }

    private async Task<ExtractedDocument> ExtractWithDocumentIntelligence(byte[] bytes, CancellationToken ct)
    {
        var endpoint = options.DocumentIntelligence.Endpoint
            ?? throw new InvalidOperationException("DocumentIntelligence:Endpoint is required when it is enabled.");
        var client = new DocumentIntelligenceClient(new Uri(endpoint), services.GetRequiredService<TokenCredential>());
        var operation = await client.AnalyzeDocumentAsync(WaitUntil.Completed, "prebuilt-layout", BinaryData.FromBytes(bytes), ct);
        var result = operation.Value;
        var pages = result.Pages.Select(page =>
        {
            var text = string.Concat(page.Spans.Select(s => result.Content.Substring(s.Offset, s.Length)));
            return new PageText(page.PageNumber, text);
        }).ToList();
        return new ExtractedDocument(pages, "document-intelligence", pages.Count);
    }
}
