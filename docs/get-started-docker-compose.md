# Get Started with Docker Compose

Use the Docker orchestrator to explore four functions, events, jobs and data in the SlimFaas dashboard. This demonstration uses one SlimFaas node and named Docker volumes. On each startup, the Docker orchestrator clears the node’s SlimData directory. Restarting SlimFaas resets the tour’s stored keys and stream history. Complete the tour in one session.

## Before you start

Install Git and Docker with **Compose v2**. Start the engine and allow it to pull .NET base images and build the sample applications. Local .NET and Node installations are not required for container builds.

```bash
docker version
docker compose version
git clone https://github.com/SlimPlanet/SlimFaas.git
cd SlimFaas
```

Keep ports `30021` (HTTP/1.1), `30031` (cleartext HTTP/2) and `5000` (optional direct access to `fibonacci1`) free.
If host port `5000` is already occupied, choose another before running Compose:

```bash
export FIBONACCI_HOST_PORT=5001
```

In PowerShell, use `$env:FIBONACCI_HOST_PORT = '5001'`. Stop a native-local demo
first because its node ports overlap. SlimFaas manages containers through the
mounted Docker socket; this demo is intended for a local development engine.

## Build and start

The base Compose file includes all four Fibonacci functions, callback addresses, DLQ capture and both `orders` Stream subscriptions. Build the job image first, then start only the core services. The first command builds **FibonacciBatch**, the program executed by jobs created through the SlimFaas API. These job containers are created on demand, so `docker compose up` does not build their image. The tag `slimfaas-tour-batch:local` must match `Configurations.fibonacci.Image` in `docker-compose.yml`. The final `.` supplies the repository root as the build context because FibonacciBatch also references the .NET client under `client/dotnet/SlimFaasClient`.

```bash
docker build -f samples/FibonacciBatch/Dockerfile -t slimfaas-tour-batch:local .
docker compose up -d --build slimfaas fibonacci1 fibonacci2 fibonacci3 fibonacci4
docker compose logs -f slimfaas
```

The explicit service list leaves Kafka, its connector and Jaeger for their own guides. The base configuration enables the data APIs for the tour and configures the `fibonacci` job to use the image built above. Its `fibonacci1` dependency also provides a network for the job.

Keep the configured default job resource requests and limits when adapting the demo.

Compose exposes port `5002` inside the network for all four Fibonacci functions. SlimFaas discovers the highest exposed port and uses HTTP/2 (h2c) by default. Port `5000` remains available for HTTP/1.1 health checks, metrics and direct host access. With an HTTP/2-enabled curl, use the h2c listener to try HTTP/2 on both hops.

```bash
curl -i --http2-prior-knowledge http://127.0.0.1:30031/function/fibonacci1/hello/compose
```

Prometheus labels configure scraping for both functions and SlimFaas itself.
The runtime is scraped on its internal port `30021`, where the queue metrics
used by the tour's autoscaling rule are exposed. Keep these labels when adapting
the demo so the metrics store and PromQL diagnostics can receive samples.

Leave the services running; **Ctrl+C** exits the log viewer. SlimFaas can replace the original function containers with managed replicas as it scales, so use the dashboard for the complete function inventory.

## Open the dashboard

Open **http://127.0.0.1:30021/**. In a terminal at the repository root:

```bash
export BASE_URL=http://127.0.0.1:30021
curl -i "$BASE_URL/ready"
curl -fsS "$BASE_URL/status-functions"
curl -fsS "$BASE_URL/function/fibonacci1/hello/compose"
```

Expect `200 READY`, the function list and a greeting. Retry readiness while the first startup is in progress. The table shows functions waking and returning to zero after inactivity; the network map shows the route taken by each request.

Continue to the [Guided Tour](guided-tour.md). Select **Compose** in Bruno.

The [DLQ repair and durable Streams exercises](guided-tour.md#repair-and-replay-a-dead-letter)
run by default, without additional Compose files or activation flags.
The same built FibonacciBatch image also powers the dependency-free
[persistent WebSocket job](guided-tour.md#10-run-an-independent-websocket-job).
Every tour creates a new worker; manually delete a previous job before a third run.
It uses Compose's internal network without an extra host WebSocket port.
This trusted demo exposes Data, Streams and DLQ management publicly, including body
inspection, replay and deletion. Do not expose it to untrusted users.

## Docker socket and Podman

By default the example mounts `/var/run/docker.sock`. For a different socket, set `DOCKER_SOCKET_PATH` to the host socket path before starting Compose; SlimFaas connects to its mounted path through `DOCKER_HOST` inside the container.

The repository includes Podman setup helpers. Start your Podman machine and
select its connection with `podman system connection default <connection>` if
needed. The helpers use that connection, including machines with custom names,
and do not change socket permissions. On macOS:

```bash
podman build -f samples/FibonacciBatch/Dockerfile -t slimfaas-tour-batch:local .
./run-podman-compose.sh -f docker-compose.yml up -d --build slimfaas fibonacci1 fibonacci2 fibonacci3 fibonacci4
```

The batch image must be built on the same engine as the Compose services. The
helpers mount `/run/docker.sock` from the VM into SlimFaas; set
`DOCKER_SOCKET_PATH` if your VM uses a different socket path. See the helper's
output for socket configuration. On Windows, use the PowerShell helper
`run-podman-compose.ps1` with the same Compose arguments. The tour's multiline
cURL commands use Bash; Bruno provides the same requests on Windows.

## Troubleshooting

| Symptom | What to check |
|---|---|
| Cannot connect to Docker | Start Docker/Podman and inspect `docker context show` and the socket path. |
| Port `5000` is occupied or Podman reports `proxy already running` | Select a free `FIBONACCI_HOST_PORT` and recreate `fibonacci1`; keep the internal port at `5000`. |
| Function calls time out | Read SlimFaas logs, inspect container health and confirm all tutorial services were built. |
| Function stays unhealthy with a missing health-check executable | Rebuild the Fibonacci image and recreate services with the current Compose files. The bundled Bash probe checks for HTTP 200 from `/health` without installing extra packages. |
| Callback never completes | Confirm `SlimFaas__BaseUrl` is `http://slimfaas:30021` inside the function container. |
| Job cannot start | Build `slimfaas-tour-batch:local` on the same engine SlimFaas uses. |
| Data API returns 404 | Use the current base Compose file, which enables public data access for this demo. |
| A function disappears from Compose's list | SlimFaas creates its own replicas. Inspect the dashboard and `docker ps -a`. |

For Kafka, use the [Kafka guide](kafka.md); for exported traces, see [OpenTelemetry](opentelemetry.md).

## Stop and reset

Stop and remove the Compose services:

```bash
docker compose down
```

With Podman, use the same helper for cleanup:

```bash
./run-podman-compose.sh -f docker-compose.yml down
```

SlimFaas-created replicas and templates can survive Compose cleanup. Before removing any remaining containers, inspect only the demonstrated function labels and names with `docker ps -a`; remove the specific demo containers you identify. Do not use a global container prune.

Compose retains the named volumes after `down`. SlimFaas clears the node’s data directory on its next startup. To remove the volumes themselves, use `down --volumes` after removing this demo’s remaining managed containers.
