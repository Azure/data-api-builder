# Documentation

All documentation has now been moved [here](https://learn.microsoft.com/azure/data-api-builder/)

The process for updating Data API builder documentation on Learn is available [here](https://learn.microsoft.com/contribute/)

## Late-configuration security

POST `/configuration` and `/configuration/v2` accept requests only from `127.0.0.1`
(or its IPv4-mapped form `::ffff:127.0.0.1`). Other loopback addresses, including
`::1` and Istio's sidecar source address `127.0.0.6`, are rejected with HTTP 403.
Injectors that connect to `localhost` must target `127.0.0.1` explicitly.

A peer address is not proof of caller identity. Local reverse proxies, port forwarding,
and some service meshes can forward remote traffic from `127.0.0.1`. In those
deployments, set `DAB_CONFIG_AUTH_TOKEN` to a unique, cryptographically random secret
and have the trusted injector send the same value in the `X-DAB-CONFIG-AUTH` header.
Provision the secret through a protected secret store or local secret mount, and do
not put it in configuration files, source control, URLs, or logs. Do not expose or
proxy the bootstrap endpoints.

## SQL pagination and field permissions

SQL-backed REST, GraphQL, and MCP pagination cursors contain sort-field and primary-key
values, including composite-key tie breakers. Base64 encoding is not encryption.
Every field included in a cursor must be readable by the caller's effective role,
even when it was not selected in the request.

If a response would emit a cursor containing a field the role cannot read, the
request fails with an authorization error instead of returning that cursor.
Reads that do not emit a cursor are unaffected. Omitting a permitted field from
the requested projection does not prevent pagination.

To retain pagination without exposing confidential keys, use an entity or database
view with a non-sensitive unique key that the role is allowed to read. Do not grant
read access to a confidential key solely to enable pagination.
