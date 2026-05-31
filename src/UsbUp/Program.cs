using System.Globalization;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.ServiceProcess;
using System.Management;
using WinForms = System.Windows.Forms;
using Microsoft.Data.Sqlite;
using MetadataExtractor.Formats.Exif;
using MetadataDirectory = MetadataExtractor.Directory;
using MetadataImageReader = MetadataExtractor.ImageMetadataReader;

namespace UsbUp;

internal static class Program
{
    [STAThread]
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
            var configPath = GetOption(args, "--config");
            if (command != "service")
            {
                Console.OutputEncoding = Encoding.UTF8;
            }

            if (command is "help" or "-h" or "--help")
            {
                PrintHelp();
                return 0;
            }

            if (command == "init-config")
            {
                var target = configPath ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                AppConfig.WriteSampleConfig(target, overwrite: HasFlag(args, "--force"));
                Console.WriteLine($"Config written: {target}");
                return 0;
            }

            if (command == "install-service")
            {
                return InstallService(args, configPath);
            }

            if (command == "uninstall-service")
            {
                return RunSc("delete", GetServiceName(args));
            }

            if (command == "start-service")
            {
                return RunSc("start", GetServiceName(args));
            }

            if (command == "stop-service")
            {
                return RunSc("stop", GetServiceName(args));
            }

            if (command == "service")
            {
                ServiceBase.Run(new UsbUpWindowsService(configPath, GetServiceName(args)));
                return 0;
            }

            var runtime = await BuildRuntimeAsync(configPath);

            switch (command)
            {
                case "check-card":
                    return await CheckCardAsync(args, runtime.Config, runtime.Logger);
                case "scan":
                    return await ScanAsync(args, runtime.Config, runtime.Logger);
                case "plan":
                    return await PlanAsync(args, runtime.Config, runtime.Logger);
                case "sync":
                    return await SyncAsync(args, runtime.Orchestrator);
                case "eject":
                    return Eject(args, runtime.Config, runtime.Logger);
                case "watch":
                    return await WatchAsync(runtime.Config, runtime.Orchestrator, runtime.Logger, CancellationToken.None);
                case "tray":
                    return RunTray(runtime);
                default:
                    Console.Error.WriteLine($"Unknown command: {command}");
                    PrintHelp();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<AppRuntime> BuildRuntimeAsync(string? configPath)
    {
        var config = AppConfig.Load(configPath);
        var logger = new AppLogger(config.LogDirectory);
        var database = new SyncDatabase(config.DatabasePath);
        await database.InitializeAsync();

        var orchestrator = new CardSyncOrchestrator(
            config,
            logger,
            new CardDetector(config),
            new MediaScanner(config),
            new MetadataReader(logger),
            new PathPlanner(config),
            new FileSyncer(config, logger),
            database,
            new DingTalkNotifier(config, logger),
            new VolumeEjector(config, logger));

        return new AppRuntime(config, logger, orchestrator);
    }

    private static async Task<int> CheckCardAsync(string[] args, AppConfig config, AppLogger logger)
    {
        var driveRoot = NormalizeDrive(RequireArg(args, 1, "drive root"));
        var detector = new CardDetector(config);
        var card = await detector.IdentifyAsync(driveRoot);
        if (card is null)
        {
            Console.WriteLine("Card not allowed or marker not found.");
            return 3;
        }

        logger.Info($"Card accepted: {card.CardId} ({card.Name}) at {driveRoot}");
        Console.WriteLine($"CardId: {card.CardId}");
        Console.WriteLine($"Name: {card.Name}");
        Console.WriteLine($"Drive: {driveRoot}");
        return 0;
    }

    private static async Task<int> ScanAsync(string[] args, AppConfig config, AppLogger logger)
    {
        var driveRoot = NormalizeDrive(RequireArg(args, 1, "drive root"));
        var detector = new CardDetector(config);
        var card = await detector.IdentifyAsync(driveRoot);
        if (card is null)
        {
            Console.WriteLine("Card not allowed or marker not found.");
            return 3;
        }

        var files = await new MediaScanner(config).ScanAsync(driveRoot, card);
        var photoCount = files.Count(f => f.MediaType == MediaType.Photos);
        var videoCount = files.Count(f => f.MediaType == MediaType.Videos);
        var totalBytes = files.Sum(f => f.Size);

        logger.Info($"Scan complete: {files.Count} files, {FormatBytes(totalBytes)}.");
        Console.WriteLine($"Card: {card.Name} ({card.CardId})");
        Console.WriteLine($"Photos: {photoCount}");
        Console.WriteLine($"Videos: {videoCount}");
        Console.WriteLine($"Total: {files.Count}");
        Console.WriteLine($"Size: {FormatBytes(totalBytes)}");
        return 0;
    }

    private static async Task<int> SyncAsync(string[] args, CardSyncOrchestrator orchestrator)
    {
        var driveRoot = NormalizeDrive(RequireArg(args, 1, "drive root"));
        var summary = await orchestrator.SyncDriveAsync(driveRoot);
        PrintSummary(summary);
        return summary.FailedCount == 0 ? 0 : 4;
    }

    private static int Eject(string[] args, AppConfig config, AppLogger logger)
    {
        var driveRoot = NormalizeDrive(RequireArg(args, 1, "drive root"));
        var result = new VolumeEjector(config, logger).Eject(driveRoot);
        Console.WriteLine(result.Message);
        return result.SafeToRemove ? 0 : 6;
    }

    private static async Task<int> PlanAsync(string[] args, AppConfig config, AppLogger logger)
    {
        var driveRoot = NormalizeDrive(RequireArg(args, 1, "drive root"));
        var detector = new CardDetector(config);
        var card = await detector.IdentifyAsync(driveRoot);
        if (card is null)
        {
            Console.WriteLine("Card not allowed or marker not found.");
            return 3;
        }

        var scanner = new MediaScanner(config);
        var metadataReader = new MetadataReader(logger);
        var pathPlanner = new PathPlanner(config);
        var files = await scanner.ScanAsync(driveRoot, card);
        var report = new PlanReport();

        foreach (var file in files)
        {
            var metadata = await metadataReader.ReadAsync(file);
            var target = pathPlanner.Plan(file, metadata, card);
            if (!File.Exists(target.Path))
            {
                report.WouldCopy++;
                report.WouldCopyBytes += file.Size;
                report.AddSample(report.WouldCopySamples, $"{file.RelativePath} -> {target.Path}");
                continue;
            }

            var targetInfo = new FileInfo(target.Path);
            if (targetInfo.Length != file.Size)
            {
                report.Conflicts++;
                report.AddSample(report.ConflictSamples, $"{file.RelativePath} -> {target.Path} (size differs)");
                continue;
            }

            if (!config.Sync.VerifyHash)
            {
                report.ExistingSame++;
                continue;
            }

            var sourceHash = await FileSyncer.HashFileAsync(file.FullPath);
            var targetHash = await FileSyncer.HashFileAsync(target.Path);
            if (sourceHash.Equals(targetHash, StringComparison.OrdinalIgnoreCase))
            {
                report.ExistingSame++;
            }
            else
            {
                report.Conflicts++;
                report.AddSample(report.ConflictSamples, $"{file.RelativePath} -> {target.Path} (hash differs)");
            }
        }

        Console.WriteLine("Plan finished");
        Console.WriteLine($"Card: {card.Name} ({card.CardId})");
        Console.WriteLine($"Drive: {driveRoot}");
        Console.WriteLine($"Scanned: {files.Count}");
        Console.WriteLine($"Already exists: {report.ExistingSame}");
        Console.WriteLine($"Would copy: {report.WouldCopy}");
        Console.WriteLine($"Would copy size: {FormatBytes(report.WouldCopyBytes)}");
        Console.WriteLine($"Conflicts: {report.Conflicts}");

        if (report.WouldCopySamples.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Would copy samples:");
            foreach (var sample in report.WouldCopySamples)
            {
                Console.WriteLine($"  {sample}");
            }
        }

        if (report.ConflictSamples.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Conflict samples:");
            foreach (var sample in report.ConflictSamples)
            {
                Console.WriteLine($"  {sample}");
            }
        }

        return report.Conflicts == 0 ? 0 : 5;
    }

    private static async Task<int> WatchAsync(AppConfig config, CardSyncOrchestrator orchestrator, AppLogger logger, CancellationToken ct, Action<string>? onStatus = null)
    {
        using var watcher = new DriveWatchCoordinator(config, orchestrator, logger, onStatus);
        watcher.Start();
        logger.Info("Watching drive insert events via WMI. Press Ctrl+C to stop.");
        onStatus?.Invoke("正在监听插卡事件");
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return 0;
    }

    private static int RunTray(AppRuntime runtime)
    {
        WinForms.Application.EnableVisualStyles();
        WinForms.Application.SetCompatibleTextRenderingDefault(false);
        using var tray = new UsbUpTrayApp(runtime);
        WinForms.Application.Run(tray);
        return 0;
    }

    private static int InstallService(string[] args, string? configPath)
    {
        var serviceName = GetServiceName(args);
        var displayName = GetOption(args, "--display-name") ?? "UsbUp Card Sync";
        var resolvedConfig = ResolveServiceConfigPath(configPath);
        var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "UsbUp.exe");
        var binPath = $"\"{exePath}\" service --config \"{resolvedConfig}\" --name \"{serviceName}\"";
        var scArgs = new List<string> { "create", serviceName, $"binPath= {binPath}", "start= auto", $"DisplayName= {displayName}" };
        var user = GetOption(args, "--user");
        var password = GetOption(args, "--password");
        if (!string.IsNullOrWhiteSpace(user))
        {
            scArgs.Add($"obj= {user}");
            if (!string.IsNullOrWhiteSpace(password))
            {
                scArgs.Add($"password= {password}");
            }
        }

        var createExit = RunSc(scArgs.ToArray());
        if (createExit != 0)
        {
            return createExit;
        }

        RunSc("description", serviceName, "UsbUp watches camera cards and syncs media to NAS.");
        Console.WriteLine($"Service installed: {serviceName}");
        Console.WriteLine($"Config: {resolvedConfig}");
        Console.WriteLine($"Account: {(string.IsNullOrWhiteSpace(user) ? "LocalSystem" : user)}");
        Console.WriteLine("Start it with: UsbUp.exe start-service");
        return 0;
    }

