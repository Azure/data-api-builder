// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using Azure.DataApiBuilder.Service.Services;
using HotChocolate;
using Microsoft.VisualStudio.TestTools.UnitTesting;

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

        private static string Suffix(params object[] segments)
        {
            MethodInfo method = typeof(ExecutionHelper).GetMethod(
                "GetRelationshipPathSuffix",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Path path = Path.FromList(segments);
            return (string)method.Invoke(null, new object[] { path })!;
        }
    }
}
