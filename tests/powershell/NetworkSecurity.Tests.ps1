Describe "Network security" {
    BeforeAll {
        # A top-level Bicep declaration, up to its closing brace in the first column.
        function Get-BicepBlock([string]$File, [string]$Declaration) {
            $content = Get-Content (Join-Path $PSScriptRoot "../../infra/$File") -Raw
            [regex]::Match($content, "(?ms)^$Declaration\s.*?^\}").Value
        }
    }

    It "Uses different outbound subnets and only permits Web to call the API" {
        $api = Get-BicepBlock 'applications.bicep' 'module apiApp'
        $web = Get-BicepBlock 'applications.bicep' 'module webApp'
        $api | Should -Match 'vnetIntegrationSubnetId:\s*appServiceSubnet\.id'
        $api | Should -Match 'allowedCallerSubnetId:\s*webSubnet\.id'
        $web | Should -Match 'vnetIntegrationSubnetId:\s*webSubnet\.id'
    }

    It "Attaches each egress NSG and its rules to the intended subnet" {
        $vnet = Get-BicepBlock 'modules/network.bicep' 'resource vnet'
        $vnet | Should -Match 'name:\s*appServiceSubnetName\s+properties:\s*\{\s*addressPrefix:\s*appServiceSubnetPrefix\s+networkSecurityGroup:\s*\{\s*id:\s*apiNsg\.id'
        $vnet | Should -Match 'name:\s*webSubnetName\s+properties:\s*\{\s*addressPrefix:\s*webSubnetPrefix\s+networkSecurityGroup:\s*\{\s*id:\s*webNsg\.id'

        foreach ($nsg in 'apiNsg', 'webNsg') {
            $block = Get-BicepBlock 'modules/network.bicep' "resource $nsg"
            foreach ($rule in 'dnsOutbound', 'denyPrivateOutbound', 'denyOtherOutbound') {
                $block | Should -Match "(?m)^\s+$rule\s*$"
            }
        }
        Get-BicepBlock 'modules/network.bicep' 'resource webNsg' | Should -Not -Match 'AllowPostgresOutbound'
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
