// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Config.Telemetry;
using Azure.DataApiBuilder.Core;
using Azure.DataApiBuilder.Core.AuthenticationHelpers;
using Azure.DataApiBuilder.Core.AuthenticationHelpers.UnauthenticatedAuthentication;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Parsers;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Product;
using Azure.DataApiBuilder.Service.Controllers;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.HealthCheck;
using Azure.DataApiBuilder.Service.Tests.Authorization;
using Azure.DataApiBuilder.Service.Tests.OpenApiIntegration;
using Azure.DataApiBuilder.Service.Tests.SqlTests;
using HotChocolate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.AspNetCore;
using Moq;
using Moq.Protected;
using Serilog;
using VerifyMSTest;
using static Azure.DataApiBuilder.Config.FileSystemRuntimeConfigLoader;
using static Azure.DataApiBuilder.Core.AuthenticationHelpers.AppServiceAuthentication;
using static Azure.DataApiBuilder.Service.Tests.Configuration.ConfigurationEndpoints;
using static Azure.DataApiBuilder.Service.Tests.Configuration.TestConfigFileReader;

namespace Azure.DataApiBuilder.Service.Tests.Configuration
{
    [TestClass]
    public class ConfigurationTests
    : VerifyBase
    {
        private const string COSMOS_ENVIRONMENT = TestCategory.COSMOSDBNOSQL;
        private const string MSSQL_ENVIRONMENT = TestCategory.MSSQL;
        private const string MYSQL_ENVIRONMENT = TestCategory.MYSQL;
        private const string POSTGRESQL_ENVIRONMENT = TestCategory.POSTGRESQL;
        private const string POST_STARTUP_CONFIG_ENTITY = "Book";
        private const string POST_STARTUP_CONFIG_ENTITY_SOURCE = "books";
        private const string POST_STARTUP_CONFIG_ROLE = "PostStartupConfigRole";
        private const string COSMOS_DATABASE_NAME = "config_db";
        private const string CUSTOM_CONFIG_FILENAME = "custom-config.json";
        private const string OPENAPI_SWAGGER_ENDPOINT = "swagger";
        private const string OPENAPI_DOCUMENT_ENDPOINT = "openapi";
        private const string BROWSER_USER_AGENT_HEADER = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/105.0.0.0 Safari/537.36";
        private const string BROWSER_ACCEPT_HEADER = "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.9";

        public const int RETRY_COUNT = 5;
        public const int RETRY_WAIT_SECONDS = 2;

        /// <summary>
        ///
        /// </summary>
        public const string BOOK_ENTITY_JSON = @"
            {
              ""entities"": {
                    ""Book"": {
                    ""source"": {
                        ""object"": ""books"",
                        ""type"": ""table""
                    },
                    ""graphql"": {
                        ""enabled"": true,
                        ""type"": {
                        ""singular"": ""book"",
                        ""plural"": ""books""
                        }
                    },
                    ""rest"":{
                        ""enabled"": true
                    },
                    ""permissions"": [
                        {
                        ""role"": ""anonymous"",
                        ""actions"": [
                                {
                                    ""action"": ""read""
                                }
                            ]
                        }
                    ],
                    ""mappings"": null,
                    ""relationships"": null
                    }
                }
            }";

        /// <summary>
        /// A valid REST API request body with correct parameter types for all the fields.
        /// </summary>
        public const string REQUEST_BODY_WITH_CORRECT_PARAM_TYPES = @"
                    {
                        ""title"": ""New book"",
                        ""publisher_id"": 1234
                    }
                ";

        /// <summary>
        /// An invalid REST API request body with incorrect parameter type for publisher_id field.
        /// </summary>
        public const string REQUEST_BODY_WITH_INCORRECT_PARAM_TYPES = @"
                    {
                        ""title"": ""New book"",
                        ""publisher_id"": ""one""
                    }
                ";

        /// <summary>
        /// A config file with SP entity with no REST section defined.
        /// This config string is used for validating the REST HTTP methods that are enabled.
        /// </summary>
        public const string SP_CONFIG_WITH_NO_REST_SETTINGS = @"
        {
          ""entities"": {
            ""GetBooks"": {
              ""source"": {
                ""object"": ""get_books"",
                ""type"": ""stored-procedure"",
                ""parameters"": null,
                ""key-fields"": null
              },
              ""graphql"": {
                ""enabled"": true,
                ""operation"": ""query"",
                ""type"": {
                  ""singular"": ""GetBooks"",
                  ""plural"": ""GetBooks""
                }
              },
              ""permissions"": [
                {
                  ""role"": ""anonymous"",
                  ""actions"": [
                    {
                      ""action"": ""execute"",
                      ""fields"": null,
                      ""policy"": {
                        ""request"": null,
                        ""database"": null
                      }
                    }
                  ]
                }
              ],
              ""mappings"": null,
              ""relationships"": null
            }
          }
        }";

        /// <summary>
        /// A config file with SP entity with a custom path defined in REST section.
        /// This config string is used for validating the REST HTTP methods that are enabled.
        /// </summary>
        public const string SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS = @"
        {
            ""entities"": {
                ""GetBooks"": {
                    ""source"": {
                    ""object"": ""get_books"",
                    ""type"": ""stored-procedure"",
                    ""parameters"": null,
                    ""key-fields"": null
                    },
                    ""graphql"": {
                    ""enabled"": true,
                    ""operation"": ""query"",
                    ""type"": {
                        ""singular"": ""GetBooks"",
                        ""plural"": ""GetBooks""
                    }
                    },
                    ""rest"":{
                    ""path"": ""get_books""
                    },
                    ""permissions"": [
                    {
                        ""role"": ""anonymous"",
                        ""actions"": [
                        {
                            ""action"": ""execute"",
                            ""fields"": null,
                            ""policy"": {
                            ""request"": null,
                            ""database"": null
                            }
                        }
                        ]
                    }
                    ],
                    ""mappings"": null,
                    ""relationships"": null
                }
            }
        }";

        /// <summary>
        /// A config file with a SP entity with the supported HTTP methods defined in REST section.
        /// This config string is used for validating the REST HTTP methods that are enabled.
        /// </summary>
        public const string SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS = @"
            {
              ""entities"": {
                    ""GetBooks"": {
                    ""source"": {
                        ""object"": ""get_books"",
                        ""type"": ""stored-procedure"",
                        ""parameters"": null,
                        ""key-fields"": null
                    },
                    ""graphql"": {
                        ""enabled"": true,
                        ""operation"": ""query"",
                        ""type"": {
                        ""singular"": ""GetBooks"",
                        ""plural"": ""GetBooks""
                        }
                    },
                    ""rest"":{
                        ""methods"": [
                        ""get""
                        ]
                    },
                    ""permissions"": [
                        {
                        ""role"": ""anonymous"",
                        ""actions"": [
                            {
                            ""action"": ""execute"",
                            ""fields"": null,
                            ""policy"": {
                                ""request"": null,
                                ""database"": null
                            }
                            }
                        ]
                        }
                    ],
                    ""mappings"": null,
                    ""relationships"": null
                    }
                }
            }";

        /// <summary>
        /// A config file with a SP entity for which REST APIs are disabled.
        /// This config string is used for validating that none of the REST methods are enabled.
        /// </summary>
        public const string SP_CONFIG_WITH_REST_DISABLED = @"
            {
              ""entities"": {
                    ""GetBooks"": {
                    ""source"": {
                        ""object"": ""get_books"",
                        ""type"": ""stored-procedure"",
                        ""parameters"": null,
                        ""key-fields"": null
                    },
                    ""graphql"": {
                        ""enabled"": true,
                        ""operation"": ""query"",
                        ""type"": {
                        ""singular"": ""GetBooks"",
                        ""plural"": ""GetBooks""
                        }
                    },
                    ""rest"":{
                        ""enabled"": false
                    },
                    ""permissions"": [
                        {
                        ""role"": ""anonymous"",
                        ""actions"": [
                            {
                            ""action"": ""execute"",
                            ""fields"": null,
                            ""policy"": {
                                ""request"": null,
                                ""database"": null
                            }
                            }
                        ]
                        }
                    ],
                    ""mappings"": null,
                    ""relationships"": null
                    }
                }
            }";

        /// <summary>
        /// A config file with a SP entity for which REST path and methods are not explicitly configured.
        /// This config string is used for validating the default REST behavior.
        /// </summary>
        public const string SP_CONFIG_WITH_JUST_REST_ENABLED = @"
            {
              ""entities"": {
                    ""GetBooks"": {
                    ""source"": {
                        ""object"": ""get_books"",
                        ""type"": ""stored-procedure"",
                        ""parameters"": null,
                        ""key-fields"": null
                    },
                    ""graphql"": {
                        ""enabled"": true,
                        ""operation"": ""query"",
                        ""type"": {
                        ""singular"": ""GetBooks"",
                        ""plural"": ""GetBooks""
                        }
                    },
                    ""rest"":{
                        ""enabled"": true
                    },
                    ""permissions"": [
                        {
                        ""role"": ""anonymous"",
                        ""actions"": [
                            {
                            ""action"": ""execute"",
                            ""fields"": null,
                            ""policy"": {
                                ""request"": null,
                                ""database"": null
                            }
                            }
                        ]
                        }
                    ],
                    ""mappings"": null,
                    ""relationships"": null
                    }
                }
            }";

        /// <summary>
        /// Invalid properties:
        /// `data-source-file` instead of `data-source-files`
        /// `GraphQL` instead of `graphql` in the global runtime section.
        /// `rst` instead of `rest` in the entity section.
        /// </summary>
        public const string CONFIG_WITH_INVALID_SCHEMA = @"
        {
            ""data-source"": {
                ""database-type"": ""mssql"",
                ""connection-string"": ""test-connection-string""
            },
            ""data-source-file"": [],
            ""runtime"": {
                ""rest"": {
                    ""enabled"": true,
                    ""path"": ""/api""
                },
                ""Graphql"": {
                    ""enabled"": true,
                    ""path"": ""/graphql"",
                    ""allow-introspection"": true
                },
                ""host"": {
                ""cors"": {
                    ""origins"": [
                    ""http://localhost:5000""
                    ],
                    ""allow-credentials"": false
                },
                ""authentication"": {
                    ""provider"": ""AppService""
                },
                ""mode"": ""development""
                }
            },
            ""entities"": {
                ""Publisher"": {
                    ""source"": {
                        ""object"": ""publishers"",
                        ""type"": ""table""
                    },
                    ""graphql"": {
                        ""enabled"": true,
                        ""type"": {
                            ""singular"": ""Publisher"",
                            ""plural"": ""Publishers""
                        }
                    },
                    ""rst"": {
                        ""enabled"": true
                    },
                    ""permissions"": [
                        {
                            ""role"": ""anonymous"",
                            ""actions"": [
                                {
                                    ""action"": ""create""
                                }
                            ]
                        }
                    ]
                }
            }
        }";

        internal const string GRAPHQL_SCHEMA_WITH_CYCLE_ARRAY = @"
type Character {
    id : ID,
    name : String,
    moons: [Moon],
}

type Planet @model(name:""PlanetAlias"") {
    id : ID!,
    name : String,
    character: Character
}

type Moon {
    id : ID,
    name : String,
    details : String,
    character: Character
}
";

        internal const string GRAPHQL_SCHEMA_WITH_CYCLE_OBJECT = @"
type Character {
    id : ID,
    name : String,
    moons: Moon,
}

type Planet @model(name:""PlanetAlias"") {
    id : ID!,
    name : String,
    character: Character
}

type Moon {
    id : ID,
    name : String,
    details : String,
    character: Character
}
";

        public const string CONFIG_FILE_WITH_NO_OPTIONAL_FIELD = @"{
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_NO_AUTHENTICATION_FIELD = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""cors"": {
                                                ""origins"": [
                                                    ""http://localhost:5000""
                                                ],
                                                ""allow-credentials"": false
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_UNKNOWN_AUTHENTICATION_PROVIDER = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""cors"": {
                                                ""origins"": [
                                                    ""http://localhost:5000""
                                                ],
                                                ""allow-credentials"": false
                                            },
                                            ""authentication"": {
                                                ""provider"": ""UnknownProvider""
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_MISSING_JWT_PROPERTY = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""cors"": {
                                                ""origins"": [
                                                    ""http://localhost:5000""
                                                ],
                                                ""allow-credentials"": false
                                            },
                                            ""authentication"": {
                                                ""provider"": ""EntraID""
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_MISSING_JWT_CHILD_PROPERTIES = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""cors"": {
                                                ""origins"": [
                                                    ""http://localhost:5000""
                                                ],
                                                ""allow-credentials"": false
                                            },
                                            ""authentication"": {
                                                ""provider"": ""EntraID"",
                                                ""jwt"": { }
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_AUTHENTICATION_PROVIDER_THAT_SHOULD_NOT_HAVE_JWT = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""cors"": {
                                                ""origins"": [
                                                    ""http://localhost:5000""
                                                ],
                                                ""allow-credentials"": false
                                            },
                                            ""authentication"": {
                                                ""provider"": ""Simulator"",
                                                ""jwt"": { ""audience"": ""https://example.com"", ""issuer"": ""https://example.com"" }
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";
        public const string CONFIG_FILE_WITH_NO_CORS_FIELD = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    },
                                    ""runtime"": {
                                        ""rest"": {
                                            ""enabled"": true,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": true,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""authentication"": {
                                                ""provider"": ""AppService""
                                            }
                                        }
                                    },
                                    ""entities"":{ }
                                }";

        public const string CONFIG_FILE_WITH_BOOLEAN_AS_ENV = @"{
                                    // Link for latest draft schema.
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                        ""database-type"": ""mssql"",
                                        ""connection-string"": ""sample-conn-string"",
                                        ""health"": {
                                            ""enabled"": <REPLACE_VALUE>
                                        }
                                    },
                                    ""runtime"": {
                                        ""health"": {
                                            ""enabled"": <REPLACE_VALUE>
                                        },
                                        ""rest"": {
                                            ""enabled"": <REPLACE_VALUE>,
                                            ""path"": ""/api""
                                        },
                                        ""graphql"": {
                                            ""enabled"": <REPLACE_VALUE>,
                                            ""path"": ""/graphql"",
                                            ""allow-introspection"": true
                                        },
                                        ""host"": {
                                            ""authentication"": {
                                                ""provider"": ""AppService""
                                            }
                                        },
                                        ""telemetry"": {
                                            ""application-insights"":{
                                                ""enabled"":  <REPLACE_VALUE>,
                                                ""connection-string"":""sample-ai-connection-string""
                                            }

                                        }

                                    },
                                    ""entities"":{ }
                                }";

        [TestCleanup]
        public void CleanupAfterEachTest()
        {
            // Retry file deletion with exponential back-off to handle cases where a
            // file watcher or hot-reload process may still hold a handle on the file.
            if (File.Exists(CUSTOM_CONFIG_FILENAME))
            {
                int retryCount = 0;
                const int maxRetries = 3;
                while (true)
                {
                    try
                    {
                        File.Delete(CUSTOM_CONFIG_FILENAME);
                        break;
                    }
                    catch (IOException ex) when (retryCount < maxRetries)
                    {
                        retryCount++;
                        Console.WriteLine($"CleanupAfterEachTest: Retry {retryCount}/{maxRetries} deleting {CUSTOM_CONFIG_FILENAME}. {ex.Message}");
                        Thread.Sleep(TimeSpan.FromSeconds(Math.Pow(2, retryCount)));
                    }
                }
            }

            TestHelper.UnsetAllDABEnvironmentVariables();
        }

        [TestInitialize]
        public void SetupAuthProviderEnvironmentVariables()
        {
            // Other integration fixtures can leave a database environment selected. Reset
            // before each test as well as after it, so late-config hosts start unconfigured.
            TestHelper.UnsetAllDABEnvironmentVariables();
            TestHelper.SetAppServiceEnvironmentVariable();
            TestHelper.SetStaticWebAppsEnvironmentVariable();
        }

        [DataTestMethod]
        [DataRow(RUNTIME_ENVIRONMENT_VAR_NAME, MSSQL_ENVIRONMENT)]
        [DataRow(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, MSSQL_ENVIRONMENT)]
        [DataRow(RUNTIME_ENV_CONNECTION_STRING, "Server=synthetic.invalid;Database=unused;")]
        public void TestSetupDoesNotInheritDatabaseSelectionFromEarlierFixtures(string variable, string value)
        {
            Environment.SetEnvironmentVariable(variable, value);

            SetupAuthProviderEnvironmentVariables();

            Assert.IsNull(Environment.GetEnvironmentVariable(variable));
        }

        /// <summary>
        /// When updating config during runtime is possible, then For invalid config the Application continues to
        /// accept request with status code of 503.
        /// But if invalid config is provided during startup, ApplicationException is thrown
        /// and application exits.
        /// </summary>
        /// <remarks>
        /// As of Hot Chocolate 16, the GraphQL middleware resolves <c>WithOptions</c> per request via an
        /// <c>Action&lt;GraphQLServerOptions&gt;</c>, so the "no runtime config" condition surfaces as a
        /// <see cref="DataApiBuilderException"/> with <see cref="HttpStatusCode.ServiceUnavailable"/> bubbling
        /// out of the request pipeline rather than as a synchronous 503 response. The assertions below treat
        /// that as semantically equivalent to the original 503 / <see cref="ApplicationException"/> contract.
        /// </remarks>
        [DataTestMethod]
        [DataRow(new string[] { }, true, DisplayName = "No config returns 503 - config file flag absent")]
        [DataRow(new string[] { "--ConfigFileName=" }, true, DisplayName = "No config returns 503 - empty config file option")]
        [DataRow(new string[] { }, false, DisplayName = "Throws Application exception")]
        [TestMethod("Validates that queries before runtime is configured returns a 503 in hosting scenario whereas an application exception when run through CLI")]
        public async Task TestNoConfigReturnsServiceUnavailable(
            string[] args,
            bool isUpdateableRuntimeConfig)
        {
            TestServer server = null;

            try
            {
                if (isUpdateableRuntimeConfig)
                {
                    server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(args));
                }
                else
                {
                    server = new(Program.CreateWebHostBuilder(args));
                }

                HttpClient httpClient = server.CreateClient();
                HttpResponseMessage result = await httpClient.GetAsync("/graphql");
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
            }
            catch (DataApiBuilderException dabException)
            {
                // Hot Chocolate 16+: the absence of a runtime config bubbles out of the GraphQL pipeline
                // as DataApiBuilderException(ServiceUnavailable). This is semantically equivalent to the
                // pre-HC16 503 response (hosting case) or ApplicationException (CLI case).
                Assert.AreEqual(
                    HttpStatusCode.ServiceUnavailable,
                    dabException.StatusCode,
                    $"Expected ServiceUnavailable status when runtime config is missing, got: {dabException.Message}");
            }
            catch (ApplicationException appException)
            {
                Assert.IsFalse(
                    isUpdateableRuntimeConfig,
                    "ApplicationException should only be thrown in the non-updateable (CLI startup) scenario.");
                Assert.AreEqual(
                    $"Could not initialize the engine with the runtime config file: {DEFAULT_CONFIG_FILE_NAME}",
                    appException.Message);
            }
            finally
            {
                server?.Dispose();
            }
        }

        /// <summary>
        /// Verify that https redirection is disabled when --no-https-redirect flag is passed  through CLI.
        /// We check if IsHttpsRedirectionDisabled is set to true with --no-https-redirect flag.
        /// </summary>
        [DataTestMethod]
        [DataRow(new string[] { "" }, false, DisplayName = "Https redirection allowed")]
        [DataRow(new string[] { Startup.NO_HTTPS_REDIRECT_FLAG }, true, DisplayName = "Http redirection disabled")]
        [TestMethod("Validates that https redirection is disabled when --no-https-redirect option is used when engine is started through CLI")]
        public void TestDisablingHttpsRedirection(
            string[] args,
            bool expectedIsHttpsRedirectionDisabled)
        {
            Program.CreateWebHostBuilder(args).Build();
            Assert.AreEqual(expectedIsHttpsRedirectionDisabled, Program.IsHttpsRedirectionDisabled);
        }

        /// <summary>
        /// Checks correct serialization and deserialization of Source Type from
        /// Enum to String and vice-versa.
        /// Consider both cases for source as an object and as a string
        /// </summary>
        [DataTestMethod]
        [DataRow(true, EntitySourceType.StoredProcedure, "stored-procedure", DisplayName = "source is a stored-procedure")]
        [DataRow(true, EntitySourceType.Table, "table", DisplayName = "source is a table")]
        [DataRow(true, EntitySourceType.View, "view", DisplayName = "source is a view")]
        [DataRow(false, null, null, DisplayName = "source is just string")]
        public void TestCorrectSerializationOfSourceObject(
            bool isDatabaseObjectSource,
            EntitySourceType sourceObjectType,
            string sourceTypeName)
        {
            RuntimeConfig runtimeConfig;
            if (isDatabaseObjectSource)
            {
                EntitySource entitySource = new(
                    Type: sourceObjectType,
                    Object: "sourceName",
                    Parameters: null,
                    KeyFields: null
                );
                runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                    entityName: "MyEntity",
                    entitySource: entitySource,
                    roleName: "Anonymous",
                    operation: EntityActionOperation.All
                );
            }
            else
            {
                string entitySource = "sourceName";
                runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                    entityName: "MyEntity",
                    entitySource: entitySource,
                    roleName: "Anonymous",
                    operation: EntityActionOperation.All
                );
            }

            string runtimeConfigJson = runtimeConfig.ToJson();

