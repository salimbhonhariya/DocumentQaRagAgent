targetScope = 'subscription'

@description('Name of the azd environment. Used in resource names and tags.')
@minLength(1)
@maxLength(40)
param environmentName string

param location string

@description('Optional region for Azure AI Search, when the main region has no capacity for it. Empty: the main region.')
param searchLocation string = ''

@description('Set by azd: whether the container app already exists, so provisioning keeps its current image.')
param appExists bool = false

@description('Client ID of an existing Entra app registration. Leave empty to create one, which needs permission to create app registrations.')
param authClientId string = ''

@description('Optional: your own user object ID, to run the API on your machine against these resources.')
param developerPrincipalId string = ''

@description('Adds Document Intelligence for scanned PDFs and better layout handling.')
param enableDocumentIntelligence bool = false

@description('Adds Microsoft Defender malware scanning on upload. Charged per GB scanned.')
param enableMalwareScanning bool = false

@description('Check availability, quota and retirement dates for your region before changing.')
param chatModelName string = 'gpt-5.4-mini'
param chatModelVersion string = '2026-03-17'

@description('DataZoneStandard keeps processing inside the US or EU. GlobalStandard may use any region.')
param chatModelSku string = 'DataZoneStandard'

@description('Chat capacity, in thousands of tokens per minute.')
param chatCapacity int = 30

param embeddingModelName string = 'text-embedding-3-small'
param embeddingModelVersion string = '1'
param embeddingDimensions int = 1536
param embeddingCapacity int = 60

@description('Who can see a document: User (only its owner) or Tenant (everyone in the Entra tenant).')
@allowed(['User', 'Tenant'])
param accessScope string = 'User'

var token = toLower(uniqueString(subscription().id, environmentName, location))
var tags = { 'azd-env-name': environmentName }

resource group 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-${environmentName}'
  location: location
  tags: tags
}

module resources 'resources.bicep' = {
  scope: group
  params: {
    location: location
    searchLocation: empty(searchLocation) ? location : searchLocation
    tags: tags
    token: token
    appExists: appExists
    authClientId: authClientId
    developerPrincipalId: developerPrincipalId
    enableDocumentIntelligence: enableDocumentIntelligence
    enableMalwareScanning: enableMalwareScanning
    chatModelName: chatModelName
    chatModelVersion: chatModelVersion
    chatModelSku: chatModelSku
    chatCapacity: chatCapacity
    embeddingModelName: embeddingModelName
    embeddingModelVersion: embeddingModelVersion
    embeddingDimensions: embeddingDimensions
    embeddingCapacity: embeddingCapacity
    accessScope: accessScope
  }
}

output AZURE_RESOURCE_GROUP string = group.name
output AZURE_CONTAINER_REGISTRY_ENDPOINT string = resources.outputs.registryEndpoint
output APP_URL string = resources.outputs.appUrl
output AUTH_CLIENT_ID string = resources.outputs.authClientId
output BLOB_ENDPOINT string = resources.outputs.blobEndpoint
output TABLE_ENDPOINT string = resources.outputs.tableEndpoint
output SEARCH_ENDPOINT string = resources.outputs.searchEndpoint
output AI_ENDPOINT string = resources.outputs.aiEndpoint
output DOCUMENT_INTELLIGENCE_ENDPOINT string = resources.outputs.documentIntelligenceEndpoint
