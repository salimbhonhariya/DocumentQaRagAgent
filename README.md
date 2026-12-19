# Document Q&A

Upload documents, wait until they're indexed, then ask questions about them. Answers come only from your documents, and every answer cites its sources. If the documents don't contain the answer, the app says so.

Built with .NET 10, React and TypeScript, Azure OpenAI (Microsoft Foundry), Azure AI Search, Blob Storage and Azure Container Apps. It uses managed identity throughout, so there are no keys or connection strings to protect.

## Try it locally

You need only Docker. The demo uses a storage emulator, local search and a sample AI that copies sentences from your documents. It needs no Azure account and costs nothing.

```powershell
docker compose up --build
```

Open http://localhost:8080 and upload the files in [docs/fixtures](docs/fixtures). To check everything automatically, run `./scripts/smoke-test.ps1`.

## Deploy to Azure

```powershell
azd auth login
azd up
```

Read [docs/SETUP.md](docs/SETUP.md) first. It covers permissions, costs, automatic deployment from GitHub and what to check afterwards.

## How it works

| Folder | Contents |
|---|---|
| [src/Api](src/Api) | .NET API: upload, ingestion, retrieval, streaming chat |
| [src/Web](src/Web) | React app: document library and chat |
| [infra](infra) | Bicep templates for every Azure resource and permission |
| [tests](tests) | Unit, integration and evaluation tests |
| [docs](docs) | Architecture, setup, sample documents and evaluation questions |
| [.github/workflows](.github/workflows) | CI on pull requests; tests and deployment on `main` |

The design, API and security model are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Develop

With the .NET 10 SDK and Node.js 22 or newer:

```powershell
dotnet run --project src/Api                        # API on http://localhost:5080
cd src/Web; npm ci; npm run dev                     # UI on http://localhost:5173
dotnet test --solution DocQa.slnx                   # API tests
cd src/Web; npm run lint; npm run typecheck; npm test
```

Without them, use containers:

```powershell
docker run --rm -v "${PWD}:/w" -w /w mcr.microsoft.com/dotnet/sdk:10.0 dotnet test --solution DocQa.slnx --artifacts-path /tmp/a
docker run --rm -v "${PWD}/src/Web:/w" -v docqa-node:/w/node_modules -w /w node:24-alpine sh -c "npm ci && npm run lint && npm test && npm run build"
```
<img width="1901" height="982" alt="RAG" src="https://github.com/user-attachments/assets/d7baa102-2c05-400c-a4be-90cebe3939b5" />