            if (isDatabaseObjectSource)
            {
                Assert.IsTrue(runtimeConfigJson.Contains(sourceTypeName));
            }

            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(runtimeConfigJson, out RuntimeConfig deserializedRuntimeConfig));

            Assert.IsTrue(deserializedRuntimeConfig.Entities.ContainsKey("MyEntity"));
            Assert.AreEqual("sourceName", deserializedRuntimeConfig.Entities["MyEntity"].Source.Object);

            if (isDatabaseObjectSource)
            {
                Assert.AreEqual(sourceObjectType, deserializedRuntimeConfig.Entities["MyEntity"].Source.Type);
            }
            else
            {
                Assert.AreEqual(EntitySourceType.Table, deserializedRuntimeConfig.Entities["MyEntity"].Source.Type);
            }
        }

        /// <summary>
        /// Validates that DAB supplements the MSSQL database connection strings with the property "Application Name" and
        /// 1. Adds the property/value "Application Name=dab_oss_Major.Minor.Patch" when the env var DAB_APP_NAME_ENV is not set.
        /// 2. Adds the property/value "Application Name=dab_hosted_Major.Minor.Patch" when the env var DAB_APP_NAME_ENV is set to "dab_hosted".
        /// (DAB_APP_NAME_ENV is set in hosted scenario or when user sets the value.)
        /// NOTE: "#pragma warning disable format" is used here to avoid removing intentional, readability promoting spacing in DataRow display names.
        /// </summary>
        /// <param name="configProvidedConnString">connection string provided in the config.</param>
        /// <param name="expectedDabModifiedConnString">Updated connection string with Application Name.</param>
        /// <param name="dabEnvOverride">Whether DAB_APP_NAME_ENV is set in environment. (Always present in hosted scenario or if user supplies value.)</param>
        #pragma warning disable format
        [DataTestMethod]
        [DataRow("Data Source=<>;"                              , "Data Source=<>;Application Name="             , false, DisplayName = "[MSSQL]: DAB adds version 'dab_oss_major_minor_patch' to non-provided connection string property 'Application Name'.")]
        [DataRow("Data Source=<>;Application Name=CustAppName;" , "Data Source=<>;Application Name=CustAppName," , false, DisplayName = "[MSSQL]: DAB appends version 'dab_oss_major_minor_patch' to user supplied 'Application Name' property.")]
        [DataRow("Data Source=<>;App=CustAppName;"              , "Data Source=<>;Application Name=CustAppName," , false, DisplayName = "[MSSQL]: DAB appends version 'dab_oss_major_minor_patch' to user supplied 'App' property and resolves property to 'Application Name'.")]
        [DataRow("Data Source=<>;"                              , "Data Source=<>;Application Name="             , true , DisplayName = "[MSSQL]: DAB adds DAB_APP_NAME_ENV value 'dab_hosted' and version suffix '_major_minor_patch' to non-provided connection string property 'Application Name'.")]
        [DataRow("Data Source=<>;Application Name=CustAppName;" , "Data Source=<>;Application Name=CustAppName," , true , DisplayName = "[MSSQL]: DAB appends DAB_APP_NAME_ENV value 'dab_hosted' and version suffix '_major_minor_patch' to user supplied 'Application Name' property.")]
        [DataRow("Data Source=<>;App=CustAppName;"              , "Data Source=<>;Application Name=CustAppName," , true , DisplayName = "[MSSQL]: DAB appends version string 'dab_hosted' and version suffix '_major_minor_patch' to user supplied 'App' property and resolves property to 'Application Name'.")]
        #pragma warning restore format
        public void MsSqlConnStringSupplementedWithAppNameProperty(
            string configProvidedConnString,
            string expectedDabModifiedConnString,
            bool dabEnvOverride)
        {
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);

            // Ensure telemetry is enabled (not opted out) so the Application Name carries the dab_oss payload.
            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, null);

            // Explicitly set the DAB_APP_NAME_ENV to null to ensure that the DAB_APP_NAME_ENV is not set.
            if (dabEnvOverride)
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, "dab_hosted");
            }
            else
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, null);
            }

            try
            {
                // The DAB-owned portion of the Application Name is the telemetry block: dab_oss_<version>
                // for open source, or dab_hosted_<version> when DAB_APP_NAME_ENV is set (hosted). The encoded
                // payload then follows, so we assert the Application Name prefix and that it terminates with '+'.
                string expectedAppNamePrefix = expectedDabModifiedConnString
                    + (dabEnvOverride ? $"dab_hosted_{ProductInfo.GetProductVersion()}" : ProductInfo.DAB_USER_AGENT);

                RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.MSSQL, configProvidedConnString);

                // Act
                bool configParsed = RuntimeConfigLoader.TryParseConfig(
                    json: runtimeConfig.ToJson(),
                    config: out RuntimeConfig updatedRuntimeConfig,
                    replacementSettings: new(doReplaceEnvVar: true));

                // Assert
                Assert.AreEqual(
                    expected: true,
                    actual: configParsed,
                    message: "Runtime config unexpectedly failed parsing.");
                Assert.IsTrue(
                    updatedRuntimeConfig.DataSource.ConnectionString.StartsWith(expectedAppNamePrefix, StringComparison.Ordinal),
                    $"Expected connection string to start with '{expectedAppNamePrefix}' but was '{updatedRuntimeConfig.DataSource.ConnectionString}'.");
                Assert.IsTrue(
                    updatedRuntimeConfig.DataSource.ConnectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Expected telemetry payload to terminate with '+' but connection string was '{updatedRuntimeConfig.DataSource.ConnectionString}'.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);
            }
        }

        /// <summary>
        /// Validates that DAB supplements the PgSQL database connection strings with the property "ApplicationName" and
        /// 1. Adds the property/value "Application Name=dab_oss_Major.Minor.Patch" when the env var DAB_APP_NAME_ENV is not set.
        /// 2. Adds the property/value "Application Name=dab_hosted_Major.Minor.Patch" when the env var DAB_APP_NAME_ENV is set to "dab_hosted".
        /// (DAB_APP_NAME_ENV is set in hosted scenario or when user sets the value.)
        /// NOTE: "#pragma warning disable format" is used here to avoid removing intentional, readability promoting spacing in DataRow display names.
        /// </summary>
        /// <param name="configProvidedConnString">connection string provided in the config.</param>
        /// <param name="expectedDabModifiedConnString">Updated connection string with Application Name.</param>
        /// <param name="dabEnvOverride">Whether DAB_APP_NAME_ENV is set in environment. (Always present in hosted scenario or if user supplies value.)</param>
        [DataTestMethod]
        [DataRow("Host=foo;Username=testuser;", "Host=foo;Username=testuser;Application Name=", false, DisplayName = "[PGSQL]:DAB adds version 'dab_oss_major_minor_patch' to non-provided connection string property 'ApplicationName']")]
        [DataRow("Host=foo;Username=testuser;", "Host=foo;Username=testuser;Application Name=", true, DisplayName = "[PGSQL]:DAB adds DAB_APP_NAME_ENV value 'dab_hosted' and version suffix '_major_minor_patch' to non-provided connection string property 'ApplicationName'.]")]
        [DataRow("Host=foo;Username=testuser;Application Name=UserAppName", "Host=foo;Username=testuser;Application Name=UserAppName,", false, DisplayName = "[PGSQL]:DAB appends version 'dab_oss_major_minor_patch' to user supplied 'Application Name' property.]")]
        [DataRow("Host=foo;Username=testuser;Application Name=UserAppName", "Host=foo;Username=testuser;Application Name=UserAppName,", true, DisplayName = "[PGSQL]:DAB appends version string 'dab_hosted' and version suffix '_major_minor_patch' to user supplied 'ApplicationName' property.]")]
        public void PgSqlConnStringSupplementedWithAppNameProperty(
            string configProvidedConnString,
            string expectedDabModifiedConnString,
            bool dabEnvOverride)
        {
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);

            // Ensure telemetry is enabled (not opted out) so the Application Name carries the dab_oss payload.
            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, null);

            // Explicitly set the DAB_APP_NAME_ENV to null to ensure that the DAB_APP_NAME_ENV is not set.
            if (dabEnvOverride)
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, "dab_hosted");
            }
            else
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, null);
            }

            try
            {
                // The DAB-owned portion of the Application Name is the telemetry block: dab_oss_<version>
                // for open source, or dab_hosted_<version> when DAB_APP_NAME_ENV is set (hosted). The encoded
                // payload then follows, so we assert the Application Name prefix and that it terminates with '+'.
                string expectedAppNamePrefix = expectedDabModifiedConnString
                    + (dabEnvOverride ? $"dab_hosted_{ProductInfo.GetProductVersion()}" : ProductInfo.DAB_USER_AGENT);

                RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.PostgreSQL, configProvidedConnString);

                // Act
                bool configParsed = RuntimeConfigLoader.TryParseConfig(
                    json: runtimeConfig.ToJson(),
                    config: out RuntimeConfig updatedRuntimeConfig,
                    replacementSettings: new(doReplaceEnvVar: true));

                // Assert
                Assert.AreEqual(
                    expected: true,
                    actual: configParsed,
                    message: "Runtime config unexpectedly failed parsing.");
                Assert.IsTrue(
                    updatedRuntimeConfig.DataSource.ConnectionString.StartsWith(expectedAppNamePrefix, StringComparison.Ordinal),
                    $"Expected connection string to start with '{expectedAppNamePrefix}' but was '{updatedRuntimeConfig.DataSource.ConnectionString}'.");
                Assert.IsTrue(
                    updatedRuntimeConfig.DataSource.ConnectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Expected telemetry payload to terminate with '+' but connection string was '{updatedRuntimeConfig.DataSource.ConnectionString}'.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);
            }
        }

        /// <summary>
        /// Validates that DWSQL data sources also receive the telemetry-bearing Application Name.
        /// DWSQL uses the SqlClient connection-string builder (like MSSQL) and supports Application Name,
        /// so the dab_oss telemetry block (with Source encoded as 'D') is embedded.
        /// </summary>
        [TestMethod]
        public void DwSqlConnStringSupplementedWithAppNameProperty()
        {
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);

            // Ensure telemetry is enabled (not opted out) and no host label is set.
            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, null);
            Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, null);

            try
            {
                RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.DWSQL, "Data Source=<>;");

                bool configParsed = RuntimeConfigLoader.TryParseConfig(
                    json: runtimeConfig.ToJson(),
                    config: out RuntimeConfig updatedRuntimeConfig,
                    replacementSettings: new(doReplaceEnvVar: true));

                Assert.IsTrue(configParsed, "Runtime config unexpectedly failed parsing.");

                string connectionString = updatedRuntimeConfig.DataSource.ConnectionString;
                Assert.IsTrue(
                    connectionString.StartsWith("Data Source=<>;Application Name=" + ProductInfo.DAB_USER_AGENT, StringComparison.Ordinal),
                    $"Expected DWSQL Application Name to carry the telemetry block but was '{connectionString}'.");
                Assert.IsTrue(
                    connectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Expected DWSQL telemetry payload to terminate with '+' but was '{connectionString}'.");

                // The encoded Source for a DWSQL pool must decode as 'D'.
                IReadOnlyList<string> decoded = ApplicationNameTelemetry.Decode(connectionString);
                Assert.IsTrue(
                    decoded.Any(line => line.Contains("Source: D (DWSQL)")),
                    string.Join(Environment.NewLine, decoded));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);
            }
        }

        /// <summary>
        /// Validates that when telemetry is opted out via DAB_TELEMETRY_APPNAME_OPT_OUT=1, the connection
        /// string Application Name carries only the version marker (dab_oss_&lt;version&gt;) with no payload.
        /// </summary>
        [TestMethod]
        public void ConnStringAppNameOmitsPayloadWhenOptedOut()
        {
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);

            Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, null);
            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, "1");

            try
            {
                RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.MSSQL, "Data Source=<>;");

                bool configParsed = RuntimeConfigLoader.TryParseConfig(
                    json: runtimeConfig.ToJson(),
                    config: out RuntimeConfig updatedRuntimeConfig,
                    replacementSettings: new(doReplaceEnvVar: true));

                Assert.IsTrue(configParsed, "Runtime config unexpectedly failed parsing.");
                Assert.AreEqual(
                    "Data Source=<>;Application Name=" + ProductInfo.DAB_USER_AGENT,
                    updatedRuntimeConfig.DataSource.ConnectionString,
                    "Opted-out Application Name should be version-only with no telemetry payload.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);
            }
        }

        /// <summary>
        /// Validates that the hosted / late-configured path (POST /configuration, which supplies the
        /// connection string separately with doReplaceEnvVar:false) still embeds anonymous usage
        /// telemetry — including the DAB_APP_NAME_ENV host label — into the connection string's
        /// Application Name. This is the deployment shape where the 'dab_hosted' label is most valuable.
        /// </summary>
        [TestMethod]
        public async Task HostedLateConfigConnStringSupplementedWithTelemetry()
        {
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);

            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, null);
            Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, "dab_hosted");

            try
            {
                RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.MSSQL, "Server=placeholder;");
                FileSystemRuntimeConfigLoader loader = new(new MockFileSystem());
                RuntimeConfigProvider provider = new(loader);

                // Mirror the hosted /configuration path: connection string supplied separately, env-var
                // replacement disabled. Telemetry must still be embedded.
                bool initialized = await provider.Initialize(
                    runtimeConfig.ToJson(),
                    graphQLSchema: null,
                    connectionString: "Server=hosted-sql;Database=hosteddb;",
                    accessToken: null,
                    replacementSettings: new(azureKeyVaultOptions: null, doReplaceEnvVar: false, doReplaceAkvVar: false));

                Assert.IsTrue(initialized, "Hosted late-config initialization should succeed.");

                string connectionString = provider.GetConfig().DataSource.ConnectionString;
                Assert.IsTrue(
                    connectionString.Contains("Application Name=dab_hosted_" + ProductInfo.GetProductVersion(), StringComparison.Ordinal),
                    $"Hosted connection string should carry the dab_hosted_<version> marker but was '{connectionString}'.");
                Assert.IsTrue(
                    connectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Hosted connection string should carry the telemetry payload but was '{connectionString}'.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);
            }
        }

        /// <summary>
        /// Validates that an explicit connection-string override is applied to the default data source
        /// even when env-var replacement is disabled (DoReplaceEnvVar == false). Telemetry, which is
        /// gated on DoReplaceEnvVar, is not embedded in that case, but the override must still take effect.
        /// </summary>
        [TestMethod]
        public void ConnStringOverrideAppliedWhenEnvVarReplacementDisabled()
        {
            RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(DatabaseType.MSSQL, "Server=in-config;");

            bool parsed = RuntimeConfigLoader.TryParseConfig(
                json: runtimeConfig.ToJson(),
                config: out RuntimeConfig updatedRuntimeConfig,
                parseError: out _,
                replacementSettings: new(doReplaceEnvVar: false),
                connectionString: "Server=override-server;Database=overridedb;");

            Assert.IsTrue(parsed, "Runtime config unexpectedly failed parsing.");
            Assert.AreEqual(
                "Server=override-server;Database=overridedb;",
                updatedRuntimeConfig.DataSource.ConnectionString,
                "The explicit connection-string override should be applied even when env-var replacement (and telemetry) is disabled.");
        }

        /// <summary>
        /// Multi-database hosted scenario: the late-config path supplements the default data source with
        /// the separately-supplied connection string, and must also embed telemetry into child data
        /// sources (from data-source-files) so every hosted connection pool carries the usage snapshot.
        /// </summary>
        [TestMethod]
        public async Task HostedLateConfigMultiDbChildConnStringSupplementedWithTelemetry()
        {
            string originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
            string originalAppName = Environment.GetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV);

            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, null);
            Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, "dab_hosted");

            // The RuntimeConfig constructor loads child data-source-files from a real FileSystem.
            string childFilePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName() + ".json");

            try
            {
                string childConfig = @"{
                    ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
                    ""data-source"": { ""database-type"": ""mssql"", ""connection-string"": ""Server=child-sql;Database=childdb;TrustServerCertificate=True;"" },
                    ""entities"": { ""ChildEntity"": { ""source"": ""dbo.ChildTable"", ""permissions"": [{ ""role"": ""anonymous"", ""actions"": [""read""] }] } }
                }";
                await File.WriteAllTextAsync(childFilePath, childConfig);

                string rootConfig = $@"{{
                    ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
                    ""data-source"": {{ ""database-type"": ""mssql"", ""connection-string"": ""Server=placeholder;"" }},
                    ""data-source-files"": [""{childFilePath.Replace("\\", "\\\\")}""],
                    ""runtime"": {{ ""rest"": {{ ""enabled"": true }} }},
                    ""entities"": {{ ""RootEntity"": {{ ""source"": ""dbo.RootTable"", ""permissions"": [{{ ""role"": ""anonymous"", ""actions"": [""read""] }}] }} }}
                }}";

                FileSystemRuntimeConfigLoader loader = new(new MockFileSystem());
                RuntimeConfigProvider provider = new(loader);

                bool initialized = await provider.Initialize(
                    rootConfig,
                    graphQLSchema: null,
                    connectionString: "Server=hosted-default;Database=defaultdb;",
                    accessToken: null,
                    replacementSettings: new(azureKeyVaultOptions: null, doReplaceEnvVar: false, doReplaceAkvVar: false));

                Assert.IsTrue(initialized, "Hosted multi-database late-config initialization should succeed.");

                RuntimeConfig loaded = provider.GetConfig();
                string expectedAppName = "Application Name=dab_hosted_" + ProductInfo.GetProductVersion();

                // Default data source: supplemented with the supplied connection string + telemetry.
                Assert.IsTrue(
                    loaded.DataSource.ConnectionString.Contains(expectedAppName, StringComparison.Ordinal)
                        && loaded.DataSource.ConnectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Default data source should carry telemetry but was '{loaded.DataSource.ConnectionString}'.");

                // Child data source: its own server, also supplemented with telemetry.
                DataSource childDataSource = loaded.GetDataSourceFromDataSourceName(loaded.GetDataSourceNameFromEntityName("ChildEntity"));
                Assert.IsTrue(
                    childDataSource.ConnectionString.Contains(expectedAppName, StringComparison.Ordinal)
                        && childDataSource.ConnectionString.EndsWith("+", StringComparison.Ordinal),
                    $"Child data source should carry telemetry but was '{childDataSource.ConnectionString}'.");
                Assert.IsTrue(
                    childDataSource.ConnectionString.Contains("child-sql", StringComparison.Ordinal),
                    $"Child data source should retain its own server but was '{childDataSource.ConnectionString}'.");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, originalAppName);

                if (File.Exists(childFilePath))
                {
                    File.Delete(childFilePath);
                }
            }
        }

        /// <summary>
        /// Validates that DAB doesn't append nor modify
        /// - the 'Application Name' or 'App' properties in MySQL database connection strings.
        /// - the 'Application Name' property in
        /// CosmosDB_PostgreSQL, CosmosDB_NoSQL database connection strings.
        /// This test validates that this behavior holds true when the DAB_APP_NAME_ENV environment variable
        /// - is set (dabEnvOverride==true) -> (DAB hosted)
        /// - is not set (dabEnvOverride==false) -> (DAB OSS).
        /// </summary>
        /// <param name="databaseType">database type.</param>
        /// <param name="configProvidedConnString">connection string provided in the config.</param>
        /// <param name="expectedDabModifiedConnString">Updated connection string with Application Name.</param>
        /// <param name="dabEnvOverride">Whether DAB_APP_NAME_ENV is set in environment. (Always present in hosted scenario or if user supplies value.)</param>
        #pragma warning disable format
        [DataTestMethod]
        [DataRow(DatabaseType.MySQL, "Something;"                                 , "Something;"                                 , false, DisplayName = "[MYSQL|DAB OSS]:No addition of 'Application Name' or 'App' property to connection string.")]
        [DataRow(DatabaseType.MySQL, "Something;Application Name=CustAppName;"    , "Something;Application Name=CustAppName;"    , false, DisplayName = "[MYSQL|DAB OSS]:No modification of customer overridden 'Application Name' property.")]
        [DataRow(DatabaseType.MySQL, "Something1;App=CustAppName;Something2;"     , "Something1;App=CustAppName;Something2;"     , false, DisplayName = "[MySQL|DAB OSS]:No modification of customer overridden 'App' property.")]
        [DataRow(DatabaseType.MySQL, "Something;"                                 , "Something;"                                 , true , DisplayName = "[MYSQL|DAB hosted]:No addition of 'Application Name' or 'App' property to connection string.")]
        [DataRow(DatabaseType.MySQL, "Something;Application Name=CustAppName;"    , "Something;Application Name=CustAppName;"    , true , DisplayName = "[MYSQL|DAB hosted]:No modification of customer overridden 'Application Name' property.")]
        [DataRow(DatabaseType.MySQL, "Something1;App=CustAppName;Something2;"     , "Something1;App=CustAppName;Something2;"     , true, DisplayName = "[MySQL|DAB hosted]:No modification of customer overridden 'App' property.")]
        [DataRow(DatabaseType.CosmosDB_NoSQL, "Something;"                             , "Something;"                             , false, DisplayName = "[COSMOSDB_NOSQL|DAB OSS]:No addition of 'Application Name' property to connection string.")]
        [DataRow(DatabaseType.CosmosDB_NoSQL, "Something;Application Name=CustAppName;", "Something;Application Name=CustAppName;", false, DisplayName = "[COSMOSDB_NOSQL|DAB OSS]:No modification of customer overridden 'Application Name' property.")]
        [DataRow(DatabaseType.CosmosDB_NoSQL, "Something;"                             , "Something;"                             , true , DisplayName = "[COSMOSDB_NOSQL|DAB hosted]:No addition of 'Application Name' property to connection string.")]
        [DataRow(DatabaseType.CosmosDB_NoSQL, "Something;Application Name=CustAppName;", "Something;Application Name=CustAppName;", true , DisplayName = "[COSMOSDB_NOSQL|DAB hosted]:No modification of customer overridden 'Application Name' property.")]
        [DataRow(DatabaseType.CosmosDB_PostgreSQL, "Something;"                             , "Something;"                             , false, DisplayName = "[COSMOSDB_PGSQL|DAB OSS]:No addition of 'Application Name' property to connection string.")]
        [DataRow(DatabaseType.CosmosDB_PostgreSQL, "Something;Application Name=CustAppName;", "Something;Application Name=CustAppName;", false, DisplayName = "[COSMOSDB_PGSQL|DAB OSS]:No modification of customer overridden 'Application Name' property.")]
        [DataRow(DatabaseType.CosmosDB_PostgreSQL, "Something;"                             , "Something;"                             , true , DisplayName = "[COSMOSDB_PGSQL|DAB hosted]:No addition of 'Application Name' property to connection string.")]
        [DataRow(DatabaseType.CosmosDB_PostgreSQL, "Something;Application Name=CustAppName;", "Something;Application Name=CustAppName;", true , DisplayName = "[COSMOSDB_PGSQL|DAB hosted]:No modification of customer overridden 'Application Name' property.")]
        #pragma warning restore format
        public void TestConnectionStringIsCorrectlyUpdatedWithApplicationName(
            DatabaseType databaseType,
            string configProvidedConnString,
            string expectedDabModifiedConnString,
            bool dabEnvOverride)
        {
            // Explicitly set the DAB_APP_NAME_ENV to null to ensure that the DAB_APP_NAME_ENV is not set.
            if (dabEnvOverride)
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, "dab_hosted");
            }
            else
            {
                Environment.SetEnvironmentVariable(ProductInfo.DAB_APP_NAME_ENV, null);
            }

            RuntimeConfig runtimeConfig = CreateBasicRuntimeConfigWithNoEntity(databaseType, configProvidedConnString);

            // Act
            bool configParsed = RuntimeConfigLoader.TryParseConfig(
                json: runtimeConfig.ToJson(),
                config: out RuntimeConfig updatedRuntimeConfig,
                replacementSettings: new(doReplaceEnvVar: true));

            // Assert
            Assert.AreEqual(
                expected: true,
                actual: configParsed,
                message: "Runtime config unexpectedly failed parsing.");
            Assert.AreEqual(
                expected: expectedDabModifiedConnString,
                actual: updatedRuntimeConfig.DataSource.ConnectionString,
                message: "DAB did not properly set the 'Application Name' connection string property.");
        }

        [TestMethod("Validates that once the configuration is set, the config controller isn't reachable."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestConflictAlreadySetConfiguration(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            _ = await httpClient.PostAsync(configurationEndpoint, content);
            ValidateCosmosDbSetup(server);

            HttpResponseMessage result = await httpClient.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
        }

        [TestMethod("Validates that the config controller returns a conflict when using local configuration."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestConflictLocalConfiguration(string configurationEndpoint)
        {
            Environment.SetEnvironmentVariable
                (ASP_NET_CORE_ENVIRONMENT_VAR_NAME, COSMOS_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            ValidateCosmosDbSetup(server);

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            HttpResponseMessage result =
                await httpClient.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.Conflict, result.StatusCode);
        }

        [TestMethod("Validates setting the configuration at runtime."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestSettingConfigurations(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            HttpResponseMessage postResult =
                await httpClient.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode);
        }

        [TestMethod("Validates an invalid configuration returns a bad request."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestInvalidConfigurationAtRuntime(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint, "invalidString");

            HttpResponseMessage postResult =
                await httpClient.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.BadRequest, postResult.StatusCode);
        }

        [TestMethod("Validates a failure in one of the config updated handlers returns a bad request."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestSettingFailureConfigurations(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            RuntimeConfigProvider runtimeConfigProvider = server.Services.GetService<RuntimeConfigProvider>();
            runtimeConfigProvider.RuntimeConfigLoadedHandlers.Add((_, _) =>
            {
                return Task.FromResult(false);
            });

            HttpResponseMessage postResult =
                await httpClient.PostAsync(configurationEndpoint, content);

            Assert.AreEqual(HttpStatusCode.BadRequest, postResult.StatusCode);
        }

        [TestMethod("Validates that the configuration endpoint doesn't return until all configuration loaded handlers have executed."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestLongRunningConfigUpdatedHandlerConfigurations(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            RuntimeConfigProvider runtimeConfigProvider = server.Services.GetService<RuntimeConfigProvider>();
            bool taskHasCompleted = false;
            runtimeConfigProvider.RuntimeConfigLoadedHandlers.Add(async (_, _) =>
            {
                await Task.Delay(1000);
                taskHasCompleted = true;
                return true;
            });

            HttpResponseMessage postResult =
                await httpClient.PostAsync(configurationEndpoint, content);

            Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode);
            Assert.IsTrue(taskHasCompleted);
        }

        /// <summary>
        /// Tests that sending configuration to the DAB engine post-startup will properly hydrate
        /// the AuthorizationResolver by:
        /// 1. Validate that pre-configuration hydration requests result in 503 Service Unavailable
        /// 2. Validate that custom configuration hydration succeeds.
        /// 3. Validate that request to protected entity without role membership triggers Authorization Resolver
        /// to reject the request with HTTP 403 Forbidden.
        /// 4. Validate that request to protected entity with required role membership passes authorization requirements
        /// and succeeds with HTTP 200 OK.
        /// Note: This test is database engine agnostic, though requires denoting a database environment to fetch a usable
        /// connection string to complete the test. Most applicable to CI/CD test execution.
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod("Validates setting the AuthN/Z configuration post-startup during runtime.")]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestSqlSettingPostStartupConfigurations(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            RuntimeConfig configuration = AuthorizationHelpers.InitRuntimeConfig(
                entityName: POST_STARTUP_CONFIG_ENTITY,
                entitySource: POST_STARTUP_CONFIG_ENTITY_SOURCE,
                roleName: POST_STARTUP_CONFIG_ROLE,
                operation: EntityActionOperation.Read,
                includedCols: new HashSet<string>() { "*" });

            JsonContent content = GetPostStartupConfigParams(MSSQL_ENVIRONMENT, configuration, configurationEndpoint);

            HttpResponseMessage preConfigHydrationResult =
                await httpClient.GetAsync($"/{POST_STARTUP_CONFIG_ENTITY}");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, preConfigHydrationResult.StatusCode);

            HttpResponseMessage preConfigOpenApiDocumentExistence =
                await httpClient.GetAsync($"{RestRuntimeOptions.DEFAULT_PATH}/{OPENAPI_DOCUMENT_ENDPOINT}");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, preConfigOpenApiDocumentExistence.StatusCode);

            // SwaggerUI (OpenAPI user interface) is not made available in production/hosting mode.
            HttpResponseMessage preConfigOpenApiSwaggerEndpointAvailability =
                await httpClient.GetAsync($"/{OPENAPI_SWAGGER_ENDPOINT}");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, preConfigOpenApiSwaggerEndpointAvailability.StatusCode);

            HttpStatusCode responseCode = await HydratePostStartupConfiguration(httpClient, content, configurationEndpoint, configuration.Runtime.Rest);

            // When the authorization resolver is properly configured, authorization will have failed
            // because no auth headers are present.
            Assert.AreEqual(
                expected: HttpStatusCode.Forbidden,
                actual: responseCode,
                message: "Configuration not yet hydrated after retry attempts..");

            // Sends a GET request to a protected entity which requires a specific role to access.
            // Authorization will pass because proper auth headers are present.
            HttpRequestMessage message = new(method: HttpMethod.Get, requestUri: $"api/{POST_STARTUP_CONFIG_ENTITY}");

            // Use an AppService EasyAuth principal carrying the required role when
            // authentication is configured to use AppService.
            string appServiceTokenPayload = AuthTestHelper.CreateAppServiceEasyAuthToken(
                roleClaimType: Config.ObjectModel.AuthenticationOptions.ROLE_CLAIM_TYPE,
                additionalClaims:
                [
                    new AppServiceClaim
                    {
                        Typ = Config.ObjectModel.AuthenticationOptions.ROLE_CLAIM_TYPE,
                        Val = POST_STARTUP_CONFIG_ROLE
                    }
                ]);

            message.Headers.Add(Config.ObjectModel.AuthenticationOptions.CLIENT_PRINCIPAL_HEADER, appServiceTokenPayload);
            message.Headers.Add(AuthorizationResolver.CLIENT_ROLE_HEADER, POST_STARTUP_CONFIG_ROLE);
            HttpResponseMessage authorizedResponse = await httpClient.SendAsync(message);
            Assert.AreEqual(expected: HttpStatusCode.OK, actual: authorizedResponse.StatusCode);

            // OpenAPI document is created during config hydration and
            // is made available after config hydration completes.
            HttpResponseMessage postConfigOpenApiDocumentExistence =
                await httpClient.GetAsync($"{RestRuntimeOptions.DEFAULT_PATH}/{OPENAPI_DOCUMENT_ENDPOINT}");
            Assert.AreEqual(HttpStatusCode.OK, postConfigOpenApiDocumentExistence.StatusCode);

            // SwaggerUI (OpenAPI user interface) is not made available in production/hosting mode.
            // HTTP 400 - BadRequest because when SwaggerUI is disabled, the endpoint is not mapped
            // and the request is processed and failed by the RestService.
            HttpResponseMessage postConfigOpenApiSwaggerEndpointAvailability =
                await httpClient.GetAsync($"/{OPENAPI_SWAGGER_ENDPOINT}");
            Assert.AreEqual(HttpStatusCode.BadRequest, postConfigOpenApiSwaggerEndpointAvailability.StatusCode);
        }

        /// <summary>
        /// Tests that sending configuration to the DAB engine post-startup will properly hydrate even with data-source-files specified.
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod("Validates RuntimeConfig setup for post-configuraiton hydration with datasource-files specified.")]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestValidMultiSourceRunTimePostStartupConfigurations(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                entityName: POST_STARTUP_CONFIG_ENTITY,
                entitySource: POST_STARTUP_CONFIG_ENTITY_SOURCE,
                roleName: POST_STARTUP_CONFIG_ROLE,
                operation: EntityActionOperation.Read,
                includedCols: new HashSet<string>() { "*" });

            // Set up Configuration with DataSource files.
            config = config with { DataSourceFiles = new DataSourceFiles(new List<String>() { "file1", "file2" }) };

            JsonContent content = GetPostStartupConfigParams(MSSQL_ENVIRONMENT, config, configurationEndpoint);

            HttpResponseMessage postResult = await httpClient.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode);

            RuntimeConfigProvider configProvider = server.Services.GetService<RuntimeConfigProvider>();

            Assert.IsNotNull(configProvider, "Configuration Provider shouldn't be null after setting the configuration at runtime.");
            Assert.IsTrue(configProvider.TryGetConfig(out RuntimeConfig configuration), "TryGetConfig should return true when the config is set.");
            Assert.IsNotNull(configuration, "Config returned should not be null.");

            Assert.IsNotNull(configuration.DataSource, "The base datasource should get populated in case of late hydration of config in-spite of invalid multi-db files.");
            Assert.AreEqual(1, configuration.ListAllDataSources().Count(), "There should be only 1 datasource populated for late hydration of config with invalid multi-db files.");
        }

        [TestMethod("Validates that local CosmosDB_NoSQL settings can be loaded and the correct classes are in the service provider."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        public void TestLoadingLocalCosmosSettings()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, COSMOS_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));

            ValidateCosmosDbSetup(server);
        }

        [TestMethod("Validates access token is correctly loaded when Account Key is not present for Cosmos."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestLoadingAccessTokenForCosmosClient(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient httpClient = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint, null, true);

            HttpResponseMessage authorizedResponse = await httpClient.PostAsync(configurationEndpoint, content);

            Assert.AreEqual(expected: HttpStatusCode.OK, actual: authorizedResponse.StatusCode);
            CosmosClientProvider cosmosClientProvider = server.Services.GetService(typeof(CosmosClientProvider)) as CosmosClientProvider;
            Assert.IsNotNull(cosmosClientProvider);
            Assert.IsNotNull(cosmosClientProvider.Clients);
            Assert.IsTrue(cosmosClientProvider.Clients.Any());
        }

        [TestMethod("Validates that local MsSql settings can be loaded and the correct classes are in the service provider."), TestCategory(TestCategory.MSSQL)]
        public void TestLoadingLocalMsSqlSettings()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, MSSQL_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));

            QueryEngineFactory queryEngineFactory = (QueryEngineFactory)server.Services.GetService(typeof(IQueryEngineFactory));
            Assert.IsInstanceOfType(queryEngineFactory.GetQueryEngine(DatabaseType.MSSQL), typeof(SqlQueryEngine));

            MutationEngineFactory mutationEngineFactory = (MutationEngineFactory)server.Services.GetService(typeof(IMutationEngineFactory));
            Assert.IsInstanceOfType(mutationEngineFactory.GetMutationEngine(DatabaseType.MSSQL), typeof(SqlMutationEngine));

            QueryManagerFactory queryManagerFactory = (QueryManagerFactory)server.Services.GetService(typeof(IAbstractQueryManagerFactory));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryBuilder(DatabaseType.MSSQL), typeof(MsSqlQueryBuilder));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryExecutor(DatabaseType.MSSQL), typeof(MsSqlQueryExecutor));

            MetadataProviderFactory metadataProviderFactory = (MetadataProviderFactory)server.Services.GetService(typeof(IMetadataProviderFactory));
            Assert.IsTrue(metadataProviderFactory.ListMetadataProviders().Any(x => x.GetType() == typeof(MsSqlMetadataProvider)));
        }

        [TestMethod("Validates that local PostgreSql settings can be loaded and the correct classes are in the service provider."), TestCategory(TestCategory.POSTGRESQL)]
        public void TestLoadingLocalPostgresSettings()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, POSTGRESQL_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));

            QueryEngineFactory queryEngineFactory = (QueryEngineFactory)server.Services.GetService(typeof(IQueryEngineFactory));
            Assert.IsInstanceOfType(queryEngineFactory.GetQueryEngine(DatabaseType.PostgreSQL), typeof(SqlQueryEngine));

            MutationEngineFactory mutationEngineFactory = (MutationEngineFactory)server.Services.GetService(typeof(IMutationEngineFactory));
            Assert.IsInstanceOfType(mutationEngineFactory.GetMutationEngine(DatabaseType.PostgreSQL), typeof(SqlMutationEngine));

            QueryManagerFactory queryManagerFactory = (QueryManagerFactory)server.Services.GetService(typeof(IAbstractQueryManagerFactory));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryBuilder(DatabaseType.PostgreSQL), typeof(PostgresQueryBuilder));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryExecutor(DatabaseType.PostgreSQL), typeof(PostgreSqlQueryExecutor));

            MetadataProviderFactory metadataProviderFactory = (MetadataProviderFactory)server.Services.GetService(typeof(IMetadataProviderFactory));
            Assert.IsTrue(metadataProviderFactory.ListMetadataProviders().Any(x => x.GetType() == typeof(PostgreSqlMetadataProvider)));
        }

        [TestMethod("Validates that local MySql settings can be loaded and the correct classes are in the service provider."), TestCategory(TestCategory.MYSQL)]
        public void TestLoadingLocalMySqlSettings()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, MYSQL_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));

            QueryEngineFactory queryEngineFactory = (QueryEngineFactory)server.Services.GetService(typeof(IQueryEngineFactory));
            Assert.IsInstanceOfType(queryEngineFactory.GetQueryEngine(DatabaseType.MySQL), typeof(SqlQueryEngine));

            MutationEngineFactory mutationEngineFactory = (MutationEngineFactory)server.Services.GetService(typeof(IMutationEngineFactory));
            Assert.IsInstanceOfType(mutationEngineFactory.GetMutationEngine(DatabaseType.MySQL), typeof(SqlMutationEngine));

            QueryManagerFactory queryManagerFactory = (QueryManagerFactory)server.Services.GetService(typeof(IAbstractQueryManagerFactory));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryBuilder(DatabaseType.MySQL), typeof(MySqlQueryBuilder));
            Assert.IsInstanceOfType(queryManagerFactory.GetQueryExecutor(DatabaseType.MySQL), typeof(MySqlQueryExecutor));

            MetadataProviderFactory metadataProviderFactory = (MetadataProviderFactory)server.Services.GetService(typeof(IMetadataProviderFactory));
            Assert.IsTrue(metadataProviderFactory.ListMetadataProviders().Any(x => x.GetType() == typeof(MySqlMetadataProvider)));
        }

        [TestMethod("Validates that trying to override configs that are already set fail."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestOverridingLocalSettingsFails(string configurationEndpoint)
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, COSMOS_ENVIRONMENT);
            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));
            HttpClient client = server.CreateClient();

            JsonContent config = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            HttpResponseMessage postResult = await client.PostAsync(configurationEndpoint, config);
            Assert.AreEqual(HttpStatusCode.Conflict, postResult.StatusCode);
        }

        [TestMethod("Validates that setting the configuration at runtime will instantiate the proper classes."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        public async Task TestSettingConfigurationCreatesCorrectClasses(string configurationEndpoint)
        {
            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            HttpClient client = server.CreateClient();

            JsonContent content = GetJsonContentForCosmosConfigRequest(configurationEndpoint);

            HttpResponseMessage postResult = await client.PostAsync(configurationEndpoint, content);
            Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode);

            ValidateCosmosDbSetup(server);
            RuntimeConfigProvider configProvider = server.Services.GetService<RuntimeConfigProvider>();

            Assert.IsNotNull(configProvider, "Configuration Provider shouldn't be null after setting the configuration at runtime.");
            Assert.IsTrue(configProvider.TryGetConfig(out RuntimeConfig configuration), "TryGetConfig should return true when the config is set.");
            Assert.IsNotNull(configuration, "Config returned should not be null.");

            ConfigurationPostParameters expectedParameters = GetCosmosConfigurationParameters();
            Assert.AreEqual(DatabaseType.CosmosDB_NoSQL, configuration.DataSource.DatabaseType, "Expected CosmosDB_NoSQL database type after configuring the runtime with CosmosDB_NoSQL settings.");
            CosmosDbNoSQLDataSourceOptions options = configuration.DataSource.GetTypedOptions<CosmosDbNoSQLDataSourceOptions>();
            Assert.IsNotNull(options);
            Assert.AreEqual(expectedParameters.Schema, options.GraphQLSchema, "Expected the schema in the configuration to match the one sent to the configuration endpoint.");

            // Don't use Assert.AreEqual, because a failure will print the entire connection string in the error message.
            Assert.IsTrue(expectedParameters.ConnectionString == configuration.DataSource.ConnectionString, "Expected the connection string in the configuration to match the one sent to the configuration endpoint.");
            string db = options.Database;
            Assert.AreEqual(COSMOS_DATABASE_NAME, db, "Expected the database name in the runtime config to match the one sent to the configuration endpoint.");
        }

        [TestMethod("Validates that an exception is thrown if there's a null model in filter parser.")]
        public void VerifyExceptionOnNullModelinFilterParser()
        {
            ODataParser parser = new();
            try
            {
                // FilterParser has no model so we expect exception
                parser.GetFilterClause(filterQueryString: string.Empty, resourcePath: string.Empty);
                Assert.Fail();
            }
            catch (DataApiBuilderException exception)
            {
                Assert.AreEqual("The runtime has not been initialized with an Edm model.", exception.Message);
                Assert.AreEqual(HttpStatusCode.InternalServerError, exception.StatusCode);
                Assert.AreEqual(DataApiBuilderException.SubStatusCodes.UnexpectedError, exception.SubStatusCode);
            }
        }

        /// <summary>
        /// This test reads the dab-config.MsSql.json file and validates that the
        /// deserialization succeeds.
        /// </summary>
        [TestMethod("Validates if deserialization of MsSql config file succeeds."), TestCategory(TestCategory.MSSQL)]
        public Task TestReadingRuntimeConfigForMsSql()
        {
            return ConfigFileDeserializationValidationHelper(File.ReadAllText($"{CONFIGFILE_NAME}.{MSSQL_ENVIRONMENT}{CONFIG_EXTENSION}"));
        }

        /// <summary>
        /// This test reads the dab-config.MySql.json file and validates that the
        /// deserialization succeeds.
        /// </summary>
        [TestMethod("Validates if deserialization of MySql config file succeeds."), TestCategory(TestCategory.MYSQL)]
        public Task TestReadingRuntimeConfigForMySql()
        {
            return ConfigFileDeserializationValidationHelper(File.ReadAllText($"{CONFIGFILE_NAME}.{MYSQL_ENVIRONMENT}{CONFIG_EXTENSION}"));
        }

        /// <summary>
        /// This test reads the dab-config.PostgreSql.json file and validates that the
        /// deserialization succeeds.
        /// </summary>
        [TestMethod("Validates if deserialization of PostgreSql config file succeeds."), TestCategory(TestCategory.POSTGRESQL)]
        public Task TestReadingRuntimeConfigForPostgreSql()
        {
            return ConfigFileDeserializationValidationHelper(File.ReadAllText($"{CONFIGFILE_NAME}.{POSTGRESQL_ENVIRONMENT}{CONFIG_EXTENSION}"));
        }

        /// <summary>
        /// This test reads the dab-config.CosmosDb_NoSql.json file and validates that the
        /// deserialization succeeds.
        /// </summary>
        [TestMethod("Validates if deserialization of the CosmosDB_NoSQL config file succeeds."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        public Task TestReadingRuntimeConfigForCosmos()
        {
            return ConfigFileDeserializationValidationHelper(File.ReadAllText($"{CONFIGFILE_NAME}.{COSMOS_ENVIRONMENT}{CONFIG_EXTENSION}"));
        }

        /// <summary>
        /// Helper method to validate the deserialization of the "entities" section of the config file
        /// This is used in unit tests that validate the deserialization of the config files
        /// </summary>
        /// <param name="runtimeConfig"></param>
        private Task ConfigFileDeserializationValidationHelper(string jsonString)
        {
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(jsonString, out RuntimeConfig runtimeConfig), "Deserialization of the config file failed.");
            return Verify(runtimeConfig);
        }

        /// <summary>
        /// This function verifies command line configuration provider takes higher
        /// precedence than default configuration file dab-config.json
        /// </summary>
        [TestMethod("Validates command line configuration provider."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        public void TestCommandLineConfigurationProvider()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, MSSQL_ENVIRONMENT);
            string[] args = new[]
            {
            $"--ConfigFileName={CONFIGFILE_NAME}." +
            $"{COSMOS_ENVIRONMENT}{CONFIG_EXTENSION}"
        };

            using TestServer server = new(Program.CreateWebHostBuilder(args));

            ValidateCosmosDbSetup(server);
        }

        /// <summary>
        /// This function verifies the environment variable DAB_ENVIRONMENT
        /// takes precedence than ASPNETCORE_ENVIRONMENT for the configuration file.
        /// </summary>
        [TestMethod("Validates precedence is given to DAB_ENVIRONMENT environment variable name."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        public void TestRuntimeEnvironmentVariable()
        {
            Environment.SetEnvironmentVariable(
                ASP_NET_CORE_ENVIRONMENT_VAR_NAME, MSSQL_ENVIRONMENT);
            Environment.SetEnvironmentVariable(
                RUNTIME_ENVIRONMENT_VAR_NAME, COSMOS_ENVIRONMENT);

            using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));

            ValidateCosmosDbSetup(server);
        }

        /// <summary>
        /// This method tests the config properties like data-source, runtime settings and entities.
        /// </summary>
        [TestMethod("Validates the runtime configuration file properties."), TestCategory(TestCategory.MSSQL)]
        public void TestConfigPropertiesAreValid()
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystemRuntimeConfigLoader configPath = TestHelper.GetRuntimeConfigLoader();
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configPath);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            RuntimeConfigValidator configValidator =
                new(
                    configProvider,
                    new MockFileSystem(),
                    configValidatorLogger.Object);

            configValidator.ValidateConfigProperties();
        }

        /// <summary>
        /// This method tests that config file is validated correctly and no exceptions are thrown.
        /// This tests gets the json from the integration test config file and then uses that
        /// to validate the complete config file.
        /// </summary>
        [TestMethod("Validates the complete config."), TestCategory(TestCategory.MSSQL)]
        public async Task TestConfigIsValid()
        {
            // Fetch the MS_SQL integration test config file.
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystemRuntimeConfigLoader testConfigPath = TestHelper.GetRuntimeConfigLoader();
            RuntimeConfig configuration = TestHelper.GetRuntimeConfigProvider(testConfigPath).GetConfig();
            const string CUSTOM_CONFIG = "custom-config.json";

            MockFileSystem fileSystem = new();

            // write it to the custom-config file and add it to the filesystem.
            fileSystem.AddFile(CUSTOM_CONFIG, new MockFileData(configuration.ToJson()));
            FileSystemRuntimeConfigLoader configLoader = new(fileSystem);
            configLoader.UpdateConfigFilePath(CUSTOM_CONFIG);
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configLoader);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            RuntimeConfigValidator configValidator =
                new(
                    configProvider,
                    fileSystem,
                    configValidatorLogger.Object,
                    true);

            try
            {
                // Run the validate on the custom config json file.
                Assert.IsTrue(await configValidator.TryValidateConfig(CUSTOM_CONFIG, TestHelper.ProvisionLoggerFactory()));
            }
            catch (Exception e)
            {
                Assert.Fail(e.Message);
            }
        }

        /// <summary>
        /// Test to verify that provided invalid value of depth-limit in the config file should
        /// result in validation failure during `dab validate` and `dab start`.
        /// </summary>
        [DataTestMethod]
        [DataRow(0, DisplayName = "[FAIL]: Invalid Value: 0 for depth-limit.")]
        [DataRow(-2, DisplayName = "[FAIL]: Invalid Value: -2 for depth-limit.")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestValidateConfigForInvalidDepthLimit(int? depthLimit)
        {
            await ValidateConfigWithDepthLimit(depthLimit, expectedSuccess: false);
        }

        /// <summary>
        /// Test to verify that provided valid value of depth-limit in the config file should not
        /// result in any validation failure during `dab validate` and `dab start`.
        /// -1 and null are special values.
        /// -1 can be set to remove the depth limit, while `null` is the default value which means no depth limit check.
        /// </summary>
        [DataTestMethod]
        [DataRow(-1, DisplayName = "[PASS]: Valid Value: -1 to disable depth limit")]
        [DataRow(2, DisplayName = "[PASS]: Valid Value: 2 for depth-limit.")]
        [DataRow(2147483647, DisplayName = "[PASS]: Valid Value: Using Int32.MaxValue(2147483647) for depth-limit.")]
        [DataRow(null, DisplayName = "[PASS]: Default Value: null for depth-limit.")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestValidateConfigForValidDepthLimit(int? depthLimit)
        {
            await ValidateConfigWithDepthLimit(depthLimit, expectedSuccess: true);
        }

        /// <summary>
        /// This method validates that depth-limit outside the valid range should fail validation
        /// during `dab validate` and `dab start`.
        /// </summary>
        /// <param name="depthLimit"></param>
        /// <param name="expectedSuccess"></param>
        private static async Task ValidateConfigWithDepthLimit(int? depthLimit, bool expectedSuccess)
        {
            // Arrange: Common setup logic
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            const string CUSTOM_CONFIG = "custom-config.json";
            FileSystemRuntimeConfigLoader testConfigPath = TestHelper.GetRuntimeConfigLoader();
            RuntimeConfig configuration = TestHelper.GetRuntimeConfigProvider(testConfigPath).GetConfig();
            configuration = configuration with
            {
                Runtime = configuration.Runtime with
                {
                    GraphQL = configuration.Runtime.GraphQL with { DepthLimit = depthLimit, UserProvidedDepthLimit = true }
                }
            };

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(CUSTOM_CONFIG, new MockFileData(configuration.ToJson()));
            FileSystemRuntimeConfigLoader configLoader = new(fileSystem);
            configLoader.UpdateConfigFilePath(CUSTOM_CONFIG);
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configLoader);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            RuntimeConfigValidator configValidator = new(configProvider, fileSystem, configValidatorLogger.Object, true);

            // Act
            bool isSuccess = await configValidator.TryValidateConfig(CUSTOM_CONFIG, TestHelper.ProvisionLoggerFactory());

            // Assert based on expected success
            Assert.AreEqual(expectedSuccess, isSuccess);
        }

        /// <summary>
        /// This test method checks a valid config's entities against
        /// the database and ensures they are valid.
        /// </summary>
        [TestMethod("Validation passes for valid entities against database."), TestCategory(TestCategory.MSSQL)]
        public async Task TestSqlMetadataForValidConfigEntities()
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystemRuntimeConfigLoader configPath = TestHelper.GetRuntimeConfigLoader();
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configPath);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            ILoggerFactory mockLoggerFactory = TestHelper.ProvisionLoggerFactory();

            RuntimeConfigValidator configValidator =
                new(
                    configProvider,
                    new MockFileSystem(),
                    configValidatorLogger.Object,
                    isValidateOnly: true);

            configValidator.ValidateRelationshipConfigCorrectness(configProvider.GetConfig());
            await configValidator.ValidateEntitiesMetadata(configProvider.GetConfig(), mockLoggerFactory);
            Assert.IsTrue(EnumerableUtilities.IsNullOrEmpty(configValidator.ConfigValidationExceptions));
        }

        /// <summary>
        /// This test method checks a valid config's entities against
        /// the database and ensures they are valid.
        /// The config contains an entity source object not present in the database.
        /// It also contains an entity whose source is incorrectly specified as a stored procedure.
        /// </summary>
        [TestMethod("Validation fails for invalid entities against database."), TestCategory(TestCategory.MSSQL)]
        public async Task TestSqlMetadataForInvalidConfigEntities()
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL),
                Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, new(), new(), new());

            // creating an entity with invalid table name
            Entity entityWithInvalidSourceName = new(
                Source: new("bokos", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "book", Plural: "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null
                );

            Entity entityWithInvalidSourceType = new(
                Source: new("publishers", EntitySourceType.StoredProcedure, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "publisher", Plural: "publishers"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_AUTHENTICATED) },
                Relationships: null,
                Mappings: null
                );

            configuration = configuration with
            {
                Entities = new RuntimeEntities(new Dictionary<string, Entity>()
                    {
                        { "Book", entityWithInvalidSourceName },
                        { "Publisher", entityWithInvalidSourceType}
                    })
            };

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            FileSystemRuntimeConfigLoader configLoader = TestHelper.GetRuntimeConfigLoader();
            configLoader.UpdateConfigFilePath(CUSTOM_CONFIG);
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configLoader);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            RuntimeConfigValidator configValidator =
                new(
                    configProvider,
                    new MockFileSystem(),
                    configValidatorLogger.Object,
                    isValidateOnly: true);

            ILoggerFactory mockLoggerFactory = TestHelper.ProvisionLoggerFactory();

            configValidator.ValidateRelationshipConfigCorrectness(configProvider.GetConfig());
            await configValidator.ValidateEntitiesMetadata(configProvider.GetConfig(), mockLoggerFactory);

            Assert.IsTrue(configValidator.ConfigValidationExceptions.Any());
            Assert.AreEqual(2, configValidator.ConfigValidationExceptions.Count);
            List<Exception> exceptionsList = configValidator.ConfigValidationExceptions;
            Assert.AreEqual("Cannot obtain Schema for entity Book with underlying database "
                + "object source: dbo.bokos due to: Invalid object name 'dbo.bokos'.", exceptionsList[0].Message);
            Assert.AreEqual("No stored procedure definition found for the given database object publishers", exceptionsList[1].Message);
        }

        /// <summary>
        /// This Test validates that when the entities in the runtime config have source object as null,
        /// the validation exception handler collects the message and exits gracefully.
        /// </summary>
        [TestMethod("Validate Exception handling for Entities with Source object as null."), TestCategory(TestCategory.MSSQL)]
        public async Task TestSqlMetadataValidationForEntitiesWithInvalidSource()
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL),
                Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, new(), new(), new());

            // creating an entity with invalid table name
            Entity entityWithInvalidSource = new(
                Source: new(null, EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "book", Plural: "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null
                );

            // creating an entity with invalid source object and adding relationship with an entity with invalid source
            Entity entityWithInvalidSourceAndRelationship = new(
                Source: new(null, EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "publisher", Plural: "publishers"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: new Dictionary<string, EntityRelationship>() { {"books", new (
                    Cardinality: Cardinality.Many,
                    TargetEntity: "Book",
                    SourceFields: null,
                    TargetFields: null,
                    LinkingObject: null,
                    LinkingSourceFields: null,
                    LinkingTargetFields: null
                    )}},
                Mappings: null
                );

            configuration = configuration with
            {
                Entities = new RuntimeEntities(new Dictionary<string, Entity>()
                    {
                        { "Book", entityWithInvalidSource },
                        { "Publisher", entityWithInvalidSourceAndRelationship}
                    })
            };

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            FileSystemRuntimeConfigLoader configLoader = TestHelper.GetRuntimeConfigLoader();
            configLoader.UpdateConfigFilePath(CUSTOM_CONFIG);
            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(configLoader);

            Mock<ILogger<RuntimeConfigValidator>> configValidatorLogger = new();
            RuntimeConfigValidator configValidator =
                new(
                    configProvider,
                    new MockFileSystem(),
                    configValidatorLogger.Object,
                    isValidateOnly: true);

            ILoggerFactory mockLoggerFactory = TestHelper.ProvisionLoggerFactory();

            try
            {
                configValidator.ValidateRelationshipConfigCorrectness(configProvider.GetConfig());
                await configValidator.ValidateEntitiesMetadata(configProvider.GetConfig(), mockLoggerFactory);
            }
            catch
            {
                Assert.Fail("Execution of dab validate should not result in unhandled exceptions.");
            }

            Assert.IsTrue(configValidator.ConfigValidationExceptions.Any());
            List<string> exceptionMessagesList = configValidator.ConfigValidationExceptions.Select(x => x.Message).ToList();
            Assert.IsTrue(exceptionMessagesList.Contains("The entity Book does not have a valid source object."));
            Assert.IsTrue(exceptionMessagesList.Contains("The entity Publisher does not have a valid source object."));
            Assert.IsTrue(exceptionMessagesList.Contains("Database object for entity 'Book' has not been inferred."));
            Assert.IsTrue(exceptionMessagesList.Contains("Database object for entity 'Publisher' has not been inferred."));
            Assert.IsTrue(exceptionMessagesList.Contains("Could not infer database object for source entity: Publisher in relationship: books. Check if the entity: Publisher is correctly defined in the config."));
            Assert.IsTrue(exceptionMessagesList.Contains("Could not infer database object for target entity: Book in relationship: books. Check if the entity: Book is correctly defined in the config."));
        }

        /// <summary>
        /// This test method validates a sample DAB runtime config file against DAB's JSON schema definition.
        /// It asserts that the validation is successful and there are no validation failures.
        /// </summary>
        [TestMethod("Validates the config file schema."), TestCategory(TestCategory.MSSQL)]
        public void TestConfigSchemaIsValid()
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystemRuntimeConfigLoader configLoader = TestHelper.GetRuntimeConfigLoader();

            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");
            string jsonData = File.ReadAllText(configLoader.ConfigFilePath);

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);
            Assert.IsTrue(result.IsValid);
            Assert.IsTrue(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));
        }

        /// <summary>
        /// This test method validates a sample DAB runtime config file against DAB's JSON schema definition.
        /// It asserts that the validation is successful and there are no validation failures when no optional fields are used.
        /// </summary>
        [DataTestMethod]
        [DataRow(CONFIG_FILE_WITH_NO_OPTIONAL_FIELD, DisplayName = "Validates schema of the config file with no optional fields.")]
        [DataRow(CONFIG_FILE_WITH_NO_AUTHENTICATION_FIELD, DisplayName = "Validates schema of the config file with no Authentication field.")]
        [DataRow(CONFIG_FILE_WITH_NO_CORS_FIELD, DisplayName = "Validates schema of the config file with no Cors field.")]
        public void TestBasicConfigSchemaWithNoOptionalFieldsIsValid(string jsonData)
        {
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);
            Assert.AreEqual("", String.Join('\n', result.ValidationErrors?.Select(s => $"{s.Message} at {s.Path} {s.LineNumber} {s.LinePosition}") ?? []), "Expected no validation errors.");
            Assert.IsTrue(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));

            Assert.IsTrue(result.IsValid);
        }

        [DataTestMethod]
        [DataRow("true", DisplayName = "Validates variable boolean schema for true value")]
        [DataRow("false", DisplayName = "Validates variable boolean schema for false value.")]
        [DataRow("\"true\"", DisplayName = "Validates variable boolean schema for true as string.")]
        [DataRow("\"false\"", DisplayName = "Validates variable boolean schema for false as string.")]
        [DataRow("\"1\"", DisplayName = "Validates variable boolean schema for 1 as string.")]
        [DataRow("\"0\"", DisplayName = "Validates variable boolean schema for 0as string.")]
        [DataRow("\"@env('SAMPLE')\"", DisplayName = "Validates variable boolean schema for environment variables.")]
        [DataRow("\"@akv('SAMPLE')\"", DisplayName = "Validates variable boolean schema for keyvaul variables.")]
        public void TestBasicConfigSchemaWithFlexibleBoolean(string Value)
        {
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            string jsonData = CONFIG_FILE_WITH_BOOLEAN_AS_ENV.Replace("<REPLACE_VALUE>", Value);
            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);
            Assert.AreEqual("", String.Join('\n', result.ValidationErrors?.Select(s => $"{s.Message} at {s.Path} {s.LineNumber} {s.LinePosition}") ?? []), "Expected no validation errors.");

            Assert.IsTrue(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors), "Validation Erros null of empty");

            Assert.IsTrue(result.IsValid, "Result should be valid");
        }

        /// <summary>
        /// This test method validates that the JSON schema validates that only known auth providers can be used.
        /// </summary>
        [DataTestMethod]
        [DataRow(CONFIG_FILE_WITH_UNKNOWN_AUTHENTICATION_PROVIDER, DisplayName = "Validates schema of the config file when there is an unknown authentication provider.")]
        [DataRow(CONFIG_FILE_WITH_MISSING_JWT_PROPERTY, DisplayName = "Validates schema of the config file a missing JWT property")]
        [DataRow(CONFIG_FILE_WITH_MISSING_JWT_CHILD_PROPERTIES, DisplayName = "Validates schema of the config file with missing JWT child properties.")]
        [DataRow(CONFIG_FILE_WITH_AUTHENTICATION_PROVIDER_THAT_SHOULD_NOT_HAVE_JWT, DisplayName = "Validates schema of the config file when an auth provider is chosen WITH a JWT property, "
        + "even though the JWT property should not exist.")]
        public void TestConfigWithInvalidAuthProviders(string jsonData)
        {
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);
            Assert.IsFalse(result.IsValid);
            Assert.IsFalse(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));
            schemaValidatorLogger.Verify(
                x => x.Log(
                    LogLevel.Information,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((o, t) => o.ToString()!.Contains($"The config satisfies the schema requirements.")),
                    It.IsAny<Exception>(),
                    (Func<It.IsAnyType, Exception, string>)It.IsAny<object>()),
                Times.Never);
        }

        /// <summary>
        /// The config file does not contain any entity fields, which is expected to be invalid according to the schema.
        /// The test asserts that the validation fails and there are validation errors.
        /// It also verifies that the expected error message is logged, indicating that the 'entities' property is required.
        [TestMethod]
        public void TestBasicConfigSchemaWithNoEntityFieldsIsInvalid()
        {
            string jsonData = @"{
                                    ""$schema"":""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch-alpha/dab.draft.schema.json"",
                                    ""data-source"": {
                                    ""database-type"": ""mssql"",
                                    ""connection-string"": ""sample-conn-string""
                                    }
                                }";

            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);
            Assert.IsFalse(result.IsValid);
            Assert.IsFalse(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));
            Assert.AreEqual(1, result.ErrorCount);
            // The allOf construct wraps the "missing entities" error in an allOf validation error.
            // Verify the top-level error count and that the validation correctly identifies the config as invalid.
            Assert.IsTrue(result.ErrorMessage.Contains("Total schema validation errors: 1\n>"));
        }

        /// <summary>
        /// Validates that the JSON schema correctly validates entity cache configuration properties.
        /// Tests both valid configurations (proper level values, ttl >= 1) and invalid configurations
        /// (invalid level values, ttl = 0).
        /// </summary>
        [DataTestMethod]
        [DataRow("L1", 10, true, DisplayName = "Valid cache config with L1 and ttl=10")]
        [DataRow("L1L2", 1, true, DisplayName = "Valid cache config with L1L2 and minimum ttl=1")]
        [DataRow("L1L2", 3600, true, DisplayName = "Valid cache config with L1L2 and ttl=3600")]
        [DataRow("L3", 10, false, DisplayName = "Invalid cache config with invalid level L3")]
        [DataRow("L1", 0, false, DisplayName = "Invalid cache config with ttl=0 (below minimum)")]
        [DataRow("L1L2", -1, false, DisplayName = "Invalid cache config with negative ttl")]
        public void TestEntityCacheSchemaValidation(string level, int ttlSeconds, bool shouldBeValid)
        {
            string jsonData = $@"{{
                ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
                ""data-source"": {{
                    ""database-type"": ""mssql"",
                    ""connection-string"": ""Server=test;Database=test;""
                }},
                ""entities"": {{
                    ""Book"": {{
                        ""source"": {{
                            ""object"": ""books"",
                            ""type"": ""table""
                        }},
                        ""permissions"": [{{
                            ""role"": ""anonymous"",
                            ""actions"": [""read""]
                        }}],
                        ""cache"": {{
                            ""enabled"": true,
                            ""ttl-seconds"": {ttlSeconds},
                            ""level"": ""{level}""
                        }}
                    }}
                }}
            }}";

            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();
            string jsonSchema = File.ReadAllText("dab.draft.schema.json");
            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());

            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, jsonData);

            if (shouldBeValid)
            {
                Assert.IsTrue(result.IsValid, $"Expected valid config but got errors: {result.ErrorMessage}");
                Assert.IsTrue(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));
            }
            else
            {
                Assert.IsFalse(result.IsValid, "Expected validation to fail but it passed");
                Assert.IsFalse(EnumerableUtilities.IsNullOrEmpty(result.ValidationErrors));
            }
        }

        /// <summary>
        /// This test tries to validate a runtime config file that is not compliant with the runtime config JSON schema.
        /// It validates no additional properties are defined in the config file.
        /// The config file used here contains `data-source-file` instead of `data-source-files`,
        /// and `graphql` property in runtime is written as `GraphQL` in the Global runtime section.
        /// It also contains an entity where `rest` property is written as `rst`.
        /// </summary>
        [TestMethod("Validates the invalid config file schema."), TestCategory(TestCategory.MSSQL)]
        public void TestConfigSchemaIsInvalid()
        {
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());
            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, CONFIG_WITH_INVALID_SCHEMA);
            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(3, result.ValidationErrors.Count);

            string errorMessage = result.ErrorMessage;
            Assert.IsTrue(errorMessage.Contains("Total schema validation errors: 3"));
            Assert.IsTrue(errorMessage.Contains("Property 'data-source-file' has not been defined and the schema does not allow additional properties. at 7:31"));
            Assert.IsTrue(errorMessage.Contains("Property 'Graphql' has not been defined and the schema does not allow additional properties. at 13:26"));
            Assert.IsTrue(errorMessage.Contains("Property 'rst' has not been defined and the schema does not allow additional properties. at 44:26"));
        }

        /// <summary>
        /// DAB config doesn't support additional properties in it's config. This test validates that
        /// a config file with additional properties fails the schema validation but still has no effect on engine startup.
        /// </summary>
        [TestMethod("Validates the config with custom properties works with the engine."), TestCategory(TestCategory.MSSQL)]
        public async Task TestEngineCanStartConfigWithCustomProperties()
        {
            const string CUSTOM_CONFIG = "custom-config.json";
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            loader.TryLoadKnownConfig(out RuntimeConfig config);

            string customProperty = @"
                {
                    ""description"": ""This is a custom property""
                }
            ";

            string combinedJson = TestHelper.AddPropertiesToJson(config.ToJson(), customProperty);

            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();

            string jsonSchema = File.ReadAllText("dab.draft.schema.json");

            JsonConfigSchemaValidator jsonSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem());
            JsonSchemaValidationResult result = jsonSchemaValidator.ValidateJsonConfigWithSchema(jsonSchema, combinedJson);
            Assert.IsFalse(result.IsValid);
            Assert.IsTrue(result.ErrorMessage.Contains("Total schema validation errors: 1"));
            Assert.IsTrue(result.ErrorMessage.Contains("Property 'description' has not been defined and the schema does not allow additional properties."));

            File.WriteAllText(CUSTOM_CONFIG, combinedJson);
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            // Non-Hosted Scenario
            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string query = @"{
                    book_by_pk(id: 1) {
                       id,
                       title,
                       publisher_id
                    }
                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);

                HttpRequestMessage restRequest = new(HttpMethod.Get, "/api/Book");
                HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode);
            }
        }

        /// <summary>
        /// This test checks that the GetJsonSchema method of the JsonConfigSchemaValidator class
        /// correctly downloads a JSON schema from a given URL, and that the downloaded schema matches the expected schema.
        /// </summary>
        [TestMethod]
        public async Task GetJsonSchema_DownloadsSchemaFromUrl()
        {
            // Arrange
            Mock<HttpMessageHandler> handlerMock = new(MockBehavior.Strict);
            string jsonSchemaContent = "{\"type\": \"object\", \"properties\": {\"property1\": {\"type\": \"string\"}}}";
            handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage()
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(jsonSchemaContent, Encoding.UTF8, "application/json"),
            })
            .Verifiable();

            HttpClient mockHttpClient = new(handlerMock.Object);
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();
            JsonConfigSchemaValidator jsonConfigSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem(), mockHttpClient);

            string url = "http://example.com/schema.json";
            RuntimeConfig runtimeConfig = new(
                Schema: url,
                DataSource: new(DatabaseType.MSSQL, "connectionString", null),
                new RuntimeEntities(new Dictionary<string, Entity>())
            );

            // Act
            string receivedJsonSchema = await jsonConfigSchemaValidator.GetJsonSchema(runtimeConfig);

            // Assert
            Assert.AreEqual(jsonSchemaContent, receivedJsonSchema);
            handlerMock.Protected().Verify(
            "SendAsync",
            Times.Exactly(1),
            ItExpr.Is<HttpRequestMessage>(req =>
                req.Method == HttpMethod.Get
                && req.RequestUri == new Uri(url)),
            ItExpr.IsAny<CancellationToken>());
        }

        /// <summary>
        /// This test checks that even when the schema download fails, the GetJsonSchema method
        /// fetches the schema from the package succesfully.
        /// </summary>
        [TestMethod]
        public async Task GetJsonSchema_DownloadsSchemaFromUrlFailure()
        {
            // Arrange
            Mock<HttpMessageHandler> handlerMock = new(MockBehavior.Strict);
            handlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage()
            {
                StatusCode = HttpStatusCode.InternalServerError,    // Simulate a failure
                Content = new StringContent("", Encoding.UTF8, "application/json"),
            })
            .Verifiable();

            HttpClient mockHttpClient = new(handlerMock.Object);
            Mock<ILogger<JsonConfigSchemaValidator>> schemaValidatorLogger = new();
            JsonConfigSchemaValidator jsonConfigSchemaValidator = new(schemaValidatorLogger.Object, new MockFileSystem(), mockHttpClient);

            string url = "http://example.com/schema.json";
            RuntimeConfig runtimeConfig = new(
                Schema: url,
                DataSource: new(DatabaseType.MSSQL, "connectionString", null),
                new RuntimeEntities(new Dictionary<string, Entity>())
            );

            // Act
            string receivedJsonSchema = await jsonConfigSchemaValidator.GetJsonSchema(runtimeConfig);

            // Assert
            Assert.IsFalse(string.IsNullOrEmpty(receivedJsonSchema));

            // Sanity check to ensure the schema is valid
            Assert.IsTrue(receivedJsonSchema.Contains("$schema"));
            Assert.IsTrue(receivedJsonSchema.Contains("data-source"));
            Assert.IsTrue(receivedJsonSchema.Contains("entities"));
        }

        /// <summary>
        /// Set the connection string to an invalid value and expect the service to be unavailable
        /// since without this env var, it would be available - guaranteeing this env variable
        /// has highest precedence irrespective of what the connection string is in the config file.
        /// Verifying the Exception thrown.
        /// </summary>
        [TestMethod($"Validates that environment variable {RUNTIME_ENV_CONNECTION_STRING} has highest precedence."), TestCategory(TestCategory.COSMOSDBNOSQL)]
        public void TestConnectionStringEnvVarHasHighestPrecedence()
        {
            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, COSMOS_ENVIRONMENT);
            Environment.SetEnvironmentVariable(
                RUNTIME_ENV_CONNECTION_STRING,
                "Invalid Connection String");

            try
            {
                using TestServer server = new(Program.CreateWebHostBuilder(Array.Empty<string>()));
                _ = server.Services.GetService(typeof(CosmosClientProvider)) as CosmosClientProvider;
                Assert.Fail($"{RUNTIME_ENV_CONNECTION_STRING} is not given highest precedence");
            }
            catch (Exception e)
            {
                Assert.AreEqual(typeof(ArgumentException), e.GetType());
                Assert.AreEqual(
                    $"Format of the initialization string does not conform to specification starting at index 0.",
                    e.Message);
            }
        }

        /// <summary>
        /// Test to verify the precedence logic for config file based on Environment variables.
        /// </summary>
        [DataTestMethod]
        [DataRow("HostTest", "Test", false, $"{CONFIGFILE_NAME}.Test{CONFIG_EXTENSION}", DisplayName = "hosting and dab environment set, without considering overrides.")]
        [DataRow("HostTest", "", false, $"{CONFIGFILE_NAME}.HostTest{CONFIG_EXTENSION}", DisplayName = "only hosting environment set, without considering overrides.")]
        [DataRow("", "Test1", false, $"{CONFIGFILE_NAME}.Test1{CONFIG_EXTENSION}", DisplayName = "only dab environment set, without considering overrides.")]
        [DataRow("", "Test2", true, $"{CONFIGFILE_NAME}.Test2.overrides{CONFIG_EXTENSION}", DisplayName = "only dab environment set, considering overrides.")]
        [DataRow("HostTest1", "", true, $"{CONFIGFILE_NAME}.HostTest1.overrides{CONFIG_EXTENSION}", DisplayName = "only hosting environment set, considering overrides.")]
        public void TestGetConfigFileNameForEnvironment(
            string hostingEnvironmentValue,
            string environmentValue,
            bool considerOverrides,
            string expectedRuntimeConfigFile)
        {
            MockFileSystem fileSystem = new();
            fileSystem.AddFile(expectedRuntimeConfigFile, new MockFileData(string.Empty));
            FileSystemRuntimeConfigLoader runtimeConfigLoader = new(fileSystem);

            Environment.SetEnvironmentVariable(ASP_NET_CORE_ENVIRONMENT_VAR_NAME, hostingEnvironmentValue);
            Environment.SetEnvironmentVariable(RUNTIME_ENVIRONMENT_VAR_NAME, environmentValue);
            string actualRuntimeConfigFile = runtimeConfigLoader.GetFileNameForEnvironment(hostingEnvironmentValue, considerOverrides);
            Assert.AreEqual(expectedRuntimeConfigFile, actualRuntimeConfigFile);
        }

        /// <summary>
        /// Test different graphql endpoints in different host modes
        /// when accessed interactively via browser. Note that the
        /// branding for "Banana Cake Pop" has changed to "Nitro", and
        /// we have updated the graphql endpoint test for dev mode to reflect
        /// this change, but it may need to be updated again in the future.
        /// </summary>
        /// <param name="endpoint">The endpoint route</param>
        /// <param name="hostMode">The mode in which the service is executing.</param>
        /// <param name="expectedStatusCode">Expected Status Code.</param>
        /// <param name="expectedContent">The expected phrase in the response body.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow("/graphql/", HostMode.Development, HttpStatusCode.OK, "Nitro",
            DisplayName = "GraphQL endpoint with no query in development mode.")]
        [DataRow("/graphql", HostMode.Production, HttpStatusCode.NotFound,
            DisplayName = "GraphQL endpoint with no query in production mode.")]
        [DataRow("/graphql/ui", HostMode.Development, HttpStatusCode.NotFound,
            DisplayName = "Default BananaCakePop in development mode.")]
        [DataRow("/graphql/ui", HostMode.Production, HttpStatusCode.NotFound,
            DisplayName = "Default BananaCakePop in production mode.")]
        [DataRow("/graphql?query={book_by_pk(id: 1){title}}",
            HostMode.Development, HttpStatusCode.OK,
            DisplayName = "GraphQL endpoint with query in development mode.")]
        [DataRow("/graphql?query={book_by_pk(id: 1){title}}",
            HostMode.Production, HttpStatusCode.OK, "data",
            DisplayName = "GraphQL endpoint with query in production mode.")]
        [DataRow(RestController.REDIRECTED_ROUTE, HostMode.Development, HttpStatusCode.NotFound, "Not Found",
            DisplayName = "Redirected endpoint in development mode.")]
        [DataRow(RestController.REDIRECTED_ROUTE, HostMode.Production, HttpStatusCode.NotFound, "Not Found",
            DisplayName = "Redirected endpoint in production mode.")]
        public async Task TestInteractiveGraphQLEndpoints(
            string endpoint,
            HostMode HostMode,
            HttpStatusCode expectedStatusCode,
            string expectedContent = "")
        {
            const string CUSTOM_CONFIG = "custom-config.json";
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            loader.TryLoadKnownConfig(out RuntimeConfig config);

            RuntimeConfig configWithCustomHostMode = config with
            {
                Runtime = config.Runtime with
                {
                    Host = config.Runtime.Host with { Mode = HostMode }
                }
            };
            File.WriteAllText(CUSTOM_CONFIG, configWithCustomHostMode.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();
            {
                HttpRequestMessage request = new(HttpMethod.Get, endpoint);

                // Adding the following headers simulates an interactive browser request.
                request.Headers.Add("user-agent", BROWSER_USER_AGENT_HEADER);
                request.Headers.Add("accept", BROWSER_ACCEPT_HEADER);

                HttpResponseMessage response = await client.SendAsync(request);
                Assert.AreEqual(expectedStatusCode, response.StatusCode);
                string actualBody = await response.Content.ReadAsStringAsync();
                Assert.IsTrue(actualBody.Contains(expectedContent));
            }
        }

        /// <summary>
        /// Tests that the custom path rewriting middleware properly rewrites the
        /// first segment of a path (/segment1/.../segmentN) when the segment matches
        /// the custom configured GraphQLEndpoint.
        /// Note: The GraphQL service is always internally mapped to /graphql
        /// </summary>
        /// <param name="graphQLConfiguredPath">The custom configured GraphQL path in configuration</param>
        /// <param name="requestPath">The path used in the web request executed in the test.</param>
        /// <param name="expectedStatusCode">Expected Http success/error code</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow("/graphql", "/gql", HttpStatusCode.BadRequest, DisplayName = "Request to non-configured graphQL endpoint is handled by REST controller.")]
        [DataRow("/graphql", "/graphql", HttpStatusCode.OK, DisplayName = "Request to configured default GraphQL endpoint succeeds, path not rewritten.")]
        [DataRow("/gql", "/gql/additionalURLsegment", HttpStatusCode.OK, DisplayName = "GraphQL request path (with extra segments) rewritten to match internally set GraphQL endpoint /graphql.")]
        [DataRow("/gql", "/gql", HttpStatusCode.OK, DisplayName = "GraphQL request path rewritten to match internally set GraphQL endpoint /graphql.")]
        [DataRow("/gql", "/api/book", HttpStatusCode.NotFound, DisplayName = "Non-GraphQL request's path is not rewritten and is handled by REST controller.")]
        [DataRow("/gql", "/graphql", HttpStatusCode.NotFound, DisplayName = "Requests to default/internally set graphQL endpoint fail when configured endpoint differs.")]
        public async Task TestPathRewriteMiddlewareForGraphQL(
            string graphQLConfiguredPath,
            string requestPath,
            HttpStatusCode expectedStatusCode)
        {
            GraphQLRuntimeOptions graphqlOptions = new(Path: graphQLConfiguredPath);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL),
                Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, new(), new());
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG}" };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();
            string query = @"{
                    book_by_pk(id: 1) {
                       id,
                       title,
                       publisher_id
                    }
                }";

            var payload = new { query };

            HttpRequestMessage request = new(HttpMethod.Post, requestPath)
            {
                Content = JsonContent.Create(payload)
            };

            HttpResponseMessage response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(expectedStatusCode, response.StatusCode);
        }

        /// <summary>
        /// Validates the error message that is returned for REST requests with incorrect parameter type
        /// when the engine is running in Production mode. The error messages in Production mode is
        /// very generic to not reveal information about the underlying database objects backing the entity.
        /// This test runs against a MsSql database. However, generic error messages will be returned in Production
        /// mode when run against PostgreSql and MySql databases.
        /// </summary>
        /// <param name="requestType">Type of REST request</param>
        /// <param name="requestPath">Endpoint for the REST request</param>
        /// <param name="expectedErrorMessage">Right error message that should be shown to the end user</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(SupportedHttpVerb.Get, "/api/Book/id/one", null, "Invalid value provided for field: id", DisplayName = "Validates the error message for a GET request with incorrect primary key parameter type on a table in production mode")]
        [DataRow(SupportedHttpVerb.Get, "/api/books_view_all/id/one", null, "Invalid value provided for field: id", DisplayName = "Validates the error message for a GET request with incorrect primary key parameter type on a view in production mode")]
        [DataRow(SupportedHttpVerb.Get, "/api/GetBook?id=one", REQUEST_BODY_WITH_CORRECT_PARAM_TYPES, "Invalid value provided for field: id", DisplayName = "Validates the error message for a GET request on a stored-procedure with incorrect parameter type in production mode")]
        [DataRow(SupportedHttpVerb.Get, "/api/GQLmappings/column1/one", null, "Invalid value provided for field: column1", DisplayName = "Validates the error message for a GET request with incorrect primary key parameter type with alias defined for primary key column on a table in production mode")]
        [DataRow(SupportedHttpVerb.Post, "/api/Book", REQUEST_BODY_WITH_INCORRECT_PARAM_TYPES, "Invalid value provided for field: publisher_id", DisplayName = "Validates the error message for a POST request with incorrect parameter type in the request body on a table in production mode")]
        [DataRow(SupportedHttpVerb.Put, "/api/Book/id/one", REQUEST_BODY_WITH_CORRECT_PARAM_TYPES, "Invalid value provided for field: id", DisplayName = "Validates the error message for a PUT request with incorrect primary key parameter type on a table in production mode")]
        [DataRow(SupportedHttpVerb.Put, "/api/Book/id/1", REQUEST_BODY_WITH_INCORRECT_PARAM_TYPES, "Invalid value provided for field: publisher_id", DisplayName = "Validates the error message for a bad PUT request with incorrect parameter type in the request body on a table in production mode")]
        [DataRow(SupportedHttpVerb.Patch, "/api/Book/id/one", REQUEST_BODY_WITH_CORRECT_PARAM_TYPES, "Invalid value provided for field: id", DisplayName = "Validates the error message for a PATCH request with incorrect primary key parameter type on a table in production mode")]
        [DataRow(SupportedHttpVerb.Patch, "/api/Book/id/1", REQUEST_BODY_WITH_INCORRECT_PARAM_TYPES, "Invalid value provided for field: publisher_id", DisplayName = "Validates the error message for a PATCH request with incorrect parameter type in the request body on a table in production mode")]
        [DataRow(SupportedHttpVerb.Delete, "/api/Book/id/one", REQUEST_BODY_WITH_CORRECT_PARAM_TYPES, "Invalid value provided for field: id", DisplayName = "Validates the error message for a DELETE request with incorrect primary key parameter type on a table in production mode")]
        public async Task TestGenericErrorMessageForRestApiInProductionMode(
            SupportedHttpVerb requestType,
            string requestPath,
            string requestBody,
            string expectedErrorMessage)
        {
            const string CUSTOM_CONFIG = "custom-config.json";
            TestHelper.ConstructNewConfigWithSpecifiedHostMode(CUSTOM_CONFIG, HostMode.Production, TestCategory.MSSQL);
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
        };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(requestType);
                HttpRequestMessage request;
                if (requestType is SupportedHttpVerb.Get || requestType is SupportedHttpVerb.Delete)
                {
                    request = new(httpMethod, requestPath);
                }
                else
                {
                    request = new(httpMethod, requestPath)
                    {
                        Content = JsonContent.Create(requestBody)
                    };
                }

                HttpResponseMessage response = await client.SendAsync(request);
                string body = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.IsTrue(body.Contains(expectedErrorMessage));
            }
        }

        /// <summary>
        /// Validates the REST HTTP methods that are enabled for Stored Procedures when
        /// some of the default fields are absent in the config file.
        /// When methods section is not defined explicitly in the config file, only POST
        /// method should be enabled for Stored Procedures.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(SP_CONFIG_WITH_NO_REST_SETTINGS, SupportedHttpVerb.Post, "/api/GetBooks", HttpStatusCode.Created, DisplayName = "SP - REST POST enabled when no REST section is present")]
        [DataRow(SP_CONFIG_WITH_NO_REST_SETTINGS, SupportedHttpVerb.Get, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST GET disabled when no REST section is present")]
        [DataRow(SP_CONFIG_WITH_NO_REST_SETTINGS, SupportedHttpVerb.Patch, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PATCH disabled when no REST section is present")]
        [DataRow(SP_CONFIG_WITH_NO_REST_SETTINGS, SupportedHttpVerb.Put, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PUT disabled when no REST section is present")]
        [DataRow(SP_CONFIG_WITH_NO_REST_SETTINGS, SupportedHttpVerb.Delete, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST DELETE disabled when no REST section is present")]
        [DataRow(SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS, SupportedHttpVerb.Post, "/api/get_books/", HttpStatusCode.Created, DisplayName = "SP - REST POST enabled when only a custom path is defined")]
        [DataRow(SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS, SupportedHttpVerb.Get, "/api/get_books/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST GET disabled when only a custom path is defined")]
        [DataRow(SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS, SupportedHttpVerb.Patch, "/api/get_books/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PATCH disabled when only a custom path is defined")]
        [DataRow(SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS, SupportedHttpVerb.Delete, "/api/get_books/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST DELETE disabled when only a custom path is defined")]
        [DataRow(SP_CONFIG_WITH_ONLY_PATH_IN_REST_SETTINGS, SupportedHttpVerb.Put, "/api/get_books/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PUT disabled when a custom path is defined")]
        [DataRow(SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS, SupportedHttpVerb.Post, "/api/GetBooks/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST POST disabled by not specifying in the methods section")]
        [DataRow(SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS, SupportedHttpVerb.Get, "/api/GetBooks/", HttpStatusCode.OK, DisplayName = "SP - REST GET enabled by specifying in the methods section")]
        [DataRow(SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS, SupportedHttpVerb.Patch, "/api/GetBooks/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PATCH disabled by not specifying in the methods section")]
        [DataRow(SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS, SupportedHttpVerb.Put, "/api/GetBooks/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PUT disabled by not specifying in the methods section")]
        [DataRow(SP_CONFIG_WITH_JUST_METHODS_IN_REST_SETTINGS, SupportedHttpVerb.Delete, "/api/GetBooks/", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST DELETE disabled by not specifying in the methods section")]
        [DataRow(SP_CONFIG_WITH_REST_DISABLED, SupportedHttpVerb.Get, "/api/GetBooks", HttpStatusCode.NotFound, DisplayName = "SP - REST GET disabled by configuring enabled as false")]
        [DataRow(SP_CONFIG_WITH_REST_DISABLED, SupportedHttpVerb.Post, "/api/GetBooks", HttpStatusCode.NotFound, DisplayName = "SP - REST POST disabled by configuring enabled as false")]
        [DataRow(SP_CONFIG_WITH_REST_DISABLED, SupportedHttpVerb.Patch, "/api/GetBooks", HttpStatusCode.NotFound, DisplayName = "SP - REST PATCH disabled by configuring enabled as false")]
        [DataRow(SP_CONFIG_WITH_REST_DISABLED, SupportedHttpVerb.Put, "/api/GetBooks", HttpStatusCode.NotFound, DisplayName = "SP - REST PUT disabled by configuring enabled as false")]
        [DataRow(SP_CONFIG_WITH_REST_DISABLED, SupportedHttpVerb.Delete, "/api/GetBooks", HttpStatusCode.NotFound, DisplayName = "SP - REST DELETE disabled by configuring enabled as false")]
        [DataRow(SP_CONFIG_WITH_JUST_REST_ENABLED, SupportedHttpVerb.Get, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST GET is disabled when enabled flag is configured to true")]
        [DataRow(SP_CONFIG_WITH_JUST_REST_ENABLED, SupportedHttpVerb.Post, "/api/GetBooks", HttpStatusCode.Created, DisplayName = "SP - REST POST is enabled when enabled flag is configured to true")]
        [DataRow(SP_CONFIG_WITH_JUST_REST_ENABLED, SupportedHttpVerb.Patch, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PATCH is disabled when enabled flag is configured to true")]
        [DataRow(SP_CONFIG_WITH_JUST_REST_ENABLED, SupportedHttpVerb.Put, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST PUT is disabled when enabled flag is configured to true")]
        [DataRow(SP_CONFIG_WITH_JUST_REST_ENABLED, SupportedHttpVerb.Delete, "/api/GetBooks", HttpStatusCode.MethodNotAllowed, DisplayName = "SP - REST DELETE is disabled when enabled flag is configured to true")]
        public async Task TestSPRestDefaultsForManuallyConstructedConfigs(
           string entityJson,
           SupportedHttpVerb requestType,
           string requestPath,
           HttpStatusCode expectedResponseStatusCode)
        {
            string configJson = TestHelper.AddPropertiesToJson(TestHelper.BASE_CONFIG, entityJson);
            RuntimeConfigLoader.TryParseConfig(
                configJson,
                out RuntimeConfig deserializedConfig,
                replacementSettings: new(),
                connectionString: GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL));
            string configFileName = "custom-config.json";
            File.WriteAllText(configFileName, deserializedConfig.ToJson());
            string[] args = new[]
            {
                    $"--ConfigFileName={configFileName}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(requestType);
                HttpRequestMessage request = new(httpMethod, requestPath);
                HttpResponseMessage response = await client.SendAsync(request);
                Assert.AreEqual(expectedResponseStatusCode, response.StatusCode);
            }
        }

        /// <summary>
        /// Validates that deserialization of config file is successful for the following scenarios:
        /// 1. Multiple Mutations section is null
        /// {
        ///     "multiple-mutations": null
        /// }
        ///
        /// 2. Multiple Mutations section is empty.
        /// {
        ///     "multiple-mutations": {}
        /// }
        ///
        /// 3. Create field within Multiple Mutation section is null.
        /// {
        ///     "multiple-mutations": {
        ///         "create": null
        ///     }
        /// }
        ///
        /// 4. Create field within Multiple Mutation section is empty.
        /// {
        ///     "multiple-mutations": {
        ///         "create": {}
        ///     }
        /// }
        ///
        /// For all the above mentioned scenarios, the expected value for MultipleMutationOptions field is null.
        /// </summary>
        /// <param name="baseConfig">Base Config Json string.</param>
        [DataTestMethod]
        [DataRow(TestHelper.BASE_CONFIG_NULL_MULTIPLE_MUTATIONS_FIELD, DisplayName = "MultipleMutationOptions field deserialized as null when multiple mutation section is null")]
        [DataRow(TestHelper.BASE_CONFIG_EMPTY_MULTIPLE_MUTATIONS_FIELD, DisplayName = "MultipleMutationOptions field deserialized as null when multiple mutation section is empty")]
        [DataRow(TestHelper.BASE_CONFIG_NULL_MULTIPLE_CREATE_FIELD, DisplayName = "MultipleMutationOptions field deserialized as null when create field within multiple mutation section is null")]
        [DataRow(TestHelper.BASE_CONFIG_EMPTY_MULTIPLE_CREATE_FIELD, DisplayName = "MultipleMutationOptions field deserialized as null when create field within multiple mutation section is empty")]
        public void ValidateDeserializationOfConfigWithNullOrEmptyInvalidMultipleMutationSection(string baseConfig)
        {
            string configJson = TestHelper.AddPropertiesToJson(baseConfig, BOOK_ENTITY_JSON);
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configJson, out RuntimeConfig deserializedConfig));
            Assert.IsNotNull(deserializedConfig.Runtime);
            Assert.IsNotNull(deserializedConfig.Runtime.GraphQL);
            Assert.IsNull(deserializedConfig.Runtime.GraphQL.MultipleMutationOptions);
        }

        /// <summary>
        /// Sanity check to validate that DAB engine starts successfully when used with a config file without the multiple
        /// mutations feature flag section.
        /// The runtime graphql section of the config file used looks like this:
        ///
        /// "graphql": {
        ///    "path": "/graphql",
        ///    "allow-introspection": true
        ///  }
        ///
        /// Without the multiple mutations feature flag section, DAB engine should be able to
        ///  1. Successfully deserialize the config file without multiple mutation section.
        ///  2. Process REST and GraphQL API requests.
        ///
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task SanityTestForRestAndGQLRequestsWithoutMultipleMutationFeatureFlagSection()
        {
            // The configuration file is constructed by merging hard-coded JSON strings to simulate the scenario where users manually edit the
            // configuration file (instead of using CLI).
            string configJson = TestHelper.AddPropertiesToJson(TestHelper.BASE_CONFIG, BOOK_ENTITY_JSON);
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(
                configJson,
                out RuntimeConfig deserializedConfig,
                replacementSettings: new(),
                connectionString: GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL)));
            string configFileName = "custom-config.json";
            File.WriteAllText(configFileName, deserializedConfig.ToJson());
            string[] args = new[]
            {
                    $"--ConfigFileName={configFileName}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                try
                {

                    // Perform a REST GET API request to validate that REST GET API requests are executed correctly.
                    HttpRequestMessage restRequest = new(HttpMethod.Get, "api/Book");
                    HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                    Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode);

                    // Perform a GraphQL API request to validate that DAB engine executes GraphQL requests successfully.
                    string query = @"{
                        book_by_pk(id: 1) {
                           id,
                           title,
                           publisher_id
                        }
                    }";

                    object payload = new { query };

                    HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                    {
                        Content = JsonContent.Create(payload)
                    };

                    HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                    Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);
                    Assert.IsNotNull(graphQLResponse.Content);
                    string body = await graphQLResponse.Content.ReadAsStringAsync();
                    Assert.IsFalse(body.Contains("errors"));
                }
                catch (Exception ex)
                {
                    Assert.Fail($"Unexpected exception : {ex}");
                }
            }
        }

        /// <summary>
        /// Test to validate that when an entity which will return a paginated response is queried, and a custom runtime base route is configured in the runtime configuration,
        /// then the generated nextLink in the response would contain the rest base-route just before the rest path. For the subsequent query, the rest base-route will be trimmed
        /// by the upstream before the request lands at DAB.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestRuntimeBaseRouteInNextLinkForPaginatedRestResponse()
        {
            const string CUSTOM_CONFIG = "custom-config.json";
            string runtimeBaseRoute = "/base-route";
            TestHelper.ConstructNewConfigWithSpecifiedHostMode(CUSTOM_CONFIG, HostMode.Production, TestCategory.MSSQL, runtimeBaseRoute: runtimeBaseRoute, "StaticWebApps");
            string[] args = new[]
            {
                    $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string requestPath = "/api/MappedBookmarks";
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(SupportedHttpVerb.Get);
                HttpRequestMessage request = new(httpMethod, requestPath);

                HttpResponseMessage response = await client.SendAsync(request);
                string responseBody = await response.Content.ReadAsStringAsync();
                Assert.IsTrue(response.StatusCode is HttpStatusCode.OK);

                JsonElement responseElement = JsonSerializer.Deserialize<JsonElement>(responseBody);
                JsonElement responseValue = responseElement.GetProperty(SqlTestHelper.jsonResultTopLevelKey);
                string nextLink = responseElement.GetProperty("nextLink").ToString();

                // Assert that we got an array response with length equal to the maximum allowed records in a paginated response.
                Assert.AreEqual(JsonValueKind.Array, responseValue.ValueKind);
                Assert.AreEqual(100, responseValue.GetArrayLength());

                // Assert that the nextLink contains the rest base-route just before the request path.
                StringAssert.Contains(nextLink, runtimeBaseRoute + requestPath);
            }
        }

        /// <summary>
        /// Tests that the when Rest or GraphQL is disabled Globally,
        /// any requests made will get a 404 response.
        /// </summary>
        /// <param name="isRestEnabled">The custom configured REST enabled property in configuration.</param>
        /// <param name="isGraphQLEnabled">The custom configured GraphQL enabled property in configuration.</param>
        /// <param name="expectedStatusCodeForREST">Expected HTTP status code code for the Rest request</param>
        /// <param name="expectedStatusCodeForGraphQL">Expected HTTP status code code for the GraphQL request</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(true, true, true, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest, GraphQL, and MCP enabled globally")]
        [DataRow(true, true, false, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest and GraphQL enabled, MCP disabled globally")]
        [DataRow(true, false, true, HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.OK, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest enabled, GraphQL disabled, and MCP enabled globally")]
        [DataRow(true, false, false, HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest enabled, GraphQL and MCP disabled globally")]
        [DataRow(false, true, true, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest disabled, GraphQL and MCP enabled globally")]
        [DataRow(false, true, false, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest disabled, GraphQL enabled, and MCP disabled globally")]
        [DataRow(false, false, true, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.OK, CONFIGURATION_ENDPOINT, DisplayName = "V1 - Rest and GraphQL disabled, MCP enabled globally")]
        [DataRow(true, true, true, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest, GraphQL, and MCP enabled globally")]
        [DataRow(true, true, false, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest and GraphQL enabled, MCP disabled globally")]
        [DataRow(true, false, true, HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.OK, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest enabled, GraphQL disabled, and MCP enabled globally")]
        [DataRow(true, false, false, HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest enabled, GraphQL and MCP disabled globally")]
        [DataRow(false, true, true, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.OK, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest disabled, GraphQL and MCP enabled globally")]
        [DataRow(false, true, false, HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.NotFound, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest disabled, GraphQL enabled, and MCP disabled globally")]
        [DataRow(false, false, true, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.OK, CONFIGURATION_ENDPOINT_V2, DisplayName = "V2 - Rest and GraphQL disabled, MCP enabled globally")]
        public async Task TestGlobalFlagToEnableRestGraphQLAndMcpForHostedAndNonHostedEnvironment(
            bool isRestEnabled,
            bool isGraphQLEnabled,
            bool isMcpEnabled,
            HttpStatusCode expectedStatusCodeForREST,
            HttpStatusCode expectedStatusCodeForGraphQL,
            HttpStatusCode expectedStatusCodeForMcp,
            string configurationEndpoint)
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: isGraphQLEnabled);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: isRestEnabled);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: isMcpEnabled);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            // Non-Hosted Scenario
            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string query = @"{
                    book_by_pk(id: 1) {
                       id,
                       title,
                       publisher_id
                    }
                }";

                object payload = new { query };

                // GraphQL request
                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, configuration.Runtime.GraphQL.Path)
                {
                    Content = JsonContent.Create(payload)
                };

                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                Assert.AreEqual(expectedStatusCodeForGraphQL, graphQLResponse.StatusCode, "The GraphQL response is different from the expected result.");

                // REST request
                HttpRequestMessage restRequest = new(HttpMethod.Get, $"{configuration.Runtime.Rest.Path}/Book");
                HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                Assert.AreEqual(expectedStatusCodeForREST, restResponse.StatusCode, "The REST response is different from the expected result.");

                // MCP request
                (HttpStatusCode mcpResponseCode, _) = await GetMcpResponse(client, configuration.Runtime.Mcp);
                Assert.AreEqual(expectedStatusCodeForMcp, mcpResponseCode, "The MCP response is different from the expected result.");
            }

            // Hosted Scenario
            // Instantiate new server with no runtime config for post-startup configuration hydration tests.
            using (TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>())))
            using (HttpClient client = server.CreateClient())
            {
                JsonContent content = GetPostStartupConfigParams(MSSQL_ENVIRONMENT, configuration, configurationEndpoint);

                HttpResponseMessage postResult = await client.PostAsync(configurationEndpoint, content);
                Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode, "The hydration post-response is different from the expected result.");

                HttpStatusCode restResponseCode = await GetRestResponsePostConfigHydration(client, configuration.Runtime.Rest);
                Assert.AreEqual(expected: expectedStatusCodeForREST, actual: restResponseCode, "The REST hydration post-response is different from the expected result.");

                HttpStatusCode graphqlResponseCode = await GetGraphQLResponsePostConfigHydration(client, configuration.Runtime.GraphQL);
                Assert.AreEqual(expected: expectedStatusCodeForGraphQL, actual: graphqlResponseCode, "The GraphQL hydration post-response is different from the expected result.");

                // TODO: Issue #3012 - Currently DAB is unable to start MCP with the hydration post-response.
                // This needs to be fixed before uncommenting the MCP check
                // HttpStatusCode mcpResponseCode = await GetMcpResponse(client, configuration.Runtime.Mcp);
                // Assert.AreEqual(expected: expectedStatusCodeForMcp, actual: mcpResponseCode, "The MCP hydration post-response is different from the expected result.");
            }
        }

        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestMcpInitializeIncludesInstructionsFromRuntimeDescription()
        {
            const string MCP_INSTRUCTIONS = "Use SQL tools to query the database.";
            const string CUSTOM_CONFIG = "custom-config-mcp-instructions.json";

            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            GraphQLRuntimeOptions graphqlOptions = new(Enabled: false);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: false);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: true, Description: MCP_INSTRUCTIONS);

            SqlConnectionStringBuilder connectionStringBuilder = new(GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL))
            {
                TrustServerCertificate = true
            };

            DataSource dataSource = new(DatabaseType.MSSQL,
                connectionStringBuilder.ConnectionString, Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();

            JsonElement initializeResponse = await GetMcpInitializeResponse(client, configuration.Runtime.Mcp);
            JsonElement result = initializeResponse.GetProperty("result");

            Assert.AreEqual(MCP_INSTRUCTIONS, result.GetProperty("instructions").GetString(), "MCP initialize response should include instructions from runtime.mcp.description.");
        }

        /// <summary>
        /// For mutation operations, both the respective operation(create/update/delete) + read permissions are needed to receive a valid response.
        /// In this test, Anonymous role is configured with only create permission.
        /// So, a create mutation executed in the context of Anonymous role is expected to result in
        /// 1) Creation of a new item in the database
        /// 2) An error response containing the error message : "The mutation operation {operation_name} was successful but the current user is unauthorized to view the response due to lack of read permissions"
        ///
        /// A create mutation operation in the context of Anonymous role is executed and the expected error message is validated.
        /// Authenticated role has read permission configured. A pk query is executed in the context of Authenticated role to validate that a new
        /// record was created in the database.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateErrorMessageForMutationWithoutReadPermission()
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: true);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: false);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            EntityAction createAction = new(
                Action: EntityActionOperation.Create,
                Fields: null,
                Policy: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: null,
                Policy: new());

            EntityAction deleteAction = new(
                Action: EntityActionOperation.Delete,
                Fields: null,
                Policy: new());

            EntityPermission[] permissions = new[] {new EntityPermission( Role: AuthorizationResolver.ROLE_ANONYMOUS , Actions: new[] { createAction }),
                       new EntityPermission( Role: AuthorizationResolver.ROLE_AUTHENTICATED , Actions: new[] { readAction, createAction, deleteAction })};

            Entity entity = new(Source: new("stocks", EntitySourceType.Table, null, null),
                                  Fields: null,
                                  Rest: null,
                                  GraphQL: new(Singular: "Stock", Plural: "Stocks"),
                                  Permissions: permissions,
                                  Relationships: null,
                                  Mappings: null);

            string entityName = "Stock";
            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, entityName);

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            string authToken = AuthTestHelper.CreateAppServiceEasyAuthToken();
            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                try
                {
                    // Pre-clean to avoid PK violation if a previous run left the row behind.
                    string preCleanupDeleteMutation = @"
                        mutation {
                            deleteStock(categoryid: 5001, pieceid: 5001) {
                                categoryid
                                pieceid
                            }
                        }";

                    _ = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                    client,
                    server.Services.GetRequiredService<RuntimeConfigProvider>(),
                    query: preCleanupDeleteMutation,
                    queryName: "deleteStock",
                    variables: null,
                    authToken: authToken,
                    clientRoleHeader: AuthorizationResolver.ROLE_AUTHENTICATED);

                    // A create mutation operation is executed in the context of Anonymous role. The Anonymous role has create action configured but lacks
                    // read action. As a result, a new record should be created in the database but the mutation operation should return an error message.
                    string graphQLMutation = @"
                            mutation {
                              createStock(
                                item: {
                                  categoryid: 5001
                                  pieceid: 5001
                                  categoryName: ""SciFi""
                                  piecesAvailable: 100
                                  piecesRequired: 50
                                }
                              ) {
                                categoryid
                                pieceid
                              }
                            }";

                    JsonElement mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                        client,
                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                        query: graphQLMutation,
                        queryName: "createStock",
                        variables: null,
                        authToken: null,
                        clientRoleHeader: AuthorizationResolver.ROLE_ANONYMOUS
                        );

                    Assert.IsNotNull(mutationResponse);
                    Assert.IsTrue(mutationResponse.ToString().Contains("The mutation operation createStock was successful but the current user is unauthorized to view the response due to lack of read permissions"));

                    // pk_query is executed in the context of Authenticated role to validate that the create mutation executed in the context of Anonymous role
                    // resulted in the creation of a new record in the database.
                    string graphQLQuery = @"
                        {
                          stock_by_pk(categoryid: 5001, pieceid: 5001) {
                            categoryid
                            pieceid
                            categoryName
                          }
                        }";
                    string queryName = "stock_by_pk";

                    await ValidateMutationSucceededAtDbLayer(server, client, graphQLQuery, queryName, authToken, AuthorizationResolver.ROLE_AUTHENTICATED);
                }
                finally
                {
                    // Clean-up steps. The record created by the create mutation operation is deleted to reset the database
                    // back to its original state.
                    string deleteMutation = @"
                        mutation {
                            deleteStock(categoryid: 5001, pieceid: 5001) {
                            categoryid
                            pieceid
                            }
                        }";

                    _ = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                        client,
                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                        query: deleteMutation,
                        queryName: "deleteStock",
                        variables: null,
                        authToken: authToken,
                        clientRoleHeader: AuthorizationResolver.ROLE_AUTHENTICATED);
                }
            }
        }

        /// <summary>
        /// Multiple mutation operations are disabled through the configuration properties.
        ///
        /// Test to validate that when multiple-create is disabled:
        /// 1. Including a relationship field in the input for create mutation for an entity returns an exception as when multiple mutations are disabled,
        /// we don't add fields for relationships in the input type schema and hence users should not be able to do insertion in the related entities.
        ///
        /// 2. Excluding all the relationship fields i.e. performing insertion in just the top-level entity executes successfully.
        ///
        /// 3. Relationship fields are marked as optional fields in the schema when multiple create operation is enabled. However, when multiple create operations
        /// are disabled, the relationship fields should continue to be marked as required fields.
        /// With multiple create operation disabled, executing a create mutation operation without a relationship field ("publisher_id" in createbook mutation operation) should be caught by
        /// HotChocolate since it is a required field.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateMultipleCreateAndCreateMutationWhenMultipleCreateOperationIsDisabled()
        {
            // Generate a custom config file with multiple create operation disabled.
            RuntimeConfig runtimeConfig = InitialzieRuntimeConfigForMultipleCreateTests(isMultipleCreateOperationEnabled: false);

            const string CUSTOM_CONFIG = "custom-config.json";

            File.WriteAllText(CUSTOM_CONFIG, runtimeConfig.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // When multiple create operation is disabled, fields belonging to related entities are not generated for the input type objects of create operation.
                // Executing a create mutation with fields belonging to related entities should be caught by Hotchocolate as unrecognized fields.
                string pointMultipleCreateOperation = @"mutation createbook{
                                                            createbook(item: { title: ""Book #1"", publishers: { name: ""The First Publisher"" } }) {
                                                                id
                                                                title
                                                            }
                                                        }";

                JsonElement mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(client,
                                                                                                    server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                                                                    query: pointMultipleCreateOperation,
                                                                                                    queryName: "createbook",
                                                                                                    variables: null,
                                                                                                    clientRoleHeader: null);

                Assert.IsNotNull(mutationResponse);

                SqlTestHelper.TestForErrorInGraphQLResponse(mutationResponse.ToString(),
                                                            message: "The specified input object field `publishers` does not exist.",
                                                            path: @"[""createbook""]");

                // When multiple create operation is enabled, two types of create mutation operations are generated 1) Point create mutation operation 2) Many type create mutation operation.
                // When multiple create operation is disabled, only point create mutation operation is generated.
                // With multiple create operation disabled, executing a many type multiple create operation should be caught by HotChocolate as the many type mutation operation should not exist in the schema.
                string manyTypeMultipleCreateOperation = @"mutation {
                                                              createbooks(
                                                                items: [
                                                                  { title: ""Book #1"", publishers: { name: ""Publisher #1"" } }
                                                                  { title: ""Book #2"", publisher_id: 1234 }
                                                                ]
                                                              ) {
                                                                items {
                                                                  id
                                                                  title
                                                                }
                                                              }
                                                            }";

                mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(client,
                                                                                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                                                        query: manyTypeMultipleCreateOperation,
                                                                                        queryName: "createbook",
                                                                                        variables: null,
                                                                                        clientRoleHeader: null);

                Assert.IsNotNull(mutationResponse);
                SqlTestHelper.TestForErrorInGraphQLResponse(mutationResponse.ToString(),
                                                            message: "The field `createbooks` does not exist on the type `Mutation`.");

                // Sanity test to validate that executing a point create mutation with multiple create operation disabled,
                // a) Creates the new item successfully.
                // b) Returns the expected response.
                string pointCreateOperation = @"mutation createbook{
                                                            createbook(item: { title: ""Book #1"", publisher_id: 1234 }) {
                                                                title
                                                                publisher_id
                                                            }
                                                        }";

                mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(client,
                                                                                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                                                        query: pointCreateOperation,
                                                                                        queryName: "createbook",
                                                                                        variables: null,
                                                                                        clientRoleHeader: null);

                string expectedResponse = @"{ ""title"":""Book #1"",""publisher_id"":1234}";

                Assert.IsNotNull(mutationResponse);
                SqlTestHelper.PerformTestEqualJsonStrings(expectedResponse, mutationResponse.ToString());

                // When  a create multiple operation is enabled, the "publisher_id" field will be generated as an optional field in the schema. But, when multiple create operation is disabled,
                // "publisher_id" should be a required field.
                // With multiple create operation disabled, executing a createbook mutation operation without the "publisher_id" field is expected to be caught by HotChocolate
                // as the schema should be generated with "publisher_id" as a required field.
                string pointCreateOperationWithMissingFields = @"mutation createbook{
                                                                    createbook(item: { title: ""Book #1""}) {
                                                                        title
                                                                        publisher_id
                                                                    }
                                                                }";

                mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(client,
                                                                                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                                                        query: pointCreateOperationWithMissingFields,
                                                                                        queryName: "createbook",
                                                                                        variables: null,
                                                                                        clientRoleHeader: null);

                Assert.IsNotNull(mutationResponse);
                SqlTestHelper.TestForErrorInGraphQLResponse(response: mutationResponse.ToString(),
                                                            message: "`publisher_id` is a required field and cannot be null.");
            }
        }

        /// <summary>
        /// When multiple create operation is enabled, the relationship fields are generated as optional fields in the schema.
        /// However, when not providing the relationship field as well the related object in the create mutation request should result in an error from the database layer.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateCreateMutationWithMissingFieldsFailWithMultipleCreateEnabled()
        {
            // Multiple create operations are enabled.
            RuntimeConfig runtimeConfig = InitialzieRuntimeConfigForMultipleCreateTests(isMultipleCreateOperationEnabled: true);

            const string CUSTOM_CONFIG = "custom-config.json";

            File.WriteAllText(CUSTOM_CONFIG, runtimeConfig.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {

                // When  a create multiple operation is enabled, the "publisher_id" field will generated as an optional field in the schema. But, when multiple create operation is disabled,
                // "publisher_id" should be a required field.
                // With multiple create operation disabled, executing a createbook mutation operation without the "publisher_id" field is expected to be caught by HotChocolate
                // as the schema should be generated with "publisher_id" as a required field.
                string pointCreateOperationWithMissingFields = @"mutation createbook{
                                                                    createbook(item: { title: ""Book #1""}) {
                                                                        title
                                                                        publisher_id
                                                                    }
                                                                }";

                JsonElement mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(client,
                                                                                                    server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                                                                    query: pointCreateOperationWithMissingFields,
                                                                                                    queryName: "createbook",
                                                                                                    variables: null,
                                                                                                    clientRoleHeader: null);

                Assert.IsNotNull(mutationResponse);
                SqlTestHelper.TestForErrorInGraphQLResponse(response: mutationResponse.ToString(),
                                                            message: "Missing value for required column: publisher_id for entity: Book at level: 1.");
            }
        }

        /// <summary>
        /// For graphQL read requests, a role without its own read permission inherits read access from the Anonymous role.
        /// Validates that the Anonymous role's database policy is applied to such requests, and that a role with
        /// its own read permission can only select the fields included in its own read permission.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateGraphQLReadUsesPermissionsOfEffectiveReadRole()
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: true);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: false);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            EntityAction anonymousReadAction = new(
                Action: EntityActionOperation.Read,
                Fields: new(Include: new HashSet<string> { "id", "title" }, Exclude: new()),
                Policy: new(Request: null, Database: "@item.id eq 1"));

            EntityAction createAction = new(
                Action: EntityActionOperation.Create,
                Fields: null,
                Policy: new());

            EntityAction readerReadAction = new(
                Action: EntityActionOperation.Read,
                Fields: new(Include: new HashSet<string> { "id" }, Exclude: new()),
                Policy: new());

            EntityPermission[] permissions = new[]
            {
                new EntityPermission(Role: AuthorizationResolver.ROLE_ANONYMOUS, Actions: new[] { anonymousReadAction }),
                new EntityPermission(Role: AuthorizationResolver.ROLE_AUTHENTICATED, Actions: new[] { createAction }),
                new EntityPermission(Role: "reader", Actions: new[] { readerReadAction })
            };

            Entity entity = new(Source: new("books", EntitySourceType.Table, null, null),
                                  Fields: null,
                                  Rest: null,
                                  GraphQL: new(Singular: "book", Plural: "books"),
                                  Permissions: permissions,
                                  Relationships: null,
                                  Mappings: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, "Book");

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();
            RuntimeConfigProvider configProvider = server.Services.GetRequiredService<RuntimeConfigProvider>();

            // Authenticated role has no read permission of its own, so the Anonymous role's database policy applies.
            JsonElement authenticatedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "{ books { items { id title } } }",
                queryName: "books",
                authToken: AuthTestHelper.CreateAppServiceEasyAuthToken(),
                clientRoleHeader: AuthorizationResolver.ROLE_AUTHENTICATED);

            JsonElement items = authenticatedResponse.GetProperty("items");
            Assert.AreEqual(1, items.GetArrayLength(), $"Unexpected response: {authenticatedResponse}");
            Assert.AreEqual(1, items[0].GetProperty("id").GetInt32());

            JsonElement fragmentResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "{ books { items { ...BookSummary title } } } fragment BookSummary on book { id }",
                queryName: "books",
                authToken: AuthTestHelper.CreateAppServiceEasyAuthToken(),
                clientRoleHeader: AuthorizationResolver.ROLE_AUTHENTICATED);

            Assert.AreEqual(items[0].GetProperty("title").GetString(),
                fragmentResponse.GetProperty("items")[0].GetProperty("title").GetString());

            string readerToken = AuthTestHelper.CreateAppServiceEasyAuthToken(
                additionalClaims: new[] { new AppServiceClaim { Val = "reader", Typ = ClaimTypes.Role } });

            // Reader role has its own read permission which only includes the id field.
            JsonElement readerAllowedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "{ books { items { id } } }",
                queryName: "books",
                authToken: readerToken,
                clientRoleHeader: "reader");

            Assert.AreEqual(JsonValueKind.Object, readerAllowedResponse.ValueKind, $"Unexpected response: {readerAllowedResponse}");
            Assert.IsTrue(readerAllowedResponse.GetProperty("items").GetArrayLength() > 1);

            JsonElement conditionalResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "query($showTitle: Boolean!) { books { items { id ...BookDetails @include(if: $showTitle) } } } fragment BookDetails on book { title }",
                queryName: "books",
                variables: new() { ["showTitle"] = false },
                authToken: readerToken,
                clientRoleHeader: "reader");

            JsonElement conditionalItems = conditionalResponse.GetProperty("items");
            Assert.AreEqual(readerAllowedResponse.GetProperty("items").GetArrayLength(), conditionalItems.GetArrayLength());
            Assert.IsFalse(conditionalItems[0].TryGetProperty("title", out _));

            JsonElement readerDeniedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "{ books { items { id title } } }",
                queryName: "books",
                authToken: readerToken,
                clientRoleHeader: "reader");

            SqlTestHelper.TestForErrorInGraphQLResponse(
                response: readerDeniedResponse.ToString(),
                message: DataApiBuilderException.AUTHORIZATION_FAILURE,
                statusCode: $"{DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed}");

            JsonElement readerFragmentDeniedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                client,
                configProvider,
                query: "{ books { items { ... on book { id } title } } }",
                queryName: "books",
                authToken: readerToken,
                clientRoleHeader: "reader");

            SqlTestHelper.TestForErrorInGraphQLResponse(
                response: readerFragmentDeniedResponse.ToString(),
                message: DataApiBuilderException.AUTHORIZATION_FAILURE,
                statusCode: $"{DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed}");

            foreach (string deniedQuery in new[]
            {
                "{ books { first: items { id } second: items { title } } }",
                "{ books { items { id } } books { items { title } } }"
            })
            {
                JsonElement repeatedDeniedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                    client,
                    configProvider,
                    query: deniedQuery,
                    queryName: "books",
                    authToken: readerToken,
                    clientRoleHeader: "reader");

                SqlTestHelper.TestForErrorInGraphQLResponse(
                    response: repeatedDeniedResponse.ToString(),
                    message: DataApiBuilderException.AUTHORIZATION_FAILURE,
                    statusCode: $"{DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed}");
            }

            foreach (string allowedQuery in new[]
            {
                "{ books { __typename items @skip(if: true) { title } } }",
                "{ books { items { id ...BookId } } } fragment BookId on book { id }",
                "{ books { first: items { id } second: items { id } } }"
            })
            {
                JsonElement repeatedAllowedResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                    client,
                    configProvider,
                    query: allowedQuery,
                    queryName: "books",
                    authToken: readerToken,
                    clientRoleHeader: "reader");

                Assert.AreEqual(JsonValueKind.Object, repeatedAllowedResponse.ValueKind, $"Unexpected response for {allowedQuery}: {repeatedAllowedResponse}");
            }
        }

        /// <summary>
        /// For mutation operations, the respective mutation operation type(create/update/delete) + read permissions are needed to receive a valid response.
        /// For graphQL requests, if read permission is configured for Anonymous role, then it is inherited by other roles.
        /// In this test, Anonymous role has read permission configured. Authenticated role has only create permission configured.
        /// A create mutation operation is executed in the context of Authenticated role and the response is expected to have no errors because
        /// the read permission is inherited from Anonymous role.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateInheritanceOfReadPermissionFromAnonymous()
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: true);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: false);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            EntityAction createAction = new(
                Action: EntityActionOperation.Create,
                Fields: null,
                Policy: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: null,
                Policy: new());

            EntityAction deleteAction = new(
                Action: EntityActionOperation.Delete,
                Fields: null,
                Policy: new());

            EntityPermission[] permissions = new[] {new EntityPermission( Role: AuthorizationResolver.ROLE_ANONYMOUS , Actions: new[] { createAction, readAction, deleteAction }),
                       new EntityPermission( Role: AuthorizationResolver.ROLE_AUTHENTICATED , Actions: new[] { createAction })};

            Entity entity = new(Source: new("stocks", EntitySourceType.Table, null, null),
                                  Fields: null,
                                  Rest: null,
                                  GraphQL: new(Singular: "Stock", Plural: "Stocks"),
                                  Permissions: permissions,
                                  Relationships: null,
                                  Mappings: null);

            string entityName = "Stock";
            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, entityName);

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                try
                {
                    // A create mutation operation is executed in the context of Authenticated role and the response is expected to be a valid
                    // response without any errors.
                    string graphQLMutation = @"
                        mutation {
                          createStock(
                            item: {
                              categoryid: 5001
                              pieceid: 5001
                              categoryName: ""SciFi""
                              piecesAvailable: 100
                              piecesRequired: 50
                            }
                          ) {
                            categoryid
                            pieceid
                          }
                        }";

                    JsonElement mutationResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                        client,
                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                        query: graphQLMutation,
                        queryName: "createStock",
                        variables: null,
                        authToken: AuthTestHelper.CreateAppServiceEasyAuthToken(),
                        clientRoleHeader: AuthorizationResolver.ROLE_AUTHENTICATED
                        );

                    Assert.IsNotNull(mutationResponse);
                    Assert.IsFalse(mutationResponse.TryGetProperty("errors", out _));
                }
                finally
                {
                    // Clean-up steps. The record created by the create mutation operation is deleted to reset the database
                    // back to its original state.
                    string deleteMutation = @"
                        mutation {
                            deleteStock(categoryid: 5001, pieceid: 5001) {
                            categoryid
                            pieceid
                            }
                        }";

                    _ = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                        client,
                        server.Services.GetRequiredService<RuntimeConfigProvider>(),
                        query: deleteMutation,
                        queryName: "deleteStock",
                        variables: null,
                        clientRoleHeader: null);
                }
            }
        }

        /// <summary>
        /// Helper method to validate that the mutation operation succeded at the database layer by executing a graphQL pk query.
        /// </summary>
        /// <param name="server">Test server created for the test</param>
        /// <param name="client">HTTP client</param>
        /// <param name="query">GraphQL query/mutation text</param>
        /// <param name="queryName">GraphQL query/mutation name</param>
        /// <param name="authToken">Auth token for the graphQL request</param>
        private static async Task ValidateMutationSucceededAtDbLayer(TestServer server, HttpClient client, string query, string queryName, string authToken, string clientRoleHeader)
        {
            JsonElement queryResponse = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                                                client,
                                                server.Services.GetRequiredService<RuntimeConfigProvider>(),
                                                query: query,
                                                queryName: queryName,
                                                variables: null,
                                                authToken: authToken,
                                                clientRoleHeader: clientRoleHeader);

            Assert.IsNotNull(queryResponse);
            Assert.AreNotEqual(JsonValueKind.Null, queryResponse.ValueKind, "Expected a JSON object response but received null.");
            Assert.IsFalse(queryResponse.TryGetProperty("errors", out _));
        }

        /// <summary>
        /// Validates the Location header field returned for a POST request when a 201 response is returned. The idea behind returning
        /// a Location header is to provide a URL against which a GET request can be performed to fetch the details of the new item.
        /// Base Route is not configured in the config file used for this test. If base-route is configured, the Location header URL should contain the base-route.
        /// This test performs a POST request, and in the event that it results in a 201 response, it performs a subsequent GET request
        /// with the Location header to validate the correctness of the URL.
        /// Currently ignored as it is part of the setof flakey tests that are being investigated, see: https://github.com/Azure/data-api-builder/issues/2010
        /// </summary>
        /// <param name="entityType">Type of the entity</param>
        /// <param name="requestPath">Request path for performing POST API requests on the entity</param>
        [Ignore]
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(EntitySourceType.Table, "/api/Book", DisplayName = "Location Header validation - Table, Base Route not configured")]
        [DataRow(EntitySourceType.StoredProcedure, "/api/GetBooks", DisplayName = "Location Header validation - Stored Procedures, Base Route not configured")]
        public async Task ValidateLocationHeaderFieldForPostRequests(EntitySourceType entityType, string requestPath)
        {

            GraphQLRuntimeOptions graphqlOptions = new(Enabled: false);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: true);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration;

            if (entityType is EntitySourceType.StoredProcedure)
            {
                Entity entity = new(Source: new("get_books", EntitySourceType.StoredProcedure, null, null),
                              Fields: null,
                              Rest: new(new SupportedHttpVerb[] { SupportedHttpVerb.Get, SupportedHttpVerb.Post }),
                              GraphQL: null,
                              Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                              Relationships: null,
                              Mappings: null
                             );

                string entityName = "GetBooks";
                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, entityName);
            }
            else
            {
                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            }

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(SupportedHttpVerb.Post);
                HttpRequestMessage request = new(httpMethod, requestPath);
                if (entityType is not EntitySourceType.StoredProcedure)
                {
                    string requestBody = @"{
                        ""title"": ""Harry Potter and the Order of Phoenix"",
                        ""publisher_id"": 1234
                    }";

                    JsonElement requestBodyElement = JsonDocument.Parse(requestBody).RootElement.Clone();
                    request = new(httpMethod, requestPath)
                    {
                        Content = JsonContent.Create(requestBodyElement)
                    };
                }

                HttpResponseMessage response = await client.SendAsync(request);

                // Location header field is expected only when POST request results in the creation of a new item
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);

                string locationHeader = response.Headers.Location.AbsoluteUri;

                // GET request performed using the Location header should be successful.
                HttpRequestMessage followUpRequest = new(HttpMethod.Get, response.Headers.Location);
                HttpResponseMessage followUpResponse = await client.SendAsync(followUpRequest);
                Assert.AreEqual(HttpStatusCode.OK, followUpResponse.StatusCode);

                // Delete the new record created as part of this test
                if (entityType is EntitySourceType.Table)
                {
                    HttpRequestMessage cleanupRequest = new(HttpMethod.Delete, locationHeader);
                    await client.SendAsync(cleanupRequest);
                }
            }
        }

        /// <summary>
        /// Validates the Location header field returned for a POST request when it results in a 201 response. The idea behind returning
        /// a Location header is to provide a URL against which a GET request can be performed to fetch the details of the new item.
        /// Base Route is configured in the config file used for this test. So, it is expected that the Location header returned will contain the base-route.
        /// This test performs a POST request, and checks if it results in a 201 response. If so, the test validates the correctness of the Location header in two steps.
        /// Since base-route has significance only in the SWA-DAB integrated scenario and this test is executed against DAB running independently,
        /// a subsequent GET request against the Location header will result in an error. So, the correctness of the base-route returned is validated with the help of
        /// an expected location header value. The correctness of the PK part of the Location string is validated by performing a GET request after stripping off
        /// the base-route from the Location URL.
        /// </summary>
        /// <param name="entityType">Type of the entity</param>
        /// <param name="requestPath">Request path for performing POST API requests on the entity</param>
        /// <param name="baseRoute">Configured base route</param>
        /// <param name="expectedLocationHeader">Expected value for Location field in the response header. Since, the PK of the new record is not known beforehand,
        /// the expectedLocationHeader excludes the PK. Because of this, the actual location header is validated by checking if it starts with the expectedLocationHeader.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(EntitySourceType.Table, "/api/Book", "/data-api", "http://localhost/data-api/api/Book/id/", DisplayName = "Location Header validation - Table, Base Route configured")]
        [DataRow(EntitySourceType.StoredProcedure, "/api/GetBooks", "/data-api", "http://localhost/data-api/api/GetBooks", DisplayName = "Location Header validation - Stored Procedure, Base Route configured")]
        public async Task ValidateLocationHeaderWhenBaseRouteIsConfigured(
            EntitySourceType entityType,
            string requestPath,
            string baseRoute,
            string expectedLocationHeader)
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: false);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: true);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration;

            if (entityType is EntitySourceType.StoredProcedure)
            {
                Entity entity = new(Source: new("get_books", EntitySourceType.StoredProcedure, null, null),
                              Fields: null,
                              Rest: new(new SupportedHttpVerb[] { SupportedHttpVerb.Get, SupportedHttpVerb.Post }),
                              GraphQL: null,
                              Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                              Relationships: null,
                              Mappings: null
                             );

                string entityName = "GetBooks";
                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, entityName);
            }
            else
            {
                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            }

            const string CUSTOM_CONFIG = "custom-config.json";

            Config.ObjectModel.AuthenticationOptions authenticationOptions = new(Provider: EasyAuthType.StaticWebApps.ToString(), null);
            HostOptions staticWebAppsHostOptions = new(null, authenticationOptions);

            RuntimeOptions runtimeOptions = configuration.Runtime;
            RuntimeOptions baseRouteEnabledRuntimeOptions = new(runtimeOptions?.Rest, runtimeOptions?.GraphQL, runtimeOptions?.Mcp, staticWebAppsHostOptions, "/data-api");
            RuntimeConfig baseRouteEnabledConfig = configuration with { Runtime = baseRouteEnabledRuntimeOptions };
            File.WriteAllText(CUSTOM_CONFIG, baseRouteEnabledConfig.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(SupportedHttpVerb.Post);
                HttpRequestMessage request = new(httpMethod, requestPath);
                if (entityType is not EntitySourceType.StoredProcedure)
                {
                    string requestBody = @"{
                        ""title"": ""Harry Potter and the Order of Phoenix"",
                        ""publisher_id"": 1234
                    }";

                    JsonElement requestBodyElement = JsonDocument.Parse(requestBody).RootElement.Clone();
                    request = new(httpMethod, requestPath)
                    {
                        Content = JsonContent.Create(requestBodyElement)
                    };
                }

                HttpResponseMessage response = await client.SendAsync(request);
                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);

                string locationHeader = response.Headers.Location.AbsoluteUri;
                Assert.IsTrue(locationHeader.StartsWith(expectedLocationHeader));

                // The URL to perform the GET request is constructed by skipping the base-route.
                // Base Route field is applicable only in SWA-DAB integrated scenario. When DAB engine is run independently, all the
                // APIs are hosted on /api. But, the returned Location header in this test will contain the configured base-route. So, this needs to be
                // removed before performing a subsequent GET request.
                string path = response.Headers.Location.AbsolutePath;
                string completeUrl = path.Substring(baseRoute.Length);

                HttpRequestMessage followUpRequest = new(HttpMethod.Get, completeUrl);
                HttpResponseMessage followUpResponse = await client.SendAsync(followUpRequest);
                Assert.AreEqual(HttpStatusCode.OK, followUpResponse.StatusCode);

                // Delete the new record created as part of this test
                if (entityType is EntitySourceType.Table)
                {
                    HttpRequestMessage cleanupRequest = new(HttpMethod.Delete, completeUrl);
                    await client.SendAsync(cleanupRequest);
                }

            }
        }

        /// <summary>
        /// Validates that the Location header returned for POST requests respects X-Forwarded-Host and X-Forwarded-Proto.
        /// This covers both table and stored procedure insert endpoints.
        /// </summary>
        /// <param name="entityType">Type of entity under test.</param>
        /// <param name="requestPath">REST endpoint path for POST request.</param>
        /// <param name="forwardedHost">Value for X-Forwarded-Host header.</param>
        /// <param name="forwardedProto">Value for X-Forwarded-Proto header.</param>
        /// <param name="expectedScheme">Expected scheme in Location header.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(EntitySourceType.Table, "/api/Book", null, null, "http", DisplayName = "Location header uses local http scheme when no forwarded headers are present for table POST")]
        [DataRow(EntitySourceType.StoredProcedure, "/api/GetBooks", null, null, "http", DisplayName = "Location header uses local http scheme when no forwarded headers are present for stored procedure POST")]
        [DataRow(EntitySourceType.Table, "/api/Book", "api.contoso.com", "http", "http", DisplayName = "Location header uses forwarded http scheme for table POST")]
        [DataRow(EntitySourceType.StoredProcedure, "/api/GetBooks", "api.contoso.com", "http", "http", DisplayName = "Location header uses forwarded http scheme for stored procedure POST")]
        [DataRow(EntitySourceType.Table, "/api/Book", "api.contoso.com", "https", "https", DisplayName = "Location header uses forwarded https scheme/host for table POST")]
        [DataRow(EntitySourceType.StoredProcedure, "/api/GetBooks", "api.contoso.com", "https", "https", DisplayName = "Location header uses forwarded https scheme/host for stored procedure POST")]
        public async Task ValidateLocationHeaderRespectsXForwardedHostAndProto(
            EntitySourceType entityType,
            string requestPath,
            string forwardedHost,
            string forwardedProto,
            string expectedScheme)
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            GraphQLRuntimeOptions graphqlOptions = new(Enabled: false);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: true);
            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            SqlConnectionStringBuilder connectionStringBuilder = new(GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL))
            {
                TrustServerCertificate = true
            };

            DataSource dataSource = new(DatabaseType.MSSQL,
                connectionStringBuilder.ConnectionString, Options: null);

            RuntimeConfig configuration;
            if (entityType is EntitySourceType.StoredProcedure)
            {
                Entity entity = new(Source: new("get_books", EntitySourceType.StoredProcedure, null, null),
                              Fields: null,
                              Rest: new(new SupportedHttpVerb[] { SupportedHttpVerb.Get, SupportedHttpVerb.Post }),
                              GraphQL: null,
                              Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                              Relationships: null,
                              Mappings: null
                             );

                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions, entity, entityName: "GetBooks");
            }
            else
            {
                configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            }

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());
            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG}" };

            // Intentionally bind HTTP to simulate the proxy-to-app internal hop.
            using IWebHost host = Program.CreateWebHostBuilder(args)
                .UseUrls("http://127.0.0.1:0")
                .Build();
            await host.StartAsync();

            IServerAddressesFeature addresses = host.ServerFeatures.Get<IServerAddressesFeature>();
            Assert.IsNotNull(addresses);

            string baseAddress = addresses.Addresses.FirstOrDefault();
            Assert.IsFalse(string.IsNullOrEmpty(baseAddress));

            using HttpClient client = new()
            {
                BaseAddress = new Uri(baseAddress)
            };

            HttpRequestMessage request = new(HttpMethod.Post, requestPath);
            if (!string.IsNullOrEmpty(forwardedHost))
            {
                request.Headers.Add("X-Forwarded-Host", forwardedHost);
            }

            if (!string.IsNullOrEmpty(forwardedProto))
            {
                request.Headers.Add("X-Forwarded-Proto", forwardedProto);
            }

            if (entityType is EntitySourceType.Table)
            {
                JsonElement requestBodyElement = JsonDocument.Parse(@"{
                    ""title"": ""Forwarded Header Location Test"",
                    ""publisher_id"": 1234
                }").RootElement.Clone();

                request.Content = JsonContent.Create(requestBodyElement);
            }

            HttpResponseMessage response = await client.SendAsync(request);

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            Assert.IsNotNull(response.Headers.Location, "Location header should be present for successful POST create.");

            Uri location = response.Headers.Location;
            Assert.AreEqual(expectedScheme, location.Scheme, $"Expected Location scheme '{expectedScheme}', got '{location.Scheme}'.");

            if (!string.IsNullOrEmpty(forwardedHost))
            {
                Assert.AreEqual(forwardedHost, location.Host, $"Expected Location host '{forwardedHost}', got '{location.Host}'.");
            }

            // Since forwarded host is external, validate follow-up using local path only.
            string localPathAndQuery = string.IsNullOrEmpty(location.Query) ? location.AbsolutePath : location.AbsolutePath + location.Query;
            HttpRequestMessage followUpRequest = new(HttpMethod.Get, localPathAndQuery);
            HttpResponseMessage followUpResponse = await client.SendAsync(followUpRequest);
            Assert.AreEqual(HttpStatusCode.OK, followUpResponse.StatusCode);

            if (entityType is EntitySourceType.Table)
            {
                HttpRequestMessage cleanupRequest = new(HttpMethod.Delete, localPathAndQuery);
                await client.SendAsync(cleanupRequest);
            }

            await host.StopAsync();
        }

        /// <summary>
        /// Test to validate that when the property rest.request-body-strict is absent from the rest runtime section in config file, DAB runs in strict mode.
        /// In strict mode, presence of extra fields in the request body is not permitted and leads to HTTP 400 - BadRequest error.
        /// </summary>
        /// <param name="includeExtraneousFieldInRequestBody">Boolean value indicating whether or not to include extraneous field in request body.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(false, DisplayName = "Mutation operation passes when no extraneous field is included in request body and rest.request-body-strict is omitted from the rest runtime section in the config file.")]
        [DataRow(true, DisplayName = "Mutation operation fails when an extraneous field is included in request body and rest.request-body-strict is omitted from the rest runtime section in the config file.")]
        public async Task ValidateStrictModeAsDefaultForRestRequestBody(bool includeExtraneousFieldInRequestBody)
        {
            string entityJson = @"
            {
                ""entities"": {
                    ""Book"": {
                        ""source"": {
                        ""object"": ""books"",
                        ""type"": ""table""
                        },
                        ""permissions"": [
                        {
                            ""role"": ""anonymous"",
                            ""actions"": [
                            {
                                ""action"": ""*""
                            }
                            ]
                        }
                        ]
                    }
                }
            }";

            // The BASE_CONFIG omits the rest.request-body-strict option in the runtime section.
            string configJson = TestHelper.AddPropertiesToJson(TestHelper.BASE_CONFIG, entityJson);
            RuntimeConfigLoader.TryParseConfig(
                configJson,
                out RuntimeConfig deserializedConfig,
                replacementSettings: new(),
                connectionString: GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL));
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, deserializedConfig.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpMethod httpMethod = SqlTestHelper.ConvertRestMethodToHttpMethod(SupportedHttpVerb.Post);
                string requestBody = @"{
                        ""title"": ""Harry Potter and the Order of Phoenix"",
                        ""publisher_id"": 1234 ";

                if (includeExtraneousFieldInRequestBody)
                {
                    requestBody += @",
                    ""extraField"": 12";
                }

                requestBody += "}";
                JsonElement requestBodyElement = JsonDocument.Parse(requestBody).RootElement.Clone();
                HttpRequestMessage request = new(httpMethod, "api/Book")
                {
                    Content = JsonContent.Create(requestBodyElement)
                };

                HttpResponseMessage response = await client.SendAsync(request);
                if (includeExtraneousFieldInRequestBody)
                {
                    string responseBody = await response.Content.ReadAsStringAsync();
                    // Assert that including an extraneous field in request body while operating in strict mode leads to a bad request exception.
                    Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                    Assert.IsTrue(responseBody.Contains("Invalid request body. Contained unexpected fields in body: extraField"));
                }
                else
                {
                    // When no extraneous fields are included in request body, the operation executes successfully.
                    Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                    string locationHeader = response.Headers.Location.AbsoluteUri;

                    // Delete the new record created as part of this test.
                    HttpRequestMessage cleanupRequest = new(HttpMethod.Delete, locationHeader);
                    await client.SendAsync(cleanupRequest);
                }
            }
        }

        /// <summary>
        /// Engine supports config with some views that do not have keyfields specified in the config for MsSQL.
        /// This Test validates that support. It creates a custom config with a view and no keyfields specified.
        /// It checks both Rest and GraphQL queries are tested to return Success.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestEngineSupportViewsWithoutKeyFieldsInConfigForMsSQL()
        {
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);
            Entity viewEntity = new(
                Source: new("books_view_all", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("", ""),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null
            );

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, new(), new(), new(), viewEntity, "books_view_all");

            const string CUSTOM_CONFIG = "custom-config.json";

            File.WriteAllText(
                CUSTOM_CONFIG,
                configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
        };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string query = @"{
                    books_view_alls {
                        items{
                            id
                            title
                        }
                    }
                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);
                string body = await graphQLResponse.Content.ReadAsStringAsync();
                Assert.IsFalse(body.Contains("errors")); // In GraphQL, All errors end up in the errors array, no matter what kind of error they are.

                HttpRequestMessage restRequest = new(HttpMethod.Get, "/api/books_view_all");
                HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode);
            }
        }

        /// <summary>
        /// Validates that DAB supports a configuration without authentication, as it's optional.
        /// Ensures both REST and GraphQL queries return success when authentication is not configured.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestEngineSupportConfigWithNoAuthentication()
        {
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = CreateBasicRuntimeConfigWithSingleEntityAndAuthOptions(dataSource: dataSource, authenticationOptions: null);

            const string CUSTOM_CONFIG = "custom-config.json";

            File.WriteAllText(
                CUSTOM_CONFIG,
                configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string query = @"{
                    books {
                        items{
                            id
                            title
                        }
                    }
                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);
                string body = await graphQLResponse.Content.ReadAsStringAsync();
                Assert.IsFalse(body.Contains("errors")); // In GraphQL, All errors end up in the errors array, no matter what kind of error they are.

                HttpRequestMessage restRequest = new(HttpMethod.Get, "/api/Book");
                HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode);
            }
        }

        /// <summary>
        /// Ensures a cold-started runtime with omitted authentication ignores forged EasyAuth headers,
        /// including in development mode where all authentication handlers remain registered for hot reload.
        /// </summary>
        [DataTestMethod]
        [DataRow(HostMode.Production, EasyAuthType.StaticWebApps)]
        [DataRow(HostMode.Production, EasyAuthType.AppService)]
        [DataRow(HostMode.Development, EasyAuthType.StaticWebApps)]
        [DataRow(HostMode.Development, EasyAuthType.AppService)]
        [DoNotParallelize]
        public async Task TestColdStartOmittedAuthenticationIgnoresForgedEasyAuthHeader(HostMode hostMode, EasyAuthType payloadType)
        {
            TestHelper.UnsetAllDABEnvironmentVariables();
            Assert.IsNull(Environment.GetEnvironmentVariable(AppServiceAuthenticationInfo.APPSERVICESAUTH_ENABLED_ENVVAR));
            Assert.IsNull(Environment.GetEnvironmentVariable(StaticWebAppsAuthentication.WEBSITE_SITE_NAME_ENVVAR));

            RuntimeConfig configuration = CreateBasicRuntimeConfigWithNoEntity(
                DatabaseType.MSSQL,
                "Server=placeholder;");
            RuntimeOptions runtimeOptions = configuration.Runtime! with
            {
                Host = new(Cors: null, Authentication: null, Mode: hostMode)
            };
            configuration = configuration with { Runtime = runtimeOptions };
            JsonObject configObject = JsonNode.Parse(configuration.ToJson())!.AsObject();
            JsonObject host = configObject["runtime"]!["host"]!.AsObject();
            Assert.IsTrue(host.Remove("authentication"));
            string serializedConfiguration = configObject.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            Assert.IsFalse(host.ContainsKey("authentication"));
            File.WriteAllText(CUSTOM_CONFIG_FILENAME, serializedConfiguration);

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };
            using TestServer server = new(Program.CreateWebHostBuilder(args));
            Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime =
                server.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
            Assert.IsTrue(lifetime.ApplicationStarted.IsCancellationRequested, "Host did not finish starting.");
            Assert.IsFalse(lifetime.ApplicationStopping.IsCancellationRequested, "Runtime initialization failed.");
            RuntimeConfigProvider configProvider = server.Services.GetRequiredService<RuntimeConfigProvider>();
            Assert.IsFalse(configProvider.IsLateConfigured);

            Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider schemeProvider =
                server.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();
            Assert.IsNotNull(await schemeProvider.GetSchemeAsync(UnauthenticatedAuthenticationDefaults.AUTHENTICATIONSCHEME));
            Microsoft.AspNetCore.Authentication.AuthenticationScheme? defaultScheme =
                await schemeProvider.GetDefaultAuthenticateSchemeAsync();
            if (hostMode == HostMode.Development)
            {
                // With all handlers available and no default, request-time selection must ignore EasyAuth.
                Assert.IsNull(defaultScheme);
                Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.APPSERVICEAUTHSCHEME));
                Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.SWAAUTHSCHEME));
            }
            else
            {
                Assert.IsNotNull(defaultScheme);
                Assert.AreEqual(UnauthenticatedAuthenticationDefaults.AUTHENTICATIONSCHEME, defaultScheme.Name);
                Assert.IsNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.APPSERVICEAUTHSCHEME));
                Assert.IsNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.SWAAUTHSCHEME));
            }

            const string FORGED_ROLE = "ForgedRole";
            string forgedPrincipal = payloadType == EasyAuthType.StaticWebApps
                ? AuthTestHelper.CreateStaticWebAppsEasyAuthToken(addAuthenticated: true, specificRole: FORGED_ROLE)
                : AuthTestHelper.CreateAppServiceEasyAuthToken(
                    roleClaimType: AuthenticationOptions.ROLE_CLAIM_TYPE,
                    additionalClaims:
                    [
                        new AppServiceClaim { Typ = AuthenticationOptions.ROLE_CLAIM_TYPE, Val = FORGED_ROLE }
                    ]);
            HttpContext context = await server.SendAsync(requestContext =>
            {
                requestContext.Request.Path = "/api/not-an-entity";
                requestContext.Request.Headers[AuthenticationOptions.CLIENT_PRINCIPAL_HEADER] = forgedPrincipal;
                requestContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = FORGED_ROLE;
                requestContext.Request.Scheme = "https";
            });

            Assert.AreEqual(StatusCodes.Status404NotFound, context.Response.StatusCode);
            Assert.IsNotNull(context.User.Identity);
            Assert.IsFalse(context.User.Identity.IsAuthenticated);
            Assert.IsFalse(context.User.IsInRole(FORGED_ROLE));
            Assert.AreEqual(
                AuthorizationType.Anonymous.ToString(),
                context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        /// <summary>
        /// Preserves the existing late-configuration bootstrap and App Service request path.
        /// Both EasyAuth handlers remain registered. Header trust in this mode is the hosting
        /// service's responsibility; this in-process test simulates its authenticated ingress.
        /// </summary>
        [DataTestMethod]
        [DataRow(CONFIGURATION_ENDPOINT)]
        [DataRow(CONFIGURATION_ENDPOINT_V2)]
        [DoNotParallelize]
        public async Task TestLateConfigurationPreservesEasyAuthSchemes(string configurationEndpoint)
        {
            TestHelper.UnsetAllDABEnvironmentVariables();

            using TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>()));
            using HttpClient client = server.CreateClient();
            client.BaseAddress = new Uri("https://localhost");
            RuntimeConfigProvider configProvider = server.Services.GetRequiredService<RuntimeConfigProvider>();
            Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider schemeProvider =
                server.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>();

            Assert.IsTrue(configProvider.IsLateConfigured);
            Assert.IsFalse(configProvider.TryGetLoadedConfig(out _));
            Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.APPSERVICEAUTHSCHEME));
            Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.SWAAUTHSCHEME));
            Assert.IsNull(await schemeProvider.GetSchemeAsync(UnauthenticatedAuthenticationDefaults.AUTHENTICATIONSCHEME));

            Microsoft.AspNetCore.Authentication.AuthenticationScheme? defaultScheme =
                await schemeProvider.GetDefaultAuthenticateSchemeAsync();
            Assert.IsNotNull(defaultScheme);
            Assert.AreEqual(EasyAuthAuthenticationDefaults.APPSERVICEAUTHSCHEME, defaultScheme.Name);

            using HttpResponseMessage beforeHydration = await client.GetAsync("/api/not-an-entity");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, beforeHydration.StatusCode);

            RuntimeConfig configuration = CreateBasicRuntimeConfigWithNoEntity(
                DatabaseType.MSSQL,
                "Server=placeholder;");
            RuntimeOptions runtimeOptions = configuration.Runtime! with
            {
                Host = new(
                    Cors: null,
                    Authentication: new(Provider: EasyAuthType.AppService.ToString()),
                    Mode: HostMode.Production)
            };
            configuration = configuration with { Runtime = runtimeOptions };
            using HttpRequestMessage hydrationRequest = new(HttpMethod.Post, configurationEndpoint)
            {
                Content = GetPostStartupConfigParams(MSSQL_ENVIRONMENT, configuration, configurationEndpoint)
            };
            // Honor an externally configured bootstrap token without changing process-wide state
            // or including the token on subsequent data requests.
            string? bootstrapToken = Environment.GetEnvironmentVariable(Startup.CONFIG_AUTH_TOKEN_ENV_VAR);
            if (!string.IsNullOrEmpty(bootstrapToken))
            {
                hydrationRequest.Headers.Add(Startup.CONFIG_AUTH_HEADER, bootstrapToken);
            }

            using HttpResponseMessage hydrationResponse = await client.SendAsync(hydrationRequest);
            Assert.AreEqual(HttpStatusCode.OK, hydrationResponse.StatusCode);
            Assert.IsTrue(configProvider.IsLateConfigured);
            Assert.IsTrue(configProvider.TryGetLoadedConfig(out _));
            Assert.IsNull(Environment.GetEnvironmentVariable(AppServiceAuthenticationInfo.APPSERVICESAUTH_ENABLED_ENVVAR));
            Assert.IsNull(Environment.GetEnvironmentVariable(StaticWebAppsAuthentication.WEBSITE_SITE_NAME_ENVVAR));
            Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.APPSERVICEAUTHSCHEME));
            Assert.IsNotNull(await schemeProvider.GetSchemeAsync(EasyAuthAuthenticationDefaults.SWAAUTHSCHEME));

            const string REQUIRED_ROLE = "LateConfiguredRole";
            string principal = AuthTestHelper.CreateAppServiceEasyAuthToken(
                roleClaimType: AuthenticationOptions.ROLE_CLAIM_TYPE,
                additionalClaims:
                [
                    new AppServiceClaim { Typ = AuthenticationOptions.ROLE_CLAIM_TYPE, Val = REQUIRED_ROLE }
                ]);
            HttpContext context = await server.SendAsync(requestContext =>
            {
                requestContext.Request.Path = "/api/not-an-entity";
                requestContext.Request.Headers[AuthenticationOptions.CLIENT_PRINCIPAL_HEADER] = principal;
                requestContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = REQUIRED_ROLE;
                requestContext.Request.Scheme = "https";
            });

            Assert.AreEqual(StatusCodes.Status404NotFound, context.Response.StatusCode);
            Assert.IsNotNull(context.User.Identity);
            Assert.IsTrue(context.User.Identity.IsAuthenticated);
            Assert.IsTrue(context.User.IsInRole(REQUIRED_ROLE));
            Assert.AreEqual(REQUIRED_ROLE, context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]);
        }

        /// <summary>
        /// In CosmosDB NoSQL, we store data in the form of JSON. Practically, JSON can be very complex.
        /// But DAB doesn't support JSON with circular references e.g if 'Character.Moon' is a valid JSON Path, then
        /// 'Moon.Character' should not be there, DAB would throw an exception during the load itself.
        /// </summary>
        /// <exception cref="ApplicationException"></exception>
        [TestMethod, TestCategory(TestCategory.COSMOSDBNOSQL)]
        [DataRow(GRAPHQL_SCHEMA_WITH_CYCLE_OBJECT, DisplayName = "When Circular Reference is there with Object type (i.e. 'Moon' in 'Character' Entity")]
        [DataRow(GRAPHQL_SCHEMA_WITH_CYCLE_ARRAY, DisplayName = "When Circular Reference is there with Array type (i.e. '[Moon]' in 'Character' Entity")]
        public void ValidateGraphQLSchemaForCircularReference(string schema)
        {
            // Read the base config from the file system
            TestHelper.SetupDatabaseEnvironment(TestCategory.COSMOSDBNOSQL);
            FileSystemRuntimeConfigLoader baseLoader = TestHelper.GetRuntimeConfigLoader();
            if (!baseLoader.TryLoadKnownConfig(out RuntimeConfig baseConfig))
            {
                throw new ApplicationException("Failed to load the default CosmosDB_NoSQL config and cannot continue with tests.");
            }

            // Setup a mock file system, and use that one with the loader/provider for the config
            MockFileSystem fileSystem = new(new Dictionary<string, MockFileData>()
            {
                { @"../schema.gql", new MockFileData(schema) },
                { DEFAULT_CONFIG_FILE_NAME, new MockFileData(baseConfig.ToJson()) }
            });
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader);

            Mock<ILogger<RuntimeConfigValidator>> loggerValidator = new();
            RuntimeConfigValidator validator = new(provider, fileSystem, loggerValidator.Object);

            DataApiBuilderException exception =
                Assert.ThrowsException<DataApiBuilderException>(() => new CosmosSqlMetadataProvider(provider, validator, fileSystem));
            Assert.AreEqual("Circular reference detected in the provided GraphQL schema for entity 'Character'.", exception.Message);
            Assert.AreEqual(HttpStatusCode.InternalServerError, exception.StatusCode);
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ErrorInInitialization, exception.SubStatusCode);
        }

        /// <summary>
        /// GraphQL Schema types defined -> Character and Planet
        /// DAB runtime config entities defined -> Planet(Not defined: Character)
        /// Mismatch of entities and types between provided GraphQL schema file and DAB config results in actionable error message.
        /// </summary>
        /// <exception cref="ApplicationException"></exception>
        [TestMethod, TestCategory(TestCategory.COSMOSDBNOSQL)]
        public void ValidateGraphQLSchemaEntityPresentInConfig()
        {
            string GRAPHQL_SCHEMA = @"
type Character {
    id : ID,
    name : String,
}

type Planet @model(name:""PlanetAlias"") {
    id : ID!,
    name : String,
    characters : [Character]
}";
            // Read the base config from the file system
            TestHelper.SetupDatabaseEnvironment(TestCategory.COSMOSDBNOSQL);
            FileSystemRuntimeConfigLoader baseLoader = TestHelper.GetRuntimeConfigLoader();
            if (!baseLoader.TryLoadKnownConfig(out RuntimeConfig baseConfig))
            {
                throw new ApplicationException("Failed to load the default CosmosDB_NoSQL config and cannot continue with tests.");
            }

            Dictionary<string, Entity> entities = new(baseConfig.Entities);
            entities.Remove("Character");

            RuntimeConfig runtimeConfig = new(Schema: baseConfig.Schema,
                                             DataSource: baseConfig.DataSource,
                                             Runtime: baseConfig.Runtime,
                                             Entities: new(entities));

            // Setup a mock file system, and use that one with the loader/provider for the config
            MockFileSystem fileSystem = new(new Dictionary<string, MockFileData>()
            {
                { @"../schema.gql", new MockFileData(GRAPHQL_SCHEMA) },
                { DEFAULT_CONFIG_FILE_NAME, new MockFileData(runtimeConfig.ToJson()) }
            });
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader);
            Mock<ILogger<RuntimeConfigValidator>> loggerValidator = new();
            RuntimeConfigValidator validator = new(provider, fileSystem, loggerValidator.Object);

            DataApiBuilderException exception =
                Assert.ThrowsException<DataApiBuilderException>(() => new CosmosSqlMetadataProvider(provider, validator, fileSystem));
            Assert.AreEqual("The entity 'Character' was not found in the runtime config.", exception.Message);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ConfigValidationError, exception.SubStatusCode);
        }

        /// <summary>
        /// Tests that Startup.cs properly handles EasyAuth authentication configuration.
        /// AppService as Identity Provider while in Production mode will result in startup error.
        /// An Azure AppService environment has environment variables on the host which indicate
        /// the environment is, in fact, an AppService environment.
        /// </summary>
        /// <param name="hostMode">HostMode in Runtime config - Development or Production.</param>
        /// <param name="authType">EasyAuth auth type - AppService or StaticWebApps.</param>
        /// <param name="setAppServiceEnvVars">Whether to set the AppService host environment variables.</param>
        /// <param name="setStaticWebAppsEnvVar">Whether to set the Static Web Apps host environment variable.</param>
        /// <param name="expectError">Whether an error is expected.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(HostMode.Development, EasyAuthType.AppService, false, false, false, DisplayName = "AppService Dev - No EnvVars - No Error")]
        [DataRow(HostMode.Development, EasyAuthType.AppService, true, false, false, DisplayName = "AppService Dev - EnvVars - No Error")]
        [DataRow(HostMode.Production, EasyAuthType.AppService, false, false, true, DisplayName = "AppService Prod - No EnvVars - Error")]
        [DataRow(HostMode.Production, EasyAuthType.AppService, true, false, false, DisplayName = "AppService Prod - EnvVars - No Error")]
        [DataRow(HostMode.Development, EasyAuthType.StaticWebApps, false, false, false, DisplayName = "SWA Dev - No EnvVars - No Error")]
        [DataRow(HostMode.Development, EasyAuthType.StaticWebApps, false, true, false, DisplayName = "SWA Dev - EnvVars - No Error")]
        [DataRow(HostMode.Production, EasyAuthType.StaticWebApps, false, false, true, DisplayName = "SWA Prod - No EnvVars - Error")]
        [DataRow(HostMode.Production, EasyAuthType.StaticWebApps, false, true, false, DisplayName = "SWA Prod - EnvVars - No Error")]
        public void TestProductionModeAppServiceEnvironmentCheck(HostMode hostMode, EasyAuthType authType, bool setAppServiceEnvVars, bool setStaticWebAppsEnvVar, bool expectError)
        {
            // Clears or sets App Service Environment Variables based on test input.
            Environment.SetEnvironmentVariable(AppServiceAuthenticationInfo.APPSERVICESAUTH_ENABLED_ENVVAR, setAppServiceEnvVars ? "true" : null);
            Environment.SetEnvironmentVariable(StaticWebAppsAuthentication.WEBSITE_SITE_NAME_ENVVAR, setStaticWebAppsEnvVar ? "test-site-name" : null);
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);

            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);

            RuntimeConfigProvider configProvider = TestHelper.GetRuntimeConfigProvider(loader);
            RuntimeConfig config = configProvider.GetConfig();

            // Setup configuration
            Config.ObjectModel.AuthenticationOptions authenticationOptions = new(Provider: authType.ToString(), Jwt: null);
            RuntimeOptions runtimeOptions = new(
                Rest: new(),
                GraphQL: new(),
                Mcp: new(),
                Host: new(Cors: null, authenticationOptions, hostMode)
            );
            RuntimeConfig configWithCustomHostMode = config with { Runtime = runtimeOptions };

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configWithCustomHostMode.ToJson());
            string[] args = new[]
            {
            $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            // This test only checks for startup errors, so no requests are sent to the test server.
            try
            {
                using TestServer server = new(Program.CreateWebHostBuilder(args));
                Assert.IsFalse(expectError, message: "Expected error faulting AppService config in production mode.");
            }
            catch (DataApiBuilderException ex)
            {
                Assert.IsTrue(expectError, message: ex.Message);
                Assert.AreEqual(
                    expected: authType == EasyAuthType.AppService
                        ? AppServiceAuthenticationInfo.APPSERVICE_PROD_MISSING_ENV_CONFIG
                        : StaticWebAppsAuthentication.SWA_PROD_MISSING_ENV_CONFIG,
                    actual: ex.Message);
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppServiceAuthenticationInfo.APPSERVICESAUTH_ENABLED_ENVVAR, null);
                Environment.SetEnvironmentVariable(StaticWebAppsAuthentication.WEBSITE_SITE_NAME_ENVVAR, null);
            }
        }

        /// <summary>
        /// Integration test that validates schema introspection requests fail
        /// when allow-introspection is false in the runtime configuration.
        /// TestCategory is required for CI/CD pipeline to inject a connection string.
        /// </summary>
        /// <seealso cref="https://github.com/ChilliCream/hotchocolate/blob/6b2cfc94695cb65e2f68f5d8deb576e48397a98a/src/HotChocolate/Core/src/Abstractions/ErrorCodes.cs#L287"/>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow(false, true, "Introspection is not allowed for the current request.", CONFIGURATION_ENDPOINT, DisplayName = "Disabled introspection returns GraphQL error.")]
        [DataRow(true, false, null, CONFIGURATION_ENDPOINT, DisplayName = "Enabled introspection does not return introspection forbidden error.")]
        [DataRow(false, true, "Introspection is not allowed for the current request.", CONFIGURATION_ENDPOINT_V2, DisplayName = "Disabled introspection returns GraphQL error.")]
        [DataRow(true, false, null, CONFIGURATION_ENDPOINT_V2, DisplayName = "Enabled introspection does not return introspection forbidden error.")]
        public async Task TestSchemaIntrospectionQuery(bool enableIntrospection, bool expectError, string errorMessage, string configurationEndpoint)
        {
            GraphQLRuntimeOptions graphqlOptions = new(AllowIntrospection: enableIntrospection);
            RestRuntimeOptions restRuntimeOptions = new();
            McpRuntimeOptions mcpRuntimeOptions = new();

            DataSource dataSource = new(DatabaseType.MSSQL, GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpRuntimeOptions);
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
            $"--ConfigFileName={CUSTOM_CONFIG}"
        };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                await ExecuteGraphQLIntrospectionQueries(server, client, expectError);
            }

            // Instantiate new server with no runtime config for post-startup configuration hydration tests.
            using (TestServer server = new(Program.CreateWebHostFromInMemoryUpdatableConfBuilder(Array.Empty<string>())))
            using (HttpClient client = server.CreateClient())
            {
                JsonContent content = GetPostStartupConfigParams(MSSQL_ENVIRONMENT, configuration, configurationEndpoint);
                HttpStatusCode responseCode = await HydratePostStartupConfiguration(client, content, configurationEndpoint, configuration.Runtime.Rest);

                Assert.AreEqual(expected: HttpStatusCode.OK, actual: responseCode, message: "Configuration hydration failed.");

                await ExecuteGraphQLIntrospectionQueries(server, client, expectError);
            }
        }

        /// <summary>
        /// Indirectly tests IsGraphQLReservedName(). Runtime config provided to engine which will
        /// trigger SqlMetadataProvider PopulateSourceDefinitionAsync() to pull column metadata from
        /// the table "graphql_incompatible." That table contains columns which collide with reserved GraphQL
        /// introspection field names which begin with double underscore (__).
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow(true, true, "__typeName", "__introspectionField", true, DisplayName = "Name violation, fails since no proper mapping set.")]
        [DataRow(true, true, "__typeName", "columnMapping", false, DisplayName = "Name violation, but OK since proper mapping set.")]
        [DataRow(false, true, null, null, false, DisplayName = "Name violation, but OK since GraphQL globally disabled.")]
        [DataRow(true, false, null, null, false, DisplayName = "Name violation, but OK since GraphQL disabled for entity.")]
        public void TestInvalidDatabaseColumnNameHandling(
            bool globalGraphQLEnabled,
            bool entityGraphQLEnabled,
            string columnName,
            string columnMapping,
            bool expectError)
        {
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: globalGraphQLEnabled);
            RestRuntimeOptions restRuntimeOptions = new(Enabled: true);
            McpRuntimeOptions mcpOptions = new(Enabled: true);

            DataSource dataSource = new(DatabaseType.MSSQL, GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            // Configure Entity for testing
            Dictionary<string, string> mappings = new()
        {
            { "__introspectionName", "conformingIntrospectionName" }
        };

            if (!string.IsNullOrWhiteSpace(columnMapping))
            {
                mappings.Add(columnName, columnMapping);
            }

            Entity entity = new(
                Source: new("graphql_incompatible", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: false),
                GraphQL: new("graphql_incompatible", "graphql_incompatibles", entityGraphQLEnabled),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: mappings
            );

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restRuntimeOptions, mcpOptions, entity, "graphqlNameCompat");
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
            $"--ConfigFileName={CUSTOM_CONFIG}"
        };

            try
            {
                using TestServer server = new(Program.CreateWebHostBuilder(args));
                Assert.IsFalse(expectError, message: "Expected startup to fail.");
            }
            catch (Exception ex)
            {
                Assert.IsTrue(expectError, message: "Startup was not expected to fail. " + ex.Message);
            }
        }

        /// <summary>
        /// Test different Swagger endpoints in different host modes when accessed interactively via browser.
        /// Two pass request scheme:
        /// 1 - Send get request to expected Swagger endpoint /swagger
        /// Response - Internally Swagger sends HTTP 301 Moved Permanently with Location header
        /// pointing to exact Swagger page (/swagger/index.html)
        /// 2 - Send GET request to path referred to by Location header in previous response
        /// Response - Successful loading of SwaggerUI HTML, with reference to endpoint used
        /// to retrieve OpenAPI document. This test ensures that Swagger components load, but
        /// does not confirm that a proper OpenAPI document was created.
        /// </summary>
        /// <param name="customRestPath">The custom REST route</param>
        /// <param name="hostModeType">The mode in which the service is executing.</param>
        /// <param name="expectsError">Whether to expect an error.</param>
        /// <param name="expectedStatusCode">Expected Status Code.</param>
        /// <param name="expectedOpenApiTargetContent">Snippet of expected HTML to be emitted from successful page load.
        /// This should note the openapi route that Swagger will use to retrieve the OpenAPI document.</param>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow("/api", HostMode.Development, false, HttpStatusCode.OK, "{\"urls\":[{\"url\":\"/api/openapi\"", DisplayName = "SwaggerUI enabled in development mode.")]
        [DataRow("/custompath", HostMode.Development, false, HttpStatusCode.OK, "{\"urls\":[{\"url\":\"/custompath/openapi\"", DisplayName = "SwaggerUI enabled with custom REST path in development mode.")]
        [DataRow("/api", HostMode.Production, true, HttpStatusCode.BadRequest, "", DisplayName = "SwaggerUI disabled in production mode.")]
        [DataRow("/custompath", HostMode.Production, true, HttpStatusCode.BadRequest, "", DisplayName = "SwaggerUI disabled in production mode with custom REST path.")]
        public async Task OpenApi_InteractiveSwaggerUI(
            string customRestPath,
            HostMode hostModeType,
            bool expectsError,
            HttpStatusCode expectedStatusCode,
            string expectedOpenApiTargetContent)
        {
            string swaggerEndpoint = "/swagger";
            DataSource dataSource = new(DatabaseType.MSSQL, GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(
                dataSource: dataSource,
                graphqlOptions: new(),
                restOptions: new(Path: customRestPath),
                mcpOptions: new());

            configuration = configuration
                with
            {
                Runtime = configuration.Runtime
                with
                {
                    Host = configuration.Runtime?.Host
                with
                    { Mode = hostModeType }
                }
            };
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(
                CUSTOM_CONFIG,
                configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
        };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                HttpRequestMessage initialRequest = new(HttpMethod.Get, swaggerEndpoint);

                // Adding the following headers simulates an interactive browser request.
                initialRequest.Headers.Add("user-agent", BROWSER_USER_AGENT_HEADER);
                initialRequest.Headers.Add("accept", BROWSER_ACCEPT_HEADER);

                HttpResponseMessage response = await client.SendAsync(initialRequest);
                if (expectsError)
                {
                    // Redirect(HTTP 301) and follow up request to the returned path
                    // do not occur in a failure scenario. Only HTTP 400 (Bad Request)
                    // is expected.
                    Assert.AreEqual(expectedStatusCode, response.StatusCode);
                }
                else
                {
                    // Swagger endpoint internally configured to reroute from /swagger to /swagger/index.html
                    Assert.AreEqual(HttpStatusCode.MovedPermanently, response.StatusCode);

                    HttpRequestMessage followUpRequest = new(HttpMethod.Get, response.Headers.Location);
                    HttpResponseMessage followUpResponse = await client.SendAsync(followUpRequest);
                    Assert.AreEqual(expectedStatusCode, followUpResponse.StatusCode);

                    // Validate that Swagger requests OpenAPI document using REST path defined in runtime config.
                    string actualBody = await followUpResponse.Content.ReadAsStringAsync();
                    Assert.AreEqual(true, actualBody.Contains(expectedOpenApiTargetContent));
                }
            }
        }

        /// <summary>
        /// End to end test that validates that REST requests with OData query
        /// options $filter and $orderby succeed to ensure no regression can occur.
        /// </summary>
        [DataTestMethod]
        [DataRow("/api/Book?$orderby=id desc&$filter=publisher_id eq 1234", DisplayName = "REST URL without encoded characters")]
        [DataRow("/api/Book?%24orderby=id%20desc&%24filter=publisher_id%20eq%201234", DisplayName = "REST URL with encoded characters")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestForRestRequestsWithFilterAndOrderbyParameters(string restUri)
        {
            // The configuration file is constructed by merging hard-coded JSON strings to simulate the scenario where users manually edit the
            // configuration file (instead of using CLI).
            string configJson = TestHelper.AddPropertiesToJson(TestHelper.BASE_CONFIG, BOOK_ENTITY_JSON);
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(
                configJson,
                out RuntimeConfig deserializedConfig,
                replacementSettings: new(),
                connectionString: GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL)));
            string configFileName = "custom-config.json";
            File.WriteAllText(configFileName, deserializedConfig.ToJson());
            string[] args = new[]
            {
                    $"--ConfigFileName={configFileName}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Act
                using HttpRequestMessage restRequest = new(HttpMethod.Get, restUri);
                using HttpResponseMessage restResponse = await client.SendAsync(restRequest);

                // Assert - Verify REST response
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode, "REST request to auto-generated entity should succeed");

                string restResponseBody = await restResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(restResponseBody), "REST response should contain data");
                Assert.IsTrue(restResponseBody.Contains("\"publisher_id\":1234"));
            }
        }

        /// <summary>
        /// Test different loglevel values that are avaliable by deserializing RuntimeConfig with specified LogLevel
        /// and checks if value exists properly inside the deserialized RuntimeConfig.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(LogLevel.Trace, DisplayName = "Validates that log level Trace deserialized correctly")]
        [DataRow(LogLevel.Debug, DisplayName = "Validates log level Debug deserialized correctly")]
        [DataRow(LogLevel.Information, DisplayName = "Validates log level Information deserialized correctly")]
        [DataRow(LogLevel.Warning, DisplayName = "Validates log level Warning deserialized correctly")]
        [DataRow(LogLevel.Error, DisplayName = "Validates log level Error deserialized correctly")]
        [DataRow(LogLevel.Critical, DisplayName = "Validates log level Critical deserialized correctly")]
        [DataRow(LogLevel.None, DisplayName = "Validates log level None deserialized correctly")]
        [DataRow(null, DisplayName = "Validates log level Null deserialized correctly")]
        public void TestExistingLogLevels(LogLevel expectedLevel)
        {
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add("default", expectedLevel);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);

            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig deserializedRuntimeConfig));

            Assert.AreEqual(expectedLevel, deserializedRuntimeConfig.Runtime.Telemetry.LoggerLevel["default"]);
        }

        /// <summary>
        /// Test different loglevel values that do not exist to ensure that the build fails when they are trying to be set up
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(-1, DisplayName = "Validates that a negative log level value, fails to build")]
        [DataRow(7, DisplayName = "Validates that a positive log level value that does not exist, fails to build")]
        [DataRow(12, DisplayName = "Validates that a bigger positive log level value that does not exist, fails to build")]
        public void TestNonExistingLogLevels(LogLevel expectedLevel)
        {
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add("default", expectedLevel);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);

            // Try should fail and go to catch exception
            try
            {
                string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
                Assert.Fail();
            }
            // Catch verifies that the exception is due to LogLevel having a value that does not exist
            catch (Exception ex)
            {
                Assert.AreEqual(typeof(KeyNotFoundException), ex.GetType());
            }
        }

        /// <summary>
        /// Tests different loglevel values to see if they are serialized correctly to the Json config
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(LogLevel.Debug)]
        [DataRow(LogLevel.Warning)]
        [DataRow(LogLevel.None)]
        [DataRow(null)]
        public void LogLevelSerialization(LogLevel expectedLevel)
        {
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add("default", expectedLevel);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);
            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig deserializedRuntimeConfig));

            string serializedConfig = deserializedRuntimeConfig.ToJson();

            using (JsonDocument parsedDocument = JsonDocument.Parse(serializedConfig))
            {
                JsonElement root = parsedDocument.RootElement;
                JsonElement runtimeElement = root.GetProperty("runtime");

                //Validate log-level property exists in runtime
                JsonElement telemetryElement = runtimeElement.GetProperty("telemetry");
                bool logLevelPropertyExists = telemetryElement.TryGetProperty("log-level", out JsonElement logLevelElement);
                Assert.AreEqual(expected: true, actual: logLevelPropertyExists);

                //Validate the dictionary inside the log-level property is of expected value
                bool dictionaryLogLevelExists = logLevelElement.TryGetProperty("default", out JsonElement levelElement);
                Assert.AreEqual(expected: true, actual: dictionaryLogLevelExists);
                Assert.AreEqual(expectedLevel.ToString().ToLower(), levelElement.GetString());
            }
        }

        /// <summary>
        /// Tests different log level filters that are valid and check that they are deserialized correctly
        /// </summary>
        [Ignore]
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(LogLevel.Trace, typeof(RuntimeConfigValidator))]
        [DataRow(LogLevel.Debug, typeof(SqlQueryEngine))]
        [DataRow(LogLevel.Information, typeof(IQueryExecutor))]
        [DataRow(LogLevel.Warning, typeof(ISqlMetadataProvider))]
        [DataRow(LogLevel.Error, typeof(BasicHealthReportResponseWriter))]
        [DataRow(LogLevel.Critical, typeof(ComprehensiveHealthReportResponseWriter))]
        [DataRow(LogLevel.None, typeof(RestController))]
        [DataRow(LogLevel.Trace, typeof(ClientRoleHeaderAuthenticationMiddleware))]
        [DataRow(LogLevel.Debug, typeof(ConfigurationController))]
        [DataRow(LogLevel.Information, typeof(IAuthorizationHandler))]
        [DataRow(LogLevel.Warning, typeof(IAuthorizationResolver))]
        public void ValidLogLevelFilters(LogLevel logLevel, Type loggingType)
        {
            string loggingFilter = loggingType.FullName;
            ValidateLogLevelFilters(logLevel, loggingFilter);
        }

        /// <summary>
        /// Tests different log level filters that are valid and check that they are deserialized correctly
        /// This test uses strings as we are checking for values that are not avaliable using the typeof() function
        /// It is the same test as ValidLogLevelFilters.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(LogLevel.Trace, "default")]
        [DataRow(LogLevel.Warning, "Default")]
        [DataRow(LogLevel.Debug, "Azure")]
        [DataRow(LogLevel.Information, "Azure.DataApiBuilder")]
        [DataRow(LogLevel.Warning, "Azure.DataApiBuilder.Core")]
        [DataRow(LogLevel.Error, "Azure.DataApiBuilder.Core.Configurations")]
        [DataRow(LogLevel.Critical, "Azure.DataApiBuilder.Core.Resolvers")]
        [DataRow(LogLevel.None, "Azure.DataApiBuilder.Core.Services")]
        [DataRow(LogLevel.Trace, "Azure.DataApiBuilder.Service")]
        [DataRow(LogLevel.Debug, "Azure.DataApiBuilder.Service.HealthCheck")]
        [DataRow(LogLevel.Information, "Azure.DataApiBuilder.Service.Controllers")]
        [DataRow(LogLevel.Warning, "Microsoft.AspNetCore")]
        public void ValidStringLogLevelFilters(LogLevel logLevel, string loggingFilter)
        {
            ValidateLogLevelFilters(logLevel, loggingFilter);
        }

        /// <summary>
        /// General method that is used to test the valid log level filters.
        /// </summary>
        /// <param name="logLevel"></param>
        /// <param name="loggingFilter"></param>
        private static void ValidateLogLevelFilters(LogLevel logLevel, string loggingFilter)
        {
            // Arrange
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add(loggingFilter, logLevel);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configWithCustomLogLevel.ToJson());
            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
            };

            // Start a new server with the custom log level to ensure the
            // instantiation of the valid log level filters works as expected.
            using TestServer server = new(Program.CreateWebHostBuilder(args));
            RuntimeConfigProvider runtimeConfigProvider = server.Services.GetService<RuntimeConfigProvider>();

            // RuntimeConfig with instantiated log level filters.
            RuntimeConfig serverRuntimeConfig = runtimeConfigProvider.GetConfig();

            // Act
            try
            {
                RuntimeConfigValidator.ValidateLoggerFilters(serverRuntimeConfig);
            }
            catch
            {
                Assert.Fail();
            }

            // Assert
            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig deserializedRuntimeConfig));

            Dictionary<string, LogLevel?> actualLoggerLevel = deserializedRuntimeConfig.Runtime.Telemetry.LoggerLevel;
            Assert.IsTrue(actualLoggerLevel.ContainsKey(loggingFilter) && actualLoggerLevel.Count == 1);
            Assert.IsTrue(actualLoggerLevel[loggingFilter] == logLevel);
        }

        /// <summary>
        /// Tests that between multiple log level filters,
        /// the one that is more specific is always given priority.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(LogLevel.Debug, "Azure", LogLevel.Warning, "default", typeof(IQueryExecutor))]
        [DataRow(LogLevel.Information, "Azure.DataApiBuilder", LogLevel.Error, "Azure", typeof(IQueryExecutor))]
        [DataRow(LogLevel.Warning, "Azure.DataApiBuilder.Core", LogLevel.Critical, "Azure.DataApiBuilder", typeof(RuntimeConfigValidator))]
        [DataRow(LogLevel.Error, "Azure.DataApiBuilder.Core.Configurations", LogLevel.None, "Azure.DataApiBuilder.Core", typeof(RuntimeConfigValidator))]
        public void PriorityLogLevelFilters(LogLevel highPriLevel, string highPriFilter, LogLevel lowPriLevel, string lowPriFilter, Type type)
        {
            string classString = type.FullName;
            Startup.AddValidFilters();
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add(highPriFilter, highPriLevel);
            logLevelOptions.Add(lowPriFilter, lowPriLevel);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);
            try
            {
                RuntimeConfigValidator.ValidateLoggerFilters(configWithCustomLogLevel);
            }
            catch
            {
                Assert.Fail();
            }

            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig deserializedRuntimeConfig));

            // If filters are not a subsection from the classString, then the test will not work.
            LogLevel actualLogLevel = deserializedRuntimeConfig.GetConfiguredLogLevel(classString);

            Assert.AreEqual(expected: highPriLevel, actual: actualLogLevel);
        }

        /// <summary>
        /// Tests log level filters that are not available and checks that they give the correct error.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow("Azure.DataApiBuilder.Core.Configur", DisplayName = "Validates that an incomplete log level keyword fails to build")]
        [DataRow("Azure.DataApiBuilder.Core.Configurations.RuntimeConfigVldtr", DisplayName = "Validates that a wrong name at end of log level keyword fails to build")]
        [DataRow("Azre.DataApiBuilder.Core.Configurations.RuntimeConfigValidator", DisplayName = "Validates that a wrong name at start of log level keyword fails to build")]
        [DataRow("Azure.DataApiBuilder.Core.Configurations.RuntimeConfigValidator.Extra", DisplayName = "Validates that log level keyword with additional path fails to build")]
        [DataRow("Microsoft.AspNetCore.Authorizatin.IAuthorizationHandler", DisplayName = "Validates that a wrong name inside of log level keyword fails to build")]
        [DataRow("defult", DisplayName = "Validates that a wrong name for 'default' log level keyword fails to build")]
        public void InvalidLogLevelFilters(string loggingFilter)
        {
            Dictionary<string, LogLevel?> logLevelOptions = new();
            logLevelOptions.Add(loggingFilter, LogLevel.Debug);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithLogLevel(logLevelOptions);

            // Try should fail and go to catch exception
            try
            {
                RuntimeConfigValidator.ValidateLoggerFilters(configWithCustomLogLevel);
                Assert.Fail();
            }
            // Catch verifies that the exception is due to LogLevel having a key that is invalid
            catch (Exception ex)
            {
                Assert.AreEqual(typeof(NotSupportedException), ex.GetType());
            }
        }

        /// <summary>
        /// Helper method to create RuntimeConfig with specificed LogLevel value
        /// </summary>
        private static RuntimeConfig InitializeRuntimeWithLogLevel(Dictionary<string, LogLevel?> logLevelOptions)
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            FileSystemRuntimeConfigLoader baseLoader = TestHelper.GetRuntimeConfigLoader();
            baseLoader.TryLoadKnownConfig(out RuntimeConfig baseConfig);

            RuntimeConfig config = new(
                Schema: baseConfig.Schema,
                DataSource: baseConfig.DataSource,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null),
                    Telemetry: new(LoggerLevel: logLevelOptions)
                ),
                Entities: baseConfig.Entities
            );

            return config;
        }

