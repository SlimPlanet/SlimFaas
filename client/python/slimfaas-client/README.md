<div align="center">

The client uses websockets 16.1.1 or a newer 16.x release on Python 3.10
and websockets 17.4 or a newer 17.x release on Python 3.11 and later. The development dependency
Pygments remains at 2.19.2 pending FOSSA approval of a newer distribution.

  <a href="https://slimfaas.dev/">
    <img src="https://raw.githubusercontent.com/SlimPlanet/SlimFaas/main/src/SlimFaasSite/public/slimfaas.svg" alt="SlimFaas" width="96" />
  </a>
</div>

# slimfaas-client

The server's default retry statuses include `504` for delivery/owner timeouts.
The runtime releases an Async ID cancelled before transmission. An interrupted
active send closes its connection; reconnect allows safe at-least-once replay.
A fully transmitted attempt remains reserved until its callback or disconnect.
Explicit `HttpStatusRetries` lists override this policy. Existing queued messages
retain their original statuses; enable DLQ retention for exhausted failures.

Async request `try_number` starts at `0`. With two configured retries, only
attempt `2` has `is_last_try == True`. Older runtimes exposed incorrect queue
attempt metadata; the runtime correction does not change the client wire format.

Durable Streams use `subscribe_streams=[SubscribeStreamConfig("orders")]` and
`client.on_stream_message(handler)`. A `StreamMessage` includes `stream_name`,
`message_id`, attempt `element_id` and the original request. Return final status
or `202`, then complete through `send_callback`. Registration requires
`streams-v1`. Reconnecting resumes progress.
Pass `delivery_mode=StreamDeliveryMode.BROADCAST_ANY` or `StreamDeliveryMode.BROADCAST_ALL` to `SubscribeStreamConfig`. Read `message.delivery_mode` in the handler.
The default is `Single`. Broadcast modes also require `streams-broadcast-v1`.
All clients registering the same function must agree on the mode.
See [Streams examples](../../../docs/streams.md#websocket-functions).

Python client to connect Jobs or virtual functions to **SlimFaas** via WebSocket.
Lets any process receive async requests and publish/subscribe events without exposing an HTTP port.

The client retains active handler tasks until they finish, including while they
await application work. Completed tasks are released automatically.

One outbound connection to any SlimFaas node is sufficient: sync, async and event
ingress on other nodes relays to its owner; Streams consume on the connected node.
Configuration must match across clients sharing a name. SDK wire messages are
unchanged. See [multi-node routing and failures](../../../docs/clients.md#multi-node-routing-and-failure-semantics).

[![PyPI](https://img.shields.io/pypi/v/slimfaas-client.svg)](https://pypi.org/project/slimfaas-client)
[![PyPI Downloads](https://img.shields.io/pypi/dm/slimfaas-client.svg)](https://pypi.org/project/slimfaas-client)
[![Python Versions](https://img.shields.io/pypi/pyversions/slimfaas-client.svg)](https://pypi.org/project/slimfaas-client)
[![GitHub](https://img.shields.io/badge/GitHub-SlimFaas-181717?logo=github)](https://github.com/SlimPlanet/SlimFaas)
[![Website](https://img.shields.io/badge/Website-slimfaas.dev-blue)](https://slimfaas.dev/)

Links:

- PyPI package: <https://pypi.org/project/slimfaas-client>
- GitHub repository: <https://github.com/SlimPlanet/SlimFaas>
- SlimFaas website: <https://slimfaas.dev/>

## Requirements

- Python ≥ 3.10
- [UV](https://docs.astral.sh/uv/) as package manager

## Installation

```bash
uv add slimfaas-client
# or from source
uv pip install -e .
```

## Quick start

Opt into durable async failures using the existing configuration string:

```python
import json
from slimfaas_client import SlimFaasClientConfig

config = SlimFaasClientConfig(
    function_name="billing",
    configuration=json.dumps({"DefaultAsync": {
        "HttpTimeout": 120,
        "DeadLetterQueue": {"Enabled": True, "MaxAgeSeconds": 604800, "MaxLength": 10000},
    }}),
)
```

The runtime validates this JSON; all clients sharing the name must match.
Return the actual final status from the async handler, or 202 followed by an
explicit completion callback for deferred work. Replay gets a fresh execution
ID and current retries; handlers must tolerate duplicate delivery. DLQ management
is private independently of function visibility. See the
[DLQ guide](../../../docs/dead-letter-queues.md).

```python
import asyncio
from slimfaas_client import (
    SlimFaasClient, SlimFaasClientConfig,
    SubscribeEventConfig, FunctionVisibility,
    AsyncRequest, PublishEvent,
)

async def handle_request(req: AsyncRequest) -> int:
    """Called when SlimFaas sends an async-function request.
    Return an HTTP status code (200 = success, 500 = error, 202 = long processing)."""
    print(f"{req.method} {req.path}{req.query}")
    print(f"Body: {req.body}")
    return 200

async def handle_event(evt: PublishEvent) -> None:
    """Called when SlimFaas publishes a publish-event."""
    print(f"Event '{evt.event_name}': {evt.body}")

async def main():
    config = SlimFaasClientConfig(
        function_name="my-job",
        subscribe_events=[
            SubscribeEventConfig(name="order-created"),
            SubscribeEventConfig(name="order-updated"),
        ],
        default_visibility=FunctionVisibility.PUBLIC,
        number_parallel_request=5,
    )

    async with SlimFaasClient("ws://slimfaas:5003/ws", config) as client:
        client.on_async_request(handle_request)
        client.on_publish_event(handle_event)
        await client.run_forever()

asyncio.run(main())
```

## Full configuration

```python
from slimfaas_client import (
    SlimFaasClientConfig, SubscribeEventConfig, PathVisibilityConfig,
    FunctionVisibility, FunctionTrust,
)

config = SlimFaasClientConfig(
    function_name="my-job",

    # SlimFaas/DependsOn
    depends_on=["other-function"],

    # SlimFaas/SubscribeEvents — each entry may override visibility individually
    subscribe_events=[
        SubscribeEventConfig(name="my-event", visibility=FunctionVisibility.PUBLIC),
        SubscribeEventConfig(name="internal-event"),  # inherits default_visibility
    ],

    # SlimFaas/DefaultVisibility
    default_visibility=FunctionVisibility.PUBLIC,  # or PRIVATE

    # SlimFaas/PathsStartWithVisibility
    paths_start_with_visibility=[
        PathVisibilityConfig(path="/admin", visibility=FunctionVisibility.PRIVATE),
    ],

    # SlimFaas/Configuration
    configuration='{"key": "value"}',

    # SlimFaas/ReplicasStartAsSoonAsOneFunctionRetrieveARequest
    replicas_start_as_soon_as_one_function_retrieve_a_request=True,

    # SlimFaas/NumberParallelRequest
    number_parallel_request=10,

    # SlimFaas/NumberParallelRequestPerPod
    number_parallel_request_per_pod=5,

    # SlimFaas/DefaultTrust
    default_trust=FunctionTrust.TRUSTED,  # or UNTRUSTED
)
```

## Sync streaming (HTTP-over-WebSocket)

### Incoming message limits

The client defaults to a **32 MiB WebSocket envelope limit** and a four-frame
incoming buffer with backpressure. `max_message_size` and `max_queue` are positive
integer constructor options; the receive limit cannot be disabled. This bounds
the transport buffer, not the memory used by active application handlers.

Async, Events and Streams encode whole bodies as base64 inside JSON. Budget for
base64 and JSON escaping, headers and metadata, rather than the original body
size alone. A 2 MiB body can produce about a 3 MiB envelope; highly escaped
base64 data can be substantially larger. For large bodies, prefer Data File
references. An envelope beyond the configured limit still closes with code 1009.
Server HTTP/body limits and persistent formats are unchanged.

Earlier client versions inherited `websockets`' 1 MiB default and disconnected
before dispatching valid larger Async bodies, including 2 MB and 2 MiB payloads.
Upgrade the client to receive those envelopes. For a stricter application budget:

```python
client = SlimFaasClient(url, config, max_message_size=8 * 1024 * 1024, max_queue=2)
```

### Streaming handler

```python
from slimfaas_client import SyncRequest

async def handle_sync(req: SyncRequest) -> None:
    body = b'{"status": "ok"}'
    await req.response.start(200, {"Content-Type": ["application/json"]})
    await req.response.write(body)
    await req.response.complete()

client.on_sync_request(handle_sync)
```

If the handler raises before the response starts, the client sends a `500`.
If it raises after the status and headers are sent, the status can no longer
change, so the client cancels the stream and the caller gets a truncated
response. See [sync streaming](../../../docs/clients.md#7-synchronous-http-over-websocket).

## Long-running requests (status 202)

Return `202` to acknowledge the request without completing it yet,
then call `send_callback` when done:

```python
async def handle_long(req: AsyncRequest) -> int:
    asyncio.create_task(process_in_background(req))
    return 202  # "I'll handle it — will call back"

async def process_in_background(req: AsyncRequest) -> None:
    await asyncio.sleep(10)
    await client.send_callback(req.element_id, 200)
```

## Dependency injection

The handlers are plain async functions, so you can close over any dependency
you resolved from your DI framework:

```python
# Example with a database session from SQLAlchemy
from sqlalchemy.ext.asyncio import AsyncSession

async def make_handler(session: AsyncSession):
    async def handle_request(req: AsyncRequest) -> int:
        await session.execute(...)  # use the injected session
        return 200
    return handle_request

client.on_async_request(await make_handler(db_session))
```

## Automatic reconnection

The client reconnects automatically after a disconnection.
Configure the delay between attempts and the keepalive ping interval:

```python
client = SlimFaasClient(
    "ws://...",
    config,
    reconnect_delay=10.0,
    ping_interval=30.0,  # use 0 to disable keepalive pings
)
```

## Authentication

When SlimFaas requires a WebSocket secret (`SlimFaas__WebSocketSecret`), pass
the same value with `secret`. The client sends it as
`Authorization: Bearer <secret>` in the handshake:

```python
import os

client = SlimFaasClient(
    "ws://slimfaas:5003/ws",
    config,
    secret=os.environ["SLIMFAAS_WS_SECRET"],
)
```

A missing or wrong secret makes SlimFaas reject the handshake with `401`; the
client logs the failure and retries after `reconnect_delay`. See
[client authentication](../../../docs/clients.md#client-authentication).

## Important rules

1. **`function_name` must not match an existing Kubernetes Deployment name.**
   SlimFaas will reject the registration with a `SlimFaasRegistrationError`.

2. **All clients sharing the same `function_name` must have the exact same configuration.**
   Mismatches are rejected on connection.

## Development

```bash
uv sync --extra dev
uv run pytest
```
