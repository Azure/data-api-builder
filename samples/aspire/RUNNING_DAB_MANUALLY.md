# Running DAB Locally with MCP Support

Run Data API builder (DAB) from source against the Aspire sample database without starting Aspire.

## Prerequisites

- The .NET SDK specified in the [repository's `global.json`](../../global.json)
- Docker running Linux containers
- Bash and curl
- [MCP Inspector](https://modelcontextprotocol.io/docs/tools/inspector) (requires Node.js) for the MCP checks

Run the commands below from the **repository root**. Keep the same shell through startup.

## 1. Start and seed SQL Server

Choose a strong, unique password for this throwaway instance. Use at least 16 characters, with uppercase and lowercase letters, digits, and symbols. For the connection-string example below, avoid semicolons and quotation marks.

```bash
read -rsp 'Local SQL Server SA password: ' MSSQL_SA_PASSWORD
printf '\n'
export MSSQL_SA_PASSWORD

docker run -d --name dab-aspire-sql \
  -e ACCEPT_EULA=Y \
  -e MSSQL_SA_PASSWORD \
  -p 127.0.0.1:1433:1433 \
  mcr.microsoft.com/mssql/server:2022-latest
```

Once `docker logs dab-aspire-sql` reports that SQL Server is ready for client connections, run:

```bash
docker exec -i --env "SQLCMDPASSWORD=$MSSQL_SA_PASSWORD" dab-aspire-sql \
  /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b \
  < samples/aspire/database.sql
```

This creates and seeds `StarTrek`, including the `Series`, `Actor`, `Character`, and `Species` tables.

## 2. Start DAB

The [sample configuration](dab-config.json) already enables MCP at `/mcp`. Aspire normally injects `MSSQL_CONNECTION_STRING`; export it yourself when starting DAB manually:

```bash
export MSSQL_CONNECTION_STRING="Server=127.0.0.1,1433;Database=StarTrek;User ID=sa;Password=$MSSQL_SA_PASSWORD;Encrypt=True;TrustServerCertificate=True"
export ASPNETCORE_URLS=http://localhost:5002

dotnet run --project src/Cli/Cli.csproj --configuration Release --no-launch-profile -- \
  start --config samples/aspire/dab-config.json --no-https-redirect
```

Keep both endpoints local. This sample trusts the development SQL Server certificate and grants anonymous write access to sample data; do not use these settings with a shared or production database.

## 3. Check REST and MCP

From a second terminal:

```bash
curl --fail-with-body http://localhost:5002/health
curl --fail-with-body http://localhost:5002/api/Series
```

Open MCP Inspector, choose **Streamable HTTP**, and connect to `http://localhost:5002/mcp`. The Inspector handles MCP initialization and session headers. In **Tools**, select **List Tools**, then run the following in order. Supply the values shown as tool arguments, not as JSON-RPC requests.

| Tool | Arguments | Expected result |
|---|---|---|
| `describe_entities` | `{ "entities": ["Series"] }` | Shows `Series`, including its `Id` key. |
| `read_records` | `{ "entity": "Series" }` | Returns seeded series, including `Star Trek` and `Star Trek: Discovery`. |
| `create_record` | `{ "entity": "Series", "data": { "Id": 1001, "Name": "MCP smoke test" } }` | Creates the temporary row. |
| `read_records` | `{ "entity": "Series", "filter": "Id eq 1001" }` | Returns the temporary row. |
| `delete_record` | `{ "entity": "Series", "keys": { "Id": 1001 } }` | Deletes the temporary row so the example can be repeated. |

GraphQL is also available at `http://localhost:5002/graphql`.

## 4. Clean up

Stop DAB with Ctrl+C. Then remove the disposable SQL Server container and clear the credentials from your shell:

```bash
docker rm -f dab-aspire-sql
unset MSSQL_SA_PASSWORD MSSQL_CONNECTION_STRING ASPNETCORE_URLS
```
