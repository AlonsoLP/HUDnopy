// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/FieldNotesService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Voice-to-Pin commander field notes database automatically tagged
//              with current star system, body, surface coordinates, and timestamp,
//              scoped per active commander FID directory.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;
using HUDnopy.Storage.Repositories;

namespace HUDnopy.Services;

/// <summary>
/// Persists quick exploration/surface field notes pinned via voice or HUD controls in SQLite WAL storage,
/// tagging each note with live star system, body, latitude, longitude, and UTC timestamp.
/// </summary>
public sealed class FieldNotesService : ICommanderScopedService, IDisposable
{
    public const string LegacyFileName = "field-notes.json";
    private const int MaxNotes = 500;
    private const int MaxNoteLength = 500;
    private const long MaxPersistedBytes = 4 * 1024 * 1024;

    private readonly EliteFileWatcherService _watcher;
    private readonly Lock _sync = new();
    private readonly Lock _ioSync = new();

    private CommanderHistoryDatabase? _historyDb;
    private CommanderHistoryRepository? _repository;
    private string _filePath;
    private string _activeScope = "default";
    private readonly List<FieldNotePersistedItem> _notes = new();
    private FieldNotesSnapshot _current = FieldNotesSnapshot.Empty;
    private int _disposed;

    /// <summary>Raised outside locks whenever notes or commander scope change.</summary>
    public event Action<FieldNotesSnapshot>? SnapshotUpdated;

    /// <summary>Latest immutable field notes snapshot.</summary>
    public FieldNotesSnapshot CurrentSnapshot => Volatile.Read(ref _current);

