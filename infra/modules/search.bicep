param location string
param tags object
param name string

resource search 'Microsoft.Search/searchServices@2026-11-01' = {
  name: name
  location: location
  tags: tags
  sku: { name: 'basic' }
  properties: {
    disableLocalAuth: true // Entra ID only: no API keys
    semanticSearch: 'free' // monthly allowance; use 'standard' for production traffic
    replicaCount: 1 // use 2 or more for an availability SLA
    partitionCount: 1
  }
}

output name string = search.name
output endpoint string = 'https://${search.name}.search.windows.net'
