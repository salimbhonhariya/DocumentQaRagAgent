using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using DocQa.Api.Chat;
using DocQa.Api.Documents;
using DocQa.Api.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DocQa.Api.Tests;

/// <summary>Runs the real API in memory with the local providers: no Azure, no network, no cost.</summary>
public sealed class ApiFactory(Action<IServiceCollection>? configure = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        if (configure is not null) builder.ConfigureTestServices(configure);
    }

    public ApiClient ClientFor(string user = "alice", string tenant = "tenant-a")
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Add("X-DocQa-Request", "1");
        http.DefaultRequestHeaders.Add("X-Dev-User", user);
        http.DefaultRequestHeaders.Add("X-Dev-Tenant", tenant);
        return new ApiClient(http);
    }
}

public sealed record ChatResult(IReadOnlyList<Citation> Citations, string Streamed, DoneEvent? Done, ScopeWarning? Warning, IReadOnlyList<string> EventTypes);

public sealed class ApiClient(HttpClient http)
{
    public HttpClient Http => http;

    public static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", name));

    public async Task<HttpResponseMessage> UploadRawAsync(string name, byte[] bytes, string type, string? tags = null)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        var form = new MultipartFormDataContent { { file, "file", name } };
        if (tags is not null) form.Add(new StringContent(tags), "tags");
        return await http.PostAsync("/api/documents", form);
    }

    public async Task<DocumentDto> UploadAsync(string name, byte[] bytes, string type, string? tags = null)
    {
        var response = await UploadRawAsync(name, bytes, type, tags);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DocumentDto>(AppJson.Options))!;
    }

    public async Task<DocumentDto> UploadFixtureAsync(string name, string? tags = null)
    {
        var doc = await UploadAsync(name, Fixture(name), name.EndsWith(".md") ? "text/markdown" : "text/plain", tags);
        return await WaitAsync(doc.Id, DocumentStatus.Ready);
    }

    public async Task<DocumentDto> WaitAsync(string id, DocumentStatus expected)
    {
        for (var i = 0; i < 200; i++)
        {
            var doc = await http.GetFromJsonAsync<DocumentDto>($"/api/documents/{id}", AppJson.Options);
            if (doc!.Status == expected) return doc;
            if (doc.Status is DocumentStatus.Ready or DocumentStatus.Failed) Assert.Fail($"Expected {expected} but was {doc.Status}: {doc.Error}");
            await Task.Delay(25);
        }
        throw new TimeoutException($"Document never became {expected}.");
    }

    public Task<HttpResponseMessage> AskRawAsync(string question, params string[] ids) =>
        http.PostAsJsonAsync("/api/chat", new { question, documentIds = ids });

    public async Task<ChatResult> AskAsync(string question, params string[] ids)
    {
        var response = await AskRawAsync(question, ids);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        IReadOnlyList<Citation> citations = [];
        DoneEvent? done = null;
        ScopeWarning? warning = null;
        var text = "";
        var types = new List<string>();
        await foreach (var e in SseParser.Create(await response.Content.ReadAsStreamAsync()).EnumerateAsync())
        {
            types.Add(e.EventType);
            switch (e.EventType)
            {
                case "citations": citations = JsonSerializer.Deserialize<List<Citation>>(e.Data, AppJson.Options)!; break;
                case "delta": text += JsonDocument.Parse(e.Data).RootElement.GetProperty("text").GetString(); break;
                case "done": done = JsonSerializer.Deserialize<DoneEvent>(e.Data, AppJson.Options); break;
                case "warning": warning = JsonSerializer.Deserialize<ScopeWarning>(e.Data, AppJson.Options); break;
            }
        }
        return new ChatResult(citations, text, done, warning, types);
    }
}
