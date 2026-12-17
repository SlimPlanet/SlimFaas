# Security

SlimFaas works with the security tools already in your Kubernetes cluster. SlimFaas decides which function paths a listener can serve. Your cluster network controls which pods can connect, and your application decides who may perform each operation.

## Authenticate and authorize pod-to-pod calls

Suppose a checkout pod calls a payments function to issue a refund. Whether the call goes through SlimFaas or directly to the payments Service, the payments application is responsible for authenticating the caller and checking its permission to issue that refund. A private route limits who can reach the handler. Every caller admitted by that route still needs the permissions the application requires.

Use the identity mechanism your applications already support. For a request on behalf of a user, OpenID Connect (OIDC) can establish the user's identity at sign-in. For a call made by the checkout service itself, it can obtain an OAuth 2.0 access token from your identity provider using client credentials. The payments API validates that the token is active, was issued by its trusted provider for the payments API, and grants the required scope. If your platform uses mutual TLS, a service mesh can authenticate the calling workload and encrypt the connection. The application still owns the refund decision. [OpenID Connect](https://openid.net/developers/how-connect-works/) · [OAuth 2.0 client credentials](https://www.rfc-editor.org/rfc/rfc6749#section-4.4).

## Choose which functions SlimFaas can route

Set `SlimFaas/DefaultVisibility` on the workload's pod template. Use `SlimFaas/PathsStartWithVisibility` for exceptions, such as a public health path on a private function. With separate listeners, a private path returns HTTP `403` on the public listener. The private listener can route to both public and private paths. A direct connection to the function's Service or pod IP goes straight to the application, outside SlimFaas routing. [Function visibility and path rules](functions.md#5-private-vs-public-functions).

## Limit connections with Kubernetes NetworkPolicy

Applying NetworkPolicies is good practice even when both applications authenticate every request. The base Kubernetes manifests install the listener and backend policies alongside their workloads. The optional Ingress forwards to `slimfaas-public:5001`. Only pods in the demo namespace can connect to `slimfaas-private:5000`. A second policy selects the private function’s pods by their existing `app: fibonacci4` label. Only pods labelled `app: slimfaas` in the same namespace can reach that backend. This covers ordinary pod traffic to both the function Service and individual pod IPs.

NetworkPolicy is a standard Kubernetes API. Choose a CNI that enforces it, such as Cilium. Adapt the namespace and pod selectors to the callers you trust. When several policies select the same pods, Kubernetes allows the union of their ingress rules. The deployment guide includes the manifests and a test that calls both listeners from two namespaces and checks direct access to the private backend. [Kubernetes deployment example](get-started-kubernetes.md#isolate-public-and-private-function-calls) · [Kubernetes NetworkPolicies](https://kubernetes.io/docs/concepts/services-networking/network-policies/).

## Restrict the SlimData API to SlimFaas peers

SlimData serves Raft replication and its internal HTTP API on **TCP 3262** in the Kubernetes demo. The `slimfaas-listeners` NetworkPolicy allows traffic to this port when both pods carry the label `app: slimfaas` and belong to `slimfaas-demo`. The rule covers the headless discovery Service (`slimfaas.slimfaas-demo.svc:3262`) and direct connections to a replica’s pod IP.

Application pods use the SlimFaas data API, such as `/data/sets`, on the private HTTP Service. Internal routes such as `/SlimData/leader` exist only on the SlimData listener. The guided tour checks peer access from a running SlimFaas replica and verifies that ordinary pods in two namespaces cannot connect. [Run the network access test](get-started-kubernetes.md#isolate-public-and-private-function-calls).

Reserve the `app: slimfaas` label for SlimFaas, control who may create or modify workloads in the namespace, and review any additional policies that allow ingress on 3262. This rule governs pod-to-pod traffic. Kubernetes handles traffic from the destination pod’s own node separately, and `kubectl port-forward` uses the control plane. [Kubernetes NetworkPolicies](https://kubernetes.io/docs/concepts/services-networking/network-policies/).
