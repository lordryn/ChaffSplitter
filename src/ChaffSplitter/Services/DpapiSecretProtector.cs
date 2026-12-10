using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChaffSplitter.Services;

/// <summary>
/// Encrypts sensitive tokens and API keys at rest using Windows DPAPI (CurrentUser scope)
/// with a deterministic "dpapi:" Base64 prefix and transparent legacy plaintext migration.
/// </summary>
public static class DpapiSecretProtector
{
    public const string Prefix = "dpapi:";

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        if (IsProtected(plaintext))
            return plaintext;

        byte[] utf8 = Encoding.UTF8.GetBytes(plaintext);
        byte[] encrypted = ProtectedData.Protect(utf8, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(encrypted);
    }

    public static string Unprotect(string? stored, out bool wasUnprotectedPlaintext)
    {
        wasUnprotectedPlaintext = false;
        if (string.IsNullOrEmpty(stored))
            return string.Empty;

        if (!IsProtected(stored))
        {
            wasUnprotectedPlaintext = true;
            return stored;
        }

        try
        {
            string b64 = stored[Prefix.Length..];
            byte[] cipher = Convert.FromBase64String(b64);
            byte[] plain = ProtectedData.Unprotect(cipher, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool JsonHasPlaintextSecrets(string json, params string[] secretPropertyNames)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            foreach (string propName in secretPropertyNames)
            {
                if (doc.RootElement.TryGetProperty(propName, out var prop) &&
                    prop.ValueKind == JsonValueKind.String)
                {
                    string? val = prop.GetString();
                    if (!string.IsNullOrEmpty(val) && !IsProtected(val))
                        return true;
                }
            }
        }
        catch
        {
            // Ignore malformed JSON here; caller handles deserialization errors
        }

        return false;
    }
}

/// <summary>
/// System.Text.Json converter that transparently decrypts "dpapi:..." strings into memory on Read
/// and always DPAPI-encrypts non-empty strings on Write so secrets never touch disk in cleartext.
/// </summary>
public sealed class DpapiSecretJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return string.Empty;

        string? raw = reader.GetString();
        return DpapiSecretProtector.Unprotect(raw, out _);
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.WriteStringValue(string.Empty);
            return;
        }

        writer.WriteStringValue(DpapiSecretProtector.Protect(value));
    }
}
