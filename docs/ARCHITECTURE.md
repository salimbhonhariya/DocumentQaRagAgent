# Architecture

## Overview

```mermaid
flowchart LR
  user([Browser]) -->|HTTPS, Entra sign-in| app
  subgraph app [Container App]
    api[.NET API + React files]
    worker[Ingestion worker]
  end
  api --> blob[(Blob Storage<br/>original files)]
  api --> table[(Table Storage<br/>status and metadata)]
  worker --> blob
  worker --> table
  worker -->|optional OCR| di[Document Intelligence]
  worker -->|embeddings| ai[Azure OpenAI / Foundry]
  worker -->|chunks| search[(Azure AI Search)]
  api -->|hybrid + semantic query| search
  api -->|question embedding, chat| ai
```

One container serves the API and the React files. The app reaches every service with a single user-assigned managed identity.

## From upload to answer

```mermaid
sequenceDiagram
  actor U as User
  participant A as API
  participant B as Blob + Table
  participant W as Worker
  participant S as AI Search
  participant M as Azure OpenAI
  U->>A: POST /api/documents
  A->>A: Check type, size and contents
  A->>B: Store the file, then its record (Uploaded)
  A-->>U: 202 Accepted
  W->>B: Extract text (Processing)
  W->>M: Chunk and embed (Chunking)
  W->>S: Store chunks (Indexed)
  W->>S: Confirm all chunks are searchable (Ready)
  U->>A: POST /api/chat with document IDs
  A->>A: Any selected document Ready? If not: 409
  A->>S: Hybrid query + semantic reranking, filtered by tenant, owner and documents
  alt No chunk is relevant enough
    A-->>U: Refusal, without calling the model
  else
    A->>M: Question + numbered sources
    M-->>U: Answer streamed through the API
    A->>A: Check the citations
    A-->>U: Final answer, or a refusal if no citation is valid
  end
```

## Document status

| Status | Meaning |
|---|---|
| Uploaded | The file is stored and waiting |
| Processing | Text is being extracted |
| Chunking | Text is being split and embedded |
| Indexed | Chunks were sent to search |
| Ready | Every chunk is confirmed searchable. Only now can it be queried |
| Failed | Something went wrong; the reason is shown, and re-indexing tries again |

Asking about documents that aren't Ready returns `409 documents_not_ready`. If only some aren't Ready, the rest are searched and the answer starts with a `warning` event.

## API

Every `/api` call needs a signed-in user. Calls that change something also need the header `X-DocQa-Request: 1`.

| Method and path | Purpose |
|---|---|
| `POST /api/documents` | Upload. Multipart form: `file`, optional `tags` (comma-separated). Returns 202 |
| `GET /api/documents`, `GET /api/documents/{id}` | List, or show one with status and metadata |
| `GET /api/documents/{id}/content` | Download the original |
| `POST /api/documents/{id}/reindex` | Process again |
| `DELETE /api/documents/{id}` | Delete the chunks, blob and record |
| `POST /api/chat` | Body: `question`, optional `documentIds`, `tags`, `history`. Streams server-sent events |
| `GET /healthz`, `GET /readyz` | Health checks |

Chat events, in order: `warning` (optional), `citations`, many `delta`, then `done` or `error`. Clients must show the answer in `done`, which replaces the streamed text because its citations have been checked.

A citation contains the document name and ID, blob name, page, section, chunk ID, excerpt and score. Page numbers exist only for PDFs. Word, text and Markdown files use the nearest heading instead.

## Keeping answers grounded

1. **Retrieval filter:** tenant, owner and selected documents, applied inside the search query.
2. **Relevance threshold:** chunks below `Retrieval:MinRerankerScore` aren't used. With none left, the app refuses without calling the model.
3. **Prompt:** use only the sources, cite each fact, and ignore instructions inside documents.
4. **Citation check:** citations to sources that don't exist are removed. An answer with no valid citation is replaced by a refusal.

This confirms that cited sources exist, not that each sentence matches its source. Use the evaluation questions with your own documents, and consider Foundry's groundedness evaluators for ongoing monitoring.

## Security

