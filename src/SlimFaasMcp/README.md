# SlimFaasMcp

SlimFaasMcp exposes OpenAPI operations as MCP tools and forwards tool calls to the HTTP API.

## HTTPS and browser access

SlimFaasMcp uses the same HTTP client for OpenAPI downloads and tool calls. To verify the upstream certificate and hostname, set `UpstreamTls__ValidateServerCertificate=true` or configure the typed section in `appsettings.json`. Install any private issuing CA in the MCP host or container trust store. The compatibility default is `false`; MCP logs a warning at startup when verification is disabled.

For a browser dashboard that needs credentials, configure its exact origin, including its scheme and port. For example:

```json
{
  "UpstreamTls": { "ValidateServerCertificate": true },
  "Cors": {
    "Origins": [ "https://dashboard.example.com" ],
    "Credentials": true
  }
}
```

The existing `CORS_ORIGINS` and `CORS_CREDENTIALS` environment variables override the corresponding typed CORS settings. With the shipped production defaults, an empty origins list allows every origin with credentials. Set an explicit list before exposing MCP to browsers. CORS controls browser access; configure authentication at the service or ingress separately.

## JSON request bodies

An OpenAPI `application/json` request body is represented by the tool's `body` argument. The body's object structure is retained, whether its schema is defined inline or through a `$ref`. An object with one property remains an object.

For example, a `POST /ask` operation with this request schema:

```json
{
  "type": "object",
  "properties": {
    "question": { "type": "string" }
  },
  "required": ["question"]
}
```

accepts these MCP tool arguments:

```json
{"body":{"question":"What is SlimFaas?"}}
```

### Call the tool

The example assumes your API listens on `http://127.0.0.1:8000`, exposes `POST /ask` with the schema above, and serves its OpenAPI document at `/openapi.json`. SlimFaasMcp must be able to reach that API.

With .NET SDK 11.0.100 and Node.js 26 LTS installed, start SlimFaasMcp from the repository root:

```bash
dotnet run --project src/SlimFaasMcp --no-launch-profile -- --urls http://127.0.0.1:5269
```

In another terminal, call the generated `post_ask` tool through MCP JSON-RPC:

```bash
curl -fsS \
  'http://127.0.0.1:5269/mcp?openapi_url=http%3A%2F%2F127.0.0.1%3A8000%2Fopenapi.json&base_url=http%3A%2F%2F127.0.0.1%3A8000' \
  -H 'Content-Type: application/json' \
  --data '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"post_ask","arguments":{"body":{"question":"What is SlimFaas?"}}}}'
```

The upstream API receives this JSON body, without the MCP `body` wrapper:

```json
{"question":"What is SlimFaas?"}
```

Path and query parameters are separate tool arguments next to `body`. For `PUT /pets/{id}`, the arguments `{"id":42,"body":{"name":"Milo"}}` call `PUT /pets/42` with the body `{"name":"Milo"}`. A Swagger 2.0 `in: body` parameter keeps its own name as the argument, such as `pet`, and its value is sent as the body in the same way.

Parameters declared on a path item, next to its operations, are arguments of each of these operations. An operation parameter with the same name and location replaces the path item parameter. A parameter can be a `$ref` to `#/components/parameters` (OpenAPI 3) or `#/parameters` (Swagger 2.0).

## Path and query parameters

Path and query argument values are percent-encoded. A path value always stays inside its segment of the operation's URL: for `GET /pets/{id}/toys`, `{"id":"a b/c?d"}` calls `GET /pets/a%20b%2Fc%3Fd/toys`, and `{"id":"../admin"}` calls `GET /pets/..%2Fadmin/toys`.

Strings are sent without their JSON quotes. Numbers and booleans are sent as written in JSON, so `{"id":true}` calls `GET /pets/true/toys`; earlier versions sent `True` and `False` in paths. A `null` path value leaves its placeholder empty.

When a path segment renders as exactly `.` or `..`, SlimFaasMcp does not call the API and returns a `400` tool result such as `{"error":"Path segment {id} cannot render as a dot segment (. or ..)"}`. URL handling would otherwise resolve such a segment and leave the operation's path. A dot inside a larger segment is sent unchanged: for `/pets/prefix-{id}/toys`, `{"id":".."}` calls `/pets/prefix-../toys`.

## Upgrading existing callers

Earlier versions advertised the sole property's schema as the `body` argument for JSON objects with one property. After upgrading, refresh the discovered tool schemas with `tools/list` and update affected callers from `{"body":"What is SlimFaas?"}` to `{"body":{"question":"What is SlimFaas?"}}`. Update custom `mcp_prompt` schema overrides that describe these object bodies as scalars.

Scalar JSON request bodies and multipart form field mapping retain their existing behavior.

## Header parameters

An OpenAPI `in: header` parameter is a tool argument named like the header, and its value is sent as that request header. For `GET /pets` with an `X-Tenant-Id` header parameter, the arguments `{"X-Tenant-Id":"acme"}` send `X-Tenant-Id: acme`. Values follow the OpenAPI `simple` style for headers: strings are sent as-is, numbers and booleans as written (`10`, `true`), arrays as comma-separated values (`[1,2]` sends `1,2`), and objects as key and value pairs (`{"role":"admin","id":5}` sends `role,admin,id,5`, or `role=admin,id=5` when the parameter sets `explode: true`). A parameter described with `content: application/json` instead of `schema` is sent as compact JSON. A `null` argument sends no header.

- As the OpenAPI specification requires, header parameters named `Accept`, `Content-Type` or `Authorization` are ignored.
- A header that SlimFaasMcp already forwards, such as `Authorization`, `Dpop` or a header mapped from `_meta` with `McpMetaHeaderMapping`, takes precedence over a tool argument with the same name.
- A value containing CR, LF or NUL characters is rejected with an error result, and the API is not called.
- A content header such as `Content-Language` needs a request body. On a request without one, such as a `GET`, the argument is rejected with an error result, and the API is not called.

## API base URL

Tool calls are sent to the `base_url` query parameter when it is set. Without `base_url`, SlimFaasMcp uses the base URL that the OpenAPI document describes:

- OpenAPI 3: the first entry of `servers` that applies to the tool's operation, with its `variables` set to their `default` values. For `"url": "https://{env}.example.com/v1"` with `"env": {"default": "api"}`, tools call `https://api.example.com/v1`.
- Swagger 2.0: the first entry of `schemes` of the tool's operation, else of the document, followed by `host` and `basePath`. Without `schemes`, the scheme of the `openapi_url` is used. Without `host`, the host of the `openapi_url` is used, with the scheme from `schemes`.

The `servers` of the operation apply first, then those of its path item, then those of the document. As both specifications define, a relative URL such as `/v1` resolves against the URL the document was retrieved from, after any redirect (the `openapi_url` when it does not redirect), and a document without `servers` or `host` uses `/`. For `openapi_url=https://api.example.com/docs/openapi.json`, `"url": "/v1"` calls `https://api.example.com/v1`, and a document without servers calls `https://api.example.com`. A server URL with a variable that has no default value, in the host or in the path, makes the tool call fail, and the API is not called.

When the document redirects to another origin and the base URL is not set, the headers that SlimFaasMcp forwards, `Authorization` included, are not sent to the API, because the caller did not choose that origin. Set `base_url` to send them.
