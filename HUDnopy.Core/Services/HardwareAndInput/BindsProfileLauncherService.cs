// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/BindsProfileLauncherService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: .binds control profile manager, SHA-256 deduplicated backup vault
//              with FileSystemWatcher auto-snapshot, and integrated Elite launcher.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages named Elite Dangerous .binds hardware profiles, rolling automatic/manual backups,
/// and integrated game launching with pre-launch profile switching.
/// </summary>
public sealed class BindsProfileLauncherService : IDisposable
{
    private const string SteamEliteUri = "steam://rungameid/359320";
    private const string EpicEliteUri = "com.epicgames.launcher://apps/9c203b6ed35846e8a4a9ff1e314f6593?action=launch&silent=true";

    internal sealed class VaultManifestDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Reason { get; set; } = "";
        public string CreatedUtc { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
        public string ContentHash { get; set; } = "";
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
        public string PrimaryPresetName { get; set; } = "";
    }

    private readonly ConfigService _configService;
    private readonly BindingsService _bindingsService;

    private string Loc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly string _vaultRoot;
    private readonly string _backupsRoot;
    private readonly string _profilesRoot;
    private readonly Lock _sync = new();

    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private string? _watchedFolder;
    private long _suppressWatcherUntilTickMs;
    private int _disposed;
    private volatile BindsLauncherSnapshot _current = BindsLauncherSnapshot.Empty;

    public BindsLauncherSnapshot Current => _current;

    public event Action<BindsLauncherSnapshot>? SnapshotUpdated;

    public BindsProfileLauncherService(
        ConfigService configService,
        BindingsService bindingsService,
        string? vaultRootOverride = null)
    {
        _configService = configService;
        _bindingsService = bindingsService;

        if (!string.IsNullOrWhiteSpace(vaultRootOverride))
        {
            _vaultRoot = Path.GetFullPath(vaultRootOverride);
        }
        else
        {
            string? configDir = Path.GetDirectoryName(configService.ConfigFilePath);
            _vaultRoot = !string.IsNullOrWhiteSpace(configDir)
                ? Path.Combine(configDir, "BindsVault")
                : HttpClientHeaderDefaults.GetLocalDataPath("BindsVault");
        }

        _backupsRoot = Path.Combine(_vaultRoot, "backups");
        _profilesRoot = Path.Combine(_vaultRoot, "profiles");
        try
        {
            Directory.CreateDirectory(_backupsRoot);
            Directory.CreateDirectory(_profilesRoot);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"Unable to pre-create vault folders under '{_vaultRoot}': {ex.Message}");
        }

