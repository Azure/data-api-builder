# Documentation

All documentation has now been moved [here](https://learn.microsoft.com/azure/data-api-builder/)

The process for updating Data API builder documentation on Learn is available [here](https://learn.microsoft.com/contribute/)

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

## GraphQL update arguments and primary keys

SQL update mutations expose primary-key fields as arguments and accept update values
through an input-object argument named `item`. An exposed primary-key field named
exactly `item` conflicts with this argument and is rejected during schema generation.
This also applies to any member of a composite primary key.

Use field mappings to expose the key under another name, such as `itemId`. The
database column does not need to be renamed. For a backing key column named `item`,
configure the entity with:

```json
"mappings": {
  "item": "itemId"
}
```

The update payload remains `item`:

```graphql
mutation {
  updateBook(itemId: 7, item: { title: "Updated" }) {
    itemId
    title
  }
}
```

The restriction applies only when a SQL update mutation is generated. Ordinary
non-key fields named `item`, case-distinct names such as `Item`, and entities
without update permissions are unaffected. Create and delete argument names are
unchanged.

Existing conflicting configurations require a mapping and schema regeneration;
this validation does not rename fields or repair persisted schemas automatically.
