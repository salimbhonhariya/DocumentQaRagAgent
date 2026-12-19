# Setup checklist

Commands are for PowerShell 7, from the repository root.

## 1. Run the local demo

- [ ] `docker compose up --build`
- [ ] Open http://localhost:8080, upload a file from `docs/fixtures`, and wait for **Ready**.
- [ ] `./scripts/smoke-test.ps1` ends with `All checks passed.`
- [ ] Stop with `Ctrl+C`. `docker compose down -v` also deletes the demo's data.

## 2. Create the Azure resources

**Cost:** Azure AI Search (Basic) and one always-running container are charged all the time, even when nobody uses the app. Models, storage and logs are charged by use. Estimate first with the [pricing calculator](https://azure.microsoft.com/pricing/calculator/).

**You need:**
- The [Azure Developer CLI](https://learn.microsoft.com/azure/developer/azure-developer-cli/install-azd): `winget install Microsoft.Azd`
- Owner on the subscription, or Contributor plus Role Based Access Control Administrator
- Permission to create app registrations in Microsoft Entra ID

Then:

- [ ] Check that your region offers the models in `infra/main.bicep`, the semantic ranker and Container Apps, and that you have model quota. See "Verify against current Azure docs" in [ARCHITECTURE.md](ARCHITECTURE.md).
- [ ] Sign in and choose a name and region:
  ```powershell
  azd auth login
  azd env new docqa-prod
  azd env set AZURE_LOCATION eastus2
  ```
- [ ] Optional extras, both with added cost:
  ```powershell
  azd env set ENABLE_DOCUMENT_INTELLIGENCE true   # scanned PDFs
  azd env set ENABLE_MALWARE_SCANNING true        # Defender for Storage
  ```
- [ ] If search reports `InsufficientResourcesAvailable`, put it in a nearby region: `azd env set SEARCH_LOCATION centralus`
- [ ] Preview, then create and deploy:
  ```powershell
  azd provision --preview
  azd up
  azd provision   # once more, so health checks are added for the real app
  ```

New permissions can take several minutes to work. Until then uploads fail and `/readyz` returns 503, while the app keeps retrying.

**Who can sign in:** everyone in your Entra tenant. To limit it, open the app under **Enterprise applications** in the Entra admin centre, set **Assignment required** to **Yes**, and add people or groups.

## 3. Upload, then ask

- [ ] Open the address from `azd env get-value APP_URL` and sign in.
- [ ] Before uploading, the question box is disabled.
- [ ] Upload `docs/fixtures/employee-handbook.md` and watch the status reach **Ready**.
- [ ] Ask *How many weeks of paid parental leave are provided?* The answer says 16 weeks. Select the citation to see the passage.
- [ ] Ask *What is the current stock price of Contoso shares?* The app refuses.
- [ ] Upload `security-policy.txt`, select only the handbook, and ask about passwords. The app refuses, because that document isn't selected.
- [ ] Sign in as someone else. Your documents aren't visible.
- [ ] Delete a document. Questions about it are refused.

## 4. Evaluate with the real model

This runs the API on your machine against the Azure resources and checks the same questions.

- [ ] Give yourself data access, once:
  ```powershell
  azd env set DEVELOPER_PRINCIPAL_ID (az ad signed-in-user show --query id -o tsv)
  azd provision
  ```
- [ ] Start the API (needs the .NET 10 SDK and `az login`):
  ```powershell
  $env:Storage__Provider = 'Azure'
  $env:Storage__BlobEndpoint = azd env get-value BLOB_ENDPOINT
  $env:Storage__TableEndpoint = azd env get-value TABLE_ENDPOINT
  $env:Search__Provider = 'Azure'
  $env:Search__Endpoint = azd env get-value SEARCH_ENDPOINT
  $env:Ai__Provider = 'AzureOpenAI'
  $env:Ai__Endpoint = azd env get-value AI_ENDPOINT
  dotnet run --project src/Api
  ```
- [ ] In a second terminal: `./scripts/smoke-test.ps1 -BaseUrl http://localhost:5080`

If good questions are refused, lower `Retrieval:MinRerankerScore`. If off-topic ones are answered, raise it. Add questions about your own documents to `docs/eval/questions.json`.

## 5. Deploy automatically from GitHub

GitHub signs in with OpenID Connect, so no secret is stored. Do this after the first `azd up`.

- [ ] Create the repository: `git init -b main; git add -A; git commit -m "Initial commit"; gh repo create docqa --private --source . --push`
- [ ] Create an identity for GitHub in its own resource group:
  ```powershell
  $repo = gh repo view --json nameWithOwner --jq .nameWithOwner
  $owner, $name = $repo.Split('/')
  $ownerId = gh api "repos/$repo" --jq .owner.id
  $repoId = gh api "repos/$repo" --jq .id
  $sub = az account show --query id -o tsv

  az group create --name rg-docqa-github --location eastus2
  az identity create --resource-group rg-docqa-github --name id-docqa-github
  $clientId = az identity show -g rg-docqa-github -n id-docqa-github --query clientId -o tsv
  $principalId = az identity show -g rg-docqa-github -n id-docqa-github --query principalId -o tsv

  az identity federated-credential create -g rg-docqa-github --identity-name id-docqa-github --name main `
    --issuer https://token.actions.githubusercontent.com --audiences api://AzureADTokenExchange `
    --subject "repo:$owner@$ownerId/$name@${repoId}:ref:refs/heads/main"
  ```
  Repositories created before 15 July 2026 use `repo:OWNER/NAME:ref:refs/heads/main` instead. If sign-in fails with `AADSTS700213`, the error shows the exact subject to use.
- [ ] Allow it to deploy:
  ```powershell
  foreach ($role in 'Contributor', 'Role Based Access Control Administrator') {
    az role assignment create --assignee-object-id $principalId --assignee-principal-type ServicePrincipal --role $role --scope "/subscriptions/$sub"
  }
  ```
  This is powerful: it can manage the whole subscription. Use a dedicated subscription, or add a [condition](https://learn.microsoft.com/azure/role-based-access-control/delegate-role-assignments-overview) that limits which roles it can assign.
- [ ] Save the settings as repository variables. They're IDs, not secrets:
  ```powershell
  gh variable set AZURE_CLIENT_ID --body $clientId
  gh variable set AZURE_TENANT_ID --body (az account show --query tenantId -o tsv)
  gh variable set AZURE_SUBSCRIPTION_ID --body $sub
  gh variable set AZURE_ENV_NAME --body (azd env get-value AZURE_ENV_NAME)
  gh variable set AZURE_LOCATION --body (azd env get-value AZURE_LOCATION)
  gh variable set SEARCH_LOCATION --body (azd env get-value SEARCH_LOCATION)   # only if you set it
  gh variable set AUTH_CLIENT_ID --body (azd env get-value AUTH_CLIENT_ID)
  ```
  If you turned on the extras in step 2, also set `ENABLE_DOCUMENT_INTELLIGENCE` or `ENABLE_MALWARE_SCANNING` to `true` here. Otherwise the next deployment turns them off.
- [ ] Protect `main`: require a pull request and the CI checks.
- [ ] Push a change to `main` and watch the **Actions** tab.

## 6. Remove everything

```powershell
azd down --purge
az group delete --name rg-docqa-github
```

`--purge` matters: deleted AI resources otherwise keep their names reserved. The app registration may remain; delete it under **App registrations** in the Entra admin centre.
