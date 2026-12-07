using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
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
    private const string EmbeddedCpuPrefix = "WhisperNativeCpu.";
    private const string EmbeddedVulkanPrefix = "WhisperNativeVulkan.";
    private static bool _nativeExtracted;
    private static readonly object NativeExtractLock = new();

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(20)
    };

    private readonly SquadRosterService _squadRoster;
    private readonly DiscordIpcSpeakerService _discordIpc;
    private readonly SrsTelemetryService _srsTelemetry;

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
    private bool _activeGpuBackend;
    private string _loadedPrompt = string.Empty;

    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private volatile bool _disposed;

    public ChannelWriter<SpeechSegment> QueueWriter => _queue.Writer;
    public bool IsModelReady => _processor != null;
    public bool IsUsingGpu => _activeGpuBackend;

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

    public void StartWorker()
    {
        if (_workerTask != null)
            return;

        _workerCts = new CancellationTokenSource();
        _workerTask = Task.Run(() => WorkerLoopAsync(_workerCts.Token));
    }

    public static (GgmlType Type, string FileName, string HfFile, string FriendlySize) GetModelInfo(WhisperModelTier tier) =>
        tier switch
        {
            WhisperModelTier.TinyEn => (GgmlType.TinyEn, "ggml-tiny.en.bin", "ggml-tiny.en-q8_0.bin", "~42 MB · Ultra-Light"),
            WhisperModelTier.BaseEn => (GgmlType.BaseEn, "ggml-base.en.bin", "ggml-base.en-q8_0.bin", "~78 MB · Fast Light"),
            WhisperModelTier.LargeV3Turbo => (GgmlType.LargeV3Turbo, "ggml-large-v3-turbo.bin", "ggml-large-v3-turbo-q5_0.bin", "~547 MB · Max Turbo"),
            _ => (GgmlType.SmallEn, "ggml-small.en.bin", "ggml-small.en-q8_0.bin", "~252 MB · Sharp Radio")
        };

    private static void EnsureNativeRuntimeExtracted()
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

                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != resStream.Length)
                {
                    using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                    resStream.CopyTo(fs);
                }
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

    public async Task EnsureModelLoadedAsync(WhisperModelTier tier, bool preferGpu, string tacticalPrompt, CancellationToken token = default)
    {
        if (_disposed)
            return;

        await _modelLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            EnsureNativeRuntimeExtracted();

            var (ggmlType, fileName, hfQuantFile, _) = GetModelInfo(tier);
            string modelPath = Path.Combine(SettingsService.ModelsFolder, fileName);

            if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 1024 * 1024)
            {
                await DownloadModelWithProgressAsync(ggmlType, hfQuantFile, modelPath, token).ConfigureAwait(false);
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

            if (_processor == null || !string.Equals(_loadedPrompt, tacticalPrompt, StringComparison.Ordinal))
            {
                if (_processor != null)
                {
                    await _processor.DisposeAsync().ConfigureAwait(false);
                    _processor = null;
                }
                int threads = _activeGpuBackend
                    ? 2
                    : Math.Clamp(Environment.ProcessorCount / 4, 2, 4);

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
            }

            string accelLabel = _activeGpuBackend
                ? "Vulkan GPU"
                : $"CPU {Math.Clamp(Environment.ProcessorCount / 4, 2, 4)}T";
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

    private async Task DownloadModelWithProgressAsync(GgmlType ggmlType, string hfFile, string destinationPath, CancellationToken token)
    {
        string tempPath = destinationPath + ".part";
        string url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{hfFile}";

        ModelStatusChanged?.Invoke($"Downloading voice model ({hfFile})…", 0.0);

        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            await using var netStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                DateTime lastReport = DateTime.MinValue;

                int read;
                while ((read = await netStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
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

            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(tempPath, destinationPath);
            return;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            ModelStatusChanged?.Invoke($"Downloading {ggmlType} via WhisperGgmlDownloader…", null);
            await using var stream = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(ggmlType, cancellationToken: token).ConfigureAwait(false);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await stream.CopyToAsync(fs, token).ConfigureAwait(false);
            }
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(tempPath, destinationPath);
        }
    }

    private async Task WorkerLoopAsync(CancellationToken token)
    {
        var reader = _queue.Reader;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var segment = await reader.ReadAsync(token).ConfigureAwait(false);

                if (segment.IsInterim && reader.TryPeek(out _))
                    continue;

                var settings = SettingsProvider();

                if (_processor == null || _loadedTier != settings.ModelTier || _loadedGpuFlag != settings.UseGpuAcceleration)
                {
                    await EnsureModelLoadedAsync(
                        settings.ModelTier,
                        settings.UseGpuAcceleration,
                        settings.TacticalVocabularyPrompt,
                        token).ConfigureAwait(false);
                }

                if (_processor == null)
                    continue;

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

                var sw = Stopwatch.StartNew();
                float[] paddedSamples = EnsureMinimumOneSecond(segment.Samples16k);

                var sb = new StringBuilder();
                await _modelLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_disposed || _processor == null)
                        break;

                    await foreach (var data in _processor.ProcessAsync(paddedSamples, token).ConfigureAwait(false))
                    {
                        if (!string.IsNullOrWhiteSpace(data.Text))
                            sb.Append(data.Text).Append(' ');
                    }
                }
                finally
                {
                    try { _modelLock.Release(); } catch (ObjectDisposedException) { }
                }
                sw.Stop();

                string raw = sb.ToString().Trim();
                if (TacticalClassifier.IsLikelyHallucination(raw))
                    continue;

                string cleaned = TacticalClassifier.CleanTranscript(raw);
                if (TacticalClassifier.IsLikelyHallucination(cleaned))
                    continue;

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
                    string accel = _activeGpuBackend ? "GPU" : "CPU";
                    string callerInfo = !string.IsNullOrEmpty(displayedSpeaker) ? $" · {displayedSpeaker}" : "";
                    ModelStatusChanged?.Invoke(
                        $"STT Ready · {settings.ModelTier} [{accel}] · {sw.ElapsedMilliseconds}ms{callerInfo}",
                        100.0);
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
