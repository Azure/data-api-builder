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
through an input-object argument named `item`. If an exposed primary-key name is
`item`, the payload instead uses the first available name `item1`, `item2`, and so on.
Key names are unchanged, including configured field mappings. For example:

```graphql
mutation {
  updateBook(item: 7, item1: { title: "Updated" }) {
    item
    title
  }
}
```

Only primary-key argument names cause this rename. An ordinary non-key field named
`item` does not change the payload name. Use schema introspection to discover the
generated arguments.
