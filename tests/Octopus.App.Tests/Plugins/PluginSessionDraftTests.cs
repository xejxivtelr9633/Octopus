using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>Validation and end-to-end plugin-host tests for <c>sessions.appendDraft</c> and <c>agents.sessions.draft</c>.</summary>
public sealed class PluginSessionDraftTests
{
    private static byte[] MakePng(int width, int height)
    {
        var bytes = new byte[33];
        // PNG signature
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(bytes);
        // IHDR length = 13
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), (uint)height);
        bytes[24] = 8; // bit depth
        bytes[25] = 6; // RGBA
        return bytes;
    }

    private static byte[] MakeJpeg(int width, int height)
    {
        var bytes = new byte[15];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8; // SOI
        bytes[2] = 0xFF;
        bytes[3] = 0xC0; // SOF0
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 9); // length
        bytes[6] = 8; // precision
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(9, 2), (ushort)width);
        bytes[11] = 3; // components
        bytes[13] = 0xFF;
        bytes[14] = 0xD9; // EOI
        return bytes;
    }

    private static byte[] MakeWebPExtended(int width, int height)
    {
        var bytes = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(bytes, 8);
        Encoding.ASCII.GetBytes("VP8X").CopyTo(bytes, 12);
        var w = width - 1;
        var h = height - 1;
        bytes[24] = (byte)(w & 0xFF);
        bytes[25] = (byte)((w >> 8) & 0xFF);
        bytes[26] = (byte)((w >> 16) & 0xFF);
        bytes[27] = (byte)(h & 0xFF);
        bytes[28] = (byte)((h >> 8) & 0xFF);
        bytes[29] = (byte)((h >> 16) & 0xFF);
        return bytes;
    }

    [Fact]
    public void Validator_AcceptsPngJpegWebP_AndRejectsInvalidMimeSvgOrPixelBombs()
    {
        var png = SessionDraftValidator.ValidateImageAttachment(
            MakePng(320, 200),
            declaredMimeType: "image/png",
            label: "Window shot",
            contextText: "Window: Safari\nURL: https://example.com",
            contextSource: "https://example.com",
            contextBadge: "OCR");
        Assert.Equal("image", png.Kind);
        Assert.Equal("image/png", png.MimeType);
        Assert.Equal("Window shot", png.DisplayName);
        Assert.Equal("OCR", png.ContextBadge);
        Assert.Contains("Safari", png.TextContent);

        Assert.True(SessionDraftValidator.TryInspectImage(MakeJpeg(640, 480), out var jpegMime, out var jw, out var jh));
        Assert.Equal("image/jpeg", jpegMime);
        Assert.Equal((640, 480), (jw, jh));

        Assert.True(SessionDraftValidator.TryInspectImage(MakeWebPExtended(1024, 768), out var webpMime, out var ww, out var wh));
        Assert.Equal("image/webp", webpMime);
        Assert.Equal((1024, 768), (ww, wh));

        var svgBytes = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        var svgErr = Assert.Throws<PluginApiException>(() =>
            SessionDraftValidator.ValidateImageAttachment(svgBytes, "image/svg+xml", "bad.svg", null, null, null));
        Assert.Equal("InvalidArgument", svgErr.Code);

        var mismatchErr = Assert.Throws<PluginApiException>(() =>
            SessionDraftValidator.ValidateImageAttachment(MakePng(10, 10), "image/jpeg", "wrong", null, null, null));
        Assert.Equal("InvalidArgument", mismatchErr.Code);

        var bombErr = Assert.Throws<PluginApiException>(() =>
            SessionDraftValidator.ValidateImageAttachment(MakePng(10_000, 10_000), "image/png", "bomb.png", null, null, null));
        Assert.Equal("TooLarge", bombErr.Code);

        var oversizedContext = new string('a', SessionDraftValidator.MaxContextTextBytes + 16);
        var ctxErr = Assert.Throws<PluginApiException>(() =>
            SessionDraftValidator.ValidateContextAttachment("Log", oversizedContext, null, null, null));
        Assert.Equal("TooLarge", ctxErr.Code);
    }

    private static async Task<(PluginManager Manager, PluginHost Host)> InstallDraftPluginAsync(
        string id,
        string mainJs,
        bool grantDraft = true)
    {
        var paths = AppHost.Get<PluginPaths>();
        var directory = paths.PackageDirectoryOf(id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "name": "{{id}}",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "activation": ["onStartup"],
              "permissions": {
                "agents": { "sessions": ["read", "draft"] }
              }
            }
            """);
        File.WriteAllText(Path.Combine(directory, "main.js"), mainJs);
        var grants = new Dictionary<string, string> { ["agents.sessions.read"] = "granted" };
        if (grantDraft) grants["agents.sessions.draft"] = "granted";
        AppHost.Get<IPluginStateStore>().Update(d => d.Plugins[id] = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = "1.0.0",
            Grants = grants,
        });
        var manager = AppHost.Get<PluginManager>();
        await manager.StartAsync();
        var host = manager.Find(id) ?? throw new InvalidOperationException($"Plugin {id} failed to start.");
        return (manager, host);
    }

    private static (Project Project, ProjectItem Item, AgentGuiTabViewModel Vm) OpenLocalGuiAgent(bool supportsImages)
    {
        var dir = Directory.CreateTempSubdirectory("octopus-session-draft-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var item = new ProjectItem
        {
            Id = "draft_agent_" + Guid.NewGuid().ToString("N"),
            Kind = ProjectItemKind.Agent,
            Title = "Draft Agent",
            AgentId = "claude",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, item, activate: true);
        var tabs = AppHost.Get<ITabContentRegistry>();
        _ = tabs.GetOrCreate(project, item);
        var vm = tabs.GetOpenAgentGuis().Single(v => string.Equals(((Octopus.App.Collab.ICollabSessionBridge)v).ItemId, item.Id, StringComparison.Ordinal));
        vm.Composer.UpdateFromSession(
            new AcpInitializeResult
            {
                AgentCapabilities = new AcpAgentCapabilities
                {
                    PromptCapabilities = new AcpPromptCapabilities
                    {
                        Image = supportsImages,
                        EmbeddedContext = true,
                    },
                },
            },
            modes: null,
            models: null,
            configOptions: [],
            commands: []);
        return (project, item, vm);
    }

    private static string LogText(PluginHost host) => string.Join('\n', host.Log.Select(e => e.Text));

    [AvaloniaFact, FreshApp]
    public async Task AppendDraft_PreservesExistingDraft_SupportsPathAndBytes_AndRemovesContextAtomically()
    {
        var (project, item, vm) = OpenLocalGuiAgent(supportsImages: true);
        vm.InputText = "Existing question";
        vm.AddAttachment(new AcpPromptAttachment { Kind = "file", Path = Path.Combine(project.Path, "README.md"), DisplayName = "README.md" });

        const string pluginId = "test.sessiondraft.happy";
        var paths = AppHost.Get<PluginPaths>();
        var filesDir = paths.FilesDirectoryOf(pluginId);
        Directory.CreateDirectory(filesDir);
        var pngPath = Path.Combine(filesDir, "capture.png");
        File.WriteAllBytes(pngPath, MakePng(120, 80));
        var escapedPath = JsonValue.Create(pngPath)!.ToJsonString();

        var mainJs = $$"""
            import { sessions } from 'octopus';
            export async function activate() {
              const list = await sessions.list();
              const target = list.find(s => s.itemId === '{{item.Id}}');
              console.log('caps:' + target.supportsImageAttachments + ':' + target.supportsDraft);
              const res = await sessions.appendDraft({
                targetPolicy: 'mostRecent',
                text: 'Check the highlighted button',
                attachments: [
                  {
                    kind: 'image',
                    path: {{escapedPath}},
                    label: 'Safari Capture',
                    context: {
                      source: 'https://localhost:5173',
                      badge: 'OCR',
                      text: 'Submit button returns 500'
                    }
                  },
                  {
                    kind: 'image',
                    bytes: Uint8Array.fromBase64({{JsonValue.Create(Convert.ToBase64String(MakePng(32, 32)))!.ToJsonString()}}),
                    label: 'Memory Shot'
                  },
                  {
                    kind: 'context',
                    label: 'Console',
                    source: 'DevTools',
                    text: 'TypeError: cannot read property id'
                  }
                ],
                focus: true
              });
              console.log('result:' + JSON.stringify(res));
            }
            """;

        var (_, host) = await InstallDraftPluginAsync(pluginId, mainJs, grantDraft: true);

        var logs = LogText(host);
        Assert.Contains("caps:true:true", logs);
        Assert.Contains($"\"itemId\":\"{item.Id}\"", logs);
        Assert.Contains("\"preservedExistingDraft\":true", logs);

        // Existing prompt text and file attachment stayed intact; nothing was auto-sent.
        Assert.Equal("Existing question\nCheck the highlighted button", vm.InputText);
        Assert.Equal(4, vm.Attachments.Count);
        Assert.Equal("README.md", vm.Attachments[0].Label);

        var imageChip = vm.Attachments[1];
        Assert.Equal("Safari Capture", imageChip.Label);
        Assert.True(imageChip.HasContext);
        Assert.Equal("OCR", imageChip.ContextBadge);
        Assert.Contains("Submit button returns 500", imageChip.Tooltip);

        var bytesChip = vm.Attachments[2];
        Assert.Equal("Memory Shot", bytesChip.Label);
        Assert.False(bytesChip.HasContext);

        var contextChip = vm.Attachments[3];
        Assert.Equal("Console", contextChip.Label);
        Assert.True(contextChip.HasContext);

        // Removing the capture chip removes its bound context atomically.
        imageChip.RemoveChipCommand!.Execute(null);
        Assert.Equal(3, vm.Attachments.Count);
        Assert.DoesNotContain(vm.Attachments, c => c.Label == "Safari Capture");
    }

    [AvaloniaFact, FreshApp]
    public async Task AppendDraft_EnforcesPermission_PathSandbox_AndImageCapability()
    {
        var (_, _, vm) = OpenLocalGuiAgent(supportsImages: false);
        vm.InputText = "Do not touch";

        // 1. Missing agents.sessions.draft permission is denied.
        var (_, deniedHost) = await InstallDraftPluginAsync(
            "test.sessiondraft.denied",
            """
            import { sessions } from 'octopus';
            export async function activate() {
              try {
                await sessions.appendDraft({ text: 'blocked' });
              } catch (e) {
                console.log('denied:' + e.code);
              }
            }
            """,
            grantDraft: false);
        Assert.Contains("denied:PermissionDenied", LogText(deniedHost));
        Assert.Equal("Do not touch", vm.InputText);

        // 2. Reading an unauthorized path outside plugin dataDir is denied.
        var outsideFile = Path.Combine(Path.GetTempPath(), $"octopus-outside-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(outsideFile, MakePng(16, 16));
        try
        {
            var (_, sandboxHost) = await InstallDraftPluginAsync(
                "test.sessiondraft.sandbox",
                $$"""
                import { sessions } from 'octopus';
                export async function activate() {
                  try {
                    await sessions.appendDraft({
                      targetPolicy: 'mostRecent',
                      attachments: [{ kind: 'image', path: {{JsonValue.Create(outsideFile)!.ToJsonString()}} }]
                    });
                  } catch (e) {
                    console.log('sandbox:' + e.code);
                  }
                }
                """,
                grantDraft: true);
            Assert.Contains("sandbox:PermissionDenied", LogText(sandboxHost));
            Assert.Empty(vm.Attachments);
        }
        finally
        {
            try { File.Delete(outsideFile); } catch (IOException) { }
        }

        // 3. Session without image support rejects image attachments via bytes without modifying draft.
        var b64 = Convert.ToBase64String(MakePng(20, 20));
        var (_, unsupportedHost) = await InstallDraftPluginAsync(
            "test.sessiondraft.unsupported",
            $$"""
            import { sessions } from 'octopus';
            export async function activate() {
              try {
                await sessions.appendDraft({
                  targetPolicy: 'mostRecent',
                  text: 'Should not be appended on error',
                  attachments: [{ kind: 'image', bytes: Uint8Array.fromBase64({{JsonValue.Create(b64)!.ToJsonString()}}) }]
                });
              } catch (e) {
                console.log('unsupported:' + e.code);
              }
            }
            """,
            grantDraft: true);
        Assert.Contains("unsupported:Unsupported", LogText(unsupportedHost));
        Assert.Equal("Do not touch", vm.InputText);
        Assert.Empty(vm.Attachments);
    }
}
