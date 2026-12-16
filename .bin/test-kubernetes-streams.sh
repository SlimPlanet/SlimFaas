#!/usr/bin/env bash
# Run from the repository root with the published runtime and sample. Own only a new kind cluster.
set -euo pipefail
name="streams-$(date +%s)-$$"
root="$(mktemp -d)"
export KUBECONFIG="$root/kubeconfig"
image="localhost/slimfaas-streams:$name"
namespace=slimfaas-demo
kube() { kubectl --kubeconfig "$KUBECONFIG" --context "kind-$name" -n "$namespace" "$@"; }
cleanup() {
  local result=$?
  for pid in $forwards; do kill "$pid" 2>/dev/null || true; done
  if [[ -s "$KUBECONFIG" && $result != 0 ]]; then
    kube get pods -o wide || true
    kube logs -l app=slimfaas --tail=80 --prefix || true
    kube get events --sort-by=.lastTimestamp | tail -25 || true
  fi
  if [[ "${owned:-}" == yes ]]; then kind delete cluster --name "$name" --kubeconfig "$KUBECONFIG"; fi
  if [[ "${built:-}" == yes ]]; then docker image rm "$image"; fi
  rm -rf "$root"
}
forwards=""
trap cleanup EXIT
[[ -f artifacts/streams-kind/runtime/SlimFaas.dll ]]
[[ -f artifacts/traffic-e2e/fibonacci/Fibonacci.dll ]]
tar -cf - .bin/streams.Dockerfile artifacts/traffic-e2e/fibonacci artifacts/streams-kind/runtime |
  docker build -t "$image" -f .bin/streams.Dockerfile -
built=yes
args=()
if [[ -n "${KIND_NODE_IMAGE:-}" ]]; then args=(--image "$KIND_NODE_IMAGE"); fi
kind create cluster --name "$name" --kubeconfig "$KUBECONFIG" --wait 120s ${args[@]+"${args[@]}"}
owned=yes
docker save "$image" -o "$root/image.tar"
kind load image-archive --name "$name" "$root/image.tar"
kube apply -f demo/service-account-slimfaas.yml
# Reuse the demo's discovery, storage, listeners and RBAC, with no scheduled workloads.
sed -e "s|axaguildev/slimfaas:latest|$image|" -e 's/imagePullPolicy: Always/imagePullPolicy: Never/' \
    -e 's/podManagementPolicy: OrderedReady/podManagementPolicy: Parallel/' \
    -e '/^      serviceAccountName: slimfaas/a\
      securityContext: {fsGroup: 1654}
' -e '/^          volumeMounts:/i\
            - {name: SlimData__AllowColdStart, value: "true"}
' -e '/^  SlimFaas__JobsConfiguration: |/,/^---$/c\
  SlimFaas__JobsConfiguration: "{}"\
---
' demo/deployment-slimfaas.yml | kube apply -f -
# Exercise the Guided Tour's real subscriptions, listener settings and network policy.
kube create --dry-run=client -f demo/deployment-functions.yml -o json |
  jq -s --arg image "$image" '
    {apiVersion: "v1", kind: "List", items: map(select(.metadata.name == "fibonacci-listeners" or .metadata.name == "slimfaas-function-h2c" or
                         .metadata.name == "fibonacci3") |
      if .kind == "Deployment" then
        .spec.replicas = 2 |
        .spec.template.metadata.annotations["SlimFaas/Admission"] = ({
          Shared:{MaxConcurrencyQuery:"max(application_max_concurrency)"},
          Sync:{Mode:"StrictBatched", MaxWaitSeconds:15}, Async:{UseMetrics:true}
        } | tojson) |
        .spec.template.spec.containers[0].env += [{name:"AdmissionTour", value:"true"}] |
        .spec.template.metadata.annotations["SlimFaas/MinIdleReplicas"] = "2" |
        .spec.template.spec.containers[0] += {
          image: $image, imagePullPolicy: "Never", command: ["dotnet", "/function/Fibonacci.dll"], workingDir: "/function"
        }
      else . end)}
  ' | kube apply -f -