    private static string GetServiceName(string[] args) => GetOption(args, "--name") ?? "UsbUp";

    private static string ResolveServiceConfigPath(string? configPath)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            return Path.GetFullPath(configPath);
        }

        var localConfig = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(localConfig))
        {
            return localConfig;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "UsbUp", "appsettings.json");
    }

    private static int RunSc(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "sc.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            Console.Error.WriteLine("Cannot start sc.exe.");
            return 1;
        }

        process.WaitForExit();
        var output = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd().Trim();
        if (!string.IsNullOrWhiteSpace(output))
        {
            Console.WriteLine(output);
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            Console.Error.WriteLine(error);
        }

        return process.ExitCode;
    }

    internal static bool IsCandidateDrive(AppConfig config, DriveInfo drive)
    {
        if (drive.DriveType == DriveType.Removable)
        {
            return true;
        }

        if (drive.DriveType != DriveType.Fixed)
        {
            return false;
        }

        if (File.Exists(Path.Combine(drive.RootDirectory.FullName, config.Cards.MarkerFile)))
        {
            return true;
        }

        var volume = VolumeIdentity.Read(drive.RootDirectory.FullName);
        return config.Cards.AllowedCards.Any(card => VolumeIdentity.Matches(card, volume));
    }

    private static string RequireArg(string[] args, int index, string name)
    {
        if (args.Length <= index)
        {
            throw new ArgumentException($"Missing {name}.");
        }

        return args[index];
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeDrive(string driveRoot)
    {
        if (driveRoot.Length == 2 && driveRoot[1] == ':')
        {
            return driveRoot + Path.DirectorySeparatorChar;
        }

        return Path.GetFullPath(driveRoot);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("UsbUp");
        Console.WriteLine("Commands:");
        Console.WriteLine("  init-config [--config path] [--force]");
        Console.WriteLine("  check-card <driveRoot> [--config path]");
        Console.WriteLine("  scan <driveRoot> [--config path]");
        Console.WriteLine("  plan <driveRoot> [--config path]");
        Console.WriteLine("  sync <driveRoot> [--config path]");
        Console.WriteLine("  eject <driveRoot> [--config path]");
        Console.WriteLine("  watch [--config path]");
        Console.WriteLine("  tray [--config path]");
        Console.WriteLine("  install-service [--config path] [--name UsbUp] [--display-name name] [--user account] [--password pwd]");
        Console.WriteLine("  start-service [--name UsbUp]");
        Console.WriteLine("  stop-service [--name UsbUp]");
        Console.WriteLine("  uninstall-service [--name UsbUp]");
    }

    private static void PrintSummary(SyncSummary summary)
    {
        Console.WriteLine("Sync finished");
        Console.WriteLine($"Card: {summary.CardName} ({summary.CardId})");
        Console.WriteLine($"Drive: {summary.DriveRoot}");
        Console.WriteLine($"Scanned: {summary.ScannedCount}");
        Console.WriteLine($"Synced: {summary.SyncedCount}");
        Console.WriteLine($"Skipped: {summary.SkippedCount}");
        Console.WriteLine($"Failed: {summary.FailedCount}");
        Console.WriteLine($"Size: {FormatBytes(summary.TotalBytes)}");
        Console.WriteLine($"Elapsed: {summary.Elapsed}");
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    private sealed class UsbUpWindowsService : ServiceBase
    {
        private readonly string? _configPath;
        private CancellationTokenSource? _cts;
        private Task? _watchTask;
        private AppLogger? _logger;

        public UsbUpWindowsService(string? configPath, string serviceName)
        {
            _configPath = configPath;
            ServiceName = serviceName;
            CanStop = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            _cts = new CancellationTokenSource();
            _watchTask = Task.Run(async () =>
            {
                try
                {
                    var runtime = await BuildRuntimeAsync(_configPath);
                    _logger = runtime.Logger;
                    runtime.Logger.Info("UsbUp Windows Service started.");
                    await WatchAsync(runtime.Config, runtime.Orchestrator, runtime.Logger, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _logger?.Info("UsbUp Windows Service cancellation requested.");
                }
                catch (Exception ex)
                {
                    try
                    {
                        var fallbackConfig = AppConfig.Load(_configPath);
                        new AppLogger(fallbackConfig.LogDirectory).Error("UsbUp Windows Service failed", ex);
                    }
                    catch
                    {
                        // Last resort: the service control manager will record the process failure.
                    }

                    throw;
                }
            });
        }

        protected override void OnStop()
        {
            _logger?.Info("UsbUp Windows Service stopping.");
            _cts?.Cancel();
            try
            {
                _watchTask?.Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
            {
                // Expected during service stop.
            }
            finally
            {
                _cts?.Dispose();
            }
        }

        protected override void OnShutdown() => OnStop();
    }
}

internal sealed record AppRuntime(AppConfig Config, AppLogger Logger, CardSyncOrchestrator Orchestrator);

internal sealed class DriveWatchCoordinator : IDisposable
{
    private readonly AppConfig _config;
    private readonly CardSyncOrchestrator _orchestrator;
    private readonly AppLogger _logger;
    private readonly Action<string>? _onStatus;
    private readonly Dictionary<string, DateTimeOffset> _lastStarted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private ManagementEventWatcher? _watcher;
    private bool _disposed;

    private static readonly TimeSpan MountDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(45);

    public DriveWatchCoordinator(AppConfig config, CardSyncOrchestrator orchestrator, AppLogger logger, Action<string>? onStatus = null)
    {
        _config = config;
        _orchestrator = orchestrator;
        _logger = logger;
        _onStatus = onStatus;
    }

    public void Start()
    {
        ScheduleInitialScan();
        try
        {
            _watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_VolumeChangeEvent WHERE EventType = 2"));
            _watcher.EventArrived += OnVolumeInserted;
            _watcher.Start();
            _logger.Info("WMI volume insert watcher started.");
        }
        catch (Exception ex)
        {
            _logger.Error("WMI watcher failed to start; falling back to startup scan only", ex);
            _onStatus?.Invoke("WMI 监听启动失败");
        }
    }

    private void ScheduleInitialScan()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
        {
            if (Program.IsCandidateDrive(_config, drive))
            {
                ScheduleDrive(drive.RootDirectory.FullName, "startup-scan");
            }
        }
    }

    private void OnVolumeInserted(object sender, EventArrivedEventArgs e)
    {
        var driveName = e.NewEvent.Properties["DriveName"]?.Value?.ToString();
        if (string.IsNullOrWhiteSpace(driveName))
        {
            _logger.Warn("WMI insert event did not include DriveName.");
            return;
        }

        ScheduleDrive(NormalizeDriveRoot(driveName), "wmi-insert");
    }

    public void ScheduleDrive(string driveRoot, string reason)
    {
        if (_disposed)
        {
            return;
        }

        var root = NormalizeDriveRoot(driveRoot);
        lock (_gate)
        {
            if (_active.Contains(root))
            {
                _logger.Info($"Debounce: {root} is already syncing. Reason={reason}");
                return;
            }

            if (_lastStarted.TryGetValue(root, out var lastStarted) && DateTimeOffset.UtcNow - lastStarted < DebounceWindow)
            {
                _logger.Info($"Debounce: {root} ignored within {DebounceWindow.TotalSeconds}s. Reason={reason}");
                return;
            }

            _active.Add(root);
            _lastStarted[root] = DateTimeOffset.UtcNow;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                _logger.Info($"Drive event scheduled. Drive={root}, Reason={reason}");
                _onStatus?.Invoke($"检测到 {root}，等待挂载");
                await Task.Delay(MountDelay);

                if (!Directory.Exists(root))
                {
                    _logger.Warn($"Drive disappeared before sync: {root}");
                    _onStatus?.Invoke($"{root} 已移除");
                    return;
                }

                var drive = new DriveInfo(root);
                if (!drive.IsReady || !Program.IsCandidateDrive(_config, drive))
                {
                    _logger.Info($"Drive is not a configured card: {root}");
                    _onStatus?.Invoke($"{root} 不是目标卡");
                    return;
                }

                _onStatus?.Invoke($"正在同步 {root}");
                var summary = await _orchestrator.SyncDriveAsync(root);
                _onStatus?.Invoke($"完成：成功 {summary.SyncedCount}，跳过 {summary.SkippedCount}，失败 {summary.FailedCount}");
            }
            catch (Exception ex)
            {
                _logger.Error($"Drive sync failed for {root}", ex);
                _onStatus?.Invoke($"同步失败：{root}");
            }
            finally
            {
                lock (_gate)
                {
                    _active.Remove(root);
                }
            }
        });
    }

    private static string NormalizeDriveRoot(string driveRoot)
    {
        if (driveRoot.Length == 2 && driveRoot[1] == ':')
        {
            return driveRoot + Path.DirectorySeparatorChar;
        }

        return Path.GetFullPath(driveRoot);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_watcher is not null)
        {
            try
            {
                _watcher.Stop();
            }
            catch
            {
                // Best effort shutdown.
            }

            _watcher.Dispose();
        }
    }
}

