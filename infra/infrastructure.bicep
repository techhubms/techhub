targetScope = 'subscription'

// Phase 1: Base infrastructure for Tech Hub production.
// Deploys networking, identity, Key Vault, PostgreSQL, OpenAI, monitoring,
// App Service Plans, and governance resources.
// Run this before applications.bicep — it creates the Key Vault that must
// exist before application secrets can be synced.

@description('Azure region for resources')
param location string = 'swedencentral'

@description('Resource group name')
param resourceGroupName string = 'rg-techhub-prod'

@description('Application Insights name')
param appInsightsName string = 'appi-techhub-prod'

@description('Key Vault name (stores wildcard certs, app secrets, and GitHub registry token)')
param keyVaultName string = 'kv-techhub-prod'

@description('App Service Plan name (Basic B2, hosts both API and Web sites)')
param appServicePlanName string = 'asp-techhub-prod'

@description('VNet name')
param vnetName string = 'vnet-techhub-prod'

@description('VNet address space')
param addressSpacePrefix string = '10.2.0.0/16'

@description('API Regional VNet Integration subnet prefix (existing production subnet)')
param appServiceSubnetPrefix string = '10.2.0.0/23'

@description('Web Regional VNet Integration subnet prefix')
param webSubnetPrefix string = '10.2.6.0/26'

@description('Private endpoints subnet prefix')
param privateEndpointsSubnetPrefix string = '10.2.2.0/27'

@description('Primary host names for the web app. Used for Application Insights availability tests.')
param primaryHosts string[] = []

@description('PostgreSQL server name')
param postgresServerName string = 'psql-techhub-prod'

@description('PostgreSQL administrator login')
param postgresAdminLogin string = 'techhubadmin'

@secure()
@description('PostgreSQL administrator password')
param postgresAdminPassword string = ''

@description('Object ID of the Microsoft Entra group that administers PostgreSQL. The API identity is deliberately not an administrator.')
param postgresEntraAdminGroupObjectId string

@description('Display name of that group')
param postgresEntraAdminGroupName string = 'techhub-db-admins'

@description('Azure AI Foundry (OpenAI) resource name')
param openAiName string = 'oai-techhub-prod'

@description('Comma-separated admin IP addresses for PostgreSQL and Key Vault firewall rules')
@minLength(7)
param adminIpAddresses string

@description('Email address for operational alerts and budget notifications')
param alertEmailAddress string = 'reinier.vanmaanen@hotmail.com'

@description('Budget amount per billing period (in billing currency, typically EUR)')
param billingPeriodBudgetAmount int = 100

@description('Budget start date (YYYY-MM-DD, aligned to billing period start)')
param budgetStartDate string = '2026-04-07'

@description('Azure Policy: allowed deployment locations')
param allowedLocations string[] = ['swedencentral', 'westeurope', 'global']

@description('Tag name required on resource groups (enforced by Azure Policy)')
param requiredResourceGroupTagName string = 'owner'

@description('DNS zone name for ACME challenge delegation')
param acmeDnsZoneName string = 'acme.hub.ms'

@description('Domains that need ACME-delegated wildcard certificate renewal')
param acmeDelegatedDomains string[] = ['hub.ms', 'xebia.ms']

@description('Email Communication Service name')
param emailServiceName string = 'eml-techhub-prod'

@description('Communication Service name')
param communicationServiceName string = 'acs-techhub-prod'

@description('Custom email sending domain linked to ACS (e.g. mail.hub.ms). Must be verified in ACS after deploy.')
param customEmailDomain string = 'mail.hub.ms'

@description('Set to true only after the custom domain DNS records have been added and verified in ACS. Redeploy after verification.')
param linkEmailDomain bool = false

@description('Create the custom email domain. The deploy script sets this to false once it exists, because re-PUTting it resets its DNS verification.')
param createEmailDomain bool = true

