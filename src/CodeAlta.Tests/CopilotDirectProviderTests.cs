using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotDirectProviderTests
{
    [TestMethod]
    public void ValidateGlobalConfigContent_AcceptsCopilotDirectProvider()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.github-copilot]
            type = "copilot"
            experimental = true
            auth_source = "github_token_env"
            github_token_env = "GITHUB_TOKEN"
            model_discovery = "copilot_endpoint_with_static_fallback"
            models_dev_provider_id = "copilot"
            """);

        Assert.IsTrue(result.IsValid, result.Message);
    }

    [TestMethod]
    public void ValidateGlobalConfigContent_MapsLegacyReservedCopilotTypeToCli()
    {
        var result = CodeAltaConfigStore.ValidateGlobalConfigContent(
            """
            [providers.copilot]
            type = "copilot"
            """);

        Assert.IsTrue(result.IsValid, result.Message);
    }

    [TestMethod]
    public async Task CopilotDirect_ListModels_FiltersDisabledAndUnsupportedModels()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/models"), request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "data": [
                        {
                          "model_picker_enabled": true,
                          "id": "gpt-test",
                          "name": "GPT Test",
                          "version": "gpt-test-2026-01-01",
                          "supported_endpoints": ["/chat/completions"],
                          "policy": { "state": "enabled" },
                          "capabilities": {
                            "family": "gpt",
                            "limits": { "max_context_window_tokens": 1000, "max_output_tokens": 100, "max_prompt_tokens": 900 },
                            "supports": { "streaming": true, "tool_calls": true, "reasoning_effort": ["low", "medium"] }
                          }
                        },
                        {
                          "model_picker_enabled": false,
                          "id": "hidden",
                          "name": "Hidden",
                          "version": "hidden-2026-01-01",
                          "supported_endpoints": ["/chat/completions"],
                          "capabilities": { "family": "gpt", "limits": {}, "supports": { "streaming": true, "tool_calls": false } }
                        },
                        {
                          "model_picker_enabled": true,
                          "id": "disabled",
                          "name": "Disabled",
                          "version": "disabled-2026-01-01",
                          "supported_endpoints": ["/chat/completions"],
                          "policy": { "state": "disabled" },
                          "capabilities": { "family": "gpt", "limits": {}, "supports": { "streaming": true, "tool_calls": false } }
                        },
                        {
                          "model_picker_enabled": true,
                          "id": "unsupported",
                          "name": "Unsupported",
                          "version": "unsupported-2026-01-01",
                          "supported_endpoints": ["/unsupported"],
                          "policy": { "state": "enabled" },
                          "capabilities": { "limits": {}, "supports": { "streaming": true, "tool_calls": false } }
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

            Assert.AreEqual(1, models.Count);
            Assert.AreEqual("gpt-test", models[0].Id);
            Assert.AreEqual("GPT Test", models[0].DisplayName);
            Assert.AreEqual("ChatCompletions", models[0].Capabilities!["copilotEndpointKind"]?.ToString());
            CollectionAssert.AreEqual(
                new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium },
                models[0].SupportedReasoningEfforts!.ToArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_ListModels_PrefersAnthropicMessagesEndpointForClaudeModels()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/models"), request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "data": [
                        {
                          "model_picker_enabled": true,
                          "id": "claude-haiku-4.5",
                          "name": "Claude Haiku 4.5",
                          "version": "claude-haiku-4.5-2026-01-01",
                          "supported_endpoints": ["/chat/completions", "/v1/messages"],
                          "policy": { "state": "enabled" },
                          "capabilities": {
                            "family": "claude",
                            "limits": { "max_context_window_tokens": 1000, "max_output_tokens": 100, "max_prompt_tokens": 900 },
                            "supports": { "streaming": true, "tool_calls": true }
                          }
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

            Assert.AreEqual(1, models.Count);
            Assert.AreEqual("claude-haiku-4.5", models[0].Id);
            Assert.AreEqual("AnthropicMessages", models[0].Capabilities!["copilotEndpointKind"]?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_ListModels_OffersNoEffortToAModelThatListsNone()
    {
        // Copilot lists thinking budgets for Claude Haiku 4.5 but no reasoning effort, and rejects a request that gives
        // it one (#146): the model offers no effort, and says that the efforts it lists are all it has.
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {
                  "data": [
                    {
                      "model_picker_enabled": true,
                      "id": "claude-haiku-4.5",
                      "name": "Claude Haiku 4.5",
                      "version": "claude-haiku-4.5",
                      "supported_endpoints": ["/chat/completions", "/v1/messages"],
                      "policy": { "state": "enabled" },
                      "capabilities": {
                        "family": "claude-haiku-4.5",
                        "limits": { "max_context_window_tokens": 200000, "max_output_tokens": 64000, "max_prompt_tokens": 128000 },
                        "supports": { "max_thinking_budget": 32000, "min_thinking_budget": 1024, "streaming": true, "tool_calls": true, "vision": true }
                      }
                    },
                    {
                      "model_picker_enabled": true,
                      "id": "claude-sonnet-4.6",
                      "name": "Claude Sonnet 4.6",
                      "version": "claude-sonnet-4.6",
                      "supported_endpoints": ["/chat/completions", "/v1/messages"],
                      "policy": { "state": "enabled" },
                      "capabilities": {
                        "family": "claude-sonnet-4.6",
                        "limits": { "max_context_window_tokens": 200000, "max_output_tokens": 64000, "max_prompt_tokens": 128000 },
                        "supports": { "adaptive_thinking": true, "reasoning_effort": ["low", "medium", "high"], "streaming": true, "tool_calls": true }
                      }
                    }
                  ]
                }
                """,
                Encoding.UTF8,
                "application/json"),
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

            var haiku = models.Single(static model => model.Id == "claude-haiku-4.5");
            Assert.AreEqual(0, haiku.SupportedReasoningEfforts!.Count);
            Assert.IsNull(haiku.DefaultReasoningEffort);
            Assert.IsTrue(AgentReasoningEffortCapability.IsListComplete(haiku));
            var sonnet = models.Single(static model => model.Id == "claude-sonnet-4.6");
            CollectionAssert.AreEqual(
                new[] { AgentReasoningEffort.Low, AgentReasoningEffort.Medium, AgentReasoningEffort.High },
                sonnet.SupportedReasoningEfforts!.ToArray());
            Assert.IsTrue(AgentReasoningEffortCapability.IsListComplete(sonnet));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_ListModels_OffersTheSizeOfEachPrice_FromTheStandardOne()
    {
        // A prompt past max_prompt_tokens of the default price is billed at the long-context price, up to its own
        // max_prompt_tokens: a session keeps to the first unless it chooses the second. A model with one price has one size.
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual("2026-08-01", request.Headers.GetValues("X-GitHub-Api-Version").Single(), "the version whose models give their prices by size");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
            Content = new StringContent(
                """
                {
                  "data": [
                    {
                      "model_picker_enabled": true, "id": "claude-opus-4.7", "name": "Claude Opus 4.7", "version": "claude-opus-4.7",
                      "supported_endpoints": ["/v1/messages"], "policy": { "state": "enabled" },
                      "capabilities": { "family": "claude-opus-4.7", "limits": { "max_context_window_tokens": 1000000, "max_output_tokens": 64000, "max_prompt_tokens": 936000 } },
                      "billing": { "token_prices": { "default": { "input_price": 5, "output_price": 25, "max_prompt_tokens": 200000 },
                        "long_context": { "input_price": 10, "output_price": 37.5, "max_prompt_tokens": 936000 } } }
                    },
                    {
                      "model_picker_enabled": true, "id": "gpt-5.5", "name": "GPT-5.5", "version": "gpt-5.5",
                      "supported_endpoints": ["/responses"], "policy": { "state": "enabled" },
                      "capabilities": { "family": "gpt-5.5", "limits": { "max_context_window_tokens": 400000, "max_output_tokens": 128000, "max_prompt_tokens": 272000 } },
                      "billing": { "token_prices": { "default": { "input_price": 1.25, "output_price": 10, "max_prompt_tokens": 272000 } } }
                    }
                  ]
                }
                """,
                Encoding.UTF8,
                "application/json"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

            var opus = models.Single(static model => model.Id == "claude-opus-4.7");
            CollectionAssert.AreEqual(new long[] { 200_000, 936_000 }, opus.ContextSizes!.ToArray());
            Assert.AreEqual(200_000L, opus.GetContextSize(), "the size of the default price by default");
            Assert.AreEqual(936_000L, opus.WithContextSize(936_000).GetContextSize());
            var gpt = models.Single(static model => model.Id == "gpt-5.5");
            Assert.IsNull(gpt.ContextSizes);
            Assert.AreEqual(272_000L, gpt.GetContextSize());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_ListModels_MapsGeminiToOpenAIChatWithoutReasoningEffort()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/models"), request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "data": [
                        {
                          "model_picker_enabled": true,
                          "id": "gemini-2.5-pro",
                          "name": "Gemini 2.5 Pro",
                          "version": "gemini-2.5-pro-2026-01-01",
                          "supported_endpoints": ["/chat/completions"],
                          "policy": { "state": "enabled" },
                          "capabilities": {
                            "family": "gemini",
                            "limits": { "max_context_window_tokens": 1000, "max_output_tokens": 100, "max_prompt_tokens": 900 },
                            "supports": { "streaming": true, "tool_calls": true, "vision": true }
                          }
                        }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);

            Assert.AreEqual(1, models.Count);
            Assert.AreEqual("gemini-2.5-pro", models[0].Id);
            Assert.AreEqual("ChatCompletions", models[0].Capabilities!["copilotEndpointKind"]?.ToString());
            Assert.AreEqual(0, models[0].SupportedReasoningEfforts!.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_GitHubTokenAuth_ExchangesTokenAndUsesEndpointApi()
    {
        var exchanged = false;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri == new Uri("https://api.github.com/copilot_internal/v2/token"))
            {
                exchanged = true;
                Assert.AreEqual("Bearer github-token", request.Headers.Authorization?.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {"token":"copilot-token","expires_at":4102444800,"endpoints":{"api":"https://copilot.test"}}
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            Assert.AreEqual(new Uri("https://copilot.test/models"), request.RequestUri);
            Assert.AreEqual("Bearer copilot-token", request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.GitHubTokenEnvironment,
                        GitHubTokenEnvironmentVariable = "CODEALTA_TEST_GITHUB_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                    ModelDiscovery = CopilotDirectModelDiscoveryModes.Endpoint,
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_GITHUB_TOKEN", "github-token");
        try
        {
            _ = await providerRuntime.ListModelsAsync().ConfigureAwait(false);
            Assert.IsTrue(exchanged);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_GITHUB_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    [DataRow(null, "company.ghe.com")]
    [DataRow("company.ghe.com", "github.com")]
    public async Task DeviceFlow_NeitherUsesNorExchangesACachedCredentialFromAnotherHost(string? cachedHost, string configuredHost)
    {
        using var temp = TestTempDirectory.Create();
        var store = new CopilotDirectCredentialStore(temp.Path, "work");
        await store.WriteAsync(new() { EnterpriseDomain = cachedHost, GitHubToken = "old-test", CopilotToken = "old-copilot-test",
            CopilotApiBaseUri = "https://previous.example" }, default);
        var requests = new List<(Uri?, string?)>();
        using var http = new HttpClient(new StubHandler(request =>
        {
            requests.Add((request.RequestUri, request.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }));
        var login = new CopilotDirectLoginManager(http);
        Assert.IsNull(await login.GetCredentialStatusAsync(new("work", temp.Path, configuredHost)));
        var manager = new CopilotDirectAuthManager(new() { ProviderKey = "work", StateRootPath = temp.Path,
            Auth = new() { EnterpriseDomain = configuredHost } }, http);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => manager.GetCredentialAsync(default).AsTask());
        Assert.HasCount(1, requests);
        Assert.AreEqual(new Uri($"https://{configuredHost}/login/device/code"), requests[0].Item1);
        Assert.IsNull(requests[0].Item2, "Only a new, unauthenticated device login may be started.");
    }

    [TestMethod]
    public async Task CopilotDirectLoginManager_DeviceFlow_StoresCachedCredential()
    {
        using var temp = TestTempDirectory.Create();
        var tokenPolls = 0;
        var observedDeviceCode = default(CopilotDirectDeviceCode);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri == new Uri("https://github.com/login/device/code"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {"device_code":"device-1","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device","expires_in":60,"interval":5}
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (request.RequestUri == new Uri("https://github.com/login/oauth/access_token"))
            {
                tokenPolls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"github-token\"}", Encoding.UTF8, "application/json"),
                };
            }

            Assert.AreEqual(new Uri("https://api.github.com/copilot_internal/v2/token"), request.RequestUri);
            Assert.AreEqual("Bearer github-token", request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"token":"copilot-token","expires_at":4102444800,"endpoints":{"api":"https://copilot.test"}}
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var manager = new CopilotDirectLoginManager(new HttpClient(handler));

        var result = await manager.LoginWithDeviceCodeAsync(
            new CopilotDirectLoginOptions("github-copilot", temp.Path)
            {
                PollingIntervalOverride = TimeSpan.FromMilliseconds(1),
            },
            (deviceCode, _) =>
            {
                observedDeviceCode = deviceCode;
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        Assert.IsNotNull(observedDeviceCode);
        Assert.AreEqual("ABCD-EFGH", observedDeviceCode!.UserCode);
        Assert.AreEqual(new Uri("https://copilot.test"), result.BaseUri);
        Assert.AreEqual(1, tokenPolls);

        var status = await manager.GetCredentialStatusAsync(new CopilotDirectLoginOptions("github-copilot", temp.Path)).ConfigureAwait(false);
        Assert.IsNotNull(status);
        Assert.AreEqual(new Uri("https://copilot.test"), status!.BaseUri);
    }

    [TestMethod]
    public async Task CopilotDirect_ChatCompletions_SendsCopilotHeadersAndStreamsText()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/chat/completions"), request.RequestUri);
            Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.IsTrue(request.Headers.TryGetValues("X-Initiator", out var initiator));
            Assert.AreEqual("user", initiator.Single());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-test","model":"gpt-test","choices":[{"delta":{"content":"Hello"}}]}

                    data: {"id":"chatcmpl-test","model":"gpt-test","choices":[{"delta":{"content":" world"}}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
            {
                Model = "gpt-test",
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
            }).ConfigureAwait(false);
            var events = new List<AgentEvent>();
            using var subscription = session.Subscribe(events.Add);
            _ = await session.SendAsync(new AgentSendOptions
            {
                Input = AgentInput.Text("Say hello"),
            }, CancellationToken.None).ConfigureAwait(false);

            var completed = events.OfType<AgentContentCompletedEvent>()
                .Where(static ev => ev.Kind == AgentContentKind.Assistant)
                .ToArray();
            Assert.IsTrue(completed.Any(static ev => ev.Content.Contains("Hello world", StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The skills a prompt names as `/name`: the notes of the host reach Copilot as text parts of the user message, each
    // before what was typed.
    [TestMethod]
    public async Task CopilotDirect_ChatCompletions_SendsTheSkillNotesOfAPrompt_BeforeTheTypedText()
    {
        using var temp = TestTempDirectory.Create();
        string? body = null;
        var handler = new StubHandler(request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-skills","model":"gpt-test","choices":[{"delta":{"content":"grill-me, tdd"}}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = temp.Path,
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_SKILLS_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });
        const string typed = "/grill-me the plan, then /tdd";
        const string grilling = "The user activated the CodeAlta skill 'grill-me'.\n\n<skill_content name=\"grill-me\">\nAsk questions.\n</skill_content>";
        const string tdd = "The user activated the CodeAlta skill 'tdd'.\n\n<skill_content name=\"tdd\">\nWrite the test first.\n</skill_content>";

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_SKILLS_TOKEN", "test-token");
        try
        {
            await using var session = await providerRuntime.CreateSessionAsync(new AgentSessionCreateOptions
            {
                Model = "gpt-test",
                WorkingDirectory = temp.Path,
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
            }).ConfigureAwait(false);
            _ = await session.SendAsync(new AgentSendOptions
            {
                Input = new AgentInput(
                [
                    new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, grilling),
                    new AgentInputItem.HostContext(AgentInputItem.HostContext.SkillKind, tdd),
                    new AgentInputItem.Text(typed),
                ]),
            }, CancellationToken.None).ConfigureAwait(false);

            Assert.IsNotNull(body);
            var user = JsonNode.Parse(body)!["messages"]!.AsArray().Last(static message => (string?)message!["role"] == "user")!;
            var texts = user["content"]!.AsArray().Select(static part => (string?)part!["text"]).ToArray();
            CollectionAssert.AreEqual(new[] { grilling, tdd, typed }, texts,
                "each skill is a text part of the user message, in the order of the prompt, before what was typed");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_SKILLS_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_AnthropicMessages_UsesNativeStreamingAndKeepsSharedHttpClientUsable()
    {
        var sawAnthropicRequest = false;
        var sawModelDiscoveryRequest = false;
        using var toolSchema = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri == new Uri("https://api.individual.githubcopilot.com/v1/messages"))
            {
                sawAnthropicRequest = true;
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
                Assert.IsTrue(request.Headers.TryGetValues("X-Initiator", out var initiator));
                Assert.AreEqual("user", initiator.Single());
                var requestJson = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using (var requestDocument = JsonDocument.Parse(requestJson))
                {
                    Assert.IsTrue(requestDocument.RootElement.GetProperty("stream").GetBoolean());
                    Assert.AreEqual(64000, requestDocument.RootElement.GetProperty("max_tokens").GetInt32());
                    Assert.AreEqual("adaptive", requestDocument.RootElement.GetProperty("thinking").GetProperty("type").GetString());
                    Assert.AreEqual("high", requestDocument.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
                }

                // Copilot's otherwise Anthropic-shaped stream includes an OpenAI-style
                // terminal record. Ignore its exact payload even when a proxy assigns an
                // event name that the Anthropic SDK would otherwise try to parse as JSON.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        event: message_start
                        data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-opus-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":3,"output_tokens":0}}}

                        event: content_block_start
                        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

                        event: content_block_delta
                        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Inspecting the file."}}

                        event: content_block_delta
                        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-test"}}

                        event: content_block_stop
                        data: {"type":"content_block_stop","index":0}

                        event: content_block_start
                        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_test","name":"read_file","input":{},"caller":{"type":"direct"}}}

                        event: content_block_delta
                        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"README.md\"}"}}

                        event: content_block_stop
                        data: {"type":"content_block_stop","index":1}

                        event: message_delta
                        data: {"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"input_tokens":3,"output_tokens":12}}

                        event: message_stop
                        data: {"type":"message_stop"}

                        event: completion
                        data: [DONE]

                        """ + "\n",
                        Encoding.UTF8,
                        "text/event-stream"),
                };
            }

            if (request.RequestUri == new Uri("https://api.individual.githubcopilot.com/models"))
            {
                sawModelDiscoveryRequest = true;
                Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":[]}", Encoding.UTF8, "application/json"),
                };
            }

            Assert.Fail($"Unexpected request: {request.Method} {request.RequestUri}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.AnthropicMessages,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "claude-opus-5",
                    ReasoningEffort = AgentReasoningEffort.High,
                    ModelInfo = new AgentModelInfo(
                        "claude-opus-5",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "AnthropicMessages",
                            ["family"] = "claude",
                             ["outputTokenLimit"] = 64000L,
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools =
                    [
                        new AgentToolDefinition(
                            new AgentToolSpec("read_file", "Read a file", toolSchema.RootElement.Clone()),
                            static (_, _) => Task.FromResult(new AgentToolResult(true, []))),
                    ],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

            var reasoning = response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single();
            Assert.AreEqual("Inspecting the file.", reasoning.Value);
            Assert.AreEqual("sig-test", reasoning.ProtectedData);
            var toolCall = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
            Assert.AreEqual("toolu_test", toolCall.CallId);
            Assert.AreEqual("read_file", toolCall.Name);
            Assert.AreEqual("README.md", toolCall.Arguments.GetProperty("path").GetString());
            Assert.AreEqual(3L, response.Usage?.LastOperation?.InputTokens);
            Assert.AreEqual(12L, response.Usage?.LastOperation?.OutputTokens);

            _ = await executor.ListModelsAsync(provider).ConfigureAwait(false);
            Assert.IsTrue(sawAnthropicRequest);
            Assert.IsTrue(sawModelDiscoveryRequest);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_AnthropicMessages_AcceptsTokenWithReservedHeaderCharacters()
    {
        // Regression test: GitHub Copilot bearer tokens contain ';' and ',' separators
        // that are rejected by HttpRequestHeaders.Add validation but accepted by the
        // Authorization setter. The provider runtime must route these tokens through the SDK's
        // Credentials pipeline rather than ClientOptions.AuthToken to avoid throwing
        // "The format of value 'Bearer ...' is invalid." while sending the prompt.
        const string CopilotToken = "tid=aaaa;ol=bbbb,cccc;exp=1;iat=2;chat=1";

        var sawAnthropicRequest = false;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri == new Uri("https://api.individual.githubcopilot.com/v1/messages"))
            {
                sawAnthropicRequest = true;
                Assert.AreEqual($"Bearer {CopilotToken}", request.Headers.Authorization?.ToString());
                using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
                {
                    Assert.IsTrue(requestDocument.RootElement.GetProperty("stream").GetBoolean());
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        event: message_start
                        data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-haiku-4.5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}

                        event: content_block_start
                        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                        event: content_block_delta
                        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

                        event: content_block_stop
                        data: {"type":"content_block_stop","index":0}

                        event: message_delta
                        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

                        event: message_stop
                        data: {"type":"message_stop"}

                        """,
                        Encoding.UTF8,
                        "text/event-stream"),
                };
            }

            Assert.Fail($"Unexpected request: {request.Method} {request.RequestUri}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.AnthropicMessages,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", CopilotToken);
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "claude-haiku-4.5",
                    ModelInfo = new AgentModelInfo(
                        "claude-haiku-4.5",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "AnthropicMessages",
                            ["family"] = "claude",
                             ["outputTokenLimit"] = 64000L,
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("hi")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

            Assert.IsTrue(sawAnthropicRequest);
            Assert.IsTrue(response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Any());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_AnthropicMessages_SendsNoEffortToAModelThatHasNone()
    {
        // Copilot answers a request that gives Claude Haiku 4.5 an effort with invalid_reasoning_effort (#146).
        var bodies = new List<string>();
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/v1/messages"), request.RequestUri);
            var json = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            bodies.Add(json);
            using var body = JsonDocument.Parse(json);
            if (body.RootElement.TryGetProperty("output_config", out var outputConfig) && outputConfig.TryGetProperty("effort", out var effort))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        $$$"""{"error":{"message":"output_config.effort \"{{{effort.GetString()}}}\" was provided, but model claude-haiku-4.5 does not support reasoning effort","code":"invalid_reasoning_effort"}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    event: message_start
                    data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-haiku-4.5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}

                    event: content_block_start
                    data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                    event: content_block_delta
                    data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

                    event: content_block_stop
                    data: {"type":"content_block_stop","index":0}

                    event: message_delta
                    data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

                    event: message_stop
                    data: {"type":"message_stop"}

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.AnthropicMessages,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };
        CopilotDirectTurnExecutor CreateExecutor() => new(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        AgentTurnRequest CreateRequest(AgentReasoningEffort effort, IReadOnlyList<AgentReasoningEffort>? efforts, string modelId = "claude-haiku-4.5") => new()
        {
            Provider = provider,
            ProviderId = new ModelProviderId(provider.ProviderKey),
            SessionId = "session-test",
            RunId = new AgentRunId("run-test"),
            ModelId = modelId,
            ReasoningEffort = effort,
            ModelInfo = new AgentModelInfo(
                modelId,
                Provider: "github-copilot",
                SupportedReasoningEfforts: efforts,
                Capabilities: new Dictionary<string, object?>
                {
                    ["copilotEndpointKind"] = "AnthropicMessages",
                    ["family"] = modelId,
                    ["outputTokenLimit"] = 64000L,
                }),
            Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("hi")])],
            Tools = [],
            State = new AgentSessionState
            {
                SessionId = "session-test",
                ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                ProviderKey = "github-copilot",
                UpdatedAt = DateTimeOffset.UtcNow,
            },
        };
        static bool HasEffort(string json)
        {
            using var body = JsonDocument.Parse(json);
            return body.RootElement.TryGetProperty("output_config", out var outputConfig) && outputConfig.TryGetProperty("effort", out _);
        }

        static string? Thinking(string json)
        {
            using var body = JsonDocument.Parse(json);
            return body.RootElement.TryGetProperty("thinking", out var thinking) ? thinking.GetProperty("type").GetString() : null;
        }

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            // The catalog lists no effort for the model: none is sent, and no thinking.
            var response = await CreateExecutor().ExecuteTurnAsync(
                CreateRequest(AgentReasoningEffort.High, []),
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual("ok", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
            Assert.AreEqual(1, bodies.Count);
            Assert.IsFalse(HasEffort(bodies[0]));
            Assert.IsNull(Thinking(bodies[0]));

            // An effort the catalog does not list for the model is not sent either.
            bodies.Clear();
            _ = await CreateExecutor().ExecuteTurnAsync(
                CreateRequest(AgentReasoningEffort.High, [AgentReasoningEffort.Low]),
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual(1, bodies.Count);
            Assert.IsFalse(HasEffort(bodies[0]));
            Assert.IsNull(Thinking(bodies[0]));

            // The catalog says nothing of the efforts of a model older than adaptive thinking: it is sent the thinking
            // budget of the effort, which the server takes.
            bodies.Clear();
            _ = await CreateExecutor().ExecuteTurnAsync(
                CreateRequest(AgentReasoningEffort.High, null),
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual(1, bodies.Count);
            Assert.IsFalse(HasEffort(bodies[0]));
            Assert.AreEqual("enabled", Thinking(bodies[0]));

            // The catalog says nothing of the efforts of a model that takes adaptive thinking by its version: the effort
            // the server rejects is sent once, the request is made again without it, and the model gets no effort for
            // the rest of the session.
            bodies.Clear();
            var executor = CreateExecutor();
            response = await executor.ExecuteTurnAsync(
                CreateRequest(AgentReasoningEffort.Low, null, "claude-haiku-4.7"),
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual("ok", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
            Assert.AreEqual(2, bodies.Count);
            Assert.IsTrue(HasEffort(bodies[0]));
            Assert.AreEqual("adaptive", Thinking(bodies[0]));
            Assert.IsFalse(HasEffort(bodies[1]));
            Assert.IsNull(Thinking(bodies[1]));

            bodies.Clear();
            _ = await executor.ExecuteTurnAsync(
                CreateRequest(AgentReasoningEffort.High, null, "claude-haiku-4.7"),
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual(1, bodies.Count);
            Assert.IsFalse(HasEffort(bodies[0]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_ChatCompletions_OmitsReasoningAndDeveloperRoleForGeminiCompat()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/chat/completions"), request.RequestUri);
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                Assert.IsFalse(requestDocument.RootElement.TryGetProperty("reasoning_effort", out _));
                var messages = requestDocument.RootElement.GetProperty("messages");
                Assert.IsFalse(messages.EnumerateArray().Any(static message =>
                    string.Equals(message.GetProperty("role").GetString(), "developer", StringComparison.Ordinal)));
                Assert.IsTrue(messages.GetRawText().Contains("Developer instructions", StringComparison.Ordinal));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-test","model":"gemini-2.5-pro","choices":[{"delta":{"content":"Hello"}}]}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.OpenAIChatCompletions,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            _ = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "gemini-2.5-pro",
                    ReasoningEffort = AgentReasoningEffort.Low,
                    SystemMessage = "System instructions",
                    DeveloperInstructions = "Developer instructions",
                    ModelInfo = new AgentModelInfo(
                        "gemini-2.5-pro",
                        Provider: "github-copilot",
                        SupportedReasoningEfforts: [],
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "ChatCompletions",
                            ["family"] = "gemini",
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    // Copilot refuses a Gemini request whose tool schema gives a property several types ("type": ["string", "array"],
    // as the path of grep) with "HTTP 400 invalid_request_body": the schema of Gemini has a single type. The same union
    // as an anyOf is taken (#288).
    [TestMethod]
    [DataRow(true, DisplayName = "The profile the application configures")]
    [DataRow(false, DisplayName = "No profile")]
    public async Task CopilotDirect_ChatCompletions_SendsTypeUnionsOfToolSchemasAsAnyOfForGemini(bool configuredProfile)
    {
        var bodies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "data": [
                            {
                              "model_picker_enabled": true,
                              "id": "gemini-3.8-flash",
                              "name": "Gemini 3.8 Flash",
                              "version": "gemini-3.8-flash",
                              "supported_endpoints": ["/chat/completions"],
                              "policy": { "state": "enabled" },
                              "capabilities": {
                                "family": "gemini-3.8-flash",
                                "supports": { "parallel_tool_calls": true, "reasoning_effort": ["low", "medium", "high"], "streaming": true, "tool_calls": true, "vision": true }
                              }
                            },
                            {
                              "model_picker_enabled": true,
                              "id": "kimi-k3",
                              "name": "Kimi K3",
                              "version": "kimi-k3",
                              "supported_endpoints": ["/chat/completions"],
                              "policy": { "state": "enabled" },
                              "capabilities": {
                                "family": "kimi-k3",
                                "supports": { "parallel_tool_calls": true, "reasoning_effort": ["low", "high", "max"], "streaming": true, "tool_calls": true }
                              }
                            }
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/chat/completions"), request.RequestUri);
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                bodies[requestDocument.RootElement.GetProperty("model").GetString()!] = requestDocument.RootElement.Clone();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-test","choices":[{"delta":{"content":"Hi"}}]}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                    // As ConfiguredModelProviderRegistryBuilder makes it: no strict tool schemas.
                    Profile = configuredProfile
                        ? new AgentProviderProfile
                        {
                            SupportsDeveloperRole = true,
                            SupportsStore = false,
                            SupportsReasoningEffort = true,
                            StreamsUsage = true,
                            MaxTokensFieldName = "max_completion_tokens",
                            ReasoningFieldNames = ["reasoning_text", "reasoning_content", "reasoning"],
                            ReasoningInputFieldName = "reasoning_opaque",
                        }
                        : null,
                },
            },
        });
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "pattern": { "type": "string" },
                "path": { "type": ["string", "array"], "items": { "type": "string" }, "description": "A file or several.", "minItems": 1 },
                "limit": { "type": ["integer", "null"] }
              },
              "required": ["pattern"],
              "additionalProperties": false
            }
            """);
        var tool = new AgentToolDefinition(
            new AgentToolSpec("grep", "Searches files.", schema.RootElement.Clone()),
            static (_, _) => throw new InvalidOperationException("The tool is not called."));

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);
            var executor = providerRuntime.CreateTurnExecutor();
            foreach (var model in models)
            {
                _ = await executor.ExecuteTurnAsync(
                    new AgentTurnRequest
                    {
                        Provider = providerRuntime.RuntimeDescriptor,
                        ProviderId = new ModelProviderId("github-copilot"),
                        SessionId = "session-test",
                        RunId = new AgentRunId("run-test"),
                        ModelId = model.Id,
                        ModelInfo = model,
                        Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("test")])],
                        Tools = [tool],
                        State = new AgentSessionState
                        {
                            SessionId = "session-test",
                            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                            ProviderKey = "github-copilot",
                            UpdatedAt = DateTimeOffset.UtcNow,
                        },
                    },
                    static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }

        var geminiProperties = ToolProperties(bodies["gemini-3.8-flash"]);
        var path = geminiProperties.GetProperty("path");
        Assert.IsFalse(path.TryGetProperty("type", out _), path.GetRawText());
        Assert.IsFalse(path.TryGetProperty("items", out _), path.GetRawText());
        StringAssert.StartsWith(path.GetProperty("description").GetString(), "A file or several.");
        var branches = path.GetProperty("anyOf").EnumerateArray().ToArray();
        // The tools are not sent strict, with or without a profile: an optional value stays optional, not nullable.
        CollectionAssert.AreEqual(
            new[] { "string", "array" },
            branches.Select(static branch => branch.GetProperty("type").GetString()).ToArray());
        Assert.AreEqual("string", branches[1].GetProperty("items").GetProperty("type").GetString());
        Assert.IsFalse(branches[0].TryGetProperty("items", out _));
        Assert.AreEqual(1, branches[1].GetProperty("minItems").GetInt32());
        Assert.IsFalse(path.TryGetProperty("minItems", out _));

        // A single type that may be null is what Gemini takes: it stays as it is.
        Assert.AreEqual("integer,null", Types(geminiProperties.GetProperty("limit")));

        // Another model of the Chat Completions endpoint takes the union.
        var kimiPath = ToolProperties(bodies["kimi-k3"]).GetProperty("path");
        Assert.AreEqual("string,array", Types(kimiPath));

        static JsonElement ToolProperties(JsonElement body)
            => body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("properties");

        static string Types(JsonElement schema)
            => string.Join(",", schema.GetProperty("type").EnumerateArray().Select(static type => type.GetString()));
    }

    // Copilot answers an HTTP 400 without detail to a tool schema with a required name that is not a declared property,
    // and, for a GPT-4 model, with keywords such as patternProperties: Copilot's own client (normalizeToolSchema of
    // vscode-copilot-chat) removes them, for every endpoint. An MCP tool sends the schema of its server as it is, an
    // open map included, which Copilot takes.
    [TestMethod]
    public async Task CopilotDirect_ChatCompletions_RemovesFromToolSchemasWhatCopilotRefuses()
    {
        var bodies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "data": [
                            {
                              "model_picker_enabled": true,
                              "id": "gpt-4.1",
                              "name": "GPT-4.1",
                              "version": "gpt-4.1",
                              "supported_endpoints": ["/chat/completions"],
                              "policy": { "state": "enabled" },
                              "capabilities": { "family": "gpt-4.1", "supports": { "streaming": true, "tool_calls": true } }
                            },
                            {
                              "model_picker_enabled": true,
                              "id": "kimi-k3",
                              "name": "Kimi K3",
                              "version": "kimi-k3",
                              "supported_endpoints": ["/chat/completions"],
                              "policy": { "state": "enabled" },
                              "capabilities": { "family": "kimi-k3", "supports": { "streaming": true, "tool_calls": true } }
                            }
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                bodies[requestDocument.RootElement.GetProperty("model").GetString()!] = requestDocument.RootElement.Clone();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-test","choices":[{"delta":{"content":"Hi"}}]}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "issue": { "type": "string", "pattern": "^[A-Z]+-[0-9]+$" },
                "fields": { "type": "object", "additionalProperties": true },
                "labels": { "type": "object", "patternProperties": { "^x-": { "type": "string" } } }
              },
              "required": ["issue", "dynamicKey"]
            }
            """);
        var tool = new AgentToolDefinition(
            new AgentToolSpec("mcp__jira__editJiraIssue", "Edits an issue.", schema.RootElement.Clone()),
            static (_, _) => throw new InvalidOperationException("The tool is not called."));

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);
            var executor = providerRuntime.CreateTurnExecutor();
            foreach (var model in models)
            {
                _ = await executor.ExecuteTurnAsync(
                    new AgentTurnRequest
                    {
                        Provider = providerRuntime.RuntimeDescriptor,
                        ProviderId = new ModelProviderId("github-copilot"),
                        SessionId = "session-test",
                        RunId = new AgentRunId("run-test"),
                        ModelId = model.Id,
                        ModelInfo = model,
                        Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("test")])],
                        Tools = [tool],
                        State = new AgentSessionState
                        {
                            SessionId = "session-test",
                            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                            ProviderKey = "github-copilot",
                            UpdatedAt = DateTimeOffset.UtcNow,
                        },
                    },
                    static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var model in new[] { "gpt-4.1", "kimi-k3" })
        {
            var parameters = bodies[model].GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
            Assert.AreEqual("issue", string.Join(",", parameters.GetProperty("required").EnumerateArray().Select(static name => name.GetString())), model);
            var fields = parameters.GetProperty("properties").GetProperty("fields");
            Assert.AreEqual(JsonValueKind.True, fields.GetProperty("additionalProperties").ValueKind, model);
        }

        var gpt4 = bodies["gpt-4.1"].GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("properties");
        Assert.IsFalse(gpt4.GetProperty("labels").TryGetProperty("patternProperties", out _), gpt4.GetRawText());
        Assert.IsFalse(gpt4.GetProperty("issue").TryGetProperty("pattern", out _), gpt4.GetRawText());
        var kimi = bodies["kimi-k3"].GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetProperty("properties");
        Assert.IsTrue(kimi.GetProperty("labels").TryGetProperty("patternProperties", out _), kimi.GetRawText());
        Assert.AreEqual("^[A-Z]+-[0-9]+$", kimi.GetProperty("issue").GetProperty("pattern").GetString());
    }

    [TestMethod]
    public void CopilotToolSchemas_RemovesUndeclaredRequiredNamesOfObjects()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "required": ["missing"],
              "properties": {
                "item": { "type": "object", "properties": { "a": { "type": "string" } }, "required": ["a", "b"] },
                "list": { "type": "array", "items": { "anyOf": [{ "type": "object", "properties": {}, "required": ["c"] }] } },
                "map": { "type": "object", "required": ["d"] }
              }
            }
            """);

        Assert.IsTrue(CopilotToolSchemas.TryNormalize(schema.RootElement, gpt4: false, out var normalized));

        // The root has no properties: it gets an empty object at every endpoint, so none of its names is declared.
        Assert.AreEqual(0, normalized.GetProperty("required").GetArrayLength());
        var properties = normalized.GetProperty("properties");
        Assert.AreEqual("a", properties.GetProperty("item").GetProperty("required").EnumerateArray().Single().GetString());
        Assert.AreEqual(0, properties.GetProperty("list").GetProperty("items").GetProperty("anyOf")[0].GetProperty("required").GetArrayLength());
        // An object without properties is left as it is, as Copilot's own client leaves it.
        Assert.AreEqual("d", properties.GetProperty("map").GetProperty("required").EnumerateArray().Single().GetString());
    }

    [TestMethod]
    public void CopilotToolSchemas_LeavesASchemaCopilotTakesAsItIs()
    {
        using var schema = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "minLength": 1 },
                "fields": { "type": "object", "additionalProperties": { "type": "string" } }
              },
              "required": ["path"]
            }
            """);

        Assert.IsFalse(CopilotToolSchemas.TryNormalize(schema.RootElement, gpt4: false, out var normalized));
        Assert.AreEqual(schema.RootElement.GetRawText(), normalized.GetRawText());
        Assert.IsTrue(CopilotToolSchemas.TryNormalize(schema.RootElement, gpt4: true, out var gpt4));
        Assert.IsFalse(gpt4.GetProperty("properties").GetProperty("path").TryGetProperty("minLength", out _));
        Assert.AreEqual("string", gpt4.GetProperty("properties").GetProperty("fields").GetProperty("additionalProperties").GetProperty("type").GetString());
    }

    // Copilot's own client removes oneOf, anyOf, allOf, not, if, then and else from the root of every tool schema, for
    // every model ("validated this fails both for claude and 4o"): one such MCP tool would fail every turn. The choice is
    // merged into one object, which keeps the arguments of its branches; the other keywords go as the client removes them.
    [TestMethod]
    public async Task CopilotDirect_SendsAChoiceAtTheRootOfAToolSchemaMerged_ToEveryEndpoint()
    {
        var bodies = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "data": [
                            {
                              "model_picker_enabled": true, "id": "gpt-4.1", "name": "GPT-4.1", "version": "gpt-4.1",
                              "supported_endpoints": ["/chat/completions"], "policy": { "state": "enabled" },
                              "capabilities": { "family": "gpt-4.1", "supports": { "streaming": true, "tool_calls": true } }
                            },
                            {
                              "model_picker_enabled": true, "id": "claude-sonnet-4.5", "name": "Claude Sonnet 4.5", "version": "claude-sonnet-4.5",
                              "supported_endpoints": ["/v1/messages"], "policy": { "state": "enabled" },
                              "capabilities": { "family": "claude-sonnet-4.5", "limits": { "max_output_tokens": 32000 }, "supports": { "streaming": true, "tool_calls": true } }
                            }
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                bodies[requestDocument.RootElement.GetProperty("model").GetString()!] = requestDocument.RootElement.Clone();
            }

            var stream = request.RequestUri!.AbsolutePath.EndsWith("/v1/messages", StringComparison.Ordinal)
                ? AnthropicStopReasonTests.Stream(
                    AnthropicStopReasonTests.TextBlock(0, "Hi"),
                    """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}""")
                : """
                  data: {"id":"chatcmpl-test","choices":[{"delta":{"content":"Hi"}}]}

                  data: [DONE]

                  """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
        });
        var providerRuntime = new CopilotDirectModelProviderRuntime(new CopilotDirectModelProviderRuntimeOptions
        {
            StateRootPath = Path.GetTempPath(),
            Providers =
            {
                new CopilotDirectProviderOptions
                {
                    ProviderKey = "github-copilot",
                    Auth = new CopilotDirectAuthOptions
                    {
                        AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                        CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
                    },
                    HttpClient = new HttpClient(handler),
                },
            },
        });
        var schema = JsonNode.Parse(AgentToolRootChoicesTests.ChoiceSchema)!.AsObject();
        schema["not"] = JsonNode.Parse("""{ "required": ["id", "key"] }""");
        using var schemaDocument = JsonDocument.Parse(schema.ToJsonString());
        var tool = new AgentToolDefinition(
            new AgentToolSpec("mcp__tracker__findIssue", "Finds an issue.", schemaDocument.RootElement.Clone()),
            static (_, _) => throw new InvalidOperationException("The tool is not called."));

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var models = await providerRuntime.ListModelsAsync().ConfigureAwait(false);
            var executor = providerRuntime.CreateTurnExecutor();
            foreach (var model in models)
            {
                _ = await executor.ExecuteTurnAsync(
                    new AgentTurnRequest
                    {
                        Provider = providerRuntime.RuntimeDescriptor,
                        ProviderId = new ModelProviderId("github-copilot"),
                        SessionId = "session-test",
                        RunId = new AgentRunId("run-test"),
                        ModelId = model.Id,
                        ModelInfo = model,
                        Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("test")])],
                        Tools = [tool],
                        State = new AgentSessionState
                        {
                            SessionId = "session-test",
                            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                            ProviderKey = "github-copilot",
                            UpdatedAt = DateTimeOffset.UtcNow,
                        },
                    },
                    static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
            await providerRuntime.DisposeAsync().ConfigureAwait(false);
        }

        var sent = new[]
        {
            bodies["gpt-4.1"].GetProperty("tools")[0].GetProperty("function").GetProperty("parameters"),
            bodies["claude-sonnet-4.5"].GetProperty("tools")[0].GetProperty("input_schema"),
        };
        foreach (var parameters in sent)
        {
            AgentToolRootChoicesTests.AssertMergedChoice(parameters);
            Assert.IsFalse(parameters.TryGetProperty("not", out _), parameters.GetRawText());
        }
    }

    [TestMethod]
    public async Task CopilotDirect_Responses_MapsFunctionCallArgumentsAsToolCallNotAssistantText()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/responses"), request.RequestUri);
            Assert.AreEqual("Bearer test-token", request.Headers.Authorization?.ToString());
            Assert.IsTrue(request.Headers.TryGetValues("X-Initiator", out var initiator));
            Assert.AreEqual("user", initiator.Single());
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                Assert.IsTrue(requestDocument.RootElement.TryGetProperty("reasoning", out var reasoning));
                Assert.AreEqual("high", reasoning.GetProperty("effort").GetString());
                Assert.AreEqual("auto", reasoning.GetProperty("summary").GetString());
                Assert.IsTrue(requestDocument.RootElement.TryGetProperty("include", out var include));
                Assert.IsTrue(include.EnumerateArray().Any(static item => item.GetString() == "reasoning.encrypted_content"));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    event: response.created
                    data: {"type":"response.created","response":{"id":"resp_test","object":"response","created_at":1762845696,"status":"in_progress","model":"gpt-test","output":[]}}

                    event: response.output_item.added
                    data: {"type":"response.output_item.added","output_index":0,"item":{"id":"fc_test","type":"function_call","status":"in_progress","call_id":"call_test","name":"list_dir","arguments":""}}

                    event: response.function_call_arguments.delta
                    data: {"type":"response.function_call_arguments.delta","item_id":"fc_test","output_index":0,"delta":"{\"path\":\"C:\\\\code\\\\CodeAlta\"}"}

                    event: response.function_call_arguments.done
                    data: {"type":"response.function_call_arguments.done","item_id":"fc_test","output_index":0,"arguments":"{\"path\":\"C:\\\\code\\\\CodeAlta\"}"}

                    event: response.output_item.done
                    data: {"type":"response.output_item.done","output_index":0,"item":{"id":"fc_test","type":"function_call","status":"completed","call_id":"call_test","name":"list_dir","arguments":"{\"path\":\"C:\\\\code\\\\CodeAlta\"}"}}

                    event: response.completed
                    data: {"type":"response.completed","response":{"id":"resp_test","object":"response","created_at":1762845696,"status":"completed","model":"gpt-test","output":[{"id":"fc_test","type":"function_call","status":"completed","call_id":"call_test","name":"list_dir","arguments":"{\"path\":\"C:\\\\code\\\\CodeAlta\"}"}],"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5}}}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.OpenAIResponses,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "gpt-test",
                    ReasoningEffort = AgentReasoningEffort.High,
                    ModelInfo = new AgentModelInfo(
                        "gpt-test",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "Responses",
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

            Assert.AreEqual(1, response.AssistantMessage.Parts.Count);
            var toolCall = Assert.IsInstanceOfType<AgentMessagePart.ToolCall>(response.AssistantMessage.Parts[0]);
            Assert.AreEqual("call_test", toolCall.CallId);
            Assert.AreEqual("list_dir", toolCall.Name);
            Assert.AreEqual(@"C:\code\CodeAlta", toolCall.Arguments.GetProperty("path").GetString());
            Assert.IsFalse(response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Any());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_Responses_RequestsAndStreamsReasoningSummary()
    {
        var handler = new StubHandler(request =>
        {
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                Assert.IsTrue(requestDocument.RootElement.TryGetProperty("reasoning", out var reasoning));
                Assert.AreEqual("high", reasoning.GetProperty("effort").GetString());
                Assert.AreEqual("auto", reasoning.GetProperty("summary").GetString());
                Assert.IsTrue(requestDocument.RootElement.TryGetProperty("include", out var include));
                Assert.IsTrue(include.EnumerateArray().Any(static item => item.GetString() == "reasoning.encrypted_content"));
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    event: response.created
                    data: {"type":"response.created","response":{"id":"resp_reasoning","object":"response","created_at":1762845696,"status":"in_progress","model":"gpt-5.5","output":[]}}

                    event: response.output_item.added
                    data: {"type":"response.output_item.added","output_index":0,"item":{"id":"rs_test","type":"reasoning","status":"in_progress","summary":[]}}

                    event: response.reasoning_summary_text.delta
                    data: {"type":"response.reasoning_summary_text.delta","item_id":"rs_test","output_index":0,"summary_index":0,"delta":"Thinking visible."}

                    event: response.output_item.done
                    data: {"type":"response.output_item.done","output_index":0,"item":{"id":"rs_test","type":"reasoning","status":"completed","summary":[{"type":"summary_text","text":"Thinking visible."}],"encrypted_content":"encrypted-reasoning"}}

                    event: response.output_item.done
                    data: {"type":"response.output_item.done","output_index":1,"item":{"id":"msg_test","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Done.","annotations":[]}]}}

                    event: response.completed
                    data: {"type":"response.completed","response":{"id":"resp_reasoning","object":"response","created_at":1762845696,"status":"completed","model":"gpt-5.5","output":[{"id":"rs_test","type":"reasoning","status":"completed","summary":[{"type":"summary_text","text":"Thinking visible."}],"encrypted_content":"encrypted-reasoning"},{"id":"msg_test","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Done.","annotations":[]}]}],"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5}}}

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.OpenAIResponses,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };
        var deltas = new List<AgentTurnDelta>();

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "gpt-5.5",
                    ReasoningEffort = AgentReasoningEffort.High,
                    ModelInfo = new AgentModelInfo(
                        "gpt-5.5",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "Responses",
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                (delta, _) =>
                {
                    deltas.Add(delta);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

            var reasoningDelta = deltas.Single(static delta => delta.Kind == AgentContentKind.Reasoning);
            Assert.AreEqual("Thinking visible.", reasoningDelta.Text);
            var reasoningPart = response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single();
            Assert.AreEqual("Thinking visible.", reasoningPart.Value);
            Assert.AreEqual("encrypted-reasoning", reasoningPart.ProtectedData);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_AnthropicMessages_MarksCacheBreakpointsAndReportsWhatCopilotBilled()
    {
        using var toolSchema = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
        JsonElement requestBody = default;
        string? interactionId = null;
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/v1/messages"), request.RequestUri);
            interactionId = request.Headers.TryGetValues("X-Interaction-Id", out var values) ? values.Single() : null;
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                requestBody = requestDocument.RootElement.Clone();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    event: message_start
                    data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-sonnet-5.5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":4,"cache_creation_input_tokens":300,"cache_read_input_tokens":9000,"output_tokens":1}}}

                    event: content_block_start
                    data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

                    event: content_block_delta
                    data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

                    event: content_block_stop
                    data: {"type":"content_block_stop","index":0}

                    event: message_delta
                    data: {"copilot_usage":{"token_details":[{"batch_size":1000000,"cost_per_batch":200000000000,"model":"claude-sonnet-5.5","token_count":4,"token_type":"input"},{"batch_size":1000000,"cost_per_batch":10000000000,"model":"claude-sonnet-5.5","token_count":9000,"token_type":"cache_read"},{"batch_size":1000000,"cost_per_batch":250000000000,"model":"claude-sonnet-5.5","token_count":300,"token_type":"cache_write"},{"batch_size":1000000,"cost_per_batch":1000000000000,"model":"claude-sonnet-5.5","token_count":7,"token_type":"output"}],"total_nano_aiu":172800000},"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"input_tokens":4,"cache_creation_input_tokens":300,"cache_read_input_tokens":9000,"output_tokens":7}}

                    event: message_stop
                    data: {"type":"message_stop"}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.AnthropicMessages,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };
        using var arguments = JsonDocument.Parse("""{"path":"a.cs"}""");
        AgentToolDefinition Tool(string name)
            => new(new AgentToolSpec(name, $"The {name} tool", toolSchema.RootElement.Clone()), static (_, _) => Task.FromResult(new AgentToolResult(true, [])));

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "claude-sonnet-5.5",
                    ModelInfo = new AgentModelInfo(
                        "claude-sonnet-5.5",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "AnthropicMessages",
                            ["family"] = "claude",
                            ["outputTokenLimit"] = 64000L,
                        }),
                    SystemMessage = "You are a test agent.",
                    Conversation =
                    [
                        new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Read the files.")]),
                        new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.ToolCall("toolu_1", "read_file", arguments.RootElement.Clone())]),
                        new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("toolu_1", new AgentToolResult(true, [new AgentToolResultItem.Text("first file")]))]),
                        new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.ToolCall("toolu_2", "read_file", arguments.RootElement.Clone())]),
                        new AgentConversationMessage(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult("toolu_2", new AgentToolResult(true, [new AgentToolResultItem.Text("second file")]))]),
                    ],
                    Tools = [Tool("list_dir"), Tool("read_file")],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

            // Without these markers the Messages endpoint caches nothing: every request pays the whole prompt again.
            static bool Marked(JsonElement block)
                => block.TryGetProperty("cache_control", out var marker) && marker.GetProperty("type").GetString() == "ephemeral";
            Assert.IsTrue(Marked(requestBody.GetProperty("system").EnumerateArray().Last()));
            var tools = requestBody.GetProperty("tools").EnumerateArray().ToArray();
            CollectionAssert.AreEqual(new[] { false, true }, tools.Select(Marked).ToArray());
            var messages = requestBody.GetProperty("messages").EnumerateArray()
                .Select(static message => message.GetProperty("content").EnumerateArray().Any(Marked))
                .ToArray();
            CollectionAssert.AreEqual(new[] { false, false, true, false, true }, messages);
            Assert.AreEqual("session-test", interactionId);

            var operation = response.Usage!.LastOperation!;
            Assert.AreEqual(9_304L, operation.InputTokens);
            Assert.AreEqual(9_000L, operation.CachedInputTokens);
            Assert.AreEqual(300L, operation.CacheWriteTokens);
            Assert.AreEqual(0.1728, operation.Cost!.Value, 1e-9);
            Assert.AreEqual("AI credits", operation.CostUnit);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task CopilotDirect_Responses_KeysTheCacheByTheSessionAndReportsWhatCopilotBilled()
    {
        JsonElement requestBody = default;
        string? interactionId = null;
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(new Uri("https://api.individual.githubcopilot.com/responses"), request.RequestUri);
            interactionId = request.Headers.TryGetValues("X-Interaction-Id", out var values) ? values.Single() : null;
            using (var requestDocument = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
            {
                requestBody = requestDocument.RootElement.Clone();
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    event: response.created
                    data: {"type":"response.created","response":{"id":"resp_test","object":"response","created_at":1762845696,"status":"in_progress","model":"gpt-test","output":[]}}

                    event: response.output_item.done
                    data: {"type":"response.output_item.done","output_index":0,"item":{"id":"msg_test","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}}

                    event: response.completed
                    data: {"copilot_usage":{"token_details":[{"batch_size":1000000,"cost_per_batch":10000000000,"model":"gpt-test","token_count":75,"token_type":"input"},{"batch_size":1000000,"cost_per_batch":1000000000,"model":"gpt-test","token_count":9590,"token_type":"cache_read"},{"batch_size":1000000,"cost_per_batch":12500000000,"model":"gpt-test","token_count":2392,"token_type":"cache_write"},{"batch_size":1000000,"cost_per_batch":50000000000,"model":"gpt-test","token_count":5,"token_type":"output"}],"total_nano_aiu":40490000},"type":"response.completed","response":{"id":"resp_test","object":"response","created_at":1762845696,"status":"completed","model":"gpt-test","output":[{"id":"msg_test","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}],"usage":{"input_tokens":12057,"input_tokens_details":{"cache_write_tokens":2392,"cached_tokens":9590},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":12062}}}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        });
        var executor = new CopilotDirectTurnExecutor(new CopilotDirectProviderOptions
        {
            ProviderKey = "github-copilot",
            Auth = new CopilotDirectAuthOptions
            {
                AuthSource = CopilotDirectAuthSources.CopilotTokenEnvironment,
                CopilotTokenEnvironmentVariable = "CODEALTA_TEST_COPILOT_TOKEN",
            },
            HttpClient = new HttpClient(handler),
        });
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
            ProviderKey = "github-copilot",
            DisplayName = "Copilot",
            TransportKind = AgentTransportKind.OpenAIResponses,
            BaseUri = new Uri("https://api.individual.githubcopilot.com"),
        };

        Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", "test-token");
        try
        {
            var response = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-test",
                    RunId = new AgentRunId("run-test"),
                    ModelId = "gpt-test",
                    ModelInfo = new AgentModelInfo(
                        "gpt-test",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "Responses",
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-test",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);

            // The requests of a session stay on the cache that holds its prefix, and nothing is kept by the endpoint.
            Assert.AreEqual("session-test", requestBody.GetProperty("prompt_cache_key").GetString());
            Assert.IsFalse(requestBody.GetProperty("store").GetBoolean());
            Assert.AreEqual("session-test", interactionId);
            var sent = requestBody;

            var operation = response.Usage!.LastOperation!;
            Assert.AreEqual(12_057L, operation.InputTokens);
            Assert.AreEqual(9_590L, operation.CachedInputTokens);
            Assert.AreEqual(2_392L, operation.CacheWriteTokens);
            Assert.AreEqual(0.04049, operation.Cost!.Value, 1e-9);
            Assert.AreEqual("AI credits", operation.CostUnit);

            // A session that was forked gives the key of the session it comes from, and stays itself as an interaction.
            _ = await executor.ExecuteTurnAsync(
                new AgentTurnRequest
                {
                    Provider = provider,
                    ProviderId = new ModelProviderId(provider.ProviderKey),
                    SessionId = "session-fork",
                    RunId = new AgentRunId("run-fork"),
                    PromptCacheKey = "session-test",
                    ModelId = "gpt-test",
                    ModelInfo = new AgentModelInfo(
                        "gpt-test",
                        Provider: "github-copilot",
                        Capabilities: new Dictionary<string, object?>
                        {
                            ["copilotEndpointKind"] = "Responses",
                        }),
                    Conversation =
                    [
                        new AgentConversationMessage(
                            AgentConversationRole.User,
                            [new AgentMessagePart.Text("test")]),
                    ],
                    Tools = [],
                    State = new AgentSessionState
                    {
                        SessionId = "session-fork",
                        ProtocolFamily = CopilotDirectModelProviderRuntime.ProtocolFamily,
                        ProviderKey = "github-copilot",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    },
                },
                static (_, _) => ValueTask.CompletedTask).ConfigureAwait(false);
            Assert.AreEqual("session-test", requestBody.GetProperty("prompt_cache_key").GetString());
            Assert.AreEqual("session-fork", interactionId);
            Assert.AreEqual(sent.GetProperty("input").GetRawText(), requestBody.GetProperty("input").GetRawText());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_COPILOT_TOKEN", null);
        }
    }

    [TestMethod]
    public void CopilotRequestUsage_KeepsTheUsageOfATurnThatCopilotBilledNothingFor()
    {
        var usage = new CopilotRequestUsage();
        usage.ObserveLine("data: {\"type\":\"response.output_text.delta\",\"delta\":\"the name copilot_usage in a text\"}");
        usage.ObserveLine("data: {\"type\":\"response.output_text.delta\",\"delta\":\"\\\"copilot_usage\\\" quoted in a text\"}");
        var response = new AgentTurnResponse
        {
            AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            Usage = new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot("gpt-test", InputTokens: 10, OutputTokens: 2, CachedInputTokens: 4)),
        };

        Assert.AreSame(response, usage.Apply(response));

        // A stream that is cut in the middle of a line still gives the usage of the event it ends with.
        using var stream = new CopilotUsageSseStream(
            new MemoryStream(Encoding.UTF8.GetBytes("event: response.completed\ndata: {\"copilot_usage\":{\"total_nano_aiu\":2500000000,\"token_details\":[{\"token_type\":\"cache_write\",\"token_count\":7}]},\"type\":\"response.completed\"}")),
            usage);
        var buffer = new byte[16];
        while (stream.Read(buffer) > 0)
        {
        }

        var billed = usage.Apply(response).Usage!.LastOperation!;
        Assert.AreEqual(2.5, billed.Cost);
        Assert.AreEqual("AI credits", billed.CostUnit);
        Assert.AreEqual(4L, billed.CachedInputTokens);
        Assert.AreEqual(7L, billed.CacheWriteTokens);
    }

    [TestMethod]
    public void CopilotRequestUsage_LeavesOutWhatIsNotACount()
    {
        var response = new AgentTurnResponse
        {
            AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
            Usage = new AgentSessionUsage(LastOperation: new AgentOperationUsageSnapshot("gpt-test", InputTokens: 10, OutputTokens: 2)),
        };

        // The usage is not part of the protocol: a value of another kind is skipped, and the answer is not failed.
        var usage = new CopilotRequestUsage();
        usage.ObserveLine("data: {\"copilot_usage\":{\"total_nano_aiu\":null,\"token_details\":[{\"token_type\":\"cache_read\",\"token_count\":\"12\"},{\"token_type\":\"cache_write\",\"token_count\":null},{\"token_type\":\"cache_write\",\"token_count\":1.5}]}}");
        Assert.AreSame(response, usage.Apply(response));

        usage.ObserveLine("data: {\"copilot_usage\":{\"total_nano_aiu\":\"2500000000\",\"token_details\":[{\"token_type\":\"cache_read\",\"token_count\":12},{\"token_type\":\"cache_write\",\"token_count\":{}}]}}");
        var billed = usage.Apply(response).Usage!.LastOperation!;
        Assert.IsNull(billed.Cost);
        Assert.IsNull(billed.CostUnit);
        Assert.AreEqual(12L, billed.CachedInputTokens);
        Assert.IsNull(billed.CacheWriteTokens);

        // A read that asks for nothing is not the end of the stream: the line it falls in is still read whole.
        var line = Encoding.UTF8.GetBytes("data: {\"copilot_usage\":{\"total_nano_aiu\":1000000000,\"token_details\":[]}}\n");
        using var stream = new CopilotUsageSseStream(new MemoryStream(line), usage);
        var buffer = new byte[16];
        Assert.AreEqual(16, stream.Read(buffer));
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        while (stream.Read(buffer) > 0)
        {
        }

        Assert.AreEqual(1d, usage.Apply(response).Usage!.LastOperation!.Cost);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
