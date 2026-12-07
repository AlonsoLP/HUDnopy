// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/FieldNotesService.cs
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

namespace HUDnopy.Services;

/// <summary>
/// Persists quick exploration/surface field notes pinned via voice or HUD controls,
/// tagging each note with live star system, body, latitude, longitude, and UTC timestamp.
/// </summary>
public sealed class FieldNotesService
{
    private const int MaxNotes = 500;
    private const int MaxNoteLength = 500;

    private readonly EliteFileWatcherService _watcher;
    private readonly object _sync = new();

    private string _storageDir;
    private string _filePath;
    private string _activeScope = "default";
    private readonly List<FieldNotePersistedItem> _notes = new();
    private FieldNotesSnapshot _current = FieldNotesSnapshot.Empty;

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

        _storageDir = ResolveInitialDirectory(configService, storageDirectoryOverride);
        _filePath = Path.Combine(_storageDir, "field-notes.json");

        LoadLocked();
        _current = BuildSnapshotLocked();
    }

    /// <summary>
    /// Switches the notes database to the target commander directory without mixing notes across FIDs.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetDir = commanderDirectory.Trim();
        string targetPath = Path.Combine(targetDir, "field-notes.json");
        string scope = Path.GetFileName(targetDir);
        if (string.IsNullOrWhiteSpace(scope))
            scope = "default";

        FieldNotesSnapshot snap;
        FieldNotesPersistenceDto? migrateDto = null;

        lock (_sync)
        {
            if (string.Equals(_filePath, targetPath, StringComparison.OrdinalIgnoreCase))
                return;

            _storageDir = targetDir;
            _filePath = targetPath;
            _activeScope = scope;

            if (File.Exists(targetPath))
            {
                _notes.Clear();
                LoadLocked();
            }
            else if (isInitialAdoption && _notes.Count > 0)
            {
                migrateDto = SnapshotPersistenceLocked();
            }
            else
            {
                _notes.Clear();
            }

            snap = BuildSnapshotLocked();
            Volatile.Write(ref _current, snap);
        }

        if (migrateDto is not null)
            SavePersistence(targetDir, targetPath, migrateDto);

        PublishSnapshot(snap);
    }

    /// <summary>
    /// Pins a new field note automatically tagged with live system, body, and surface Lat/Lon if available.
    /// </summary>
    public (bool Ok, FieldNoteItem? Note, string Message) AddNote(string? text)
    {
        string clean = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return (false, null, "Note text cannot be empty.");

        if (clean.Length > MaxNoteLength)
            clean = clean[..MaxNoteLength].TrimEnd();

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
        FieldNotesPersistenceDto dto;
        string dir;
        string path;
        lock (_sync)
        {
            _notes.Insert(0, entry);
            if (_notes.Count > MaxNotes)
                _notes.RemoveRange(MaxNotes, _notes.Count - MaxNotes);

            dir = _storageDir;
            path = _filePath;
            dto = SnapshotPersistenceLocked();
            snap = BuildSnapshotLocked();
            Volatile.Write(ref _current, snap);
        }

        SavePersistence(dir, path, dto);
        PublishSnapshot(snap);

        var createdItem = snap.Notes.FirstOrDefault(n => string.Equals(n.Id, entry.Id, StringComparison.Ordinal));
        string loc = createdItem?.LocationDisplay ?? sys;
        return (true, createdItem, $"Pinned field note at {loc}.");
    }

    /// <summary>Deletes a single field note by ID.</summary>
    public bool DeleteNote(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        FieldNotesSnapshot snap;
        FieldNotesPersistenceDto dto;
        string dir;
        string path;
        lock (_sync)
        {
            int removed = _notes.RemoveAll(n => string.Equals(n.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return false;

            dir = _storageDir;
            path = _filePath;
            dto = SnapshotPersistenceLocked();
            snap = BuildSnapshotLocked();
            Volatile.Write(ref _current, snap);
        }

        SavePersistence(dir, path, dto);
        PublishSnapshot(snap);
        return true;
    }

    /// <summary>Removes all field notes for the active commander scope.</summary>
    public void ClearNotes()
    {
        FieldNotesSnapshot snap;
        FieldNotesPersistenceDto dto;
        string dir;
        string path;
        lock (_sync)
        {
            _notes.Clear();
            dir = _storageDir;
            path = _filePath;
            dto = SnapshotPersistenceLocked();
            snap = BuildSnapshotLocked();
            Volatile.Write(ref _current, snap);
        }

        SavePersistence(dir, path, dto);
        PublishSnapshot(snap);
    }

    /// <summary>Builds a concise voice summary of recent pinned notes for COVAS queries.</summary>
    public string BuildVoiceSummary()
    {
        var snap = CurrentSnapshot;
        if (snap.TotalCount == 0)
            return "No field notes pinned for the current commander.";

        var latest = snap.Notes[0];
        return $"You have {snap.TotalCount} field note(s). Latest at {latest.LocationDisplay}: {latest.NoteText}";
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

    private FieldNotesPersistenceDto SnapshotPersistenceLocked() => new()
    {
        Notes = _notes.Select(n => new FieldNotePersistedItem
        {
            Id = n.Id,
            CreatedUtc = n.CreatedUtc,
            StarSystem = n.StarSystem,
            BodyName = n.BodyName,
            Latitude = n.Latitude,
            Longitude = n.Longitude,
            NoteText = n.NoteText
        }).ToList()
    };

    private void LoadLocked()
    {
        try
        {
            if (!File.Exists(_filePath))
                return;

            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.FieldNotesPersistenceDto);
            if (dto?.Notes is null)
                return;

            foreach (var n in dto.Notes)
            {
                if (n is not null && !string.IsNullOrWhiteSpace(n.NoteText))
                    _notes.Add(n);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to load field-notes.json: {ex.Message}");
        }
    }

    private static void SavePersistence(string dir, string path, FieldNotesPersistenceDto dto)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto, CoreJsonContext.Default.FieldNotesPersistenceDto), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FieldNotes", $"Failed to save field-notes.json: {ex.Message}");
        }
    }

    private static string ResolveInitialDirectory(ConfigService configService, string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir.Trim();

        string? cfgDir = Path.GetDirectoryName(configService.ConfigFilePath);
        if (!string.IsNullOrWhiteSpace(cfgDir))
            return cfgDir;

        return HttpClientHeaderDefaults.GetLocalDataPath("FieldNotes");
    }

    private void PublishSnapshot(FieldNotesSnapshot snap)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("FieldNotes", "Snapshot subscriber failed.", ex); }
        }
    }
}
