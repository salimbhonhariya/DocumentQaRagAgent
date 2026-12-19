using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocQa.Api.Ai;
using DocQa.Api.Chat;
using DocQa.Api.Documents;
using DocQa.Api.Ingestion;
using DocQa.Api.Search;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.DependencyInjection;
using PdfPageSize = UglyToad.PdfPig.Content.PageSize;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DocQa.Api.Tests;

public class UploadToAnswerTests
{
    [Fact]
    public async Task Upload_index_and_ask_returns_an_answer_with_citations()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var doc = await client.UploadFixtureAsync("employee-handbook.md", "hr, Policies");

        Assert.True(doc.ChunkCount > 1);
        Assert.Equal(["hr", "policies"], doc.Tags);

        var result = await client.AskAsync("How many weeks of paid parental leave are provided?", doc.Id);

        Assert.Equal("citations", result.EventTypes[0]);
        Assert.Equal("done", result.EventTypes[^1]);
        Assert.True(result.Done!.Grounded);
        Assert.Contains("16 weeks", result.Done.Answer);
        var cited = result.Citations.Single(c => c.Number == result.Done.Cited[0]);
        Assert.Equal(doc.Id, cited.DocumentId);
        Assert.Equal("employee-handbook.md", cited.FileName);
        Assert.Equal("Parental leave", cited.Section);
        Assert.Contains("16 weeks", cited.Excerpt);
        Assert.StartsWith(doc.Id, cited.ChunkId);
        Assert.Equal(doc.BlobName, cited.BlobName);
    }

    [Fact]
    public async Task Pdf_citations_carry_the_exact_page()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var doc = await client.UploadAsync("building.pdf",
            Pdf("The office opens at eight in the morning.", "The emergency exit is beside the north staircase."), "application/pdf");
        doc = await client.WaitAsync(doc.Id, DocumentStatus.Ready);

        var result = await client.AskAsync("Where is the emergency exit?", doc.Id);

        Assert.Equal(2, doc.PageCount);
        Assert.Equal(2, result.Citations[0].Page);
        Assert.Contains("north staircase", result.Done!.Answer);
    }

    [Fact]
    public async Task Word_headings_become_citation_sections()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var doc = await client.UploadAsync("travel.docx", Docx(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        await client.WaitAsync(doc.Id, DocumentStatus.Ready);

        var result = await client.AskAsync("Which class should flights be booked in?", doc.Id);

        Assert.Equal("Flights", result.Citations[0].Section);
        Assert.Contains("economy", result.Done!.Answer);
    }

    [Fact]
    public async Task Questions_only_use_the_selected_documents()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var handbook = await client.UploadFixtureAsync("employee-handbook.md");
        var security = await client.UploadFixtureAsync("security-policy.txt");
        const string question = "How many characters must passwords contain?";

        Assert.True((await client.AskAsync(question, security.Id)).Done!.Grounded);
        var outOfScope = await client.AskAsync(question, handbook.Id);

        Assert.True(outOfScope.Done!.Refused);
        Assert.DoesNotContain(outOfScope.Citations, c => c.DocumentId == security.Id);
    }

    [Fact]
    public async Task Asking_without_documents_is_blocked()
    {
        await using var app = new ApiFactory();
        var response = await app.ClientFor().AskRawAsync("Anything?");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("no_documents", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unindexed_documents_block_the_question_or_produce_a_warning()
    {
        var gate = new GatedExtractor();
        await using var app = new ApiFactory(s => s.AddSingleton<ITextExtractor>(gate));
        var client = app.ClientFor();
        var ready = await client.UploadFixtureAsync("employee-handbook.md");
        gate.Hold = true;
        var pending = await client.UploadAsync("security-policy.txt", ApiClient.Fixture("security-policy.txt"), "text/plain");

        var blocked = await client.AskRawAsync("How long must passwords be?", pending.Id);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var body = await blocked.Content.ReadAsStringAsync();
        Assert.Contains("documents_not_ready", body);
        Assert.Contains("security-policy.txt", body);

        var partial = await client.AskAsync("How many weeks of parental leave are provided?", ready.Id, pending.Id);
        Assert.Equal("warning", partial.EventTypes[0]);
        Assert.Equal(pending.Id, Assert.Single(partial.Warning!.Skipped).Id);
        Assert.True(partial.Done!.Grounded);

        Assert.Equal(HttpStatusCode.Conflict, (await client.Http.PostAsync($"/api/documents/{pending.Id}/reindex", null)).StatusCode);
        gate.Release();
        await client.WaitAsync(pending.Id, DocumentStatus.Ready);
    }

    [Fact]
    public async Task Delete_removes_the_record_the_blob_and_the_chunks()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var keep = await client.UploadFixtureAsync("security-policy.txt");
        var doc = await client.UploadFixtureAsync("employee-handbook.md");
        var blobs = (InMemoryBlobStore)app.Services.GetRequiredService<IDocumentBlobStore>();
        var index = app.Services.GetRequiredService<ISearchIndex>();
        Assert.True(blobs.Exists(doc.BlobName));
        Assert.True(await index.CountAsync("tenant-a", doc.Id, doc.Version, default) > 0);

        Assert.Equal(HttpStatusCode.NoContent, (await client.Http.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await client.Http.GetAsync($"/api/documents/{doc.Id}")).StatusCode);
        Assert.False(blobs.Exists(doc.BlobName));
        Assert.Equal(0, await index.CountAsync("tenant-a", doc.Id, doc.Version, default));
        Assert.Equal(HttpStatusCode.NotFound, (await client.AskRawAsync("Parental leave?", doc.Id)).StatusCode);
        Assert.True((await client.AskAsync("How many weeks of parental leave?", keep.Id)).Done!.Refused);
    }

    [Fact]
    public async Task Deleting_during_ingestion_leaves_no_chunks_behind()
    {
        var gate = new GatedExtractor { Hold = true };
        await using var app = new ApiFactory(s => s.AddSingleton<ITextExtractor>(gate));
        var client = app.ClientFor();
        var doc = await client.UploadAsync("employee-handbook.md", ApiClient.Fixture("employee-handbook.md"), "text/markdown");
        await client.WaitAsync(doc.Id, DocumentStatus.Processing);

        await client.Http.DeleteAsync($"/api/documents/{doc.Id}");
        gate.Release();
        await Task.Delay(300);

        Assert.Equal(0, await app.Services.GetRequiredService<ISearchIndex>().CountAsync("tenant-a", doc.Id, 1, default));
        Assert.Equal(HttpStatusCode.NotFound, (await client.Http.GetAsync($"/api/documents/{doc.Id}")).StatusCode);
    }

    [Fact]
    public async Task Reindex_replaces_the_old_chunks()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var doc = await client.UploadFixtureAsync("employee-handbook.md");

        Assert.Equal(HttpStatusCode.Accepted, (await client.Http.PostAsync($"/api/documents/{doc.Id}/reindex", null)).StatusCode);
        var again = await client.WaitAsync(doc.Id, DocumentStatus.Ready);

        var index = app.Services.GetRequiredService<ISearchIndex>();
        Assert.Equal(2, again.Version);
        Assert.Equal(0, await index.CountAsync("tenant-a", doc.Id, 1, default));
        Assert.Equal(again.ChunkCount, (int)await index.CountAsync("tenant-a", doc.Id, 2, default));
    }

    [Theory]
    [InlineData("bob", "tenant-a")]
    [InlineData("alice", "tenant-b")]
    public async Task Other_users_and_tenants_cannot_see_or_query_a_document(string user, string tenant)
    {
        await using var app = new ApiFactory();
        var doc = await app.ClientFor("alice", "tenant-a").UploadFixtureAsync("employee-handbook.md");
        var other = app.ClientFor(user, tenant);

        Assert.Equal("[]", await other.Http.GetStringAsync("/api/documents"));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync($"/api/documents/{doc.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync($"/api/documents/{doc.Id}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode);

        await other.UploadFixtureAsync("security-policy.txt");
        Assert.Equal(HttpStatusCode.NotFound, (await other.AskRawAsync("Parental leave?", doc.Id)).StatusCode);
        Assert.True((await other.AskAsync("How many weeks of paid parental leave are provided?")).Done!.Refused);
    }

    [Fact]
    public async Task An_answer_without_valid_citations_is_replaced_by_a_refusal()
    {
        await using var app = new ApiFactory(s => s.AddSingleton<IChatModel>(new HallucinatingModel()));
        var client = app.ClientFor();
        var doc = await client.UploadFixtureAsync("employee-handbook.md");

        var result = await client.AskAsync("How many weeks of paid parental leave are provided?", doc.Id);

        Assert.Contains("52 weeks", result.Streamed);
        Assert.True(result.Done!.Refused);
        Assert.Equal(Grounding.Refusal, result.Done.Answer);
    }

    [Fact]
    public async Task A_document_without_text_fails_with_a_helpful_message()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var doc = await client.UploadAsync("scan.pdf", Pdf(""), "application/pdf");
        var failed = await client.WaitAsync(doc.Id, DocumentStatus.Failed);
        Assert.Contains("Document Intelligence", failed.Error);
    }

    [Fact]
    public async Task Rejected_uploads_and_missing_headers_return_clear_errors()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        var exe = await client.UploadRawAsync("tool.exe", [0x4D, 0x5A], "application/octet-stream");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, exe.StatusCode);
        Assert.Contains("unsupported_type", await exe.Content.ReadAsStringAsync());
        Assert.Equal("[]", await client.Http.GetStringAsync("/api/documents"));

        Assert.Equal(HttpStatusCode.BadRequest, (await app.CreateClient().DeleteAsync($"/api/documents/{Guid.NewGuid():N}")).StatusCode);
    }

    /// <summary>Container Apps built-in auth answers 403 to uploads and questions that have no Referer header.</summary>
    [Fact]
    public async Task Pages_let_the_browser_send_the_referer_to_this_site()
    {
        await using var app = new ApiFactory();
        var response = await app.CreateClient().GetAsync("/healthz");
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
    }

    private static byte[] Pdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(PdfPageSize.A4);
            if (text.Length > 0) page.AddText(text, 12, new PdfPoint(50, 700), font);
        }
        return builder.Build();
    }

    private static byte[] Docx()
    {
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            static Paragraph P(string text, string? style = null) => new(
                style is null ? new ParagraphProperties() : new ParagraphProperties(new ParagraphStyleId { Val = style }), new Run(new Text(text)));
            doc.AddMainDocumentPart().Document = new Document(new Body(
                P("Hotels", "Heading1"), P("Hotels are limited to 150 euros per night."),
                P("Flights", "Heading1"), P("Flights should be booked in economy class.")));
        }
        return stream.ToArray();
    }

    private sealed class GatedExtractor : ITextExtractor
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Hold;
        public void Release() => _gate.TrySetResult();

        public async Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
        {
            if (Hold) await _gate.Task.WaitAsync(ct);
            using var reader = new StreamReader(content, Encoding.UTF8);
            return new ExtractedDocument([new PageText(null, await reader.ReadToEndAsync(ct))], "test", null);
        }
    }

    private sealed class HallucinatingModel : IChatModel
    {
        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatTurn> messages, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return "Everyone gets 52 weeks ";
            yield return "[99].";
        }
    }
}

