@description('Azure Communication Service resource name')
param communicationServiceName string

@description('Principal ID to grant the email sending role')
param principalId string

@description('Resource ID of the custom email sending role')
param roleDefinitionId string

@description('Stable role assignment key')
param assignmentKey string = roleDefinitionId

@description('Principal type: ServicePrincipal (managed identity) or User')
@allowed(['ServicePrincipal', 'User', 'Group'])
param principalType string = 'ServicePrincipal'

resource communicationService 'Microsoft.Communication/communicationServices@2026-03-18' existing = {
  name: communicationServiceName
}

resource acsSenderRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(communicationService.id, principalId, assignmentKey)
  scope: communicationService
  properties: {
    roleDefinitionId: roleDefinitionId
    principalId: principalId
    principalType: principalType
  }
}