internal sealed class UsbUpTrayApp : WinForms.ApplicationContext
{
    private readonly AppRuntime _runtime;
    private readonly DriveWatchCoordinator _watcher;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _statusItem;

    public UsbUpTrayApp(AppRuntime runtime)
    {
        _runtime = runtime;
        _watcher = new DriveWatchCoordinator(_runtime.Config, _runtime.Orchestrator, _runtime.Logger, SetStatus);
        _statusItem = new WinForms.ToolStripMenuItem("Status: starting") { Enabled = false };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Open config", null, (_, _) => OpenPath(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        menu.Items.Add("Open logs", null, (_, _) => OpenPath(_runtime.Config.LogDirectory));
        menu.Items.Add("Sync E:", null, (_, _) => _watcher.ScheduleDrive("E:\\", "tray-manual"));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit tray", null, (_, _) => ExitThread());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Information,
            Text = "UsbUp",
            ContextMenuStrip = menu,
            Visible = true
        };

        _watcher.Start();
        SetStatus("watching");
    }

    private void SetStatus(string status)
    {
        if (_statusItem.Owner?.InvokeRequired == true)
        {
            _statusItem.Owner.BeginInvoke(() => SetStatus(status));
            return;
        }

        _statusItem.Text = "Status: " + status;
        _notifyIcon.Text = status.Length > 60 ? status[..60] : status;
    }

    private static void OpenPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    protected override void ExitThreadCore()
    {
        _watcher.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        base.ExitThreadCore();
    }
}

internal sealed class AppConfig
{
    public string MachineId { get; set; } = Environment.MachineName;
    public string DataDirectory { get; set; } = "";
    public CardsOptions Cards { get; set; } = new();
    public ScanOptions Scan { get; set; } = new();
    public StorageOptions Storage { get; set; } = new();
    public SyncOptions Sync { get; set; } = new();
    public DingTalkOptions DingTalk { get; set; } = new();

    public string EffectiveDataDirectory =>
        string.IsNullOrWhiteSpace(DataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "UsbUp")
            : DataDirectory;

    public string DatabasePath => Path.Combine(EffectiveDataDirectory, "usbup.db");
    public string LogDirectory => Path.Combine(EffectiveDataDirectory, "logs");

    public static AppConfig Load(string? explicitPath)
    {
        var candidates = new[]
        {
            explicitPath,
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "UsbUp", "appsettings.json")
        }.Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>();

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            throw new FileNotFoundException("No appsettings.json found. Run: UsbUp init-config");
        }

        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<AppConfig>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }) ?? new AppConfig();

        if (string.IsNullOrWhiteSpace(config.MachineId))
        {
            config.MachineId = Environment.MachineName;
        }

        Directory.CreateDirectory(config.EffectiveDataDirectory);
        Directory.CreateDirectory(config.LogDirectory);
        return config;
    }

    public static void WriteSampleConfig(string target, bool overwrite)
    {
        if (File.Exists(target) && !overwrite)
        {
            throw new IOException($"Config already exists: {target}. Use --force to overwrite.");
        }

        var source = Path.Combine(AppContext.BaseDirectory, "appsettings.sample.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        File.Copy(source, target, overwrite: true);
    }
}

internal sealed class CardsOptions
{
    public string MarkerFile { get; set; } = "USBUP_CARD_ID.txt";
    public List<AllowedCard> AllowedCards { get; set; } = [];
}

internal sealed class AllowedCard
{
    public string CardId { get; set; } = "";
    public string Name { get; set; } = "";
    public string VolumeLabel { get; set; } = "";
    public string VolumeSerial { get; set; } = "";
}

internal sealed class ScanOptions
{
    public string RootDirectory { get; set; } = "DCIM";
    public List<string> Extensions { get; set; } =
    [
        ".jpg", ".jpeg", ".png", ".heic", ".dng", ".cr2", ".nef", ".arw",
        ".mp4", ".mov", ".avi", ".mts", ".m2ts"
    ];
}

internal sealed class StorageOptions
{
    public string TargetRoot { get; set; } = "";
    public string PathPattern { get; set; } = "{cardName}\\{yyyy}\\{yyyy-MM-dd}\\{mediaType}";
}

