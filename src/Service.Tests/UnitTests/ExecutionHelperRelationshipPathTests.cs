// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Service.Services;
using HotChocolate;
using HotChocolate.Execution.Processing;
using HotChocolate.Resolvers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class ExecutionHelperRelationshipPathTests
    {
        [TestMethod]
        public void RelationshipPathSuffix_ByPkRoot_DistinguishesSiblingListFields()
        {
            string logs = Suffix("work_order_by_pk", "logs", "items");
            string children = Suffix("work_order_by_pk", "children", "items");
            string specs = Suffix("work_order_by_pk", "children", "items", 0, "specs");

            Assert.AreEqual("logs::items", logs);
            Assert.AreEqual("children::items", children);
            Assert.AreEqual("specs", specs);
            Assert.AreNotEqual(logs, children);
        }

        [TestMethod]
        public void RelationshipPathSuffix_ByPkRoot_IncludesRelationshipBelowRoot()
        {
            Assert.AreEqual(string.Empty, Suffix("work_order_by_pk"));
            Assert.AreEqual("logs", Suffix("work_order_by_pk", "logs"));
            Assert.AreEqual("children", Suffix("work_order_by_pk", "children"));
        }

        [TestMethod]
        public void RelationshipPathSuffix_IndexedPath_KeepsRelationshipPathBelowIndexer()
        {
            Assert.AreEqual("items", Suffix("books", "items"));
            Assert.AreEqual("rel1", Suffix("entity", "items", 0, "rel1"));
            Assert.AreEqual("rel1::nested", Suffix("entity", "items", 0, "rel1", "nested"));
        }

        [TestMethod]
        public void ByPkRoot_SiblingListMetadata_ResolvesNestedConnectionInBothSelectionOrders()
        {
            foreach (bool logsFirst in new[] { true, false })
            {
                PaginationMetadata rootMetadata = PaginationMetadata.MakeEmptyPaginationMetadata();
                PaginationMetadata logsConnection = PaginationMetadata.MakeEmptyPaginationMetadata();
                PaginationMetadata childrenConnection = PaginationMetadata.MakeEmptyPaginationMetadata();
                PaginationMetadata logsMetadata = PaginationMetadata.MakeEmptyPaginationMetadata();
                logsMetadata.Subqueries["items"] = PaginationMetadata.MakeEmptyPaginationMetadata();
                PaginationMetadata childrenMetadata = PaginationMetadata.MakeEmptyPaginationMetadata();
                childrenMetadata.Subqueries["items"] = PaginationMetadata.MakeEmptyPaginationMetadata();
                PaginationMetadata specsMetadata = PaginationMetadata.MakeEmptyPaginationMetadata();
                specsMetadata.Subqueries["items"] = PaginationMetadata.MakeEmptyPaginationMetadata();
                childrenMetadata.Subqueries["specs"] = specsMetadata;
                rootMetadata.Subqueries["logs"] = logsConnection;
                rootMetadata.Subqueries["children"] = childrenConnection;

                Dictionary<string, object?> contextData = new();
                Path rootPath = P("work_order_by_pk");
                StoreMetadata(rootPath, rootMetadata, contextData);
                Assert.AreSame(rootMetadata, ResolveObjectMetadata(rootPath, contextData));

                void SelectLogs()
                {
                    Path connectionPath = P("work_order_by_pk", "logs");
                    Assert.AreSame(rootMetadata, ResolveObjectMetadata(connectionPath, contextData));
                    StoreMetadata(connectionPath, logsConnection, contextData);
                    Assert.AreSame(logsConnection, ResolveListMetadata(P("work_order_by_pk", "logs", "items"), contextData));
                    StoreMetadata(P("work_order_by_pk", "logs", "items"), logsMetadata, contextData);
                }

                void SelectChildren()
                {
                    Path connectionPath = P("work_order_by_pk", "children");
                    Assert.AreSame(rootMetadata, ResolveObjectMetadata(connectionPath, contextData));
                    StoreMetadata(connectionPath, childrenConnection, contextData);
                    Assert.AreSame(childrenConnection, ResolveListMetadata(P("work_order_by_pk", "children", "items"), contextData));
                    StoreMetadata(P("work_order_by_pk", "children", "items"), childrenMetadata, contextData);
                }

                if (logsFirst)
                {
                    SelectLogs();
                    SelectChildren();
                }
                else
                {
                    SelectChildren();
                    SelectLogs();
                }

                // The nested connection on a child item must resolve the children.items metadata,
                // never the metadata of the sibling selected before or after it.
                Path specsObjectPath = P("work_order_by_pk", "children", "items", 0, "specs");
                IMetadata resolved = ResolveObjectMetadata(specsObjectPath, contextData);
                Assert.AreSame(childrenMetadata, resolved, $"logsFirst={logsFirst}");
                PaginationMetadata resolvedPagination = (PaginationMetadata)resolved;
                Assert.IsTrue(resolvedPagination.Subqueries.TryGetValue("specs", out PaginationMetadata? specsConnection), $"logsFirst={logsFirst}");
                Assert.IsNotNull(specsConnection, $"logsFirst={logsFirst}");

                // Resolving the nested specs connection and its items field stays consistent.
                StoreMetadata(specsObjectPath, specsConnection!, contextData);
                Assert.AreSame(specsConnection, ResolveListMetadata(P("work_order_by_pk", "children", "items", 0, "specs", "items"), contextData), $"logsFirst={logsFirst}");

                // Both sibling list metadata entries remain distinct and populated.
                Assert.AreSame(logsMetadata, ResolveObjectMetadata(P("work_order_by_pk", "logs", "items", 0, "child"), contextData), $"logsFirst={logsFirst}");
                Assert.AreSame(childrenMetadata, ResolveObjectMetadata(P("work_order_by_pk", "children", "items", 0, "child"), contextData), $"logsFirst={logsFirst}");
            }
        }

        private static Path P(params object[] segments) => Path.FromList(segments);

        private static void StoreMetadata(Path path, IMetadata metadata, IDictionary<string, object?> contextData)
        {
            Mock<IResolverContext> context = new();
            context.SetupGet(x => x.Path).Returns(path);
            context.SetupGet(x => x.ContextData).Returns(contextData);
            Invoke("SetNewMetadataChildren", context.Object, metadata);
        }

        private static IMetadata ResolveObjectMetadata(Path path, IDictionary<string, object?> contextData)
        {
            Mock<IResolverContext> context = new();
            context.SetupGet(x => x.Path).Returns(path);
            context.SetupGet(x => x.ContextData).Returns(contextData);
            return (IMetadata)Invoke("GetMetadataObjectField", context.Object)!;
        }

        private static IMetadata ResolveListMetadata(Path path, IDictionary<string, object?> contextData)
        {
            // GetMetadata checks context.Selection.ResponseName for the "items" list field.
            // Selection is sealed, so build an uninitialized instance and set its response name.
            Selection selection = (Selection)RuntimeHelpers.GetUninitializedObject(typeof(Selection));
            typeof(Selection)
                .GetField("<ResponseName>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(selection, "items");
            Mock<IResolverContext> context = new();
            context.SetupGet(x => x.Path).Returns(path);
            context.SetupGet(x => x.ContextData).Returns(contextData);
            context.SetupGet(x => x.Selection).Returns(selection);
            return (IMetadata)Invoke("GetMetadata", context.Object)!;
        }

        private static object? Invoke(string methodName, params object?[] args)
        {
            MethodInfo method = typeof(ExecutionHelper).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!;
            return method.Invoke(null, args);
        }

        private static string Suffix(params object[] segments)
        {
            return (string)Invoke("GetRelationshipPathSuffix", Path.FromList(segments))!;
        }
    }
}
