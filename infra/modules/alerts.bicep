// Operational alerts for an environment. Targets:
// - App Insights: elevated exception rate + failed request count
// - Postgres Flexible Server: CPU saturation + connection count
// - App Service Plan: memory saturation
// - AI Foundry: actionable rate limits and server errors
//
// All alerts notify the shared action group.

@description('Azure region for all alert resources (metric alerts and log query alerts)')
param location string = resourceGroup().location

@description('Environment name used in alert resource names')
param environmentName string

@description('Shared action group resource ID')
param actionGroupId string

@description('Application Insights resource ID')
param appInsightsId string

@description('Log Analytics workspace receiving the App Service platform logs')
param logAnalyticsWorkspaceId string

@description('PostgreSQL Flexible Server resource ID')
param postgresServerId string

@description('App Service Plan resource ID')
param appServicePlanId string

@description('AI Foundry (Cognitive Services) account resource ID')
param openAiAccountId string

@description('Tags to apply to all alerts')
param tags object = {}

var severityHigh = 1
var severityMedium = 2

// --- Application Insights: server error count (log query) ---
// Counts only HTTP 5xx responses. 4xx (404/429/...), 499 (client closed request) and
// ResultCode=0 (aborted Blazor circuits/hub calls) are client-driven or expected noise
// (crawlers, stale links, rate limiting) and must not page anyone.
// Scoped to the App Insights resource (not the Log Analytics workspace) so that the
// 'requests' table is always available during ARM KQL schema validation.
resource failedRequestsAlert 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-${environmentName}-failed-requests'
  location: location
  tags: tags
  properties: {
    displayName: 'Failed HTTP requests (${environmentName})'
    description: 'Fires when server errors (HTTP 5xx) exceed 10 in 15 minutes. Client errors (4xx), client disconnects (499), aborted circuits (0) and author page requests the Web app shed on purpose when it is busy (techhub.load_shed) are ignored.'
    severity: severityHigh
    enabled: true
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    scopes: [appInsightsId]
    criteria: {
      allOf: [
        {
          query: 'requests\n| where toint(resultCode) >= 500\n| where tostring(customDimensions["techhub.load_shed"]) != "author-render"'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 10
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: [actionGroupId]
    }
  }
}

// Site names are deterministic; the alert lives in phase 1 before the sites exist.
resource appServiceCrashAlert 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-${environmentName}-appservice-crash'
  location: location
  tags: tags
  properties: {
    displayName: 'App Service container crash (${environmentName})'
    description: 'Fires when the API or Web container exits with code 137 or 139.'
    severity: severityHigh
    enabled: true
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    scopes: [logAnalyticsWorkspaceId]
    // On a fresh deployment the table is created only after phase 2 enables platform logs.
    skipQueryValidation: true
    criteria: {
      allOf: [
        {
          query: 'AppServicePlatformLogs\n| where _ResourceId in~ (\'${resourceId('Microsoft.Web/sites', 'app-techhub-api-${environmentName}')}\', \'${resourceId('Microsoft.Web/sites', 'app-techhub-web-${environmentName}')}\')\n| where Message contains \'exit code: 137.\' or Message contains \'exit code: 139.\''
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: [actionGroupId]
    }
  }
}

// --- Application Insights: exception burst ---
resource exceptionsAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${environmentName}-exceptions'
  location: 'global'
  tags: tags
  properties: {
    description: 'Fires when server-side exceptions exceed 20 in 15 minutes.'
    severity: severityMedium
    enabled: true
    scopes: [appInsightsId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'Exceptions'
          metricNamespace: 'microsoft.insights/components'
          metricName: 'exceptions/server'
          operator: 'GreaterThan'
          threshold: 20
          timeAggregation: 'Count'
          criterionType: 'StaticThresholdCriterion'
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroupId
      }
    ]
  }
}

