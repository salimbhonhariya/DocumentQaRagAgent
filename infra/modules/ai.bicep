param location string
param tags object
param token string
param enableDocumentIntelligence bool
param chatModelName string
param chatModelVersion string
param chatModelSku string
param chatCapacity int
param embeddingModelName string
param embeddingModelVersion string
param embeddingCapacity int

// A Microsoft Foundry resource, used through its OpenAI-compatible endpoint.
resource foundry 'Microsoft.CognitiveServices/accounts@2026-11-01' = {
  name: 'ai-${token}'
  location: location
  tags: tags
  kind: 'AIServices'
  sku: { name: 'S0' }
  identity: { type: 'SystemAssigned' }
  properties: {
    customSubDomainName: 'ai-${token}' // needed for Entra ID sign-in
    disableLocalAuth: true // no API keys
    allowProjectManagement: true
    publicNetworkAccess: 'Enabled'
  }

  resource chat 'deployments' = {
    name: 'chat'
    sku: { name: chatModelSku, capacity: chatCapacity }
    properties: {
      model: { format: 'OpenAI', name: chatModelName, version: chatModelVersion }
      versionUpgradeOption: 'OnceCurrentVersionExpired'
    }
  }

  resource embedding 'deployments' = {
    name: 'embedding'
    // Global deployments may process data outside your region. DataZoneStandard avoids that.
    sku: { name: 'GlobalStandard', capacity: embeddingCapacity }
    properties: {
      model: { format: 'OpenAI', name: embeddingModelName, version: embeddingModelVersion }
      versionUpgradeOption: 'NoAutoUpgrade' // a new version would need every document re-indexed
    }
    dependsOn: [chat] // deployments on one account must be created one at a time
  }
}

resource documentIntelligence 'Microsoft.CognitiveServices/accounts@2026-11-01' = if (enableDocumentIntelligence) {
  name: 'di-${token}'
  location: location
  tags: tags
  kind: 'FormRecognizer'
  sku: { name: 'S0' }
  properties: { customSubDomainName: 'di-${token}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

output name string = foundry.name
output endpoint string = 'https://${foundry.name}.openai.azure.com/'
output chatDeployment string = foundry::chat.name
output embeddingDeployment string = foundry::embedding.name
output documentIntelligenceName string = enableDocumentIntelligence ? documentIntelligence.name : ''
output documentIntelligenceEndpoint string = enableDocumentIntelligence ? 'https://di-${token}.cognitiveservices.azure.com/' : ''
