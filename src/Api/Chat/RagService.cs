using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocQa.Api.Ai;
using DocQa.Api.Documents;
using DocQa.Api.Infrastructure;
using DocQa.Api.Search;

namespace DocQa.Api.Chat;

public sealed record HistoryTurn(string Role, string Content);
public sealed record ChatRequest(string? Question, List<string>? DocumentIds, List<string>? Tags, List<HistoryTurn>? History);

public sealed record Citation(int Number, string DocumentId, string FileName, string BlobName, int? Page, string? Section, string ChunkId, int ChunkIndex, string Excerpt, double Score);
public sealed record ScopeWarning(string Message, IReadOnlyList<SkippedDocument> Skipped);
public sealed record SkippedDocument(string Id, string FileName, DocumentStatus Status);
public sealed record DoneEvent(string Answer, bool Grounded, bool Refused, IReadOnlyList<int> Cited);

/// <summary>A question that passed validation, ready to stream.</summary>
public sealed record PreparedQuestion(UserContext User, string Question, IReadOnlyList<ChatTurn> History, IReadOnlyList<DocumentRecord> Documents, IReadOnlyList<DocumentRecord> Skipped);

public sealed class ChatRejectedException(int statusCode, string code, string message, IReadOnlyList<SkippedDocument>? documents = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public IReadOnlyList<SkippedDocument> Documents { get; } = documents ?? [];
}

public sealed class RagService(
    DocumentAccess access, IEmbeddingService embeddings, ISearchIndex index, IChatModel model, AppOptions options, ILogger<RagService> logger)
{
    private const int MaxQuestionLength = 2000;
    private const int MaxDocuments = 200;

    /// <summary>
    /// Works out which documents the question covers. Runs before the response starts,
    /// so a problem becomes a normal HTTP error instead of a broken stream.
    /// </summary>
    public async Task<PreparedQuestion> PrepareAsync(UserContext user, ChatRequest request, CancellationToken ct)
    {
        var question = request.Question?.Trim() ?? "";
        if (question.Length == 0) throw new ChatRejectedException(400, "empty_question", "Type a question first.");
        if (question.Length > MaxQuestionLength) throw new ChatRejectedException(400, "question_too_long", $"Keep questions under {MaxQuestionLength} characters.");

        var all = await access.ListAsync(user, ct);
        if (all.Count == 0) throw new ChatRejectedException(409, "no_documents", "Upload a document before asking questions.");

        IReadOnlyList<DocumentRecord> selected = all;
        if (request.DocumentIds is { Count: > 0 } ids)
        {
            if (ids.Count > MaxDocuments) throw new ChatRejectedException(400, "too_many_documents", $"Select at most {MaxDocuments} documents.");
            var byId = all.ToDictionary(d => d.DocumentId);
            if (ids.Any(id => !byId.ContainsKey(id))) throw new ChatRejectedException(404, "unknown_document", "One of the selected documents doesn't exist.");
            selected = ids.Distinct().Select(id => byId[id]).ToList();
        }
        if (request.Tags is { Count: > 0 } tags)
            selected = selected.Where(d => d.Tags.Intersect(tags, StringComparer.OrdinalIgnoreCase).Any()).ToList();
        if (selected.Count == 0) throw new ChatRejectedException(409, "empty_scope", "No documents match the selected filters.");

        var ready = selected.Where(d => d.Status == DocumentStatus.Ready).Take(MaxDocuments).ToList();
        var skipped = selected.Where(d => d.Status != DocumentStatus.Ready).ToList();
        if (ready.Count == 0)
            throw new ChatRejectedException(409, "documents_not_ready", "The selected documents aren't ready yet. Wait until their status is Ready.", Describe(skipped));

        var history = (request.History ?? []).TakeLast(6)
            .Where(h => !string.IsNullOrWhiteSpace(h.Content))
            .Select(h => new ChatTurn(h.Role == "assistant" ? ChatRole.Assistant : ChatRole.User, h.Content.Length > 4000 ? h.Content[..4000] : h.Content))
            .ToList();
        return new PreparedQuestion(user, question, history, ready, skipped);
    }

    public async IAsyncEnumerable<SseItem<string>> StreamAsync(PreparedQuestion q, [EnumeratorCancellation] CancellationToken ct)
    {
        if (q.Skipped.Count > 0)
            yield return Event("warning", new ScopeWarning($"{q.Skipped.Count} selected document(s) aren't ready, so they weren't searched.", Describe(q.Skipped)));

        // C# can't yield inside try/catch, so step through the stream by hand to turn failures into an error event.
        await using var events = AnswerAsync(q, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            SseItem<string> next;
            try
            {
                if (!await events.MoveNextAsync()) break;
                next = events.Current;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Answering failed");
                next = Event("error", new { message = "Something went wrong while answering. Try again." });
            }
            yield return next;
            if (next.EventType == "error") yield break;
        }
    }

    private async IAsyncEnumerable<SseItem<string>> AnswerAsync(PreparedQuestion q, [EnumeratorCancellation] CancellationToken ct)
    {
        // Follow-ups like "and for contractors?" need the previous question to find the right text.
        var previous = q.History.LastOrDefault(h => h.Role == ChatRole.User)?.Content;
        var queryText = previous is null ? q.Question : $"{previous}\n{q.Question}";
        var vector = (await embeddings.EmbedAsync([queryText], ct))[0];
        var chunks = await index.SearchAsync(new RetrievalQuery(
            q.User.TenantId, access.OwnerFilter(q.User), q.Documents.Select(d => d.DocumentId).ToList(), queryText, vector, options.Retrieval.TopK), ct);

        var citations = chunks.Select((c, i) => new Citation(i + 1, c.DocumentId, c.FileName, c.BlobName, c.Page, c.Section, c.ChunkId, c.ChunkIndex, c.Content, c.Score)).ToList();
        yield return Event("citations", citations);

        if (chunks.Count == 0)
        {
            // No evidence: refuse without calling the model.
            yield return Event("delta", new { text = Grounding.Refusal });
            yield return Event("done", new DoneEvent(Grounding.Refusal, false, true, []));
            yield break;
        }

        var answer = new StringBuilder();
        await foreach (var text in model.StreamAsync(Grounding.BuildMessages(q.Question, q.History, chunks), ct))
        {
            answer.Append(text);
            yield return Event("delta", new { text });
        }

        var result = Grounding.Check(WebUtility.HtmlDecode(answer.ToString()), chunks.Count);
        if (result.Refused) logger.LogInformation("Answer refused: no evidence or no valid citations");
        yield return Event("done", new DoneEvent(result.Answer, result.Grounded, result.Refused, result.Cited));
    }

    private static IReadOnlyList<SkippedDocument> Describe(IEnumerable<DocumentRecord> docs) =>
        docs.Select(d => new SkippedDocument(d.DocumentId, d.FileName, d.Status)).ToList();

    private static SseItem<string> Event(string type, object data) => new(JsonSerializer.Serialize(data, AppJson.Options), type);
}
