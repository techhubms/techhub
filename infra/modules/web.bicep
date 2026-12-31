param location string
param siteName string
param appServicePlanId string

@description('Subnet resource ID (delegated to Microsoft.Web/serverFarms) used for Regional VNet Integration — required to reach Key Vault and to call the API app')
param vnetIntegrationSubnetId string

@description('GitHub Container Registry organization/namespace for image names (e.g. techhubms → ghcr.io/techhubms/...)')
param githubRegistryUsername string

@description('GitHub username of the PAT owner used to authenticate with ghcr.io. Must match the account that created the PAT stored in Key Vault.')
param githubRegistryAuthUsername string = githubRegistryUsername

@description('User-assigned managed identity resource ID (used to access Key Vault secrets)')
param identityId string

@description('Client ID of the same managed identity. The app signs in to Entra ID with it, so the admin login needs no client secret.')
param identityClientId string

param imageTag string
param apiBaseUrl string
param appInsightsConnectionString string

@description('Optional custom domains (e.g. ["*.hub.ms", "*.xebia.ms"]). Leave empty to skip.')
param customDomains string[] = []

@description('Primary host names for the SubdomainRedirectMiddleware configuration')
param primaryHosts string[] = []

@description('Wildcard TLS certificate resource names in Microsoft.Web/certificates, mapped by base domain (e.g. { "hub.ms": "wildcard-hub-ms" }). Certificates must already be imported from Key Vault — see modules/wildcardCert.bicep.')
param wildcardCertNames object = {}

@description('Key Vault URI (e.g. https://kv-techhub-prod.vault.azure.net/) — used to resolve KV secret references')
param keyVaultUri string

@description('Key Vault secret name holding the E2E rate-limit bypass token. Leave empty to disable the bypass (the app then ignores any token).')
param e2eBypassTokenSecretName string = ''

@description('Azure AD tenant ID (not a secret — public Entra identifier)')
param azureAdTenantId string = ''

@description('Azure AD client ID (not a secret — public Entra identifier)')
param azureAdClientId string = ''

@description('Google Analytics Measurement ID (e.g. G-XXXXXXXXXX). Pass empty string to disable GA telemetry (PR preview environments).')
param googleAnalyticsMeasurementId string = ''

@description('Tags applied to the Web app')
param tags object = {}

@description('Log Analytics workspace resource ID that receives the site\'s App Service platform logs (container start/stop with exit codes). Leave empty to skip.')
param logAnalyticsWorkspaceId string = ''

@description('Heap hard limit for the .NET GC (DOTNET_GCHeapHardLimit), in hexadecimal bytes. 32000000 is 800 MB. The runtime fails the allocation in this process instead of growing until the plan runs out of memory and every container on it is killed. Empty leaves the heap uncapped.')
param gcHeapHardLimitHex string = '32000000'

@description('ASPNETCORE_ENVIRONMENT value. Use "Staging" for PR preview environments.')
param aspNetCoreEnvironment string = 'Production'

var imageReference = 'ghcr.io/${githubRegistryUsername}/techhub-web:${imageTag}'

func kvRef(vaultUri string, secretName string) string => '@Microsoft.KeyVault(SecretUri=${vaultUri}secrets/${secretName})'

// Resolve wildcard certificate thumbprints (already imported into Microsoft.Web/certificates
// from Key Vault by modules/wildcardCert.bicep), keyed by base domain so each custom domain
// binding below can look up its matching cert regardless of array ordering.
var certEntries = items(wildcardCertNames)
resource wildcardCerts 'Microsoft.Web/certificates@2023-12-01' existing = [for entry in certEntries: {
  name: entry.value
}]
var certIndexPairs = [for (entry, i) in certEntries: {
  key: entry.key
  value: i
}]
var certIndexByDomain = !empty(certEntries) ? toObject(certIndexPairs, item => item.key, item => item.value) : {}

// Environment variables: static config + dynamic shortcuts/primary hosts from Bicep params
var staticEnvVars = [
  {
    name: 'ASPNETCORE_ENVIRONMENT'
    value: aspNetCoreEnvironment
  }
  {
    name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
    value: appInsightsConnectionString
  }
  {
    name: 'OTEL_SERVICE_NAME'
    value: 'techhub-web'
  }
  {
    // Stops the _APPRESOURCEPREVIEW_ metric: an always-zero record with every export batch, about 1 GB a month in total.
    name: 'OTEL_DOTNET_AZURE_MONITOR_ENABLE_RESOURCE_METRICS'
    value: 'false'
  }
  {
    // 1-9: higher makes the GC compact more often and keep the heap smaller, at the cost of CPU.
    name: 'DOTNET_GCConserveMemory'
    value: '5'
  }
  {
    name: 'ApiBaseUrl'
    value: 'https://${apiBaseUrl}'
  }
  {
    name: 'TECHHUB_TMP'
    value: '/tmp/techhub'
  }
  {
    name: 'DEPLOY_IMAGE_TAG'
    value: imageTag
  }
  {
    name: 'AzureAd__TenantId'
    value: azureAdTenantId
  }
  {
    name: 'AzureAd__ClientId'
    value: azureAdClientId
  }
  {
    name: 'AzureAd__Scopes'
    value: empty(azureAdClientId) ? '' : 'api://${azureAdClientId}/Admin.Access'
  }
  {
    name: 'GoogleAnalytics__MeasurementId'
    value: googleAnalyticsMeasurementId
  }
]
// The app registration trusts the managed identity through a federated credential, which
// scripts/Manage-EntraId.ps1 -Environment production creates. Left out when AAD is disabled.
var aadCredentialEnvVars = empty(azureAdClientId)
  ? []
  : [
      {
        name: 'AzureAd__ClientCredentials__0__SourceType'
        value: 'SignedAssertionFromManagedIdentity'
      }
      {
        name: 'AzureAd__ClientCredentials__0__ManagedIdentityClientId'
        value: identityClientId
      }
    ]
