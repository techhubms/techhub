@description('Azure region for resources')
param location string

@description('VNet name')
param vnetName string

@description('VNet address space prefix')
param addressSpacePrefix string = '10.0.0.0/16'

@description('API Regional VNet Integration subnet name (keeps the existing production subnet)')
param appServiceSubnetName string = 'snet-app-service'

@description('API Regional VNet Integration subnet prefix')
param appServiceSubnetPrefix string = '10.0.0.0/23'

@description('Web Regional VNet Integration subnet name')
param webSubnetName string = 'snet-web'

@description('Web Regional VNet Integration subnet prefix')
param webSubnetPrefix string = '10.0.6.0/26'

@description('Private endpoints subnet name')
param privateEndpointsSubnetName string = 'snet-private-endpoints'

@description('Private endpoints subnet prefix')
param privateEndpointsSubnetPrefix string = '10.0.2.0/27'

@description('Tags applied to networking resources')
param tags object = {}

var privateAddressPrefixes = ['10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16']
var dnsOutbound = {
  name: 'AllowAzureDnsOutbound'
  properties: {
    priority: 100
    direction: 'Outbound'
    access: 'Allow'
    protocol: '*'
    sourceAddressPrefix: '*'
    sourcePortRange: '*'
    destinationAddressPrefix: '168.63.129.16'
    destinationPortRange: '53'
  }
}
var denyPrivateOutbound = {
  name: 'DenyPrivateOutbound'
  properties: {
    priority: 200
    direction: 'Outbound'
    access: 'Deny'
    protocol: '*'
    sourceAddressPrefix: '*'
    sourcePortRange: '*'
    destinationAddressPrefixes: privateAddressPrefixes
    destinationPortRange: '*'
  }
}
var denyOtherOutbound = {
  name: 'DenyOtherOutbound'
  properties: {
    priority: 4096
    direction: 'Outbound'
    access: 'Deny'
    protocol: '*'
    sourceAddressPrefix: '*'
    sourcePortRange: '*'
    destinationAddressPrefix: '*'
    destinationPortRange: '*'
  }
}

resource apiNsg 'Microsoft.Network/networkSecurityGroups@2025-01-01' = {
  name: 'nsg-techhub-api-egress'
  location: location
  tags: tags
  properties: {
    securityRules: [
      dnsOutbound
      {
        name: 'AllowPostgresOutbound'
        properties: {
          priority: 110
          direction: 'Outbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: privateEndpointsSubnetPrefix
          destinationPortRange: '5432'
        }
      }
      denyPrivateOutbound
      {
        name: 'AllowPublicWebOutbound'
        properties: {
          priority: 300
          direction: 'Outbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          // RSS and article downloads need arbitrary public hosts, including HTTP redirects.
          destinationAddressPrefix: '*'
          destinationPortRanges: ['80', '443']
        }
      }
      denyOtherOutbound
    ]
  }
}

resource webNsg 'Microsoft.Network/networkSecurityGroups@2025-01-01' = {
  name: 'nsg-techhub-web-egress'
  location: location
  tags: tags
  properties: {
    securityRules: [
      dnsOutbound
      denyPrivateOutbound
      {
        name: 'AllowPublicWebOutbound'
        properties: {
          priority: 300
          direction: 'Outbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          // HTTPS service dependencies can require HTTP certificate-revocation checks.
          destinationAddressPrefix: '*'
          destinationPortRanges: ['80', '443']
        }
      }
      denyOtherOutbound
    ]
  }
}

resource postgresNsg 'Microsoft.Network/networkSecurityGroups@2025-01-01' = {
  name: 'nsg-techhub-postgres'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'AllowApiPostgres'
        properties: {
          priority: 100
          direction: 'Inbound'
          access: 'Allow'
          protocol: 'Tcp'
          sourceAddressPrefix: appServiceSubnetPrefix
          sourcePortRange: '*'
          destinationAddressPrefix: privateEndpointsSubnetPrefix
          destinationPortRange: '5432'
        }
      }
      {
        name: 'DenyOtherPostgresInbound'
        properties: {
          priority: 4096
          direction: 'Inbound'
          access: 'Deny'
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
    ]
  }
}

// Two integrations on the existing plan separate Web and API egress without another plan.
// PostgreSQL's private endpoint must use a non-delegated subnet.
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
          networkSecurityGroup: {
            id: apiNsg.id
          }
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
        name: webSubnetName
        properties: {
          addressPrefix: webSubnetPrefix
          networkSecurityGroup: {
            id: webNsg.id
          }
          delegations: [
            {
              name: 'Microsoft.Web.serverFarms'
              properties: {
                serviceName: 'Microsoft.Web/serverFarms'
              }
            }
          ]
          serviceEndpoints: [
            {
              service: 'Microsoft.Web'
            }
            {
              service: 'Microsoft.KeyVault'
            }
          ]
        }
      }
      {
        name: privateEndpointsSubnetName
        properties: {
          addressPrefix: privateEndpointsSubnetPrefix
          privateEndpointNetworkPolicies: 'NetworkSecurityGroupEnabled'
          networkSecurityGroup: {
            id: postgresNsg.id
          }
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
output webSubnetId string = filter(vnet.properties.subnets, s => s.name == webSubnetName)[0].id
output privateEndpointsSubnetId string = filter(vnet.properties.subnets, s => s.name == privateEndpointsSubnetName)[0].id
output postgresPrivateDnsZoneId string = postgresPrivateDnsZone.id