internal sealed class SyncOptions
{
    public bool VerifyHash { get; set; } = true;
    public bool EjectAfterSync { get; set; }
    public bool OfflineDiskAfterEjectFailure { get; set; } = true;
    public int MaxRetryCountPerInsert { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 5;
}

internal sealed class DingTalkOptions
{
    public bool Enabled { get; set; }
    public string Webhook { get; set; } = "";
    [JsonPropertyName("webhook_url")]
    public string WebhookUrl { get; set; } = "";
    public string Secret { get; set; } = "";
    [JsonPropertyName("polling_interval_seconds")]
    public int PollingIntervalSeconds { get; set; } = 10;
    [JsonPropertyName("progress_interval_seconds")]
    public int ProgressIntervalSeconds { get; set; } = 300;
    [JsonPropertyName("confirmation_timeout_seconds")]
    public int ConfirmationTimeoutSeconds { get; set; } = 300;
    [JsonPropertyName("auto_confirm")]
    public bool AutoConfirm { get; set; } = true;

    public string EffectiveWebhook => string.IsNullOrWhiteSpace(Webhook) ? WebhookUrl : Webhook;
}

internal sealed class AppLogger
{
    private readonly string _logDirectory;
    private const int RetainedLogDays = 5;

    public AppLogger(string logDirectory)
    {
        _logDirectory = logDirectory;
        Directory.CreateDirectory(_logDirectory);
        CleanOldLogs();
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}";
        Console.WriteLine(line);
        var file = Path.Combine(_logDirectory, $"{DateTimeOffset.Now:yyyy-MM-dd}.log");
        File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
    }

    private void CleanOldLogs()
    {
        var oldestRetainedDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-(RetainedLogDays - 1));
        foreach (var file in Directory.EnumerateFiles(_logDirectory, "*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var logDate))
            {
                continue;
            }

            if (logDate < oldestRetainedDate)
            {
                TryDeleteLog(file);
            }
        }
    }

    private static void TryDeleteLog(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch
        {
            // Best-effort cleanup; logging should never fail because old logs are locked.
        }
    }
}

internal sealed class CardDetector(AppConfig config)
{
    public Task<CardIdentity?> IdentifyAsync(string driveRoot)
    {
        var markerPath = Path.Combine(driveRoot, config.Cards.MarkerFile);
        if (File.Exists(markerPath))
        {
            var values = File.ReadAllLines(markerPath)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith('#'))
                .Select(line => line.Split('=', 2))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim(), StringComparer.OrdinalIgnoreCase);

            if (values.TryGetValue("card_id", out var cardId))
            {
                var allowed = config.Cards.AllowedCards.FirstOrDefault(c =>
                    c.CardId.Equals(cardId, StringComparison.OrdinalIgnoreCase));
                if (allowed is not null)
                {
                    return Task.FromResult<CardIdentity?>(new CardIdentity(cardId, string.IsNullOrWhiteSpace(allowed.Name) ? cardId : allowed.Name));
                }
            }
        }

        var volume = VolumeIdentity.Read(driveRoot);
        var volumeAllowed = config.Cards.AllowedCards.FirstOrDefault(card => VolumeIdentity.Matches(card, volume));
        if (volumeAllowed is null)
        {
            return Task.FromResult<CardIdentity?>(null);
        }

        return Task.FromResult<CardIdentity?>(new CardIdentity(
            volumeAllowed.CardId,
            string.IsNullOrWhiteSpace(volumeAllowed.Name) ? volumeAllowed.CardId : volumeAllowed.Name));
    }
}

internal sealed record VolumeIdentity(string Label, string Serial)
{
    public static VolumeIdentity Read(string driveRoot)
    {
        var root = Path.GetPathRoot(driveRoot) ?? driveRoot;
        var label = "";
        try
        {
            label = new DriveInfo(root).VolumeLabel;
        }
        catch
        {
            // Keep empty label if Windows cannot read it yet.
        }

        return new VolumeIdentity(label.Trim(), ReadSerial(root));
    }

    public static bool Matches(AllowedCard card, VolumeIdentity volume)
    {
        var requiresLabel = !string.IsNullOrWhiteSpace(card.VolumeLabel);
        var requiresSerial = !string.IsNullOrWhiteSpace(card.VolumeSerial);
        if (!requiresLabel && !requiresSerial)
        {
            return false;
        }

        var labelMatches = !requiresLabel || card.VolumeLabel.Trim().Equals(volume.Label, StringComparison.OrdinalIgnoreCase);
        var serialMatches = !requiresSerial || NormalizeSerial(card.VolumeSerial).Equals(NormalizeSerial(volume.Serial), StringComparison.OrdinalIgnoreCase);
        return labelMatches && serialMatches;
    }

    private static string ReadSerial(string root)
    {
        var volumeName = root.EndsWith('\\') ? root : root + "\\";
        var volumeNameBuffer = new StringBuilder(261);
        var fileSystemNameBuffer = new StringBuilder(261);
        return GetVolumeInformation(
            volumeName,
            volumeNameBuffer,
            volumeNameBuffer.Capacity,
            out var serialNumber,
            out _,
            out _,
            fileSystemNameBuffer,
            fileSystemNameBuffer.Capacity)
            ? serialNumber.ToString("X8", CultureInfo.InvariantCulture)
            : "";
    }

    private static string NormalizeSerial(string value) =>
        value.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string lpRootPathName,
        StringBuilder lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        int nFileSystemNameSize);
}

internal sealed class MediaScanner(AppConfig config)
{
    private readonly HashSet<string> _extensions = config.Scan.Extensions
        .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Task<List<MediaFile>> ScanAsync(string driveRoot, CardIdentity card)
    {
        var root = Path.Combine(driveRoot, config.Scan.RootDirectory);
        if (!Directory.Exists(root))
        {
            return Task.FromResult(new List<MediaFile>());
        }

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => _extensions.Contains(Path.GetExtension(path)))
            .Select(path =>
            {
                var info = new FileInfo(path);
                return new MediaFile(
                    card.CardId,
                    driveRoot,
                    Path.GetRelativePath(driveRoot, path),
                    path,
                    info.Name,
                    info.Extension.ToLowerInvariant(),
                    info.Length,
                    info.LastWriteTimeUtc,
                    DetectMediaType(info.Extension));
            })
            .ToList();

        return Task.FromResult(files);
    }

    private static MediaType DetectMediaType(string extension)
    {
        var ext = extension.ToLowerInvariant();
        return ext is ".mp4" or ".mov" or ".avi" or ".mts" or ".m2ts" ? MediaType.Videos : MediaType.Photos;
    }
}

internal sealed class MetadataReader(AppLogger logger)
{
    public Task<MediaMetadata> ReadAsync(MediaFile file)
    {
        if (file.MediaType != MediaType.Photos)
        {
            return Task.FromResult(new MediaMetadata(file.LastWriteTimeUtc.ToLocalTime(), "file_mtime"));
        }

        try
        {
            var directories = MetadataImageReader.ReadMetadata(file.FullPath);
            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            var date = TryReadExifDate(subIfd, ExifDirectoryBase.TagDateTimeOriginal)
                ?? TryReadExifDate(subIfd, ExifDirectoryBase.TagDateTimeDigitized)
                ?? TryReadExifDate(ifd0, ExifDirectoryBase.TagDateTime);

            if (date.HasValue)
            {
                return Task.FromResult(new MediaMetadata(date.Value, "exif"));
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"Metadata read failed for {file.FullPath}: {ex.Message}");
        }

        return Task.FromResult(new MediaMetadata(file.LastWriteTimeUtc.ToLocalTime(), "file_mtime"));
    }

