# Real-Time Patterns in Azure

Six real-time communication patterns, one container image, one event source.

Every endpoint carries the same price tick, produced once per second. Because the
data is identical, you compare the delivery mechanism instead of the payload.

Companion code for the post [Six Real-Time Patterns in Azure: What the Diagram Leaves Out](https://sjwiggers.com/2026/08/17/real-time-patterns-in-azure/).

## What runs where

| Pattern | Endpoint | Notes |
| --- | --- | --- |
| Polling | `POST /api/polling/jobs`, `GET /api/polling/jobs/{id}` | 202 Accepted, `Location`, `Retry-After` |
| Long polling | `GET /api/longpoll/ticks?afterId=0` | Holds 25 seconds, then returns 204 |
| Server-Sent Events | `GET /api/sse/ticks` | Honors `Last-Event-ID`, replays missed events |
| WebSockets | `GET /ws/ticks` (upgrade) | Client sends a minimum price upstream |
| Webhooks | `POST /api/webhooks/ticks` | Handshake, HMAC check, idempotency ledger |
| gRPC streaming | `ticker.Ticker/Subscribe` | Server streaming and bidirectional streaming |

A six-pane test page is served from `/`. Open it, start each pane, and watch the
request counter and the lag column separate.

## Run locally

```bash
cd src/RealtimePatterns
dotnet run
```

Then open `http://localhost:8080`.

Call the gRPC service with [grpcurl](https://github.com/fullstorydev/grpcurl):

```bash
grpcurl -plaintext -proto Protos/ticker.proto \
  localhost:8081 ticker.Ticker/Subscribe
```

Note the port. The app listens twice: 8080 for HTTP, SSE and WebSockets over
HTTP/1.1, and 8081 for gRPC over h2c.

Send a webhook to yourself:

```bash
curl -X POST http://localhost:8080/api/webhooks/ticks \
  -H "Content-Type: application/json" \
  -d '{"id":"evt-1","type":"tick.created","data":{"price":101.5}}'
```

Send it twice. The second call returns `"status":"duplicate"`, because
at-least-once delivery means duplicates are a certainty rather than an edge case.

On PowerShell, quoting breaks that command. Use `Invoke-RestMethod` instead:

```powershell
$url  = "http://localhost:8080/api/webhooks/ticks"
$body = '{"id":"evt-1","type":"tick.created","data":{"price":101.5}}'
Invoke-RestMethod -Method Post -Uri $url -ContentType "application/json" -Body $body
```

Send a deliberately malformed body and the endpoint answers 400, not 500. That
distinction matters: Event Grid retries 5xx responses, so a payload your parser
cannot read would otherwise return forever until it dead-letters.

## Deploy to Azure

Bash, macOS or Linux:

```bash
./infra/deploy.sh
```

PowerShell on Windows:

```powershell
./infra/deploy.ps1
```

Both scripts create a resource group, build the image in Azure Container
Registry, and deploy two container apps from `infra/main.bicep`. The build runs
in Azure, so you do not need Docker locally.

Both scripts tag each build with a timestamp rather than `latest`. A fixed tag
causes a quiet failure: an app whose template did not otherwise change keeps its
current revision and goes on running the previous image, while the deployment
reports success.

Both scripts read the ACR admin credentials and pass them into the template as
parameters. The container apps need them on the very first revision, because a
revision that cannot pull its image fails immediately rather than waiting.

For anything beyond a sample, replace the admin credentials with a user-assigned
managed identity holding the `AcrPull` role, and drop the `registryUsername` and
`registryPassword` parameters.

## Why two container apps

The `transport` property on ingress governs the protocol between the Container
Apps ingress proxy and your container, not only the connection at the edge.
gRPC needs `transport: http2`. The WebSocket handshake needs the HTTP/1.1
`Upgrade` mechanism, which HTTP/2 does not provide in the same way.

The container side matters just as much. Cleartext HTTP/2 needs an explicit
`Protocols: Http2` setting in Kestrel. The `Http1AndHttp2` value silently falls
back to HTTP/1.1 without TLS, because protocol negotiation depends on ALPN, and
Container Apps terminates TLS at the ingress. So the container listens on two
ports with different protocols.

The template therefore deploys one image twice:

- `rtpatterns-http`, `transport: auto`, target port 8080, for HTTP, SSE and WebSockets
- `rtpatterns-grpc`, `transport: http2`, target port 8081, for gRPC

Pointing the http2 ingress at port 8080 fails with `upstream connect error or
disconnect/reset before headers ... remote refused stream reset`. That message
names the ingress, which sends you looking in the wrong place. The container is
the one answering with the wrong protocol.

Reference: [Ingress in Azure Container Apps](https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview)
and [Networking in Azure Container Apps](https://learn.microsoft.com/en-us/azure/container-apps/networking).

## Reproducing the buffering failure

1. Deploy an API Management instance in front of `rtpatterns-http`.
2. Import `/api/sse/ticks` with the default policy.
3. Call the endpoint through the gateway. Nothing arrives until the stream ends.
4. Apply `apim/sse-passthrough-policy.xml`, which sets `buffer-response="false"`.
5. Call it again. Events now arrive one at a time.

The application code never changed. Only the gateway configuration did.

Every layer in the path enforces roughly the same ceiling, because they all
inherit it from the Azure Load Balancer. App Service caps HTTP requests at 230
seconds. API Management should stay at or below a 240 second forward-request
timeout. Front Door adds a third ceiling. Standard and Premium default to a 60 second
origin response timeout, Classic defaults to 30, and neither goes above 240.
So a stream published through Front Door always ends within four minutes.
Treat reconnect and replay as required, not optional.

## Things this sample deliberately does not do

- It keeps the replay buffer in memory. A real deployment needs a shared store,
  because a client that reconnects can land on a different replica.
- It runs its own WebSocket endpoint. In production, consider
  [Azure Web PubSub](https://learn.microsoft.com/en-us/azure/azure-web-pubsub/overview)
  or [Azure SignalR Service](https://learn.microsoft.com/en-us/azure/azure-signalr/signalr-overview)
  so the connection lifecycle is not your problem during a rolling deployment.
- It verifies webhook signatures but does not persist the ledger. Restart the
  container and every duplicate looks new again.

## Status

Built and deployed to Azure Container Apps in West Europe. All six patterns
verified end to end, including gRPC server streaming through an http2 ingress.

## License

MIT