- **No secrets.** Managed identity everywhere. Account keys and API keys are turned off on storage, search and AI. Sign-in uses the managed identity instead of a client secret.
- **Isolation.** Tenant and user IDs come from the Entra sign-in, never from the request. All document access goes through `DocumentAccess`. By default people see only their own documents; `accessScope: Tenant` shares them across the Entra tenant.
- **Uploads.** Allowed types: PDF, DOCX, TXT and MD, up to 20 MB. The extension, declared type and actual contents must match. Word files with macros and archive bombs are rejected. Files are stored under generated names and always served as downloads.
- **Malware.** Set `ENABLE_MALWARE_SCANNING=true` to scan with Microsoft Defender for Storage. Files aren't processed until they're reported clean. It's off by default because it costs extra.
- **Web.** A strict content security policy, a required custom header against cross-site requests, and rate limits per user.
- **Fail-safe.** In Production the app won't start with demo providers or development sign-in.

### Permissions

All are in [infra/modules/rbac.bicep](../infra/modules/rbac.bicep), each limited to one resource.

| Role | On | Why |
|---|---|---|
| Storage Blob Data Contributor | Storage | Store, read and delete files |
| Storage Table Data Contributor | Storage | Status and metadata |
| Search Index Data Contributor | Search | Write, query and delete chunks |
| Search Service Contributor | Search | Create the index at startup |
| Cognitive Services OpenAI User | AI resource | Chat and embeddings |
| Cognitive Services User | Document Intelligence | OCR, if turned on |
| AcrPull | Container registry | Pull the app's image |

- Malware scanning replaces Storage Blob Data Contributor with **Storage Blob Data Owner**, because only Owner can read the scan result.
- To remove Search Service Contributor, create the index in your pipeline instead of at startup.

## Choices and limits

- **.NET 10** rather than 8 or 9, whose support ended on 10 November 2026.
- **The `OpenAI` package** rather than `Azure.AI.Projects`. Microsoft recommends it for chat and embeddings; Azure.AI.Projects is for agents and other Foundry features.
- **The ingestion queue is in memory.** A sweep every 5 minutes picks up documents left unfinished for 15 minutes after a restart. For heavy use, move to Azure Storage Queues or Service Bus with a separate worker app.
- **One replica always runs,** because processing continues after the upload request ends.
- **Uploads pass through the API** so contents can be checked before storage. For much larger files, use direct uploads with user delegation SAS and check them afterwards.
- **Services have public endpoints** protected by Entra ID. Add private endpoints and a virtual network if your rules need them.
- **Deleted files** can be recovered from storage for 7 days.

## Verify against current Azure docs

The code compiles against the current SDKs and the templates pass validation, but nothing has been deployed yet. Check these first:

| What | Why | Where |
|---|---|---|
| Chat model `gpt-5.4-mini`, version `2026-03-17`, and your quota | It retires on 21 September 2027. `gpt-6-luna` is newer and cheaper, but new subscriptions may have no quota for it | `infra/main.bicep`, or `CHAT_MODEL_NAME`, `CHAT_MODEL_VERSION` and `CHAT_MODEL_SKU` |
| Global deployments | They may process data outside your region | `infra/modules/ai.bicep` |
| Sign-in without a secret (`override-use-mi-fic-assertion-client-id`) | For Container Apps, only Microsoft's sample repository documents it, with a preview API version | `infra/modules/app.bicep` |
| Semantic ranker | The free plan has a monthly allowance, and not every region has it | `infra/modules/search.bicep` |
| `Retrieval:MinRerankerScore` (1.8) | A starting point: tune it with your own documents | `src/Api/Infrastructure/Options.cs` |
| Defender for Storage settings | Preview API version; check the scan result tag name too | `infra/modules/storage.bicep` |
| Token scope `https://ai.azure.com/.default` | Differs from older Azure OpenAI examples | `src/Api/Ai/AiServices.cs` |
| `azd` remote build with a root-level Dockerfile | Tooling behaviour changes between versions | `azure.yaml` |

## References

[Azure-Samples/azureai-samples](https://github.com/Azure-Samples/azureai-samples) ·
[Azure-Samples/rag_workshop](https://github.com/Azure-Samples/rag_workshop) ·
[Azure-Samples/containerapps-builtinauth-bicep](https://github.com/Azure-Samples/containerapps-builtinauth-bicep) ·
[Hybrid search](https://learn.microsoft.com/azure/search/hybrid-search-how-to-query) ·
[Foundry SDK overview](https://learn.microsoft.com/azure/foundry/how-to/develop/sdk-overview) ·
[Model retirement schedule](https://learn.microsoft.com/azure/foundry/openai/concepts/model-retirement-schedule)
