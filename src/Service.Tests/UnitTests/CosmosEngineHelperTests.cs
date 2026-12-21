// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Mutations;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass, TestCategory(TestCategory.COSMOSDBNOSQL)]
    public class CosmosEngineHelperTests
    {
        /// <summary>
        /// Verifies GraphQL update and patch authorize as update while create retains its operation.
        /// </summary>
        [DataTestMethod]
        [DataRow(EntityActionOperation.UpdateGraphQL, EntityActionOperation.Update, DisplayName = "UpdateGraphQL delegates as Update")]
        [DataRow(EntityActionOperation.Patch, EntityActionOperation.Update, DisplayName = "Patch delegates as Update")]
        [DataRow(EntityActionOperation.Create, EntityActionOperation.Create, DisplayName = "Create delegates unchanged")]
        public void AuthorizeMutation_DelegatesColumnAuthorization(
            EntityActionOperation operation,
            EntityActionOperation delegatedOperation)
        {
            Mock<IAuthorizationResolver> authorization = new();
            authorization.Setup(x => x.AreColumnsAllowedForOperation(
                "Book", It.IsAny<string>(), delegatedOperation, It.IsAny<IEnumerable<string>>())).Returns(true);
            CosmosMutationEngine engine = new(null!, null!, authorization.Object, null!);
            IDictionary<string, object?> parameters = new Dictionary<string, object?>
            {
                ["item"] = new List<ObjectFieldNode> { new("title", "DAB") }
            };

            engine.AuthorizeMutation(CreateContext(), parameters, "Book", operation);

            authorization.Verify(x => x.AreColumnsAllowedForOperation(
                "Book", It.IsAny<string>(), delegatedOperation, It.Is<IEnumerable<string>>(c => c.Contains("title"))), Times.Once);
        }

        [TestMethod]
        public void AuthorizeMutation_DeleteDoesNotPerformColumnAuthorization()
        {
            Mock<IAuthorizationResolver> authorization = new();
            authorization.Setup(x => x.AreRoleAndOperationDefinedForEntity(
                "Book", AuthorizationResolver.ROLE_ANONYMOUS, EntityActionOperation.Delete)).Returns(true);
            CosmosMutationEngine engine = new(null!, null!, authorization.Object, null!);

            engine.AuthorizeMutation(CreateContext(), new Dictionary<string, object?> { ["id"] = "1" }, "Book", EntityActionOperation.Delete);

            authorization.Verify(x => x.AreColumnsAllowedForOperation(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EntityActionOperation>(), It.IsAny<IEnumerable<string>>()), Times.Never);
        }

        [DataTestMethod]
        [DataRow(EntityActionOperation.Create, EntityActionOperation.Create)]
        [DataRow(EntityActionOperation.UpdateGraphQL, EntityActionOperation.Update)]
        [DataRow(EntityActionOperation.Patch, EntityActionOperation.Update)]
        [DataRow(EntityActionOperation.Delete, EntityActionOperation.Delete)]
        public void AuthorizeMutation_RejectsUnsupportedPolicyBeforeWriting(EntityActionOperation mutation, EntityActionOperation grant)
        {
            Mock<IAuthorizationResolver> authorization = new(MockBehavior.Strict);
            authorization.Setup(x => x.GetDBPolicyForRequest("Book", AuthorizationResolver.ROLE_ANONYMOUS, grant))
                .Returns("@item.shelf eq 'A'");
            CosmosMutationEngine engine = new(null!, null!, authorization.Object, null!);

            DataApiBuilderException ex = Assert.ThrowsException<DataApiBuilderException>(() =>
                engine.AuthorizeMutation(CreateContext(), new Dictionary<string, object?>(), "Book", mutation));
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ConfigValidationError, ex.SubStatusCode);
        }

        [TestMethod]
        public void AuthorizeMutation_DeniedColumnsThrow()
        {
            Mock<IAuthorizationResolver> authorization = new();
            authorization.Setup(x => x.AreColumnsAllowedForOperation(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<EntityActionOperation>(), It.IsAny<IEnumerable<string>>())).Returns(false);
            CosmosMutationEngine engine = new(null!, null!, authorization.Object, null!);

            Assert.ThrowsException<DataApiBuilderException>(() => engine.AuthorizeMutation(
                CreateContext(),
                new Dictionary<string, object?> { ["item"] = new List<ObjectFieldNode> { new("title", "DAB") } },
                "Book",
                EntityActionOperation.Create));
        }

        [TestMethod]
        public void AuthorizeMutation_UnsupportedOperationThrows()
        {
            CosmosMutationEngine engine = new(null!, null!, new Mock<IAuthorizationResolver>().Object, null!);

            Assert.ThrowsException<DataApiBuilderException>(() => engine.AuthorizeMutation(
                CreateContext(),
                new Dictionary<string, object?>
                {
                    [MutationBuilder.ITEM_INPUT_ARGUMENT_NAME] = new List<ObjectFieldNode>()
                },
                "Book",
                EntityActionOperation.Read));
        }

        /// <summary>
        /// Verifies variable objects omit null properties, recursively preserve nested values, and pass primitive input through unchanged.
        /// </summary>
        [TestMethod]
        public void ParseVariableInputItem_MapsNonNullProperties()
        {
            object? result = InvokeMutation("ParseVariableInputItem", new Dictionary<string, object?>
            {
                ["title"] = "DAB",
                ["ignored"] = null,
                ["nested"] = new Dictionary<string, object?> { ["id"] = 7 }
            });

            JObject parsed = (JObject)result!;
            Assert.AreEqual("DAB", parsed["title"]!.Value<string>());
            Assert.IsNull(parsed["ignored"]);
            Assert.AreEqual(7, parsed["nested"]!["id"]!.Value<int>());
            Assert.AreEqual("value", InvokeMutation("ParseVariableInputItem", "value"));
        }

        /// <summary>
        /// Verifies inline GraphQL fields, field lists, value arrays, nested objects, and primitives convert to their corresponding JSON tokens.
        /// </summary>
        [TestMethod]
        public void ParseInlineInputItem_HandlesObjectListArrayAndPrimitiveValues()
        {
            JObject node = (JObject)InvokeMutation("ParseInlineInputItem", new ObjectFieldNode("title", "DAB"))!;
            JObject list = (JObject)InvokeMutation("ParseInlineInputItem", new List<ObjectFieldNode>
            {
                new("title", "DAB"),
                new("count", 7)
            })!;
            Mock<IValueNode> nestedElement = new();
            nestedElement.SetupGet(x => x.Kind).Returns(SyntaxKind.ObjectValue);
            nestedElement.SetupGet(x => x.Value).Returns(new List<ObjectFieldNode> { new("id", 2) });
            JArray array = (JArray)InvokeMutation("ParseInlineInputItem", new List<IValueNode>
            {
                new StringValueNode("one"),
                nestedElement.Object
            })!;

            Assert.AreEqual("DAB", node["title"]!.Value<string>());
            Assert.AreEqual("DAB", list["title"]!.Value<string>());
            Assert.AreEqual(7, list["count"]!.Value<int>());
            Assert.AreEqual("one", array[0]!.Value<string>());
            Assert.AreEqual(2, array[1]!["id"]!.Value<int>());
            Assert.AreEqual(9, InvokeMutation("ParseInlineInputItem", 9));
        }

        [TestMethod]
        public void ParseInlineInputItem_HandlesNestedObjectValue()
        {
            Mock<IValueNode> nested = new();
            nested.SetupGet(x => x.Kind).Returns(SyntaxKind.ObjectValue);
            nested.SetupGet(x => x.Value).Returns(new List<ObjectFieldNode> { new("id", 7) });
            JObject result = (JObject)InvokeMutation(
                "ParseInlineInputItem",
                new List<ObjectFieldNode> { new("nested", nested.Object) })!;

            Assert.AreEqual(7, result["nested"]!["id"]!.Value<int>());

            JObject directResult = (JObject)InvokeMutation(
                "ParseInlineInputItem",
                new ObjectFieldNode("nested", nested.Object))!;
            Assert.AreEqual(7, directResult["nested"]!["id"]!.Value<int>());
        }

        [TestMethod]
        public void GeneratePatchOperations_CreatesLeafAndArrayOperations()
        {
            JObject input = JObject.Parse(@"{ ""name"": ""DAB"", ""nested"": { ""id"": 7 }, ""tags"": [""a""] }");
            List<Microsoft.Azure.Cosmos.PatchOperation> operations = new();

            InvokeMutation("GeneratePatchOperations", input, string.Empty, operations);

            Assert.AreEqual(3, operations.Count);
            CollectionAssert.AreEquivalent(new[] { "/name", "/nested/id", "/tags" }, operations.Select(o => o.Path).ToArray());
        }

        [DataTestMethod]
        [DataRow(null, null)]
        [DataRow("continuation", "Y29udGludWF0aW9u")]
        public void Base64Helpers_RoundTrip(string? plain, string? encoded)
        {
            Assert.AreEqual(encoded, InvokeQuery("Base64Encode", plain));
            Assert.AreEqual(plain, InvokeQuery("Base64Decode", encoded));
        }

        /// <summary>
        /// Verifies REST and stored-procedure execution entry points remain unsupported by the Cosmos mutation and query engines.
        /// </summary>
        [TestMethod]
        public async Task UnsupportedCosmosEngineEntryPointsThrow()
        {
            CosmosMutationEngine mutation = new(null!, null!, new Mock<IAuthorizationResolver>().Object, null!);
            CosmosQueryEngine query = (CosmosQueryEngine)RuntimeHelpers.GetUninitializedObject(typeof(CosmosQueryEngine));

            await Assert.ThrowsExceptionAsync<NotImplementedException>(() => mutation.ExecuteAsync((RestRequestContext)null!));
            await Assert.ThrowsExceptionAsync<NotImplementedException>(() => mutation.ExecuteAsync((StoredProcedureRequestContext)null!, string.Empty));
            await Assert.ThrowsExceptionAsync<NotImplementedException>(() => query.ExecuteAsync((FindRequestContext)null!));
            await Assert.ThrowsExceptionAsync<NotImplementedException>(() => query.ExecuteAsync((StoredProcedureRequestContext)null!, string.Empty));
        }

        [TestMethod]
        public async Task ExecuteMutation_NullArgumentsAndMissingClientThrow()
        {
            CosmosClientProvider clientProvider = CreateClientProvider(new Dictionary<string, CosmosClient?>
            {
                ["cosmos"] = null
            });
            CosmosMutationEngine engine = new(clientProvider, null!, Mock.Of<IAuthorizationResolver>(), null!);
            CosmosOperationMetadata operation = new("db", "container", EntityActionOperation.Create);

            await Assert.ThrowsExceptionAsync<ArgumentNullException>(() =>
                InvokeMutationAsync(engine, null!, operation, "cosmos"));
            DataApiBuilderException exception = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(() =>
                InvokeMutationAsync(engine, new Dictionary<string, object?>(), operation, "cosmos"));
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DatabaseOperationFailed, exception.SubStatusCode);
        }

        /// <summary>
        /// Verifies delete, update, and patch handlers each require identifiers and their operation-specific input.
        /// </summary>
        [TestMethod]
        public async Task MutationHandlers_ValidateRequiredArguments()
        {
            Container container = Mock.Of<Container>();

            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandleDeleteAsync",
                new Dictionary<string, object?>(),
                container);
            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandleDeleteAsync",
                new Dictionary<string, object?> { [QueryBuilder.ID_FIELD_NAME] = "1" },
                container);
            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandleUpdateAsync",
                new Dictionary<string, object?>(),
                container);
            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandleUpdateAsync",
                new Dictionary<string, object?> { [QueryBuilder.ID_FIELD_NAME] = "1" },
                container);
            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandlePatchAsync",
                new Dictionary<string, object?>(),
                container);
            await AssertPrivateThrowsAsync<InvalidDataException>(
                "HandlePatchAsync",
                new Dictionary<string, object?> { [QueryBuilder.ID_FIELD_NAME] = "1" },
                container);
        }

        [DataTestMethod]
        [DataRow("HandleCreateAsync", false, DisplayName = "Create rejects null item input")]
        [DataRow("HandleUpdateAsync", true, DisplayName = "Update rejects null item input after accepting keys")]
        [DataRow("HandlePatchAsync", true, DisplayName = "Patch rejects null item input after accepting keys")]
        public async Task MutationHandlers_InvalidInputThrows(string methodName, bool requiresKeys)
        {
            Dictionary<string, object?> arguments = new()
            {
                [MutationBuilder.ITEM_INPUT_ARGUMENT_NAME] = null
            };
            if (requiresKeys)
            {
                arguments[QueryBuilder.ID_FIELD_NAME] = "1";
                arguments[QueryBuilder.PARTITION_KEY_FIELD_NAME] = "tenant";
            }

            await AssertPrivateThrowsAsync<InvalidDataException>(methodName, arguments, Mock.Of<Container>());
        }

        /// <summary>
        /// Verifies create and update handlers accept variable-object input and route it to the corresponding Cosmos operation.
        /// </summary>
        [DataTestMethod]
        [DataRow("HandleCreateAsync", false, DisplayName = "Create accepts variable-object input")]
        [DataRow("HandleUpdateAsync", true, DisplayName = "Update accepts variable-object input with keys")]
        public async Task MutationHandlers_AcceptVariableInput(string methodName, bool requiresKeys)
        {
            Dictionary<string, object?> arguments = new()
            {
                [MutationBuilder.ITEM_INPUT_ARGUMENT_NAME] = new Dictionary<string, object?> { ["title"] = "DAB" }
            };
            if (requiresKeys)
            {
                arguments[QueryBuilder.ID_FIELD_NAME] = "1";
                arguments[QueryBuilder.PARTITION_KEY_FIELD_NAME] = "tenant";
            }

            Mock<ItemResponse<JObject>> response = new();
            response.SetupGet(x => x.Resource).Returns(JObject.Parse(@"{ ""title"": ""DAB"" }"));
            Mock<Container> container = new();
            container.Setup(x => x.CreateItemAsync(
                    It.IsAny<JObject>(),
                    It.IsAny<PartitionKey?>(),
                    It.IsAny<ItemRequestOptions>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);
            container.Setup(x => x.ReplaceItemAsync(
                    It.IsAny<JObject>(),
                    It.IsAny<string>(),
                    It.IsAny<PartitionKey>(),
                    It.IsAny<ItemRequestOptions>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);

            await InvokePrivateMutationAsync(methodName, arguments, container.Object);
        }

        [DataTestMethod]
        [DataRow(1)]
        [DataRow(10)]
        public async Task HandlePatchAsync_VariableInputWithinLimitReturnsResource(int count)
        {
            Dictionary<string, object?> arguments = CreatePatchArguments(count);
            JObject resource = JObject.Parse(@"{ ""id"": ""1"" } ");
            Mock<ItemResponse<JObject>> response = new();
            response.SetupGet(x => x.Resource).Returns(resource);
            Mock<Container> container = new();
            container.Setup(x => x.PatchItemAsync<JObject>(
                    "1",
                    It.IsAny<PartitionKey>(),
                    It.IsAny<IReadOnlyList<PatchOperation>>(),
                    It.IsAny<PatchItemRequestOptions>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);

            JObject result = (JObject)(await InvokePrivateMutationAsync("HandlePatchAsync", arguments, container.Object))!;

            Assert.AreSame(resource, result);
            container.Verify(x => x.PatchItemAsync<JObject>("1", new PartitionKey("tenant"),
                It.Is<IReadOnlyList<PatchOperation>>(ops => ops.Count == count), null, It.IsAny<CancellationToken>()), Times.Once);
            container.Verify(x => x.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
        }

        [DataTestMethod]
        [DataRow(11, 2)]
        [DataRow(20, 2)]
        [DataRow(21, 3)]
        public async Task HandlePatchAsync_TransactionalBatchReturnsOnlyTheFinalVersion(int count, int chunks)
        {
            JObject final = new() { ["id"] = "1", ["_etag"] = "final" };
            Mock<TransactionalBatchResponse> response = new();
            response.SetupGet(x => x.IsSuccessStatusCode).Returns(true);
            response.Setup(x => x.GetOperationResultAtIndex<JObject>(chunks - 1))
                .Returns(Mock.Of<TransactionalBatchOperationResult<JObject>>(r => r.Resource == final));
            Mock<TransactionalBatch> batch = new();
            List<string> paths = new();
            batch.Setup(x => x.PatchItem("1", It.Is<IReadOnlyList<PatchOperation>>(ops => ops.Count <= 10), null))
                .Callback<string, IReadOnlyList<PatchOperation>, TransactionalBatchPatchItemRequestOptions>(
                    (_, ops, _) => paths.AddRange(ops.Select(op => op.Path))).Returns(batch.Object);
            batch.Setup(x => x.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response.Object);
            Mock<Container> container = new();
            container.Setup(x => x.CreateTransactionalBatch(It.IsAny<PartitionKey>())).Returns(batch.Object);

            object? result = await InvokePrivateMutationAsync("HandlePatchAsync", CreatePatchArguments(count), container.Object);

            Assert.AreSame(final, result);
            CollectionAssert.AreEqual(Enumerable.Range(1, count).Select(i => $"/property{i}").ToArray(), paths);
            batch.Verify(x => x.PatchItem("1", It.IsAny<IReadOnlyList<PatchOperation>>(), null), Times.Exactly(chunks));
            batch.Verify(x => x.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task HandlePatchAsync_FailedTransactionalBatchThrows()
        {
            Dictionary<string, object?> arguments = CreatePatchArguments(11);
            Mock<TransactionalBatchResponse> response = new();
            response.SetupGet(x => x.IsSuccessStatusCode).Returns(false);
            Mock<TransactionalBatch> batch = new();
            batch.Setup(x => x.PatchItem(It.IsAny<string>(), It.IsAny<IReadOnlyList<PatchOperation>>(), It.IsAny<TransactionalBatchPatchItemRequestOptions>()))
                .Returns(batch.Object);
            batch.Setup(x => x.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response.Object);
            Mock<Container> container = new();
            container.Setup(x => x.CreateTransactionalBatch(It.IsAny<PartitionKey>())).Returns(batch.Object);

            DataApiBuilderException error = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(async () =>
                await InvokePrivateMutationAsync("HandlePatchAsync", arguments, container.Object));
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DatabaseOperationFailed, error.SubStatusCode);
            batch.Verify(x => x.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Once);
            response.Verify(x => x.GetOperationResultAtIndex<JObject>(It.IsAny<int>()), Times.Never);
        }

        private static IMiddlewareContext CreateContext()
        {
            Mock<IMiddlewareContext> context = new();
            context.SetupGet(x => x.ContextData).Returns(new Dictionary<string, object?>
            {
                [AuthorizationResolver.CLIENT_ROLE_HEADER] = new StringValues(AuthorizationResolver.ROLE_ANONYMOUS)
            });
            return context.Object;
        }

        private static object? InvokeMutation(string methodName, params object?[] args)
        {
            MethodInfo method = typeof(CosmosMutationEngine).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!;
            return method.Invoke(null, args);
        }

        private static object? InvokeQuery(string methodName, params object?[] args)
        {
            MethodInfo method = typeof(CosmosQueryEngine).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!;
            return method.Invoke(null, args);
        }

        private static CosmosClientProvider CreateClientProvider(Dictionary<string, CosmosClient?> clients)
        {
            CosmosClientProvider provider =
                (CosmosClientProvider)RuntimeHelpers.GetUninitializedObject(typeof(CosmosClientProvider));
            typeof(CosmosClientProvider).GetField("<Clients>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(provider, clients);
            return provider;
        }

        private static async Task InvokeMutationAsync(
            CosmosMutationEngine engine,
            IDictionary<string, object?> arguments,
            CosmosOperationMetadata operation,
            string dataSourceName)
        {
            MethodInfo method = typeof(CosmosMutationEngine).GetMethod(
                "ExecuteAsync",
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[]
                {
                    typeof(IMiddlewareContext),
                    typeof(IDictionary<string, object?>),
                    typeof(CosmosOperationMetadata),
                    typeof(string)
                },
                modifiers: null)!;
            Task task = (Task)method.Invoke(engine, new object?[]
            {
                CreateContext(), arguments, operation, dataSourceName
            })!;
            await task;
        }

        private static async Task AssertPrivateThrowsAsync<TException>(
            string methodName,
            IDictionary<string, object?> arguments,
            Container container)
            where TException : Exception
        {
            MethodInfo method = typeof(CosmosMutationEngine).GetMethod(
                methodName,
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Task task = (Task)method.Invoke(null, new object[] { arguments, container })!;
            await Assert.ThrowsExceptionAsync<TException>(() => task);
        }

        private static Dictionary<string, object?> CreatePatchArguments(int propertyCount)
        {
            Dictionary<string, object?> item = Enumerable.Range(1, propertyCount)
                .ToDictionary(index => $"property{index}", index => (object?)index);
            return new Dictionary<string, object?>
            {
                [QueryBuilder.ID_FIELD_NAME] = "1",
                [QueryBuilder.PARTITION_KEY_FIELD_NAME] = "tenant",
                [MutationBuilder.ITEM_INPUT_ARGUMENT_NAME] = item
            };
        }

        private static async Task<object?> InvokePrivateMutationAsync(
            string methodName,
            IDictionary<string, object?> arguments,
            Container container)
        {
            MethodInfo method = typeof(CosmosMutationEngine).GetMethod(
                methodName,
                BindingFlags.Static | BindingFlags.NonPublic)!;
            dynamic task = method.Invoke(null, new object[] { arguments, container })!;
            return await task;
        }
    }
}
