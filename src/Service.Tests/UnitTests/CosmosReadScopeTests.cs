// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Core.Services.Cache;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Service.Exceptions;
using HotChocolate;
using HotChocolate.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using ZiggyCreatures.Caching.Fusion;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests;

[TestClass, TestCategory(TestCategory.COSMOSDBNOSQL)]
public class CosmosReadScopeTests
{
    private const string BY_KEY_QUERY = """{book_by_pk(id:"1",_partitionKeyValue:"A"){id title}}""";
    private const string COLLECTION_QUERY = "{books{items{id title}}}";
    private const string CREATE = """createBook(item:{id:"1",title:"written",tags:[]})""";
    private const string REPLACE = """updateBook(id:"1",_partitionKeyValue:"A",item:{id:"1",title:"written",tags:[]})""";
    private const string PATCH = """patchBook(id:"1",_partitionKeyValue:"A",item:{title:"written",tags:[]})""";

    [DataTestMethod]
    [DataRow(CREATE, "book-1", "v1", true)]
    [DataRow(REPLACE, "book-1", "v1", true)]
    [DataRow(PATCH, "book-1", "v1", true)]
    [DataRow(CREATE, "another-partition", "v1", false)]
    [DataRow(REPLACE, "book-1", "v2", false)]
    [DataRow(PATCH, "book-1", null, false)]
    public async Task MutationReadPolicyRequiresTheExactWrittenVersion(string operation, string rid, string? etag, bool visible)
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq @claims.catalog", detailPolicy: "@item.kind eq 'facet'", cache: true);
        f.Written["_rid"] = rid;
        f.Written["_etag"] = etag;
        string doc = "mutation { result:" + operation + "{label:title} }";
        var (data, errors) = await f.Execute(doc, "anonymous", null, "A");
        if (visible)
        {
            Assert.AreEqual(0, errors.Length, string.Join(" | ", errors.Select(e => e.Exception?.ToString() ?? e.Message)));
            Assert.AreEqual("written", data.GetProperty("result").GetProperty("label").GetString());
            f.HasItem = _ => false;
            await f.Withheld(doc, "anonymous", "A");
        }
        else
        {
            Assert.AreEqual(JsonValueKind.Null, data.GetProperty("result").ValueKind);
            StringAssert.Contains(errors.Single().Exception!.Message, "was successful");
        }

