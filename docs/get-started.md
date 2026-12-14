# Get Started with SlimFaas

Choose where your functions will run. Each guide opens the same live dashboard and leads into a shared, hands-on tour of functions, queues, events, jobs and data.

- [Get Started with **Kubernetes**](get-started-kubernetes.md)
  Deploy SlimFaas alongside your workloads. Start here to evaluate Kubernetes operations and a persistent three-node cluster.
- [Get Started **in Local**](get-started-local.md)
  Download the complete local demo, or build a Git branch with npm and dotnet. Run real processes without Docker or Kubernetes.
- [Get Started with **Docker Compose**](get-started-docker-compose.md)
  Run a container-based demonstration with the Docker orchestrator.

All three environments use HTTP/2 for calls from SlimFaas to the four Fibonacci functions by default. The [automatic protocol selection](functions.md#http-versions-and-streaming) also supports HTTP/1.1 functions.

## Choose your environment

| | Kubernetes | Local | Docker Compose |
|---|---|---|---|
| You need | A cluster, kubectl, a default StorageClass | Bundle and extraction tools, or Git + .NET 11 SDK + Node.js 26/npm | Docker Engine and Compose v2, or Podman with Compose |
| Functions run as | Kubernetes workloads | Native processes | Containers managed through the Docker API |
| SlimFaas nodes in this demo | 3, persistent volumes | 3, persistent local directory | 1, persistent Docker volumes |
| Dashboard | `http://127.0.0.1:30021` with a port-forward to `slimfaas-private:5000` | `http://127.0.0.1:30020` | `http://127.0.0.1:30021` |
| Typical use | Cluster evaluation and deployment | Application development and debugging | Container-based local evaluation |

Use one demo at a time: the local cluster's direct node ports overlap with the other demos. The local entrypoint distributes requests among real SlimFaas/Raft nodes; it is not a simulated Kubernetes cluster.

## What you will discover

After installation, keep the SlimFaas UI open while following the [Guided Tour](guided-tour.md). Send requests with cURL or the [downloadable Bruno collection](https://slimfaas.dev/downloads/slimfaas-demo.zip). Watch functions wake, traffic move through queues, and jobs appear.

The tour includes API responses and cleanup commands. It explains which effects are visible in the dashboard and which must be checked through the API. Find every route, including aliases and internal interfaces, in the [API Reference](api-reference.md).

## Bring your own application

A function is an HTTP application. On Kubernetes, add SlimFaas annotations to its workload; locally, declare its command and health check in a manifest; with Docker, use container labels. See [Functions](functions.md) for routing and visibility, [Local Mode](native-local-mode.md) for manifests and IDE routing, and [How It Works](how-it-works.md) for the architecture.

## HTTP listeners

Incoming application ports use HTTP/1.1 by default. Outgoing requests to functions use [automatic protocol detection](functions.md#http-versions-and-streaming) by default. Select the incoming ports independently by number. Each port can appear in only one list. The runtime rejects undeclared, Raft and dedicated WebSocket ports. On the [private SlimData port](how-it-works.md#slimdata-and-raft-http-transport), SlimData prefers HTTP/2 for batches, protocol checks and file transfers. Raft RPCs and membership announcements always use HTTP/1.1. The application listener settings below do not affect that port.

| Environment variable | Purpose |
|---|---|
| `SlimFaas__HttpsPorts__0=5001` | Serve HTTPS with HTTP/2 and HTTP/1.1 negotiated through ALPN on port 5001. |
| `SlimFaas__H2cPorts__0=5010` | Serve cleartext HTTP/2 only on port 5010. Use a trusted network and an HTTP/2 prior-knowledge client. |
| `Kestrel__Certificates__Default__Path=/certs/server.pfx` | Supply the mounted HTTPS certificate and key. Set `Kestrel__Certificates__Default__Password` from a secret for a protected PFX. |

Use indices `__1`, `__2` and so on for additional ports. Keep an HTTP/1.1 port for existing probes, internal services and clients that need it. In the [Kubernetes demo](get-started-kubernetes.md), the public and private listener rules still apply. To test h2c on the public function listener, set `SlimFaas__H2cPorts__0=5001` instead of enabling HTTPS there. Keep the private port 5000 for probes and callbacks. Configure the ingress or service mesh to speak the selected protocol on the connection to SlimFaas. TLS termination at an ingress only establishes the protocol on the client-facing connection.

## Go further

Explore [WebSocket clients](clients.md), the [Kafka connector](kafka.md), and [Planet Saver](planet-saver.md) when your application needs them. These integrations have their own prerequisites and are not required for the introductory tour.

### Dashboard metadata visibility

The dashboard opens on the live traffic map. Select an actor to inspect it or open **Views** for Overview, Data and Scaling. Data metadata follows the data API's visibility policy by default. Operators may set `SlimFaas__ExposeDataMetadata=true` to expose only keys, expiry and file sizes to dashboard visitors while leaving the values private. The native local demo already exposes `/data` for its tutorial. See [the user interface](user-interface.md#data-inventory).

The demo configurations also enable `SlimFaas__ExposeLogs=true` for the dashboard's instance log viewer. Production defaults keep log exposure disabled. Enabling it permits dashboard visitors to read application output as written; see [instance logs](user-interface.md#instance-logs). Native manifests use `cluster.exposeLogs`, with an explicit `SlimFaas__ExposeLogs` environment value taking precedence.
