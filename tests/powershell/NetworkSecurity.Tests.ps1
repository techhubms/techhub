Describe "Network security" {
    BeforeAll {
        $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
        $network = Get-Content (Join-Path $root 'infra/modules/network.bicep') -Raw
        $applications = Get-Content (Join-Path $root 'infra/applications.bicep') -Raw
        $infrastructure = Get-Content (Join-Path $root 'infra/infrastructure.bicep') -Raw
    }

    It "Uses different outbound subnets and only permits Web to call the API" {
        $applications | Should -Match 'vnetIntegrationSubnetId:\s*appServiceSubnet.id'
        $applications | Should -Match 'vnetIntegrationSubnetId:\s*webSubnet.id'
        $applications | Should -Match 'allowedCallerSubnetId:\s*webSubnet.id'
        $applications | Should -Not -Match 'allowedCallerSubnetId:\s*appServiceSubnet.id'
    }

    It "Allows both sites to resolve secrets but only API to use the AI service endpoint" {
        $infrastructure | Should -Match '(?s)module keyVault .*?allowedSubnetIds:\s*\[network.outputs.appServiceSubnetId,\s*network.outputs.webSubnetId\]'
        $infrastructure | Should -Match '(?s)module openai .*?allowedSubnetIds:\s*\[network.outputs.appServiceSubnetId\]'
        $network | Should -Match '(?s)name:\s*webSubnetName.*?serviceEndpoints:\s*\[\s*\{\s*service:\s*''Microsoft.Web''\s*\}\s*\{\s*service:\s*''Microsoft.KeyVault''\s*\}\s*\]'
    }

    It "Enforces the PostgreSQL private endpoint NSG and overrides the default VNet allow" {
        $network | Should -Match '(?s)name:\s*privateEndpointsSubnetName.*?privateEndpointNetworkPolicies:\s*''NetworkSecurityGroupEnabled''.*?networkSecurityGroup:\s*\{\s*id:\s*postgresNsg.id'
        $network | Should -Match '(?s)name:\s*''AllowApiPostgres''.*?sourceAddressPrefix:\s*appServiceSubnetPrefix.*?destinationPortRange:\s*''5432'''
        $network | Should -Match '(?s)name:\s*''DenyOtherPostgresInbound''.*?priority:\s*4096.*?direction:\s*''Inbound''.*?access:\s*''Deny'''
    }

    It "Restricts API private egress to PostgreSQL and denies Web private egress before public HTTPS allows" {
        $network | Should -Match '(?s)name:\s*''AllowPostgresOutbound''.*?priority:\s*110.*?destinationAddressPrefix:\s*privateEndpointsSubnetPrefix.*?destinationPortRange:\s*''5432'''
        $network | Should -Match '(?s)name:\s*''DenyPrivateOutbound''.*?priority:\s*200.*?access:\s*''Deny''.*?destinationAddressPrefixes:\s*privateAddressPrefixes'
        $network | Should -Match '(?s)name:\s*''AllowPublicWebOutbound''.*?priority:\s*300.*?destinationPortRanges:\s*\[\s*''80'',\s*''443''\s*\]'
        $network | Should -Match '(?s)name:\s*''AllowPublicHttpsOutbound''.*?priority:\s*300.*?destinationPortRange:\s*''443'''
        $network | Should -Match '(?s)name:\s*''DenyOtherOutbound''.*?priority:\s*4096.*?access:\s*''Deny'''
    }
}
