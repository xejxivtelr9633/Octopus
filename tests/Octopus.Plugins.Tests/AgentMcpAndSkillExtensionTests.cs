using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class AgentMcpAndSkillExtensionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-agent-ext-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void ManifestReader_Parses_Mcp_AgentHooks_ContextProviders_Skills_And_Permissions()
    {
        var manifest = """
            {
              "schema": 1,
              "id": "acme.agent-pro",
              "name": "Agent Pro",
              "version": "1.0.0",
              "description": "Full Agent & MCP extension test plugin.",
              "publisher": "acme",
              "engines": { "api": 0 },
              "main": "main.js",
              "permissions": {
                "mcp": { "tools": true, "servers": true },
                "agents": {
                  "launchHooks": true,
                  "context": true,
                  "approval": true,
                  "sessions": ["read", "draft", "control"]
                }
              },
              "contributes": {
                "skills": [
                  { "id": "acme.agent-pro.review", "name": "acme-review", "description": "Review skill", "path": "skills/review" }
                ],
                "mcpTools": [
                  {
                    "id": "acme.agent-pro.lookup",
                    "name": "acme_lookup",
                    "description": "Lookup internal docs",
                    "agents": ["claude", "codex"],
                    "when": "hasProject",
                    "inputSchema": { "type": "object", "properties": { "q": { "type": "string" } }, "required": ["q"] }
                  }
                ],
                "mcpServers": [
                  {
                    "id": "acme.agent-pro.static-http",
                    "name": "acme-docs",
                    "transport": "http",
                    "url": "https://mcp.example.com/docs",
                    "headers": { "X-Team": "core" }
                  },
                  {
                    "id": "acme.agent-pro.dyn-server",
                    "name": "acme-dynamic",
                    "transport": "http",
                    "dynamic": true
                  }
                ],
                "launchContributors": [
                  { "id": "acme.agent-pro.launch", "title": "Launch Hook" }
                ],
                "contextProviders": [
                  { "id": "acme.agent-pro.jira", "trigger": "@jira", "title": "Jira Issues", "icon": "lucide:ticket" }
                ],
                "approvalHooks": [
                  { "id": "acme.agent-pro.guard", "title": "Guardrail" }
                ]
              }
            }
            """;

        var dir = Package.Write(
            Path.Combine(_root, "acme.agent-pro"),
            manifest,
            ("main.js", "export function activate() {}"),
            ("skills/review/SKILL.md", "---\nname: acme-review\ndescription: Review\n---\n# Review"));

        var result = PluginManifestReader.ReadPackage(dir, PluginSource.File, requireDirectoryName: true);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);

        var m = result.Manifest!;
        var reqs = m.Permissions.Requests.ToDictionary(r => r.Key);
        Assert.Equal(PermissionRisk.Medium, reqs["mcp.tools"].Risk);
        Assert.Equal(PermissionRisk.High, reqs["mcp.servers"].Risk);
        Assert.Equal(PermissionRisk.High, reqs["agents.launchHooks"].Risk);
        Assert.Equal(PermissionRisk.Medium, reqs["agents.sessions.read"].Risk);
        Assert.Equal(PermissionRisk.Medium, reqs["agents.sessions.draft"].Risk);
        Assert.Equal(PermissionRisk.High, reqs["agents.sessions.control"].Risk);
        Assert.Equal(PermissionRisk.Medium, reqs["agents.context"].Risk);
        Assert.Equal(PermissionRisk.High, reqs["agents.approval"].Risk);

        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("mcp.tools"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("mcp.servers"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.launchHooks"));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.read"));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.draft"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.control"));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.context"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.approval"));

        var c = m.Contributes;
        Assert.Single(c.Skills);
        Assert.Single(c.McpTools);
        Assert.Equal(2, c.McpServers.Count);
        Assert.Single(c.LaunchContributors);
        Assert.Equal("jira", Assert.Single(c.ContextProviders).Trigger);
        Assert.Single(c.ApprovalHooks);
    }

    [Fact]
    public void BuiltinPluginDevelopmentSkill_And_Templates_AreValid_And_UpToDate()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var skillRoot = Path.Combine(repoRoot, "src", "Octopus.App", "BuiltinSkills", "octopus-plugin");

        var skillMd = File.ReadAllText(Path.Combine(skillRoot, "SKILL.md"));
        var apiMd = File.ReadAllText(Path.Combine(skillRoot, "references", "api.md"));
        var permMd = File.ReadAllText(Path.Combine(skillRoot, "references", "permissions.md"));

        Assert.Contains("mcp.registerTool", apiMd);
        Assert.Contains("mcp.registerServer", apiMd);
        Assert.Contains("registerLaunchContributor", apiMd);
        Assert.Contains("registerContextProvider", apiMd);
        Assert.Contains("registerApprovalHook", apiMd);
        Assert.Contains("sessions.sendPrompt", apiMd);
        Assert.Contains("sessions.appendDraft", apiMd);
        Assert.Contains("statusBar.create", apiMd);
        Assert.Contains("terminal.selection", apiMd);
        Assert.Contains("contributes.skills", skillMd);
        Assert.Contains("mcp.tools", permMd);
        Assert.Contains("agents.sessions.draft", permMd);
        Assert.Contains("agents.sessions.control", permMd);

        // Validate both updated templates parse cleanly as valid plugin packages (zero errors).
        var agentTemplateDir = Path.Combine(skillRoot, "templates", "agent-mcp-tools");
        var agentResult = PluginManifestReader.ReadPackage(agentTemplateDir, PluginSource.File, requireDirectoryName: false);
        Assert.True(agentResult.IsValid, string.Join("\n", agentResult.Issues));
        Assert.DoesNotContain(agentResult.Issues, i => i.Severity == IssueSeverity.Error);

        var themeTemplateDir = Path.Combine(skillRoot, "templates", "theme-pack");
        var themeResult = PluginManifestReader.ReadPackage(themeTemplateDir, PluginSource.File, requireDirectoryName: false);
        Assert.True(themeResult.IsValid, string.Join("\n", themeResult.Issues));
        Assert.DoesNotContain(themeResult.Issues, i => i.Severity == IssueSeverity.Error);
    }
}
