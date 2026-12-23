using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class ChannelPluginEngineTests
{
    [Fact]
    public void ManifestReader_ParsesChannelContributionAuthCapabilitiesAndPermissions()
    {
        var json = """
        {
          "schema": 1,
          "id": "acme.telegram",
          "name": "Telegram Channel",
          "version": "1.0.0",
          "engines": { "api": 0 },
          "main": "main.js",
          "activation": ["onChannel:telegram"],
          "permissions": {
            "channels": true,
            "net": {
              "hosts": ["api.telegram.org"],
              "sockets": ["ws.example.com"],
              "requestsPerMinute": 180
            }
          },
          "contributes": {
            "channels": [
              {
                "id": "telegram",
                "title": "Telegram",
                "icon": "lucide:send",
                "description": "Telegram Bot API",
                "auth": {
                  "kind": "form",
                  "fields": [
                    {
                      "key": "token",
                      "type": "secret",
                      "label": "Bot Token",
                      "placeholder": "123456:ABC...",
                      "help": "Get from @BotFather",
                      "helpUrl": "https://t.me/BotFather"
                    }
                  ]
                },
                "capabilities": {
                  "conversations": ["dm", "group"],
                  "ingress": "poll",
                  "text": { "format": "telegram-html", "maxLength": 4096 },
                  "streaming": {
                    "mode": "draft",
                    "update": "full",
                    "minIntervalMs": 1000,
                    "groupMinIntervalMs": 3000,
                    "maxUpdates": 200,
                    "maxDurationSec": 540,
                    "idleExpireSec": 25
                  },
                  "deliveryReceipts": "confirmed",
                  "ackDeadlineMs": 3000,
                  "typing": true,
                  "edit": true,
                  "delete": true,
                  "replyTo": true,
                  "reactions": true,
                  "buttons": { "callback": true, "maxPerRow": 3 },
                  "media": {
                    "inbound": ["image", "file", "audio"],
                    "outbound": ["image", "file"],
                    "maxUploadBytes": 52428800,
                    "maxDownloadBytes": 20971520
                  },
                  "voice": "audio",
                  "mentions": true,
                  "proactive": "any",
                  "replyWindowSec": 0
                }
              }
            ]
          }
        }
        """;

        var result = PluginManifestReader.Parse(json, packageDirectory: null, PluginSource.File);
        Assert.NotNull(result.Manifest);
        Assert.DoesNotContain(result.Issues, i => i.Severity == IssueSeverity.Error);

        var manifest = result.Manifest!;
        Assert.Contains("onChannel:telegram", manifest.Activation);
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "channels" && r.Risk == PermissionRisk.High);
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "net" && r.Details.Contains("api.telegram.org"));
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "net.sockets" && r.Details.Contains("ws.example.com"));
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "net.budget" && r.Details.Contains("180"));

        var ch = Assert.Single(manifest.Contributes.Channels);
        Assert.Equal("telegram", ch.Id);
        Assert.Equal("form", ch.Auth.Kind);
        var field = Assert.Single(ch.Auth.Fields);
        Assert.Equal("token", field.Key);
        Assert.Equal("secret", field.Type);
        Assert.Equal(ChannelTextFormats.TelegramHtml, ch.Capabilities.Text.Format);
        Assert.Equal("draft", ch.Capabilities.Streaming.Mode);
        Assert.Equal(25, ch.Capabilities.Streaming.IdleExpireSec);
        Assert.Equal(3000, ch.Capabilities.Streaming.GroupMinIntervalMs);
        Assert.True(ch.Capabilities.Buttons.Callback);
        Assert.Equal(52428800, ch.Capabilities.Media.MaxUploadBytes);
    }

    [Fact]
    public void SocketModule_EnforcesWssAndAllowedHosts()
    {
        // Rejects non-wss for remote hosts
        Assert.Throws<PluginApiException>(() =>
            SocketModule.ParseSocketUrl("ws://open.feishu.cn/ws", ["open.feishu.cn"]));

        // Rejects undeclared hosts
        var denied = Assert.Throws<PluginApiException>(() =>
            SocketModule.ParseSocketUrl("wss://evil.example.com/ws", ["open.feishu.cn"]));
        Assert.Equal("PermissionDenied", denied.Code);

        // Allows wss for declared host
        var ok = SocketModule.ParseSocketUrl("wss://open.feishu.cn/ws", ["open.feishu.cn"]);
        Assert.Equal("open.feishu.cn", ok.Host);

        // Allows ws://localhost only when localhost is explicitly listed
        var local = SocketModule.ParseSocketUrl("ws://localhost:12345/ws", ["localhost"]);
        Assert.Equal("localhost", local.Host);
    }

    [Fact]
    public void CryptoModule_DecryptsAesCbcAndAesEcb()
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.KeySize = 128;
        aes.GenerateKey();
        aes.GenerateIV();
        var plain = "Hello Octopus Channel!"u8.ToArray();

        var cbcCipher = aes.EncryptCbc(plain, aes.IV, System.Security.Cryptography.PaddingMode.PKCS7);
        var cbcOut = CryptoModule.AesCbcDecryptBytes(aes.Key, aes.IV, cbcCipher, pkcs7BlockSize: 16);
        Assert.Equal(plain, cbcOut);

        var ecbCipher = aes.EncryptEcb(plain, System.Security.Cryptography.PaddingMode.PKCS7);
        var ecbOut = CryptoModule.AesEcbDecryptBytes(aes.Key, ecbCipher);
        Assert.Equal(plain, ecbOut);
    }

    [Fact]
    public void PluginGrants_TreatsNetSocketsAsListScopedPreventingSilentEscalation()
    {
        var manifest = PluginManifestReader.Parse("""
        {
          "schema": 1,
          "id": "acme.sock",
          "name": "Sock",
          "version": "1.0.0",
          "engines": { "api": 0 },
          "main": "main.js",
          "permissions": {
            "channels": true,
            "net": { "sockets": ["a.example.com", "*.evil.example"] }
          }
        }
        """, null, PluginSource.File).Manifest!;

        var record = new PluginRecord
        {
            ScopedGrants =
            [
                new PluginPermissionGrant("channels", "granted", null, null),
                new PluginPermissionGrant("net.sockets", null, ["a.example.com"], null),
            ],
        };

        var grants = new PluginGrants(manifest, record, builtin: false);
        var details = grants.Details("net.sockets");
        Assert.Contains("a.example.com", details);
        Assert.DoesNotContain("*.evil.example", details);
        var req = manifest.Permissions.Requests.Single(r => r.Key == "net.sockets");
        Assert.False(grants.IsGranted(req));
    }
}
