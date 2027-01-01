@description('Azure region for resources')
param location string

@description('PostgreSQL server name')
param serverName string

@description('Administrator login name')
param administratorLogin string

@secure()
@description('Administrator login password')
param administratorLoginPassword string

@description('Database name')
param databaseName string = 'techhub'

@description('PostgreSQL version')
@allowed(['16', '17'])
param postgresVersion string = '17'

@description('SKU name for the server')
param skuName string = 'Standard_B1ms'

@description('SKU tier')
@allowed(['Burstable', 'GeneralPurpose', 'MemoryOptimized'])
param skuTier string = 'Burstable'

@description('Storage size in GB')
param storageSizeGB int = 32

@description('Enable storage auto-grow (recommended for production)')
param storageAutoGrow bool = true

@description('Backup retention in days (7-35)')
@minValue(7)
@maxValue(35)
param backupRetentionDays int = 14

@description('Enable geo-redundant backup for disaster recovery')
param geoRedundantBackup bool = false

@description('Admin IP addresses for firewall rules (optional — leave empty to keep public access disabled)')
param adminIpAddresses string[] = []

@description('Subnet ID for the PostgreSQL private endpoint. The private endpoint is only created when both this and privateDnsZoneId are non-empty; supplying only one silently skips creation.')
param privateEndpointSubnetId string = ''

@description('Private DNS zone ID for privatelink.postgres.database.azure.com. The private endpoint is only created when both this and privateEndpointSubnetId are non-empty; supplying only one silently skips creation.')
param privateDnsZoneId string = ''

@description('Object ID of the Microsoft Entra group that administers PostgreSQL for operations (dumps, role management). Applications are not administrators.')
param entraAdminObjectId string = ''

@description('Display name of that group. Required when entraAdminObjectId is provided.')
param entraAdminName string = ''

@description('Tags applied to the PostgreSQL server')
param tags object = {}

// PostgreSQL Flexible Server
resource postgresServer 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: serverName
  location: location
  tags: tags
  sku: {
    name: skuName
    tier: skuTier
  }
  properties: {
    version: postgresVersion
    administratorLogin: administratorLogin
    administratorLoginPassword: administratorLoginPassword
    authConfig: {
      // Entra ID authentication is how the applications sign in (Database:UseEntraAuth=true);
      // password authentication remains available for admin access and emergency scenarios.
      activeDirectoryAuth: 'Enabled'
      passwordAuth: 'Enabled'
    }
    dataEncryption: {
      type: 'SystemManaged'
    }
    storage: {
      storageSizeGB: storageSizeGB
      autoGrow: storageAutoGrow ? 'Enabled' : 'Disabled'
      tier: 'P4'
    }
    backup: {
      backupRetentionDays: backupRetentionDays
      geoRedundantBackup: geoRedundantBackup ? 'Enabled' : 'Disabled'
    }
    highAvailability: {
      mode: 'Disabled'
    }
    maintenanceWindow: {
      customWindow: 'Disabled'
      dayOfWeek: 0
      startHour: 0
      startMinute: 0
    }
    network: {
      // Public access is only needed for admin IP allowlisting — App Service sites reach
      // PostgreSQL over the private endpoint below, not the public endpoint.
      publicNetworkAccess: !empty(adminIpAddresses) ? 'Enabled' : 'Disabled'
    }
  }
}

var deployPrivateEndpoint = !empty(privateEndpointSubnetId) && !empty(privateDnsZoneId)

// Private endpoint — gives App Service sites a private IP path to PostgreSQL, removing the need
// for a NAT Gateway to allowlist a stable outbound public IP in the firewall.
resource postgresPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = if (deployPrivateEndpoint) {
  name: 'pe-${serverName}'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: privateEndpointSubnetId
    }
    privateLinkServiceConnections: [
      {
        name: 'pe-${serverName}-connection'
        properties: {
          privateLinkServiceId: postgresServer.id
          groupIds: ['postgresqlServer']
        }
      }
    ]
  }
}

resource postgresPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = if (deployPrivateEndpoint) {
  parent: postgresPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'postgres-config'
        properties: {
          privateDnsZoneId: privateDnsZoneId
        }
      }
    ]
  }
}

// Firewall rules: allow admin IPs
resource adminFirewallRules 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = [for (ip, i) in adminIpAddresses: {
  parent: postgresServer
  name: 'allow-admin-ip-${i}'
  properties: {
    startIpAddress: ip
    endIpAddress: ip
  }
}]

// Entra ID (AAD) administrator for the PostgreSQL server: an operations group, not an application.
// Application roles are managed in the database by scripts/Set-DatabaseLeastPrivilege.ps1.
// Never delete an application's administrator entry in Azure: Azure implements that as DROP ROLE.
// dependsOn firewall rules: ensures the server has finished applying network changes before we
// attempt the Entra admin operation — avoids AadAuthOperationCannotBePerformedWhenServerIsNotAccessible
// which occurs when the server is still in 'Updating' state after the parent resource update.
resource entraAdmin 'Microsoft.DBforPostgreSQL/flexibleServers/administrators@2024-08-01' = if (!empty(entraAdminObjectId)) {
  parent: postgresServer
  // The resource name must be the AAD object ID (GUID) of the principal.
  name: entraAdminObjectId
  properties: {
    principalName: entraAdminName
    principalType: 'Group'
    tenantId: subscription().tenantId
  }
  dependsOn: [adminFirewallRules]
}

// Database
resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgresServer
  name: databaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

// Outputs
output serverFqdn string = postgresServer.properties.fullyQualifiedDomainName
output serverName string = postgresServer.name
output serverId string = postgresServer.id
output databaseName string = database.name