@description('Opt in to the experimental ACS email sender role after EmailClient authorization has been verified outside production.')
param enableAcsEmailSenderRole bool = false

@description('Common tags applied to all resources managed by this template')
param commonTags object = {
  owner: 'techhub-maintainer'
  project: 'techhub'
  managedBy: 'bicep'
}

@description('UTC timestamp used to make nested deployment names unique per run.')
param deploymentTimestamp string = utcNow()

// Tags for all prod resources
var prodTags = union(commonTags, { env: 'prod' })

// Short unique hash per run — appended to all nested module `name` values to prevent DeploymentActive conflicts
var deploymentSuffix = uniqueString(deploymentTimestamp)

// Parse comma-separated admin IPs into a trimmed, filtered array
var adminIpList = [for ip in filter(split(adminIpAddresses, ','), entry => !empty(trim(entry))): trim(ip)]

// Resource Group
resource resourceGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: prodTags
}

// Managed identity name — shared between the identity resource, the passwordless connection string
// and the database role, so they always stay in sync.
var prodIdentityName = 'id-techhub-prod'

// API identity. Its database role is not an administrator (scripts/Set-DatabaseLeastPrivilege.ps1).
module identity './modules/identity.bicep' = {
  scope: resourceGroup
  name: 'identity-${deploymentSuffix}'
  params: {
    location: location
    identityName: prodIdentityName
    tags: prodTags
  }
}

module webIdentity './modules/identity.bicep' = {
  scope: resourceGroup
  name: 'web-identity-${deploymentSuffix}'
  params: {
    location: location
    identityName: 'id-techhub-web-prod'
    tags: prodTags
  }
}

// Networking (VNet + App Service Regional VNet Integration subnet, plus a private endpoints
// subnet with the private DNS zone used by PostgreSQL)
module network './modules/network.bicep' = {
  scope: resourceGroup
  name: 'network-${deploymentSuffix}'
  params: {
    location: location
    vnetName: vnetName
    addressSpacePrefix: addressSpacePrefix
    appServiceSubnetPrefix: appServiceSubnetPrefix
    webSubnetPrefix: webSubnetPrefix
    privateEndpointsSubnetPrefix: privateEndpointsSubnetPrefix
    tags: prodTags
  }
}

// Monitoring (Application Insights + Log Analytics)
module monitoring './modules/monitoring.bicep' = {
  scope: resourceGroup
  name: 'monitoring-${deploymentSuffix}'
  params: {
    location: location
    appInsightsName: appInsightsName
    logAnalyticsWorkspaceName: 'law-techhub-prod'
    dailyQuotaGb: -1
    appInsightsRetentionInDays: 30
    availabilityTestHosts: primaryHosts
    enableSmartDetection: true
    actionGroupId: actionGroup.outputs.actionGroupId
    tags: prodTags
  }
}

// Key Vault (stores wildcard certs, app secrets, GitHub registry token)
module keyVault './modules/keyVault.bicep' = {
  scope: resourceGroup
  name: 'keyVault-${deploymentSuffix}'
  params: {
    location: location
    vaultName: keyVaultName
    logAnalyticsWorkspaceId: monitoring.outputs.logAnalyticsWorkspaceId
    adminIpAddresses: adminIpList
    allowedSubnetIds: [network.outputs.appServiceSubnetId, network.outputs.webSubnetId]
    tags: prodTags
  }
}

// Azure AI Foundry (OpenAI)
module openai './modules/openai.bicep' = {
  scope: resourceGroup
  name: 'openai-${deploymentSuffix}'
  params: {
    location: location
    openAiName: openAiName
    adminIpAddresses: adminIpList
    allowedSubnetIds: [network.outputs.appServiceSubnetId]

    tags: prodTags
  }
}