    /// <summary>
    /// Initializes the Field Notes store using config directory isolation or an explicit override.
    /// </summary>
    public FieldNotesService(
        ConfigService configService,
        EliteFileWatcherService watcher,
        string? storageDirectoryOverride = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));

        string initialDir = ResolveInitialDirectory(configService, storageDirectoryOverride);
        _filePath = Path.Combine(initialDir, LegacyFileName);

        lock (_ioSync)
        {
            var (db, repo, loaded, _) = OpenAndLoadRepository(_filePath);
            _historyDb = db;
            _repository = repo;
            lock (_sync)
            {
                _notes.AddRange(loaded);
                _current = BuildSnapshotLocked();
            }
        }
    }

    /// <summary>
    /// Switches the notes database to the target commander directory without mixing notes across FIDs.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetDir = Path.GetFullPath(commanderDirectory.Trim());
        string targetPath = Path.Combine(targetDir, LegacyFileName);
        string scope = Path.GetFileName(targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(scope))
            scope = "default";

        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (_sync)
        {
            if (string.Equals(_filePath, targetPath, pathCmp))
                return;
        }

        FieldNotesSnapshot snap;
        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            lock (_sync)
            {
                if (string.Equals(_filePath, targetPath, pathCmp))
                    return;
            }

            (CommanderHistoryDatabase? newDb, CommanderHistoryRepository? newRepo, List<FieldNotePersistedItem> loaded, bool targetHasData) =
                OpenAndLoadRepositorySafe(targetPath);
            CommanderHistoryDatabase? oldDb = _historyDb;
            _historyDb = newDb;
            _repository = newRepo;
            List<FieldNotePersistedItem>? notesToAdopt = null;

            lock (_sync)
            {
                _filePath = targetPath;
                _activeScope = scope;

                if (targetHasData)
                {
                    _notes.Clear();
                    _notes.AddRange(loaded);
                }
                else if (isInitialAdoption && _notes.Count > 0)
                {
                    notesToAdopt = new List<FieldNotePersistedItem>(_notes);
                }
                else
                {
                    _notes.Clear();
                }

                snap = BuildSnapshotLocked();
                Volatile.Write(ref _current, snap);
            }

            if (notesToAdopt is not null && newRepo is not null)
            {
                try { newRepo.ReplaceAllFieldNotes(notesToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to adopt field notes into SQLite: {ex.Message}"); }
            }

            oldDb?.Dispose();
        }

        PublishSnapshot(snap);
    }

    /// <summary>
    /// Pins a new field note automatically tagged with live system, body, and surface Lat/Lon if available.
    /// </summary>
    public (bool Ok, FieldNoteItem? Note, string Message) AddNote(string? text, bool hideSensitiveLocation = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, null, "Field notes service is shutting down.");

        string clean = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return (false, null, "Note text cannot be empty.");

        clean = TruncateSafe(clean, MaxNoteLength).TrimEnd();

        var state = _watcher.State;
        string sys = state is not null && !string.IsNullOrWhiteSpace(state.CurrentSystem) && state.CurrentSystem != "---"
            ? state.CurrentSystem
            : "Unknown System";
        string body = state?.BodyName ?? "";
        double? lat = state is { HasLatLong: true } && double.IsFinite(state.Latitude) ? Math.Round(state.Latitude, 4) : null;
        double? lon = state is { HasLatLong: true } && double.IsFinite(state.Longitude) ? Math.Round(state.Longitude, 4) : null;

        var entry = new FieldNotePersistedItem
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            CreatedUtc = DateTimeOffset.UtcNow,
            StarSystem = sys,
            BodyName = body,
            Latitude = lat,
            Longitude = lon,
            NoteText = clean
        };

        FieldNotesSnapshot snap;
        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return (false, null, "Field notes service is shutting down.");

            lock (_sync)
            {
                _notes.Insert(0, entry);
                if (_notes.Count > MaxNotes)
                    _notes.RemoveRange(MaxNotes, _notes.Count - MaxNotes);

                snap = BuildSnapshotLocked();
                Volatile.Write(ref _current, snap);
            }

            try
            {
                EnsureRepositoryLocked().InsertFieldNote(entry, MaxNotes);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to save field note to SQLite: {ex.Message}");
            }
        }

        PublishSnapshot(snap);

        var createdItem = snap.Notes.Count > 0 && string.Equals(snap.Notes[0].Id, entry.Id, StringComparison.Ordinal)
            ? snap.Notes[0]
            : snap.Notes.FirstOrDefault(n => string.Equals(n.Id, entry.Id, StringComparison.Ordinal));
        string loc = hideSensitiveLocation
            ? StreamerPrivacyService.RedactedTag
            : (createdItem?.LocationDisplay ?? sys);
        return (true, createdItem, $"Pinned field note at {loc}.");
    }

    /// <summary>Deletes a single field note by ID.</summary>
    public bool DeleteNote(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        string trimmedId = id.Trim();
        FieldNotesSnapshot snap;
        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            lock (_sync)
            {
                int removed = _notes.RemoveAll(n => string.Equals(n.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                    return false;

                snap = BuildSnapshotLocked();
                Volatile.Write(ref _current, snap);
            }

            try
            {
                EnsureRepositoryLocked().DeleteFieldNote(trimmedId);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to delete field note from SQLite: {ex.Message}");
            }
        }

        PublishSnapshot(snap);
        return true;
    }

    /// <summary>Builds a concise voice summary of recent pinned notes for COVAS queries.</summary>
    public string BuildVoiceSummary(bool hideSensitiveLocation = false)
    {
        var snap = CurrentSnapshot;
        if (snap.TotalCount == 0)
            return "No field notes pinned for the current commander.";

        var latest = snap.Notes[0];
        string loc = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : latest.LocationDisplay;
        return $"You have {snap.TotalCount} field note(s). Latest at {loc}: {latest.NoteText}";
    }

    private FieldNotesSnapshot BuildSnapshotLocked()
    {
        if (_notes.Count == 0)
        {
            return new FieldNotesSnapshot(
                TotalCount: 0,
                ActiveCommanderScope: _activeScope,
                SummaryText: $"No field notes pinned ({_activeScope}).",
                Notes: Array.Empty<FieldNoteItem>());
        }

        var items = new List<FieldNoteItem>(_notes.Count);
        foreach (var n in _notes)
        {
            string loc = n.StarSystem;
            if (!string.IsNullOrWhiteSpace(n.BodyName) && !string.Equals(n.BodyName, n.StarSystem, StringComparison.OrdinalIgnoreCase))
                loc = $"{loc} · {n.BodyName}";
            if (n.Latitude is double la && n.Longitude is double lo)
                loc = string.Create(CultureInfo.InvariantCulture, $"{loc} ({la:0.00}°, {lo:0.00}°)");

            items.Add(new FieldNoteItem(
                Id: n.Id,
                CreatedUtc: n.CreatedUtc,
                StarSystem: n.StarSystem,
                BodyName: n.BodyName,
                Latitude: n.Latitude,
                Longitude: n.Longitude,
                NoteText: n.NoteText,
                LocationDisplay: loc,
                DateDisplay: n.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
        }

        return new FieldNotesSnapshot(
            TotalCount: items.Count,
            ActiveCommanderScope: _activeScope,
            SummaryText: $"{items.Count} pinned field note(s) ({_activeScope}).",
            Notes: items);
    }

    private static string TruncateSafe(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        int len = maxLength;
        if (len > 0 && char.IsHighSurrogate(text[len - 1]))
            len--;
        return text[..len];
    }

    private CommanderHistoryRepository EnsureRepositoryLocked()
    {
        if (_repository is not null)
            return _repository;

        string targetPath;
        lock (_sync)
            targetPath = _filePath;
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(targetPath, LegacyFileName);
        _historyDb = new CommanderHistoryDatabase(dbPath);
        _repository = new CommanderHistoryRepository(_historyDb);
        return _repository;
    }

    private static (CommanderHistoryDatabase? Db, CommanderHistoryRepository? Repo, List<FieldNotePersistedItem> Notes, bool HasData) OpenAndLoadRepositorySafe(string legacyJsonPath)
    {
        bool hasLegacyFile = File.Exists(legacyJsonPath);
        CommanderHistoryDatabase? db = null;
        try
        {
            var res = OpenAndLoadRepository(legacyJsonPath);
            return (res.Db, res.Repo, res.Notes, res.HasData || hasLegacyFile);
        }
        catch (Exception ex)
        {
            try { db?.Dispose(); } catch { }
            AppDiagnosticsLogger.Warn("FieldNotes", $"Failed opening SQLite database for '{legacyJsonPath}': {ex.Message}");
            return (null, null, new List<FieldNotePersistedItem>(), hasLegacyFile);
        }
    }

    private static (CommanderHistoryDatabase Db, CommanderHistoryRepository Repo, List<FieldNotePersistedItem> Notes, bool HasData) OpenAndLoadRepository(string legacyJsonPath)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, LegacyFileName);
        var db = new CommanderHistoryDatabase(dbPath);
        CommanderHistoryRepository repo;
        bool migratedFromLegacy = false;
        try
        {
            repo = new CommanderHistoryRepository(db);
            bool hasAny = repo.HasAnyFieldNotes();
            if (!hasAny && File.Exists(legacyJsonPath))
            {
                var legacy = ReadNotesFromPath(legacyJsonPath);
                if (legacy is not null)
                {
                    try
                    {
                        repo.ReplaceAllFieldNotes(legacy, recordLegacyMigrationFromFile: Path.GetFileName(legacyJsonPath));
                        CommanderHistoryDatabase.BackupMigratedJsonFile(legacyJsonPath);
                        migratedFromLegacy = true;
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("FieldNotes", $"Failed migrating legacy field notes to SQLite: {ex.Message}");
                    }
                }
            }
        }
        catch
        {
            db.Dispose();
            throw;
        }

        try
        {
            var loaded = repo.LoadFieldNotes(MaxNotes);
            return (db, repo, loaded, loaded.Count > 0 || migratedFromLegacy);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FieldNotes", $"Failed loading field notes from SQLite: {ex.Message}");
            return (db, repo, new List<FieldNotePersistedItem>(), migratedFromLegacy);
        }
    }

    private static List<FieldNotePersistedItem>? ReadNotesFromPath(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.IsReparsePointPath(path))
                return null;

            var fi = new FileInfo(path);
            if (fi.Length > MaxPersistedBytes)
            {
                AppDiagnosticsLogger.Warn("FieldNotes", $"Skipping oversized field-notes.json ({fi.Length} bytes).");
                return null;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.FieldNotesPersistenceDto);
            if (dto?.Notes is null)
                return null;

            var loaded = new List<FieldNotePersistedItem>();
            foreach (var n in dto.Notes)
            {
                if (loaded.Count >= MaxNotes)
                    break;
                if (n is null || string.IsNullOrWhiteSpace(n.NoteText))
                    continue;

                string cleanText = TruncateSafe(n.NoteText.Trim(), MaxNoteLength).TrimEnd();

                string id = !string.IsNullOrWhiteSpace(n.Id) ? n.Id.Trim() : Guid.NewGuid().ToString("N")[..12];
                string sys = string.IsNullOrWhiteSpace(n.StarSystem) ? "Unknown System" : n.StarSystem.Trim();
                string body = string.IsNullOrWhiteSpace(n.BodyName) ? "" : n.BodyName.Trim();
                double? lat = n.Latitude is double la && double.IsFinite(la) ? la : null;
                double? lon = n.Longitude is double lo && double.IsFinite(lo) ? lo : null;

                loaded.Add(new FieldNotePersistedItem
                {
                    Id = id,
                    CreatedUtc = n.CreatedUtc,
                    StarSystem = sys,
                    BodyName = body,
                    Latitude = lat,
                    Longitude = lon,
                    NoteText = cleanText
                });
            }
            return loaded;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to load field-notes.json: {ex.Message}");
            return null;
        }
    }

    private static string ResolveInitialDirectory(ConfigService configService, string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return Path.GetFullPath(overrideDir.Trim());

        string? cfgDir = Path.GetDirectoryName(configService.ConfigFilePath);
        if (!string.IsNullOrWhiteSpace(cfgDir))
            return Path.GetFullPath(cfgDir);

        return Path.GetFullPath(HttpClientHeaderDefaults.GetLocalDataPath("FieldNotes"));
    }

    private void PublishSnapshot(FieldNotesSnapshot snap)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("FieldNotes", "Snapshot subscriber failed.", ex); }
        }
    }

    /// <summary>Releases pooled SQLite connections held by this service.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_ioSync)
        {
            _historyDb?.Dispose();
            _historyDb = null;
            _repository = null;
        }
    }
}
