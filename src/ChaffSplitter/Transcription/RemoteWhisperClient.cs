using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ChaffSplitter.Transcription;

public readonly record struct RemoteTranscriptionResult(
    bool Success,
    string Text,
    string EndpointLabel,
    long ElapsedMs,
    string? ErrorMessage);

/// <summary>
/// Universal OpenAI-compatible Speech-to-Text client (POST /v1/audio/transcriptions &amp; whisper.cpp /inference).
/// Works with self-hosted LAN nodes (whisper.cpp, Speaches / faster-whisper-server, LocalAI, LiteLLM, Orion),
/// org-hosted fleet relays, and low-latency cloud Whisper endpoints (Groq, OpenAI) with automatic failover.
/// Enforces HTTPS whenever an API key is sent to a non-loopback host.
/// </summary>
public sealed class RemoteWhisperClient : IDisposable
{
    private static readonly TimeSpan UnhealthyCooldown = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private DateTime _primaryCooldownUntilUtc = DateTime.MinValue;
    private DateTime _failoverCooldownUntilUtc = DateTime.MinValue;

    public RemoteWhisperClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(1250),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = false
        };

        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void ResetCooldowns()
    {
        _primaryCooldownUntilUtc = DateTime.MinValue;
        _failoverCooldownUntilUtc = DateTime.MinValue;
    }

    public static bool TryResolveEndpointUri(string? rawEndpoint, out Uri? uri, out string shortLabel)
    {
        uri = null;
        shortLabel = string.Empty;

        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return false;

        string cleaned = rawEndpoint.Trim();
        if (!cleaned.Contains("://", StringComparison.Ordinal))
        {
            // Default bare remote hostnames to https:// (never default to cleartext http://)
            cleaned = "https://" + cleaned;
        }

        cleaned = cleaned.TrimEnd('/');

        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var baseUri))
            return false;

        if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string path = baseUri.AbsolutePath.TrimEnd('/');
        string finalUrl;

        if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/inference", StringComparison.OrdinalIgnoreCase))
        {
            finalUrl = cleaned;
        }
        else if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            finalUrl = cleaned + "/audio/transcriptions";
        }
        else
        {
            finalUrl = cleaned + "/v1/audio/transcriptions";
        }

        if (!Uri.TryCreate(finalUrl, UriKind.Absolute, out uri))
            return false;

        shortLabel = baseUri.IsDefaultPort
            ? baseUri.Host
            : $"{baseUri.Host}:{baseUri.Port}";
        return true;
    }

    public static bool IsEndpointAllowedForApiKey(Uri endpointUri, string? apiKey, out string? securityError)
    {
        ArgumentNullException.ThrowIfNull(endpointUri);

        if (!string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(endpointUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !endpointUri.IsLoopback)
        {
            securityError = $"Refusing cleartext HTTP with API key for non-loopback host '{endpointUri.Host}'. Use https:// instead.";
            return false;
        }

        securityError = null;
        return true;
    }

    public async Task<RemoteTranscriptionResult> TranscribeWithFailoverAsync(
        float[] samples16k,
        string? primaryEndpoint,
        string? failoverEndpoint,
        string? modelName,
        string? apiKey,
        string? tacticalPrompt,
        int timeoutMs,
        CancellationToken token)
    {
        bool hasPrimary = TryResolveEndpointUri(primaryEndpoint, out var primaryUri, out var primaryLabel);
        bool hasFailover = TryResolveEndpointUri(failoverEndpoint, out var failoverUri, out var failoverLabel);

        if (!hasPrimary && !hasFailover)
        {
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                "Remote",
                0,
                "No valid remote Whisper endpoint URL configured.");
        }

        byte[] wavBytes = EncodePcm16MonoWav(samples16k, 16000);
        int clampedTimeout = Math.Clamp(timeoutMs, 900, 15000);
        var now = DateTime.UtcNow;

        string? lastError = null;
        bool primarySkippedForCooldown = false;

        // 1. Try Primary if healthy (or if no failover is available and cooldown expired)
        if (hasPrimary && primaryUri != null)
        {
            if (now >= _primaryCooldownUntilUtc || !hasFailover)
            {
                var res = await SendSingleRequestAsync(
                    primaryUri,
                    primaryLabel,
                    wavBytes,
                    modelName,
                    apiKey,
                    tacticalPrompt,
                    clampedTimeout,
                    token).ConfigureAwait(false);

                if (res.Success)
                {
                    _primaryCooldownUntilUtc = DateTime.MinValue;
                    return res;
                }

                _primaryCooldownUntilUtc = DateTime.UtcNow.Add(UnhealthyCooldown);
                lastError = $"{primaryLabel}: {res.ErrorMessage}";
            }
            else
            {
                primarySkippedForCooldown = true;
            }
        }

        // 2. Try Failover if configured
        if (hasFailover && failoverUri != null)
        {
            if (now >= _failoverCooldownUntilUtc || primarySkippedForCooldown)
            {
                var res = await SendSingleRequestAsync(
                    failoverUri,
                    failoverLabel,
                    wavBytes,
                    modelName,
                    apiKey,
                    tacticalPrompt,
                    clampedTimeout,
                    token).ConfigureAwait(false);

                if (res.Success)
                {
                    _failoverCooldownUntilUtc = DateTime.MinValue;
                    return res;
                }

                _failoverCooldownUntilUtc = DateTime.UtcNow.Add(UnhealthyCooldown);
                lastError = lastError != null
                    ? $"{lastError} | {failoverLabel}: {res.ErrorMessage}"
                    : $"{failoverLabel}: {res.ErrorMessage}";
            }
        }

        return new RemoteTranscriptionResult(
            false,
            string.Empty,
            hasPrimary ? primaryLabel : failoverLabel,
            0,
            lastError ?? "Remote endpoints in cooldown.");
    }

    public async Task<RemoteTranscriptionResult> TestEndpointAsync(
        string? rawEndpoint,
        string? modelName,
        string? apiKey,
        int timeoutMs,
        CancellationToken token = default)
    {
        if (!TryResolveEndpointUri(rawEndpoint, out var uri, out var label) || uri == null)
        {
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                "Invalid URL",
                0,
                "Enter a valid URL (e.g. https://whisper-host:8443 or https://api.groq.com/openai/v1).");
        }

        if (!IsEndpointAllowedForApiKey(uri, apiKey, out var securityError))
        {
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                label,
                0,
                securityError);
        }

        // 0.6s clean silent 16kHz WAV probe to verify network reachability, auth, and model pipeline end-to-end
        var probeSamples = new float[9600];
        byte[] wavBytes = EncodePcm16MonoWav(probeSamples, 16000);

        var result = await SendSingleRequestAsync(
            uri,
            label,
            wavBytes,
            modelName,
            apiKey,
            tacticalPrompt: null,
            timeoutMs: Math.Clamp(timeoutMs, 1500, 15000),
            outerToken: token).ConfigureAwait(false);

        if (result.Success)
            ResetCooldowns();

        return result;
    }

    private async Task<RemoteTranscriptionResult> SendSingleRequestAsync(
        Uri endpointUri,
        string endpointLabel,
        byte[] wavBytes,
        string? modelName,
        string? apiKey,
        string? tacticalPrompt,
        int timeoutMs,
        CancellationToken outerToken)
    {
        if (!IsEndpointAllowedForApiKey(endpointUri, apiKey, out var securityError))
        {
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                endpointLabel,
                0,
                securityError);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        cts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            using var form = new MultipartFormDataContent();

            var fileContent = new ByteArrayContent(wavBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(fileContent, "file", "speech.wav");

            string effectiveModel = string.IsNullOrWhiteSpace(modelName) ? "whisper-1" : modelName.Trim();
            form.Add(new StringContent(effectiveModel, Encoding.UTF8), "model");
            form.Add(new StringContent("en", Encoding.UTF8), "language");
            form.Add(new StringContent("json", Encoding.UTF8), "response_format");
            form.Add(new StringContent("0", Encoding.UTF8), "temperature");

            if (!string.IsNullOrWhiteSpace(tacticalPrompt))
            {
                string concise = tacticalPrompt.Trim();
                if (concise.Length > 220)
                    concise = concise[..220];
                form.Add(new StringContent(concise, Encoding.UTF8), "prompt");
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = form
            };

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                string snippet = body.Length > 140 ? body[..140] + "…" : body;
                return new RemoteTranscriptionResult(
                    false,
                    string.Empty,
                    endpointLabel,
                    sw.ElapsedMilliseconds,
                    $"HTTP {(int)resp.StatusCode}: {snippet}");
            }

            string extracted = ExtractTranscriptText(body);
            return new RemoteTranscriptionResult(
                true,
                extracted,
                endpointLabel,
                sw.ElapsedMilliseconds,
                null);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            sw.Stop();
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                endpointLabel,
                sw.ElapsedMilliseconds,
                $"Timed out after {timeoutMs}ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new RemoteTranscriptionResult(
                false,
                string.Empty,
                endpointLabel,
                sw.ElapsedMilliseconds,
                ex.GetBaseException().Message);
        }
    }

    private static string ExtractTranscriptText(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        string trimmed = body.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    return textProp.GetString()?.Trim() ?? string.Empty;
                }
            }
            catch
            {
                // Fall through
            }
        }

        if (!trimmed.StartsWith('<'))
            return trimmed;

        return string.Empty;
    }

    public static byte[] EncodePcm16MonoWav(float[] samples, int sampleRate)
    {
        int pcmBytes = samples.Length * 2;
        byte[] wav = new byte[44 + pcmBytes];
        var span = wav.AsSpan();

        // RIFF WAVE header
        Encoding.ASCII.GetBytes("RIFF", span[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + pcmBytes);
        Encoding.ASCII.GetBytes("WAVE", span.Slice(8, 4));
        Encoding.ASCII.GetBytes("fmt ", span.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16); // PCM fmt chunk size
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1);  // AudioFormat = 1 (PCM)
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), 1);  // NumChannels = 1 (Mono)
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), sampleRate * 2); // ByteRate
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), 2);  // BlockAlign
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), 16); // BitsPerSample
        Encoding.ASCII.GetBytes("data", span.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), pcmBytes);

        int offset = 44;
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1.0f, 1.0f);
            short s = (short)MathF.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset, 2), s);
            offset += 2;
        }

        return wav;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
