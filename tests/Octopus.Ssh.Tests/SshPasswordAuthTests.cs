using Octopus.Platform;

namespace Octopus.Ssh.Tests;

public sealed class SshPasswordAuthTests
{
    [Fact]
    public void SshAskPassSession_creates_helper_and_cleans_up_without_putting_password_in_script_file()
    {
        const string secret = "p@ss!word%2026&secret";
        string scriptPath;
        using (var session = new SshAskPassSession(secret))
        {
            scriptPath = session.ScriptPath;
            Assert.True(File.Exists(scriptPath));
            var scriptBody = File.ReadAllText(scriptPath);
            Assert.DoesNotContain(secret, scriptBody, StringComparison.Ordinal);

            var env = session.BuildEnvironment();
            Assert.Equal(scriptPath, env["SSH_ASKPASS"]);
            Assert.Equal("force", env["SSH_ASKPASS_REQUIRE"]);
            Assert.Equal(secret, env[SshAskPassSession.SecretEnvVar]);
        }

        Assert.False(File.Exists(scriptPath));
    }

    [Fact]
    public async Task SshHostTester_TestWithPasswordAsync_passes_password_via_askpass_env_not_cli_args()
    {
        var ct = TestContext.Current.CancellationToken;
        const string secret = "my-lan-secret!";
        var runner = new FakeSshRunner((args, env) =>
        {
            Assert.DoesNotContain(args, a => a.Contains(secret, StringComparison.Ordinal));
            Assert.Contains("BatchMode=no", args);
            Assert.Contains("NumberOfPasswordPrompts=1", args);
            Assert.NotNull(env);
            Assert.Equal("force", env!["SSH_ASKPASS_REQUIRE"]);
            Assert.Equal(secret, env[SshAskPassSession.SecretEnvVar]);
            return new ProcessResult(0, "", "", false);
        });

        var tester = new SshHostTester(runner);
        var draft = new SshHostDraft("192.168.0.3", HostName: "192.168.0.3", User: "CaIam1Tas");

        // Pubkey/agent default arguments remain untouched (BatchMode=yes).
        Assert.Contains("BatchMode=yes", SshHostTester.Arguments(draft));

        var result = await tester.TestWithPasswordAsync(draft, secret, ct);
        Assert.Equal(SshTestOutcome.Connected, result.Outcome);
    }

    [Fact]
    public async Task SshFolderBrowser_prompts_on_auth_failure_retries_wrong_password_and_respects_keychain_opt_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var secretStore = new MemorySecretStore();
        var credentials = new SshCredentialStore(secretStore);

        var attempts = 0;
        var runner = new FakeSshRunner((args, env) =>
        {
            attempts++;
            if (env is null || !env.TryGetValue(SshAskPassSession.SecretEnvVar, out var pwd))
            {
                return new ProcessResult(255, "", "Permission denied (publickey,password).", false);
            }

            Assert.DoesNotContain(args, a => a.Contains(pwd, StringComparison.Ordinal));
            if (!string.Equals(pwd, "correct-pw", StringComparison.Ordinal))
            {
                return new ProcessResult(255, "", "Permission denied, please try again.", false);
            }

            return new ProcessResult(0, "/home/dev\n---OCTOPUS-BROWSE---\nprojects/\n", "", false);
        });

        var promptRequests = new List<SshPasswordPromptRequest>();
        var responses = new Queue<SshPasswordPromptResult?>([
            new SshPasswordPromptResult("wrong-pw", SaveInKeychain: false),
            new SshPasswordPromptResult("correct-pw", SaveInKeychain: true),
        ]);
        var prompter = new DelegatePrompter(req =>
        {
            promptRequests.Add(req);
            return Task.FromResult(responses.Dequeue());
        });

        var browser = new SshFolderBrowser(
            "192.168.0.3",
            runner,
            SshCommands.Unattended,
            credentials: credentials,
            passwordPrompter: prompter,
            hostInfo: new SshHost("192.168.0.3", "192.168.0.3", "CaIam1Tas", 22, null, null));

        var page = await browser.BrowseAsync("~", cancellationToken: ct);
        Assert.Equal("/home/dev", page.CurrentPath);
        Assert.Single(page.Entries);
        Assert.Equal("projects", page.Entries[0].Name);

        // Prompted twice: initial attempt + retry with error after wrong password.
        Assert.Equal(2, promptRequests.Count);
        Assert.False(promptRequests[0].IsRetry);
        Assert.True(promptRequests[1].IsRetry);
        Assert.False(string.IsNullOrWhiteSpace(promptRequests[1].ErrorMessage));
        Assert.Equal("CaIam1Tas", promptRequests[0].User);

        // Keychain saved only after successful auth with SaveInKeychain=true; clear removes it cleanly.
        Assert.True(await credentials.HasSavedPasswordAsync("192.168.0.3", ct));
        Assert.Equal("correct-pw", await secretStore.GetAsync(SshCredentialStore.SecretService, "192.168.0.3", ct));

        await credentials.ClearSavedPasswordAsync("192.168.0.3", ct);
        Assert.False(await credentials.HasSavedPasswordAsync("192.168.0.3", ct));
        Assert.Null(await credentials.TryGetPasswordAsync("192.168.0.3", ct));
    }

    [Fact]
    public async Task SshFolderBrowser_cancels_cleanly_when_user_dismisses_password_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = new FakeSshRunner((_, _) => new ProcessResult(255, "", "Permission denied (publickey,password).", false));
        var prompter = new DelegatePrompter(_ => Task.FromResult<SshPasswordPromptResult?>(null));
        var browser = new SshFolderBrowser("192.168.0.3", runner, SshCommands.Unattended, passwordPrompter: prompter);

        await Assert.ThrowsAsync<OperationCanceledException>(() => browser.BrowseAsync("~", cancellationToken: ct));
    }

    private sealed class DelegatePrompter(Func<SshPasswordPromptRequest, Task<SshPasswordPromptResult?>> handler) : ISshPasswordPrompter
    {
        public Task<SshPasswordPromptResult?> PromptAsync(SshPasswordPromptRequest request, CancellationToken cancellationToken = default) =>
            handler(request);
    }

    private sealed class FakeSshRunner(Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(arguments.ToList(), environment));

        public Task<ProcessResult> RunWithInputAsync(
            string fileName,
            IEnumerable<string> arguments,
            ReadOnlyMemory<byte> input,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(arguments.ToList(), null));

        public Task<ProcessResult> RunWithInputStreamAsync(
            string fileName,
            IEnumerable<string> arguments,
            Stream input,
            IProgress<long>? bytesWritten = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(arguments.ToList(), null));
    }
}
