@description('Azure region for resources')
param location string

@description('VNet name')
param vnetName string

@description('VNet address space prefix')
param addressSpacePrefix string = '10.0.0.0/16'

@description('App Service Regional VNet Integration subnet name')
param appServiceSubnetName string = 'snet-app-service'

@description('App Service Regional VNet Integration subnet prefix')
param appServiceSubnetPrefix string = '10.0.0.0/23'

@description('Private endpoints subnet name')
param privateEndpointsSubnetName string = 'snet-private-endpoints'

@description('Private endpoints subnet prefix')
param privateEndpointsSubnetPrefix string = '10.0.2.0/27'

@description('Tags applied to networking resources')
param tags object = {}

// Virtual Network with an App Service Regional VNet Integration subnet and a private
// endpoints subnet for PostgreSQL, which does not support service endpoints. Private endpoints
// cannot share a subnet delegated to Microsoft.Web/serverFarms.
resource vnet 'Microsoft.Network/virtualNetworks@2025-01-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        addressSpacePrefix
      ]
    }
    enableDdosProtection: false
    subnets: [
      {
        name: appServiceSubnetName
        properties: {
          addressPrefix: appServiceSubnetPrefix
          delegations: [
            {
              name: 'Microsoft.Web.serverFarms'
              properties: {
                serviceName: 'Microsoft.Web/serverFarms'
              }
            }
          ]
          // Enables VNet-based access restrictions (e.g. api.bicep's ipSecurityRestrictions)
          // to recognize traffic sourced from this subnet.
          // Key Vault and AI Foundry accept traffic from this subnet through a service endpoint
          // (see their virtualNetworkRules): free, unlike a private endpoint per service.
          serviceEndpoints: [
            {
              service: 'Microsoft.Web'
            }
            {
              service: 'Microsoft.KeyVault'
            }
            {
              service: 'Microsoft.CognitiveServices'
            }
          ]
        }
      }
      {
        name: privateEndpointsSubnetName
        properties: {
          addressPrefix: privateEndpointsSubnetPrefix
          privateEndpointNetworkPolicies: 'Disabled'
        }
      }
    ]
  }
}

// Private DNS zone for PostgreSQL private endpoints — linked to the VNet so the App Service
// Plan's VNet-integrated apps resolve <server>.postgres.database.azure.com to the private
// endpoint IP automatically.
resource postgresPrivateDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'privatelink.postgres.database.azure.com'
  location: 'global'
  tags: tags
}

resource postgresPrivateDnsZoneVnetLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: postgresPrivateDnsZone
  name: '${vnetName}-link'
  location: 'global'
  properties: {
    virtualNetwork: {
      id: vnet.id
    }
    registrationEnabled: false
  }
}

// Outputs
// Subnet IDs are looked up by name rather than array index — indexing is brittle because
// reordering or inserting subnets would silently change which subnet ID is exported.
output vnetId string = vnet.id
output vnetName string = vnet.name
output appServiceSubnetId string = filter(vnet.properties.subnets, s => s.name == appServiceSubnetName)[0].id
output privateEndpointsSubnetId string = filter(vnet.properties.subnets, s => s.name == privateEndpointsSubnetName)[0].id
output postgresPrivateDnsZoneId string = postgresPrivateDnsZone.id
