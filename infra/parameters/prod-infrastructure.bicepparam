using '../infrastructure.bicep'

param location = 'swedencentral'
param resourceGroupName = 'rg-techhub-prod'
param appInsightsName = 'appi-techhub-prod'
param keyVaultName = 'kv-techhub-prod'
param appServicePlanName = 'asp-techhub-prod'
// Networking
param vnetName = 'vnet-techhub-prod'
param addressSpacePrefix = '10.2.0.0/16'
param appServiceSubnetPrefix = '10.2.0.0/23'
param webSubnetPrefix = '10.2.6.0/26'
param privateEndpointsSubnetPrefix = '10.2.2.0/27'
// Availability tests — same hosts as the production web app
param primaryHosts = ['tech.hub.ms', 'tech.xebia.ms']
// PostgreSQL configuration
param postgresServerName = 'psql-techhub-prod'
param postgresAdminLogin = 'techhubadmin'
param postgresAdminPassword = readEnvironmentVariable('POSTGRES_ADMIN_PASSWORD')
// Entra group 'techhub-db-admins' (object ID, not a secret) — see docs/database.md
param postgresEntraAdminGroupObjectId = '32f7aef1-38a2-483b-afc9-7e53c66ebc3f'
// Azure AI Foundry (OpenAI)
param openAiName = 'oai-techhub-prod'
// Model deployments (names, versions, capacity) are defined in modules/openai.bicep
// Admin IP allow-list — grants firewall access to PostgreSQL, Key Vault, and AI Foundry.
// MUST be set via ADMIN_IP_ADDRESSES env var — no default to prevent leaking IPs into git.
param adminIpAddresses = readEnvironmentVariable('ADMIN_IP_ADDRESSES')
// Alerts and budget
param alertEmailAddress = 'reinier.vanmaanen@hotmail.com'
param billingPeriodBudgetAmount = 100
param budgetStartDate = '2026-04-07'
param linkEmailDomain = true
