// Deploys the same container image twice.
//
// One app uses transport 'auto' for HTTP, SSE and WebSockets.
// One app uses transport 'http2' for gRPC.
//
// This split is deliberate, and it runs deeper than ingress. The transport
// property governs the protocol between the ingress proxy and the container.
// gRPC needs http2, while the WebSocket handshake needs the HTTP/1.1 Upgrade
// mechanism. The container therefore listens on two ports with different
// Kestrel protocols: 8080 for HTTP/1.1, 8081 for h2c.
//
// Verified by deployment: pointing the http2 ingress at the HTTP/1.1 port
// produces 'upstream connect error ... remote refused stream reset'.

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Short name used as a prefix for every resource.')
param namePrefix string = 'rtpatterns'

@description('Container image, for example myregistry.azurecr.io/realtime-patterns:latest')
param containerImage string

@description('Registry login server, for example myregistry.azurecr.io')
param registryServer string

@description('Registry username. Use the ACR admin user for a sample deployment.')
param registryUsername string

@description('Registry password. Supplied at deployment time, stored as a container app secret.')
@secure()
param registryPassword string

@description('Shared secret used to sign inbound webhooks. Leave empty to skip verification.')
@secure()
param webhookSecret string = ''

var workspaceName = '${namePrefix}-logs'
var environmentName = '${namePrefix}-env'

// The registry credential must exist on the app before the first revision
// starts. Granting it afterwards is too late: the revision has already failed
// to pull the image.
var registrySecret = {
  name: 'registry-password'
  value: registryPassword
}

var webhookSecrets = empty(webhookSecret) ? [] : [
  {
    name: 'webhook-secret'
    value: webhookSecret
  }
]

var registryConfig = [
  {
    server: registryServer
    username: registryUsername
    passwordSecretRef: 'registry-password'
  }
]

resource workspace 'Microsoft.OperationalInsights/workspaces@2022-10-01' = {
  name: workspaceName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: workspace.properties.customerId
        sharedKey: workspace.listKeys().primarySharedKey
      }
    }
  }
}

// HTTP, SSE and WebSocket app.
resource httpApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${namePrefix}-http'
  location: location
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: concat([registrySecret], webhookSecrets)
      registries: registryConfig
    }
    template: {
      containers: [
        {
          name: 'app'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: empty(webhookSecret) ? [] : [
            {
              name: 'Webhooks__Secret'
              secretRef: 'webhook-secret'
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 3
        rules: [
          {
            name: 'concurrent-requests'
            http: {
              metadata: {
                // Long-lived connections count as in-flight requests. Set this
                // low enough that scale-out happens before sockets pile up.
                concurrentRequests: '50'
              }
            }
          }
        ]
      }
    }
  }
}

// gRPC app. Same image, different ingress transport.
resource grpcApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${namePrefix}-grpc'
  location: location
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      ingress: {
        external: true
        // Port 8081 is the Kestrel endpoint configured for h2c. Cleartext
        // HTTP/2 needs an explicit protocol setting, because ALPN negotiation
        // requires TLS and the ingress terminates that at the edge.
        targetPort: 8081
        transport: 'http2'
        allowInsecure: false
      }
      secrets: [registrySecret]
      registries: registryConfig
    }
    template: {
      containers: [
        {
          name: 'app'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 3
      }
    }
  }
}

output httpEndpoint string = 'https://${httpApp.properties.configuration.ingress.fqdn}'
output grpcEndpoint string = 'https://${grpcApp.properties.configuration.ingress.fqdn}'
