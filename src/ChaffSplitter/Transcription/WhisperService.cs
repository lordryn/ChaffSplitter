using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChaffSplitter.Audio;
using ChaffSplitter.Models;
using ChaffSplitter.Services;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace ChaffSplitter.Transcription;

public sealed class WhisperService : IDisposable, IAsyncDisposable
{
    public const uint GgmlMagicLittleEndian = 0x67676d6c; // "lmgg" on disk (little-endian 0x67676d6c)
    private const long MinValidGgmlBytes = 16L * 1024 * 1024;

    private const string EmbeddedCpuPrefix = "WhisperNativeCpu.";
    private const string EmbeddedVulkanPrefix = "WhisperNativeVulkan.";
    private static bool _nativeExtracted;
    private static readonly object NativeExtractLock = new();

    private static readonly HttpClient NoRedirectHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(20)
    };

    private readonly SquadRosterService _squadRoster;
    private readonly DiscordIpcSpeakerService _discordIpc;
    private readonly SrsTelemetryService _srsTelemetry;
    private readonly RemoteWhisperClient _remoteClient = new();

    private readonly Channel<SpeechSegment> _queue = Channel.CreateBounded<SpeechSegment>(
        new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly SemaphoreSlim _modelLock = new(1, 1);
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;

    private WhisperModelTier? _loadedTier;
    private bool? _loadedGpuFlag;
    private bool? _loadedLowImpactFlag;
    private bool _activeGpuBackend;
    private string _loadedPrompt = string.Empty;

    private int _isBusy;
    private long _lastLocalInferenceMs = 180;
    private volatile bool _usingRemoteActive;

    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private volatile bool _disposed;

    public ChannelWriter<SpeechSegment> QueueWriter => _queue.Writer;
    public bool IsModelReady => _processor != null || _usingRemoteActive;
    public bool IsUsingGpu => _activeGpuBackend;

    /// <summary>
    /// True when the worker is actively transcribing or already has segments waiting in the queue.
    /// Used by AudioPipelineChannel to avoid queuing redundant mid-sentence interim snapshots.
    /// </summary>
    public bool ShouldDeferInterim => Volatile.Read(ref _isBusy) != 0 || _queue.Reader.Count > 0;

    public event Action<string, double?>? ModelStatusChanged;
    public event Action<CommMessage>? MessageTranscribed;

    public Func<AppSettings> SettingsProvider { get; set; } = () => new AppSettings();

    public WhisperService(
        SquadRosterService squadRoster,
        DiscordIpcSpeakerService discordIpc,
        SrsTelemetryService srsTelemetry)
    {
        _squadRoster = squadRoster;
        _discordIpc = discordIpc;
        _srsTelemetry = srsTelemetry;
    }

    public int GetRecommendedInterimStepSamples()
    {
        var s = SettingsProvider();
        if (s.EngineMode == TranscriptionEngineMode.RemoteOpenAiCompatible && _processor == null)
        {
            return 16000 * 1750 / 1000; // 1.75s crisp remote previews (zero local GPU impact)
        }

        if (!s.LowImpactGamePriority)
        {
            return 16000 * 1750 / 1000;
        }

        long lastMs = Interlocked.Read(ref _lastLocalInferenceMs);
        if (lastMs > 420)
        {
            int adaptiveMs = (int)Math.Clamp(lastMs * 2.6, 2100, 3800);
            return 16000 * adaptiveMs / 1000;
        }

        return 16000 * 2000 / 1000;
    }

    public void ResetRemoteCooldowns() => _remoteClient.ResetCooldowns();

    public Task<RemoteTranscriptionResult> TestRemoteEndpointAsync(
        string? rawEndpoint,
        string? modelName,
        string? apiKey,
        int timeoutMs,
        CancellationToken token = default) =>
        _remoteClient.TestEndpointAsync(rawEndpoint, modelName, apiKey, timeoutMs, token);

    public async Task ConfigureEngineAsync(AppSettings settings, CancellationToken token = default)
    {
        if (_disposed)
            return;

        if (settings.EngineMode == TranscriptionEngineMode.RemoteOpenAiCompatible)
        {
            _remoteClient.ResetCooldowns();
            await UnloadLocalModelAsync(token).ConfigureAwait(false);

            if (RemoteWhisperClient.TryResolveEndpointUri(settings.RemotePrimaryEndpoint, out _, out var primaryLabel))
            {
                _usingRemoteActive = true;
                bool hasFailover = RemoteWhisperClient.TryResolveEndpointUri(settings.RemoteFailoverEndpoint, out _, out var failoverLabel);
                string route = hasFailover ? $"{primaryLabel} → {failoverLabel}" : primaryLabel;
                ModelStatusChanged?.Invoke($"STT Ready · Remote [{route}] · 0 MB Local VRAM", 100.0);
            }
            else if (RemoteWhisperClient.TryResolveEndpointUri(settings.RemoteFailoverEndpoint, out _, out var failoverOnly))
            {
                _usingRemoteActive = true;
                ModelStatusChanged?.Invoke($"STT Ready · Remote [{failoverOnly}] · 0 MB Local VRAM", 100.0);
            }
            else
            {
                _usingRemoteActive = false;
                ModelStatusChanged?.Invoke("Remote STT selected — enter a Whisper API URL in Tab 3.", null);
            }
            return;
        }

        _usingRemoteActive = false;
        await EnsureModelLoadedAsync(
            settings.ModelTier,
            settings.UseGpuAcceleration,
            settings.TacticalVocabularyPrompt,
            token).ConfigureAwait(false);
    }

    public async Task UnloadLocalModelAsync(CancellationToken token = default)
    {
        if (_disposed)
            return;

        await _modelLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await UnloadLocalModelCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private async Task UnloadLocalModelCoreAsync()
    {
        if (_processor != null)
        {
            try { await _processor.DisposeAsync().ConfigureAwait(false); } catch { }
            _processor = null;
        }

        if (_factory != null)
        {
            try { _factory.Dispose(); } catch { }
            _factory = null;
        }

        _loadedTier = null;
        _loadedGpuFlag = null;
        _loadedLowImpactFlag = null;
        _activeGpuBackend = false;
        _loadedPrompt = string.Empty;
    }

    public void StartWorker()
    {
        if (_workerTask != null)
            return;

        _workerCts = new CancellationTokenSource();
        var ct = _workerCts.Token;

        // Single dedicated BelowNormal worker thread: executes local Whisper inference directly without per-chunk Thread spawns
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                DedicatedWorkerLoop(ct);
            }
            finally
            {
                tcs.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "ChaffSplitter-WhisperWorker",
            Priority = ThreadPriority.BelowNormal
        };
        thread.Start();
        _workerTask = tcs.Task;
    }

    public static (GgmlType Type, string FileName, string HfFile, string PinnedQuantSha256, string FriendlySize) GetModelInfo(WhisperModelTier tier) =>
        tier switch
        {
            WhisperModelTier.TinyEn => (
                GgmlType.TinyEn,
                "ggml-tiny.en.bin",
                "ggml-tiny.en-q8_0.bin",
                "5bc2b3860aa151a4c6e7bb095e1fcce7cf12c7b020ca08dcec0c6d018bb7dd94",
                "~42 MB · Ultra-Light"),
            WhisperModelTier.BaseEn => (
                GgmlType.BaseEn,
                "ggml-base.en.bin",
                "ggml-base.en-q8_0.bin",
                "a4d4a0768075e13cfd7e19df3ae2dbc4a68d37d36a7dad45e8410c9a34f8c87e",
                "~78 MB · Fast Light"),
            WhisperModelTier.LargeV3Turbo => (
                GgmlType.LargeV3Turbo,
                "ggml-large-v3-turbo.bin",
                "ggml-large-v3-turbo-q5_0.bin",
                "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2",
                "~547 MB · Max Turbo"),
            _ => (
                GgmlType.SmallEn,
                "ggml-small.en.bin",
                "ggml-small.en-q8_0.bin",
                "67a179f608ea6114bd3fdb9060e762b588a3fb3bd00c4387971be4d177958067",
                "~252 MB · Sharp Radio")
        };

    internal static void EnsureNativeRuntimeExtracted()
    {
        if (_nativeExtracted)
            return;

        lock (NativeExtractLock)
        {
            if (_nativeExtracted)
                return;

            string nativeRoot = Path.Combine(SettingsService.AppDataFolder, "native", "1.9.1-vk");
            string cpuDir = Path.Combine(nativeRoot, "runtimes", "win-x64");
            string vulkanDir = Path.Combine(nativeRoot, "runtimes", "vulkan", "win-x64");
            Directory.CreateDirectory(cpuDir);
            Directory.CreateDirectory(vulkanDir);

            var asm = Assembly.GetExecutingAssembly();
            foreach (var resName in asm.GetManifestResourceNames())
            {
                string? destDir = null;
                string? dllName = null;

                if (resName.StartsWith(EmbeddedVulkanPrefix, StringComparison.Ordinal))
                {
                    destDir = vulkanDir;
                    dllName = resName[EmbeddedVulkanPrefix.Length..];
                }
                else if (resName.StartsWith(EmbeddedCpuPrefix, StringComparison.Ordinal))
                {
                    destDir = cpuDir;
                    dllName = resName[EmbeddedCpuPrefix.Length..];
                }

                if (destDir == null || string.IsNullOrEmpty(dllName))
                    continue;

                string targetPath = Path.Combine(destDir, dllName);
                using var resStream = asm.GetManifestResourceStream(resName);
                if (resStream == null)
                    continue;

                VerifyOrExtractEmbeddedNativeDll(resStream, targetPath);
            }

            RuntimeOptions.LibraryPath = nativeRoot + Path.DirectorySeparatorChar;
            RuntimeOptions.RuntimeLibraryOrder =
            [
                RuntimeLibrary.Vulkan,
                RuntimeLibrary.Cpu,
                RuntimeLibrary.CpuNoAvx
            ];
            _nativeExtracted = true;
        }
    }

    internal static void VerifyOrExtractEmbeddedNativeDll(Stream embeddedResourceStream, string targetPath)
    {
        byte[] expectedBytes;
        using (var ms = new MemoryStream())
        {
            embeddedResourceStream.CopyTo(ms);
            expectedBytes = ms.ToArray();
        }

        if (expectedBytes.Length < 64 || expectedBytes[0] != 0x4D || expectedBytes[1] != 0x5A)
        {
            throw new InvalidDataException($"Embedded native runtime '{Path.GetFileName(targetPath)}' lacks a valid PE MZ header.");
        }

        byte[] expectedSha256 = SHA256.HashData(expectedBytes);

        if (File.Exists(targetPath))
        {
            try
            {
                byte[] existingSha256 = ComputeFileSha256Bytes(targetPath);
                if (CryptographicOperations.FixedTimeEquals(existingSha256, expectedSha256))
                    return;
            }
            catch
            {
                // Fall through to atomic re-extraction & verification
            }
        }

        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, expectedBytes);
            byte[] writtenSha256 = ComputeFileSha256Bytes(tempPath);
            if (!CryptographicOperations.FixedTimeEquals(writtenSha256, expectedSha256))
            {
                throw new InvalidDataException($"SHA-256 integrity mismatch extracting '{Path.GetFileName(targetPath)}'.");
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    internal static bool VerifyGgmlModelIntegrity(string modelPath, string pinnedQuantSha256, long minBytes = MinValidGgmlBytes)
    {
        if (!File.Exists(modelPath))
            return false;

        var info = new FileInfo(modelPath);
        if (info.Length < minBytes)
            return false;

        Span<byte> header = stackalloc byte[4];
        using (var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (fs.Read(header) != 4)
                return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != GgmlMagicLittleEndian)
            return false;

        string sidecarPath = modelPath + ".sha256";
        string actualHex = ComputeFileSha256Hex(modelPath);

        if (File.Exists(sidecarPath))
        {
            string recordedHex = File.ReadAllText(sidecarPath).Trim();
            if (IsValidSha256Hex(recordedHex))
            {
                return string.Equals(actualHex, recordedHex, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (string.Equals(actualHex, pinnedQuantSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.WriteAllText(sidecarPath, actualHex); } catch { }
            return true;
        }

        return false;
    }

    private static byte[] ComputeFileSha256Bytes(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        return SHA256.HashData(fs);
    }

    private static string ComputeFileSha256Hex(string filePath) =>
        Convert.ToHexString(ComputeFileSha256Bytes(filePath)).ToLowerInvariant();

    private static bool IsValidSha256Hex(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length != 64)
            return false;

        foreach (char c in candidate)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex)
                return false;
        }
        return true;
    }

    public async Task EnsureModelLoadedAsync(WhisperModelTier tier, bool preferGpu, string tacticalPrompt, CancellationToken token = default)
    {
        if (_disposed)
            return;

        await _modelLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            bool lowImpact = SettingsProvider().LowImpactGamePriority;
            EnsureNativeRuntimeExtracted();

            var (ggmlType, fileName, hfQuantFile, pinnedQuantSha256, _) = GetModelInfo(tier);
            string modelPath = Path.Combine(SettingsService.ModelsFolder, fileName);

            if (!VerifyGgmlModelIntegrity(modelPath, pinnedQuantSha256))
            {
                await DownloadModelWithProgressAsync(ggmlType, hfQuantFile, pinnedQuantSha256, modelPath, token).ConfigureAwait(false);
            }

            if (_factory == null || _loadedTier != tier || _loadedGpuFlag != preferGpu)
            {
                ModelStatusChanged?.Invoke($"Loading {tier} ({(preferGpu ? "Vulkan GPU" : "CPU")})…", null);
                if (_processor != null)
                {
                    await _processor.DisposeAsync().ConfigureAwait(false);
                    _processor = null;
                }
                _factory?.Dispose();
                _factory = null;

                if (preferGpu)
                {
                    try
                    {
                        _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true });
                        _activeGpuBackend = RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan;
                    }
                    catch
                    {
                        _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
                        _activeGpuBackend = false;
                    }
                }
                else
                {
                    _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
                    _activeGpuBackend = false;
                }

                _loadedTier = tier;
                _loadedGpuFlag = preferGpu;
                _loadedPrompt = "\0";
            }

            if (_processor == null ||
                _loadedLowImpactFlag != lowImpact ||
                !string.Equals(_loadedPrompt, tacticalPrompt, StringComparison.Ordinal))
            {
                if (_processor != null)
                {
                    await _processor.DisposeAsync().ConfigureAwait(false);
                    _processor = null;
                }

                int threads = _activeGpuBackend
                    ? (lowImpact ? 1 : 2)
                    : (lowImpact
                        ? Math.Clamp(Environment.ProcessorCount / 6, 1, 3)
                        : Math.Clamp(Environment.ProcessorCount / 4, 2, 4));

                var builder = _factory!.CreateBuilder()
                    .WithLanguage("en")
                    .WithThreads(threads)
                    .WithNoContext()
                    .WithMaxLastTextTokens(0)
                    .WithSingleSegment()
                    .WithMaxTokensPerSegment(56)
                    .WithEntropyThreshold(2.35f)
                    .WithLogProbThreshold(-1.0f)
                    .WithNoSpeechThreshold(0.60f)
                    .WithTemperature(0.0f)
                    .WithTemperatureInc(0.2f);

                if (!string.IsNullOrWhiteSpace(tacticalPrompt))
                {
                    string concisePrompt = tacticalPrompt.Trim();
                    if (concisePrompt.Length > 220)
                        concisePrompt = concisePrompt[..220];
                    builder.WithPrompt(concisePrompt);
                }

                _processor = builder.Build();
                _loadedPrompt = tacticalPrompt;
                _loadedLowImpactFlag = lowImpact;
            }

            string accelLabel = _activeGpuBackend
                ? "Vulkan GPU"
                : $"CPU {(_loadedLowImpactFlag == true ? Math.Clamp(Environment.ProcessorCount / 6, 1, 3) : Math.Clamp(Environment.ProcessorCount / 4, 2, 4))}T";
            ModelStatusChanged?.Invoke($"STT Ready · {tier} [{accelLabel}]", 100.0);
        }
        catch (OperationCanceledException)
        {
            ModelStatusChanged?.Invoke("Model download paused/cancelled.", null);
        }
        catch (Exception ex)
        {
            ModelStatusChanged?.Invoke($"Model error: {ex.Message}", null);
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private async Task<string> QueryHuggingFaceLfsSha256Async(string url, string fallbackPinnedSha256, CancellationToken token)
    {
        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headResp = await NoRedirectHttp.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

            if ((int)headResp.StatusCode is >= 300 and < 400 && headResp.Headers.Location != null)
            {
                var redirectUri = headResp.Headers.Location.IsAbsoluteUri
                    ? headResp.Headers.Location
                    : new Uri(new Uri(url), headResp.Headers.Location);
                if (!string.Equals(redirectUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Refusing non-HTTPS model redirect from HuggingFace.");
                }
            }

            if (headResp.Headers.TryGetValues("X-Linked-Etag", out var etags))
            {
                foreach (var rawTag in etags)
                {
                    string candidate = rawTag.Trim().Trim('"');
                    if (IsValidSha256Hex(candidate))
                        return candidate.ToLowerInvariant();
                }
            }
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch
        {
            // Fall back to pinned official SHA-256 if HEAD metadata probe fails
        }

        return fallbackPinnedSha256;
    }

    private async Task DownloadModelWithProgressAsync(
        GgmlType ggmlType,
        string hfFile,
        string pinnedQuantSha256,
        string destinationPath,
        CancellationToken token)
    {
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.part";
        string url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{hfFile}";
        string sidecarPath = destinationPath + ".sha256";

        ModelStatusChanged?.Invoke($"Downloading & verifying voice model ({hfFile})…", 0.0);

        try
        {
            string expectedSha256 = await QueryHuggingFaceLfsSha256Async(url, pinnedQuantSha256, token).ConfigureAwait(false);

            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            if (response.RequestMessage?.RequestUri is { } finalUri &&
                !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Refusing model download over non-HTTPS transport.");
            }

            long? totalBytes = response.Content.Headers.ContentLength;
            byte[] header4 = new byte[4];
            int headerBytesCaptured = 0;

            using var incrementalSha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var netStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            long downloaded = 0;

            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                DateTime lastReport = DateTime.MinValue;

                int read;
                while ((read = await netStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (headerBytesCaptured < 4)
                    {
                        int toCopy = Math.Min(4 - headerBytesCaptured, read);
                        Buffer.BlockCopy(buffer, 0, header4, headerBytesCaptured, toCopy);
                        headerBytesCaptured += toCopy;
                    }

                    incrementalSha.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    downloaded += read;

                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 120)
                    {
                        lastReport = DateTime.UtcNow;
                        double mbDone = downloaded / (1024.0 * 1024.0);
                        if (totalBytes is > 0)
                        {
                            double mbTotal = totalBytes.Value / (1024.0 * 1024.0);
                            double pct = Math.Clamp(downloaded * 100.0 / totalBytes.Value, 0.0, 99.9);
                            ModelStatusChanged?.Invoke($"Downloading {hfFile}: {mbDone:F1} / {mbTotal:F1} MB ({pct:F0}%)", pct);
                        }
                        else
                        {
                            ModelStatusChanged?.Invoke($"Downloading {hfFile}: {mbDone:F1} MB…", null);
                        }
                    }
                }
            }

            if (downloaded < MinValidGgmlBytes ||
                headerBytesCaptured < 4 ||
                BinaryPrimitives.ReadUInt32LittleEndian(header4) != GgmlMagicLittleEndian)
            {
                throw new InvalidDataException($"Downloaded artifact '{hfFile}' failed GGML magic header verification.");
            }

            string actualSha256 = Convert.ToHexString(incrementalSha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Downloaded artifact '{hfFile}' failed SHA-256 verification (expected {expectedSha256[..12]}.., got {actualSha256[..12]}..).");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            File.WriteAllText(sidecarPath, actualSha256);
            return;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }

            ModelStatusChanged?.Invoke($"Downloading {ggmlType} via official HTTPS WhisperGgmlDownloader…", null);
            await using var stream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(ggmlType, cancellationToken: token).ConfigureAwait(false);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] header4 = new byte[4];
            int headerCaptured = 0;
            long total = 0;

            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buf = new byte[81920];
                int r;
                while ((r = await stream.ReadAsync(buf, token).ConfigureAwait(false)) > 0)
                {
                    if (headerCaptured < 4)
                    {
                        int n = Math.Min(4 - headerCaptured, r);
                        Buffer.BlockCopy(buf, 0, header4, headerCaptured, n);
                        headerCaptured += n;
                    }
                    sha.AppendData(buf, 0, r);
                    await fs.WriteAsync(buf.AsMemory(0, r), token).ConfigureAwait(false);
                    total += r;
                }
            }

            if (total < MinValidGgmlBytes || headerCaptured < 4 || BinaryPrimitives.ReadUInt32LittleEndian(header4) != GgmlMagicLittleEndian)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw new InvalidDataException($"Fallback GGML artifact for {ggmlType} failed GGML magic header verification.");
            }

            string fallbackSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            File.Move(tempPath, destinationPath, overwrite: true);
            File.WriteAllText(sidecarPath, fallbackSha);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private void DedicatedWorkerLoop(CancellationToken token)
    {
        var reader = _queue.Reader;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
                    break;

                while (reader.TryRead(out var segment))
                {
                    if (token.IsCancellationRequested)
                        break;

                    if (segment.IsInterim && reader.TryPeek(out _))
                        continue;

                    Interlocked.Exchange(ref _isBusy, 1);
                    try
                    {
                        ProcessSegmentOnWorkerThread(segment, token);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _isBusy, 0);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep worker alive
            }
        }
    }

    private void ProcessSegmentOnWorkerThread(SpeechSegment segment, CancellationToken token)
    {
        var settings = SettingsProvider();

        // Adjust dedicated worker thread priority directly without spawning per-chunk threads
        var desiredPriority = settings.LowImpactGamePriority ? ThreadPriority.BelowNormal : ThreadPriority.Normal;
        if (Thread.CurrentThread.Priority != desiredPriority)
        {
            try { Thread.CurrentThread.Priority = desiredPriority; } catch { }
        }

        // Query deterministic local API Caller ID: SRS UDP :7082 (PrimarySrs) or Discord Local IPC (Secondary)
        string? callerName = null;
        string? discordUserId = null;
        string? overlapSummary = null;
        SrsTransmissionAttribution srsAttr = default;

        var endedAt = segment.StartedAt.AddSeconds(segment.DurationSeconds);

        if (segment.Channel == CommChannelKind.PrimarySrs && settings.EnableSrsNativeTelemetry)
        {
            srsAttr = _srsTelemetry.QueryTransmission(segment.StartedAt, endedAt);
            callerName = srsAttr.TransmitterCallsign;
            overlapSummary = srsAttr.OverlapSummary;
        }
        else if (segment.Channel == CommChannelKind.Secondary && _discordIpc.IsConnected)
        {
            var ipcAttr = _discordIpc.QuerySoloSpeaker(segment.StartedAt, endedAt);
            discordUserId = ipcAttr.DiscordUserId;
            callerName = ipcAttr.DisplayName;
            overlapSummary = ipcAttr.OverlapSummary;
        }

        SquadMember? rosterMatch = (!string.IsNullOrWhiteSpace(callerName) || !string.IsNullOrWhiteSpace(discordUserId))
            ? _squadRoster.ResolveCaller(discordUserId, callerName)
            : null;

        float[] paddedSamples = EnsureMinimumOneSecond(segment.Samples16k);
        var sw = Stopwatch.StartNew();
        string raw = string.Empty;
        string backendBadge = string.Empty;
        bool usedRemote = false;
        bool usedFallbackLocal = false;

        if (settings.EngineMode == TranscriptionEngineMode.RemoteOpenAiCompatible)
        {
            var remoteRes = _remoteClient.TranscribeWithFailoverAsync(
                paddedSamples,
                settings.RemotePrimaryEndpoint,
                settings.RemoteFailoverEndpoint,
                settings.RemoteModelName,
                settings.RemoteApiKey,
                settings.TacticalVocabularyPrompt,
                settings.RemoteTimeoutMs,
                token).GetAwaiter().GetResult();

            if (remoteRes.Success)
            {
                sw.Stop();
                raw = remoteRes.Text;
                usedRemote = true;
                _usingRemoteActive = true;
                backendBadge = $"Remote · {remoteRes.EndpointLabel}";

                // Reclaim local GPU VRAM if we had previously fallen back to local Whisper during a LAN outage
                if (_processor != null || _factory != null)
                {
                    UnloadLocalModelAsync(token).GetAwaiter().GetResult();
                }
            }
            else if (settings.RemoteFallbackToLocal)
            {
                usedFallbackLocal = true;
                _usingRemoteActive = false;
            }
            else
            {
                sw.Stop();
                _usingRemoteActive = false;
                if (!segment.IsInterim)
                {
                    ModelStatusChanged?.Invoke($"Remote STT offline ({remoteRes.ErrorMessage})", null);
                }
                return;
            }
        }

        if (!usedRemote)
        {
            if (_processor == null ||
                _loadedTier != settings.ModelTier ||
                _loadedGpuFlag != settings.UseGpuAcceleration ||
                _loadedLowImpactFlag != settings.LowImpactGamePriority)
            {
                EnsureModelLoadedAsync(
                    settings.ModelTier,
                    settings.UseGpuAcceleration,
                    settings.TacticalVocabularyPrompt,
                    token).GetAwaiter().GetResult();
            }

            if (_processor == null)
                return;

            sw.Restart();
            raw = RunLocalProcessorOnDedicatedWorker(paddedSamples, token);
            sw.Stop();
            Interlocked.Exchange(ref _lastLocalInferenceMs, sw.ElapsedMilliseconds);

            string accel = _activeGpuBackend ? "GPU" : "CPU";
            backendBadge = usedFallbackLocal
                ? $"Fallback Local {settings.ModelTier} [{accel}]"
                : $"{settings.ModelTier} [{accel}]";
        }

        if (TacticalClassifier.IsLikelyHallucination(raw))
            return;

        string cleaned = TacticalClassifier.CleanTranscript(raw);
        if (TacticalClassifier.IsLikelyHallucination(cleaned))
            return;

        var (kwPriority, matchedKw) = TacticalClassifier.CheckPriority(cleaned, settings.PriorityKeywords);
        bool speakerPriority = rosterMatch is { IsCommandPriority: true };
        bool finalPriority = kwPriority || speakerPriority;
        string priorityTag = kwPriority ? matchedKw : (speakerPriority ? "COMMAND" : string.Empty);

        string displayedSpeaker = rosterMatch?.Callsign
            ?? (!string.IsNullOrWhiteSpace(callerName)
                ? callerName.Trim()
                : (!string.IsNullOrEmpty(overlapSummary) ? overlapSummary : string.Empty));

        string defaultChannelColor = segment.Channel == CommChannelKind.Secondary ? "#B197FC" : "#66D9E8";
        string speakerColor = rosterMatch?.ColorHex ?? defaultChannelColor;

        string effectiveBadgeLabel = segment.SourceLabel;
        if (segment.Channel == CommChannelKind.PrimarySrs &&
            settings.ShowSrsRadioChannelOnHud &&
            srsAttr.HasTelemetry &&
            srsAttr.RadioIndex >= 0)
        {
            effectiveBadgeLabel = SrsTelemetryService.FormatCompactRadioBadge(
                srsAttr.RadioIndex,
                srsAttr.RadioName,
                0,
                srsAttr.IsSecondaryGuard);

            if (!srsAttr.IsSecondaryGuard && srsAttr.RadioIndex > 0 && !string.IsNullOrEmpty(srsAttr.FrequencyMHzText))
                effectiveBadgeLabel = $"SRS·R{srsAttr.RadioIndex} {srsAttr.FrequencyMHzText}";
        }

        var msg = new CommMessage
        {
            UtteranceId = segment.UtteranceId,
            Timestamp = segment.StartedAt,
            Channel = segment.Channel,
            SourceLabel = effectiveBadgeLabel,
            SrsRadioIndex = srsAttr.HasTelemetry ? srsAttr.RadioIndex : -1,
            IsSrsGuard = srsAttr.IsSecondaryGuard,
            SpeakerId = rosterMatch?.Id,
            SpeakerLabel = displayedSpeaker,
            SpeakerColorHex = speakerColor,
            SpeakerConfidence = !string.IsNullOrEmpty(displayedSpeaker) ? 1.0 : 0.0,
            Text = segment.IsInterim ? $"{cleaned} …" : cleaned,
            IsInterim = segment.IsInterim,
            IsPriority = finalPriority,
            MatchedKeyword = priorityTag,
            DurationSeconds = segment.DurationSeconds,
            InferenceLatencyMs = sw.ElapsedMilliseconds
        };

        MessageTranscribed?.Invoke(msg);

        if (!segment.IsInterim)
        {
            string callerInfo = !string.IsNullOrEmpty(displayedSpeaker) ? $" · {displayedSpeaker}" : "";
            ModelStatusChanged?.Invoke(
                $"STT Ready · {backendBadge} · {sw.ElapsedMilliseconds}ms{callerInfo}",
                100.0);
        }
    }

    private string RunLocalProcessorOnDedicatedWorker(float[] paddedSamples, CancellationToken token)
    {
        var sb = new StringBuilder();
        _modelLock.Wait(token);
        try
        {
            if (_disposed || _processor == null)
                return string.Empty;

            var enumerator = _processor.ProcessAsync(paddedSamples, token).GetAsyncEnumerator(token);
            try
            {
                while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    var data = enumerator.Current;
                    if (!string.IsNullOrWhiteSpace(data.Text))
                        sb.Append(data.Text).Append(' ');
                }
            }
            finally
            {
                enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            try { _modelLock.Release(); } catch (ObjectDisposedException) { }
        }

        return sb.ToString().Trim();
    }

    private static float[] EnsureMinimumOneSecond(float[] src)
    {
        const int MinWhisperSamples = 16800; // 1.05s
        if (src.Length >= MinWhisperSamples)
            return src;

        var padded = new float[MinWhisperSamples];
        Array.Copy(src, 0, padded, 0, src.Length);
        return padded;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _queue.Writer.TryComplete();
        try { _workerCts?.Cancel(); } catch { }

        if (_workerTask != null)
        {
            try
            {
                await Task.WhenAny(_workerTask, Task.Delay(2500)).ConfigureAwait(false);
            }
            catch { }
        }

        bool lockTaken = false;
        try
        {
            lockTaken = await _modelLock.WaitAsync(2000).ConfigureAwait(false);
            var proc = Interlocked.Exchange(ref _processor, null);
            if (proc != null)
            {
                try { await proc.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            var fac = Interlocked.Exchange(ref _factory, null);
            try { fac?.Dispose(); } catch { }
        }
        catch { }
        finally
        {
            if (lockTaken)
            {
                try { _modelLock.Release(); } catch { }
            }
            try { _workerCts?.Dispose(); } catch { }
            try { _remoteClient.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).Wait(2500);
        }
        catch { }
    }
}
