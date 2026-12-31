// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using System.Runtime.CompilerServices;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass, TestCategory(TestCategory.COSMOSDBNOSQL)]
    public class CosmosQueryStructureHelperTests
    {
        [TestMethod]
        public void GetTableAlias_IncrementsCounter()
        {
            CosmosQueryStructure structure = CreateStructure();

            Assert.AreEqual("table0", structure.GetTableAlias());
            Assert.AreEqual("table1", structure.GetTableAlias());
        }

        private static CosmosQueryStructure CreateStructure()
        {
            CosmosQueryStructure structure =
                (CosmosQueryStructure)RuntimeHelpers.GetUninitializedObject(typeof(CosmosQueryStructure));
            structure.TableCounter = new IncrementingInteger();
            typeof(CosmosQueryStructure).GetField("_containerAlias", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(structure, CosmosQueryStructure.COSMOSDB_CONTAINER_DEFAULT_ALIAS);
            return structure;
        }
    }
}
