using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NotMEM.App.Services;

public sealed record WhisperModelOption(
    string RepoId,
    string FolderName,
    string DisplayName,
    string ShortName,
    string SizeHint);

public sealed record TranscriptionResult(
    string Text,
    string DeviceUsed,
    int ElapsedMs);

public sealed class LocalTranscriberService : IDisposable
{
    public static readonly IReadOnlyList<WhisperModelOption> AvailableModels =
    [
        new(
            RepoId: "OpenVINO/whisper-large-v3-turbo-fp16-ov",
            FolderName: "whisper-large-v3-turbo-fp16-ov",
            DisplayName: "Whisper Large v3 Turbo (แนะนำ · เร็ว + ไทย/อังกฤษ)",
            ShortName: "Turbo FP16",
            SizeHint: "~1.6 GB (ใช้แรม ~3 GB)"),
        new(
            RepoId: "OpenVINO/whisper-large-v3-turbo-int8-ov",
            FolderName: "whisper-large-v3-turbo-int8-ov",
            DisplayName: "Whisper Large v3 Turbo INT8 (เบาที่สุด)",
            ShortName: "Turbo INT8",
            SizeHint: "~0.9 GB (ใช้แรม ~2 GB)"),
        new(
            RepoId: "OpenVINO/whisper-large-v3-fp16-ov",
            FolderName: "whisper-large-v3-fp16-ov",
            DisplayName: "Whisper Large v3 Full FP16 (4–6 GB NPU)",
            ShortName: "Large v3 FP16",
            SizeHint: "~3.1 GB (ใช้แรม ~4.5–5.5 GB)")
    ];

    public static string GetShortModelName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return "Whisper";

        var match = AvailableModels.FirstOrDefault(m =>
            string.Equals(m.RepoId, modelId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.FolderName, modelId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match.ShortName;

        var slash = modelId.LastIndexOf('/');
        return slash >= 0 && slash + 1 < modelId.Length ? modelId[(slash + 1)..] : modelId;
    }

    private readonly string _appBaseDir;
    private readonly string _modelsRoot;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();

    private Process? _workerProc;
    private TaskCompletionSource<bool>? _bootTcs;
    private string? _loadedModelDir;
    private string? _loadedPreferredDevice;
    private string? _activeDevice;
    private bool _disposed;

    public string? ActiveDevice => _activeDevice;
    public event Action<string>? StatusChanged;

    public LocalTranscriberService(string appBaseDir, string modelsRoot)
    {
        _appBaseDir = appBaseDir;
        _modelsRoot = modelsRoot;
    }

    public string GetModelDirectory(WhisperModelOption model) =>
        Path.Combine(_modelsRoot, model.FolderName);

    public bool IsModelDownloaded(WhisperModelOption model)
    {
        var dir = GetModelDirectory(model);
        if (!Directory.Exists(dir))
            return false;

        // OpenVINO Whisper IR exports include encoder & decoder .xml/.bin files
        return Directory.GetFiles(dir, "*.xml", SearchOption.TopDirectoryOnly).Length >= 2;
    }

    public string? FindWorkerPythonPath()
    {
        var candidates = new[]
        {
            Path.Combine(_appBaseDir, "voice_runtime", "Scripts", "python.exe"),
            Path.GetFullPath(Path.Combine(_appBaseDir, "..", "voice_runtime", "Scripts", "python.exe"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public string? FindWorkerScriptPath(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(_appBaseDir, "voice_worker", fileName),
            Path.Combine(_appBaseDir, "src", "NotMEM.VoiceWorker", fileName),
            Path.GetFullPath(Path.Combine(_appBaseDir, "..", "src", "NotMEM.VoiceWorker", fileName))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public bool IsRuntimeReady() =>
        FindWorkerPythonPath() is not null && FindWorkerScriptPath("voice_worker.py") is not null;

    public async Task EnsureRuntimeAndModelAsync(WhisperModelOption model, CancellationToken ct = default)
    {
        var pythonExe = FindWorkerPythonPath();
        if (pythonExe is null)
        {
            StatusChanged?.Invoke("กำลังติดตั้ง Local OpenVINO NPU runtime ครั้งแรก...");
            pythonExe = await InstallLocalRuntimeAsync(ct);
        }

        var modelDir = GetModelDirectory(model);
        if (!IsModelDownloaded(model))
        {
            var setupScript = FindWorkerScriptPath("setup_voice_env.py")
                ?? throw new FileNotFoundException("ไม่พบสคริปต์ setup_voice_env.py");

            StatusChanged?.Invoke($"กำลังดาวน์โหลดโมเดล {model.FolderName} ({model.SizeHint})...");

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"\"{setupScript}\" --repo-id \"{model.RepoId}\" --target-dir \"{modelDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ไม่สามารถเริ่มตัวดาวน์โหลดโมเดลได้");
            var errBuilder = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    errBuilder.AppendLine(e.Data);
            };
            proc.BeginErrorReadLine();

            while (!proc.HasExited)
            {
                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line is null)
                    break;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("message", out var msg))
                        StatusChanged?.Invoke(msg.GetString() ?? "กำลังดาวน์โหลดโมเดล...");
                }
                catch
                {
                }
            }

            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0 || !IsModelDownloaded(model))
            {
                throw new InvalidOperationException($"ดาวน์โหลดโมเดลไม่สำเร็จ: {errBuilder}");
            }
        }

        StatusChanged?.Invoke($"โมเดล {model.FolderName} พร้อมใช้งานแบบ Local");
    }

