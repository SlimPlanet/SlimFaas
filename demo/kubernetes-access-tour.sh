#!/usr/bin/env bash
# Run against the network-isolated Kubernetes demo using normal pod networking.
set -euo pipefail

context=${1:?Usage: kubernetes-access-tour.sh CONTEXT NAMESPACE}
namespace=${2:?Usage: kubernetes-access-tour.sh CONTEXT NAMESPACE}
k=(kubectl --context "$context")
probe_image=${CURL_IMAGE:-curlimages/curl:8.17.0}

outsider=$("${k[@]}" create -f - -o jsonpath='{.metadata.name}' <<'YAML'
apiVersion: v1
kind: Namespace
metadata:
  generateName: slimfaas-access-test-
YAML
)
probe=$outsider
cleanup() {
  "${k[@]}" -n "$namespace" delete pod "$probe" --ignore-not-found --wait=false
  "${k[@]}" delete namespace "$outsider" --wait=false
}
trap cleanup EXIT
for ns in "$namespace" "$outsider"; do
  "${k[@]}" -n "$ns" run "$probe" --restart=Never --image="$probe_image" \
    --overrides='{"spec":{"automountServiceAccountToken":false}}' --command -- sleep 900
  "${k[@]}" -n "$ns" wait --for=condition=Ready "pod/$probe" --timeout=120s
done

# The demo listens on HTTP inside the test cluster. Probes send synthetic data
# without credentials and must connect directly to exercise the pod policies.
probe_http() {
  local ns=$1 target=$2
  shift 2
  "${k[@]}" -n "$ns" exec "$probe" -- curl --disable --noproxy '*' --proto '=http' -sS -o /dev/null "$@" "http://$target" # NOSONAR - S5332: credential-free HTTP probe of the demo listeners.
}

check_http() {
  local ns=$1 expected=$2 target=$3 actual
  actual=$(probe_http "$ns" "$target" -w '%{http_code}' --max-time 60)
  if [[ "$actual" != "$expected" ]]; then
    echo "$ns -> $target returned $actual, expected $expected" >&2
    return 1
  fi
  echo "$ns -> $target returned $actual"
}

check_blocked() {
  local ns=$1 target=$2 status connections
  if connections=$(probe_http "$ns" "$target" -w '%{num_connects}' --connect-timeout 4 --max-time 6); then
    echo "Unexpected connection from $ns to $target" >&2
    return 1
  else
    status=$?
  fi
  # Only a failed connection or timeout counts. DNS and kubectl errors fail the test.
  [[ "$connections" == 0 && ( "$status" == 7 || "$status" == 28 ) ]]
  echo "$ns -> $target blocked"
}

public="slimfaas-public.$namespace.svc:5001"
private="slimfaas-private.$namespace.svc:5000"
check_http "$namespace" 200 "$private/function/fibonacci4/hello/private"
check_http "$namespace" 200 "$private/function/fibonacci1/hello/public"
check_http "$outsider" 200 "$public/function/fibonacci1/hello/public"
check_http "$outsider" 403 "$public/function/fibonacci4/hello/private"
check_http "$namespace" 403 "$public/function/fibonacci4/hello/private"
check_http "$outsider" 404 "$public/status-functions"
check_http "$namespace" 403 "$public/async-function/fibonacci4/hello/private"
check_http "$namespace" 202 "$private/async-function/fibonacci4/hello/private"
check_http "$outsider" 202 "$public/async-function/fibonacci1/hello/public"
check_blocked "$outsider" "$private/function/fibonacci1/hello/public"
check_blocked "$namespace" "fibonacci4.$namespace.svc:5000/hello/direct"
addresses=$("${k[@]}" -n "$namespace" get endpointslices -l kubernetes.io/service-name=fibonacci4 \
  -o jsonpath='{range .items[*].endpoints[?(@.conditions.ready==true)]}{.addresses[0]}{"\n"}{end}')
backend=${addresses%%$'\n'*}
[[ -n "$backend" ]]
[[ "$backend" != *:* ]] || backend="[$backend]"
check_blocked "$namespace" "$backend:5000/hello/direct"
check_http "$namespace" 200 "$private/function/fibonacci4/hello/private"

# Use two real StatefulSet members for the positive control. The headless Service
# and pod IP are two ways to reach the same policy-protected TCP listener.
raft_service="slimfaas.$namespace.svc:3262/SlimData/protocol"
peer_ip=$("${k[@]}" -n "$namespace" get pod slimfaas-1 -o jsonpath='{.status.podIP}')
[[ -n "$peer_ip" ]]
[[ "$peer_ip" != *:* ]] || peer_ip="[$peer_ip]"
raft_peer="$peer_ip:3262/SlimData/protocol"

check_raft_peer() {
  local protocol
  protocol=$(
    "${k[@]}" -n "$namespace" exec slimfaas-0 -c slimfaas -- wget -Y off -q -T 5 -O - "http://$1" # NOSONAR - S5332: read-only check on the demo Raft listener.
  )
  if [[ ! "$protocol" =~ ^SLDC/[0-9]+$ ]]; then
    printf 'slimfaas-0 -> %s returned an invalid SlimData protocol identifier\n' "$1" >&2
    return 1
  fi
  printf 'slimfaas-0 -> %s reached the SlimData protocol endpoint\n' "$1"
}

check_raft_peer "$raft_service"
check_raft_peer "$raft_peer"
for ns in "$namespace" "$outsider"; do
  check_blocked "$ns" "$raft_service"
  check_blocked "$ns" "$raft_peer"
done
check_raft_peer "$raft_peer"
check_http "$namespace" 404 "$private/SlimData/leader"
check_http "$namespace" 404 "slimfaas-http.$namespace.svc:5003/SlimData/leader"
check_http "$outsider" 404 "$public/SlimData/leader"
