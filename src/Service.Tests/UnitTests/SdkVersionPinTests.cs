// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class SdkVersionPinTests
    {
        // Self-contained publish output bundles the .NET runtime that ships with the SDK, so the
        // SDK pin sets the oldest runtime a release can carry. SDK 10.0.405 ships runtime 10.0.16.
        // Raise this floor when a newer servicing release must be included in published builds.
        private static readonly Version _minimumSdkVersion = new(10, 0, 405);

        [TestMethod]
        public void SdkPinIncludesRequiredRuntimeServicing()
        {
            DirectoryInfo directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            {
                directory = directory.Parent;
            }

            Assert.IsNotNull(directory, "global.json was not found above the test output directory.");

            using JsonDocument globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "global.json")));
            Version pinnedVersion = Version.Parse(globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString());

            Assert.IsTrue(
                pinnedVersion >= _minimumSdkVersion,
                $"global.json pins SDK {pinnedVersion}; published builds require {_minimumSdkVersion} or later.");
        }
    }
}