    private static DateTime? TryReadExifDate(MetadataDirectory? directory, int tag)
    {
        if (directory is null)
        {
            return null;
        }

        try
        {
            return MetadataExtractor.DirectoryExtensions.GetDateTime(directory, tag);
        }
        catch
        {
            var value = MetadataExtractor.DirectoryExtensions.GetString(directory, tag);
            if (value is null)
            {
                return null;
            }

            if (DateTime.TryParseExact(value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return parsed;
            }

            return null;
        }
    }
}

internal sealed class PathPlanner(AppConfig config)
{
    public PlannedTarget Plan(MediaFile file, MediaMetadata metadata, CardIdentity card, string? shortHash = null)
    {
        if (string.IsNullOrWhiteSpace(config.Storage.TargetRoot))
        {
            throw new InvalidOperationException("Storage.TargetRoot is empty.");
        }

        var date = metadata.ShootTime;
        var mediaType = file.MediaType.ToString();
        var directoryPattern = config.Storage.PathPattern
            .Replace("{cardId}", SanitizePathSegment(card.CardId), StringComparison.OrdinalIgnoreCase)
            .Replace("{cardName}", SanitizePathSegment(card.Name), StringComparison.OrdinalIgnoreCase)
            .Replace("{mediaType}", mediaType, StringComparison.OrdinalIgnoreCase)
            .Replace("{yyyy-MM-dd}", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{yyyy}", date.ToString("yyyy", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{MM}", date.ToString("MM", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{dd}", date.ToString("dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

        var targetDirectory = Path.Combine(config.Storage.TargetRoot, directoryPattern);
        var baseName = Path.GetFileNameWithoutExtension(file.FileName);
        var extension = Path.GetExtension(file.FileName);
        var fileName = shortHash is null
            ? SanitizeFileName(file.FileName)
            : SanitizeFileName($"{baseName}_{shortHash}{extension}");

        return new PlannedTarget(targetDirectory, fileName, Path.Combine(targetDirectory, fileName));
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "unknown" : cleaned;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }
}

internal sealed class FileSyncer(AppConfig config, AppLogger logger)
{
    private const int CopyBufferSize = 8 * 1024 * 1024;

    public async Task<FileSyncResult> SyncAsync(SyncFileRecord record, PlannedTarget target)
    {
        Directory.CreateDirectory(target.Directory);
        var finalPath = target.Path;
        string? sourceHash = record.ContentHash;

        if (File.Exists(finalPath))
        {
            var existingInfo = new FileInfo(finalPath);
            if (existingInfo.Length == record.SourceSize && !config.Sync.VerifyHash)
            {
                return FileSyncResult.Skipped(finalPath, sourceHash ?? "");
            }

            sourceHash ??= await HashFileAsync(record.FullSourcePath);
            if (existingInfo.Length == record.SourceSize)
            {
                var existingHash = await HashFileAsync(finalPath);
                if (existingHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    return FileSyncResult.Skipped(finalPath, sourceHash);
                }
            }

            finalPath = Path.Combine(
                target.Directory,
                $"{Path.GetFileNameWithoutExtension(target.FileName)}_{sourceHash[..8]}{Path.GetExtension(target.FileName)}");
        }

        var tempPath = finalPath + ".uploading." + SafeMachineId(config.MachineId);
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            await using (var source = new FileStream(record.FullSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, useAsync: true))
            await using (var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true))
            {
                await source.CopyToAsync(destination);
            }

            var tempInfo = new FileInfo(tempPath);
            if (tempInfo.Length != record.SourceSize)
            {
                throw new IOException($"Size mismatch. Source={record.SourceSize}, Target={tempInfo.Length}");
            }

            if (config.Sync.VerifyHash)
            {
                sourceHash ??= await HashFileAsync(record.FullSourcePath);
                var tempHash = await HashFileAsync(tempPath);
                if (!tempHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Hash mismatch after copy.");
                }
            }

            if (File.Exists(finalPath))
            {
                var existingInfo = new FileInfo(finalPath);
                if (existingInfo.Length == record.SourceSize && !config.Sync.VerifyHash)
                {
                    File.Delete(tempPath);
                    return FileSyncResult.Skipped(finalPath, sourceHash ?? "");
                }

                sourceHash ??= await HashFileAsync(record.FullSourcePath);
                if (existingInfo.Length == record.SourceSize)
                {
                    var existingHash = await HashFileAsync(finalPath);
                    if (existingHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(tempPath);
                        return FileSyncResult.Skipped(finalPath, sourceHash);
                    }
                }

                finalPath = Path.Combine(
                    target.Directory,
                    $"{Path.GetFileNameWithoutExtension(target.FileName)}_{sourceHash[..8]}_{DateTime.UtcNow:HHmmssfff}{Path.GetExtension(target.FileName)}");
            }

            File.Move(tempPath, finalPath);
            logger.Info($"Synced {record.FullSourcePath} -> {finalPath}");
            return FileSyncResult.Synced(finalPath, sourceHash ?? "");
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static async Task<string> HashFileAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string SafeMachineId(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}

internal sealed class SyncDatabase(string databasePath)
{
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS sync_files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                machine_id TEXT NOT NULL,
                card_id TEXT NOT NULL,
                source_root TEXT NOT NULL,
                source_relative_path TEXT NOT NULL,
                source_file_name TEXT NOT NULL,
                source_extension TEXT NOT NULL,
                source_size INTEGER NOT NULL,
                source_mtime_utc TEXT NOT NULL,
                content_hash TEXT,
                shoot_time TEXT,
                media_type TEXT NOT NULL,
                target_directory TEXT,
                target_file_name TEXT,
                target_path TEXT,
                status TEXT NOT NULL,
                error_code TEXT,
                error_message TEXT,
                retry_count INTEGER NOT NULL DEFAULT 0,
                first_seen_at TEXT NOT NULL,
                last_attempt_at TEXT,
                synced_at TEXT,
                UNIQUE(card_id, source_relative_path, source_size, source_mtime_utc)
            );
            """);
        await ExecuteAsync(connection, "CREATE INDEX IF NOT EXISTS idx_sync_files_status ON sync_files(status);");
        await ExecuteAsync(connection, "CREATE INDEX IF NOT EXISTS idx_sync_files_card_status ON sync_files(card_id, status);");
        await ExecuteAsync(connection, "UPDATE sync_files SET status = 'pending' WHERE status = 'copying';");
    }

    public async Task UpsertDiscoveredAsync(string machineId, MediaFile file)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO sync_files (
                machine_id, card_id, source_root, source_relative_path, source_file_name,
                source_extension, source_size, source_mtime_utc, media_type, status, first_seen_at
            )
            VALUES (
                $machine_id, $card_id, $source_root, $source_relative_path, $source_file_name,
                $source_extension, $source_size, $source_mtime_utc, $media_type, 'pending', $first_seen_at
            );
            """;
        command.Parameters.AddWithValue("$machine_id", machineId);
        command.Parameters.AddWithValue("$card_id", file.CardId);
        command.Parameters.AddWithValue("$source_root", file.SourceRoot);
        command.Parameters.AddWithValue("$source_relative_path", file.RelativePath);
        command.Parameters.AddWithValue("$source_file_name", file.FileName);
        command.Parameters.AddWithValue("$source_extension", file.Extension);
        command.Parameters.AddWithValue("$source_size", file.Size);
        command.Parameters.AddWithValue("$source_mtime_utc", file.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$media_type", file.MediaType.ToString());
        command.Parameters.AddWithValue("$first_seen_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<SyncFileRecord>> GetPendingForCardAsync(string cardId, string sourceRoot)
    {
        var result = new List<SyncFileRecord>();
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, machine_id, card_id, source_root, source_relative_path, source_file_name,
                   source_extension, source_size, source_mtime_utc, content_hash, shoot_time, media_type,
                   retry_count
            FROM sync_files
            WHERE card_id = $card_id AND status IN ('pending', 'failed', 'copying')
            ORDER BY source_relative_path;
            """;
        command.Parameters.AddWithValue("$card_id", cardId);

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var relative = reader.GetString(4);
            result.Add(new SyncFileRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                sourceRoot,
                relative,
                Path.Combine(sourceRoot, relative),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetInt64(7),
                DateTime.Parse(reader.GetString(8), null, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : DateTime.Parse(reader.GetString(10), null, DateTimeStyles.RoundtripKind),
                Enum.Parse<MediaType>(reader.GetString(11)),
                reader.GetInt32(12)));
        }

        return result;
    }

    public async Task MarkCopyingAsync(long id)
    {
        await ExecuteRecordAsync("UPDATE sync_files SET status = 'copying', last_attempt_at = $now WHERE id = $id;", id);
    }

    public async Task MarkSyncedAsync(long id, PlannedTarget target, string finalPath, string hash, DateTime shootTime)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sync_files
            SET status = 'synced',
                target_directory = $target_directory,
                target_file_name = $target_file_name,
                target_path = $target_path,
                content_hash = $content_hash,
                shoot_time = $shoot_time,
                error_code = NULL,
                error_message = NULL,
                synced_at = $now
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$target_directory", target.Directory);
        command.Parameters.AddWithValue("$target_file_name", Path.GetFileName(finalPath));
        command.Parameters.AddWithValue("$target_path", finalPath);
        command.Parameters.AddWithValue("$content_hash", hash);
        command.Parameters.AddWithValue("$shoot_time", shootTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    public async Task MarkSkippedAsync(long id, PlannedTarget target, string finalPath, string hash, DateTime shootTime)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sync_files
            SET status = 'skipped_duplicate',
                target_directory = $target_directory,
                target_file_name = $target_file_name,
                target_path = $target_path,
                content_hash = $content_hash,
                shoot_time = $shoot_time,
                error_code = NULL,
                error_message = NULL
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$target_directory", target.Directory);
        command.Parameters.AddWithValue("$target_file_name", Path.GetFileName(finalPath));
        command.Parameters.AddWithValue("$target_path", finalPath);
        command.Parameters.AddWithValue("$content_hash", hash);
        command.Parameters.AddWithValue("$shoot_time", shootTime.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    public async Task MarkFailedAsync(long id, string errorCode, string message)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sync_files
            SET status = 'failed',
                error_code = $error_code,
                error_message = $error_message,
                retry_count = retry_count + 1,
                last_attempt_at = $now
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$error_code", errorCode);
        command.Parameters.AddWithValue("$error_message", message);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteRecordAsync(string sql, long id)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}

internal sealed class CardSyncOrchestrator(
    AppConfig config,
    AppLogger logger,
    CardDetector cardDetector,
    MediaScanner scanner,
    MetadataReader metadataReader,
    PathPlanner pathPlanner,
    FileSyncer fileSyncer,
    SyncDatabase database,
    DingTalkNotifier notifier,
    VolumeEjector ejector)
{
    public async Task<SyncSummary> SyncDriveAsync(string driveRoot)
    {
        var started = DateTimeOffset.UtcNow;
        var card = await cardDetector.IdentifyAsync(driveRoot);
        if (card is null)
        {
            throw new InvalidOperationException($"Drive is not an allowed card: {driveRoot}");
        }

        logger.Info($"Sync started for {card.CardId} at {driveRoot}");
        var files = await scanner.ScanAsync(driveRoot, card);
        await notifier.NotifyCardDetectedAsync(config.MachineId, card, driveRoot, files.Count, files.Sum(f => f.Size));

        foreach (var file in files)
        {
            await database.UpsertDiscoveredAsync(config.MachineId, file);
        }

        var pending = await database.GetPendingForCardAsync(card.CardId, driveRoot);
        var summary = new SyncSummary(config.MachineId, card.CardId, card.Name, driveRoot)
        {
            ScannedCount = files.Count,
            TotalBytes = files.Sum(f => f.Size),
            PendingCount = pending.Count,
            PendingBytes = pending.Sum(p => p.SourceSize)
        };
        var nextProgressAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, config.DingTalk.ProgressIntervalSeconds));

        foreach (var record in pending)
        {
            if (!File.Exists(record.FullSourcePath))
            {
                await database.MarkFailedAsync(record.Id, "ReadSourceFailed", "Source file no longer exists.");
                summary.FailedCount++;
                summary.Failures.Add(record.RelativePath);
                summary.ProcessedCount++;
                summary.ProcessedBytes += record.SourceSize;
                if (DateTimeOffset.UtcNow >= nextProgressAt)
                {
                    await notifier.NotifySyncProgressAsync(summary);
                    nextProgressAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, config.DingTalk.ProgressIntervalSeconds));
                }
                continue;
            }

            var attempts = 0;
            while (attempts < Math.Max(1, config.Sync.MaxRetryCountPerInsert))
            {
                attempts++;
                try
                {
                    await database.MarkCopyingAsync(record.Id);
                    var sourceFile = record.ToMediaFile();
                    var metadata = await metadataReader.ReadAsync(sourceFile);
                    var target = pathPlanner.Plan(sourceFile, metadata, card);
                    var syncResult = await fileSyncer.SyncAsync(record, target);

                    if (syncResult.Status == SyncOutcome.Synced)
                    {
                        await database.MarkSyncedAsync(record.Id, target, syncResult.FinalPath, syncResult.Hash, metadata.ShootTime);
                        summary.SyncedCount++;
                    }
                    else
                    {
                        await database.MarkSkippedAsync(record.Id, target, syncResult.FinalPath, syncResult.Hash, metadata.ShootTime);
                        summary.SkippedCount++;
                    }

                    summary.ProcessedCount++;
                    summary.ProcessedBytes += record.SourceSize;
                    break;
                }
                catch (Exception ex)
                {
                    logger.Error($"Sync failed for {record.FullSourcePath}", ex);
                    await database.MarkFailedAsync(record.Id, ClassifyError(ex), ex.Message);
                    if (attempts >= Math.Max(1, config.Sync.MaxRetryCountPerInsert))
                    {
                        summary.FailedCount++;
                        summary.Failures.Add(record.RelativePath);
                        summary.ProcessedCount++;
                        summary.ProcessedBytes += record.SourceSize;
                    }
                    else
                    {
                        await Task.Delay(TimeSpan.FromSeconds(config.Sync.RetryDelaySeconds));
                    }
                }
            }

            if (DateTimeOffset.UtcNow >= nextProgressAt)
            {
                await notifier.NotifySyncProgressAsync(summary);
                nextProgressAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, config.DingTalk.ProgressIntervalSeconds));
            }
        }

        summary.Elapsed = DateTimeOffset.UtcNow - started;
        if (config.Sync.EjectAfterSync && summary.FailedCount == 0)
        {
            summary.EjectResult = ejector.Eject(driveRoot);
        }
        else if (summary.FailedCount > 0)
        {
            summary.EjectResult = EjectResult.NotAttempted("同步存在失败文件，未自动弹出 U 盘。请确认后手动弹出。");
        }
        else
        {
            summary.EjectResult = EjectResult.NotAttempted("配置未启用自动弹出，备份完成后请手动弹出 U 盘。");
        }

        await notifier.NotifySyncCompletedAsync(summary);

        logger.Info($"Sync finished for {card.CardId}. Synced={summary.SyncedCount}, Skipped={summary.SkippedCount}, Failed={summary.FailedCount}");
        return summary;
    }

    private static string ClassifyError(Exception ex) =>
        ex switch
        {
            UnauthorizedAccessException => "AccessDenied",
            FileNotFoundException or DirectoryNotFoundException => "ReadSourceFailed",
            IOException => "IoError",
            _ => "UnexpectedError"
        };
}

internal sealed class DingTalkNotifier(AppConfig config, AppLogger logger)
{
    private static readonly HttpClient Http = new();

    public Task NotifyCardDetectedAsync(string machineId, CardIdentity card, string driveRoot, int scannedCount, long scannedBytes)
    {
        var markdown = new StringBuilder();
        markdown.AppendLine("### UsbUp 检测到相机卡");
        markdown.AppendLine();
        markdown.AppendLine($"设备：{machineId}");
        markdown.AppendLine($"卡片：{card.Name}（{card.CardId}）");
        markdown.AppendLine($"盘符：{driveRoot}");
        markdown.AppendLine($"已扫描文件：{scannedCount}");
        markdown.AppendLine($"已扫描大小：{Program.FormatBytes(scannedBytes)}");
        markdown.AppendLine($"开始时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        return SendMarkdownAsync("UsbUp 检测到相机卡", markdown.ToString());
    }

    public Task NotifySyncProgressAsync(SyncSummary summary)
    {
        summary.Elapsed = DateTimeOffset.UtcNow - summary.StartedAt;
        var percent = summary.PendingBytes > 0
            ? Math.Min(100, summary.ProcessedBytes * 100.0 / summary.PendingBytes)
            : 100;

        var markdown = new StringBuilder();
        markdown.AppendLine("### UsbUp 备份进度");
        markdown.AppendLine();
        markdown.AppendLine($"设备：{summary.MachineId}");
        markdown.AppendLine($"卡片：{summary.CardName}（{summary.CardId}）");
        markdown.AppendLine($"盘符：{summary.DriveRoot}");
        markdown.AppendLine($"进度：{summary.ProcessedCount}/{summary.PendingCount} 个文件（{percent:0.0}%）");
        markdown.AppendLine($"已处理：{Program.FormatBytes(summary.ProcessedBytes)} / {Program.FormatBytes(summary.PendingBytes)}");
        markdown.AppendLine($"已复制：{summary.SyncedCount}");
        markdown.AppendLine($"已跳过：{summary.SkippedCount}");
        markdown.AppendLine($"失败：{summary.FailedCount}");
        markdown.AppendLine($"耗时：{FormatDuration(summary.Elapsed)}");
        return SendMarkdownAsync("UsbUp 备份进度", markdown.ToString());
    }

    public async Task NotifySyncCompletedAsync(SyncSummary summary)
    {
        await SendMarkdownAsync(summary.FailedCount == 0 ? "UsbUp 备份完成" : "UsbUp 备份完成：有失败文件", BuildMarkdown(summary));
    }

    private async Task SendMarkdownAsync(string title, string markdown)
    {
        if (!config.DingTalk.Enabled || string.IsNullOrWhiteSpace(config.DingTalk.EffectiveWebhook))
        {
            return;
        }

        try
        {
            var url = BuildWebhookUrl();
            var body = new
            {
                msgtype = "markdown",
                markdown = new
                {
                    title,
                    text = markdown
                }
            };

            using var response = await Http.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            logger.Error($"钉钉通知发送失败：{title}", ex);
        }
    }

    private string BuildWebhookUrl()
    {
        if (string.IsNullOrWhiteSpace(config.DingTalk.Secret))
        {
            return config.DingTalk.EffectiveWebhook;
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var payload = $"{timestamp}\n{config.DingTalk.Secret}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(config.DingTalk.Secret));
        var sign = Uri.EscapeDataString(Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))));
        var webhook = config.DingTalk.EffectiveWebhook;
        var separator = webhook.Contains('?') ? "&" : "?";
        return $"{webhook}{separator}timestamp={timestamp}&sign={sign}";
    }

    private static string BuildMarkdown(SyncSummary summary)
    {
        var builder = new StringBuilder();
        builder.AppendLine(summary.FailedCount == 0 ? "### UsbUp 备份完成" : "### UsbUp 备份完成：有失败文件");
        builder.AppendLine();
        builder.AppendLine($"设备：{summary.MachineId}");
        builder.AppendLine($"卡片：{summary.CardName}（{summary.CardId}）");
        builder.AppendLine($"盘符：{summary.DriveRoot}");
        builder.AppendLine($"扫描文件：{summary.ScannedCount}");
        builder.AppendLine($"本次待处理：{summary.PendingCount} 个文件 / {Program.FormatBytes(summary.PendingBytes)}");
        builder.AppendLine($"已处理：{summary.ProcessedCount} 个文件 / {Program.FormatBytes(summary.ProcessedBytes)}");
        builder.AppendLine($"已复制：{summary.SyncedCount}");
        builder.AppendLine($"已跳过：{summary.SkippedCount}");
        builder.AppendLine($"失败：{summary.FailedCount}");
        builder.AppendLine($"扫描总大小：{Program.FormatBytes(summary.TotalBytes)}");
        builder.AppendLine($"耗时：{FormatDuration(summary.Elapsed)}");
        builder.AppendLine($"弹出状态：{summary.EjectResult?.Message ?? "未尝试弹出 U 盘。"}");
        builder.AppendLine($"是否可以拔出：{(summary.EjectResult?.SafeToRemove == true ? "可以安全拔出" : "暂不确认，请手动弹出或检查占用")}");

        if (summary.Failures.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("失败文件：");
            foreach (var failure in summary.Failures.Take(5))
            {
                builder.AppendLine($"- {failure}");
            }
        }

        return builder.ToString();
    }

    private static string FormatDuration(TimeSpan value) =>
        value.TotalHours >= 1 ? value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) : value.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
}

internal sealed class VolumeEjector(AppConfig config, AppLogger logger)
{
    public EjectResult Eject(string driveRoot)
    {
        var root = Path.GetPathRoot(driveRoot) ?? driveRoot;
        var diskNumber = FindDiskNumber(root);
        TryLockAndDismount(root);

        if (TryRequestDeviceEject(root))
        {
            var message = $"{driveRoot} 已安全弹出，可以拔出 U 盘。";
            logger.Info(message);
            return EjectResult.Safe(message);
        }

        if (TryShellEject(driveRoot))
        {
            var message = $"{driveRoot} 已通过系统弹出，可以拔出 U 盘。";
            logger.Info(message);
            return EjectResult.Safe(message);
        }

        if (config.Sync.OfflineDiskAfterEjectFailure && diskNumber.HasValue && TryOfflineDisk(diskNumber.Value))
        {
            var message = $"{driveRoot} 所在磁盘 {diskNumber.Value} 已离线，可以拔出 U 盘。";
            logger.Info(message);
            return EjectResult.Safe(message);
        }

        var failedMessage = $"{driveRoot} 未能自动弹出，暂不确认可以拔出。请关闭资源管理器、照片软件或终端占用后手动弹出。";
        logger.Warn(failedMessage);
        return EjectResult.Unsafe(failedMessage);
    }

    private bool TryShellEject(string driveRoot)
    {
        var normalized = NormalizeDriveItemName(driveRoot);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null)
                {
                    throw new InvalidOperationException("Shell.Application COM object is unavailable.");
                }

                var shell = Activator.CreateInstance(shellType);
                if (shell is null)
                {
                    throw new InvalidOperationException("Cannot create Shell.Application COM object.");
                }

                var namespaceObject = shellType.InvokeMember(
                    "Namespace",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    [17]);
                if (namespaceObject is null)
                {
                    throw new InvalidOperationException("Cannot open This PC namespace.");
                }

                var item = namespaceObject.GetType().InvokeMember(
                    "ParseName",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    namespaceObject,
                    [normalized]);
                if (item is null)
                {
                    throw new InvalidOperationException($"Cannot find drive item: {normalized}");
                }

                item.GetType().InvokeMember(
                    "InvokeVerb",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    item,
                    ["Eject"]);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(15));

        if (thread.IsAlive)
        {
            logger.Warn($"Eject timed out for {driveRoot}. You may need to eject it manually.");
            return false;
        }

        if (failure is not null)
        {
            logger.Warn($"Eject failed for {driveRoot}: {failure.Message}");
            return false;
        }

        Thread.Sleep(TimeSpan.FromSeconds(2));
        return !Directory.Exists(Path.GetPathRoot(driveRoot) ?? driveRoot);
    }

    private bool TryRequestDeviceEject(string root)
    {
        var diskInstanceId = FindDiskInstanceId(root);
        if (diskInstanceId is null)
        {
            logger.Warn($"Cannot resolve disk device for {root}");
            return false;
        }

        var currentDevNode = LocateDevNode(diskInstanceId);
        if (currentDevNode is null)
        {
            logger.Warn($"Cannot locate devnode: {diskInstanceId}");
            return false;
        }

        for (var level = 0; level < 3; level++)
        {
            var vetoName = new StringBuilder(512);
            var result = CM_Request_Device_Eject(currentDevNode.Value, out var vetoType, vetoName, vetoName.Capacity, 0);
            if (result == 0)
            {
                Thread.Sleep(TimeSpan.FromSeconds(3));
                if (!Directory.Exists(root))
                {
                    return true;
                }
            }

            logger.Warn($"Device eject vetoed. Level={level}, Result={result}, VetoType={vetoType}, VetoName={CleanVetoName(vetoName.ToString())}");

            if (CM_Get_Parent(out var parent, currentDevNode.Value, 0) != 0)
            {
                break;
            }

            currentDevNode = parent;
        }

        return false;
    }

    private void TryLockAndDismount(string root)
    {
        var driveLetter = root.TrimEnd('\\');
        if (driveLetter.Length < 2)
        {
            return;
        }

        using var handle = CreateFile(
            @"\\.\" + driveLetter,
            0x80000000 | 0x40000000,
            0x00000001 | 0x00000002,
            IntPtr.Zero,
            3,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            logger.Warn($"Cannot open volume {driveLetter} for dismount. Win32={Marshal.GetLastWin32Error()}");
            return;
        }

        if (!DeviceIoControl(handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            logger.Warn($"Cannot lock volume {driveLetter}. Win32={Marshal.GetLastWin32Error()}");
            return;
        }

        if (!DeviceIoControl(handle, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            logger.Warn($"Cannot dismount volume {driveLetter}. Win32={Marshal.GetLastWin32Error()}");
            return;
        }

        logger.Info($"Volume dismounted: {driveLetter}");
    }

    private static uint? LocateDevNode(string instanceId)
    {
        return CM_Locate_DevNode(out var devNode, instanceId, 0) == 0 ? devNode : null;
    }

    private static string? FindDiskInstanceId(string root)
    {
        var driveLetter = root.TrimEnd('\\').TrimEnd(':');
        if (driveLetter.Length != 1)
        {
            return null;
        }

        using var partitions = new System.Management.ManagementObjectSearcher(
            "ASSOCIATORS OF {Win32_LogicalDisk.DeviceID='" + driveLetter + ":'} WHERE AssocClass=Win32_LogicalDiskToPartition");
        foreach (System.Management.ManagementObject partition in partitions.Get())
        {
            using var drives = new System.Management.ManagementObjectSearcher(
                "ASSOCIATORS OF {Win32_DiskPartition.DeviceID='" + partition["DeviceID"] + "'} WHERE AssocClass=Win32_DiskDriveToDiskPartition");
            foreach (System.Management.ManagementObject drive in drives.Get())
            {
                return drive["PNPDeviceID"]?.ToString();
            }
        }

        return null;
    }

    private static int? FindDiskNumber(string root)
    {
        var driveLetter = root.TrimEnd('\\').TrimEnd(':');
        if (driveLetter.Length != 1)
        {
            return null;
        }

        using var partitions = new System.Management.ManagementObjectSearcher(
            "ASSOCIATORS OF {Win32_LogicalDisk.DeviceID='" + driveLetter + ":'} WHERE AssocClass=Win32_LogicalDiskToPartition");
        foreach (System.Management.ManagementObject partition in partitions.Get())
        {
            return Convert.ToInt32(partition["DiskIndex"], CultureInfo.InvariantCulture);
        }

        return null;
    }

    private bool TryOfflineDisk(int diskNumber)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"Set-Disk -Number {diskNumber} -IsOffline $true\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                logger.Warn("Cannot start PowerShell to offline disk.");
                return false;
            }

            process.WaitForExit(15000);
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort.
                }

                logger.Warn($"Set-Disk timed out for disk {diskNumber}.");
                return false;
            }

            if (process.ExitCode == 0)
            {
                return true;
            }

            var error = process.StandardError.ReadToEnd().Trim();
            var output = process.StandardOutput.ReadToEnd().Trim();
            logger.Warn($"Set-Disk failed for disk {diskNumber}. ExitCode={process.ExitCode}, Output={output}, Error={error}");
            return false;
        }
        catch (Exception ex)
        {
            logger.Warn($"Set-Disk failed for disk {diskNumber}: {ex.Message}");
            return false;
        }
    }

    private static string CleanVetoName(string value)
    {
        var cleaned = new string(value.TakeWhile(ch => ch >= 32 && ch < 127).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? value.Trim('\0') : cleaned;
    }

    private static string NormalizeDriveItemName(string driveRoot)
    {
        var root = Path.GetPathRoot(driveRoot) ?? driveRoot;
        return root.TrimEnd('\\');
    }

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNode(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Request_Device_Eject(uint dnDevInst, out uint pVetoType, StringBuilder pszVetoName, int ulNameLength, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);
}

internal sealed record CardIdentity(string CardId, string Name);

internal sealed record MediaFile(
    string CardId,
    string SourceRoot,
    string RelativePath,
    string FullPath,
    string FileName,
    string Extension,
    long Size,
    DateTime LastWriteTimeUtc,
    MediaType MediaType);

internal sealed record MediaMetadata(DateTime ShootTime, string Source);

internal sealed record PlannedTarget(string Directory, string FileName, string Path);

internal sealed record SyncFileRecord(
    long Id,
    string MachineId,
    string CardId,
    string SourceRoot,
    string RelativePath,
    string FullSourcePath,
    string FileName,
    string Extension,
    long SourceSize,
    DateTime SourceMTimeUtc,
    string? ContentHash,
    DateTime? ShootTime,
    MediaType MediaType,
    int RetryCount)
{
    public MediaFile ToMediaFile() => new(CardId, SourceRoot, RelativePath, FullSourcePath, FileName, Extension, SourceSize, SourceMTimeUtc, MediaType);
}

internal sealed record FileSyncResult(SyncOutcome Status, string FinalPath, string Hash)
{
    public static FileSyncResult Synced(string finalPath, string hash) => new(SyncOutcome.Synced, finalPath, hash);
    public static FileSyncResult Skipped(string finalPath, string hash) => new(SyncOutcome.SkippedDuplicate, finalPath, hash);
}

internal sealed class SyncSummary(string machineId, string cardId, string cardName, string driveRoot)
{
    public string MachineId { get; } = machineId;
    public string CardId { get; } = cardId;
    public string CardName { get; } = cardName;
    public string DriveRoot { get; } = driveRoot;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public int ScannedCount { get; set; }
    public int PendingCount { get; set; }
    public long PendingBytes { get; set; }
    public int ProcessedCount { get; set; }
    public long ProcessedBytes { get; set; }
    public int SyncedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
    public EjectResult? EjectResult { get; set; }
    public List<string> Failures { get; } = [];
}

internal sealed record EjectResult(bool Attempted, bool SafeToRemove, string Message)
{
    public static EjectResult Safe(string message) => new(true, true, message);
    public static EjectResult Unsafe(string message) => new(true, false, message);
    public static EjectResult NotAttempted(string message) => new(false, false, message);
}

internal enum MediaType
{
    Photos,
    Videos
}

internal enum SyncOutcome
{
    Synced,
    SkippedDuplicate
}

internal sealed class PlanReport
{
    public int ExistingSame { get; set; }
    public int WouldCopy { get; set; }
    public long WouldCopyBytes { get; set; }
    public int Conflicts { get; set; }
    public List<string> WouldCopySamples { get; } = [];
    public List<string> ConflictSamples { get; } = [];

    public void AddSample(List<string> samples, string value)
    {
        if (samples.Count < 10)
        {
            samples.Add(value);
        }
    }
}