var e2eBypassEnvVars = empty(e2eBypassTokenSecretName)
  ? []
  : [
      {
        name: 'RateLimiting__E2EBypassToken'
        value: kvRef(keyVaultUri, e2eBypassTokenSecretName)
      }
    ]
var primaryHostEnvVars = [for (host, i) in primaryHosts: {
  name: 'PrimaryHosts__${i}'
  value: host
}]
var gcHeapLimitEnvVars = empty(gcHeapHardLimitHex)
  ? []
  : [
      {
        name: 'DOTNET_GCHeapHardLimit'
        value: gcHeapHardLimitHex
      }
    ]
var allEnvVars = concat(staticEnvVars, gcHeapLimitEnvVars, aadCredentialEnvVars, e2eBypassEnvVars, primaryHostEnvVars, [
  {
    name: 'WEBSITES_PORT'
    value: '8080'
  }
  {
    name: 'WEBSITES_ENABLE_APP_SERVICE_STORAGE'
    value: 'false'
  }
  {
    name: 'DOCKER_REGISTRY_SERVER_URL'
    value: 'https://ghcr.io'
  }
  {
    name: 'DOCKER_REGISTRY_SERVER_USERNAME'
    value: githubRegistryAuthUsername
  }
  {
    name: 'DOCKER_REGISTRY_SERVER_PASSWORD'
    value: kvRef(keyVaultUri, 'techhub-github-registry-token')
  }
])

resource web 'Microsoft.Web/sites@2023-12-01' = {
  name: siteName
  location: location
  tags: tags
  kind: 'app,linux,container'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    serverFarmId: appServicePlanId
    httpsOnly: true
    // Blazor InteractiveServer keeps a persistent SignalR circuit per browser tab — client
    // affinity (ARR cookie) keeps a client pinned to the same instance, mirroring Container
    // Apps' `stickySessions.affinity: sticky`. Matters most if instance count > 1 later.
    clientAffinityEnabled: true
    keyVaultReferenceIdentity: identityId
    vnetRouteAllEnabled: true
    siteConfig: {
      linuxFxVersion: 'DOCKER|${imageReference}'
      alwaysOn: true
      healthCheckPath: '/health'
      http20Enabled: true
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      // SCM must not inherit the public-facing Web app's ingress rules.
      scmIpSecurityRestrictionsUseMain: false
      scmIpSecurityRestrictions: []
      scmIpSecurityRestrictionsDefaultAction: 'Deny'
      // WebSockets are required for Blazor InteractiveServer's SignalR circuit; supported on
      // Linux App Service from the Basic tier up.
      webSocketsEnabled: true
      appSettings: allEnvVars
    }
  }
}

// Regional VNet Integration — gives Web outbound access into the delegated subnet so it can
// reach Key Vault (secret resolution) and call the API app (which only accepts inbound
// traffic from this subnet — see modules/api.bicep's ipSecurityRestrictions).
resource vnetIntegration 'Microsoft.Web/sites/networkConfig@2023-12-01' = {
  parent: web
  name: 'virtualNetwork'
  properties: {
    subnetResourceId: vnetIntegrationSubnetId
    swiftSupported: true
  }
}

resource scmPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: web
  name: 'scm'
  properties: {
    allow: false
  }
  dependsOn: [
    vnetIntegration
  ]
}

resource ftpPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: web
  name: 'ftp'
  properties: {
    allow: false
  }
  dependsOn: [
    scmPublishingPolicy
  ]
}

// Wildcard custom domain bindings (e.g. *.hub.ms, *.xebia.ms), SNI-bound to the matching
// certificate imported from Key Vault. The domain's DNS (CNAME/TXT verification) must already
// point at this app's default hostname before these bindings will succeed.
// batchSize(1) + explicit dependsOn on ftpPublishingPolicy serialize all writes to the site:
// without this, ARM fires the networkConfig update and the hostNameBindings updates (and each
// binding against the next) concurrently, and App Service rejects the overlapping ones with
// "Cannot modify this site because another operation is in progress" (Code: Conflict) — a
// deterministic race, not a transient failure, so retries never help.
@batchSize(1)
resource hostNameBindings 'Microsoft.Web/sites/hostNameBindings@2023-12-01' = [for domain in customDomains: {
  parent: web
  name: domain
  properties: {
    sslState: 'SniEnabled'
    thumbprint: wildcardCerts[certIndexByDomain[substring(domain, indexOf(domain, '.') + 1)]].properties.thumbprint
    hostNameType: 'Verified'
  }
  dependsOn: [
    ftpPublishingPolicy
  ]
}]

// Container lifecycle events (start, stop, exit code 137 = out of memory) are otherwise only reachable
// through Kudu, which is locked down for this site.
resource platformLogs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'platform-logs'
  scope: web
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logAnalyticsDestinationType: 'Dedicated'
    logs: [
      {
        category: 'AppServicePlatformLogs'
        enabled: true
      }
      {
        category: 'AppServiceConsoleLogs'
        enabled: true
      }
    ]
  }
}

output fqdn string = web.properties.defaultHostName
output id string = web.id
