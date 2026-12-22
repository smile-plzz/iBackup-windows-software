namespace iBackup.Core.Data;

using System.Text.Json;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Data.Sqlite;

/// <summary>
/// Converts the settings table used up to v0.2.0 into app preferences and device profiles.
/// </summary>
/// <remarks>
/// Older versions wrote a full copy of the settings for a device on every backup, and that copy then hid later
/// changes. Only the two values a user could really choose per device are carried over: folder and auto-backup.
/// The old table is left in place.
/// </remarks>
internal static class LegacySettingsMigration
{
    private const string GlobalKey = "global_default";

    public static void Run(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!ManifestDatabase.TableExists(connection, "device_settings", transaction))
        {
            return;
        }

        var rows = ReadRows(connection, transaction);
        var global = rows.Find(row => row.Udid == GlobalKey);

        var preferences = new AppPreferences { FirstRunCompleted = rows.Count > 0 };
        if (global != null)
        {
            preferences.DestinationPath = global.Destination;
            preferences.AutoBackup = global.AutoBackup;
            preferences.Rules = global.Rules;

            // Closing always quit before, whatever this setting said, so ask before hiding for the first time.
            preferences.CloseAction = global.MinimizeToTray ? CloseAction.Ask : CloseAction.Exit;
            preferences.WirelessPort = global.WirelessPort;
            preferences.Schedule = global.Schedule;
            preferences.Schedule.ActiveSince = DateTime.Now;

            if (preferences.Schedule.Frequency == ScheduleFrequency.OnConnect)
            {
                preferences.AutoBackup |= preferences.Schedule.IsEnabled;
                preferences.Schedule.IsEnabled = false;
                preferences.Schedule.Frequency = ScheduleFrequency.Daily;
            }
        }

        SetState(connection, transaction, SettingsStore.PreferencesKey, JsonSerializer.Serialize(preferences, SettingsStore.JsonOptions));

        var names = ReadDeviceNames(connection, transaction);
        foreach (var row in rows.Where(row => row.Udid != GlobalKey))
        {
            var profile = new DeviceProfile
            {
                Udid = row.Udid,
                Name = names.GetValueOrDefault(row.Udid, string.Empty),
                DestinationPath = row.Destination.Length > 0 && row.Destination != preferences.DestinationPath ? row.Destination : null,
                AutoBackup = row.AutoBackup != preferences.AutoBackup ? row.AutoBackup : null
            };
            SetState(connection, transaction, SettingsStore.DeviceKeyPrefix + row.Udid, JsonSerializer.Serialize(profile, SettingsStore.JsonOptions));
        }
    }

    private static List<LegacyRow> ReadRows(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM device_settings;";
        using var reader = command.ExecuteReader();

        var columns = Enumerable.Range(0, reader.FieldCount)
            .ToDictionary(reader.GetName, index => index, StringComparer.OrdinalIgnoreCase);
        var rows = new List<LegacyRow>();
        while (reader.Read())
        {
            bool Flag(string name, bool fallback) =>
                columns.TryGetValue(name, out int index) && !reader.IsDBNull(index) ? reader.GetInt64(index) != 0 : fallback;
            string Text(string name) =>
                columns.TryGetValue(name, out int index) && !reader.IsDBNull(index) ? reader.GetString(index) : string.Empty;

            _ = Enum.TryParse(Text("organization_mode"), ignoreCase: true, out FileOrganizationMode mode);
            int port = columns.TryGetValue("wireless_port", out int portIndex) && !reader.IsDBNull(portIndex) ? reader.GetInt32(portIndex) : 0;

            rows.Add(new LegacyRow(
                Text("device_udid"),
                Text("destination_path"),
                Flag("auto_backup", false),
                Flag("minimize_to_tray", true),
                port is >= 1024 and <= 65535 ? port : 52424,
                new BackupRules
                {
                    OrganizationMode = mode,
                    IncludePhotos = Flag("include_photos", true),
                    IncludeVideos = Flag("include_videos", true),
                    IncludeRaw = Flag("include_raw", true),
                    IncludeScreenshots = Flag("include_screenshots", true),
                    VerifyIntegrity = Flag("verify_integrity", false)
                },
                ReadSchedule(Text("schedule_json"))));
        }

        return rows;
    }

    private static Dictionary<string, string> ReadDeviceNames(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT device_udid, device_name FROM backup_sessions ORDER BY id;";
        using var reader = command.ExecuteReader();
        var names = new Dictionary<string, string>();
        while (reader.Read())
        {
            names[reader.GetString(0)] = reader.GetString(1);
        }

        return names;
    }

    private static BackupSchedule ReadSchedule(string json)
    {
        if (json.Length == 0)
        {
            return new BackupSchedule();
        }

        try
        {
            return JsonSerializer.Deserialize<BackupSchedule>(json, SettingsStore.JsonOptions) ?? new BackupSchedule();
        }
        catch (JsonException)
        {
            return new BackupSchedule();
        }
    }

    private static void SetState(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO app_state (key, value) VALUES (@key, @value);";
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        command.ExecuteNonQuery();
    }

    private sealed record LegacyRow(
        string Udid,
        string Destination,
        bool AutoBackup,
        bool MinimizeToTray,
        int WirelessPort,
        BackupRules Rules,
        BackupSchedule Schedule);
}
