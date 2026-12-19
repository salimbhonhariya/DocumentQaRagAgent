param location string
param searchLocation string
param tags object
param token string
param appExists bool
param authClientId string
param developerPrincipalId string
param enableDocumentIntelligence bool
param enableMalwareScanning bool
param chatModelName string
param chatModelVersion string
param chatModelSku string
param chatCapacity int
param embeddingModelName string
param embeddingModelVersion string
param embeddingDimensions int
param embeddingCapacity int
param accessScope string

var appName = 'ca-docqa-${token}'

// The app's one identity: used for storage, search, AI, pulling its image, and sign-in.
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-docqa-${token}'
  location: location
  tags: tags
}

module monitoring 'modules/monitoring.bicep' = {
  params: { location: location, tags: tags, token: token }
}

module storage 'modules/storage.bicep' = {
  params: { location: location, tags: tags, name: 'st${token}', enableMalwareScanning: enableMalwareScanning }
}

module search 'modules/search.bicep' = {
  params: { location: searchLocation, tags: tags, name: 'srch-${token}' }
}

module ai 'modules/ai.bicep' = {
  params: {
    location: location
    tags: tags
    token: token
    enableDocumentIntelligence: enableDocumentIntelligence
    chatModelName: chatModelName
    chatModelVersion: chatModelVersion
    chatModelSku: chatModelSku
    chatCapacity: chatCapacity
    embeddingModelName: embeddingModelName
    embeddingModelVersion: embeddingModelVersion
    embeddingCapacity: embeddingCapacity
  }
}

module host 'modules/host.bicep' = {
  params: { location: location, tags: tags, token: token, workspaceId: monitoring.outputs.workspaceId }
}

module rbac 'modules/rbac.bicep' = {
  params: {
    appPrincipalId: identity.properties.principalId
    developerPrincipalId: developerPrincipalId
    storageName: storage.outputs.name
    searchName: search.outputs.name
    aiName: ai.outputs.name
    documentIntelligenceName: ai.outputs.documentIntelligenceName
    registryName: host.outputs.registryName
    readBlobTags: enableMalwareScanning
  }
}

// The URL is known before the app exists, so sign-in can be set up first.
var appUrl = 'https://${appName}.${host.outputs.defaultDomain}'

module registration 'modules/app-registration.bicep' = if (empty(authClientId)) {
  params: { name: 'docqa-${token}', appUrl: appUrl, identityPrincipalId: identity.properties.principalId }
}

module app 'modules/app.bicep' = {
  params: {
    location: location
    tags: union(tags, { 'azd-service-name': 'app' })
    name: appName
    exists: appExists
    environmentId: host.outputs.environmentId
    registryEndpoint: host.outputs.registryEndpoint
    identityId: identity.id
    identityClientId: identity.properties.clientId
    authClientId: empty(authClientId) ? registration!.outputs.clientId : authClientId
    settings: {
      AZURE_CLIENT_ID: identity.properties.clientId
      APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.appInsightsConnectionString
      Storage__BlobEndpoint: storage.outputs.blobEndpoint
      Storage__TableEndpoint: storage.outputs.tableEndpoint
      Search__Endpoint: search.outputs.endpoint
      Ai__Endpoint: ai.outputs.endpoint
      Ai__ChatDeployment: ai.outputs.chatDeployment
      Ai__EmbeddingDeployment: ai.outputs.embeddingDeployment
      Ai__EmbeddingDimensions: string(embeddingDimensions)
      DocumentIntelligence__Enabled: string(enableDocumentIntelligence)
      DocumentIntelligence__Endpoint: ai.outputs.documentIntelligenceEndpoint
      Upload__MalwareScan: enableMalwareScanning ? 'DefenderForStorage' : 'None'
      Access__Scope: accessScope
    }
  }
  dependsOn: [rbac]
}

output registryEndpoint string = host.outputs.registryEndpoint
output appUrl string = appUrl
output authClientId string = empty(authClientId) ? registration!.outputs.clientId : authClientId
output blobEndpoint string = storage.outputs.blobEndpoint
output tableEndpoint string = storage.outputs.tableEndpoint
output searchEndpoint string = search.outputs.endpoint
output aiEndpoint string = ai.outputs.endpoint
output documentIntelligenceEndpoint string = ai.outputs.documentIntelligenceEndpoint