    public async Task<string> EnsureWorkerInitializedAsync(
        WhisperModelOption model,
        string preferredDevice = "NPU",
        CancellationToken ct = default)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            var rawModelDir = GetModelDirectory(model);
            if (!IsModelDownloaded(model))
                throw new InvalidOperationException("ยังไม่ได้ติดตั้งโมเดลถอดเสียงในเครื่อง กรุณากดปุ่ม 'ติดตั้งโมเดล' ก่อนครับ");

            var modelDir = ResolveAsciiModelDir(rawModelDir, model.FolderName);
            var cacheDir = GetAsciiCacheDirectory();

            if (_workerProc is null || _workerProc.HasExited)
            {
                await StartWorkerProcessAsync(ct);
            }

            if (string.Equals(_loadedModelDir, modelDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_loadedPreferredDevice, preferredDevice, StringComparison.OrdinalIgnoreCase) &&
                _activeDevice is not null)
            {
                return _activeDevice;
            }

            var waitHint = string.Equals(preferredDevice, "NPU", StringComparison.OrdinalIgnoreCase)
                ? "กำลังโหลดโมเดลบน NPU (ครั้งแรกต่อโมเดลอาจคอมไพล์ 2-5 นาที รอบถัดไปโหลด ~9 วิ)..."
                : $"กำลังเตรียมโมเดลบน {preferredDevice} (ครั้งแรกอาจใช้เวลาครู่เดียว)...";
            StatusChanged?.Invoke(waitHint);
            var resp = await SendCommandAsync(new
            {
                cmd = "init",
                model_dir = modelDir,
                preferred_device = preferredDevice,
                cache_dir = cacheDir
            }, ct);

