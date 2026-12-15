using System.Diagnostics;
using System.Text.Json;

namespace Launcher.Core;

public sealed class RuntimeClient
{
    /// <summary>Stages <c>stop</c> may end at once: builds and an npm install are simply done again. Making keys, patching the
    /// executable and writing the GGPK are not here, because a half-written file there would be worse than a few seconds' wait.</summary>
    static readonly string[] Interruptible = ["Checking setup", "Building preparation tools", "Installing extraction dependency", "Building checkout"];

    readonly string bridge;
    public RuntimeClient(string? bridgePath = null) => bridge = bridgePath ?? Path.Combine(AppContext.BaseDirectory, "RuntimeBridge.ps1");

    /// <summary>Executable (and optional first argument, e.g. an entry DLL under <c>dotnet</c>) that handles
    /// <see cref="SqliteHelperCli.Flag"/> so the adapter performs SQLite backups and account operations natively
    /// in .NET without requiring Python.</summary>
    public static string? HelperExecutable { get; private set; }
    public static string? HelperPrefix { get; private set; }

    public static void RegisterCurrentProcessHelper()
    {
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath) || !File.Exists(processPath)) return;
        string fileName = Path.GetFileNameWithoutExtension(processPath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(entry) || !File.Exists(entry)) return;
            HelperExecutable = processPath;
            HelperPrefix = entry;
        }
        else
        {
            HelperExecutable = processPath;
            HelperPrefix = null;
        }
    }

    public async Task<BridgeResult> RunAsync(LauncherSettings settings, string action, string service = "All",
        Action<string>? log = null, CancellationToken cancellation = default,
        Action<OperationProgress>? progress = null, AccountRequest? account = null,
        string? backupId = null, ModRequest? mod = null, AccountDataRequest? accountData = null, CancellationToken stop = default, string? saveSource = null)
    {
        if (!new[] { "Inspect", "Start", "Play", "Stop", "CloseGame", "Restart", "Build", "PrepareClient", "Dependencies", "Register", "ReloadData", "Backup", "RestoreBackup", "ImportSaves", "DeleteBackup", "BuildMod", "BuildMods", "EnableMod", "DisableMod", "ReloadMod", "QueryMods", "RestoreModChoices", "InstallMod", "SaveModSettings", "UninstallMod", "SaveContentSettings", "SaveLeagueModules", "CreateLeague", "SetLeagueVisibility", "SetDisabledLeagues", "QueryAccounts", "ManageAccount", "CheckCapture", "SetupCapture", "StartCapture", "StopCapture", "FreshSaves" }.Contains(action))
            throw new ArgumentException("Unknown runtime operation.", nameof(action));
        if (!new[] { "All", "Auth", "Patch", "Gateway" }.Contains(service))
            throw new ArgumentException("Unknown service.", nameof(service));
        if (action == "Register" && account is null)
            throw new ArgumentException("Local account details are required.", nameof(account));
        if (action == "ManageAccount" && accountData is null)
            throw new ArgumentException("Reviewed account details are required.", nameof(accountData));
        string directory = Path.Combine(SettingsStore.DataDirectory, "operations", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string resultFile = Path.Combine(directory, "result.json");
        string logFile = Path.Combine(directory, "operation.log");
        var start = new ProcessStartInfo(Platform.PowerShell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = action is "Register" or "ManageAccount",
            StandardInputEncoding = action is "Register" or "ManageAccount" ? new System.Text.UTF8Encoding(false) : null,
            // No redirected streams: live.ps1 is explicitly required to run without pipes.
            WorkingDirectory = Directory.Exists(settings.RepositoryPath) ? settings.RepositoryPath : AppContext.BaseDirectory
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", bridge,
                     "-Action", action, "-RepoRoot", settings.RepositoryPath, "-Service", service, "-ResultPath", resultFile })
            start.ArgumentList.Add(argument);
        if (action == "PrepareClient" && ClientLocator.ExecutableHashesFor(ClientLocator.Needed(settings.RepositoryPath)) is { Length: > 0 } clientHashes)
        {
            start.ArgumentList.Add("-ClientExecutableHash");
            start.ArgumentList.Add(string.Join(",", clientHashes));
        }
        if (settings.UseLocalProfile) start.ArgumentList.Add("-UseLocalProfile");
        if (!settings.HotReload) start.ArgumentList.Add("-NoHotReload");
        if (!settings.AutomaticBackups) start.ArgumentList.Add("-NoBackup");
        if (settings.CaptureAreaLayouts) start.ArgumentList.Add("-CaptureAreaLayouts");
        if (backupId is not null) { start.ArgumentList.Add("-BackupId"); start.ArgumentList.Add(backupId); }
        if (saveSource is not null) { start.ArgumentList.Add("-SaveSource"); start.ArgumentList.Add(saveSource); }
        if (mod is not null)
        {
            if (!string.IsNullOrEmpty(mod.Id) && !ModSettingsForm.ValidSettingsId(mod.Id, mod.Target == "Leagues" ? "leagues" : "mods")) throw new ArgumentException("Unsupported mod ID.", nameof(mod));
            if (mod.Id.Length > 0) { start.ArgumentList.Add("-ModId"); start.ArgumentList.Add(mod.Id); }
            if (mod.Project.Length > 0) { start.ArgumentList.Add("-ModProject"); start.ArgumentList.Add(mod.Project); }
            // A batch goes as ';'-separated lists in the same order: -ModIds, and the projects, staged folders and targets it has.
            if (mod.Batch is { Count: > 0 } batch)
            {
                if (!batch.All(m => ModCatalog.ValidId(m.Id))) throw new ArgumentException("Unsupported mod ID.", nameof(mod));
                void List(string name, Func<ModRequest, string> part)
                {
                    if (batch.All(m => part(m).Length == 0)) return;
                    if (batch.Any(m => part(m).Length == 0 || part(m).Contains(';'))) throw new ArgumentException("Unsupported mod batch.", nameof(mod));
                    start.ArgumentList.Add(name); start.ArgumentList.Add(string.Join(';', batch.Select(part)));
                }
                List("-ModIds", m => m.Id);
                List("-ModProjects", m => m.Project);
                List("-ModStageds", m => m.Staged);
                List("-ModTargets", m => m.Target);
            }
            if (mod.Staged.Length > 0) { start.ArgumentList.Add("-ModStaged"); start.ArgumentList.Add(mod.Staged); }
            if (mod.Target is "Origin" or "Binaries" or "Source" or "Modules" or "Leagues") { start.ArgumentList.Add("-ModTarget"); start.ArgumentList.Add(mod.Target); }
            if (mod.ExpectedHash.Length > 0) { start.ArgumentList.Add("-ModExpectedHash"); start.ArgumentList.Add(mod.ExpectedHash); }
        }
        // Never inherit a developer shell's Game_* overrides into an unrelated checkout.
        foreach (string key in start.Environment.Keys.Where(k => k.StartsWith("Game_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        foreach (string key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
        // The adapter keeps its files where Waypoint does.
        start.Environment["WAYPOINT_DATA"] = SettingsStore.DataDirectory;
        start.Environment["WAYPOINT_BACKUPS"] = SettingsStore.BackupsDirectory;
        if (!string.IsNullOrEmpty(HelperExecutable))
        {
            start.Environment["WAYPOINT_HELPER"] = HelperExecutable;
            if (!string.IsNullOrEmpty(HelperPrefix)) start.Environment["WAYPOINT_HELPER_PREFIX"] = HelperPrefix;
            else start.Environment.Remove("WAYPOINT_HELPER_PREFIX");
        }
        else
        {
            start.Environment.Remove("WAYPOINT_HELPER");
            start.Environment.Remove("WAYPOINT_HELPER_PREFIX");
        }
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        if (action is not ("Inspect" or "QueryAccounts")) log?.Invoke(action == "ManageAccount"
            ? "ManageAccount · local operation started."
            : $"{action} {service} · operation log: {Path.Combine(directory, action == "Register" ? "account-service.log" : "operation.log")}");
        using var process = Process.Start(start) ?? throw new IOException("Could not start the LocalExile adapter.");
        if (action is "Register" or "ManageAccount")
        {
            await process.StandardInput.WriteLineAsync(action == "Register" ? JsonSerializer.Serialize(account) : JsonSerializer.Serialize(accountData));
            process.StandardInput.Close();
        }
        long position = 0;
        string progressFile = Path.Combine(directory, "progress.json");
        string stopFile = Path.Combine(directory, "stop.request");
        string lastProgress = "", stage = "Checking setup";
        var reader = new OperationProgressReader();
        void Output(string text)
        {
            log?.Invoke(text);
            foreach (string detail in reader.Append(text))
            {
                string extractionLog = Path.Combine(settings.RepositoryPath, "logs", "extract-" + detail["Extracting ".Length..].Replace(' ', '-') + ".log");
                progress?.Invoke(new("Extracting data", detail, extractionLog));
            }
        }
        async Task ReadProgress()
        {
            if (File.Exists(progressFile) && progress is not null)
            {
                try
                {
                    // Allow the adapter to atomically replace this file while we read the previous stage.
                    await using var stream = new FileStream(progressFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var stageReader = new StreamReader(stream);
                    string value = await stageReader.ReadToEndAsync();
                    if (value != lastProgress)
                    {
                        var update = JsonSerializer.Deserialize<OperationProgress>(value, SettingsStore.JsonOptions);
                        if (update is not null) { stage = update.Stage; progress(update); }
                        lastProgress = value;
                    }
                }
                catch (IOException) { }
                catch (JsonException) { }
            }
        }
        while (!process.HasExited)
        {
            await ReadProgress();
            if (stop.IsCancellationRequested)
            {
                if (!File.Exists(stopFile)) await File.WriteAllTextAsync(stopFile, "");
                if (Interruptible.Contains(stage))
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    await process.WaitForExitAsync(CancellationToken.None);
                    stop.ThrowIfCancellationRequested();
                }
            }
            if (File.Exists(logFile)) position = await ReadNewTextAsync(logFile, position, Output);
            // Cancellation stops waiting only for read-only inspection. Runtime work must finish or report failure;
            // killing the script could leave a build or a half-started environment behind.
            if (action is "Inspect" or "QueryAccounts") cancellation.ThrowIfCancellationRequested();
            await Task.Delay(300, action is "Inspect" or "QueryAccounts" ? cancellation : CancellationToken.None);
        }
        if (File.Exists(logFile)) await ReadNewTextAsync(logFile, position, Output);
        await ReadProgress();
        if (!File.Exists(resultFile)) throw new IOException($"The adapter exited ({process.ExitCode}) without a result. Read {logFile}.");
        var result = JsonSerializer.Deserialize<BridgeResult>(await File.ReadAllTextAsync(resultFile), SettingsStore.JsonOptions)
            ?? throw new IOException("The runtime adapter returned an empty result.");
        if (action is "Inspect" or "QueryAccounts") Directory.Delete(directory, true); // Only this call's new, private result directory.
        return result;
    }

    static async Task<long> ReadNewTextAsync(string path, long offset, Action<string> append)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            string text = await reader.ReadToEndAsync();
            if (text.Length != 0) append(text);
            return stream.Position;
        }
        catch (IOException) { return offset; }
    }
}

public sealed record AccountRequest(string Name, string Password, string ExpectedDatabase = "");
