<div align="center">

## Requirements and compatibility

This version targets **net11.0 only** and requires .NET 11. The previous .NET 8,
9 and 10 targets have been removed. Upgrade consuming applications to .NET 11
before updating the package. HTTP/WebSocket protocols and public client method
contracts are unchanged. Build from source with the SDK selected by the root
`global.json` (11.0.101 or a newer stable .NET 11 SDK).

  <a href="https://slimfaas.dev/">
    <img src="https://raw.githubusercontent.com/SlimPlanet/SlimFaas/main/src/SlimFaasSite/public/slimfaas.svg" alt="SlimFaas" width="96" />
  </a>
</div>

# SlimFaasClient

The server's default retry statuses include `504` for delivery/owner timeouts.
The runtime releases an Async ID cancelled before transmission. An interrupted
active send closes its connection; reconnect allows safe at-least-once replay.
A fully transmitted attempt remains reserved until its callback or disconnect.
Explicit `HttpStatusRetries` lists override this policy. Existing queued messages
retain their original statuses; enable DLQ retention for exhausted failures.

Async bodies are base64 encoded inside WebSocket JSON envelopes. For Python
workers receiving larger bodies, see [the Python client's bounded receive limits](../../python/slimfaas-client/README.md#incoming-message-limits).

Async request `TryNumber` starts at `0`. With two configured retries, only
attempt `2` has `IsLastTry == true`. Older runtimes exposed incorrect queue
attempt metadata; the runtime correction does not change the client wire format.

Durable Streams use `SubscribeStreams` (`SubscribeStreamConfig`) and
`OnStreamMessage` (`SlimFaasStreamMessage`). The message includes `StreamName`,
`MessageId`, the delivery `ElementId` and original request. Return final status
or `202` followed by `SendCallbackAsync`. Registration requires server capability
`streams-v1`. Reconnecting resumes progress.
Set `DeliveryMode = StreamDeliveryMode.BroadcastAny` or `StreamDeliveryMode.BroadcastAll` on each `SubscribeStreamConfig`. Read `message.DeliveryMode` in the handler.
The default is `Single`. Broadcast modes also require `streams-broadcast-v1`.
All clients registering the same function must agree on the mode. See [Streams examples](../../../docs/streams.md#websocket-functions).

C# library to connect Jobs or virtual functions to **SlimFaas** via WebSocket.
Lets any process receive async requests and publish/subscribe events without exposing an HTTP port.

One outbound connection to any SlimFaas node is sufficient: sync, async and event
ingress on other nodes relays to its owner; Streams consume on the connected node.
Configuration must match across clients sharing a name. SDK wire messages are
unchanged. See [multi-node routing and failures](../../../docs/clients.md#multi-node-routing-and-failure-semantics).

[![NuGet](https://img.shields.io/nuget/v/SlimFaasClient.svg)](https://www.nuget.org/packages/SlimFaasClient)
[![NuGet Downloads](https://img.shields.io/nuget/dt/SlimFaasClient.svg)](https://www.nuget.org/packages/SlimFaasClient)
[![GitHub](https://img.shields.io/badge/GitHub-SlimFaas-181717?logo=github)](https://github.com/SlimPlanet/SlimFaas)
[![Website](https://img.shields.io/badge/Website-slimfaas.dev-blue)](https://slimfaas.dev/)

Links:

- NuGet package: <https://www.nuget.org/packages/SlimFaasClient>
- GitHub repository: <https://github.com/SlimPlanet/SlimFaas>
- SlimFaas website: <https://slimfaas.dev/>

## Installation

```bash
dotnet add package SlimFaasClient
```

## Quick start

```csharp
using SlimFaasClient;

var config = new SlimFaasClientConfig
{
    FunctionName = "my-job",
    SubscribeEvents = [new SubscribeEventConfig { Name = "order-created" }],
    DefaultVisibility = FunctionVisibility.Public,
    NumberParallelRequest = 5,
};

await using var client = new SlimFaasClient.SlimFaasClient(
    new Uri("ws://slimfaas:5003/ws"), config);

// Async request handler — return the HTTP status code SlimFaas should record
client.OnAsyncRequest = async req =>
{
    Console.WriteLine($"Request: {req.Method} {req.Path}{req.Query}");
    // Body is available as a byte[]? decoded from base64
    return 200;
};

// Publish/subscribe event handler
client.OnPublishEvent = async evt =>
    Console.WriteLine($"Event: {evt.EventName}");

// Sync streaming handler (HTTP-over-WebSocket)
client.OnSyncRequest = async req =>
{
    await req.Response.StartAsync(200, new() { ["Content-Type"] = ["text/plain"] });
    await req.Response.WriteAsync(System.Text.Encoding.UTF8.GetBytes("Hello"));
    await req.Response.CompleteAsync();
};

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await client.RunForeverAsync(cts.Token);
```

If the handler throws before the response starts, the client sends a `500`.
`Response.WriteAsync` accepts large buffers and sends them as ordered chunks of
at most 64 KiB. This preserves streaming across another SlimFaas node, whose
peer relay bounds complete frames at 256 KiB. Both Stream write overloads share
this behavior, and cancellation stops before the next chunk. The wire format
and application response bytes are unchanged.
If it throws after the status and headers are sent, the status can no longer
change, so the client cancels the stream and the caller gets a truncated
response. See [sync streaming](../../../docs/clients.md#7-synchronous-http-over-websocket).

## Full configuration

For durable async failures, use the existing configuration JSON (no new wire
field or SDK upgrade is required):

```csharp
var config = new SlimFaasClientConfig
{
    FunctionName = "billing",
    Configuration = """{"DefaultAsync":{"HttpTimeout":120,"DeadLetterQueue":{"Enabled":true,"MaxAgeSeconds":604800,"MaxLength":10000}}}"""
};
```

The runtime validates this JSON. Async handler return codes, explicit callbacks,
and timeouts determine retries/capture. Replay gets a new element ID and current
retry settings; make handlers idempotent. Return 202 only for deferred work that
will send the existing completion callback. Management APIs are private by
default; function visibility never grants DLQ access. See the
[DLQ guide](../../../docs/dead-letter-queues.md).

| Property | Kubernetes annotation | Description |
|---|---|---|
| `FunctionName` | Deployment name | Unique name — must **not** match an existing K8s Deployment |
| `DependsOn` | `SlimFaas/DependsOn` | Functions this one depends on |
| `SubscribeEvents` | `SlimFaas/SubscribeEvents` | Events to subscribe to (each with optional visibility override) |
| `DefaultVisibility` | `SlimFaas/DefaultVisibility` | `FunctionVisibility.Public` or `FunctionVisibility.Private` |
| `PathsStartWithVisibility` | `SlimFaas/PathsStartWithVisibility` | Visibility per path prefix |
| `Configuration` | `SlimFaas/Configuration` | Free-form JSON configuration |
| `ReplicasStartAsSoonAsOneFunctionRetrieveARequest` | `SlimFaas/ReplicasStartAsSoonAsOneFunctionRetrieveARequest` | Global scale trigger |
| `NumberParallelRequest` | `SlimFaas/NumberParallelRequest` | Max concurrent requests across all replicas |
| `NumberParallelRequestPerPod` | `SlimFaas/NumberParallelRequestPerPod` | Max concurrent requests per replica |
| `DefaultTrust` | `SlimFaas/DefaultTrust` | `FunctionTrust.Trusted` or `FunctionTrust.Untrusted` |

## Connection options

| Property | Default | Description |
|---|---:|---|
| `ReconnectDelay` | `5.0` | Seconds to wait before reconnecting after a disconnection |
| `PingInterval` | `30.0` | Keepalive ping interval in seconds, `0` disables pings |
| `ReceiveBufferSize` | `65536` | WebSocket receive buffer size in bytes |
| `Secret` | `null` | Shared secret sent as `Authorization: Bearer <secret>`; must match the server's `SlimFaas__WebSocketSecret` |

```csharp
var options = new SlimFaasClientOptions
{
    ReconnectDelay = 5.0,
    PingInterval = 30.0,
    ReceiveBufferSize = 64 * 1024,
    Secret = Environment.GetEnvironmentVariable("SLIMFAAS_WS_SECRET"),
};

await using var client = new SlimFaasClient.SlimFaasClient(
    new Uri("ws://slimfaas:5003/ws"), config, options);
```

### Connection lifecycle

`RunForeverAsync(ct)` owns the connection until `ct` is cancelled:

- After a clean close by the server it reconnects immediately; after a network error or an unreachable server it waits `ReconnectDelay` seconds and retries, forever.
- It **returns normally** when `ct` is cancelled, whether the cancellation happens while connected, while connecting or during the reconnect delay. It never surfaces an `OperationCanceledException` for its own token.
- A handshake rejected with `401` because `Secret` is missing or wrong is logged and retried after `ReconnectDelay`, like an unreachable server. See [client authentication](../../../docs/clients.md#client-authentication).
- It **throws** `SlimFaasRegistrationException` when SlimFaas refuses the registration (name already used by a Kubernetes function, configuration mismatch): this is fatal and is not retried.
- `IsConnected` is `true` only between a successful registration and the next disconnection; `ConnectionId` is `null` outside that window. `SendCallbackAsync` and the sync response methods throw `InvalidOperationException` while disconnected.

## Long-running requests (status 202)

Return `202` from the handler to acknowledge the request without completing it yet,
then call `SendCallbackAsync` when the work is done:

```csharp
client.OnAsyncRequest = async req =>
{
    _ = Task.Run(async () =>
    {
        await LongProcessAsync(req);
        await client.SendCallbackAsync(req.ElementId, 200);
    });
    return 202; // "I'll handle it — will call back"
};
```

## Dependency injection

```csharp
// Register in your DI container (e.g. ASP.NET Core)
builder.Services.AddSingleton(sp =>
{
    var logger = sp.GetRequiredService<ILogger<SlimFaasClient.SlimFaasClient>>();
    var config = new SlimFaasClientConfig { FunctionName = "my-job" };
    return new SlimFaasClient.SlimFaasClient(
        new Uri("ws://slimfaas:5003/ws"), config, logger: logger);
});

// Access other services inside handlers via a scoped service provider
client.OnAsyncRequest = async req =>
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<IMyDatabase>();
    await db.SaveAsync(req.Body);
    return 200;
};
```

## Important rules

1. `FunctionName` must **not** match an existing Kubernetes Deployment name.
   SlimFaas will reject the registration with a `SlimFaasRegistrationException`.

2. All clients sharing the same `FunctionName` must use the **exact same configuration**.
   Mismatches are rejected on connection.

## Running the tests

```bash
dotnet test
```

The suite in `tests/SlimFaasClient.Tests` contains unit tests for the models and serialization, plus end-to-end protocol tests: `SlimFaasClientWebSocketTests` starts an in-process Kestrel WebSocket server (`FakeSlimFaasServer`) that speaks the SlimFaas protocol and drives a real `SlimFaasClient` through registration, async requests and callbacks, publish events, streamed sync requests, keepalive pings, malformed frames and reconnection. No running SlimFaas instance is needed.
