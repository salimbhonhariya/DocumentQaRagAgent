param location string
param tags object
param name string
param exists bool
param environmentId string
param registryEndpoint string
param identityId string
param identityClientId string
param authClientId string
param settings object

// Not a secret: built-in auth reads the managed identity's client ID from this setting
// and uses that identity in place of a client secret.
var signInSetting = 'override-use-mi-fic-assertion-client-id'

// azd deploys the image separately, so keep the running one when provisioning again.
module current 'current-image.bicep' = { params: { exists: exists, name: name } }

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: name
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identityId}': {} } }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: true, targetPort: 8080, transport: 'auto', allowInsecure: false }
      registries: [{ server: registryEndpoint, identity: identityId }]
      #disable-next-line use-secure-value-for-secure-inputs // a client ID, not a secret
      secrets: [{ name: signInSetting, value: identityClientId }]
    }
    template: {
      containers: [
        {
          name: 'app'
          image: empty(current.outputs.image) ? 'mcr.microsoft.com/azuredocs/containerapps-helloworld:latest' : current.outputs.image
          resources: { cpu: json('1.0'), memory: '2Gi' }
          env: [for item in items(settings): { name: item.key, value: string(item.value) }]
          // The placeholder image has no health endpoints.
          probes: empty(current.outputs.image) ? [] : [
            { type: 'Liveness', httpGet: { path: '/healthz', port: 8080 }, periodSeconds: 20 }
            { type: 'Readiness', httpGet: { path: '/readyz', port: 8080 }, periodSeconds: 10, failureThreshold: 30 }
          ]
        }
      ]
      // At least one replica stays up: documents are processed after the upload request ends.
      scale: { minReplicas: 1, maxReplicas: 3, rules: [{ name: 'http', http: { metadata: { concurrentRequests: '30' } } }] }
    }
  }
}

resource auth 'Microsoft.App/containerApps/authConfigs@2024-10-02-preview' = {
  parent: app
  name: 'current'
  properties: {
    platform: { enabled: true }
    globalValidation: { redirectToProvider: 'azureactivedirectory', unauthenticatedClientAction: 'RedirectToLoginPage' }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: authClientId
          clientSecretSettingName: signInSetting
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
        }
        validation: { defaultAuthorizationPolicy: { allowedApplications: [] } }
      }
    }
    login: { tokenStore: { enabled: false } }
  }
}
