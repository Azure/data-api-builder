// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Services;
using HotChocolate.Language;
using HotChocolate.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class GraphQLSubscriptionEventTests
    {
        [TestMethod]
        public async Task PublisherDoesNotThrowWhenRecordSerializationFails()
        {
            Mock<ITopicEventSender> sender = new();
            GraphQLSubscriptionEventPublisher publisher = new(
                sender.Object,
                Mock.Of<ITopicEventReceiver>(),
                NullLogger<GraphQLSubscriptionEventPublisher>.Instance);
            Dictionary<string, object?> record = new();
            record["self"] = record;

            await publisher.PublishAsync("Actor", GraphQLSubscriptionEvent.Created, "anonymous", record);

            Assert.AreEqual(0, sender.Invocations.Count);
        }

        [TestMethod]
        public async Task PublisherDoesNotThrowWhenEnvelopeSerializationFails()
        {
            Mock<ITopicEventSender> sender = new();
            GraphQLSubscriptionEventPublisher publisher = new(
                sender.Object,
                Mock.Of<ITopicEventReceiver>(),
                NullLogger<GraphQLSubscriptionEventPublisher>.Instance);
            JsonDocument document = JsonDocument.Parse("{}");
            JsonElement record = document.RootElement;
            document.Dispose();

            await publisher.PublishAsync("Actor", GraphQLSubscriptionEvent.Created, "anonymous", record);

            Assert.AreEqual(0, sender.Invocations.Count);
        }

        [TestMethod]
        public void CompoundMutationResultPublishesEachRootMutationResult()
        {
            using JsonDocument document = JsonDocument.Parse(@"[{ ""id"": 1 }, { ""id"": 2 }]");

            JsonElement[] records = SqlMutationEngine.GetSubscriptionRecordsFromGraphQLResult(document.RootElement).ToArray();

            Assert.AreEqual(2, records.Length);
            Assert.AreEqual(1, records[0].GetProperty("id").GetInt32());
            Assert.AreEqual(2, records[1].GetProperty("id").GetInt32());
        }

        [TestMethod]
        public void MultipleCreateConnectionPublishesEachCreatedRecord()
        {
            using JsonDocument document = JsonDocument.Parse(@"{ ""items"": [{ ""id"": 1 }, { ""id"": 2 }] }");

            JsonElement[] records = SqlMutationEngine.GetSubscriptionRecordsFromGraphQLResult(document.RootElement).ToArray();

            Assert.AreEqual(2, records.Length);
            Assert.AreEqual(1, records[0].GetProperty("id").GetInt32());
            Assert.AreEqual(2, records[1].GetProperty("id").GetInt32());
        }

        [TestMethod]
        public void SingleMutationResultPublishesSingleRecord()
        {
            using JsonDocument document = JsonDocument.Parse(@"{ ""id"": 1 }");

            JsonElement[] records = SqlMutationEngine.GetSubscriptionRecordsFromGraphQLResult(document.RootElement).ToArray();

            Assert.AreEqual(1, records.Length);
            Assert.AreEqual(1, records[0].GetProperty("id").GetInt32());
        }

        [TestMethod]
        public void GraphQLDeletePayloadContainsOnlyPrimaryKeyValues()
        {
            Dictionary<string, object?> parameters = new()
            {
                ["Id"] = 1,
                ["filter"] = new List<IValueNode> { new StringValueNode("ignored") }
            };
            SourceDefinition sourceDefinition = new()
            {
                PrimaryKey = new List<string> { "id" }
            };
            Mock<ISqlMetadataProvider> metadataProvider = new();
            metadataProvider.Setup(provider => provider.GetSourceDefinition("Actor")).Returns(sourceDefinition);
            string? exposedColumnName = "Id";
            metadataProvider
                .Setup(provider => provider.TryGetExposedColumnName("Actor", "id", out exposedColumnName))
                .Returns(true);

            IReadOnlyDictionary<string, object?> record = SqlMutationEngine.GetGraphQLDeleteSubscriptionRecord("Actor", parameters, metadataProvider.Object);

            Assert.AreEqual(1, record["Id"]);
            Assert.IsFalse(record.ContainsKey("filter"));
        }
    }
}

#nullable restore
