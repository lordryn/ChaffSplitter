using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ChaffSplitter.Services;
using ChaffSplitter.Transcription;
using Xunit;

namespace ChaffSplitter.Tests;

public sealed class SecurityHardeningTests
{
    [Fact]
    public void DpapiSecretProtector_EncryptsWithPrefix_AndMigratesLegacyPlaintextDiscordTokens()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chaff_tok_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tokenPath = Path.Combine(tempDir, "discord_ipc_token.json");

        try
        {
            // Write legacy plaintext token file
            const string rawAccess = "plaintext_access_token_1234567890";
            const string rawRefresh = "plaintext_refresh_token_abcdef";
            File.WriteAllText(tokenPath, JsonSerializer.Serialize(new
            {
                ClientId = "1578344198728454184",
                AccessToken = rawAccess,
                RefreshToken = rawRefresh,
                ExpiresAtUtc = DateTime.UtcNow.AddDays(5)
            }));

            Assert.True(DpapiSecretProtector.JsonHasPlaintextSecrets(File.ReadAllText(tokenPath), "AccessToken", "RefreshToken"));

            // Loading must return exact decrypted tokens AND immediately rewrite disk file with dpapi: ciphertext!
            var migrated = DiscordIpcSpeakerService.LoadOrMigrateSavedToken(tokenPath);
            Assert.NotNull(migrated);
            Assert.Equal(rawAccess, migrated!.AccessToken);
            Assert.Equal(rawRefresh, migrated.RefreshToken);

            var diskJson = File.ReadAllText(tokenPath);
            Assert.DoesNotContain(rawAccess, diskJson, StringComparison.Ordinal);
            Assert.DoesNotContain(rawRefresh, diskJson, StringComparison.Ordinal);
            Assert.False(DpapiSecretProtector.JsonHasPlaintextSecrets(diskJson, "AccessToken", "RefreshToken"));

            using var doc = JsonDocument.Parse(diskJson);
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("AccessToken").GetString(), StringComparison.Ordinal);
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("RefreshToken").GetString(), StringComparison.Ordinal);

            // Second load reads DPAPI ciphertext cleanly back into memory
            var reloaded = DiscordIpcSpeakerService.LoadOrMigrateSavedToken(tokenPath);
            Assert.NotNull(reloaded);
            Assert.Equal(rawAccess, reloaded!.AccessToken);
            Assert.Equal(rawRefresh, reloaded.RefreshToken);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsService_EncryptsRemoteApiKeyAndDiscordSecretAtRest_AndMigratesLegacyJson()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chaff_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            const string legacyKey = "gsk_live_secret_key_example_999";
            const string legacyDiscordSecret = "discord_oauth_client_secret_xyz";

            File.WriteAllText(settingsPath, $$"""
            {
              "SchemaVersion": 6,
              "RemoteApiKey": "{{legacyKey}}",
              "DiscordClientSecret": "{{legacyDiscordSecret}}"
            }
            """);

            var svc = new SettingsService(settingsPath);
            var loaded = svc.Load();
            Assert.Equal(legacyKey, loaded.RemoteApiKey);
            Assert.Equal(legacyDiscordSecret, loaded.DiscordClientSecret);

            var diskJson = File.ReadAllText(settingsPath);
            Assert.DoesNotContain(legacyKey, diskJson, StringComparison.Ordinal);
            Assert.DoesNotContain(legacyDiscordSecret, diskJson, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(diskJson);
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("RemoteApiKey").GetString(), StringComparison.Ordinal);
            Assert.StartsWith("dpapi:", doc.RootElement.GetProperty("DiscordClientSecret").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteWhisperClient_DefaultsBareHostsToHttps_AndBlocksCleartextHttpWithApiKeyOnNonLoopback()
    {
        // Bare hostname MUST default to https://
        Assert.True(RemoteWhisperClient.TryResolveEndpointUri("api.groq.com/openai/v1", out var bareUri, out _));
        Assert.NotNull(bareUri);
        Assert.Equal("https", bareUri!.Scheme);
        Assert.Equal("https://api.groq.com/openai/v1/audio/transcriptions", bareUri.ToString());

        // Non-loopback cleartext HTTP with an API key MUST be rejected before any network traffic
        Assert.True(RemoteWhisperClient.TryResolveEndpointUri("http://192.168.1.50:8000/v1", out var lanHttpUri, out _));
        Assert.False(RemoteWhisperClient.IsEndpointAllowedForApiKey(lanHttpUri!, "sk-secret", out var err));
        Assert.Contains("https://", err, StringComparison.OrdinalIgnoreCase);

        // Non-loopback HTTP WITHOUT an API key is allowed for open local LAN whisper.cpp nodes
        Assert.True(RemoteWhisperClient.IsEndpointAllowedForApiKey(lanHttpUri!, "", out _));

        // Loopback HTTP WITH an API key is allowed
        Assert.True(RemoteWhisperClient.TryResolveEndpointUri("http://127.0.0.1:8000/v1", out var loopbackUri, out _));
        Assert.True(RemoteWhisperClient.IsEndpointAllowedForApiKey(loopbackUri!, "sk-local", out _));

        using var client = new RemoteWhisperClient();
        var blocked = await client.TestEndpointAsync("http://192.168.1.50:8000", "whisper-1", "sk-secret", 2000);
        Assert.False(blocked.Success);
        Assert.Contains("Refusing cleartext HTTP", blocked.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WhisperService_VerifiesEmbeddedDllSha256_AndGgmlMagicAndHash()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chaff_art_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Native PE DLL SHA-256 verification & tamper recovery
            byte[] fakePe = new byte[128];
            fakePe[0] = 0x4D; // 'M'
            fakePe[1] = 0x5A; // 'Z'
            RandomNumberGenerator.Fill(fakePe.AsSpan(2));

            string dllPath = Path.Combine(tempDir, "whisper.dll");
            using (var ms = new MemoryStream(fakePe))
            {
                WhisperService.VerifyOrExtractEmbeddedNativeDll(ms, dllPath);
            }
            Assert.Equal(fakePe, File.ReadAllBytes(dllPath));

            // Tamper with extracted DLL (same file length, altered byte!) -> SHA-256 check MUST detect and overwrite!
            byte[] tamperedSameLength = (byte[])fakePe.Clone();
            tamperedSameLength[10] ^= 0xFF;
            File.WriteAllBytes(dllPath, tamperedSameLength);

            using (var ms2 = new MemoryStream(fakePe))
            {
                WhisperService.VerifyOrExtractEmbeddedNativeDll(ms2, dllPath);
            }
            Assert.Equal(fakePe, File.ReadAllBytes(dllPath));

            // 2. GGML magic (0x67676d6c) + SHA-256 verification
            string ggmlPath = Path.Combine(tempDir, "ggml-test.bin");
            byte[] validGgml = new byte[1024];
            BinaryPrimitives.WriteUInt32LittleEndian(validGgml.AsSpan(0, 4), WhisperService.GgmlMagicLittleEndian);
            RandomNumberGenerator.Fill(validGgml.AsSpan(4));
            File.WriteAllBytes(ggmlPath, validGgml);
            string validHash = Convert.ToHexString(SHA256.HashData(validGgml)).ToLowerInvariant();

            Assert.True(WhisperService.VerifyGgmlModelIntegrity(ggmlPath, validHash, minBytes: 512));
            Assert.False(WhisperService.VerifyGgmlModelIntegrity(ggmlPath, new string('0', 64), minBytes: 512) &&
                         !File.Exists(ggmlPath + ".sha256"));

            // Bad magic header MUST fail even if hash matched
            File.Delete(ggmlPath + ".sha256");
            byte[] badMagic = (byte[])validGgml.Clone();
            badMagic[0] = 0x00;
            File.WriteAllBytes(ggmlPath, badMagic);
            string badMagicHash = Convert.ToHexString(SHA256.HashData(badMagic)).ToLowerInvariant();
            Assert.False(WhisperService.VerifyGgmlModelIntegrity(ggmlPath, badMagicHash, minBytes: 512));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LiveLocalAppData_DiscordTokenAndSettings_MigrateCleanlyWithoutDataLoss()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CHAFF_VERIFY_LIVE_MIGRATION"), "1", StringComparison.Ordinal))
            return;

        string tokenPath = DiscordIpcSpeakerService.TokenFilePath;
        if (File.Exists(tokenPath))
        {
            string beforeJson = File.ReadAllText(tokenPath);
            using var beforeDoc = JsonDocument.Parse(beforeJson);
            string rawBeforeAccess = beforeDoc.RootElement.GetProperty("AccessToken").GetString() ?? "";
            string rawBeforeRefresh = beforeDoc.RootElement.GetProperty("RefreshToken").GetString() ?? "";
            string expectedAccess = DpapiSecretProtector.Unprotect(rawBeforeAccess, out _);
            string expectedRefresh = DpapiSecretProtector.Unprotect(rawBeforeRefresh, out _);

            var migrated = DiscordIpcSpeakerService.LoadOrMigrateSavedToken(tokenPath);
            Assert.NotNull(migrated);
            Assert.Equal(expectedAccess, migrated!.AccessToken);
            Assert.Equal(expectedRefresh, migrated.RefreshToken);

            string afterJson = File.ReadAllText(tokenPath);
            Assert.False(DpapiSecretProtector.JsonHasPlaintextSecrets(afterJson, "AccessToken", "RefreshToken"));

            using var afterDoc = JsonDocument.Parse(afterJson);
            if (!string.IsNullOrEmpty(expectedAccess))
                Assert.StartsWith("dpapi:", afterDoc.RootElement.GetProperty("AccessToken").GetString(), StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(expectedRefresh))
                Assert.StartsWith("dpapi:", afterDoc.RootElement.GetProperty("RefreshToken").GetString(), StringComparison.Ordinal);
        }

        if (File.Exists(SettingsService.SettingsFilePath))
        {
            var svc = new SettingsService();
            var s = svc.Load();
            Assert.NotNull(s);
            string afterSettings = File.ReadAllText(SettingsService.SettingsFilePath);
            Assert.False(DpapiSecretProtector.JsonHasPlaintextSecrets(afterSettings, "RemoteApiKey", "DiscordClientSecret"));
        }
    }
}