        Assert.AreEqual(visible ? 2 : 1, f.Writes);
        Assert.AreEqual(etag is null ? 0 : f.Writes, f.Queries.Count);
        foreach (Query query in f.Queries)
        {
            Assert.AreEqual(operation == CREATE ? null : new PartitionKey("A"), query.Partition);
            CollectionAssert.AreEquivalent(new[] { "_rid", "_etag" }, query.Columns);
            StringAssert.Contains(query.Sql, "c.id = @");
            StringAssert.Contains(query.Sql, "c.shelf = @");
            StringAssert.Contains(query.Sql, "c.detail.kind = @");
            CollectionAssert.Contains(query.Values, "A");
        }
    }

    [TestMethod]
    public async Task FailedReadChecksWithholdTheResultWithoutRetryingTheWrite()
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq @claims.catalog");
        const string doc = "mutation { result:" + PATCH + "{title} }";
        await f.Withheld(doc, "write-only");
        await f.Withheld(doc, "anonymous");
        Assert.AreEqual(2, f.Writes);
        Assert.AreEqual(0, f.Queries.Count);
        f.HasItem = _ => throw new CosmosException("Unavailable", HttpStatusCode.ServiceUnavailable, 0, string.Empty, 0);
        await f.Withheld(doc, "anonymous", "A");
        Assert.AreEqual(3, f.Writes);
    }

    [DataTestMethod]
    [DataRow("id", null)]
    [DataRow("_rid", null)]
    [DataRow("_rid", " ")]
    [DataRow("_etag", " ")]
    public async Task IncompleteWriteIdentityWithholdsPolicyResultWithoutAQuery(string key, string? value)
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq 'A'");
        if (value is null)
        {
            f.Written.Remove(key);
        }
        else
        {
            f.Written[key] = value;
        }

        await f.Withheld("mutation { result:" + CREATE + "{title} }", "anonymous");
        Assert.AreEqual(1, f.Writes);
        Assert.AreEqual(0, f.Points + f.Queries.Count);
    }

    [DataTestMethod]
    [DataRow("match")]
    [DataRow("no-match")]
    [DataRow("unavailable")]
    public async Task PolicyCheckContinuesPastEmptyAndNonmatchingPagesWithoutRepeatingTheWrite(string lastPage)
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq 'A'");
        var iterator = new Mock<FeedIterator<JObject>>();
        iterator.SetupSequence(i => i.HasMoreResults).Returns(true).Returns(true).Returns(true).Returns(false);
        var pages = iterator.SetupSequence(i => i.ReadNextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page("next"))
            .ReturnsAsync(Page("last",
                new JObject { ["_rid"] = "book-1", ["_etag"] = "v2" },
                new JObject { ["_rid"] = "another-book", ["_etag"] = "v1" }));
        if (lastPage == "unavailable")
        {
            pages.ThrowsAsync(new CosmosException("Unavailable", HttpStatusCode.ServiceUnavailable, 0, string.Empty, 0));
        }
        else
        {
            JObject row = new() { ["_rid"] = "book-1" };
            if (lastPage == "match")
            {
                row["_etag"] = "v1";
            }

            pages.ReturnsAsync(Page(null, row));
        }

        f.Books.Setup(c => c.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()))
            .Returns(iterator.Object);
        const string doc = "mutation { result:" + CREATE + "{title} }";
        if (lastPage == "match")
        {
            JsonElement data = await f.Data(doc, "anonymous");
            Assert.AreEqual("written", data.GetProperty("result").GetProperty("title").GetString());
        }
        else
        {
            await f.Withheld(doc, "anonymous");
        }

        Assert.AreEqual(1, f.Writes);
        iterator.Verify(i => i.ReadNextAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
        f.Books.Verify(c => c.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()), Times.Once);
    }

    [TestMethod]
    public async Task FailedCreatePropagatesTheWriteErrorWithoutReadingOrRetrying()
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq 'A'");
        CosmosException conflict = new("Already exists", HttpStatusCode.Conflict, 0, string.Empty, 0);
        f.Books.Setup(c => c.CreateItemAsync(It.IsAny<JObject>(), null, null, It.IsAny<CancellationToken>())).ThrowsAsync(conflict);

        var (data, errors) = await f.Execute("mutation { result:" + CREATE + "{title} }", "anonymous", null, null);

        Assert.AreEqual(JsonValueKind.Null, data.GetProperty("result").ValueKind);
        Assert.AreSame(conflict, errors.Single().Exception);
        Assert.AreEqual(0, f.Points + f.Queries.Count);
        f.Books.Verify(c => c.CreateItemAsync(It.IsAny<JObject>(), null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task MutationResultHonorsRootAndNestedReadFieldPermissions()
    {
        using Fixture f = new();
        var (data, errors) = await f.Execute("mutation { result:" + PATCH +
            "{title hidden:omitted detail{kind hidden:title}} }", "anonymous", null, null);
        JsonElement book = data.GetProperty("result");
        Assert.AreEqual("written", book.GetProperty("title").GetString());
        Assert.AreEqual("facet", book.GetProperty("detail").GetProperty("kind").GetString());
        Assert.AreEqual(JsonValueKind.Null, book.GetProperty("hidden").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, book.GetProperty("detail").GetProperty("hidden").ValueKind);
        Assert.AreEqual(2, errors.Length);
        Assert.IsTrue(errors.All(e => e.Exception is DataApiBuilderException { StatusCode: HttpStatusCode.Forbidden }));
        Assert.AreEqual(1, f.Writes);
        Assert.AreEqual(0, f.Queries.Count);
    }

    [TestMethod]
    public async Task DeleteDoesNotReadBackAnItemWithTheSameKeys()
    {
        using Fixture f = new(bookPolicy: "@item.shelf eq @claims.catalog");
        JsonElement data = await f.Data("""mutation { deleteBook(id:"1",_partitionKeyValue:"A"){id} }""", "anonymous");
        Assert.AreEqual(JsonValueKind.Null, data.GetProperty("deleteBook").ValueKind);
        Assert.AreEqual(1, f.Writes);
        Assert.AreEqual(0, f.Points + f.Queries.Count);
    }

    [TestMethod]
    public async Task UnrelatedRootPolicyDoesNotChangeByKeyOrCollectionRead()
    {
        using Fixture f = new(albumPolicy: "@item.title eq @claims.albumOnly");
        Assert.AreEqual("db.books-A", (await f.Data(BY_KEY_QUERY)).GetProperty("book_by_pk").GetProperty("title").GetString());
        Assert.AreEqual("db.books-A", (await f.Data(COLLECTION_QUERY)).GetProperty("books").GetProperty("items")[0].GetProperty("title").GetString());
        Assert.AreEqual(1, f.Points);
        Assert.AreEqual(1, f.Queries.Count);
        Assert.IsFalse(f.Queries.Single().Sql.Contains("WHERE"));
        int calls = f.Client.Invocations.Count;
        await f.Denied("{albums{items{id}}}", "reader");
        Assert.AreEqual(calls, f.Client.Invocations.Count, "A claim required by the requested root must still be enforced.");
    }

    [DataTestMethod]
    [DataRow("include", false)]
    [DataRow("skip", true)]
    public async Task ByKeyQueryWithNoIncludedFieldsProjectsAnEmptyObject(string directive, bool omit)
    {
        using Fixture f = new(bookPolicy: "@item.title ne 'hidden'");
        f.HasItem = q => q.Values.Contains("1");
        string query = "query($id:ID!,$flag:Boolean!){book_by_pk(id:$id,_partitionKeyValue:\"A\"){title @" + directive + "(if:$flag)}}";
        async Task<JsonElement> Read(string id, bool flag) => (await f.Data(query,
            variables: new Dictionary<string, object?> { ["id"] = id, ["flag"] = flag })).GetProperty("book_by_pk");

        Assert.AreEqual("db.books-A", (await Read("1", !omit)).GetProperty("title").GetString());
        JsonElement empty = await Read("1", omit);
        Assert.AreEqual(JsonValueKind.Object, empty.ValueKind);
        Assert.IsFalse(empty.EnumerateObject().Any());
        Assert.AreEqual(JsonValueKind.Null, (await Read("missing", omit)).ValueKind);

        Assert.AreEqual(0, f.Points);
        Assert.AreEqual(3, f.Queries.Count);
        string fieldOn = f.Queries[0].Sql;
        StringAssert.StartsWith(fieldOn, "SELECT c.title FROM c WHERE ");
        StringAssert.Contains(fieldOn, "c.id = @");
        StringAssert.Contains(fieldOn, "c.title != @");
        string fieldOff = fieldOn.Replace("SELECT c.title FROM", "SELECT VALUE {} FROM");
        Assert.AreEqual(fieldOff, f.Queries[1].Sql);
        Assert.AreEqual(fieldOff, f.Queries[2].Sql);
        Assert.IsTrue(f.Queries.All(q => new PartitionKey("A").Equals(q.Partition)));
        CollectionAssert.AreEquivalent(new object[] { "hidden", "1" }, f.Queries[1].Values);
        CollectionAssert.AreEquivalent(new object[] { "hidden", "missing" }, f.Queries[2].Values);
    }

    [TestMethod]
    public async Task RootAndSharedEmbeddedPoliciesUseOnlyPathsUnderTheRequestedModel()
    {
        using Fixture f = new(bookPolicy: "@item.title ne 'hidden'", detailPolicy: "@item.kind eq 'visible'");
        await f.Data(BY_KEY_QUERY);
        string bookSql = f.Queries.Single().Sql;
        StringAssert.Contains(bookSql, "c.title !=");
        StringAssert.Contains(bookSql, "c.detail.kind");
        StringAssert.Contains(bookSql, " IN c.tags");
        StringAssert.Contains(bookSql, "EXISTS");
        Assert.IsFalse(bookSql.Contains("c.label"));

        await f.Data("{albums{items{id}}}");
        string albumSql = f.Queries.Last().Sql;
        StringAssert.Contains(albumSql, "c.label.kind");
        Assert.IsFalse(albumSql.Contains("c.detail") || albumSql.Contains("c.tags") || albumSql.Contains("c.title"));
        Assert.AreEqual(0, f.Points);
    }

    [DataTestMethod]
    [DataRow(BY_KEY_QUERY)]
    [DataRow(COLLECTION_QUERY)]
    public async Task MissingTargetGrantIsDeniedBeforeCosmosAndBeforeAWarmCache(string document)
    {
        using Fixture f = new(cache: true);
        await f.Data(document, "anonymous");
        int calls = f.Client.Invocations.Count;
        await f.Denied(document, "write-only");
        Assert.AreEqual(calls, f.Client.Invocations.Count);
    }

    [TestMethod]
    public async Task LegitimatelyInheritedReadRetainsTheGrantingRolesPolicy()
    {
        using Fixture f = new(bookPolicy: "@item.title eq @claims.catalog");
        await f.Data(COLLECTION_QUERY, "inherited", catalog: "permitted");
        StringAssert.Contains(f.Queries.Single().Sql, "c.title = @");
        CollectionAssert.Contains(f.Queries.Single().Values, "permitted");
    }

    [TestMethod]
    public async Task TwoItemsAliasesProjectTheUnionAndKeepSeparateGraphQLResponseShapes()
    {
        using Fixture f = new(bookPolicy: "@item.title ne 'hidden'");
        JsonElement data = await f.Data("""
            {books{names:items{display:title} ...Page}}
            fragment Page on BookConnection { identifiers:items{... on Book { id }} }
            """);
        CollectionAssert.AreEquivalent(new[] { "title", "id" }, f.Queries.Single().Columns);
        var book = data.GetProperty("books");
        Assert.AreEqual("""{"display":"db.books-A"}""", JsonSerializer.Serialize(book.GetProperty("names")[0]));
        Assert.AreEqual("""{"id":"1"}""", JsonSerializer.Serialize(book.GetProperty("identifiers")[0]));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OutputPermissionsNullOnlyTheDeniedFieldsAtTheirAliasedPaths(bool collection)
    {
        using Fixture f = new(cache: true);
        const string fields = "__typename label:title hidden:omitted part:detail{kind hidden:title} parts:tags{kind hidden:title}";
        string document = collection ? "{result:books{entries:items{" + fields + "}}}" :
            "{result:book_by_pk(id:\"1\",_partitionKeyValue:\"A\"){" + fields + "}}";
        JsonElement Book(JsonElement data) => collection ? data.GetProperty("result").GetProperty("entries")[0] : data.GetProperty("result");

        JsonElement allowed = Book(await f.Data(document, "publisher"));
        Assert.AreEqual("sample", allowed.GetProperty("hidden").GetString());
        Assert.AreEqual("nested sample", allowed.GetProperty("part").GetProperty("hidden").GetString());
        Assert.AreEqual("nested sample", allowed.GetProperty("parts")[0].GetProperty("hidden").GetString());

        foreach (string role in new[] { "reader", "inherited" })
        {
            var (data, errors) = await f.Execute(document, role, variables: null, catalog: null);
            JsonElement book = Book(data);
            Assert.AreEqual("Book", book.GetProperty("__typename").GetString());
            Assert.AreEqual("db.books-A", book.GetProperty("label").GetString());
            Assert.AreEqual("facet", book.GetProperty("part").GetProperty("kind").GetString());
            Assert.AreEqual("facet", book.GetProperty("parts")[0].GetProperty("kind").GetString());
            JsonValueKind root = book.GetProperty("hidden").ValueKind;
            JsonValueKind nested = book.GetProperty("part").GetProperty("hidden").ValueKind;
            JsonValueKind element = book.GetProperty("parts")[0].GetProperty("hidden").ValueKind;
            Assert.AreEqual((JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null, 3), (root, nested, element, errors.Length));
            Assert.IsTrue(errors.All(e => e.Exception is DataApiBuilderException
            {
                StatusCode: HttpStatusCode.Forbidden,
                SubStatusCode: DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed
            }));
            Path rootPath = Path.Root.Append("result");
            Path bookPath = collection ? rootPath.Append("entries").Append(0) : rootPath;
            CollectionAssert.AreEquivalent(new[] { bookPath.Append("hidden"), bookPath.Append("part").Append("hidden"),
                bookPath.Append("parts").Append(0).Append("hidden") }, errors.Select(e => e.Path).ToArray());
        }

        Assert.AreEqual(1, f.Points + f.Queries.Count, "Output permissions must still be applied to a cached document.");
    }

    [DataTestMethod]
    [DataRow("orderBy:{title:ASC, restricted:DESC}", "anonymous")]
    [DataRow("orderBy:{title:ASC, omitted:DESC}", "reader")]
    [DataRow("orderBy:{unsupported:ASC}", "reader")]
    [DataRow("""filter:{restricted:{eq:"sample"}}""", "anonymous")]
    [DataRow("""filter:{omitted:{eq:"sample"}}""", "reader")]
    [DataRow("""filter:{or:[{detail:{restricted:{eq:"sample"}}}]}""", "anonymous")]
    [DataRow("""filter:{tags:{restricted:{eq:"sample"}}}""", "anonymous")]
    [DataRow("""filter:{gate:{kind:{eq:"sample"}}}""", "anonymous")]
    public async Task ForbiddenReadArgumentIsRejectedBeforeBackendAccess(string argument, string role)
    {
        using Fixture f = new(cache: true);
        await f.Denied("{books(" + argument + "){hasNextPage endCursor}}", role);
        Assert.AreEqual(0, f.Client.Invocations.Count);
    }

    [TestMethod]
    public async Task VariableReadArgumentsUseTheSameFieldPermissionsAsLiterals()
    {
        using Fixture f = new();
        const string query = """
            query($filter:BookFilterInput,$dir:OrderBy) {
                books(filter:$filter,orderBy:{title:ASC,restricted:$dir}){items{id}}
            }
            """;
        var variables = new Dictionary<string, object?> { ["filter"] = new { tags = new { restricted = new { eq = "sample" } } }, ["dir"] = "DESC" };
        await f.Denied(query, "anonymous", variables);
        Assert.AreEqual(0, f.Client.Invocations.Count);
        await f.Data(query, "reader", variables);
        StringAssert.Contains(f.Queries.Single().Sql, "EXISTS");
        StringAssert.Contains(f.Queries.Single().Sql, "restricted");
        StringAssert.Contains(f.Queries.Single().Sql, "ORDER BY c.title ASC, c.restricted DESC");
        variables["dir"] = null;
        int calls = f.Client.Invocations.Count;
        await f.Denied(query, "anonymous", variables);
        Assert.AreEqual(calls, f.Client.Invocations.Count, "A nested filter variable is checked independently of the sort.");
        variables["filter"] = null;
        await f.Data(query, "anonymous", variables);
        Assert.IsFalse(f.Queries.Last().Sql.Contains("restricted"));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExactKeyCacheDistinguishesItemIdAndPartitionAndHitsOnRepeat(bool filtered)
    {
        using Fixture f = new(cache: true);
        string query = filtered
            ? "query($id:ID!,$pk:String!){books(filter:{id:{eq:$id},shelf:{eq:$pk}}){items{id title}}}"
            : "query($id:ID!,$pk:String!){book_by_pk(id:$id,_partitionKeyValue:$pk){id title}}";
        foreach (var (id, partition) in new[] { ("1", "A"), ("1", "B"), ("2", "A") })
        {
            var args = new Dictionary<string, object?> { ["id"] = id, ["pk"] = partition };
            for (int i = 0; i < 2; i++)
            {
                JsonElement data = await f.Data(query, variables: args);
                JsonElement book = filtered ? data.GetProperty("books").GetProperty("items")[0] : data.GetProperty("book_by_pk");
                Assert.AreEqual(id, book.GetProperty("id").GetString());
                Assert.AreEqual("db.books-" + partition, book.GetProperty("title").GetString());
            }
        }

        Assert.AreEqual(3, f.Points);
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow(""",filter:{shelf:{eq:"A"}}""")]
    public async Task CacheSeparatesPageSizes(string filter)
    {
        using Fixture f = new(cache: true);
        foreach (int first in new[] { 1, 2, 1, 2 })
        {
            await f.Data($"{{books(first:{first}{filter}){{items{{id}}}}}}");
        }

        Assert.AreEqual(2, f.Queries.Count);
        CollectionAssert.AreEqual(new int?[] { 1, 2 }, f.Queries.Select(q => q.PageSize).ToArray());
    }

    [DataTestMethod]
    [DataRow(BY_KEY_QUERY)]
    [DataRow(COLLECTION_QUERY)]
    [DataRow("""{books(filter:{id:{eq:"1"},shelf:{eq:"A"}}){items{id title}}}""")]
    public async Task CacheSeparatesDataSourcesDatabasesAndContainers(string query)
    {
        using FusionCache shared = new(new FusionCacheOptions());
        foreach (var (source, db, container) in new[] {
            ("catalog", "db", "books"), ("second", "db", "books"),
            ("catalog", "db2", "books"), ("catalog", "db", "morebooks") })
        {
            using Fixture f = new(cache: true, sharedCache: shared, source: source, database: db, books: container);
            for (int i = 0; i < 2; i++)
            {
                JsonElement data = await f.Data(query);
                JsonElement book = query == BY_KEY_QUERY ? data.GetProperty("book_by_pk") : data.GetProperty("books").GetProperty("items")[0];
                Assert.AreEqual("1", book.GetProperty("id").GetString());
                Assert.AreEqual($"{db}.{container}-A", book.GetProperty("title").GetString());
            }

            Assert.AreEqual(1, f.Points + f.Queries.Count, "Each resource should be read once, not again on the identical repeat.");
        }
    }

    [TestMethod]
    public async Task ExistingBase64CursorResumesPolicyFilteredPage()
    {
        using Fixture f = new(bookPolicy: "@item.title ne @claims.catalog", cache: true);
        const string sdkToken = "sdk-next";
        const string existingCursor = "c2RrLW5leHQ=";
        f.Next = q => q.Continuation == null ? sdkToken : null;
        const string first = """{books(first:1,orderBy:{title:ASC},filter:{shelf:{eq:"A"}}){hasNextPage endCursor}}""";
        const string next = """query($c:String!){books(first:2,after:$c,orderBy:{title:ASC},filter:{shelf:{eq:"A"}}){items{id} endCursor}}""";
        JsonElement page = (await f.Data(first, catalog: "one")).GetProperty("books");
        Assert.IsTrue(page.GetProperty("hasNextPage").GetBoolean());
        Assert.AreEqual(existingCursor, page.GetProperty("endCursor").GetString());
        var args = new Dictionary<string, object?> { ["c"] = existingCursor };
        page = (await f.Data(next, variables: args, catalog: "one")).GetProperty("books");
        Assert.AreEqual("1", page.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.AreEqual(JsonValueKind.Null, page.GetProperty("endCursor").ValueKind);
        Assert.AreEqual(sdkToken, f.Queries.Last().Continuation);
        Assert.AreEqual(new PartitionKey("A"), f.Queries.Last().Partition);

        StringAssert.Contains(f.Queries.Last().Sql, "c.title !=");
        CollectionAssert.Contains(f.Queries.Last().Values, "one");
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow(""",filter:{shelf:{eq:"A"}}""")]
    public async Task CachedPagesSeparateContinuationAndProjectionAndAreReusedByAuthorizedReaders(string filter)
    {
        using Fixture f = new(cache: true);
        f.Next = q => q.Continuation == null ? "sdk-next" : null;
        string query = "query($after:String){books(after:$after,first:1" + filter + "){items{id} endCursor}}";
        var firstPage = new Dictionary<string, object?> { ["after"] = null };
        string cursor = (await f.Data(query, variables: firstPage)).GetProperty("books").GetProperty("endCursor").GetString()!;
        await f.Data(query, variables: firstPage);
        Assert.AreEqual(1, f.Queries.Count);
        var args = new Dictionary<string, object?> { ["after"] = cursor };
        for (int i = 0; i < 2; i++)
        {
            Assert.IsNull((await f.Data(query, variables: args)).GetProperty("books").GetProperty("endCursor").GetString());
        }

        Assert.AreEqual(2, f.Queries.Count);
        Assert.AreEqual("sdk-next", f.Queries.Last().Continuation);
        await f.Data(query.Replace("items{id}", "items{title}"), variables: args);
        Assert.AreEqual(3, f.Queries.Count);
        f.Subject = "another-reader";
        JsonElement reused = (await f.Data(query, "inherited", firstPage)).GetProperty("books");
        Assert.AreEqual("1", reused.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.AreEqual(cursor, reused.GetProperty("endCursor").GetString());
        Assert.AreEqual(3, f.Queries.Count, "An equivalent authorized reader should hit the first page.");
    }

    [DataTestMethod]
    [DataRow("orderBy:{title:ASC,omitted:DESC}", "reader")]
    [DataRow("orderBy:{title:ASC,restricted:DESC}", "anonymous")]
    [DataRow("""orderBy:{title:ASC},filter:{omitted:{eq:"sample"}}""", "reader")]
    [DataRow("""orderBy:{title:ASC},filter:{tags:{restricted:{eq:"sample"}}}""", "anonymous")]
    public async Task SubsequentPageRejectsUnauthorizedSortOrFilterBeforeCacheOrCosmos(string arguments, string role)
    {
        using FusionCache cache = new(new FusionCacheOptions { EnableSyncEventHandlersExecution = true });
        int lookups = 0;
        cache.Events.Memory.Hit += (_, _) => Interlocked.Increment(ref lookups);
        cache.Events.Memory.Miss += (_, _) => Interlocked.Increment(ref lookups);
        using Fixture f = new(cache: true, sharedCache: cache);
        f.Next = q => q.Continuation is null ? "sdk-next" : null;
        const string query = "query($after:String){books(after:$after,orderBy:{title:ASC}){items{id} endCursor}}";
        var args = new Dictionary<string, object?> { ["after"] = null };
        args["after"] = (await f.Data(query, role, args)).GetProperty("books").GetProperty("endCursor").GetString();
        await f.Data(query, role, args);
        Assert.AreEqual("sdk-next", f.Queries.Last().Continuation);
        int authorizedLookups = lookups;
        int clients = f.Client.Invocations.Count;
        Assert.IsTrue(authorizedLookups > 0);
        await f.Denied(query.Replace("orderBy:{title:ASC}", arguments), role, args);
        Assert.AreEqual(authorizedLookups, lookups);
        Assert.AreEqual(clients, f.Client.Invocations.Count);
    }

    [TestMethod]
    public async Task PolicyReadsBypassCacheLookupsAndWrites()
    {
        using FusionCache cache = new(new FusionCacheOptions { EnableSyncEventHandlersExecution = true });
        int cacheEvents = 0;
        cache.Events.Memory.Hit += (_, _) => Interlocked.Increment(ref cacheEvents);
        cache.Events.Memory.Miss += (_, _) => Interlocked.Increment(ref cacheEvents);
        cache.Events.Memory.Set += (_, _) => Interlocked.Increment(ref cacheEvents);
        using Fixture f = new(detailPolicy: "@item.kind eq 'visible'", cache: true, sharedCache: cache);
        for (int i = 0; i < 2; i++)
        {
            await f.Data(COLLECTION_QUERY);
            await f.Data(BY_KEY_QUERY);
        }

        Assert.AreEqual(4, f.Queries.Count);
        Assert.AreEqual(0, f.Points);
        Assert.AreEqual(0, cacheEvents);
    }

    private sealed record Query(string Container, PartitionKey? Partition, string Sql, string[] Columns, object[] Values, string? Continuation, int? PageSize);

    private static FeedResponse<JObject> Page(string? continuation, params JObject[] rows)
    {
        var page = new Mock<FeedResponse<JObject>>();
        page.SetupGet(x => x.Count).Returns(rows.Length);
        page.SetupGet(x => x.ContinuationToken).Returns(continuation);
        page.Setup(x => x.GetEnumerator()).Returns(() => rows.AsEnumerable().GetEnumerator());
        return page.Object;
    }

    // Generate the real schema and use DAB's resolver middleware. Only the Cosmos SDK is faked.
    private sealed class Fixture : IDisposable
    {
        internal Mock<CosmosClient> Client { get; } = new(MockBehavior.Strict);
        internal Mock<Container> Books { get; } = new(MockBehavior.Strict);
        internal JObject Written { get; } = BookDocument("1", "written");
        internal int Writes { get; private set; }
        internal List<Query> Queries { get; } = [];
        internal int Points { get; private set; }
        internal string Subject { get; set; } = "reader-one";
        internal Func<Query, string?> Next { get; set; } = _ => null;
        internal Func<Query, bool> HasItem { get; set; } = _ => true;
        private readonly IRequestExecutor _executor;
        private readonly FusionCache? _ownedCache;

        internal Fixture(string? bookPolicy = null, string? albumPolicy = null, string? detailPolicy = null, bool cache = false,
            FusionCache? sharedCache = null, string source = "catalog-source", string database = "db", string books = "books")
        {
            FusionCache cacheInstance = sharedCache ?? (_ownedCache = new(new FusionCacheOptions()));
            RuntimeConfigProvider provider = CreateConfigProvider(database, books, source, cache, bookPolicy, albumPolicy, detailPolicy);
            CosmosSqlMetadataProvider metadata = CreateMetadata(provider);
            var factory = Mock.Of<IMetadataProviderFactory>(m => m.GetMetadataProvider(source) == metadata);
            var auth = new AuthorizationResolver(provider, factory);
            CosmosClientProvider clients = CreateClients(metadata, source, database, books);
            clients.RuntimeConfigProvider = provider;
            GQLFilterParser parser = new(provider, factory);
            CosmosQueryEngine engine = new(clients, factory, auth, parser, provider,
                new DabCacheService(cacheInstance, null, new HttpContextAccessor()));
            CosmosMutationEngine mutations = new(clients, factory, auth, parser);
            _executor = new GraphQLSchemaCreator(provider, Mock.Of<IQueryEngineFactory>(m => m.GetQueryEngine(DatabaseType.CosmosDB_NoSQL) == engine),
                Mock.Of<IMutationEngineFactory>(m => m.GetMutationEngine(DatabaseType.CosmosDB_NoSQL) == mutations), factory, auth)
                .InitializeSchemaAndResolvers(SchemaBuilder.New()).Create().MakeExecutable();
        }

        private static RuntimeConfigProvider CreateConfigProvider(string database, string books, string source, bool cache,
            string? bookPolicy, string? albumPolicy, string? detailPolicy)
        {
            static Entity Model(string name, string plural, string source, string? policy)
            {
                var read = new EntityAction(EntityActionOperation.Read, new(Exclude: name == "Detail" ? ["omitted", "title"] : ["omitted"], Include: ["*"]), new(Database: policy));
                return new Entity(Source: new(source, EntitySourceType.Table, null, null), GraphQL: new(name, plural),
                    Rest: new(Enabled: false), Fields: null, Permissions: [
                        new("anonymous", [read, new(EntityActionOperation.Create, null, null), new(EntityActionOperation.Update, null, null),
                            new(EntityActionOperation.Delete, null, null)]),
                        new("authenticated", [read]), new("reader", [read]),
                        new("publisher", [read with { Fields = null }]),
                        new("write-only", [new(EntityActionOperation.Update, null, null)])],
                    Mappings: null, Relationships: null);
            }

            var config = new RuntimeConfig("", new(DatabaseType.CosmosDB_NoSQL, "", new() { ["database"] = database, ["schema"] = "catalog.gql" }),
                Entities: new(new Dictionary<string, Entity>
                {
                    ["Volume"] = Model("Book", "Books", $"{database}.{books}", bookPolicy),
                    ["Album"] = Model("Album", "Albums", $"{database}.albums", albumPolicy),
                    ["Facet"] = Model("Detail", "Details", "db.details", detailPolicy),
                    ["Gate"] = Model("Gate", "Gates", "db.gates", null)
                }),
                Runtime: new RuntimeOptions(null, null, null, null, Cache: new(Enabled: cache, TtlSeconds: 300)));
            RuntimeConfigProvider provider = TestHelper.GenerateInMemoryRuntimeConfigProvider(config);
            provider.GetConfig().UpdateDefaultDataSourceName(source);
            return provider;
        }

        private static CosmosSqlMetadataProvider CreateMetadata(RuntimeConfigProvider provider)
        {
            MockFileSystem fs = new();
            fs.AddFile("catalog.gql", new MockFileData("""
                type Book @model(name:"Volume") {
                    id: ID!, shelf: String, title: String, omitted: String,
                    restricted: String @authorize(roles:["reader"]), unsupported: String @authorize(policy:"unused"),
                    detail: Detail, tags: [Detail!]!, gate: Gate
                }
                type Album @model { id: ID!, title: String, shelf: String, label: Detail }
                type Detail @model(name:"Facet") { kind: String, title: String, restricted: String @authorize(roles:["reader"]) }
                type Gate @authorize(roles:["reader"]) { kind: String }
                """));
            return new CosmosSqlMetadataProvider(provider, new RuntimeConfigValidator(provider, fs, NullLogger<RuntimeConfigValidator>.Instance), fs);
        }

        private CosmosClientProvider CreateClients(CosmosSqlMetadataProvider metadata, string source, string database, string books)
        {
            var db = new Mock<Database>(MockBehavior.Strict);
            db.SetupGet(x => x.Id).Returns(database);
            Client.Setup(x => x.GetDatabase(database)).Returns(db.Object);
            foreach (string containerName in new[] { books, "albums" })
            {
                metadata.SetPartitionKeyPath(database, containerName, "/shelf");
                var container = containerName == books ? Books : new Mock<Container>(MockBehavior.Strict);
                container.SetupGet(c => c.Id).Returns(containerName);
                container.SetupGet(c => c.Database).Returns(db.Object);
                db.Setup(c => c.GetContainer(containerName)).Returns(container.Object);
                container.Setup(c => c.ReadItemAsync<JObject>(It.IsAny<string>(), It.IsAny<PartitionKey>(), null, It.IsAny<CancellationToken>()))
                    .Returns((string id, PartitionKey pk, ItemRequestOptions _, CancellationToken ct) =>
                    {
                        Points++;
                        JObject result = BookDocument(id, $"{database}.{containerName}" + (pk.Equals(new PartitionKey("A")) ? "-A" : "-B"));
                        return Task.FromResult(Mock.Of<ItemResponse<JObject>>(r => r.Resource == result));
                    });
                container.Setup(c => c.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), It.IsAny<string>(), It.IsAny<QueryRequestOptions>()))
                    .Returns((QueryDefinition sql, string? after, QueryRequestOptions options) => CreateQueryIterator(database, containerName, sql, after, options));
                if (containerName == books)
                {
                    ItemResponse<JObject> response = Mock.Of<ItemResponse<JObject>>(r => r.Resource == Written);
                    PartitionKey key = new("A");
                    container.Setup(c => c.CreateItemAsync(It.IsAny<JObject>(), null, null, It.IsAny<CancellationToken>()))
                        .Callback(() => Writes++).ReturnsAsync(response);
                    container.Setup(c => c.ReplaceItemAsync(It.IsAny<JObject>(), "1", key, It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
                        .Callback(() => Writes++).ReturnsAsync(response);
                    container.Setup(c => c.PatchItemAsync<JObject>("1", key, It.IsAny<IReadOnlyList<PatchOperation>>(), null, It.IsAny<CancellationToken>()))
                        .Callback(() => Writes++).ReturnsAsync(response);
                    container.Setup(c => c.DeleteItemAsync<JObject>("1", key, null, It.IsAny<CancellationToken>()))
                        .Callback(() => Writes++).ReturnsAsync(Mock.Of<ItemResponse<JObject>>());
                }
            }

            RuntimeConfigProvider unloadedConfig = new(new FileSystemRuntimeConfigLoader(new MockFileSystem()));
            CosmosClientProvider clients = new(unloadedConfig);
            clients.Clients.Add(source, Client.Object);
            return clients;
        }

        private FeedIterator<JObject> CreateQueryIterator(string database, string containerName, QueryDefinition sql, string? after, QueryRequestOptions options)
        {
            string[] cols = sql.QueryText.Split(" FROM c")[0].Replace("SELECT ", "").Split(", ").Select(c => c.Replace("c.", "")).ToArray();
            Query q = new(containerName, options.PartitionKey, sql.QueryText, cols, sql.GetQueryParameters().Select(p => p.Value).ToArray(), after, options.MaxItemCount);
            Queries.Add(q);
            JObject item = new(BookDocument("1", $"{database}.{containerName}-A").Properties().Where(p => cols.Contains(p.Name)));
            JObject[] rows = HasItem(q) ? [item] : [];

            var iterator = new Mock<FeedIterator<JObject>>();
            iterator.SetupSequence(x => x.HasMoreResults).Returns(true).Returns(false);
            iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Page(Next(q), rows));
            return iterator.Object;
        }

        private static JObject BookDocument(string id, string title)
        {
            JObject detail = new() { ["kind"] = "facet", ["title"] = "nested sample" };
            return new JObject
            {
                ["id"] = id,
                ["title"] = title,
                ["omitted"] = "sample",
                ["detail"] = detail,
                ["tags"] = new JArray(detail),
                ["_rid"] = "book-1",
                ["_etag"] = "v1"
            };
        }

        internal async Task<(JsonElement Data, IError[] Errors)> Execute(string doc, string role, Dictionary<string, object?>? variables, string? catalog)
        {
            ClaimsIdentity id = new("test", ClaimTypes.Name, AuthenticationOptions.ROLE_CLAIM_TYPE);
            id.AddClaim(new Claim("sub", Subject));
            id.AddClaim(new Claim(AuthenticationOptions.ROLE_CLAIM_TYPE, role));
            if (catalog != null)
            {
                id.AddClaim(new Claim("catalog", catalog));
            }

            var http = new DefaultHttpContext { User = new ClaimsPrincipal(id) };
            http.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = role;
            var req = OperationRequestBuilder.New().SetDocument(doc).SetGlobalState(nameof(HttpContext), http).SetGlobalState(nameof(ClaimsPrincipal), http.User)
                .SetGlobalState(AuthorizationResolver.CLIENT_ROLE_HEADER, http.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]);
            if (variables != null)
            {
                req.SetVariableValues(variables);
            }

            await using var outcome = await _executor.ExecuteAsync(req.Build());
            var result = outcome.ExpectOperationResult();
            using var json = JsonDocument.Parse(result.ToJson());
            return (json.RootElement.TryGetProperty("data", out var data) ? data.Clone() : default, result.Errors.ToArray());
        }

        internal async Task<JsonElement> Data(string doc, string role = "reader", Dictionary<string, object?>? variables = null, string? catalog = null)
        {
            var (data, errors) = await Execute(doc, role, variables, catalog);
            Assert.AreEqual(0, errors.Length, string.Join(" | ", errors.Select(e => e.Exception?.ToString() ?? e.Message)));
            return data;
        }

        internal async Task Denied(string doc, string role, Dictionary<string, object?>? variables = null)
        {
            var (_, errors) = await Execute(doc, role, variables, catalog: null);
            Assert.IsTrue(errors.Any(e => e.Exception is DataApiBuilderException error && error.StatusCode == HttpStatusCode.Forbidden),
                string.Join(" | ", errors.Select(e => e.Exception?.ToString() ?? e.Message)));
        }

        internal async Task Withheld(string doc, string role, string? catalog = null)
        {
            var (data, errors) = await Execute(doc, role, null, catalog);
            Assert.AreEqual(JsonValueKind.Null, data.GetProperty("result").ValueKind);
            Assert.IsTrue(errors.Single().Exception is DataApiBuilderException { StatusCode: HttpStatusCode.Forbidden } error
                && error.Message.Contains("was successful"), string.Join(" | ", errors.Select(e => e.Exception?.ToString() ?? e.Message)));
        }

        public void Dispose() => _ownedCache?.Dispose();
    }
}
