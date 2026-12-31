param location string
param openAiName string

@description('SKU for AI Foundry service')
@allowed(['S0'])
param sku string = 'S0'

@description('Model deployments on the account. capacity is in thousands of tokens per minute (TPM). The first entry is reported as the primary deployment output.')
param modelDeployments array = [
  {
    // Previous single-model pipeline; kept as the rollback target for the three-model pipeline (issue #581).
    name: 'gpt-5.2'
    model: 'gpt-5.2'
    version: '2025-12-11'
    capacity: 200
  }
  {
    // Timeline extraction from stored articles (backfill).
    name: 'gpt-6-luna'
    model: 'gpt-6-luna'
    version: '2026-09-22'
    capacity: 200
  }
  {
    // Classification (structured JSON), article rewrite and roundup metadata.
    name: 'gpt-6.1-sol'
    model: 'gpt-6.1-sol'
    version: '2026-09-29'
    capacity: 200
  }
  {
    // Step 3: weekly roundup writer.
    name: 'gpt-6-astra'
    model: 'gpt-6-astra'
    version: '2026-09-03'
    capacity: 100
  }
]

@description('Admin IP addresses for firewall rules')
param adminIpAddresses string[] = []

@description('Subnets whose traffic is allowed through the firewall. Each needs the Microsoft.CognitiveServices service endpoint.')
param allowedSubnetIds string[]

@description('Tags applied to the AI Foundry account')
param tags object = {}

// Azure AI Foundry Account (AIServices)
resource openAiAccount 'Microsoft.CognitiveServices/accounts@2025-06-01' = {
  name: openAiName
  location: location
  tags: tags
  sku: {
    name: sku
  }
  kind: 'AIServices'
  properties: {
    customSubDomainName: openAiName
    // Access is secured by the Cognitive Services OpenAI User RBAC role assigned to
    // id-techhub-prod (API App Service managed identity) and to developer accounts.
    // App Service sites acquire an Entra token (cognitiveservices.azure.com scope) at runtime.
    disableLocalAuth: true
    // Must stay enabled: 'Disabled' also blocks the service endpoint the API site uses.
    // The firewall below denies everything except that subnet and the admin IPs.
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Deny'
      bypass: 'None'
      ipRules: [for ip in adminIpAddresses: { value: ip }]
      virtualNetworkRules: [for subnetId in allowedSubnetIds: { id: subnetId }]
    }
  }
}

// Custom RAI (content filter) policy for content categorization.
// The default Microsoft.DefaultV2 policy is too strict for processing tech articles,
// causing false-positive content filter rejections. This policy uses 'High' severity
// thresholds so only the most severe content is blocked — appropriate for automated
// ingestion of published tech articles that are not user-generated.
resource raiPolicy 'Microsoft.CognitiveServices/accounts/raiPolicies@2025-06-01' = {
  parent: openAiAccount
  name: 'content-categorization'
  properties: {
    mode: 'Blocking'
    basePolicyName: 'Microsoft.DefaultV2'
    contentFilters: [
      { name: 'hate',     blocking: true, enabled: true, severityThreshold: 'High', source: 'Prompt' }
      { name: 'sexual',   blocking: true, enabled: true, severityThreshold: 'High', source: 'Prompt' }
      { name: 'selfharm', blocking: true, enabled: true, severityThreshold: 'High', source: 'Prompt' }
      { name: 'violence', blocking: true, enabled: true, severityThreshold: 'High', source: 'Prompt' }
      { name: 'hate',     blocking: true, enabled: true, severityThreshold: 'High', source: 'Completion' }
      { name: 'sexual',   blocking: true, enabled: true, severityThreshold: 'High', source: 'Completion' }
      { name: 'selfharm', blocking: true, enabled: true, severityThreshold: 'High', source: 'Completion' }
      { name: 'violence', blocking: true, enabled: true, severityThreshold: 'High', source: 'Completion' }
    ]
  }
}

// GPT model deployments. Deployed one at a time: parallel writes on a single account conflict
// (the account is locked while each deployment applies).
@batchSize(1)
resource modelDeployment 'Microsoft.CognitiveServices/accounts/deployments@2025-06-01' = [for deployment in modelDeployments: {
  parent: openAiAccount
  name: deployment.name
  sku: {
    name: 'GlobalStandard'
    capacity: deployment.capacity
  }
  properties: {
    model: {
      format: 'OpenAI'
      name: deployment.model
      version: deployment.version
    }
    versionUpgradeOption: 'OnceNewDefaultVersionAvailable'
    raiPolicyName: raiPolicy.name
  }
}]

// Note: Defender for AI settings are managed by Azure Policy / portal.
// Explicitly deploying defenderForAISettings via ARM causes validation errors (715-123420).

// Outputs
output openAiName string = openAiAccount.name
output openAiEndpoint string = openAiAccount.properties.endpoint
output openAiId string = openAiAccount.id
output deploymentName string = modelDeployments[0].name
output deploymentNames string[] = [for deployment in modelDeployments: deployment.name]