// App Service Plan (Basic B2, Linux, Regional VNet Integration) — hosts both the API and Web
// sites as separate Microsoft.Web/sites resources in applications.bicep (Phase 2).
module appServicePlan './modules/appServicePlan.bicep' = {
  scope: resourceGroup
  name: 'appServicePlan-${deploymentSuffix}'
  params: {
    location: location
    appServicePlanName: appServicePlanName
    tags: prodTags
  }
}

var apiSecrets = [
  'techhub-github-registry-token'
  'techhub-prod-newsletter-acs-endpoint'
  'techhub-prod-acs-sender-address'
  'techhub-prod-newsletter-unsubscribe-secret'
]

var webSecrets = [
  'techhub-github-registry-token'
  'techhub-prod-e2e-bypass-token'
]

module apiSecretRoles './modules/kvSecretUserRole.bicep' = [for (secretName, i) in apiSecrets: {
  scope: resourceGroup
  name: 'api-secret-role-${i}-${deploymentSuffix}'
  params: {
    keyVaultName: keyVaultName
    secretName: secretName
    principalId: identity.outputs.identityPrincipalId
  }
  dependsOn: [acsSenderAddressSecret]
}]

module webSecretRoles './modules/kvSecretUserRole.bicep' = [for (secretName, i) in webSecrets: {
  scope: resourceGroup
  name: 'web-secret-role-${i}-${deploymentSuffix}'
  params: {
    keyVaultName: keyVaultName
    secretName: secretName
    principalId: webIdentity.outputs.identityPrincipalId
  }
  dependsOn: [keyVault]
}]

// PostgreSQL Flexible Server
module postgres './modules/postgres.bicep' = {
  scope: resourceGroup
  name: 'postgres-${deploymentSuffix}'
  params: {
    location: location
    serverName: postgresServerName
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    skuName: 'Standard_B1ms'
    skuTier: 'Burstable'
    backupRetentionDays: 21
    geoRedundantBackup: true
    adminIpAddresses: adminIpList
    // App Service sites reach PostgreSQL over a private endpoint in the dedicated subnet —
    // no NAT Gateway or public IP allowlisting needed for application traffic.
    privateEndpointSubnetId: network.outputs.privateEndpointsSubnetId
    privateDnsZoneId: network.outputs.postgresPrivateDnsZoneId
    entraAdminObjectId: postgresEntraAdminGroupObjectId
    entraAdminName: postgresEntraAdminGroupName
    tags: prodTags
  }
}

// Grant Cognitive Services OpenAI User to the prod managed identity
module openAiUserRoleProd './modules/openAiUserRole.bicep' = {
  scope: resourceGroup
  name: 'openAiUserRole-${deploymentSuffix}'
  params: {
    openAiName: openAiName
    principalId: identity.outputs.identityPrincipalId
    principalType: 'ServicePrincipal'
  }
  dependsOn: [openai]
}

// Shared action group — email notifications for operational alerts
module actionGroup './modules/actionGroup.bicep' = {
  scope: resourceGroup
  name: 'actionGroup-${deploymentSuffix}'
  params: {
    emailAddress: alertEmailAddress
    tags: prodTags
  }
}

// Operational alerts
module alerts './modules/alerts.bicep' = {
  scope: resourceGroup
  name: 'alerts-${deploymentSuffix}'
  params: {
    location: location
    environmentName: 'prod'
    actionGroupId: actionGroup.outputs.actionGroupId
    appInsightsId: monitoring.outputs.appInsightsId
    logAnalyticsWorkspaceId: monitoring.outputs.logAnalyticsWorkspaceId
    postgresServerId: postgres.outputs.serverId
    appServicePlanId: appServicePlan.outputs.id
    openAiAccountId: openai.outputs.openAiId
    tags: prodTags
  }
}

// Public DNS zone for ACME challenge delegation
module acmeDnsZone './modules/acmeDnsZone.bicep' = {
  scope: resourceGroup
  name: 'acmeDnsZone-${deploymentSuffix}'
  params: {
    zoneName: acmeDnsZoneName
    delegatedDomains: acmeDelegatedDomains
  }
}

