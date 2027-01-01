Describe "Network security" {
    It "Uses different outbound subnets and only permits Web to call the API" {
        $applications = Get-Content (Join-Path $PSScriptRoot '../../infra/applications.bicep') -Raw
        $applications | Should -Match 'vnetIntegrationSubnetId:\s*appServiceSubnet.id'
        $applications | Should -Match 'vnetIntegrationSubnetId:\s*webSubnet.id'
        $applications | Should -Match 'allowedCallerSubnetId:\s*webSubnet.id'
        $applications | Should -Not -Match 'allowedCallerSubnetId:\s*appServiceSubnet.id'
    }

    It "Allows both sites to resolve secrets but only API to use the AI service endpoint" {
        $infrastructure = Get-Content (Join-Path $PSScriptRoot '../../infra/infrastructure.bicep') -Raw
        $network = Get-Content (Join-Path $PSScriptRoot '../../infra/modules/network.bicep') -Raw
        $infrastructure | Should -Match '(?s)module keyVault .*?allowedSubnetIds:\s*\[network.outputs.appServiceSubnetId,\s*network.outputs.webSubnetId\]'
        $infrastructure | Should -Match '(?s)module openai .*?allowedSubnetIds:\s*\[network.outputs.appServiceSubnetId\]'
        $network | Should -Match '(?s)name:\s*webSubnetName.*?serviceEndpoints:\s*\[\s*\{\s*service:\s*''Microsoft.Web''\s*\}\s*\{\s*service:\s*''Microsoft.KeyVault''\s*\}\s*\]'
    }

    It "Enforces the PostgreSQL private endpoint NSG and overrides the default VNet allow" {
        $network = Get-Content (Join-Path $PSScriptRoot '../../infra/modules/network.bicep') -Raw
        $network | Should -Match '(?s)name:\s*privateEndpointsSubnetName.*?privateEndpointNetworkPolicies:\s*''NetworkSecurityGroupEnabled''.*?networkSecurityGroup:\s*\{\s*id:\s*postgresNsg.id'
        $network | Should -Match '(?s)name:\s*''AllowApiPostgres''.*?sourceAddressPrefix:\s*appServiceSubnetPrefix.*?destinationPortRange:\s*''5432'''
        $network | Should -Match '(?s)name:\s*''DenyOtherPostgresInbound''.*?priority:\s*4096.*?direction:\s*''Inbound''.*?access:\s*''Deny'''
    }

    It "Restricts API private egress to PostgreSQL and denies Web private egress before public HTTPS allows" {
        $network = Get-Content (Join-Path $PSScriptRoot '../../infra/modules/network.bicep') -Raw
        $network | Should -Match '(?s)name:\s*''AllowPostgresOutbound''.*?priority:\s*110.*?destinationAddressPrefix:\s*privateEndpointsSubnetPrefix.*?destinationPortRange:\s*''5432'''
        $network | Should -Match '(?s)name:\s*''DenyPrivateOutbound''.*?priority:\s*200.*?access:\s*''Deny''.*?destinationAddressPrefixes:\s*privateAddressPrefixes'
        $network | Should -Match '(?s)name:\s*''AllowPublicWebOutbound''.*?priority:\s*300.*?destinationPortRanges:\s*\[\s*''80'',\s*''443''\s*\]'
        $network | Should -Match '(?s)resource webNsg .*?name:\s*''AllowPublicWebOutbound''.*?priority:\s*300.*?destinationPortRanges:\s*\[\s*''80'',\s*''443''\s*\]'
        $network | Should -Match '(?s)name:\s*''DenyOtherOutbound''.*?priority:\s*4096.*?access:\s*''Deny'''
    }

    It "Keeps public HTTP certificate revocation reachable from Web without opening private destinations" {
        $network = Get-Content (Join-Path $PSScriptRoot '../../infra/modules/network.bicep') -Raw
        $network | Should -Match '(?s)resource webNsg .*?denyPrivateOutbound.*?priority:\s*300.*?destinationPortRanges:\s*\[\s*''80'',\s*''443''\s*\].*?denyOtherOutbound'
    }
}