kube rollout status deployment/fibonacci3 --timeout=120s
kube rollout status statefulset/slimfaas --timeout=300s
for index in 0 1 2; do
  log="$root/forward-$index.log"
  : > "$log"
  kubectl --kubeconfig "$KUBECONFIG" --context "kind-$name" -n "$namespace" \
    port-forward --address 127.0.0.1 "pod/slimfaas-$index" :5000 > "$log" 2>&1 &
  forwards="$forwards $!"
  for _ in {1..60}; do
    if ! kill -0 "$!" 2>/dev/null; then cat "$log" >&2; exit 1; fi
    port=$(sed -n 's/^Forwarding from 127.0.0.1:\([0-9]*\) .*/\1/p' "$log")
    if [[ -n "$port" ]]; then break; fi
    sleep 1
  done
  nodes[$index]="http://127.0.0.1:${port:?port-forward failed}"
done
base=${nodes[0]}
# A rollout can finish before the leader observes the replacement. Check identities on every node.
wait_for_discovery() {
  local expected node snapshot ready
  expected=$(kube get pods -l app=fibonacci3 -o json | jq -ce '[.items[].metadata.name] | sort')
  for node in "${nodes[@]}"; do
    ready=no
    for _ in {1..45}; do
      snapshot=$(curl -sN --max-time 1 "$node/status-functions-stream?activity=false" | sed -n 's/^data: //p' | head -1 || true)
      if jq -e --argjson expected "$expected" '
        [.Functions[] | select(.Name == "fibonacci3") | .Pods[] | select(.Ready) | .Name] | sort == $expected and length == 2
      ' <<< "$snapshot" >/dev/null; then ready=yes; break; fi
      sleep 1
    done
    [[ "$ready" == yes ]] || { echo "Discovery failed on $node for $expected" >&2; return 1; }
  done
}
wait_json() {
  for _ in {1..90}; do
    if curl --silent --fail --max-time 4 "$base$1" | jq -e "$2" >/dev/null; then return; fi
    sleep 1
  done
  echo "Timed out on $1" >&2
  curl -sS --max-time 4 "$base$1" >&2
  return 1
}
publish() {
  local stream=$1
  wait_for_discovery
  wait_json "/data/streams/$stream/functions/fibonacci3" '.Active'
  local receipt
  receipt=$(curl -fsS --max-time 15 -H 'Content-Type: application/json' --data '{"iterations":1}' "$base/publish-stream/$stream/compute")
  id=$(jq -er .MessageId <<< "$receipt")
  path="/data/streams/$stream/messages/$id/deliveries"
  wait_json "$path" '.Items | length == 2 and all(.[]; .Outcome == "Acknowledged")'
}
publish replica-check
for node in "${nodes[@]}"; do
  body=$(curl -fsS --max-time 25 "$node/function/fibonacci3/tour/events?delay=10")
  [[ "$body" == $'event: ready\ndata: hello\n\ndata: done' ]]
done
wait_json "$path" '.Items | all(.[]; .State == "Acknowledged") and (map(.Replica) | unique | length) == 2'
# Readiness probes use HTTP/1.1. Verify actual function traffic also exercised the h2c port.
for node in "${nodes[@]}"; do
  curl -fsS --max-time 5 "$node/metrics"
done | awk '/^slimfaas_application_http_requests_total\{/ && /direction="outgoing"/ && /protocol="HTTP\/2"/ { total += $2 }
            END { if (total < 1) { print "Missing HTTP/2 function requests" > "/dev/stderr"; exit 1 } }'
old=$(kube get pods -l app=fibonacci3 -o jsonpath='{.items[0].metadata.uid}')
pod=$(kube get pods -l app=fibonacci3 -o json | jq -er --arg uid "$old" '.items[] | select(.metadata.uid == $uid) | .metadata.name')
kube delete pod "$pod" --wait=true --timeout=60s
kube rollout status deployment/fibonacci3 --timeout=120s
publish agent-responses
wait_json "$path" ".Items | any(.[]; .State == \"Acknowledged\") and all(.[]; .Replica != \"$old\")"
echo "BroadcastAll and BroadcastAny passed on three Kubernetes nodes of SlimFaas."