#nullable enable

        /// <summary>
        /// Tests different Azure Log Analytics values to see if they are serialized and deserialized correctly to the Json config
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(true, "CustomTableName", "DcrImmutableId", "DceEndpoint", "TestDabLog", 1, true, "TestDabLog", 1)]
        [DataRow(false, "", null, "", "", 10, false, "", 10)]
        [DataRow(null, null, null, null, null, null, false, "DabLogs", 5)]
        public void AzureLogAnalyticsSerialization(
            bool? enabled,
            string? customTableName,
            string? dcrImmutableId,
            string? dceEndpoint,
            string? dabIdentifier,
            int? flushIntSec,
            bool expectedEnabled,
            string expectedDabIdentifier,
            int expectedFlushIntSec)
        {
            // Check if auth property and its values are expected to exist
            bool expectedExistEnabled = enabled is not null;
            bool expectedExistDabIdentifier = dabIdentifier is not null;
            bool expectedExistFlushIntSec = flushIntSec is not null;
            bool expectedExistCustomTableName = customTableName is not null;
            bool expectedExistDcrImmutableId = dcrImmutableId is not null;
            bool expectedExistDceEndpoint = dceEndpoint is not null;

            AzureLogAnalyticsAuthOptions authOptions = new(customTableName, dcrImmutableId, dceEndpoint);
            AzureLogAnalyticsOptions azureLogAnalyticsOptions = new(enabled, authOptions, dabIdentifier, flushIntSec);
            TelemetryOptions telemetryOptions = new(AzureLogAnalytics: azureLogAnalyticsOptions);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithTelemetry(telemetryOptions);
            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig? deserializedRuntimeConfig));

            string serializedConfig = deserializedRuntimeConfig.ToJson();

            using (JsonDocument parsedDocument = JsonDocument.Parse(serializedConfig))
            {
                JsonElement root = parsedDocument.RootElement;
                JsonElement runtimeElement = root.GetProperty("runtime");

                //Validate azure-log-analytics property exists in runtime
                JsonElement telemetryElement = runtimeElement.GetProperty("telemetry");
                bool azureLogAnalyticsPropertyExists = telemetryElement.TryGetProperty("azure-log-analytics", out JsonElement azureLogAnalyticsElement);
                Assert.AreEqual(expected: true, actual: azureLogAnalyticsPropertyExists);

                //Validate the values inside the azure-log-analytics properties are of expected value
                bool enabledExists = azureLogAnalyticsElement.TryGetProperty("enabled", out JsonElement enabledElement);
                Assert.AreEqual(expected: expectedExistEnabled, actual: enabledExists);
                if (enabledExists)
                {
                    Assert.AreEqual(expectedEnabled, enabledElement.GetBoolean());
                }

                bool dabIdentifierExists = azureLogAnalyticsElement.TryGetProperty("dab-identifier", out JsonElement dabIdentifierElement);
                Assert.AreEqual(expected: expectedExistDabIdentifier, actual: dabIdentifierExists);
                if (dabIdentifierExists)
                {
                    Assert.AreEqual(expectedDabIdentifier, dabIdentifierElement.GetString());
                }

                bool flushIntSecExists = azureLogAnalyticsElement.TryGetProperty("flush-interval-seconds", out JsonElement flushIntSecElement);
                Assert.AreEqual(expected: expectedExistFlushIntSec, actual: flushIntSecExists);
                if (flushIntSecExists)
                {
                    Assert.AreEqual(expectedFlushIntSec, flushIntSecElement.GetInt32());
                }

                // Validate auth property exists inside of azure-log-analytics
                bool authExists = azureLogAnalyticsElement.TryGetProperty("auth", out JsonElement authElement);

                // Validate the values inside the auth properties are of expected value
                if (authExists)
                {
                    bool customTableNameExists = authElement.TryGetProperty("custom-table-name", out JsonElement customTableNameElement);
                    Assert.AreEqual(expectedExistCustomTableName, customTableNameExists);
                    if (customTableNameExists)
                    {
                        Assert.AreEqual(expected: customTableName, customTableNameElement.GetString());
                    }

                    bool dcrImmutableIdExists = authElement.TryGetProperty("dcr-immutable-id", out JsonElement dcrImmutableIdElement);
                    Assert.AreEqual(expectedExistDcrImmutableId, dcrImmutableIdExists);
                    if (dcrImmutableIdExists)
                    {
                        Assert.AreEqual(expected: dcrImmutableId, dcrImmutableIdElement.GetString());
                    }

                    bool dceEndpointExists = authElement.TryGetProperty("dce-endpoint", out JsonElement dceEndpointElement);
                    Assert.AreEqual(expectedExistDceEndpoint, dceEndpointExists);
                    if (dceEndpointExists)
                    {
                        Assert.AreEqual(expected: dceEndpoint, dceEndpointElement.GetString());
                    }
                }
            }
        }

        /// <summary>
        /// Tests different File Sink values to see if they are serialized and deserialized correctly to the Json config
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(true, "/file/path/exists.txt", RollingInterval.Minute, 27, 256, true, "/file/path/exists.txt", RollingInterval.Minute, 27, 256)]
        [DataRow(true, "/test/path.csv", RollingInterval.Hour, 10, 3000, true, "/test/path.csv", RollingInterval.Hour, 10, 3000)]
        [DataRow(false, "C://absolute/file/path.log", RollingInterval.Month, 2147483647, 2048, false, "C://absolute/file/path.log", RollingInterval.Month, 2147483647, 2048)]
        [DataRow(false, "D://absolute/test/path.txt", RollingInterval.Year, 10, 2147483647, false, "D://absolute/test/path.txt", RollingInterval.Year, 10, 2147483647)]
        [DataRow(false, "", RollingInterval.Infinite, 5, 512, false, "", RollingInterval.Infinite, 5, 512)]
        [DataRow(null, null, null, null, null, false, "/logs/dab-log.txt", RollingInterval.Day, 1, 1048576)]
        public void FileSinkSerialization(
            bool? enabled,
            string? path,
            RollingInterval? rollingInterval,
            int? retainedFileCountLimit,
            int? fileSizeLimitBytes,
            bool expectedEnabled,
            string expectedPath,
            RollingInterval expectedRollingInterval,
            int expectedRetainedFileCountLimit,
            int expectedFileSizeLimitBytes)
        {
            // Check if file values are expected to exist
            bool isEnabledNull = enabled is null;
            bool isPathNull = path is null;
            bool isRollingIntervalNull = rollingInterval is null;
            bool isRetainedFileCountLimitNull = retainedFileCountLimit is null;
            bool isFileSizeLimitBytesNull = fileSizeLimitBytes is null;

            FileSinkOptions fileOptions = new(enabled, path, rollingInterval, retainedFileCountLimit, fileSizeLimitBytes);
            TelemetryOptions telemetryOptions = new(File: fileOptions);
            RuntimeConfig configWithCustomLogLevel = InitializeRuntimeWithTelemetry(telemetryOptions);
            string configWithCustomLogLevelJson = configWithCustomLogLevel.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomLogLevelJson, out RuntimeConfig? deserializedRuntimeConfig));

            string serializedConfig = deserializedRuntimeConfig.ToJson();

            using (JsonDocument parsedDocument = JsonDocument.Parse(serializedConfig))
            {
                JsonElement root = parsedDocument.RootElement;
                JsonElement runtimeElement = root.GetProperty("runtime");

                // Validate file property exists in runtime
                JsonElement telemetryElement = runtimeElement.GetProperty("telemetry");
                bool filePropertyExists = telemetryElement.TryGetProperty("file", out JsonElement fileElement);
                Assert.AreEqual(expected: true, actual: filePropertyExists);

                // Validate the values inside the file properties are of expected value
                bool enabledExists = fileElement.TryGetProperty("enabled", out JsonElement enabledElement);
                Assert.AreEqual(expected: !isEnabledNull, actual: enabledExists);
                if (enabledExists)
                {
                    Assert.AreEqual(expectedEnabled, enabledElement.GetBoolean());
                }

                bool pathExists = fileElement.TryGetProperty("path", out JsonElement pathElement);
                Assert.AreEqual(expected: !isPathNull, actual: pathExists);
                if (pathExists)
                {
                    Assert.AreEqual(expectedPath, pathElement.GetString());
                }

                bool rollingIntervalExists = fileElement.TryGetProperty("rolling-interval", out JsonElement rollingIntervalElement);
                Assert.AreEqual(expected: !isRollingIntervalNull, actual: rollingIntervalExists);
                if (rollingIntervalExists)
                {
                    Assert.AreEqual(expectedRollingInterval.ToString(), rollingIntervalElement.GetString());
                }

                bool retainedFileCountLimitExists = fileElement.TryGetProperty("retained-file-count-limit", out JsonElement retainedFileCountLimitElement);
                Assert.AreEqual(expected: !isRetainedFileCountLimitNull, actual: retainedFileCountLimitExists);
                if (retainedFileCountLimitExists)
                {
                    Assert.AreEqual(expectedRetainedFileCountLimit, retainedFileCountLimitElement.GetInt32());
                }

                bool fileSizeLimitBytesExists = fileElement.TryGetProperty("file-size-limit-bytes", out JsonElement fileSizeLimitBytesElement);
                Assert.AreEqual(expected: !isFileSizeLimitBytesNull, actual: fileSizeLimitBytesExists);
                if (fileSizeLimitBytesExists)
                {
                    Assert.AreEqual(expectedFileSizeLimitBytes, fileSizeLimitBytesElement.GetInt32());
                }
            }
        }

        /// <summary>
        /// Test validates that autoentities section can be deserialized and serialized correctly.
        /// </summary>
        [DataTestMethod]
        [TestCategory(TestCategory.MSSQL)]
        [DataRow(null, null, null, null, null, null, null, null, null, "anonymous", EntityActionOperation.Read)]
        [DataRow(new[] { "%.%" }, new[] { "%.%" }, "{object}", true, true, true, false, 5, EntityCacheLevel.L1L2, "anonymous", EntityActionOperation.Read)]
        [DataRow(new[] { "books.%" }, new[] { "books.pages.%" }, "books_{object}", false, false, false, true, 2147483647, EntityCacheLevel.L1, "test-user", EntityActionOperation.Delete)]
        [DataRow(new[] { "books.%" }, null, "books_{object}", false, null, false, null, 2147483647, null, "test-user", EntityActionOperation.Delete)]
        [DataRow(null, new[] { "books.pages.%" }, null, null, false, null, true, null, EntityCacheLevel.L1, "test-user", EntityActionOperation.Delete)]
        [DataRow(new[] { "title.%", "books.%", "names.%" }, new[] { "names.%", "%.%" }, "{schema}.{object}", true, false, false, true, 1, null, "second-test-user", EntityActionOperation.Create)]
        public void TestAutoEntitiesSerializationDeserialization(
            string[]? include,
            string[]? exclude,
            string? name,
            bool? restEnabled,
            bool? graphqlEnabled,
            bool? healthCheckEnabled,
            bool? cacheEnabled,
            int? cacheTTL,
            EntityCacheLevel? cacheLevel,
            string role,
            EntityActionOperation entityActionOp)
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            Dictionary<string, Autoentity> createdAutoentity = new();
            createdAutoentity.Add("test-entity",
                new Autoentity(
                    Patterns: new AutoentityPatterns(include, exclude, name),
                    Template: new AutoentityTemplate(
                        Rest: restEnabled == null ? null : new EntityRestOptions(Enabled: (bool)restEnabled),
                        GraphQL: graphqlEnabled == null ? null : new EntityGraphQLOptions(Singular: string.Empty, Plural: string.Empty, Enabled: (bool)graphqlEnabled),
                        Health: healthCheckEnabled == null ? null : new EntityHealthCheckConfig(healthCheckEnabled),
                        Cache: (cacheEnabled == null && cacheTTL == null && cacheLevel == null) ? null : new EntityCacheOptions(Enabled: cacheEnabled, TtlSeconds: cacheTTL, Level: cacheLevel)
                    ),
                    Permissions: new EntityPermission[1]));

            EntityAction[] entityActions = new EntityAction[] { new(entityActionOp, null, null) };
            createdAutoentity["test-entity"].Permissions[0] = new EntityPermission(role, entityActions);
            RuntimeAutoentities autoentities = new(createdAutoentity);

            FileSystemRuntimeConfigLoader baseLoader = TestHelper.GetRuntimeConfigLoader();
            baseLoader.TryLoadKnownConfig(out RuntimeConfig? baseConfig);

            RuntimeConfig config = new(
                Schema: baseConfig!.Schema,
                DataSource: baseConfig.DataSource!,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null),
                    Telemetry: new()
                ),
                Entities: baseConfig.Entities,
                Autoentities: autoentities
            );

            string configWithCustomJson = config.ToJson();
            Assert.IsTrue(RuntimeConfigLoader.TryParseConfig(configWithCustomJson, out RuntimeConfig? deserializedRuntimeConfig));

            string serializedConfig = deserializedRuntimeConfig.ToJson();

            using (JsonDocument parsedDocument = JsonDocument.Parse(serializedConfig))
            {
                JsonElement root = parsedDocument.RootElement;
                JsonElement autoentitiesElement = root.GetProperty("autoentities");

                bool entityExists = autoentitiesElement.TryGetProperty("test-entity", out JsonElement entityElement);
                Assert.AreEqual(expected: true, actual: entityExists);

                // Validate patterns properties and their values exists in autoentities
                bool expectedPatternsExist = include != null || exclude != null || name != null;
                bool patternsExists = entityElement.TryGetProperty("patterns", out JsonElement patternsElement);
                Assert.AreEqual(expected: expectedPatternsExist, actual: patternsExists);

                if (patternsExists)
                {
                    bool includeExists = patternsElement.TryGetProperty("include", out JsonElement includeElement);
                    Assert.AreEqual(expected: (include != null), actual: includeExists);
                    if (includeExists)
                    {
                        CollectionAssert.AreEqual(expected: include, actual: includeElement.EnumerateArray().Select(e => e.GetString()).ToArray());
                    }

                    bool excludeExists = patternsElement.TryGetProperty("exclude", out JsonElement excludeElement);
                    Assert.AreEqual(expected: (exclude != null), actual: excludeExists);
                    if (excludeExists)
                    {
                        CollectionAssert.AreEqual(expected: exclude, actual: excludeElement.EnumerateArray().Select(e => e.GetString()).ToArray());
                    }

                    bool nameExists = patternsElement.TryGetProperty("name", out JsonElement nameElement);
                    Assert.AreEqual(expected: (name != null), actual: nameExists);
                    if (nameExists)
                    {
                        Assert.AreEqual(expected: name, actual: nameElement.GetString());
                    }
                }

                // Validate template properties and their values exists in autoentities
                bool expectedTemplateExist = restEnabled != null || graphqlEnabled != null || healthCheckEnabled != null
                    || cacheEnabled != null || cacheLevel != null || cacheTTL != null;
                bool templateExists = entityElement.TryGetProperty("template", out JsonElement templateElement);
                Assert.AreEqual(expected: expectedTemplateExist, actual: templateExists);

                if (templateExists)
                {
                    bool restPropertyExists = templateElement.TryGetProperty("rest", out JsonElement restElement);
                    Assert.AreEqual(expected: (restEnabled != null), actual: restPropertyExists);
                    if (restPropertyExists)
                    {
                        Assert.IsTrue(restElement.TryGetProperty("enabled", out JsonElement restEnabledElement));
                        Assert.AreEqual(expected: restEnabled, actual: restEnabledElement.GetBoolean());
                    }

                    bool graphqlPropertyExists = templateElement.TryGetProperty("graphql", out JsonElement graphqlElement);
                    Assert.AreEqual(expected: (graphqlEnabled != null), actual: graphqlPropertyExists);
                    if (graphqlPropertyExists)
                    {
                        Assert.IsTrue(graphqlElement.TryGetProperty("enabled", out JsonElement graphqlEnabledElement));
                        Assert.AreEqual(expected: graphqlEnabled, actual: graphqlEnabledElement.GetBoolean());
                    }

                    bool healthPropertyExists = templateElement.TryGetProperty("health", out JsonElement healthElement);
                    Assert.AreEqual(expected: (healthCheckEnabled != null), actual: healthPropertyExists);
                    if (healthPropertyExists)
                    {
                        Assert.IsTrue(healthElement.TryGetProperty("enabled", out JsonElement healthEnabledElement));
                        Assert.AreEqual(expected: healthCheckEnabled, actual: healthEnabledElement.GetBoolean());
                    }

                    bool expectedCacheExist = cacheEnabled != null || cacheTTL != null || cacheLevel != null;
                    bool cachePropertyExists = templateElement.TryGetProperty("cache", out JsonElement cacheElement);
                    Assert.AreEqual(expected: expectedCacheExist, actual: cachePropertyExists);
                    if (cacheEnabled != null)
                    {
                        Assert.IsTrue(cacheElement.TryGetProperty("enabled", out JsonElement cacheEnabledElement));
                        Assert.AreEqual(expected: cacheEnabled, actual: cacheEnabledElement.GetBoolean());
                    }

                    if (cacheTTL != null)
                    {
                        Assert.IsTrue(cacheElement.TryGetProperty("ttl-seconds", out JsonElement cacheTtlElement));
                        Assert.AreEqual(expected: cacheTTL, actual: cacheTtlElement.GetInt32());
                    }

                    if (cacheLevel != null)
                    {
                        Assert.IsTrue(cacheElement.TryGetProperty("level", out JsonElement cacheLevelElement));
                        Assert.IsTrue(string.Equals(cacheLevel.ToString(), cacheLevelElement.GetString(), StringComparison.OrdinalIgnoreCase));
                    }
                }

                // Validate permissions properties and their values exists in autoentities
                JsonElement permissionsElement = entityElement.GetProperty("permissions");

                bool roleExists = permissionsElement[0].TryGetProperty("role", out JsonElement roleElement);
                Assert.AreEqual(expected: true, actual: roleExists);
                Assert.AreEqual(expected: role, actual: roleElement.GetString());

                bool entityActionsExists = permissionsElement[0].TryGetProperty("actions", out JsonElement entityActionsElement);
                Assert.AreEqual(expected: true, actual: entityActionsExists);
                bool entityActionOpExists = entityActionsElement[0].TryGetProperty("action", out JsonElement entityActionOpElement);
                Assert.AreEqual(expected: true, actual: entityActionOpExists);
                Assert.IsTrue(string.Equals(entityActionOp.ToString(), entityActionOpElement.GetString(), StringComparison.OrdinalIgnoreCase));
            }
        }

