@description('Azure Communication Service resource name')
param communicationServiceName string

@description('Principal ID to grant the email sending role')
param principalId string

@description('Principal type: ServicePrincipal (managed identity) or User')
@allowed(['ServicePrincipal', 'User', 'Group'])
param principalType string = 'ServicePrincipal'

resource communicationService 'Microsoft.Communication/communicationServices@2026-03-18' existing = {
  name: communicationServiceName
}

// What EmailClient needs to send and poll: without CommunicationServices/write, sending is refused.
// Declared on the resource group, where the deployment principal may manage roles.
resource emailSenderRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(subscription().id, resourceGroup().name, 'techhub-acs-email-sender')
  properties: {
    roleName: 'TechHub ACS Email Sender'
    description: 'Send email through Azure Communication Services without key access or resource deletion.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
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

resource emailSenderAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  // Seeded with the subscription-qualified role ID so an existing assignment keeps its name.
  name: guid(communicationService.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', emailSenderRole.name))
  scope: communicationService
  properties: {
    roleDefinitionId: emailSenderRole.id
    principalId: principalId
    principalType: principalType
  }
}
