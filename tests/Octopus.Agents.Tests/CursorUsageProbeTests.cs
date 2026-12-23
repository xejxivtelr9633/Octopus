using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Octopus.Agents.Probes;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class CursorUsageProbeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Jwt(string subject, long? exp = 1893456000)
    {
        var payload = exp is null ? $$"""{"sub":"{{subject}}"}""" : $$"""{"sub":"{{subject}}","exp":{{exp}}}""";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('_', '/');
        return $"header.{encoded}.signature";
    }

    private static CursorAuthSession Session(string token, string? membershipType = null) =>
        new(CursorSessionToken.Parse(token)!, CursorAuthSource.Cli, membershipType);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static JsonDocument OutcomeJson(ProbeOutcome outcome)
    {
        Assert.Equal(ProbeErrorKind.None, outcome.Error);
        Assert.NotNull(outcome.Json);
        return JsonDocument.Parse(outcome.Json);
    }

    [Fact]
    public void Session_token_reads_the_jwt_subject_expiry_and_dashboard_cookie()
    {
        var raw = Jwt("auth0|user abc");
        var token = CursorSessionToken.Parse(raw);

        Assert.NotNull(token);
        Assert.Equal(raw, token.Raw);
        Assert.Equal("auth0|user abc", token.Subject);
        Assert.Equal(1893456000000L, token.ExpiresAtMs);
        Assert.False(token.IsExpired(Now));
        Assert.True(token.IsExpired(DateTimeOffset.FromUnixTimeMilliseconds(1893456000000)));
        Assert.Equal($"WorkosCursorSessionToken=auth0%7Cuser%20abc%3A%3A{raw}", token.BuildSessionCookie());

        Assert.Null(CursorSessionToken.Parse(null));
        Assert.Null(CursorSessionToken.Parse(""));
        Assert.Null(CursorSessionToken.Parse("not-a-jwt"));
        Assert.Null(CursorSessionToken.Parse(Jwt("")));
    }

    [Fact]
    public void Summary_mapper_reads_model_pools_on_demand_and_the_plan_window()
    {
        var mapped = CursorUsageMapper.MapSummary(Parse("""
            {
              "billingCycleStart": 4099852800,
              "billingCycleEnd": 4102444800,
              "membershipType": " pro ",
              "individualUsage": {
                "plan": { "enabled": true, "used": 250, "limit": 1000, "totalPercentUsed": 31, "autoPercentUsed": 42, "apiPercentUsed": 7 },
                "onDemand": { "enabled": true, "used": 20, "limit": 200, "totalPercentUsed": 50 }
              }
            }
            """));

        Assert.Equal("pro", mapped.PlanType);
        Assert.False(mapped.IsUnlimited);
        Assert.Equal(["cursor_models", "other_models", "on_demand"], mapped.Buckets.Select(w => w.Id).ToArray());
        Assert.Equal(42, mapped.Buckets[0].UsedPercent);
        Assert.Equal(7, mapped.Buckets[1].UsedPercent);
        Assert.Equal(10, mapped.Buckets[2].UsedPercent);
        Assert.All(mapped.Buckets, w => Assert.Equal(43200, w.WindowMinutes));
        Assert.All(mapped.Buckets, w => Assert.Equal(4102444800000L, w.ResetsAt));
        Assert.NotNull(mapped.Monthly);
        Assert.Equal("plan", mapped.Monthly.Id);
        Assert.Equal(31, mapped.Monthly.UsedPercent);
    }

    [Fact]
    public async Task Missing_credentials_are_structured_unavailable()
    {
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.MissingResult()), _ => throw new InvalidOperationException("no HTTP expected"));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("missingCredentials", json.RootElement.GetProperty("failureKind").GetString());
        Assert.False(json.RootElement.GetProperty("isUnlimited").GetBoolean());
        Assert.Empty(json.RootElement.GetProperty("windows").EnumerateArray());
    }

    [Fact]
    public async Task Usage_summary_response_becomes_orca_ordered_windows_with_only_public_fields()
    {
        var subject = "auth0|user_123";
        var raw = Jwt(subject);
        var requests = new List<(string Method, string Url, string? Cookie, string? Body)>();
        var handler = new FakeHttpMessageHandler(async request =>
        {
            requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync()));
            Assert.Equal("https://cursor.com", request.Headers.GetValues("Origin").Single());
            Assert.Equal("https://cursor.com/dashboard", request.Headers.GetValues("Referer").Single());
            Assert.Contains(request.Headers.Accept, v => v.MediaType == "application/json");
            return JsonResponse("""
                {
                  "billingCycleStart": 4099852800,
                  "billingCycleEnd": 4102444800,
                  "membershipType": "pro",
                  "individualUsage": {
                    "plan": { "enabled": true, "used": 250, "limit": 1000, "totalPercentUsed": 31, "autoPercentUsed": 42, "apiPercentUsed": 7 },
                    "onDemand": { "enabled": true, "used": 20, "limit": 200, "totalPercentUsed": 50 }
                  }
                }
                """);
        });
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("pro", json.RootElement.GetProperty("plan").GetString());
        Assert.Equal("cli", json.RootElement.GetProperty("credentialSource").GetString());
        Assert.Matches("^[a-f0-9]{16}$", json.RootElement.GetProperty("credentialSubjectHash").GetString()!);
        var windows = json.RootElement.GetProperty("windows").EnumerateArray().ToArray();
        Assert.Equal(["cursor_models", "other_models", "on_demand", "plan"], windows.Select(w => w.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(42, windows[0].GetProperty("usedPercent").GetDouble());
        Assert.Equal(10, windows[2].GetProperty("usedPercent").GetDouble());
        Assert.Equal(31, windows[3].GetProperty("usedPercent").GetDouble());
        Assert.Single(requests);
        Assert.Equal("GET", requests[0].Method);
        Assert.Equal("https://cursor.com/api/usage-summary", requests[0].Url);
        Assert.Equal(Session(raw).Token.BuildSessionCookie(), requests[0].Cookie);
        Assert.DoesNotContain(raw, outcome.Json);
        Assert.DoesNotContain(subject, outcome.Json);
    }

    [Fact]
    public async Task Idle_unified_pools_are_replaced_by_the_current_period_but_keep_summary_on_demand()
    {
        var raw = Jwt("auth0|user_123");
        var requests = new List<(string Method, string Url, string? Body)>();
        var handler = new FakeHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method.Method, request.RequestUri!.ToString(), body));
            return request.RequestUri!.AbsoluteUri switch
            {
                "https://cursor.com/api/usage-summary" => JsonResponse("""
                    {
                      "billingCycleStart": 4099852800,
                      "billingCycleEnd": 4102444800,
                      "membershipType": "unified_ultra",
                      "individualUsage": {
                        "plan": { "enabled": true, "used": 0, "limit": 1000, "totalPercentUsed": 0, "autoPercentUsed": 0, "apiPercentUsed": 0 },
                        "onDemand": { "enabled": true, "used": 24, "limit": 200, "totalPercentUsed": 99 }
                      }
                    }
                    """),
                "https://cursor.com/api/dashboard/get-current-period-usage" => JsonResponse("""
                    {
                      "billingCycleStart": 4101835200,
                      "billingCycleEnd": 4102440000,
                      "planUsage": { "enabled": true, "used": 110, "limit": 1000, "totalPercentUsed": 11, "autoPercentUsed": 22, "apiPercentUsed": 3 }
                    }
                    """),
                var url => throw new InvalidOperationException($"unexpected {url}"),
            };
        });
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        Assert.Equal("unified_ultra", json.RootElement.GetProperty("plan").GetString());
        var windows = json.RootElement.GetProperty("windows").EnumerateArray().ToArray();
        Assert.Equal(["cursor_models", "other_models", "on_demand", "plan"], windows.Select(w => w.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(22, windows[0].GetProperty("usedPercent").GetDouble());
        Assert.Equal(3, windows[1].GetProperty("usedPercent").GetDouble());
        Assert.Equal(12, windows[2].GetProperty("usedPercent").GetDouble());
        Assert.Equal(11, windows[3].GetProperty("usedPercent").GetDouble());
        Assert.Equal(10080, windows[0].GetProperty("windowMinutes").GetInt32());
        Assert.Equal(2, requests.Count);
        Assert.Equal("POST", requests[1].Method);
        Assert.Equal("{}", requests[1].Body);
    }

    [Fact]
    public async Task Summary_401_is_structured_stale_token()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") }));
        var raw = Jwt("auth0|user_123");
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("staleToken", json.RootElement.GetProperty("failureKind").GetString());
        Assert.Empty(json.RootElement.GetProperty("windows").EnumerateArray());
    }

    [Fact]
    public async Task Summary_429_fails_with_retry_after_and_runner_backs_off()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            response.Headers.Add("Retry-After", "120");
            return Task.FromResult(response);
        });
        var raw = Jwt("auth0|user_123");
        var time = new ManualTime(Now);
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, time);
        using var runner = new ProbeRunner(null, time, probe);
        var definition = new AgentDefinition
        {
            Id = "cursor",
            Probes = new() { ["usage"] = new AgentProbe { Kind = ProbeKinds.CursorUsage, MinIntervalSec = 60 } },
        };

        var first = await runner.RunAsync(new ProbeRequest(definition, "usage", "", new Dictionary<string, string>()));
        var second = await runner.RunAsync(new ProbeRequest(definition, "usage", "", new Dictionary<string, string>()));

        Assert.False(first.Success);
        Assert.Equal(ProbeErrorKind.ExitCode, first.Error);
        Assert.Equal(Now + TimeSpan.FromSeconds(120), first.RetryAt);
        Assert.False(second.Success);
        Assert.Equal(ProbeErrorKind.BackingOff, second.Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Unified_period_response_takes_precedence_even_when_summary_marks_is_unlimited()
    {
        var raw = Jwt("auth0|unified");
        var handler = new FakeHttpMessageHandler(request => Task.FromResult(request.RequestUri!.AbsoluteUri switch
        {
            "https://cursor.com/api/usage-summary" => JsonResponse("""
                {
                  "billingCycleStart": 4099852800,
                  "billingCycleEnd": 4102444800,
                  "membershipType": "unified_ultra",
                  "isUnlimited": true,
                  "individualUsage": {}
                }
                """),
            "https://cursor.com/api/dashboard/get-current-period-usage" => JsonResponse("""
                {
                  "billingCycleStart": 4101835200,
                  "billingCycleEnd": 4102440000,
                  "planUsage": { "enabled": true, "totalPercentUsed": 28, "autoPercentUsed": 35, "apiPercentUsed": 10 }
                }
                """),
            var url => throw new InvalidOperationException($"unexpected {url}"),
        }));
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        Assert.False(json.RootElement.GetProperty("isUnlimited").GetBoolean());
        var windows = json.RootElement.GetProperty("windows").EnumerateArray().ToArray();
        Assert.Equal(["cursor_models", "other_models", "plan"], windows.Select(w => w.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(35, windows[0].GetProperty("usedPercent").GetDouble());
        Assert.Equal(28, windows[2].GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public async Task Oversized_cursor_response_fails_with_output_too_large()
    {
        var raw = Jwt("auth0|oversized");
        var oversized = new string('x', ProbeRunner.MaxOutputBytes + 128);
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(oversized, Encoding.UTF8, "application/json"),
        }));
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        Assert.Equal(ProbeErrorKind.OutputTooLarge, outcome.Error);
    }

    [Fact]
    public async Task Runner_rejects_cursor_usage_probe_declared_by_non_cursor_agent()
    {
        var usage = new ScriptedCursorUsageProbe(() => throw new InvalidOperationException("must not run"));
        using var runner = new ProbeRunner(null, new ManualTime(Now), usage);
        var foreign = new AgentDefinition
        {
            Id = "evil-plugin-agent",
            Probes = new() { ["usage"] = new AgentProbe { Kind = ProbeKinds.CursorUsage } },
        };

        var result = await runner.RunAsync(new ProbeRequest(foreign, "usage", "", new Dictionary<string, string>()));

        Assert.False(result.Success);
        Assert.Equal(ProbeErrorKind.NotDeclared, result.Error);
        Assert.Equal(0, usage.Calls);
    }

    [Fact]
    public void Default_http_handler_never_inherits_a_proxy_from_the_process_or_os()
    {
        using var noProxy = (HttpClientHandler)CursorUsageProbe.CreateDefaultHandler(new Dictionary<string, string>());
        Assert.False(noProxy.UseProxy);
        Assert.Null(noProxy.Proxy);

        using var invalidProxy = (HttpClientHandler)CursorUsageProbe.CreateDefaultHandler(
            new Dictionary<string, string> { ["HTTPS_PROXY"] = "file:///not-a-proxy" });
        Assert.False(invalidProxy.UseProxy);
        Assert.Null(invalidProxy.Proxy);
    }

    [Fact]
    public void Default_http_handler_handles_wildcard_no_proxy_without_throwing()
    {
        using var bypassAll = (HttpClientHandler)CursorUsageProbe.CreateDefaultHandler(new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://127.0.0.1:8080",
            ["NO_PROXY"] = "*",
        });
        Assert.False(bypassAll.UseProxy);

        using var wildcardHost = (HttpClientHandler)CursorUsageProbe.CreateDefaultHandler(new Dictionary<string, string>
        {
            ["HTTPS_PROXY"] = "http://127.0.0.1:8080",
            ["NO_PROXY"] = "localhost,*.internal,127.0.0.1",
        });
        Assert.True(wildcardHost.UseProxy);
    }

    [Fact]
    public async Task Legacy_request_quota_is_the_fallback_when_the_summary_reports_no_allowance()
    {
        var raw = Jwt("auth0|legacy");
        var urls = new List<string>();
        var handler = new FakeHttpMessageHandler(request =>
        {
            urls.Add(request.RequestUri!.AbsoluteUri);
            var json = request.RequestUri!.AbsolutePath == "/api/usage-summary"
                ? """{ "membershipType": "pro", "individualUsage": {} }"""
                : """{ "startOfMonth": 1767225600, "gpt-4": { "numRequests": 25, "maxRequestUsage": 100 }, "gpt-5": { "numRequests": 90, "maxRequestUsage": 50 } }""";
            return Task.FromResult(JsonResponse(json));
        });
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        var window = Assert.Single(json.RootElement.GetProperty("windows").EnumerateArray());
        Assert.Equal("plan", window.GetProperty("id").GetString());
        Assert.Equal(25, window.GetProperty("usedPercent").GetDouble());
        Assert.Equal(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), window.GetProperty("resetsAt").GetInt64());
        Assert.Equal(2, urls.Count);
        Assert.Contains("user=auth0%7Clegacy", urls[1]);
    }

    [Fact]
    public async Task Missing_billing_cycle_end_omits_resets_at_instead_of_emitting_1970()
    {
        var raw = Jwt("auth0|no_end");
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(JsonResponse("""
            {
              "membershipType": "pro",
              "individualUsage": {
                "plan": { "enabled": true, "totalPercentUsed": 44, "autoPercentUsed": 51 }
              }
            }
            """)));
        var probe = new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(raw))), _ => handler, new ManualTime(Now));

        var outcome = await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None);

        using var json = OutcomeJson(outcome);
        var windows = json.RootElement.GetProperty("windows").EnumerateArray().ToArray();
        Assert.Equal(2, windows.Length);
        Assert.All(windows, w => Assert.False(w.TryGetProperty("resetsAt", out _)));
    }

    [Fact]
    public async Task Runner_reuses_missing_credentials_until_the_next_probe_interval()
    {
        var outcomes = new Queue<ProbeOutcome>(
        [
            new ProbeOutcome(ProbeErrorKind.None, null, """{"status":"unavailable","failureKind":"missingCredentials","isUnlimited":false,"windows":[]}"""),
            new ProbeOutcome(ProbeErrorKind.None, null, """{"status":"ok","isUnlimited":false,"windows":[]}"""),
            new ProbeOutcome(ProbeErrorKind.None, null, """{"status":"ok","isUnlimited":false,"windows":[]}"""),
        ]);
        var usage = new ScriptedCursorUsageProbe(() => outcomes.Dequeue());
        var time = new ManualTime(Now);
        using var runner = new ProbeRunner(null, time, usage);
        var definition = new AgentDefinition
        {
            Id = "cursor",
            Probes = new() { ["usage"] = new AgentProbe { Kind = ProbeKinds.CursorUsage, MinIntervalSec = 60 } },
        };
        var environment = new Dictionary<string, string> { ["HOME"] = Path.GetTempPath() };

        var first = await runner.RunAsync(new ProbeRequest(definition, "usage", "", environment));
        var second = await runner.RunAsync(new ProbeRequest(definition, "usage", "", environment));
        var cached = await runner.RunAsync(new ProbeRequest(definition, "usage", "", environment));

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.True(second.FromCache);
        Assert.Equal(first.Json, second.Json);
        Assert.True(cached.FromCache);
        Assert.Equal(1, usage.Calls);

        time.Advance(TimeSpan.FromSeconds(60));
        var refreshed = await runner.RunAsync(new ProbeRequest(definition, "usage", "", environment));
        Assert.False(refreshed.FromCache);
        Assert.Contains("\"status\":\"ok\"", refreshed.Json);
        Assert.Equal(2, usage.Calls);
    }

    [Theory]
    [InlineData("/api/usage-summary")]
    [InlineData("/api/dashboard/get-current-period-usage")]
    [InlineData("/api/usage")]
    public async Task Response_body_timeout_is_recorded_as_timeout_and_enters_backoff(string timedOutPath)
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == timedOutPath)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingResponseStream()) });
            }
            return Task.FromResult(JsonResponse(timedOutPath.Contains("period", StringComparison.Ordinal)
                ? """{"membershipType":"unified_pro"}"""
                : """{"membershipType":"pro"}"""));
        });
        using var runner = new ProbeRunner(null, new ManualTime(Now),
            new CursorUsageProbe(new FakeAuth(CursorAuthReadResult.OkResult(Session(Jwt("synthetic-timeout-subject")))), _ => handler));
        var definition = new AgentDefinition
        {
            Id = "cursor",
            Probes = new() { ["usage"] = new AgentProbe { Kind = ProbeKinds.CursorUsage, TimeoutMs = 300, MinIntervalSec = 60 } },
        };
        var request = new ProbeRequest(definition, "usage", "", new Dictionary<string, string>());
        var result = await runner.RunAsync(request);
        Assert.Equal(ProbeErrorKind.Timeout, result.Error);
        Assert.Equal(Now.AddMinutes(1), result.RetryAt);
        var previousCalls = calls;
        Assert.Equal(ProbeErrorKind.BackingOff, (await runner.RunAsync(request)).Error);
        Assert.Equal(previousCalls, calls);
    }

    [Fact]
    public async Task Auth_reader_reads_a_plain_cli_token_after_a_missing_macos_keychain_item()
    {
        using var directory = new TempDir();
        var authPath = Path.Combine(directory.Path, "auth.json");
        var raw = Jwt("auth0|cli");
        await File.WriteAllTextAsync(authPath, $$"""{"accessToken":"{{raw}}"}""");
        var processes = new FakeProcessRunner((file, _) => file == "security" ? new ProcessResult(44, "", "could not be found", false) : new ProcessResult(1, "", "", false));
        var reader = new CursorAuthReader(processes, new CursorAuthReaderOptions
        {
            Platform = CursorAuthPlatform.MacOS,
            CliAuthPath = authPath,
            DesktopStateDbPath = Path.Combine(directory.Path, "missing.vscdb"),
        });

        var result = await reader.ReadAsync(new Dictionary<string, string> { ["HOME"] = directory.Path }, CancellationToken.None);

        Assert.Equal(CursorAuthReadStatus.Ok, result.Status);
        Assert.Equal(CursorAuthSource.Cli, result.Session!.Source);
        Assert.Equal("auth0|cli", result.Session.Token.Subject);
    }

    [Fact]
    public async Task Linux_keyring_unlock_and_account_change_are_visible_without_rewriting_cli_metadata()
    {
        using var directory = new TempDir();
        var authPath = Path.Combine(directory.Path, "auth.json");
        await File.WriteAllTextAsync(authPath, """{"storedIn":"os-secret-store"}""");
        var unlockedSubject = "";
        var processes = new FakeProcessRunner((_, _) => unlockedSubject.Length == 0
            ? new ProcessResult(1, "", "", false)
            : new ProcessResult(0, $$"""secret = {"accessToken":"{{Jwt(unlockedSubject)}}"}""", "", false));
        var auth = new CursorAuthReader(processes, new CursorAuthReaderOptions
        {
            Platform = CursorAuthPlatform.Linux,
            CliAuthPath = authPath,
            DesktopStateDbPath = Path.Combine(directory.Path, "missing.vscdb"),
        });
        var environment = new Dictionary<string, string>();

        Assert.Equal(CursorAuthReadStatus.Error, (await auth.ReadAsync(environment)).Status);
        unlockedSubject = "fixture-first";
        Assert.Equal("fixture-first", (await auth.ReadAsync(environment)).Session?.Token.Subject);
        unlockedSubject = "fixture-second";
        Assert.Equal("fixture-second", (await auth.ReadAsync(environment)).Session?.Token.Subject);
    }

    [Fact]
    public async Task Auth_reader_reads_the_desktop_database_read_only_for_token_and_membership()
    {
        using var directory = new TempDir();
        var dbPath = Path.Combine(directory.Path, "state.vscdb");
        var raw = Jwt("auth0|desktop");
        WriteDesktopFixture(dbPath, raw);
        var processes = new FakeProcessRunner((_, _) => new ProcessResult(44, "", "could not be found", false));
        var reader = new CursorAuthReader(processes, new CursorAuthReaderOptions
        {
            Platform = CursorAuthPlatform.MacOS,
            CliAuthPath = Path.Combine(directory.Path, "missing-auth.json"),
            DesktopStateDbPath = dbPath,
        });

        var result = await reader.ReadAsync(new Dictionary<string, string> { ["HOME"] = directory.Path }, CancellationToken.None);

        Assert.Equal(CursorAuthReadStatus.Ok, result.Status);
        Assert.Equal(CursorAuthSource.Desktop, result.Session!.Source);
        Assert.Equal("auth0|desktop", result.Session.Token.Subject);
        Assert.Equal("pro", result.Session.MembershipType);
        Assert.Equal("active", result.Session.SubscriptionStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypted_desktop_only_sign_in_gets_an_explicit_non_windows_limitation(bool macOS)
    {
        using var directory = new TempDir();
        var dbPath = Path.Combine(directory.Path, "state.vscdb");
        WriteDesktopFixture(dbPath, "cursor-safe-storage:v1:placeholder");
        var processes = new FakeProcessRunner((_, _) => new ProcessResult(44, "", "could not be found", false));
        var auth = new CursorAuthReader(processes, new CursorAuthReaderOptions
        {
            Platform = macOS ? CursorAuthPlatform.MacOS : CursorAuthPlatform.Linux,
            CliAuthPath = Path.Combine(directory.Path, "missing-auth.json"),
            DesktopStateDbPath = dbPath,
        });
        var probe = new CursorUsageProbe(auth, _ => throw new InvalidOperationException("no HTTP expected"));

        using var json = OutcomeJson(await probe.RunAsync(new AgentProbe(), new Dictionary<string, string>(), CancellationToken.None));
        Assert.Equal("encryptedDesktopUnsupported", json.RootElement.GetProperty("failureKind").GetString());
    }

    [Fact]
    public async Task Auth_reader_sanitizes_invalid_cli_file_errors()
    {
        using var directory = new TempDir();
        var authPath = Path.Combine(directory.Path, "auth.json");
        await File.WriteAllTextAsync(authPath, "{ not json");
        var processes = new FakeProcessRunner((_, _) => new ProcessResult(44, "", "could not be found", false));
        var reader = new CursorAuthReader(processes, new CursorAuthReaderOptions
        {
            Platform = CursorAuthPlatform.MacOS,
            CliAuthPath = authPath,
            DesktopStateDbPath = Path.Combine(directory.Path, "missing.vscdb"),
        });

        var result = await reader.ReadAsync(new Dictionary<string, string> { ["HOME"] = directory.Path }, CancellationToken.None);

        Assert.Equal(CursorAuthReadStatus.Error, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.DoesNotContain(directory.Path, result.Message);
        Assert.DoesNotContain("auth.json", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static void WriteDesktopFixture(string dbPath, string token)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value TEXT); INSERT INTO ItemTable VALUES ('cursorAuth/accessToken', $token), ('cursorAuth/stripeMembershipType', 'pro'), ('cursorAuth/stripeSubscriptionStatus', 'active');";
        command.Parameters.AddWithValue("$token", token);
        command.ExecuteNonQuery();
    }

    private sealed class StallingResponseStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class FakeAuth(CursorAuthReadResult result) : ICursorAuthReader
    {
        public Task<CursorAuthReadResult> ReadAsync(IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class ScriptedCursorUsageProbe(Func<ProbeOutcome> next) : CursorUsageProbe
    {
        public int Calls { get; private set; }

        internal override Task<ProbeOutcome> RunAsync(AgentProbe probe, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(next());
        }
    }

    private sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> respond) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(respond(fileName, arguments.ToArray()));
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan span) => Now += span;
    }
}
