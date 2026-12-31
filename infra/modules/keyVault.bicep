param location string
param vaultName string

@description('Log Analytics Workspace ID for audit logging (optional)')
param logAnalyticsWorkspaceId string = ''

@description('Admin IP addresses for firewall rules')
param adminIpAddresses string[]

@description('Subnets whose traffic is allowed through the firewall. Each needs the Microsoft.KeyVault service endpoint.')
param allowedSubnetIds string[]

@description('Tags applied to the Key Vault')
param tags object = {}

resource keyVault 'Microsoft.KeyVault/vaults@2024-04-01-preview' = {
  name: vaultName
  location: location
  tags: tags
  properties: {
    sku: {
      family: 'A'
      name: 'standard'
    }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 90
    enablePurgeProtection: true
    // Must stay enabled: 'Disabled' also blocks the service endpoint the App Service sites use.
    // The firewall below denies everything except those subnets and the admin IPs.
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Deny'
      // AzureServices: the App Service certificate provider (Microsoft.Web/certificates import)
      // is a control-plane operation that runs outside the customer's VNet, so it can only reach
      // the public endpoint — 'None' silently firewall-blocks it (surfaced as the same generic
      // "does not have access" error as an RBAC denial). RBAC is still fully enforced either way.
      bypass: 'AzureServices'
      ipRules: [for ip in adminIpAddresses: { value: ip }]
      virtualNetworkRules: [for subnetId in allowedSubnetIds: { id: subnetId }]
    }
  }
}

// Audit logging for Key Vault operations
resource diagnosticSettings 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceId)) {
  name: 'audit-logs'
  scope: keyVault
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      {
        categoryGroup: 'audit'
        enabled: true
      }
    ]
  }
}

output vaultName string = keyVault.name
output vaultUri string = keyVault.properties.vaultUri
output vaultId string = keyVault.id