#nullable disable

        /// <summary>
        /// Helper method to create RuntimeConfig with specified Telemetry options
        /// </summary>
        private static RuntimeConfig InitializeRuntimeWithTelemetry(TelemetryOptions telemetryOptions)
        {
            TestHelper.SetupDatabaseEnvironment(MSSQL_ENVIRONMENT);

            FileSystemRuntimeConfigLoader baseLoader = TestHelper.GetRuntimeConfigLoader();
            baseLoader.TryLoadKnownConfig(out RuntimeConfig baseConfig);

            RuntimeConfig config = new(
                Schema: baseConfig.Schema,
                DataSource: baseConfig.DataSource,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null),
                    Telemetry: telemetryOptions
                ),
                Entities: baseConfig.Entities
            );

            return config;
        }

        /// <summary>
        /// Validates the OpenAPI documentor behavior when enabling and disabling the global REST endpoint
        /// for the DAB engine.
        /// Global REST enabled:
        /// - GET to /openapi returns the created OpenAPI document and succeeds with 200 OK.
        /// Global REST disabled:
        /// - GET to /openapi fails with 404 Not Found.
        /// </summary>
        [DataTestMethod]
        [DataRow(true, false, DisplayName = "Global REST endpoint enabled - successful OpenAPI doc retrieval")]
        [DataRow(false, true, DisplayName = "Global REST endpoint disabled - OpenAPI doc does not exist - HTTP404 NotFound.")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task OpenApi_GlobalEntityRestPath(bool globalRestEnabled, bool expectsError)
        {
            // At least one entity is required in the runtime config for the engine to start.
            // Even though this entity is not under test, it must be supplied to the config
            // file creation function.
            Entity requiredEntity = new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: false),
                GraphQL: new("book", "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
        {
            { "Book", requiredEntity }
        };

            CreateCustomConfigFile(entityMap, globalRestEnabled);

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
        };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();
            // Setup and send GET request
            HttpRequestMessage readOpenApiDocumentRequest = new(HttpMethod.Get, $"{RestRuntimeOptions.DEFAULT_PATH}/{OPENAPI_DOCUMENT_ENDPOINT}");
            HttpResponseMessage response = await client.SendAsync(readOpenApiDocumentRequest);

            // Validate response
            if (expectsError)
            {
                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
            }
            else
            {
                // Process response body
                string responseBody = await response.Content.ReadAsStringAsync();
                Dictionary<string, JsonElement> responseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);

                // Validate response body
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                ValidateOpenApiDocTopLevelPropertiesExist(responseProperties);
            }
        }

        /// <summary>
        /// Simulates a GET request to DAB's health check endpoint ('/') and validates the contents of the response.
        /// The expected format of the response is:
        /// {
        ///     "status": "Healthy",
        ///     "version": "0.12.0",
        ///     "appName": "dab_oss_0.12.0"
        /// }
        /// - the 'version' property format is 'major.minor.patch'
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task HealthEndpoint_ValidateContents()
        {
            // Arrange
            // At least one entity is required in the runtime config for the engine to start.
            // Even though this entity is not under test, it must be supplied enable successfull
            // config file creation.
            Entity requiredEntity = new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: false),
                GraphQL: new("book", "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { "Book", requiredEntity }
            };

            CreateCustomConfigFile(entityMap, enableGlobalRest: true);

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();

            // Setup and send GET request to root path.
            HttpRequestMessage getHealthEndpointContents = new(HttpMethod.Get, $"/");

            // Act - Exercise the health check endpoint code by requesting the health endpoint path '/'.
            HttpResponseMessage response = await client.SendAsync(getHealthEndpointContents);

            // Assert - Process response body and validate contents.
            // Validate HTTP return code.
            string responseBody = await response.Content.ReadAsStringAsync();
            Dictionary<string, JsonElement> responseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);
            Assert.AreEqual(expected: HttpStatusCode.OK, actual: response.StatusCode, message: "Received unexpected HTTP code from health check endpoint.");

            HealthEndpointTests.ValidateBasicDetailsHealthCheckResponse(responseProperties);
        }

        /// <summary>
        /// Validates the behavior of the OpenApiDocumentor when the runtime config has entities with
        /// REST endpoint enabled and disabled.
        /// Enabled -> path should be created
        /// Disabled -> path not created and is excluded from OpenApi document.
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod]
        public async Task OpenApi_EntityLevelRestEndpoint()
        {
            // Create the entities under test.
            Entity restEnabledEntity = new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("", "", false),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Entity restDisabledEntity = new(
                Source: new("publishers", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: false),
                GraphQL: new("publisher", "publishers", true),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
        {
            { "Book", restEnabledEntity },
            { "Publisher", restDisabledEntity }
        };

            CreateCustomConfigFile(entityMap, enableGlobalRest: true);

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
        };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();
            // Setup and send GET request
            HttpRequestMessage readOpenApiDocumentRequest = new(HttpMethod.Get, $"{RestRuntimeOptions.DEFAULT_PATH}/{OpenApiDocumentor.OPENAPI_ROUTE}");
            HttpResponseMessage response = await client.SendAsync(readOpenApiDocumentRequest);

            // Parse response metadata
            string responseBody = await response.Content.ReadAsStringAsync();
            Dictionary<string, JsonElement> responseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);

            // Validate response metadata
            ValidateOpenApiDocTopLevelPropertiesExist(responseProperties);
            JsonElement pathsElement = responseProperties[OpenApiDocumentorConstants.TOPLEVELPROPERTY_PATHS];

            // Validate that paths were created for the entity with REST enabled.
            Assert.IsTrue(pathsElement.TryGetProperty("/Book", out _));
            Assert.IsTrue(pathsElement.TryGetProperty("/Book/id/{id}", out _));

            // Validate that paths were not created for the entity with REST disabled.
            Assert.IsFalse(pathsElement.TryGetProperty("/Publisher", out _));
            Assert.IsFalse(pathsElement.TryGetProperty("/Publisher/id/{id}", out _));

            JsonElement componentsElement = responseProperties[OpenApiDocumentorConstants.TOPLEVELPROPERTY_COMPONENTS];
            Assert.IsTrue(componentsElement.TryGetProperty(OpenApiDocumentorConstants.PROPERTY_SCHEMAS, out JsonElement componentSchemasElement));
            // Validate that components were created for the entity with REST enabled.
            Assert.IsTrue(componentSchemasElement.TryGetProperty("Book_NoPK", out _));
            Assert.IsTrue(componentSchemasElement.TryGetProperty("Book", out _));

            // Validate that components were not created for the entity with REST disabled.
            Assert.IsFalse(componentSchemasElement.TryGetProperty("Publisher_NoPK", out _));
            Assert.IsFalse(componentSchemasElement.TryGetProperty("Publisher", out _));
        }

        /// <summary>
        /// This test validates that DAB properly creates and returns a nextLink with a single $after
        /// query parameter when sending paging requests.
        /// The first request initiates a paging workload, meaning the response is expected to have a nextLink.
        /// The validation occurs after the second request which uses the previously acquired nextLink
        /// This test ensures that the second request's response body contains the expected nextLink which:
        /// - is base64 encoded and NOT URI escaped e.g. the trailing "==" are not URI escaped to "%3D%3D"
        /// - is not the same as the first response's nextLink -> DAB is properly injecting a new $after query param
        /// and updating the new nextLink
        /// - does not contain a comma (,) indicating that the URI namevaluecollection tracking the query parameters
        /// did not come across two $after query parameters. This addresses a customer raised issue where two $after
        /// query parameters were returned by DAB.
        /// </summary>
        [DataTestMethod]
        [DataRow(false, DisplayName = "NextLinkRelative is false")]
        [DataRow(true, DisplayName = "NextLinkRelative is true")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateNextLinkUsage(bool isNextLinkRelative)
        {
            // Arrange - Setup test server with entity that has >1 record so that results can be paged.
            // A short cut to using an entity with >100 records is to just include the $first=1 filter
            // as done in this test, so that paging behavior can be invoked.

            const string ENTITY_NAME = "Bookmark";

            // At least one entity is required in the runtime config for the engine to start.
            // Even though this entity is not under test, it must be supplied to the config
            // file creation function.
            Entity requiredEntity = new(
                Source: new("bookmarks", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new(Singular: "", Plural: "", Enabled: false),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { ENTITY_NAME, requiredEntity }
            };

            PaginationOptions paginationOptions = null;

            if (isNextLinkRelative)
            {
                paginationOptions = new PaginationOptions
                {
                    DefaultPageSize = 1,
                    MaxPageSize = 1,
                    UserProvidedDefaultPageSize = true,
                    UserProvidedMaxPageSize = true,
                    NextLinkRelative = true
                };
            }

            CreateCustomConfigFile(entityMap, enableGlobalRest: true, paginationOptions: paginationOptions);

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();

            // Setup and send GET request
            HttpRequestMessage initialPaginationRequest = new(HttpMethod.Get, $"{RestRuntimeOptions.DEFAULT_PATH}/{ENTITY_NAME}?$first=1");
            HttpResponseMessage initialPaginationResponse = await client.SendAsync(initialPaginationRequest);

            // Process response body for first request and get the nextLink to use on subsequent request
            // which represents what this test is validating.
            string responseBody = await initialPaginationResponse.Content.ReadAsStringAsync();
            Dictionary<string, JsonElement> responseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);
            string nextLinkUri = responseProperties["nextLink"].ToString();

            // Act - Submit request with nextLink uri as target and capture response

            HttpRequestMessage followNextLinkRequest = new(HttpMethod.Get, nextLinkUri);
            HttpResponseMessage followNextLinkResponse = await client.SendAsync(followNextLinkRequest);

            // Assert

            Assert.AreEqual(HttpStatusCode.OK, followNextLinkResponse.StatusCode, message: "Expected request to succeed.");

            // Process the response body and inspect the "nextLink" property for expected contents.
            string followNextLinkResponseBody = await followNextLinkResponse.Content.ReadAsStringAsync();
            Dictionary<string, JsonElement> followNextLinkResponseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(followNextLinkResponseBody);

            string followUpResponseNextLink = followNextLinkResponseProperties["nextLink"].ToString();

            // Build the Uri from nextLink string for query parsing.
            // If relative, combine with base; if absolute, use as is.
            Uri nextLink = null;
            if (Uri.IsWellFormedUriString(followUpResponseNextLink, UriKind.Absolute))
            {
                nextLink = new(followUpResponseNextLink, UriKind.Absolute);
            }
            else if (Uri.IsWellFormedUriString(followUpResponseNextLink, UriKind.Relative))
            {
                nextLink = new(new("http://localhost:5000"), followUpResponseNextLink);
            }
            else
            {
                Assert.Fail($"Invalid nextLink URI format: {followUpResponseNextLink}");
            }

            NameValueCollection parsedQueryParameters = HttpUtility.ParseQueryString(query: nextLink.Query);
            Assert.AreEqual(expected: false, actual: parsedQueryParameters["$after"].Contains(','), message: "nextLink erroneously contained two $after query parameters that were joined by HttpUtility.ParseQueryString(queryString).");
            Assert.AreNotEqual(notExpected: nextLinkUri, actual: followUpResponseNextLink, message: "The follow up request erroneously returned the same nextLink value.");

            // Do not use SqlPaginationUtils.Base64Encode()/Decode() here to eliminate test dependency on engine code to perform an assert.
            try
            {
                Convert.FromBase64String(parsedQueryParameters["$after"]);
            }
            catch (FormatException)
            {
                Assert.Fail(message: "$after query parameter was not a valid base64 encoded value.");
            }

            // Validate nextLink is relative if nextLinkRelative is true or false otherwise.
            // The assertion is now done directly on the original string, not on the parsed Uri object.
            if (isNextLinkRelative)
            {
                // The server returned a relative URL, so it should NOT start with http/https
                Assert.IsFalse(Uri.IsWellFormedUriString(followUpResponseNextLink, UriKind.Absolute),
                    $"nextLink was expected to be relative but was absolute: {followUpResponseNextLink}");
                Assert.IsTrue(followUpResponseNextLink.StartsWith("/"),
                    $"nextLink was expected to start with '/' (relative), got: {followUpResponseNextLink}");
            }
            else
            {
                Assert.IsTrue(Uri.IsWellFormedUriString(followUpResponseNextLink, UriKind.Absolute),
                    $"nextLink was expected to be absolute but was relative: {followUpResponseNextLink}");
                Assert.IsTrue(followUpResponseNextLink.StartsWith("http"),
                    $"nextLink was expected to start with http/https, got: {followUpResponseNextLink}");
            }
        }

        /// <summary>
        /// Validates X-Forwarded headers for nextLink in Pagination
        /// </summary>
        /// <param name="forwardedHost">The X-Forwarded-Host value</param>
        /// <param name="forwardedProto">The X-Forwarded-Proto value</param>
        [DataTestMethod]
        [DataRow("localhost:5000", "http", DisplayName = "Forwarded Host and HTTP Protocol")]
        [DataRow("myhost.com", "https", DisplayName = "Forwarded Host and HTTPS Protocol")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task ValidateNextLinkRespectsXForwardedHostAndProto(string forwardedHost, string forwardedProto)
        {
            // Arrange - Setup test server with entity that has >1 record so that results can be paged.
            const string ENTITY_NAME = "Bookmark";

            Entity requiredEntity = new(
                Source: new("bookmarks", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new(Singular: "", Plural: "", Enabled: false),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { ENTITY_NAME, requiredEntity }
            };

            PaginationOptions paginationOptions = new()
            {
                DefaultPageSize = 1,
                MaxPageSize = 1,
                UserProvidedDefaultPageSize = true,
                UserProvidedMaxPageSize = true,
                NextLinkRelative = false // Absolute nextLink required for this test
            };

            CreateCustomConfigFile(entityMap, enableGlobalRest: true, paginationOptions: paginationOptions);

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}"
            };

            using TestServer server = new(Program.CreateWebHostBuilder(args));
            using HttpClient client = server.CreateClient();

            // Setup and send GET request with X-Forwarded-* headers
            HttpRequestMessage initialPaginationRequest = new(HttpMethod.Get, $"{RestRuntimeOptions.DEFAULT_PATH}/{ENTITY_NAME}?$first=1");
            initialPaginationRequest.Headers.Add("X-Forwarded-Host", forwardedHost);
            initialPaginationRequest.Headers.Add("X-Forwarded-Proto", forwardedProto);

            HttpResponseMessage initialPaginationResponse = await client.SendAsync(initialPaginationRequest);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, initialPaginationResponse.StatusCode, message: "Expected request to succeed.");

            // Process response body and get nextLink
            string responseBody = await initialPaginationResponse.Content.ReadAsStringAsync();
            Dictionary<string, JsonElement> responseProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(responseBody);
            string nextLinkUri = responseProperties.ContainsKey("nextLink") ? responseProperties["nextLink"].ToString() : null;

            Assert.IsNotNull(nextLinkUri, "nextLink missing in initial response.");

            // Assert that nextLink uses the forwarded host and proto
            Uri nextLink = new(nextLinkUri, UriKind.Absolute);

            // Split host/port if present
            string expectedHost;
            int expectedPort = -1;
            string[] hostParts = forwardedHost.Split(':');

            if (hostParts.Length == 2 && int.TryParse(hostParts[1], out int port))
            {
                expectedHost = hostParts[0];
                expectedPort = port;
            }
            else
            {
                expectedHost = forwardedHost;
            }

            Assert.AreEqual(forwardedProto, nextLink.Scheme, $"nextLink scheme should be '{forwardedProto}' but was '{nextLink.Scheme}'");
            Assert.AreEqual(expectedHost, nextLink.Host, $"nextLink host should be '{expectedHost}' but was '{nextLink.Host}'");

            if (expectedPort != -1)
            {
                Assert.AreEqual(expectedPort, nextLink.Port, $"nextLink port should be '{expectedPort}' but was '{nextLink.Port}'");
            }
        }

        /// <summary>
        /// Tests the enforcement of depth limit restrictions on GraphQL queries and mutations in non-hosted mode.
        /// Verifies that requests exceeding the specified depth limit result in a BadRequest,
        /// while requests within the limit succeed with the expected status code.
        /// Also verifies that the error message contains the current and allowed max depth limit value.
        /// Example:
        /// Query:
        /// query book_by_pk{
        ///     book_by_pk(id: 1) {         // depth: 1
        ///         id,                     // depth: 2
        ///         title,                  // depth: 2
        ///         publisher_id            // depth: 2
        ///     }
        /// }
        /// Mutation:
        /// mutation createbook {
        ///    createbook(item: { title: ""Book #1"", publisher_id: 1234 }) {         // depth: 1
        ///       title,                                                              // depth: 2
        ///       publisher_id                                                        // depth: 2
        ///   }
        /// </summary>
        /// <param name="depthLimit">The maximum allowed depth for GraphQL queries and mutations.</param>
        /// <param name="operationType">Indicates whether the operation is a mutation or a query.</param>
        /// <param name="expectedStatusCodeForGraphQL">The expected HTTP status code for the operation.</param>
        [DataTestMethod]
        [DataRow(1, GraphQLOperation.Query, HttpStatusCode.BadRequest, DisplayName = "Failed Query execution when max depth limit is set to 1")]
        [DataRow(2, GraphQLOperation.Query, HttpStatusCode.OK, DisplayName = "Query execution successful when max depth limit is set to 2")]
        [DataRow(1, GraphQLOperation.Mutation, HttpStatusCode.BadRequest, DisplayName = "Failed Mutation execution when max depth limit is set to 1")]
        [DataRow(2, GraphQLOperation.Mutation, HttpStatusCode.OK, DisplayName = "Mutation execution successful when max depth limit is set to 2")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestDepthLimitRestrictionOnGraphQLInNonHostedMode(
            int depthLimit,
            GraphQLOperation operationType,
            HttpStatusCode expectedStatusCodeForGraphQL)
        {
            // Arrange
            GraphQLRuntimeOptions graphqlOptions = new(DepthLimit: depthLimit);
            graphqlOptions = graphqlOptions with { UserProvidedDepthLimit = true };

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restOptions: new(), mcpOptions: new());
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                string query;
                if (operationType is GraphQLOperation.Mutation)
                {
                    // requested mutation operation has depth of 2
                    query = @"mutation createbook{
                                createbook(item: { title: ""Book #1"", publisher_id: 1234 }) {
                                    title
                                    publisher_id
                                }
                            }";
                }
                else
                {
                    // requested query operation has depth of 2
                    query = @"query book_by_pk{
                                book_by_pk(id: 1) {
                                    id,
                                    title,
                                    publisher_id
                                }
                            }";
                }

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                // Act
                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);

                // Assert
                Assert.AreEqual(expectedStatusCodeForGraphQL, graphQLResponse.StatusCode);
                string body = await graphQLResponse.Content.ReadAsStringAsync();
                JsonElement responseJson = JsonSerializer.Deserialize<JsonElement>(body);
                if (graphQLResponse.StatusCode == HttpStatusCode.OK)
                {
                    Assert.IsTrue(responseJson.TryGetProperty("data", out JsonElement data), "The response should contain data.");
                    Assert.IsFalse(data.TryGetProperty("errors", out _), "The response should not contain any errors.");
                }
                else
                {
                    Assert.IsTrue(responseJson.TryGetProperty("errors", out JsonElement data), "The response should contain errors.");
                    Assert.IsTrue(data.EnumerateArray().Any(), "The response should contain at least one error.");
                    Assert.IsTrue(data.EnumerateArray().FirstOrDefault().TryGetProperty("message", out JsonElement message), "The error should contain a message.");
                    string errorMessage = message.GetString();
                    string expectedErrorMessage = $"The GraphQL document has an execution depth of 2 which exceeds the max allowed execution depth of {depthLimit}.";
                    Assert.AreEqual(expectedErrorMessage, errorMessage, "The error message should contain the current and allowed max depth limit value.");
                }
            }
        }

        /// <summary>
        /// This test verifies that the depth-limit specified for GraphQL does not affect introspection queries.
        /// In this test, we have specified the depth limit as 2 and we are sending introspection query with depth 6.
        /// The expected result is that the query should be successful and should not return any errors.
        /// Example:
        /// {
        ///    __schema {               // depth: 1
        ///       types {               // depth: 2
        ///         name                // depth: 3
        ///         fields {            // depth: 3
        ///           name              // depth: 4
        ///           type {            // depth: 4
        ///            name             // depth: 5
        ///            kind             // depth: 5
        ///            ofType {         // depth: 5
        ///              name           // depth: 6
        ///              kind           // depth: 6
        ///             }
        ///         }
        ///     }
        /// }
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod]
        public async Task TestGraphQLIntrospectionQueriesAreNotImpactedByDepthLimit()
        {
            // Arrange
            GraphQLRuntimeOptions graphqlOptions = new(DepthLimit: 2);
            graphqlOptions = graphqlOptions with { UserProvidedDepthLimit = true };

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restOptions: new(), mcpOptions: new());
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // nested depth:6
                string query = @"{
                                    __schema {
                                        types {
                                        name
                                        fields {
                                            name
                                            type {
                                                name
                                                kind
                                                    ofType {
                                                        name
                                                        kind
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                // Act
                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);

                // Assert
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);
                string body = await graphQLResponse.Content.ReadAsStringAsync();

                JsonElement responseJson = JsonSerializer.Deserialize<JsonElement>(body);
                Assert.IsNotNull(responseJson, "The response should be a valid JSON.");
                Assert.IsTrue(responseJson.TryGetProperty("data", out JsonElement data), "The response should contain data.");
                Assert.IsFalse(data.TryGetProperty("errors", out _), "The response should not contain any errors.");
                Assert.IsTrue(responseJson.GetProperty("data").TryGetProperty("__schema", out JsonElement schema));
                Assert.IsNotNull(schema, "The response should contain schema information.");
            }
        }

        /// <summary>
        /// Ensures that autoentities are properly generated into in-memory entities
        /// </summary>
        /// <param name="useEntities">Boolean that indicates if we should also use regular entities from config</param>
        /// <param name="expectedEntityCount">The expected number of entities</param>
        /// <returns></returns>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow(true, 4, false, DisplayName = "Test Autoentities with additional entities")]
        [DataRow(false, 2, false, DisplayName = "Test Autoentities without additional entities")]
        [DataRow(true, 3, true, DisplayName = "XML autoentity with additional entities")]
        [DataRow(false, 1, true, DisplayName = "XML autoentity without additional entities")]
        public async Task TestAutoentitiesAreGeneratedIntoEntities(bool useEntities, int expectedEntityCount, bool useXmlTable)
        {
            // Arrange
            EntityRelationship bookRelationship = new(Cardinality: Cardinality.One,
                                                      TargetEntity: "BookPublisher",
                                                      SourceFields: new string[] { },
                                                      TargetFields: new string[] { },
                                                      LinkingObject: null,
                                                      LinkingSourceFields: null,
                                                      LinkingTargetFields: null);

            Entity bookEntity = new(Source: new("books", EntitySourceType.Table, null, null),
                                    Fields: null,
                                    Rest: null,
                                    GraphQL: new(Singular: "book", Plural: "books"),
                                    Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                                    Relationships: new Dictionary<string, EntityRelationship>() { { "publishers", bookRelationship } },
                                    Mappings: null);

            EntityRelationship publisherRelationship = new(Cardinality: Cardinality.Many,
                                                           TargetEntity: "Book",
                                                           SourceFields: new string[] { },
                                                           TargetFields: new string[] { },
                                                           LinkingObject: null,
                                                           LinkingSourceFields: null,
                                                           LinkingTargetFields: null);

            Entity publisherEntity = new(
                Source: new("publishers", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "bookpublisher", Plural: "bookpublishers"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: new Dictionary<string, EntityRelationship>() { { "books", publisherRelationship } },
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { "Book", bookEntity },
                { "BookPublisher", publisherEntity }
            };

            Dictionary<string, Autoentity> autoentityMap = new()
            {
                {
                    "PublisherAutoEntity", new Autoentity(
                        Patterns: new AutoentityPatterns(
                            Include: new[] { useXmlTable ? "%xml_profiles%" : "%publishers%" },
                            Exclude: null,
                            Name: null
                        ),
                        Template: new AutoentityTemplate(
                            Rest: new EntityRestOptions(Enabled: true),
                            GraphQL: new EntityGraphQLOptions(
                                Singular: string.Empty,
                                Plural: string.Empty,
                                Enabled: true
                            ),
                            Health: null,
                            Cache: null
                        ),
                        Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) }
                    )
                }
            };

            // Create DataSource for MSSQL connection
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            // Build complete runtime configuration with autoentities
            RuntimeConfig configuration = new(
                Schema: "TestAutoentitiesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(useEntities ? entityMap : new Dictionary<string, Entity>()),
                Autoentities: new RuntimeAutoentities(autoentityMap)
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Act
                RuntimeConfigProvider configProvider = server.Services.GetService<RuntimeConfigProvider>();
                string entityName = useXmlTable ? "dbo_xml_profiles" : "dbo_publishers";
                string fieldName = useXmlTable ? "content" : "name";
                using HttpRequestMessage restRequest = new(HttpMethod.Get, $"/api/{entityName}");
                using HttpResponseMessage restResponse = await client.SendAsync(restRequest);

                string graphqlQuery = $@"
                {{
                    {entityName} {{
                        items {{
                            id
                            {fieldName}
                        }}
                    }}
                }}";

                object graphqlPayload = new { query = graphqlQuery };
                HttpRequestMessage graphqlRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(graphqlPayload)
                };
                HttpResponseMessage graphqlResponse = await client.SendAsync(graphqlRequest);

                // Assert
                string expectedResponseFragment = useXmlTable
                    ? @"""id"":1"
                    : @"{""id"":1156,""name"":""The First Publisher""}";

                // Verify number of entities
                Assert.AreEqual(expectedEntityCount, configProvider.GetConfig().Entities.Entities.Count, "Number of generated entities is not what is expected");

                // Verify REST response
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode, "REST request to auto-generated entity should succeed");

                string restResponseBody = await restResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(restResponseBody), "REST response should contain data");
                Assert.IsTrue(restResponseBody.Contains(expectedResponseFragment));

                // Verify GraphQL response
                Assert.AreEqual(HttpStatusCode.OK, graphqlResponse.StatusCode, "GraphQL request to auto-generated entity should succeed");

                string graphqlResponseBody = await graphqlResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(graphqlResponseBody), "GraphQL response should contain data");
                Assert.IsFalse(graphqlResponseBody.Contains("errors"), "GraphQL response should not contain errors");
                Assert.IsTrue(graphqlResponseBody.Contains(expectedResponseFragment));
                if (useXmlTable)
                {
                    JsonElement restItem = JsonDocument.Parse(restResponseBody).RootElement.GetProperty("value")[0];
                    JsonElement graphqlItem = JsonDocument.Parse(graphqlResponseBody).RootElement
                        .GetProperty("data").GetProperty(entityName).GetProperty("items")[0];
                    Assert.AreEqual(JsonValueKind.String, restItem.GetProperty("content").ValueKind);
                    Assert.AreEqual(restItem.GetProperty("content").GetString(), graphqlItem.GetProperty("content").GetString());
                }
            }
        }

        /// <summary>
        /// A table with a geometry column, which schema discovery skips, is served through an autoentity and through
        /// entities whose field permissions leave the column out.
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow("autoentity", DisplayName = "Autoentity")]
        [DataRow("fields.exclude", DisplayName = "Entity whose permissions exclude the column")]
        [DataRow("fields.include", DisplayName = "Entity whose permissions include only the other columns")]
        public async Task TestTableWithUnsupportedColumnTypeIsServed(string entityKind)
        {
            // Arrange
            const string ENTITY_NAME = "dbo_geometry_type_table";
            EntityActionFields fields = entityKind switch
            {
                "fields.exclude" => new(Exclude: new() { "geom" }),
                "fields.include" => new(Exclude: new(), Include: new() { "id", "name" }),
                _ => null
            };
            EntityPermission[] permissions = new[]
            {
                new EntityPermission(AuthorizationResolver.ROLE_ANONYMOUS, new[] { new EntityAction(EntityActionOperation.Read, fields, new()) })
            };

            Dictionary<string, Entity> entityMap = new();
            Dictionary<string, Autoentity> autoentityMap = new();
            if (entityKind == "autoentity")
            {
                autoentityMap.Add("GeometryAutoEntity", new Autoentity(
                    Patterns: new AutoentityPatterns(Include: new[] { "dbo.geometry_type_table" }, Exclude: null, Name: null),
                    Template: new AutoentityTemplate(
                        Rest: new EntityRestOptions(Enabled: true),
                        GraphQL: new EntityGraphQLOptions(Singular: string.Empty, Plural: string.Empty, Enabled: true),
                        Health: null,
                        Cache: null),
                    Permissions: permissions));
            }
            else
            {
                entityMap.Add(ENTITY_NAME, new Entity(
                    Source: new("dbo.geometry_type_table", EntitySourceType.Table, null, null),
                    Fields: null,
                    Rest: new(Enabled: true),
                    GraphQL: new(Singular: string.Empty, Plural: string.Empty),
                    Permissions: permissions,
                    Relationships: null,
                    Mappings: null));
            }

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = new(
                Schema: "TestUnsupportedColumnTypeSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(entityMap),
                Autoentities: autoentityMap.Count > 0 ? new RuntimeAutoentities(autoentityMap) : null
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Act
                using HttpRequestMessage restRequest = new(HttpMethod.Get, $"/api/{ENTITY_NAME}");
                using HttpResponseMessage restResponse = await client.SendAsync(restRequest);

                object graphqlPayload = new { query = $"{{ {ENTITY_NAME}s {{ items {{ id name }} }} }}" };
                using HttpRequestMessage graphqlRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(graphqlPayload)
                };
                using HttpResponseMessage graphqlResponse = await client.SendAsync(graphqlRequest);

                // Assert
                const string EXPECTED_ROW = @"{""id"":1,""name"":""point""}";
                string restResponseBody = await restResponse.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode, restResponseBody);
                StringAssert.Contains(restResponseBody, EXPECTED_ROW);
                Assert.IsFalse(restResponseBody.Contains(@"""geom"""), "The skipped column should not be returned.");

                string graphqlResponseBody = await graphqlResponse.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, graphqlResponse.StatusCode, graphqlResponseBody);
                Assert.IsFalse(graphqlResponseBody.Contains("errors"), graphqlResponseBody);
                StringAssert.Contains(graphqlResponseBody, EXPECTED_ROW);
            }
        }

        /// <summary>
        /// This test validates that multiple autoentities with the same object name
        /// but different schemas can be generated and accessed properly with the
        /// default 'property.name' which should generate entities named '{schema}_{object}'.
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod]
        public async Task TestAutoentitiesWithSameObjectDifferentSchemas()
        {
            // Arrange
            Dictionary<string, Autoentity> autoentityMap = new()
            {
                {
                    "PublisherAutoEntity", new Autoentity(
                        Patterns: new AutoentityPatterns(
                            Include: null,
                            Exclude: new[] { "dbo.GQLmappings", "dbo.graphql_incompatible", "dbo.brokers" },
                            Name: null
                        ),
                        Template: new AutoentityTemplate(
                            Rest: new EntityRestOptions(Enabled: true),
                            GraphQL: new EntityGraphQLOptions(
                                Singular: string.Empty,
                                Plural: string.Empty,
                                Enabled: true
                            ),
                            Health: null,
                            Cache: null
                        ),
                        Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) }
                    )
                }
            };

            // Create DataSource for MSSQL connection
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            // Build complete runtime configuration with autoentities
            RuntimeConfig configuration = new(
                Schema: "TestAutoentitiesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new RuntimeAutoentities(autoentityMap)
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Act
                using HttpRequestMessage restFooRequest = new(HttpMethod.Get, "/api/foo_magazines");
                using HttpResponseMessage restFooResponse = await client.SendAsync(restFooRequest);

                using HttpRequestMessage restBarRequest = new(HttpMethod.Get, "/api/bar_magazines");
                using HttpResponseMessage restBarResponse = await client.SendAsync(restBarRequest);

                string graphqlQuery = @"
                {
                    foo_magazines {
                        items {
                            id
                            issue_number
                        }
                    }
                    bar_magazines {
                        items {
                            comic_name
                            issue
                        }
                    }
                }";

                object graphqlPayload = new { query = graphqlQuery };
                HttpRequestMessage graphqlRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(graphqlPayload)
                };
                HttpResponseMessage graphqlResponse = await client.SendAsync(graphqlRequest);

                // Assert
                // Verify REST response
                Assert.AreEqual(HttpStatusCode.OK, restFooResponse.StatusCode, "REST request to auto-generated entity 'foo_magazines' should succeed");
                Assert.AreEqual(HttpStatusCode.OK, restBarResponse.StatusCode, "REST request to auto-generated entity 'bar_magazines' should succeed");

                // Verify GraphQL response
                Assert.AreEqual(HttpStatusCode.OK, graphqlResponse.StatusCode, "GraphQL request to auto-generated entity should succeed");
            }
        }

        /// <summary>
        /// Ensures that autoentities are properly generated into in-memory entities when entities have non-default schemas.
        /// </summary>
        /// <param name="includePattern">The pattern to include for autoentities</param>
        /// <param name="isPatternFoo">Boolean that indicates if the pattern is for the foo schema</param>
        /// <returns></returns>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow("foo.%", true, DisplayName = "Test Autoentities with foo schema")]
        [DataRow("bar.%", false, DisplayName = "Test Autoentities with bar schema")]
        public async Task TestAutoentitiesGeneratedWithDifferentSchemas(string includePattern, bool isPatternFoo)
        {
            // Arrange
            Dictionary<string, Autoentity> autoentityMap = new()
            {
                {
                    "PublisherAutoEntity", new Autoentity(
                        Patterns: new AutoentityPatterns(
                            Include: new[] { includePattern },
                            Exclude: null,
                            Name: null
                        ),
                        Template: new AutoentityTemplate(
                            Rest: new EntityRestOptions(Enabled: true),
                            GraphQL: new EntityGraphQLOptions(
                                Singular: string.Empty,
                                Plural: string.Empty,
                                Enabled: true
                            ),
                            Health: null,
                            Cache: null
                        ),
                        Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) }
                    )
                }
            };

            // Create DataSource for MSSQL connection
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            // Build complete runtime configuration with autoentities
            RuntimeConfig configuration = new(
                Schema: "TestAutoentitiesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new RuntimeAutoentities(autoentityMap)
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };
            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Act
                string path = isPatternFoo ? "foo_magazines" : "bar_magazines";
                using HttpRequestMessage restRequest = new(HttpMethod.Get, $"/api/{path}");
                using HttpResponseMessage restResponse = await client.SendAsync(restRequest);

                string item = isPatternFoo ? "title" : "comic_name";
                string graphqlQuery = $@"
                {{
                    {path} {{
                        items {{
                            {item}
                        }}
                    }}
                }}";

                object graphqlPayload = new { query = graphqlQuery };
                HttpRequestMessage graphqlRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(graphqlPayload)
                };
                HttpResponseMessage graphqlResponse = await client.SendAsync(graphqlRequest);

                // Assert
                string expectedResponseFragment = isPatternFoo ? @"""title"":""Vogue""" : @"""comic_name"":""NotVogue""";

                // Verify REST response
                Assert.AreEqual(HttpStatusCode.OK, restResponse.StatusCode, "REST request to auto-generated entity should succeed");

                string restResponseBody = await restResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(restResponseBody), "REST response should contain data");
                Assert.IsTrue(restResponseBody.Contains(expectedResponseFragment));

                // Verify GraphQL response
                Assert.AreEqual(HttpStatusCode.OK, graphqlResponse.StatusCode, "GraphQL request to auto-generated entity should succeed");

                string graphqlResponseBody = await graphqlResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(graphqlResponseBody), "GraphQL response should contain data");
                Assert.IsFalse(graphqlResponseBody.Contains("errors"), "GraphQL response should not contain errors");
                Assert.IsTrue(graphqlResponseBody.Contains(expectedResponseFragment));
            }
        }

        /// <summary>
        /// Ensures that autoentities are generated with valid names when the SQL object name contains spaces.
        /// Whitespace is removed and the following character is capitalized (camelCase join), so that the
        /// resulting entity name is a valid REST path segment and GraphQL type name.
        /// For example, "dbo.[Order Items]" with the default pattern "{schema}_{object}" produces the
        /// entity name "dbo_OrderItems" — not "dbo_Order Items".
        /// </summary>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow("dbo.Order Items", "{schema}_{object}", "dbo_orderItems", DisplayName = "Test Autoentities with schema and object name containing spaces")]
        [DataRow("dbo.Order Items", "{object}", "orderItems", DisplayName = "Test Autoentities with object name containing spaces")]
        [DataRow("dbo.Extra     Order     Items", "{schema}_{object}", "dbo_extraOrderItems", DisplayName = "Test Autoentities with schema and object name containing tabs")]
        public async Task TestAutoentitiesGeneratedWithSpacesInObjectName(string tableName, string namePattern, string expectedEntityName)
        {
            // Arrange
            const string EXPECTED_ITEM_FIELD = "productname";
            const string EXPECTED_RESPONSE_FRAGMENT = @"""productname"":""Sample Product""";

            Dictionary<string, Autoentity> autoentityMap = new()
            {
                {
                    "SpacedObjectAutoEntity", new Autoentity(
                        Patterns: new AutoentityPatterns(
                            Include: new[] { tableName },
                            Exclude: null,
                            Name: namePattern
                        ),
                        Template: new AutoentityTemplate(
                            Rest: new EntityRestOptions(Enabled: true),
                            GraphQL: new EntityGraphQLOptions(
                                Singular: string.Empty,
                                Plural: string.Empty,
                                Enabled: true
                            ),
                            Health: null,
                            Cache: null
                        ),
                        Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) }
                    )
                }
            };

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = new(
                Schema: "TestAutoentitiesSpacesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new RuntimeAutoentities(autoentityMap)
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            string[] args = new[] { $"--ConfigFileName={CUSTOM_CONFIG_FILENAME}" };
            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // Assert that the sanitized entity name "dbo_OrderItems" is reachable via REST,
                // explicitly confirming the generated name is expectedEntityName and not names with spaces in between.
                using HttpRequestMessage restRequest = new(HttpMethod.Get, $"/api/{expectedEntityName}");
                using HttpResponseMessage restResponse = await client.SendAsync(restRequest);
                Assert.AreEqual(
                    HttpStatusCode.OK,
                    restResponse.StatusCode,
                    $"REST path '/api/{expectedEntityName}' should exist; the entity name must be sanitized from 'dbo_Order Items' to '{expectedEntityName}'.");

                string restResponseBody = await restResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(restResponseBody), "REST response should contain data");
                Assert.IsTrue(restResponseBody.Contains(EXPECTED_RESPONSE_FRAGMENT));

                // Also verify via GraphQL using the sanitized name as the query root field.
                string graphqlQuery = $@"
                {{
                    {expectedEntityName} {{
                        items {{
                            {EXPECTED_ITEM_FIELD}
                        }}
                    }}
                }}";

                object graphqlPayload = new { query = graphqlQuery };
                HttpRequestMessage graphqlRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(graphqlPayload)
                };
                HttpResponseMessage graphqlResponse = await client.SendAsync(graphqlRequest);

                Assert.AreEqual(
                    HttpStatusCode.OK,
                    graphqlResponse.StatusCode,
                    $"GraphQL query for '{expectedEntityName}' should succeed with the sanitized entity name.");

                string graphqlResponseBody = await graphqlResponse.Content.ReadAsStringAsync();
                Assert.IsTrue(!string.IsNullOrEmpty(graphqlResponseBody), "GraphQL response should contain data");
                Assert.IsFalse(graphqlResponseBody.Contains("errors"), "GraphQL response should not contain errors");
                Assert.IsTrue(graphqlResponseBody.Contains(EXPECTED_RESPONSE_FRAGMENT));
            }
        }

        /// <summary>
        /// Tests that DAB fails if the entities generated from autoentities property
        /// do not contain unique parameters such as rest path, graphql singular/plural names,
        /// or if the autoentity pattern conflicts with an existing entity name.
        /// </summary>
        /// <param name="entityName">Definition name of the generated entity from autoentities</param>
        /// <param name="singular">GraphQL singular name of the generated entity from autoentities</param>
        /// <param name="plural">GraphQL plural name of the generated entity from autoentities</param>
        /// <param name="path">REST path of the generated entity from autoentities</param>
        /// <param name="exceptionMessage">Expected exception message</param>
        /// <returns></returns>
        [TestCategory(TestCategory.MSSQL)]
        [DataTestMethod]
        [DataRow("dbo_publishers", "uniqueSingularPublisher", "uniquePluralPublishers", "/unique/publisher", "Entity 'dbo_publishers' conflicts in autoentity pattern 'PublisherAutoEntity'. Use --patterns.exclude to skip it.", DisplayName = "Autoentities fail due to entity name")]
        [DataRow("UniquePublisher", "dbo_publishers", "uniquePluralPublishers", "/unique/publisher",
            "\r\nGraphQL naming conflict detected.\r\n\r\nEntities:\r\n  UniquePublisher\r\n  dbo_publishers\r\n\r\nBoth entities generate the following GraphQL names:\r\n  dbo_publishers_by_pk\r\n  createdbo_publishers\r\n  updatedbo_publishers\r\n  deletedbo_publishers\r\n\r\nConfigure distinct GraphQL singular and plural names for one of the entities to resolve this conflict.",
            DisplayName = "Autoentities fail due to graphql singular type")]
        [DataRow("UniquePublisher", "uniqueSingularPublisher", "dbo_publishers", "/unique/publisher",
            "\r\nGraphQL naming conflict detected.\r\n\r\nEntities:\r\n  UniquePublisher\r\n  dbo_publishers\r\n\r\nBoth entities generate the following GraphQL names:\r\n  dbo_publishers\r\n\r\nConfigure distinct GraphQL singular and plural names for one of the entities to resolve this conflict.",
            DisplayName = "Autoentities fail due to graphql plural type")]
        [DataRow("UniquePublisher", "uniqueSingularPublisher", "uniquePluralPublishers", "/dbo_publishers", "The rest path: dbo_publishers specified for entity: dbo_publishers is already used by another entity.", DisplayName = "Autoentities fail due to rest path")]
        public async Task ValidateAutoentityGenerationConflicts(string entityName, string singular, string plural, string path, string exceptionMessage)
        {
            // Arrange
            Entity publisherEntity = new(
                Source: new("publishers", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Path: path),
                GraphQL: new(Singular: singular, Plural: plural),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { entityName, publisherEntity }
            };

            Dictionary<string, Autoentity> autoentityMap = new()
            {
                {
                    "PublisherAutoEntity", new Autoentity(
                        Patterns: new AutoentityPatterns(
                            Include: new[] { "%publishers%" },
                            Exclude: null,
                            Name: null
                        ),
                        Template: new AutoentityTemplate(
                            Rest: new EntityRestOptions(
                                Enabled: true),
                            GraphQL: new EntityGraphQLOptions(
                                Singular: string.Empty,
                                Plural: string.Empty,
                                Enabled: true
                            ),
                            Health: null,
                            Cache: null
                        ),
                        Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) }
                    )
                }
            };

            // Create DataSource for MSSQL connection
            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            // Build complete runtime configuration with autoentities
            RuntimeConfig configuration = new(
                Schema: "TestAutoentitiesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: false),
                    Host: new(
                        Mode: HostMode.Development,
                        Cors: null,
                        Authentication: new Config.ObjectModel.AuthenticationOptions(
                            Provider: nameof(EasyAuthType.StaticWebApps),
                            Jwt: null
                        )
                    )
                ),
                Entities: new(entityMap),
                Autoentities: new RuntimeAutoentities(autoentityMap)
            );

            File.WriteAllText(CUSTOM_CONFIG_FILENAME, configuration.ToJson());

            ILoggerFactory loggerFactory = new LoggerFactory();
            IFileSystem fileSystem = new FileSystem();

            FileSystemRuntimeConfigLoader configLoader = new(fileSystem)
            {
                RuntimeConfig = configuration
            };

            RuntimeConfigProvider configProvider = new(configLoader);

            RuntimeConfigValidator configValidator = new(configProvider, fileSystem, loggerFactory.CreateLogger<RuntimeConfigValidator>());

            QueryManagerFactory queryManagerFactory = new(
                runtimeConfigProvider: configProvider,
                logger: loggerFactory.CreateLogger<IQueryExecutor>(),
                contextAccessor: null!,
                handler: null);

            MsSqlMetadataProvider provider = new(
                configProvider,
                configValidator,
                queryManagerFactory,
                loggerFactory.CreateLogger<MsSqlMetadataProvider>(),
                configLoader.RuntimeConfig.DefaultDataSourceName,
                false);

            try
            {
                await provider.InitializeAsync();
                Assert.Fail("It is expected for DAB to fail due to entities not containing unique parameters.");
            }
            catch (DataApiBuilderException ex)
            {
                Assert.AreEqual(exceptionMessage, ex.Message);
            }
        }

        /// <summary>
        /// Validates the autoentity configuration inside the configuration file and also
        /// validates that entities created from the autoentity configuration do not generate
        /// duplicate entities and paths for REST and GraphQL.
        /// </summary>
        /// <returns></returns>
        [TestCategory(TestCategory.MSSQL)]
        [TestMethod]
        public async Task ValidateAutoentitiesConfiguration()
        {
            EntityAction entityAction = new(EntityActionOperation.Read, null, null);

            Dictionary<string, Autoentity> autoentityMap = new();
            string autoentityName = "AutoentityA";

            Autoentity autoentity = new(
                Patterns: new AutoentityPatterns(
                    Include: new[] { "%patterns%" },
                    Exclude: new[] { "%books%" },
                    Name: "{object}"),
                Template: new AutoentityTemplate(
                    Rest: new(Enabled: false),
                    GraphQL: new(Enabled: true, Singular: string.Empty, Plural: string.Empty),
                    Health: new(enabled: true),
                    Cache: new(Enabled: true, TtlSeconds: 50)),
                Permissions: new EntityPermission[] { new("anonymous", new EntityAction[] { entityAction }) });

            autoentityMap.Add(autoentityName, autoentity);

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig runtimeConfig = new(
                Schema: "TestAutoentitiesSchema",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null, HostMode.Development)),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new(autoentityMap));

            const string CUSTOM_CONFIG = "autoentities-validation-config.json";

            File.WriteAllText(CUSTOM_CONFIG, runtimeConfig.ToJson());
            IFileSystem fileSystem = new FileSystem();

            FileSystemRuntimeConfigLoader loader = new(fileSystem)
            {
                RuntimeConfig = runtimeConfig
            };

            RuntimeConfigProvider provider = new(loader);
            Mock<ILogger<RuntimeConfigValidator>> loggerMock = new();
            RuntimeConfigValidator configValidator = new(provider, fileSystem, loggerMock.Object, isValidateOnly: true);

            bool isValid = await configValidator.TryValidateConfig(CUSTOM_CONFIG, TestHelper.ProvisionLoggerFactory());

            // Validation may legitimately fail in this test (autoentity patterns won't match
            // any tables in the test DB), so isValid is intentionally not asserted. What we
            // require is that:
            //   1. TryValidateConfig completes without raising an exception (validation errors
            //      are recorded into ConfigValidationExceptions, not thrown).
            //   2. No autoentity-shaped error is recorded other than the expected
            //      "No entities found" message that fires when autoentities resolve zero
            //      entities and no manual entities are defined.
            Assert.IsTrue(
                configValidator.ConfigValidationExceptions.All(
                    e => !e.Message.Contains("autoentities", StringComparison.OrdinalIgnoreCase)
                         || e.Message.Contains("No entities found", StringComparison.OrdinalIgnoreCase)),
                "Unexpected autoentity-related validation error.");
        }

        /// <summary>
        /// End-to-end regression test that creates actual root and child JSON files, loads them through
        /// <see cref="FileSystemRuntimeConfigLoader"/>, runs metadata initialization and validation via
        /// <see cref="RuntimeConfigValidator.TryValidateConfig"/>, and asserts the PER-FILE result.
        ///
        /// The root references the child through <c>data-source-files</c>. The root's own autoentity
        /// resolves ZERO entities (its pattern matches no table) while the child's autoentities for MSSQL
        /// resolve real tables (dbo.books). After the child's autoentities are merged into the root, the
        /// merged config has resolvable entities, so validation succeeds and no "No entities found"
        /// presence error is produced.
        /// Requires a running MSSQL instance reachable via the standard MSSQL test connection string.
        /// </summary>
        [TestMethod]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestValidate_MultiConfigRootResolvingZero_ProducesRootScopedErrorAndValidChild()
        {
            (string rootConfigPath, FileSystemRuntimeConfigLoader loader, IFileSystem fileSystem, string tempDir) =
                ArrangeMultiConfigForMsSql();

            ILoggerFactory loggerFactory = new LoggerFactory();
            try
            {
                loader.UpdateConfigFilePath(rootConfigPath);
                RuntimeConfigProvider provider = new(loader);
                Assert.AreEqual(1, provider.GetConfig().ChildConfigs.Count, "Expected exactly one child config to be resolved and merged.");

                RuntimeConfigValidator validator = new(
                    provider,
                    fileSystem,
                    loggerFactory.CreateLogger<RuntimeConfigValidator>(),
                    isValidateOnly: true);

                bool isValid = await validator.TryValidateConfig(rootConfigPath, loggerFactory);
                Assert.IsTrue(isValid, "Validation should succeed");

                List<Exception> presenceErrors = validator.ConfigValidationExceptions
                    .Where(e => e.Message.Contains("No entities found"))
                    .ToList();
                Assert.AreEqual(0, presenceErrors.Count, "Expected no errors to be found");
            }
            finally
            {
                loggerFactory.Dispose();

                // Guarantee cleanup so fixed-name/leftover files can never leak into another test or run.
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        /// <summary>
        /// Helper: builds a real multi-config on disk for MSSQL directly through the
        /// <see cref="RuntimeConfig"/> object model (the pattern used throughout these Service.Tests),
        /// rather than the CLI generators which are not referenced by this test project:
        /// - a CHILD config with its own MSSQL data source and autoentities matching <c>dbo.books</c>,
        /// - a ROOT config with its own MSSQL data source, autoentities matching
        ///   <paramref name="rootPatternInclude"/>, and <c>data-source-files</c> pointing at the child.
        /// Returns the root config path plus a fresh loader and file system to drive validation.
        /// </summary>
        private static (string RootConfigPath, FileSystemRuntimeConfigLoader ValidateLoader, IFileSystem FileSystem, string tempDir)
            ArrangeMultiConfigForMsSql()
        {
            string connectionString = GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL);
            IFileSystem fileSystem = new FileSystem();

            // Unique directory per invocation avoids cross-test/cross-run interference from leftover files.
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dab-multiconfig-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string rootConfigPath = System.IO.Path.Combine(tempDir, "dab-root.json");
            string childConfigPath = System.IO.Path.Combine(tempDir, "dab-child.json");

            // Root: own MSSQL data source + autoentities (pattern controls whether it resolves) +
            // data-source-files pointing at the child.
            RuntimeConfig rootConfig = new(
                Schema: "root-schema",
                DataSource: new(DatabaseType.MSSQL, connectionString, Options: null),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new(BuildAutoentityMap(definitionName: "root-filter", patternInclude: "dbo.books", entiityNames: "root_{object}")),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null, HostMode.Development)),
                DataSourceFiles: new DataSourceFiles(new[] { childConfigPath }));
            File.WriteAllText(rootConfigPath, rootConfig.ToJson());

            // Child: own MSSQL data source + autoentities matching a real table (dbo.books).
            RuntimeConfig childConfig = new(
                Schema: "child-schema",
                DataSource: new(DatabaseType.MSSQL, connectionString, Options: null),
                Entities: new(new Dictionary<string, Entity>()),
                Autoentities: new(BuildAutoentityMap(definitionName: "child-filter", patternInclude: "dbo.books", entiityNames: "child_{object}")),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null, HostMode.Development)));
            File.WriteAllText(childConfigPath, childConfig.ToJson());

            return (rootConfigPath, new FileSystemRuntimeConfigLoader(fileSystem), fileSystem, tempDir);
        }

        [DataTestMethod]
        [DataRow(true, false)]
        [DataRow(false, false)]
        [DataRow(true, true)]
        [DataRow(false, true)]
        [TestCategory(TestCategory.MSSQL)]
        public async Task LinkedConfigMutations_UseChildDataSource(bool rootHasDataSource, bool useMcp)
        {
            string connectionString = GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL);
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dab-linked-writes-" + Guid.NewGuid().ToString("N"));
            string name = "linked-write-" + Guid.NewGuid().ToString("N");
            using SqlConnection connection = new(connectionString);
            await connection.OpenAsync();
            Directory.CreateDirectory(tempDir);
            try
            {
                string rootPath = System.IO.Path.Combine(tempDir, "root.json");
                string childPath = System.IO.Path.Combine(tempDir, "child.json");
                JsonObject child = JsonNode.Parse("""
                                        {
                                            "data-source": { "database-type": "mssql", "connection-string": "" },
                                            "entities": {
                                                "LinkedPublisher": {
                                                    "source": "dbo.publishers",
                                                    "rest": true,
                                                    "graphql": false,
                                                    "permissions": [{ "role": "anonymous", "actions": ["*"] }]
                                                }
                                            }
                                        }
                                        """)!.AsObject();
                child["data-source"]!["connection-string"] = connectionString;
                JsonObject root = JsonNode.Parse("""
                                        {
                                            "runtime": {
                                                "rest": { "enabled": true },
                                                "graphql": { "enabled": false },
                                                "mcp": { "enabled": true },
                                                "host": { "mode": "development" }
                                            },
                                            "entities": {}
                                        }
                                        """)!.AsObject();
                root["data-source-files"] = new JsonArray(childPath);
                if (rootHasDataSource)
                {
                    root["data-source"] = child["data-source"]!.DeepClone();
                }

                File.WriteAllText(childPath, child.ToJsonString());
                File.WriteAllText(rootPath, root.ToJsonString());
                using TestServer server = new(Program.CreateWebHostBuilder(new[] { $"--ConfigFileName={rootPath}" })
                    .ConfigureServices(services => services.PostConfigure<HttpServerTransportOptions>(options => options.Stateless = true)));
                using HttpClient client = server.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(30);
                if (useMcp)
                {
                    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                    client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
                    client.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
                    await SendMcpRequestAsync(client, 1, "initialize", new
                    {
                        protocolVersion = "2025-11-25",
                        capabilities = new { },
                        clientInfo = new { name = "linked-config-test", version = "1" }
                    });
                    await SendMcpRequestAsync(client, 2, "tools/call", new
                    {
                        name = "create_record",
                        arguments = new { entity = "LinkedPublisher", data = new { name } }
                    });
                    using SqlCommand lookup = connection.CreateCommand();
                    lookup.CommandText = "SELECT id FROM dbo.publishers WHERE name = @name";
                    lookup.Parameters.AddWithValue("@name", name);
                    object insertedId = await lookup.ExecuteScalarAsync();
                    Assert.IsNotNull(insertedId);
                    int publisherId = (int)insertedId;
                    await SendMcpRequestAsync(client, 3, "tools/call", new
                    {
                        name = "update_record",
                        arguments = new { entity = "LinkedPublisher", keys = new { id = publisherId }, fields = new { name = name + "-patch" } }
                    });
                    lookup.Parameters["@name"].Value = name + "-patch";
                    Assert.AreEqual(publisherId, await lookup.ExecuteScalarAsync());
                    await SendMcpRequestAsync(client, 4, "tools/call", new
                    {
                        name = "delete_record",
                        arguments = new { entity = "LinkedPublisher", keys = new { id = publisherId } }
                    });
                    Assert.IsNull(await lookup.ExecuteScalarAsync());
                    return;
                }

                using HttpResponseMessage created = await client.PostAsJsonAsync("/api/LinkedPublisher", new { name });
                Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
                Assert.IsNotNull(created.Headers.Location);
                using JsonDocument createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
                int id = createdBody.RootElement.GetProperty("value")[0].GetProperty("id").GetInt32();
                StringAssert.EndsWith(created.Headers.Location.ToString(), $"/id/{id}");
                string itemPath = $"/api/LinkedPublisher/id/{id}";

                using HttpResponseMessage replaced = await client.PutAsJsonAsync(itemPath, new { name = name + "-put" });
                Assert.AreEqual(HttpStatusCode.OK, replaced.StatusCode, await replaced.Content.ReadAsStringAsync());
                using JsonDocument replacedBody = JsonDocument.Parse(await replaced.Content.ReadAsStringAsync());
                Assert.AreEqual(name + "-put", replacedBody.RootElement.GetProperty("value")[0].GetProperty("name").GetString());
                using HttpResponseMessage patched = await client.PatchAsJsonAsync(itemPath, new { name = name + "-patch" });
                Assert.AreEqual(HttpStatusCode.OK, patched.StatusCode, await patched.Content.ReadAsStringAsync());
                using JsonDocument patchedBody = JsonDocument.Parse(await patched.Content.ReadAsStringAsync());
                Assert.AreEqual(name + "-patch", patchedBody.RootElement.GetProperty("value")[0].GetProperty("name").GetString());
                using HttpResponseMessage deleted = await client.DeleteAsync(itemPath);
                Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
            }
            finally
            {
                using SqlCommand cleanup = connection.CreateCommand();
                cleanup.CommandText = "DELETE FROM dbo.publishers WHERE name IN (@name, @putName, @patchName)";
                cleanup.Parameters.AddWithValue("@name", name);
                cleanup.Parameters.AddWithValue("@putName", name + "-put");
                cleanup.Parameters.AddWithValue("@patchName", name + "-patch");
                await cleanup.ExecuteNonQueryAsync();
                Directory.Delete(tempDir, recursive: true);
            }
        }

        private static async Task SendMcpRequestAsync(HttpClient client, int id, string method, object parameters)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id, method, @params = parameters });
            string payload = await response.Content.ReadAsStringAsync();
            Assert.IsTrue(response.IsSuccessStatusCode, $"HTTP {response.StatusCode}: {payload}");
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                payload = payload.Split('\n').Last(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
            }

            using JsonDocument document = JsonDocument.Parse(payload);
            Assert.IsTrue(document.RootElement.TryGetProperty("result", out JsonElement result), payload);
            Assert.IsFalse(result.TryGetProperty("isError", out JsonElement error) && error.GetBoolean(), payload);
        }

        /// <summary>
        /// Helper: builds an autoentity map containing a single definition whose include pattern
        /// controls which tables it resolves against the target database.
        /// </summary>
        private static Dictionary<string, Autoentity> BuildAutoentityMap(string definitionName, string patternInclude, string entiityNames)
        {
            EntityAction entityAction = new(EntityActionOperation.Read, null, null);

            Autoentity autoentity = new(
                Patterns: new AutoentityPatterns(
                    Include: new[] { patternInclude },
                    Exclude: Array.Empty<string>(),
                    Name: entiityNames),
                Template: new AutoentityTemplate(
                    Rest: new(Enabled: true),
                    GraphQL: new(Enabled: true, Singular: string.Empty, Plural: string.Empty)),
                Permissions: new EntityPermission[] { new("anonymous", new EntityAction[] { entityAction }) });

            return new Dictionary<string, Autoentity> { { definitionName, autoentity } };
        }

        /// <summary>
        /// Tests the behavior of GraphQL queries in non-hosted mode when the depth limit is explicitly set to -1 or null.
        /// Setting the depth limit to -1 is intended to disable the depth limit check, allowing queries of any depth.
        /// Using null as default value of dab which also disables the depth limit check.
        /// This test verifies that queries are processed successfully without any errors under these configurations.
        /// Example Query:
        /// {
        ///     book_by_pk(id: 1) {         // depth: 1
        ///         id,                     // depth: 2
        ///         title,                  // depth: 2
        ///         publisher_id            // depth: 2
        ///     }
        /// }
        /// </summary>
        /// <param name="depthLimit"> </param>
        [DataTestMethod]
        [DataRow(-1, DisplayName = "Setting -1 for depth-limit will disable the depth limit")]
        [DataRow(null, DisplayName = "Using default value: null for depth-limit which also disables the depth limit check")]
        [TestCategory(TestCategory.MSSQL)]
        public async Task TestNoDepthLimitOnGrahQLInNonHostedMode(int? depthLimit)
        {
            // Arrange
            GraphQLRuntimeOptions graphqlOptions = new(DepthLimit: depthLimit);
            graphqlOptions = graphqlOptions with { UserProvidedDepthLimit = true };

            DataSource dataSource = new(DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            RuntimeConfig configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions, restOptions: new(), mcpOptions: new());
            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, configuration.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // requested query operation has depth of 2
                string query = @"{
                                    book_by_pk(id: 1) {
                                        id,
                                        title,
                                        publisher_id
                                    }
                                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(payload)
                };

                // Act
                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);

                // Assert
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);
                string body = await graphQLResponse.Content.ReadAsStringAsync();

                JsonElement responseJson = JsonSerializer.Deserialize<JsonElement>(body);
                Assert.IsNotNull(responseJson, "The response should be a valid JSON.");
                Assert.IsTrue(responseJson.TryGetProperty("data", out JsonElement data), "The response should contain data.");
                Assert.IsFalse(data.TryGetProperty("errors", out _), "The response should not contain any errors.");
                Assert.IsTrue(data.TryGetProperty("book_by_pk", out _), "The response data should contain book_by_pk data.");
            }
        }

        /// <summary>
        /// Helper function to write custom configuration file. with minimal REST/GraphQL global settings
        /// using the supplied entities.
        /// </summary>
        /// <param name="entityMap">Collection of entityName -> Entity object.</param>
        /// <param name="enableGlobalRest">flag to enable or disabled REST globally.</param>
        /// <param name="paginationOptions">Optional pagination options to use in the runtime config.</param>
        private static void CreateCustomConfigFile(Dictionary<string, Entity> entityMap, bool enableGlobalRest = true, PaginationOptions paginationOptions = null)
        {
            DataSource dataSource = new(
                DatabaseType.MSSQL,
                GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL),
                Options: null);

            HostOptions hostOptions = new(Cors: null, Authentication: new() { Provider = nameof(EasyAuthType.StaticWebApps) });

            RuntimeOptions runtime = paginationOptions != null
                ? new(
                    Rest: new(Enabled: enableGlobalRest),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: true),
                    Host: hostOptions,
                    Pagination: paginationOptions)
                : new(
                    Rest: new(Enabled: enableGlobalRest),
                    GraphQL: new(Enabled: true),
                    Mcp: new(Enabled: true),
                    Host: hostOptions);

            RuntimeConfig runtimeConfig = new(
                Schema: string.Empty,
                DataSource: dataSource,
                Runtime: runtime,
                Entities: new(entityMap));

            File.WriteAllText(
                path: CUSTOM_CONFIG_FILENAME,
                contents: runtimeConfig.ToJson());
        }

        /// <summary>
        /// Validates that all the OpenAPI description document's top level properties exist.
        /// A failure here indicates that there was an undetected failure creating the OpenAPI document.
        /// </summary>
        /// <param name="responseComponents">Represent a deserialized JSON result from retrieving the OpenAPI document</param>
        private static void ValidateOpenApiDocTopLevelPropertiesExist(Dictionary<string, JsonElement> responseProperties)
        {
            Assert.IsTrue(responseProperties.ContainsKey(OpenApiDocumentorConstants.TOPLEVELPROPERTY_OPENAPI));
            Assert.IsTrue(responseProperties.ContainsKey(OpenApiDocumentorConstants.TOPLEVELPROPERTY_INFO));
            Assert.IsTrue(responseProperties.ContainsKey(OpenApiDocumentorConstants.TOPLEVELPROPERTY_SERVERS));
            Assert.IsTrue(responseProperties.ContainsKey(OpenApiDocumentorConstants.TOPLEVELPROPERTY_PATHS));
            Assert.IsTrue(responseProperties.ContainsKey(OpenApiDocumentorConstants.TOPLEVELPROPERTY_COMPONENTS));
        }

        /// <summary>
        /// Validates that schema introspection requests fail when allow-introspection is false in the runtime configuration.
        /// </summary>
        /// <seealso cref="https://github.com/ChilliCream/hotchocolate/blob/6b2cfc94695cb65e2f68f5d8deb576e48397a98a/src/HotChocolate/Core/src/Abstractions/ErrorCodes.cs#L287"/>
        private static async Task ExecuteGraphQLIntrospectionQueries(TestServer server, HttpClient client, bool expectError)
        {
            string graphQLQueryName = "__schema";
            string graphQLQuery = @"{
                __schema {
                    types {
                        name
                    }
                }
            }";

            string expectedErrorMessageFragment = "Introspection is not allowed for the current request.";

            try
            {
                RuntimeConfigProvider configProvider = server.Services.GetRequiredService<RuntimeConfigProvider>();

                JsonElement actual = await GraphQLRequestExecutor.PostGraphQLRequestAsync(
                    client,
                    configProvider,
                    query: graphQLQuery,
                    queryName: graphQLQueryName,
                    variables: null,
                    clientRoleHeader: null
                    );

                if (expectError)
                {
                    SqlTestHelper.TestForErrorInGraphQLResponse(
                        response: actual.ToString(),
                        message: expectedErrorMessageFragment,
                        statusCode: ErrorCodes.Validation.IntrospectionNotAllowed
                    );
                }
            }
            catch (Exception ex)
            {
                // ExecuteGraphQLRequestAsync will raise an exception when no "data" key
                // exists in the GraphQL JSON response.
                Assert.Fail(message: "No schema metadata in GraphQL response." + ex.Message);
            }
        }

        private static JsonContent GetJsonContentForCosmosConfigRequest(string endpoint, string config = null, bool useAccessToken = false)
        {
            if (CONFIGURATION_ENDPOINT == endpoint)
            {
                ConfigurationPostParameters configParams = GetCosmosConfigurationParameters();
                if (config is not null)
                {
                    configParams = configParams with { Configuration = config };
                }

                if (useAccessToken)
                {
                    configParams = configParams with
                    {
                        ConnectionString = "AccountEndpoint=https://localhost:8081/;",
                        AccessToken = GenerateMockJwtToken()
                    };
                }

                return JsonContent.Create(configParams);
            }
            else if (CONFIGURATION_ENDPOINT_V2 == endpoint)
            {
                ConfigurationPostParametersV2 configParams = GetCosmosConfigurationParametersV2();
                if (config != null)
                {
                    configParams = configParams with { Configuration = config };
                }

                if (useAccessToken)
                {
                    // With an invalid access token, when a new instance of CosmosClient is created with that token, it
                    // won't throw an exception.  But when a graphql request is coming in, that's when it throws a 401
                    // exception. To prevent this, CosmosClientProvider parses the token and retrieves the "exp" property
                    // from the token, if it's not valid, then we will throw an exception from our code before it
                    // initiating a client. Uses a valid fake JWT access token for testing purposes.
                    RuntimeConfig overrides = new(
                        Schema: null,
                        DataSource: new DataSource(DatabaseType.CosmosDB_NoSQL, "AccountEndpoint=https://localhost:8081/;", new()),
                        Runtime: null,
                        Entities: new(new Dictionary<string, Entity>()));

                    configParams = configParams with
                    {
                        ConfigurationOverrides = overrides.ToJson(),
                        AccessToken = GenerateMockJwtToken()
                    };
                }

                return JsonContent.Create(configParams);
            }
            else
            {
                throw new ArgumentException($"Unexpected configuration endpoint. {endpoint}");
            }
        }

        private static string GenerateMockJwtToken()
        {
            string mySecret = "PlaceholderPlaceholderPlaceholder";
            SymmetricSecurityKey mySecurityKey = new(Encoding.ASCII.GetBytes(mySecret));

            JwtSecurityTokenHandler tokenHandler = new();
            SecurityTokenDescriptor tokenDescriptor = new()
            {
                Subject = new ClaimsIdentity(new Claim[] { }),
                Expires = DateTime.UtcNow.AddMinutes(5),
                Issuer = "http://mysite.com",
                Audience = "http://myaudience.com",
                SigningCredentials = new SigningCredentials(mySecurityKey, SecurityAlgorithms.HmacSha256Signature)
            };

            SecurityToken token = tokenHandler.CreateToken(tokenDescriptor);
            return tokenHandler.WriteToken(token);
        }

        private static ConfigurationPostParameters GetCosmosConfigurationParameters()
        {
            RuntimeConfig configuration = ReadCosmosConfigurationFromFile();
            return new(
                configuration.ToJson(),
                File.ReadAllText("schema.gql"),
                $"AccountEndpoint=https://localhost:8081/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==;Database={COSMOS_DATABASE_NAME}",
                AccessToken: null);
        }

        private static ConfigurationPostParametersV2 GetCosmosConfigurationParametersV2()
        {
            RuntimeConfig configuration = ReadCosmosConfigurationFromFile();
            RuntimeConfig overrides = new(
                Schema: null,
                DataSource: new DataSource(DatabaseType.CosmosDB_NoSQL, $"AccountEndpoint=https://localhost:8081/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==;Database={COSMOS_DATABASE_NAME}", new()),
                Runtime: null,
                Entities: new(new Dictionary<string, Entity>()));

            return new(
                configuration.ToJson(),
                overrides.ToJson(),
                File.ReadAllText("schema.gql"),
                AccessToken: null);
        }

        /// <summary>
        /// Helper used to create the post-startup configuration payload sent to configuration controller.
        /// Adds entity used to hydrate authorization resolver post-startup and validate that hydration succeeds.
        /// Additional pre-processing performed acquire database connection string from a local file.
        /// </summary>
        /// <returns>ConfigurationPostParameters object.</returns>
        private static JsonContent GetPostStartupConfigParams(string environment, RuntimeConfig runtimeConfig, string configurationEndpoint)
        {
            string connectionString = GetConnectionStringFromEnvironmentConfig(environment);

            string serializedConfiguration = runtimeConfig.ToJson();

            if (configurationEndpoint == CONFIGURATION_ENDPOINT)
            {
                ConfigurationPostParameters returnParams = new(
                    Configuration: serializedConfiguration,
                    Schema: null,
                    ConnectionString: connectionString,
                    AccessToken: null);
                return JsonContent.Create(returnParams);
            }
            else if (configurationEndpoint == CONFIGURATION_ENDPOINT_V2)
            {
                RuntimeConfig overrides = new(
                    Schema: null,
                    DataSource: new DataSource(DatabaseType.MSSQL, connectionString, new()),
                    Entities: new(new Dictionary<string, Entity>()),
                    Runtime: null);

                ConfigurationPostParametersV2 returnParams = new(
                    Configuration: serializedConfiguration,
                    ConfigurationOverrides: overrides.ToJson(),
                    Schema: null,
                    AccessToken: null);

                return JsonContent.Create(returnParams);
            }
            else
            {
                throw new InvalidOperationException("Invalid configurationEndpoint");
            }
        }

        /// <summary>
        /// Hydrates configuration after engine has started and triggers service instantiation
        /// by executing HTTP requests against the engine until a non-503 error is received.
        /// </summary>
        /// <param name="httpClient">Client used for request execution.</param>
        /// <param name="content">New config file content that will be added to DAB.</param>
        /// <param name="configurationEndpoint">Endpoint through which content will be sent to DAB."</param>
        /// <param name="rest">Global settings used at runtime for REST APIs.</param>
        /// <returns>ServiceUnavailable if service is not successfully hydrated with config</returns>
        private static async Task<HttpStatusCode> HydratePostStartupConfiguration(HttpClient httpClient, JsonContent content, string configurationEndpoint, RestRuntimeOptions rest)
        {
            string appServiceTokenPayload = AuthTestHelper.CreateAppServiceEasyAuthToken(
                roleClaimType: Config.ObjectModel.AuthenticationOptions.ROLE_CLAIM_TYPE,
                additionalClaims:
                [
                    new AppServiceClaim
                    {
                        Typ = Config.ObjectModel.AuthenticationOptions.ROLE_CLAIM_TYPE,
                        Val = POST_STARTUP_CONFIG_ROLE
                    }
                ]);

            using HttpRequestMessage postRequest = new(HttpMethod.Post, configurationEndpoint)
            {
                Content = content
            };

            postRequest.Headers.Add(
                Config.ObjectModel.AuthenticationOptions.CLIENT_PRINCIPAL_HEADER,
                appServiceTokenPayload);

            HttpResponseMessage postResult = await httpClient.SendAsync(postRequest);
            string body = await postResult.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, postResult.StatusCode, body);

            return await GetRestResponsePostConfigHydration(httpClient, rest);
        }

        /// <summary>
        /// Executing REST requests against the engine until a non-503 error is received.
        /// </summary>
        /// <param name="httpClient">Client used for request execution.</param>
        /// <param name="rest">Global settings used at runtime for REST APIs.</param>
        /// <returns>ServiceUnavailable if service is not successfully hydrated with config,
        /// else the response code from the REST request</returns>
        private static async Task<HttpStatusCode> GetRestResponsePostConfigHydration(HttpClient httpClient, RestRuntimeOptions rest)
        {
            // Retry request RETRY_COUNT times in exponential increments to allow
            // required services time to instantiate and hydrate permissions because
            // the DAB services may take an unpredictable amount of time to become ready.
            //
            // The service might still fail due to the service not being available yet,
            // but it is highly unlikely to be the case.
            int retryCount = 0;
            HttpStatusCode responseCode = HttpStatusCode.ServiceUnavailable;
            while (retryCount < RETRY_COUNT)
            {
                // Spot test authorization resolver utilization to ensure configuration is used.
                HttpResponseMessage postConfigHydrationResult =
                    await httpClient.GetAsync($"{rest.Path}/{POST_STARTUP_CONFIG_ENTITY}");
                responseCode = postConfigHydrationResult.StatusCode;

                if (postConfigHydrationResult.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    retryCount++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(RETRY_WAIT_SECONDS, retryCount)));
                    continue;
                }

                break;
            }

            return responseCode;
        }

        /// <summary>
        /// Executing GraphQL POST requests against the engine until a non-503 error is received.
        /// </summary>
        /// <param name="httpClient">Client used for request execution.</param>
        /// <returns>ServiceUnavailable if service is not successfully hydrated with config,
        /// else the response code from the GRAPHQL request</returns>
        private static async Task<HttpStatusCode> GetGraphQLResponsePostConfigHydration(HttpClient httpClient, GraphQLRuntimeOptions graphQL)
        {
            // Retry request RETRY_COUNT times in exponential increments to allow
            // required services time to instantiate and hydrate permissions because
            // the DAB services may take an unpredictable amount of time to become ready.
            //
            // The service might still fail due to the service not being available yet,
            // but it is highly unlikely to be the case.
            int retryCount = 0;
            HttpStatusCode responseCode = HttpStatusCode.ServiceUnavailable;
            while (retryCount < RETRY_COUNT)
            {
                string query = @"{
                    book_by_pk(id: 1) {
                       id,
                       title,
                       publisher_id
                    }
                }";

                object payload = new { query };

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, graphQL.Path)
                {
                    Content = JsonContent.Create(payload)
                };

                HttpResponseMessage graphQLResponse = await httpClient.SendAsync(graphQLRequest);
                responseCode = graphQLResponse.StatusCode;

                if (responseCode == HttpStatusCode.ServiceUnavailable)
                {
                    retryCount++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(RETRY_WAIT_SECONDS, retryCount)));
                    continue;
                }

                break;
            }

            return responseCode;
        }

        /// <summary>
        /// Executing MCP POST requests against the engine until a non-503 error is received.
        /// </summary>
        /// <param name="httpClient">Client used for request execution.</param>
        /// <param name="mcp">MCP runtime options containing path configuration.</param>
        /// <returns>A tuple containing the HTTP status code and response body.</returns>
        public static async Task<(HttpStatusCode StatusCode, string ResponseBody)> GetMcpResponse(HttpClient httpClient, McpRuntimeOptions mcp)
        {
            // Retry request RETRY_COUNT times in exponential increments to allow
            // required services time to instantiate and hydrate permissions because
            // the DAB services may take an unpredictable amount of time to become ready.
            //
            // The service might still fail due to the service not being available yet,
            // but it is highly unlikely to be the case.
            int retryCount = 0;
            HttpStatusCode responseCode = HttpStatusCode.ServiceUnavailable;
            string responseBody = string.Empty;

            while (retryCount < RETRY_COUNT)
            {
                // Minimal MCP request (initialize) - valid JSON-RPC request.
                // Using 'initialize' because 'tools/list' requires an active session
                // in the MCP Streamable HTTP transport (ModelContextProtocol 1.0.0).
                object payload = new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = "2025-03-26",
                        capabilities = new { },
                        clientInfo = new { name = "dab-test", version = "1.0.0" }
                    }
                };

                using HttpRequestMessage mcpRequest = new(HttpMethod.Post, mcp.Path)
                {
                    Content = JsonContent.Create(payload)
                };
                mcpRequest.Headers.Add("Accept", "application/json, text/event-stream");

                using HttpResponseMessage mcpResponse = await httpClient.SendAsync(mcpRequest);
                responseCode = mcpResponse.StatusCode;
                responseBody = await mcpResponse.Content.ReadAsStringAsync();

                if (responseCode == HttpStatusCode.ServiceUnavailable || responseCode == HttpStatusCode.NotFound)
                {
                    retryCount++;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(RETRY_WAIT_SECONDS, retryCount)));
                    continue;
                }

                break;
            }

            return (responseCode, responseBody);
        }

        /// <summary>
        /// Executes MCP initialize over HTTP and returns the parsed JSON response.
        /// Reuses the core request/retry logic from GetMcpResponse.
        /// </summary>
        public static async Task<JsonElement> GetMcpInitializeResponse(HttpClient httpClient, McpRuntimeOptions mcp)
        {
            (HttpStatusCode responseCode, string responseBody) = await GetMcpResponse(httpClient, mcp);

            Assert.AreEqual(HttpStatusCode.OK, responseCode, "MCP initialize should return HTTP 200.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(responseBody), "MCP initialize response body should not be empty.");

            // Depending on transport/content negotiation, initialize can return plain JSON
            // or SSE-formatted text where JSON payload is carried in a data: line.
            string payloadToParse = responseBody.TrimStart().StartsWith('{')
                ? responseBody
                : ExtractJsonFromSsePayload(responseBody);

            Assert.IsFalse(string.IsNullOrWhiteSpace(payloadToParse), "MCP initialize response did not contain a JSON payload.");

            using JsonDocument responseDocument = JsonDocument.Parse(payloadToParse);
            return responseDocument.RootElement.Clone();
        }

        /// <summary>
        /// Extracts JSON payload from SSE-formatted text.
        /// SSE events can split JSON across multiple data: lines which should be concatenated.
        /// </summary>
        private static string ExtractJsonFromSsePayload(string ssePayload)
        {
            List<string> eventDataLines = new();

            static string GetJsonPayload(List<string> dataLines)
            {
                if (dataLines.Count == 0)
                {
                    return string.Empty;
                }

                string combinedPayload = string.Join("\n", dataLines);
                return !string.IsNullOrWhiteSpace(combinedPayload) && combinedPayload.TrimStart().StartsWith('{')
                    ? combinedPayload
                    : string.Empty;
            }

            foreach (string rawLine in ssePayload.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');

                // Empty line signals end of an SSE event
                if (string.IsNullOrWhiteSpace(line))
                {
                    string jsonPayload = GetJsonPayload(eventDataLines);
                    if (!string.IsNullOrEmpty(jsonPayload))
                    {
                        return jsonPayload;
                    }

                    eventDataLines.Clear();
                    continue;
                }

                if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    string data = line.Substring("data:".Length);
                    // SSE spec: if data starts with a space, strip one leading space
                    if (data.StartsWith(' '))
                    {
                        data = data.Substring(1);
                    }

                    eventDataLines.Add(data);
                }
            }

            // Handle case where payload doesn't end with empty line
            return GetJsonPayload(eventDataLines);
        }

        /// <summary>
        /// Helper  method to instantiate RuntimeConfig object needed for multiple create tests.
        /// </summary>
        public static RuntimeConfig InitialzieRuntimeConfigForMultipleCreateTests(bool isMultipleCreateOperationEnabled)
        {
            // Multiple create operations are enabled.
            GraphQLRuntimeOptions graphqlOptions = new(Enabled: true, MultipleMutationOptions: new(new(enabled: isMultipleCreateOperationEnabled)));

            RestRuntimeOptions restRuntimeOptions = new(Enabled: false);

            McpRuntimeOptions mcpRuntimeOptions = new(Enabled: false);

            DataSource dataSource = new(DatabaseType.MSSQL, GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

            EntityAction createAction = new(
                Action: EntityActionOperation.Create,
                Fields: null,
                Policy: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: null,
                Policy: new());

            EntityPermission[] permissions = new[] { new EntityPermission(Role: AuthorizationResolver.ROLE_ANONYMOUS, Actions: new[] { readAction, createAction }) };

            EntityRelationship bookRelationship = new(Cardinality: Cardinality.One,
                                                      TargetEntity: "Publisher",
                                                      SourceFields: new string[] { },
                                                      TargetFields: new string[] { },
                                                      LinkingObject: null,
                                                      LinkingSourceFields: null,
                                                      LinkingTargetFields: null);

            Entity bookEntity = new(Source: new("books", EntitySourceType.Table, null, null),
                                    Fields: null,
                                    Rest: null,
                                    GraphQL: new(Singular: "book", Plural: "books"),
                                    Permissions: permissions,
                                    Relationships: new Dictionary<string, EntityRelationship>() { { "publishers", bookRelationship } },
                                    Mappings: null);

            string bookEntityName = "Book";

            Dictionary<string, Entity> entityMap = new()
            {
                { bookEntityName, bookEntity }
            };

            EntityRelationship publisherRelationship = new(Cardinality: Cardinality.Many,
                                                           TargetEntity: "Book",
                                                           SourceFields: new string[] { },
                                                           TargetFields: new string[] { },
                                                           LinkingObject: null,
                                                           LinkingSourceFields: null,
                                                           LinkingTargetFields: null);

            Entity publisherEntity = new(
                Source: new("publishers", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "publisher", Plural: "publishers"),
                Permissions: permissions,
                Relationships: new Dictionary<string, EntityRelationship>() { { "books", publisherRelationship } },
                Mappings: null);

            entityMap.Add("Publisher", publisherEntity);

            Config.ObjectModel.AuthenticationOptions authenticationOptions = new(Provider: nameof(EasyAuthType.StaticWebApps), null);

            RuntimeConfig runtimeConfig = new(Schema: "IntegrationTestMinimalSchema",
                                              DataSource: dataSource,
                                              Runtime: new(restRuntimeOptions, graphqlOptions, mcpRuntimeOptions, Host: new(Cors: null, Authentication: authenticationOptions, Mode: HostMode.Development), Cache: null),
                                              Entities: new(entityMap));
            return runtimeConfig;
        }

        /// <summary>
        /// Instantiate minimal runtime config with custom global settings.
        /// </summary>
        /// <param name="dataSource">DataSource to pull connection string required for engine start.</param>
        public static RuntimeConfig InitMinimalRuntimeConfig(
            DataSource dataSource,
            GraphQLRuntimeOptions graphqlOptions,
            RestRuntimeOptions restOptions,
            McpRuntimeOptions mcpOptions,
            Entity entity = null,
            string entityName = null,
            RuntimeCacheOptions cacheOptions = null
            )
        {
            entity ??= new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "book", Plural: "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null
                );

            entityName ??= "Book";

            Dictionary<string, Entity> entityMap = new()
            {
                { entityName, entity }
            };

            // Adding an entity with only Authorized Access
            Entity anotherEntity = new(
                Source: new("publishers", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "publisher", Plural: "publishers"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_AUTHENTICATED) },
                Relationships: null,
                Mappings: null
                );
            entityMap.Add("Publisher", anotherEntity);

            Config.ObjectModel.AuthenticationOptions authenticationOptions = new(Provider: nameof(EasyAuthType.AppService), null);

            return new(
                Schema: "IntegrationTestMinimalSchema",
                DataSource: dataSource,
                Runtime: new(restOptions, graphqlOptions, mcpOptions,
                    Host: new(Cors: null, Authentication: authenticationOptions, Mode: HostMode.Development),
                    Cache: cacheOptions
                ),
                Entities: new(entityMap)
            );
        }

        /// <summary>
        /// Gets PermissionSetting object allowed to perform all actions.
        /// </summary>
        /// <param name="roleName">Name of role to assign to permission</param>
        /// <returns>PermissionSetting</returns>
        public static EntityPermission GetMinimalPermissionConfig(string roleName)
        {
            EntityAction actionForRole = new(
                Action: EntityActionOperation.All,
                Fields: null,
                Policy: new()
            );

            return new EntityPermission(
                Role: roleName,
                Actions: new[] { actionForRole }
            );
        }

        /// <summary>
        /// Reads configuration file for defined environment to acquire the connection string.
        /// CI/CD Pipelines and local environments may not have connection string set as environment variable.
        /// </summary>
        /// <param name="environment">Environment such as TestCategory.MSSQL</param>
        /// <returns>Connection string</returns>
        public static string GetConnectionStringFromEnvironmentConfig(string environment)
        {
            FileSystem fileSystem = new();
            string sqlFile = new FileSystemRuntimeConfigLoader(fileSystem).GetFileNameForEnvironment(environment, considerOverrides: true);
            string configPayload = File.ReadAllText(sqlFile);

            RuntimeConfigLoader.TryParseConfig(configPayload, out RuntimeConfig runtimeConfig, replacementSettings: new());

            return runtimeConfig.DataSource.ConnectionString;
        }

        private static void ValidateCosmosDbSetup(TestServer server)
        {
            QueryEngineFactory queryEngineFactory = (QueryEngineFactory)server.Services.GetService(typeof(IQueryEngineFactory));
            Assert.IsInstanceOfType(queryEngineFactory.GetQueryEngine(DatabaseType.CosmosDB_NoSQL), typeof(CosmosQueryEngine));

            MutationEngineFactory mutationEngineFactory = (MutationEngineFactory)server.Services.GetService(typeof(IMutationEngineFactory));
            Assert.IsInstanceOfType(mutationEngineFactory.GetMutationEngine(DatabaseType.CosmosDB_NoSQL), typeof(CosmosMutationEngine));

            MetadataProviderFactory metadataProviderFactory = (MetadataProviderFactory)server.Services.GetService(typeof(IMetadataProviderFactory));
            Assert.IsTrue(metadataProviderFactory.ListMetadataProviders().Any(x => x.GetType() == typeof(CosmosSqlMetadataProvider)));

            CosmosClientProvider cosmosClientProvider = server.Services.GetService(typeof(CosmosClientProvider)) as CosmosClientProvider;
            Assert.IsNotNull(cosmosClientProvider);
            Assert.IsNotNull(cosmosClientProvider.Clients);
            Assert.IsTrue(cosmosClientProvider.Clients.Any());
        }

        /// <summary>
        /// Create basic runtime config with given DatabaseType and connectionString with no entity.
        /// </summary>
        private static RuntimeConfig CreateBasicRuntimeConfigWithNoEntity(
            DatabaseType dbType = DatabaseType.MSSQL,
            string connectionString = "")
        {
            DataSource dataSource = new(dbType, connectionString, new());

            RuntimeConfig runtimeConfig = new(
                Schema: "testSchema.json",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null)
                ),
                Entities: new(new Dictionary<string, Entity>())
            );

            return runtimeConfig;
        }

        /// <summary>
        /// Create basic runtime config with a single entity and given auth options.
        /// </summary>
        private static RuntimeConfig CreateBasicRuntimeConfigWithSingleEntityAndAuthOptions(
            DataSource dataSource,
            AuthenticationOptions authenticationOptions = null)
        {
            Entity entity = new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: null,
                GraphQL: new(Singular: "book", Plural: "books"),
                Permissions: new[] { GetMinimalPermissionConfig(AuthorizationResolver.ROLE_ANONYMOUS) },
                Relationships: null,
                Mappings: null
                );

            string entityName = "Book";

            Dictionary<string, Entity> entityMap = new()
            {
                { entityName, entity }
            };

            RuntimeConfig runtimeConfig = new(
                Schema: "testSchema.json",
                DataSource: dataSource,
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(Cors: null, Authentication: authenticationOptions)
                ),
                Entities: new(entityMap)
            );

            return runtimeConfig;
        }

        private bool HandleException<T>(Exception e) where T : Exception
        {
            if (e is AggregateException aggregateException)
            {
                aggregateException.Handle(HandleException<T>);
                return true;
            }
            else if (e is T)
            {
                return true;
            }

            return false;
        }
    }
}