// --- PostgreSQL: CPU saturation ---
resource postgresCpuAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${environmentName}-postgres-cpu'
  location: 'global'
  tags: tags
  properties: {
    description: 'Fires when PostgreSQL CPU is sustained above 80%.'
    severity: severityMedium
    enabled: true
    scopes: [postgresServerId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'CpuPercent'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'cpu_percent'
          operator: 'GreaterThan'
          threshold: 80
          timeAggregation: 'Average'
          criterionType: 'StaticThresholdCriterion'
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroupId
      }
    ]
  }
}

// --- PostgreSQL: connection saturation (steady state is ~11 active connections, p99 ~21; the server accepts 859) ---
resource postgresConnAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${environmentName}-postgres-connections'
  location: 'global'
  tags: tags
  properties: {
    description: 'Fires when the 15-minute average of active PostgreSQL connections exceeds 40, well above the normal ~11 and a sign of a connection spike that costs memory on the small B1ms server.'
    severity: severityMedium
    enabled: true
    scopes: [postgresServerId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'ActiveConnections'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'active_connections'
          operator: 'GreaterThan'
          threshold: 40
          timeAggregation: 'Average'
          criterionType: 'StaticThresholdCriterion'
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroupId
      }
    ]
  }
}

// --- App Service Plan: memory saturation ---
// The API and Web sites share one plan. When its memory is exhausted the sites freeze for several
// minutes and then restart, which shows up as bursts of HTTP 5xx.
resource appServicePlanMemoryAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${environmentName}-appservice-memory'
  location: 'global'
  tags: tags
  properties: {
    description: 'Fires when App Service Plan memory is sustained above 85% (the sites freeze and restart when it runs out).'
    severity: severityMedium
    enabled: true
    scopes: [appServicePlanId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'MemoryPercentage'
          metricNamespace: 'Microsoft.Web/serverfarms'
          metricName: 'MemoryPercentage'
          operator: 'GreaterThan'
          threshold: 85
          timeAggregation: 'Average'
          criterionType: 'StaticThresholdCriterion'
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroupId
      }
    ]
  }
}

// Disable the previous metric alert in incremental deployments: it counted expected Flex 429s.
resource openAiErrorsAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${environmentName}-openai-errors'
  location: 'global'
  tags: tags
  properties: {
    description: 'Fires when AI Foundry client errors exceed 10 in 15 minutes (rate limits / failures).'
    severity: severityMedium
    enabled: false
    scopes: [openAiAccountId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'ClientErrors'
          metricNamespace: 'Microsoft.CognitiveServices/accounts'
          metricName: 'ClientErrors'
          operator: 'GreaterThan'
          threshold: 10
          timeAggregation: 'Total'
          criterionType: 'StaticThresholdCriterion'
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroupId
      }
    ]
  }
}

// Flex 429s are expected capacity probes. Alert on Standard 429s, exhausted Flex requests
// without a fallback, and AI server errors instead.
resource openAiActionableErrorsAlert 'Microsoft.Insights/scheduledQueryRules@2023-03-15-preview' = {
  name: 'alert-${environmentName}-openai-actionable-errors'
  location: location
  tags: tags
  properties: {
    displayName: 'AI completion failures (${environmentName})'
    description: 'Fires when Standard rate limits, exhausted Flex requests without fallback, or AI server errors exceed 10 in 15 minutes.'
    severity: severityMedium
    enabled: true
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    scopes: [appInsightsId]
    criteria: {
      allOf: [
        {
          query: 'traces\n| where message startswith \'AI completion unavailable:\' or message startswith \'AI API returned 5\''
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 10
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: [actionGroupId]
    }
  }
}

output alertIds string[] = [
  failedRequestsAlert.id
  appServiceCrashAlert.id
  exceptionsAlert.id
  postgresCpuAlert.id
  postgresConnAlert.id
  openAiErrorsAlert.id
  openAiActionableErrorsAlert.id
]