        RefreshConfig();
    }

    /// <summary>
    /// Synchronizes watcher state with AppConfig and publishes a fresh vault snapshot.
    /// </summary>
    public void RefreshConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string bindsFolder;
        bool autoBackup;
        lock (ConfigService.StateSyncRoot)
        {
            bindsFolder = (_configService.Current.BindingsFolderPath ?? "").Trim();
            autoBackup = _configService.Current.EnableAutoBindsBackup;
        }

        BindsLauncherSnapshot snapshot;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            ConfigureWatcherLocked(autoBackup ? bindsFolder : null);
            snapshot = BuildSnapshotLocked(statusMessage: null);
            _current = snapshot;
        }

        RaiseSnapshotUpdated(snapshot);
    }

    /// <summary>
    /// Creates an automatic or manual snapshot of all .binds and StartPreset*.start files if their
    /// SHA-256 content differs from the latest snapshot (or always when <paramref name="force"/> is true).
    /// </summary>
    public (bool Created, string Message, BindsBackupEntry? Entry) CreateBackupIfChanged(
        string reason = "manual",
        bool force = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.", null);

        string folder = GetBindingsFolder();
        var files = CollectBindsSourceFiles(folder);
        if (files.Count == 0)
        {
            string noFilesMsg = Loc("bindsNoFilesToBackupMsg");
            var emptySnap = RefreshSnapshotLockedWithStatus(noFilesMsg);
            if (emptySnap is not null)
                RaiseSnapshotUpdated(emptySnap);
            return (false, noFilesMsg, null);
        }

        var fileContents = ReadFilesWithHash(files, out string hash, out long totalBytes);
        string activePreset = _bindingsService.ActivePresetName;
        string cleanReason = string.IsNullOrWhiteSpace(reason) ? "manual" : reason.Trim();

        BindsBackupEntry? createdEntry = null;
        BindsLauncherSnapshot? published = null;
        bool created = false;
        string msg;

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Service disposed.", null);

            var existing = LoadBackupsLocked();
            var latest = existing.FirstOrDefault();
            if (!force && latest is not null &&
                string.Equals(latest.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                msg = $"No changes since backup {latest.Id}.";
                published = BuildSnapshotLocked(msg, existing);
                _current = published;
            }
            else
            {
                string id = GenerateUniqueTimestampId(_backupsRoot, "bkp");
                string dir = Path.Combine(_backupsRoot, id);
                if (JournalEventHelpers.HasReparsePointInPath(_backupsRoot) || JournalEventHelpers.HasReparsePointInPath(dir))
                    throw new IOException("Refusing to create bindings backup through a symbolic link or reparse point.");
                Directory.CreateDirectory(dir);
                foreach (var (fileName, bytes) in fileContents)
                {
                    using var fs = new FileStream(Path.Combine(dir, fileName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }

                string nowUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
                var manifest = new VaultManifestDto
                {
                    Id = id,
                    Reason = cleanReason,
                    CreatedUtc = nowUtc,
                    ContentHash = hash,
                    FileCount = fileContents.Count,
                    TotalBytes = totalBytes,
                    PrimaryPresetName = activePreset
                };
                JournalEventHelpers.AtomicWriteUtf8File(
                    Path.Combine(dir, "manifest.json"),
                    JsonSerializer.Serialize(manifest, CoreJsonContext.Default.VaultManifestDto));

                created = true;
                createdEntry = new BindsBackupEntry(
                    id, cleanReason, nowUtc, hash, fileContents.Count, totalBytes, dir, activePreset);
                existing.Insert(0, createdEntry);
                PruneOldBackupsLocked(GetMaxBackups(), existing);
                msg = $"Backup '{id}' created ({fileContents.Count} files).";
                published = BuildSnapshotLocked(msg, existing);
                _current = published;
            }
        }

        if (published is not null)
            RaiseSnapshotUpdated(published);

        return (created, msg, createdEntry);
    }

    /// <summary>
    /// Saves the current .binds and StartPreset files into a named hardware/input profile.
    /// </summary>
    public (bool Success, string Message, BindsNamedProfileEntry? Profile) SaveCurrentAsProfile(
        string profileName,
        string description = "")
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.", null);

        string cleanName = (profileName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
            return (false, Loc("bindsProfileNameEmptyMsg"), null);

        string folder = GetBindingsFolder();
        var files = CollectBindsSourceFiles(folder);
        if (files.Count == 0)
            return (false, Loc("bindsNoFilesInFolderMsg"), null);

        var fileContents = ReadFilesWithHash(files, out string hash, out long totalBytes);
        string slug = MakeSafeProfileId(cleanName);
        string activePreset = _bindingsService.ActivePresetName;

        BindsNamedProfileEntry profileEntry;
        BindsLauncherSnapshot published;

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Service disposed.", null);

            string baseSlug = slug;
            string dir = ResolveSafeSubdirectory(_profilesRoot, slug);
            var existingManifest = TryReadManifest(Path.Combine(dir, "profile.json"));
            // Disambiguate colliding slugs produced by distinct punctuation (e.g. "HOTAS #1" vs "HOTAS-1").
            if (existingManifest is not null &&
                !string.IsNullOrWhiteSpace(existingManifest.Name) &&
                !string.Equals(existingManifest.Name, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                for (int suffix = 2; suffix <= 999; suffix++)
                {
                    string suffixStr = $"-{suffix}";
                    string prefix = baseSlug.Length + suffixStr.Length > 48
                        ? baseSlug[..(48 - suffixStr.Length)].TrimEnd('-')
                        : baseSlug;
                    string candidateSlug = prefix + suffixStr;
                    string candidateDir = ResolveSafeSubdirectory(_profilesRoot, candidateSlug);
                    var candidateMeta = TryReadManifest(Path.Combine(candidateDir, "profile.json"));
                    if (!Directory.Exists(candidateDir) ||
                        (candidateMeta is not null && string.Equals(candidateMeta.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                    {
                        slug = candidateSlug;
                        dir = candidateDir;
                        existingManifest = candidateMeta;
                        break;
                    }
                }
            }
            string nowUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            var manifest = new VaultManifestDto
            {
                Id = slug,
                Name = cleanName,
                Description = (description ?? "").Trim(),
                CreatedUtc = existingManifest?.CreatedUtc is { Length: > 0 } c ? c : nowUtc,
                UpdatedUtc = nowUtc,
                ContentHash = hash,
                FileCount = fileContents.Count,
                TotalBytes = totalBytes,
                PrimaryPresetName = activePreset
            };

            string stageDir = $"{dir}.{Guid.NewGuid():N}.tmp";
            string backupOldDir = $"{dir}.{Guid.NewGuid():N}.old";
            bool movedOld = false;
            try
            {
                if (JournalEventHelpers.HasReparsePointInPath(_profilesRoot) || JournalEventHelpers.HasReparsePointInPath(stageDir))
                    throw new IOException("Refusing to save bindings profile through a symbolic link or reparse point.");
                Directory.CreateDirectory(stageDir);
                foreach (var (fileName, bytes) in fileContents)
                {
                    using var fs = new FileStream(Path.Combine(stageDir, fileName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }

                JournalEventHelpers.AtomicWriteUtf8File(
                    Path.Combine(stageDir, "profile.json"),
                    JsonSerializer.Serialize(manifest, CoreJsonContext.Default.VaultManifestDto));

                if (Directory.Exists(dir))
                {
                    Directory.Move(dir, backupOldDir);
                    movedOld = true;
                }

                Directory.Move(stageDir, dir);

                if (movedOld && Directory.Exists(backupOldDir))
                {
                    try { Directory.Delete(backupOldDir, recursive: true); } catch { }
                }
            }
            catch
            {
                if (movedOld && !Directory.Exists(dir) && Directory.Exists(backupOldDir))
                {
                    try { Directory.Move(backupOldDir, dir); } catch { }
                }
                throw;
            }
            finally
            {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            }

            profileEntry = new BindsNamedProfileEntry(
                slug, cleanName, manifest.Description, manifest.CreatedUtc, nowUtc,
                activePreset, fileContents.Count, dir);

            published = BuildSnapshotLocked($"Profile '{cleanName}' saved ({fileContents.Count} files).");
            _current = published;
        }

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.LastSelectedBindsProfileId = slug;
        }
        _configService.Save();

        RaiseSnapshotUpdated(published);
        return (true, LocFmt("bindsProfileSavedFmt", cleanName), profileEntry);
    }

    /// <summary>
    /// Creates a pre-switch safety backup and applies a stored named profile into the Elite Bindings folder.
    /// </summary>
    public (bool Success, string Message) ApplyProfile(string profileId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        string cleanId = (profileId ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanId))
            return (false, Loc("bindsNoProfileSelectedMsg"));

        string targetFolder = GetBindingsFolder();
        if (string.IsNullOrWhiteSpace(targetFolder))
            return (false, Loc("bindsFolderPathEmptyMsg"));

        string validatedSrcDir;
        try
        {
            validatedSrcDir = ResolveSafeSubdirectory(_profilesRoot, cleanId);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        if (!Directory.Exists(validatedSrcDir))
            return (false, LocFmt("bindsProfileNotFoundFmt", cleanId));
        if (CollectBindsSourceFiles(validatedSrcDir).Count == 0)
            return (false, LocFmt("bindsProfileNoFilesFmt", cleanId));

        // Always snapshot active bindings before overwriting them.
        CreateBackupIfChanged("pre-profile-switch", force: false);

        string displayName;
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Service disposed.");

            string srcDir;
            try
            {
                srcDir = ResolveSafeSubdirectory(_profilesRoot, cleanId);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }

            if (!Directory.Exists(srcDir))
                return (false, LocFmt("bindsProfileNotFoundFmt", cleanId));

            var sourceFiles = CollectBindsSourceFiles(srcDir);
            if (sourceFiles.Count == 0)
                return (false, LocFmt("bindsProfileNoFilesFmt", cleanId));

            Directory.CreateDirectory(targetFolder);
            SuppressWatcherTemporarilyLocked(true);
            try
            {
                CopyVaultFilesToTarget(sourceFiles, targetFolder);
            }
            finally
            {
                SuppressWatcherTemporarilyLocked(false);
            }

            var meta = TryReadManifest(Path.Combine(srcDir, "profile.json"));
            displayName = string.IsNullOrWhiteSpace(meta?.Name) ? cleanId : meta!.Name;
        }

        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.LastSelectedBindsProfileId = cleanId;
        }
        _configService.Save();

        _bindingsService.ReloadBindings();

        string appliedMsg = LocFmt("bindsProfileAppliedFmt", displayName);
        BindsLauncherSnapshot published;
        lock (_sync)
        {
            published = BuildSnapshotLocked(appliedMsg);
            _current = published;
        }
        RaiseSnapshotUpdated(published);
        return (true, appliedMsg);
    }

    /// <summary>
    /// Deletes a named profile from the vault.
    /// </summary>
    public (bool Success, string Message) DeleteProfile(string profileId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        string cleanId = (profileId ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanId))
            return (false, Loc("bindsNoProfileSelectedMsg"));

        string deletedMsg = LocFmt("bindsProfileDeletedFmt", cleanId);
        BindsLauncherSnapshot published;
        lock (_sync)
        {
            string dir;
            try
            {
                dir = ResolveSafeSubdirectory(_profilesRoot, cleanId);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }

            if (!Directory.Exists(dir))
                return (false, LocFmt("bindsProfileNotFoundFmt", cleanId));

            Directory.Delete(dir, recursive: true);
            published = BuildSnapshotLocked(deletedMsg);
            _current = published;
        }

        lock (ConfigService.StateSyncRoot)
        {
            if (string.Equals(_configService.Current.LastSelectedBindsProfileId, cleanId, StringComparison.OrdinalIgnoreCase))
                _configService.Current.LastSelectedBindsProfileId = "";
        }
        _configService.Save();

        RaiseSnapshotUpdated(published);
        return (true, deletedMsg);
    }

    /// <summary>
    /// Restores a timestamped backup snapshot into the active Elite Dangerous Bindings folder.
    /// </summary>
    public (bool Success, string Message) RestoreBackup(string backupId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        string cleanId = (backupId ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanId))
            return (false, Loc("bindsNoBackupSelectedMsg"));

        string targetFolder = GetBindingsFolder();
        if (string.IsNullOrWhiteSpace(targetFolder))
            return (false, Loc("bindsFolderPathEmptyMsg"));

        string validatedBackupDir;
        try
        {
            validatedBackupDir = ResolveSafeSubdirectory(_backupsRoot, cleanId);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        if (!Directory.Exists(validatedBackupDir))
            return (false, LocFmt("bindsBackupNotFoundFmt", cleanId));
        if (CollectBindsSourceFiles(validatedBackupDir).Count == 0)
            return (false, LocFmt("bindsBackupNoFilesFmt", cleanId));

        CreateBackupIfChanged("pre-restore", force: false);

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Service disposed.");

            string srcDir;
            try
            {
                srcDir = ResolveSafeSubdirectory(_backupsRoot, cleanId);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }

            if (!Directory.Exists(srcDir))
                return (false, LocFmt("bindsBackupNotFoundFmt", cleanId));

            var sourceFiles = CollectBindsSourceFiles(srcDir);
            if (sourceFiles.Count == 0)
                return (false, LocFmt("bindsBackupNoFilesFmt", cleanId));

            Directory.CreateDirectory(targetFolder);
            SuppressWatcherTemporarilyLocked(true);
            try
            {
                CopyVaultFilesToTarget(sourceFiles, targetFolder);
            }
            finally
            {
                SuppressWatcherTemporarilyLocked(false);
            }
        }

        _bindingsService.ReloadBindings();

        string restoredMsg = LocFmt("bindsBackupRestoredFmt", cleanId);
        BindsLauncherSnapshot published;
        lock (_sync)
        {
            published = BuildSnapshotLocked(restoredMsg);
            _current = published;
        }
        RaiseSnapshotUpdated(published);
        return (true, restoredMsg);
    }

    /// <summary>
    /// Resolves and validates the target URI or local executable used to launch Elite Dangerous.
    /// </summary>
    public GameLaunchTargetResult ResolveLaunchTarget(string? modeOverride = null, string? customPathOverride = null)
    {
        string mode;
        string customPath;
        lock (ConfigService.StateSyncRoot)
        {
            mode = (modeOverride ?? _configService.Current.GameLaunchMode ?? "steam").Trim().ToLowerInvariant();
            customPath = (customPathOverride ?? _configService.Current.CustomGameLauncherPath ?? "").Trim();
        }

        return mode switch
        {
            "steam" => new GameLaunchTargetResult(true, "steam", SteamEliteUri, true, ""),
            "epic" => new GameLaunchTargetResult(true, "epic", EpicEliteUri, true, ""),
            "frontier" => ResolveFrontierLauncher(customPath),
            "custom" => ValidateCustomExecutable(customPath, "custom"),
            _ => new GameLaunchTargetResult(false, mode, "", false, $"Unsupported launch mode '{mode}'.")
        };
    }

    /// <summary>
    /// Optionally applies a selected .binds profile and launches Elite Dangerous.
    /// </summary>
    public GameLaunchResult LaunchGame(string? profileIdToApply = null, bool dryRun = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new GameLaunchResult(false, "Service disposed.", "");

        if (!string.IsNullOrWhiteSpace(profileIdToApply))
        {
            var (ok, applyMsg) = ApplyProfile(profileIdToApply);
            if (!ok)
                return new GameLaunchResult(false, applyMsg, "");
        }

        var target = ResolveLaunchTarget();
        if (!target.Valid)
            return new GameLaunchResult(false, target.ErrorMessage, "");

        if (dryRun)
            return new GameLaunchResult(true, $"Dry-run launch ready ({target.Mode}): {target.Target}", target.Target);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = target.Target,
                UseShellExecute = target.IsUri || OperatingSystem.IsWindows()
            };
            if (!target.IsUri)
                psi.WorkingDirectory = Path.GetDirectoryName(target.Target) ?? "";

            using var _ = Process.Start(psi);
            string msg = LocFmt("bindsLaunchedGameFmt", target.Mode);
            var snap = RefreshSnapshotLockedWithStatus(msg);
            if (snap is not null)
                RaiseSnapshotUpdated(snap);
            return new GameLaunchResult(true, msg, target.Target);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Launcher", $"Failed to start '{target.Target}': {ex.Message}");
            return new GameLaunchResult(false, ex.Message, target.Target);
        }
    }

    private GameLaunchTargetResult ResolveFrontierLauncher(string customHint)
    {
        if (!string.IsNullOrWhiteSpace(customHint))
        {
            var customCheck = ValidateCustomExecutable(customHint, "frontier");
            if (customCheck.Valid)
                return customCheck;
        }

        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            string[] candidates =
            [
                !string.IsNullOrWhiteSpace(localAppData) ? Path.Combine(localAppData, "Frontier_Developments", "Products", "elite-dangerous-odyssey-64", "EDLaunch.exe") : "",
                !string.IsNullOrWhiteSpace(localAppData) ? Path.Combine(localAppData, "Frontier_Developments", "EDLaunch.exe") : "",
                !string.IsNullOrWhiteSpace(programFilesX86) ? Path.Combine(programFilesX86, "Frontier", "EDLaunch", "EDLaunch.exe") : "",
                !string.IsNullOrWhiteSpace(programFiles) ? Path.Combine(programFiles, "Frontier", "EDLaunch", "EDLaunch.exe") : ""
            ];

            foreach (string candidate in candidates)
            {
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                    return new GameLaunchTargetResult(true, "frontier", Path.GetFullPath(candidate), false, "");
            }
        }

        return new GameLaunchTargetResult(
            false,
            "frontier",
            "",
            false,
            Loc("bindsEdLaunchNotFoundMsg"));
    }

    private GameLaunchTargetResult ValidateCustomExecutable(string rawPath, string mode)
    {
        string clean = (rawPath ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(clean))
            return new GameLaunchTargetResult(false, mode, "", false, Loc("bindsCustomPathEmptyMsg"));

        if (!Path.IsPathFullyQualified(clean))
            return new GameLaunchTargetResult(false, mode, "", false, Loc("bindsCustomPathInvalidMsg"));

        string full;
        try
        {
            full = Path.GetFullPath(clean);
        }
        catch (Exception ex)
        {
            return new GameLaunchTargetResult(false, mode, "", false, ex.Message);
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal) || clean.StartsWith("//", StringComparison.Ordinal))
            return new GameLaunchTargetResult(false, mode, "", false, Loc("bindsCustomPathInvalidMsg"));

        if (OperatingSystem.IsWindows() && !string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase))
            return new GameLaunchTargetResult(false, mode, "", false, Loc("bindsCustomPathInvalidMsg"));

        if (!File.Exists(full))
            return new GameLaunchTargetResult(false, mode, "", false, LocFmt("bindsExeNotFoundFmt", full));

        return new GameLaunchTargetResult(true, mode, full, false, "");
    }

    private void ConfigureWatcherLocked(string? folder)
    {
        string clean = (folder ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean) || !Directory.Exists(clean))
        {
            DisposeWatcherLocked();
            return;
        }

        string fullFolder = Path.GetFullPath(clean);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (_watcher is not null && string.Equals(_watchedFolder, fullFolder, pathComparison))
            return;

        DisposeWatcherLocked();
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(fullFolder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += OnWatchedFileEvent;
            watcher.Created += OnWatchedFileEvent;
            watcher.Renamed += OnWatchedFileEvent;
            watcher.Error += OnWatchedError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
            _watchedFolder = fullFolder;
            _debounceTimer ??= new Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("BindsVault", "OnAutoBackupTimerElapsed", OnAutoBackupTimerElapsed), null, Timeout.Infinite, Timeout.Infinite);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_watcher, watcher))
            {
                try { watcher?.Dispose(); } catch { }
            }
            AppDiagnosticsLogger.Warn("BindsVault", $"Could not watch '{fullFolder}': {ex.Message}");
            DisposeWatcherLocked();
        }
    }

    private void DisposeWatcherLocked()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnWatchedFileEvent;
            _watcher.Created -= OnWatchedFileEvent;
            _watcher.Renamed -= OnWatchedFileEvent;
            _watcher.Error -= OnWatchedError;
            _watcher.Dispose();
            _watcher = null;
        }
        _watchedFolder = null;
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void SuppressWatcherTemporarilyLocked(bool suppress)
    {
        if (_watcher is not null)
        {
            try { _watcher.EnableRaisingEvents = !suppress; } catch { }
        }
        if (suppress)
        {
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        else
        {
            // Ignore delayed OS notifications emitted right after HUDnopy itself copies vault files.
            Volatile.Write(ref _suppressWatcherUntilTickMs, Environment.TickCount64 + 750);
        }
    }

    private void OnWatchedError(object sender, ErrorEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            string message = e.GetException()?.Message ?? "unknown error";
            AppDiagnosticsLogger.Warn("BindsVault", $"FileSystemWatcher error (scheduling snapshot check): {message}");
            lock (_sync)
                _debounceTimer?.Change(1500, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown race.
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"FileSystemWatcher error callback failed: {ex.Message}");
        }
    }

    private void OnWatchedFileEvent(object sender, FileSystemEventArgs e)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (Environment.TickCount64 < Volatile.Read(ref _suppressWatcherUntilTickMs))
                return;

            string name = Path.GetFileName(e.FullPath);
            if (!IsRelevantBindsFilename(name))
                return;

            lock (_sync)
            {
                _debounceTimer?.Change(1500, Timeout.Infinite);
            }
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown race.
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"FileSystemWatcher event callback failed: {ex.Message}");
        }
    }

    private void OnAutoBackupTimerElapsed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool enabled;
        lock (ConfigService.StateSyncRoot)
        {
            enabled = _configService.Current.EnableAutoBindsBackup;
        }
        if (!enabled)
            return;

        try
        {
            CreateBackupIfChanged("auto-watch", force: false);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"Auto-backup failed: {ex.Message}");
        }
    }

    private BindsLauncherSnapshot? RefreshSnapshotLockedWithStatus(string status)
    {
        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;
            var snap = BuildSnapshotLocked(status);
            _current = snap;
            return snap;
        }
    }

    private BindsLauncherSnapshot BuildSnapshotLocked(string? statusMessage, List<BindsBackupEntry>? preloadedBackups = null)
    {
        var profiles = LoadProfilesLocked();
        var backups = preloadedBackups ?? LoadBackupsLocked();

        string bindsFolder;
        bool autoBackup;
        int maxBackups;
        string mode;
        string customPath;
        lock (ConfigService.StateSyncRoot)
        {
            bindsFolder = _configService.Current.BindingsFolderPath;
            autoBackup = _configService.Current.EnableAutoBindsBackup;
            maxBackups = _configService.Current.MaxBindsBackupSnapshots;
            mode = _configService.Current.GameLaunchMode;
            customPath = _configService.Current.CustomGameLauncherPath;
        }

        string effectiveStatus = !string.IsNullOrWhiteSpace(statusMessage)
            ? statusMessage
            : (_current.LastStatusMessage is { Length: > 0 } prev && prev != "Standby" ? prev : "Ready");

        return new BindsLauncherSnapshot(
            bindsFolder,
            _bindingsService.ActivePresetName,
            autoBackup,
            backups.Count,
            maxBackups,
            backups.FirstOrDefault()?.CreatedUtc ?? "",
            effectiveStatus,
            mode,
            customPath,
            profiles,
            backups);
    }

    private List<BindsNamedProfileEntry> LoadProfilesLocked()
    {
        var list = new List<BindsNamedProfileEntry>();
        if (!Directory.Exists(_profilesRoot) || JournalEventHelpers.HasReparsePointInPath(_profilesRoot))
            return list;

        try
        {
            foreach (string dir in Directory.GetDirectories(_profilesRoot))
            {
                string id = Path.GetFileName(dir);
                if (id.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    id.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
                    JournalEventHelpers.HasReparsePointInPath(dir))
                {
                    continue;
                }
                var meta = TryReadManifest(Path.Combine(dir, "profile.json"));
                int files = CollectBindsSourceFiles(dir).Count;
                list.Add(new BindsNamedProfileEntry(
                    id,
                    string.IsNullOrWhiteSpace(meta?.Name) ? id : meta!.Name,
                    meta?.Description ?? "",
                    meta?.CreatedUtc ?? "",
                    meta?.UpdatedUtc ?? "",
                    meta?.PrimaryPresetName ?? "",
                    files,
                    dir));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"Failed listing profiles under '{_profilesRoot}': {ex.Message}");
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private List<BindsBackupEntry> LoadBackupsLocked()
    {
        var list = new List<BindsBackupEntry>();
        if (!Directory.Exists(_backupsRoot) || JournalEventHelpers.HasReparsePointInPath(_backupsRoot))
            return list;

        try
        {
            foreach (string dir in Directory.GetDirectories(_backupsRoot))
            {
                string id = Path.GetFileName(dir);
                if (id.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    id.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
                    JournalEventHelpers.HasReparsePointInPath(dir))
                {
                    continue;
                }
                var meta = TryReadManifest(Path.Combine(dir, "manifest.json"));
                int fileCount = meta?.FileCount > 0 ? meta.FileCount : CollectBindsSourceFiles(dir).Count;
                list.Add(new BindsBackupEntry(
                    id,
                    string.IsNullOrWhiteSpace(meta?.Reason) ? "snapshot" : meta!.Reason,
                    meta?.CreatedUtc ?? id,
                    meta?.ContentHash ?? "",
                    fileCount,
                    meta?.TotalBytes ?? 0,
                    dir,
                    meta?.PrimaryPresetName ?? ""));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLogger.Warn("BindsVault", $"Failed listing backups under '{_backupsRoot}': {ex.Message}");
        }

        list.Sort((a, b) => string.CompareOrdinal(b.Id, a.Id));
        return list;
    }

    private void PruneOldBackupsLocked(int maxKeep, List<BindsBackupEntry> backups)
    {
        int safeKeep = Math.Clamp(maxKeep, 1, 200);
        for (int i = safeKeep; i < backups.Count; i++)
        {
            try
            {
                if (Directory.Exists(backups[i].BackupDirectory))
                    Directory.Delete(backups[i].BackupDirectory, recursive: true);
            }
            catch { }
        }
        if (backups.Count > safeKeep)
            backups.RemoveRange(safeKeep, backups.Count - safeKeep);
    }

    private static VaultManifestDto? TryReadManifest(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.VaultManifestDto);
        }
        catch
        {
            return null;
        }
    }

    private string GetBindingsFolder()
    {
        lock (ConfigService.StateSyncRoot)
        {
            return (_configService.Current.BindingsFolderPath ?? "").Trim();
        }
    }

    private int GetMaxBackups()
    {
        lock (ConfigService.StateSyncRoot)
        {
            return _configService.Current.MaxBindsBackupSnapshots;
        }
    }

    private static List<string> CollectBindsSourceFiles(string folder)
    {
        var files = new List<string>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) ||
            JournalEventHelpers.HasReparsePointInPath(folder))
            return files;

        foreach (string path in Directory.GetFiles(folder))
        {
            if (IsRelevantBindsFilename(Path.GetFileName(path)) &&
                !JournalEventHelpers.HasReparsePointInPath(path))
            {
                files.Add(path);
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static bool IsRelevantBindsFilename(string fileName)
    {
        return fileName.EndsWith(".binds", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("StartPreset.4.start", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("StartPreset.start", StringComparison.OrdinalIgnoreCase);
    }

    private static List<(string FileName, byte[] Bytes)> ReadFilesWithHash(
        List<string> filePaths,
        out string hexSha256,
        out long totalBytes)
    {
        var result = new List<(string FileName, byte[] Bytes)>(filePaths.Count);
        totalBytes = 0;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in filePaths)
        {
            string name = Path.GetFileName(path);
            byte[] bytes = ReadAllBytesShared(path);
            totalBytes += bytes.Length;
            result.Add((name, bytes));

            byte[] nameBytes = Encoding.UTF8.GetBytes(name.ToLowerInvariant());
            sha.AppendData(BitConverter.GetBytes(nameBytes.Length));
            sha.AppendData(nameBytes);
            sha.AppendData(BitConverter.GetBytes(bytes.Length));
            sha.AppendData(bytes);
        }

        hexSha256 = Convert.ToHexString(sha.GetHashAndReset());
        return result;
    }

    private const long MaxBindsFileBytes = 20L * 1024 * 1024;

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > MaxBindsFileBytes)
            throw new InvalidDataException($"Bindings file '{Path.GetFileName(path)}' exceeds {MaxBindsFileBytes} byte limit.");
        using var ms = new MemoryStream();
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long total = 0;
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > MaxBindsFileBytes)
                    throw new InvalidDataException($"Bindings file '{Path.GetFileName(path)}' exceeds {MaxBindsFileBytes} byte limit.");
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyVaultFilesToTarget(List<string> sourceFiles, string targetFolder)
    {
        if (JournalEventHelpers.HasReparsePointInPath(targetFolder))
            throw new IOException($"Refusing to copy bindings into reparse-point directory '{targetFolder}'.");

        foreach (string srcPath in sourceFiles)
        {
            string name = Path.GetFileName(srcPath);
            string dstPath = Path.Combine(targetFolder, name);
            if (JournalEventHelpers.HasReparsePointInPath(dstPath))
                throw new IOException($"Refusing to overwrite reparse-point bindings file '{dstPath}'.");
            string tmpPath = $"{dstPath}.{Guid.NewGuid():N}.hudnopy.tmp";
            try
            {
                byte[] data = ReadAllBytesShared(srcPath);
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(data);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmpPath, dstPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static string ResolveSafeSubdirectory(string root, string id)
    {
        if (string.IsNullOrWhiteSpace(id) ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            id.Contains("..", StringComparison.Ordinal) ||
            id.Contains('/') ||
            id.Contains('\\'))
        {
            throw new InvalidOperationException("Invalid vault entry identifier.");
        }

        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(root, id));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootFull, pathComparison))
            throw new InvalidOperationException("Vault entry path escapes root directory.");

        return combined;
    }

    private static string MakeSafeProfileId(string rawName)
    {
        var sb = new StringBuilder(rawName.Length);
        bool prevDash = false;
        foreach (char c in rawName.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevDash = false;
            }
            else if (!prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        string cleaned = sb.ToString().Trim('-');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = "profile";
        if (IsReservedWindowsDeviceName(cleaned))
            cleaned = "profile-" + cleaned;
        return cleaned.Length > 48 ? cleaned[..48].TrimEnd('-') : cleaned;
    }

    private static bool IsReservedWindowsDeviceName(string name)
    {
        string upper = name.ToUpperInvariant();
        return upper is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    private void RaiseSnapshotUpdated(BindsLauncherSnapshot snapshot)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("BindsVault", "SnapshotUpdated subscriber failed.", ex); }
        }
    }

    private static string GenerateUniqueTimestampId(string parentDir, string prefix)
    {
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string candidate = $"{prefix}-{stamp}";
        int suffix = 1;
        while (Directory.Exists(Path.Combine(parentDir, candidate)))
            candidate = $"{prefix}-{stamp}-{suffix++:D3}";
        return candidate;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            DisposeWatcherLocked();
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