// Azure Communication Services for email delivery
module communication './modules/communication.bicep' = {
  scope: resourceGroup
  name: 'communication-${deploymentSuffix}'
  params: {
    emailServiceName: emailServiceName
    customEmailDomain: customEmailDomain
    linkEmailDomain: linkEmailDomain
    createEmailDomain: createEmailDomain
    communicationServiceName: communicationServiceName
    tags: prodTags
  }
}

// Microsoft documents these permissions for SMTP; EmailClient authorization remains unverified.
// The role is assignable only in the production resource group.
resource acsSenderDefinition 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (enableAcsEmailSenderRole) {
  name: guid(subscription().id, resourceGroupName, 'techhub-acs-email-sender')
  properties: {
    roleName: 'TechHub ACS Email Sender'
    description: 'Permissions required for ACS email sending without key management or resource deletion.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup.id]
    permissions: [
      {
        actions: [
          'Microsoft.Communication/CommunicationServices/read'
          'Microsoft.Communication/CommunicationServices/write'
          'Microsoft.Communication/EmailServices/write'
        ]
        notActions: []
        dataActions: []
        notDataActions: []
      }
    ]
  }
}

// Grant API managed identity access to ACS for sending emails.
module acsSenderRole './modules/acsEmailSenderRole.bicep' = if (enableAcsEmailSenderRole) {
  scope: resourceGroup
  name: 'acs-email-sender-role-${deploymentSuffix}'
  params: {
    communicationServiceName: communicationServiceName
    principalId: identity.outputs.identityPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: acsSenderDefinition!.id
  }
  dependsOn: [communication]
}

// Preserve the existing assignment name and proven Contributor access unless explicitly opted in.
module acsContributorRole './modules/acsEmailSenderRole.bicep' = if (!enableAcsEmailSenderRole) {
  scope: resourceGroup
  name: 'acs-contributor-role-${deploymentSuffix}'
  params: {
    communicationServiceName: communicationServiceName
    principalId: identity.outputs.identityPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b24988ac-6180-42a0-ab88-20f7382dd24c')
    assignmentKey: 'Contributor'
  }
  dependsOn: [communication]
}

// Store ACS sender address in Key Vault for Phase 2 consumption
module acsSenderAddressSecret './modules/keyVaultSecret.bicep' = {
  scope: resourceGroup
  name: 'acs-sender-address-secret-${deploymentSuffix}'
  params: {
    keyVaultName: keyVaultName
    secretName: 'techhub-prod-acs-sender-address'
    secretValue: communication.outputs.senderAddress
  }
  dependsOn: [keyVault]
}

// Subscription cost budget
module budget './modules/budget.bicep' = {
  name: 'budget-${deploymentSuffix}'
  params: {
    amount: billingPeriodBudgetAmount
    contactEmails: [alertEmailAddress]
    startDate: budgetStartDate
  }
}

// Subscription-level Azure Policy assignments
module policyAssignments './modules/policy.bicep' = {
  name: 'policy-${deploymentSuffix}'
  params: {
    allowedLocations: allowedLocations
    requiredTagName: requiredResourceGroupTagName
  }
}

// Outputs
output resourceGroupName string = resourceGroup.name
output appInsightsName string = monitoring.outputs.appInsightsName
output keyVaultName string = keyVaultName
output openAiEndpoint string = openai.outputs.openAiEndpoint
output openAiDeploymentName string = openai.outputs.deploymentName
output vnetName string = vnetName
output postgresServerFqdn string = postgres.outputs.serverFqdn
output postgresDatabaseName string = postgres.outputs.databaseName
output acmeDnsZoneName string = acmeDnsZone.outputs.zoneName
output acmeDnsNameServers string[] = acmeDnsZone.outputs.nameServers
output acsEndpoint string = communication.outputs.communicationServiceEndpoint