public class EvaluationTests
{
    private sealed record Case(string Question, string? File, string? Section, string[]? MustContain, bool Refuse);

    /// <summary>
    /// Runs the question set through the whole pipeline with the local providers. It checks
    /// retrieval, citations and refusals, not the quality of a real model.
    /// </summary>
    [Fact]
    public async Task Sample_questions_are_grounded_cited_or_refused()
    {
        await using var app = new ApiFactory();
        var client = app.ClientFor();
        await client.UploadFixtureAsync("employee-handbook.md");
        await client.UploadFixtureAsync("security-policy.txt");
        var cases = JsonSerializer.Deserialize<List<Case>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "eval", "questions.json")), JsonSerializerOptions.Web)!;

        var failures = new List<string>();
        foreach (var c in cases)
        {
            var r = await client.AskAsync(c.Question);
            if (c.Refuse)
            {
                if (!r.Done!.Refused) failures.Add($"Should refuse: {c.Question} -> {r.Done.Answer}");
                continue;
            }
            var cited = r.Citations.Where(x => r.Done!.Cited.Contains(x.Number)).ToList();
            if (!r.Done!.Grounded) failures.Add($"Not grounded: {c.Question}");
            if (!c.MustContain!.All(r.Done.Answer.Contains)) failures.Add($"Missing fact: {c.Question} -> {r.Done.Answer}");
            if (!cited.Any(x => x.FileName == c.File && (c.Section is null || x.Section == c.Section))) failures.Add($"Wrong source: {c.Question}");
            // Groundedness: each expected fact must appear in a passage the answer cites.
            if (!c.MustContain!.All(fact => cited.Any(x => x.Excerpt.Contains(fact)))) failures.Add($"Fact not in cited text: {c.Question}");
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }
}
