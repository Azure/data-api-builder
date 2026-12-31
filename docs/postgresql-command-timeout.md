# PostgreSQL Command Timeout Configuration

This document describes how to configure command timeout for PostgreSQL data sources in Data API Builder.

## Overview

Data API builder now supports configuring PostgreSQL command timeout through the `command-timeout` option in the data source configuration. This feature allows you to override the default command timeout for all PostgreSQL queries executed by Data API builder.

## Configuration

Add the `command-timeout` option to your PostgreSQL data source configuration:

```json
{
  "data-source": {
    "database-type": "postgresql",
    "connection-string": "@env('POSTGRESQL_CONNECTION_STRING')",
    "options": {
      "command-timeout": 60
    }
  }
}
```

### Parameters

- **`command-timeout`**: Sets the PostgreSQL command execution timeout in seconds, not the time allowed to open a connection. Specify an integer from `0` to `2147483647`. Use `0` for no timeout.
- If omitted, the connection string's `Command Timeout` setting is kept. If neither is set, Npgsql uses its 30-second default.

### Behavior

An explicit `data-source.options.command-timeout` overrides `Command Timeout` in the same PostgreSQL data source's connection string.

### Example

```json
{
  "$schema": "schemas/dab.draft.schema.json",
  "data-source": {
    "database-type": "postgresql",
    "connection-string": "@env('POSTGRESQL_CONNECTION_STRING')",
    "options": {
      "command-timeout": 120
    }
  },
  "runtime": {
    "rest": { "enabled": true, "path": "/api" },
    "graphql": { "enabled": true, "path": "/graphql" }
  },
  "entities": {
    "Book": {
      "source": { "object": "books", "type": "table" },
      "permissions": [
        { "role": "anonymous", "actions": [{ "action": "*" }] }
      ]
    }
  }
}
```

Set `POSTGRESQL_CONNECTION_STRING` to the connection string for your database. In this example, the PostgreSQL data source uses a 120-second command timeout regardless of the connection string setting.

## Related

- See `samples/postgresql-command-timeout-example.json` for a complete config example.
- See `samples/connection-string-timeout-example.json` to configure the timeout through Npgsql instead. Add `Command Timeout=120` to the connection string referenced by `POSTGRESQL_CONNECTION_STRING_WITH_TIMEOUT`.
- The `data-source.options.command-timeout` setting is PostgreSQL-only. For other databases, use a command timeout setting if your driver provides one.