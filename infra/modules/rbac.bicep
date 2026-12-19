// Every data permission in the system, each limited to a single resource.
param appPrincipalId string
param developerPrincipalId string
param storageName string
param searchName string
param aiName string
param documentIntelligenceName string
param registryName string
param readBlobTags bool

var roles = {
  blobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  blobDataOwner: 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b'
  tableDataContributor: '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'
  searchIndexDataContributor: '8ebe5a00-799e-43f5-93ac-243d3dce84a7'
  searchServiceContributor: '7ca78c08-252a-4471-8644-bb5ff32d4ba0'
  openAiUser: '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'
  cognitiveServicesUser: 'a97b65f3-24c7-4388-baec-2e87135dc908'
  acrPull: '7f951dda-4ed3-4680-a7ca-43fe172d538d'
}

// Defender writes scan results as blob index tags. Contributor can't read tags; Owner can.
var storageRoles = [readBlobTags ? roles.blobDataOwner : roles.blobDataContributor, roles.tableDataContributor]
// Service Contributor lets the app create its own index at startup.
var searchRoles = [roles.searchIndexDataContributor, roles.searchServiceContributor]

var principals = concat(
  [{ id: appPrincipalId, type: 'ServicePrincipal' }],
  empty(developerPrincipalId) ? [] : [{ id: developerPrincipalId, type: 'User' }]
)
var storageGrants = flatten(map(principals, p => map(storageRoles, r => { principal: p, role: r })))
var searchGrants = flatten(map(principals, p => map(searchRoles, r => { principal: p, role: r })))

resource storage 'Microsoft.Storage/storageAccounts@2024-01-01' existing = { name: storageName }
resource search 'Microsoft.Search/searchServices@2026-11-01' existing = { name: searchName }
resource ai 'Microsoft.CognitiveServices/accounts@2026-11-01' existing = { name: aiName }
resource di 'Microsoft.CognitiveServices/accounts@2026-11-01' existing = if (!empty(documentIntelligenceName)) { name: documentIntelligenceName }
resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = { name: registryName }

resource storageAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for g in storageGrants: {
  name: guid(storage.id, g.principal.id, g.role)
  scope: storage
  properties: { principalId: g.principal.id, principalType: g.principal.type, roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', g.role) }
}]

resource searchAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for g in searchGrants: {
  name: guid(search.id, g.principal.id, g.role)
  scope: search
  properties: { principalId: g.principal.id, principalType: g.principal.type, roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', g.role) }
}]

resource aiAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for p in principals: {
  name: guid(ai.id, p.id, roles.openAiUser)
  scope: ai
  properties: { principalId: p.id, principalType: p.type, roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.openAiUser) }
}]

resource diAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for p in principals: if (!empty(documentIntelligenceName)) {
  name: guid(resourceGroup().id, documentIntelligenceName, p.id, roles.cognitiveServicesUser)
  scope: di
  properties: { principalId: p.id, principalType: p.type, roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.cognitiveServicesUser) }
}]

resource pullAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, appPrincipalId, roles.acrPull)
  scope: registry
  properties: { principalId: appPrincipalId, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.acrPull) }
}
