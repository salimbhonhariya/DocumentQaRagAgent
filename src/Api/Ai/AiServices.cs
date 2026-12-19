using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Azure.Core;
using DocQa.Api.Infrastructure;
using DocQa.Api.Search;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Embeddings;

namespace DocQa.Api.Ai;

public enum ChatRole { System, User, Assistant }
public sealed record ChatTurn(ChatRole Role, string Content);

public interface IEmbeddingService
{
    Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

public interface IChatModel
{
    IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatTurn> messages, CancellationToken ct);
}

/// <summary>
/// Chat and embeddings on an Azure OpenAI / Microsoft Foundry resource, through its
/// OpenAI-compatible v1 endpoint with Entra ID tokens. No API keys.
/// </summary>
public sealed class AzureOpenAiServices : IEmbeddingService, IChatModel
{
    private const string TokenScope = "https://ai.azure.com/.default";
    private const int EmbeddingBatch = 64;

    private readonly AiOptions _options;
    private readonly ChatClient _chat;
    private readonly EmbeddingClient _embeddings;

    public AzureOpenAiServices(AppOptions options, TokenCredential credential)
    {
        _options = options.Ai;
        var endpoint = new Uri(new Uri(_options.Endpoint ?? throw new InvalidOperationException("Ai:Endpoint must be set.")), "openai/v1/");
        var client = new OpenAIClient(new BearerTokenPolicy(credential, TokenScope), new OpenAIClientOptions { Endpoint = endpoint });
        _chat = client.GetChatClient(_options.ChatDeployment);
        _embeddings = client.GetEmbeddingClient(_options.EmbeddingDeployment);
    }

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var vectors = new List<ReadOnlyMemory<float>>(texts.Count);
        foreach (var batch in texts.Chunk(EmbeddingBatch))
        {
            var result = await _embeddings.GenerateEmbeddingsAsync(batch, new EmbeddingGenerationOptions { Dimensions = _options.EmbeddingDimensions }, ct);
            vectors.AddRange(result.Value.OrderBy(e => e.Index).Select(e => e.ToFloats()));
        }
        return vectors;
    }

    public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatTurn> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        var chatMessages = messages.Select(m => (ChatMessage)(m.Role switch
        {
            ChatRole.System => new SystemChatMessage(m.Content),
            ChatRole.Assistant => new AssistantChatMessage(m.Content),
            _ => new UserChatMessage(m.Content),
        })).ToList();
        // Output tokens include reasoning tokens, so keep reasoning low for grounded Q&A.
        var options = new ChatCompletionOptions { MaxOutputTokenCount = _options.MaxOutputTokens, ReasoningEffortLevel = ChatReasoningEffortLevel.Low };
        await foreach (var update in _chat.CompleteChatStreamingAsync(chatMessages, options, ct))
            foreach (var part in update.ContentUpdate)
                if (!string.IsNullOrEmpty(part.Text)) yield return part.Text;
    }
}

/// <summary>
/// Deterministic stand-in for local development and tests: hashed bag-of-words vectors,
/// and answers made only of sentences copied from the sources, with citations.
/// </summary>
public sealed partial class FakeAiServices : IEmbeddingService, IChatModel
{
    public const int Dimensions = 256;

    [GeneratedRegex("""<source id="(?<id>\d+)"[^>]*>(?<text>.*?)</source>""", RegexOptions.Singleline)]
    private static partial Regex Source();

    public Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ReadOnlyMemory<float>>>(texts.Select(Embed).ToList());

    private static ReadOnlyMemory<float> Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var word in Tokenizer.Keywords(text))
        {
            var hash = 2166136261u;
            foreach (var c in word) hash = (hash ^ c) * 16777619u;
            vector[hash % Dimensions] += 1;
        }
        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm == 0) vector[0] = 1; else for (var i = 0; i < Dimensions; i++) vector[i] /= norm;
        return vector;
    }

    public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatTurn> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        var prompt = messages[^1].Content;
        var question = prompt[(prompt.LastIndexOf("Question:", StringComparison.Ordinal) + 9)..];
        var keywords = Tokenizer.Keywords(question);
        var best = Source().Matches(prompt)
            .SelectMany(m => Regex.Split(m.Groups["text"].Value, @"(?<=[.!?])\s+|\n+")
                .Select(s => (Id: m.Groups["id"].Value, Text: s.Trim(), Hits: Tokenizer.Keywords(s).Count(keywords.Contains))))
            .Where(s => s.Hits > 0 && s.Text.Length > 15)
            .OrderByDescending(s => s.Hits)
            .Take(2).ToList();
        var answer = best.Count == 0 ? Chat.Grounding.Refusal : string.Join(' ', best.Select(s => $"{s.Text} [{s.Id}]"));
        foreach (var word in Regex.Split(answer, @"(?<=\s)"))
        {
            await Task.Delay(10, ct);
            yield return word;
        }
    }
}