            _loadedModelDir = modelDir;
            _loadedPreferredDevice = preferredDevice;
            _activeDevice = resp.GetProperty("device").GetString() ?? preferredDevice;
            StatusChanged?.Invoke($"พร้อมถอดเสียง Offline ({_activeDevice})");
            return _activeDevice;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string wavPath,
        WhisperModelOption model,
        string language = "th",
        string preferredDevice = "NPU",
        CancellationToken ct = default)
    {
        await EnsureWorkerInitializedAsync(model, preferredDevice, ct);

        StatusChanged?.Invoke($"กำลังถอดเสียงบน {_activeDevice ?? preferredDevice}...");
        var resp = await SendCommandAsync(new
        {
            cmd = "transcribe",
            wav_path = wavPath,
            language
        }, ct);

        var text = resp.GetProperty("text").GetString() ?? string.Empty;
        var deviceUsed = resp.GetProperty("device").GetString() ?? (_activeDevice ?? preferredDevice);
        var elapsedMs = resp.TryGetProperty("elapsed_ms", out var msProp) ? msProp.GetInt32() : 0;
        _activeDevice = deviceUsed;

        return new TranscriptionResult(text, deviceUsed, elapsedMs);
    }

    private static bool IsPureAscii(string path) => path.All(c => c < 128);

    private static string GetAsciiBridgeRoot()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotMEM");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string GetAsciiCacheDirectory()
    {
        var cacheDir = Path.Combine(GetAsciiBridgeRoot(), "ov_cache");
        Directory.CreateDirectory(cacheDir);
        return cacheDir;
    }

    private static string EnsureAsciiJunction(string linkName, string targetDirectory)
    {
        var fullTarget = Path.GetFullPath(targetDirectory);
        if (IsPureAscii(fullTarget))
            return fullTarget;

        var bridgeRoot = GetAsciiBridgeRoot();
        if (!IsPureAscii(bridgeRoot))
            return fullTarget;

        var linkPath = Path.Combine(bridgeRoot, linkName);
        try
        {
            if (Directory.Exists(linkPath))
            {
                var info = new DirectoryInfo(linkPath);
                if (info.LinkTarget is not null &&
                    string.Equals(Path.GetFullPath(info.LinkTarget), fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return linkPath;
                }

                // Only delete if it is a reparse point / junction (never delete a real directory with data)
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(linkPath, recursive: false);
                }
                else
                {
                    return fullTarget;
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{fullTarget}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
            if (Directory.Exists(linkPath))
                return linkPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceWorker junction warning] {ex.Message}");
        }

        return fullTarget;
    }

    private string ResolveAsciiPythonPath(string rawPythonExe)
    {
        var scriptsDir = Path.GetDirectoryName(rawPythonExe);
        var runtimeDir = scriptsDir is not null ? Path.GetDirectoryName(scriptsDir) : null;
        if (string.IsNullOrEmpty(runtimeDir))
            return rawPythonExe;

        var asciiRuntimeDir = EnsureAsciiJunction("rt", runtimeDir);
        var candidate = Path.Combine(asciiRuntimeDir, "Scripts", Path.GetFileName(rawPythonExe));
        return File.Exists(candidate) ? candidate : rawPythonExe;
    }

    private string ResolveAsciiModelDir(string rawModelDir, string folderName)
    {
        var asciiModelsRoot = EnsureAsciiJunction("models", _modelsRoot);
        var candidate = Path.Combine(asciiModelsRoot, folderName);
        return Directory.Exists(candidate) ? candidate : rawModelDir;
    }

    private string ResolveAsciiScriptPath(string rawScriptPath)
    {
        var scriptDir = Path.GetDirectoryName(rawScriptPath);
        if (string.IsNullOrEmpty(scriptDir))
            return rawScriptPath;

        var asciiScriptDir = EnsureAsciiJunction("worker", scriptDir);
        var candidate = Path.Combine(asciiScriptDir, Path.GetFileName(rawScriptPath));
        return File.Exists(candidate) ? candidate : rawScriptPath;
    }

    private async Task StartWorkerProcessAsync(CancellationToken ct)
    {
        var rawPythonExe = FindWorkerPythonPath()
            ?? throw new FileNotFoundException("ไม่พบ Python OpenVINO runtime (voice_runtime)");
        var rawScriptPath = FindWorkerScriptPath("voice_worker.py")
            ?? throw new FileNotFoundException("ไม่พบ voice_worker.py");

        // OpenVINO Intel NPU plugin fails LoadLibraryA (Error 126) when runtime path contains
        // non-ASCII characters (e.g., Thai folder names). Launch through pure-ASCII LocalAppData junctions.
        var pythonExe = ResolveAsciiPythonPath(rawPythonExe);
        var scriptPath = ResolveAsciiScriptPath(rawScriptPath);

        _bootTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"-u \"{scriptPath}\"",
            WorkingDirectory = GetAsciiBridgeRoot(),
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["HF_HUB_OFFLINE"] = "1";
        psi.Environment["TRANSFORMERS_OFFLINE"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => OnWorkerOutputLine(e.Data);
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                Debug.WriteLine($"[VoiceWorker stderr] {e.Data}");
        };
        proc.Exited += (_, _) =>
        {
            _bootTcs?.TrySetException(new InvalidOperationException("Voice worker process exited unexpectedly."));
            foreach (var kv in _pending)
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(new InvalidOperationException("Voice worker stopped."));
            }
            _loadedModelDir = null;
            _activeDevice = null;
        };

        if (!proc.Start())
            throw new InvalidOperationException("ไม่สามารถเริ่ม OpenVINO voice worker ได้");

        _workerProc = proc;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() => _bootTcs.TrySetCanceled(ct));
        await _bootTcs.Task;
    }

    private void OnWorkerOutputLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement.Clone();
            var ev = root.TryGetProperty("event", out var evProp) ? evProp.GetString() : null;

            if (ev == "booted")
            {
                _bootTcs?.TrySetResult(true);
                return;
            }

            if (ev == "status" && root.TryGetProperty("message", out var msg))
            {
                StatusChanged?.Invoke(msg.GetString() ?? string.Empty);
                return;
            }

            if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                var reqId = idProp.GetString()!;
                if (_pending.TryRemove(reqId, out var tcs))
                {
                    if (ev == "error")
                    {
                        var errMsg = root.TryGetProperty("error", out var ep) ? ep.GetString() : "Worker error";
                        tcs.TrySetException(new InvalidOperationException(errMsg));
                    }
                    else
                    {
                        tcs.TrySetResult(root);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VoiceWorker parse error] {ex.Message} | line={line}");
        }
    }

    private async Task<JsonElement> SendCommandAsync(object payload, CancellationToken ct)
    {
        if (_workerProc is null || _workerProc.HasExited)
            throw new InvalidOperationException("Voice worker is not running.");

        var reqId = Guid.NewGuid().ToString("N")[..10];
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;

        // Merge id into payload JSON
        var baseJson = JsonSerializer.SerializeToNode(payload)!.AsObject();
        baseJson["id"] = reqId;
        var jsonLine = baseJson.ToJsonString();

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(reqId, out var removed))
                removed.TrySetCanceled(ct);
        });

        await _workerProc.StandardInput.WriteLineAsync(jsonLine);
        await _workerProc.StandardInput.FlushAsync();

        return await tcs.Task;
    }

    private async Task<string> InstallLocalRuntimeAsync(CancellationToken ct)
    {
        var runtimeDir = Path.Combine(_appBaseDir, "voice_runtime");
        var uvPath = FindExecutable("uv.exe") ?? "uv";
        var pythonExe = Path.Combine(runtimeDir, "Scripts", "python.exe");

        if (!File.Exists(pythonExe))
        {
            await RunSimpleProcessAsync(uvPath, $"venv \"{runtimeDir}\" --python 3.14", ct);
        }

        await RunSimpleProcessAsync(
            uvPath,
            $"pip install --python \"{pythonExe}\" openvino-genai==2026.5.1.0 numpy huggingface_hub",
            ct);

        if (!File.Exists(pythonExe))
            throw new InvalidOperationException("ติดตั้ง voice_runtime ไม่สำเร็จ");

        return pythonExe;
    }

    private static string? FindExecutable(string name)
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes", "bin", name);
        return File.Exists(local) ? local : null;
    }

    private static async Task RunSimpleProcessAsync(string fileName, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start {fileName}");
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            var err = await errTask;
            throw new InvalidOperationException($"{fileName} failed ({proc.ExitCode}): {err}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (_workerProc is { HasExited: false })
            {
                _workerProc.StandardInput.WriteLine("{\"cmd\":\"shutdown\"}");
                _workerProc.StandardInput.Flush();
                if (!_workerProc.WaitForExit(1500))
                    _workerProc.Kill();
            }
            _workerProc?.Dispose();
        }
        catch
        {
        }
        _initLock.Dispose();
    }
}
