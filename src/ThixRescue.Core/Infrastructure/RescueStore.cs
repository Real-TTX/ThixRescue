using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Infrastructure;

/// <summary>The letter of an array, kept over time: it is printed on labels, so it must not move to another array.</summary>
internal sealed record ArrayLabel(string Letter, string Key, IReadOnlyList<Guid> DiskIds);

/// <summary>
/// What ThixRescue keeps of its own, on disk (SQLite, rescue.db): the known disks (table Disk, the record as JSON, the fingerprint beside it), their images
/// (table DiskImage), the letters of the arrays (table ArrayLabel), how those without metadata are put together (table ArrayBuild) and what was saved (table RescueRun). Only the business layer uses this class; the UI never sees a query.
///
/// The tables follow the relational rules of the project: PascalCase names, a 64-bit key "Id", the audit columns CreateDate/CreateUserId/UpdateDate/UpdateUserId
/// and UpdateState (0 deleted, 1 created, 2 updated). Dates are Unix milliseconds (UTC). A forgotten disk is really removed: nothing of it stays.
/// </summary>
internal static class RescueStore
{
    /// <summary>The one local user of a desktop installation (CreateUserId / UpdateUserId).</summary>
    public const long LocalUserId = 1;

    private const int SchemaVersion = 4;

    /// <summary>The JSON of the records: camelCase, enums as text.</summary>
    public static readonly JsonSerializerOptions Json = CreateJson();

    private static readonly object Gate = new();
    private static SqliteConnection? _connection;
    private static string? _openedPath;

    public static List<KnownDisk> LoadDisks()
    {
        lock (Gate)
        {
            using var command = NewCommand("SELECT Data, Fingerprint FROM Disk WHERE UpdateState <> 0 ORDER BY Id");
            using var reader = command.ExecuteReader();
            var disks = new List<KnownDisk>();
            while (reader.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<KnownDisk>(reader.GetString(0), Json) is { } disk)
                    {
                        disks.Add(disk with { Fingerprint = Fingerprint.FromBytes(reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1)) });
                    }
                }
                catch (JsonException exception)
                {
                    Log.Warning($"A known disk could not be read ({exception.Message})");
                }
            }

            return disks;
        }
    }

    public static void SaveDisk(KnownDisk disk)
    {
        lock (Gate)
        {
            using var command = NewCommand("""
                INSERT INTO Disk (DiskId, Data, Fingerprint, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState)
                VALUES ($id, $data, $fingerprint, $now, $user, $now, $user, 1)
                ON CONFLICT (DiskId) DO UPDATE SET Data = excluded.Data, Fingerprint = excluded.Fingerprint, UpdateDate = excluded.UpdateDate,
                    UpdateUserId = excluded.UpdateUserId, UpdateState = 2;
                """);
            command.Parameters.AddWithValue("$id", disk.Id.ToString("D"));
            command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(disk, Json));
            command.Parameters.AddWithValue("$fingerprint", disk.Fingerprint.ToBytes());
            AddAudit(command);
            command.ExecuteNonQuery();
        }
    }

    public static void DeleteDisk(Guid id)
    {
        lock (Gate)
        {
            using var command = NewCommand("DELETE FROM Disk WHERE DiskId = $id");
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.ExecuteNonQuery();
        }
    }

    public static List<ArrayLabel> LoadLabels()
    {
        lock (Gate)
        {
            using var command = NewCommand("SELECT Data FROM ArrayLabel WHERE UpdateState <> 0 ORDER BY Id");
            using var reader = command.ExecuteReader();
            var labels = new List<ArrayLabel>();
            while (reader.Read())
            {
                if (JsonSerializer.Deserialize<ArrayLabel>(reader.GetString(0), Json) is { } label)
                {
                    labels.Add(label);
                }
            }

            return labels;
        }
    }

    /// <summary>Replaces the letters by these.</summary>
    public static void SaveLabels(IReadOnlyList<ArrayLabel> labels)
    {
        lock (Gate)
        {
            using var transaction = Connection.BeginTransaction();
            using (var delete = NewCommand("DELETE FROM ArrayLabel"))
            {
                delete.Transaction = transaction;
                delete.ExecuteNonQuery();
            }

            foreach (var label in labels)
            {
                using var insert = NewCommand("""
                    INSERT INTO ArrayLabel (Letter, Data, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState)
                    VALUES ($letter, $data, $now, $user, $now, $user, 1);
                    """);
                insert.Transaction = transaction;
                insert.Parameters.AddWithValue("$letter", label.Letter);
                insert.Parameters.AddWithValue("$data", JsonSerializer.Serialize(label, Json));
                AddAudit(insert);
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public static List<ArrayBuild> LoadBuilds()
    {
        lock (Gate)
        {
            using var command = NewCommand("SELECT Data FROM ArrayBuild WHERE UpdateState <> 0 ORDER BY Id");
            using var reader = command.ExecuteReader();
            var builds = new List<ArrayBuild>();
            while (reader.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<ArrayBuild>(reader.GetString(0), Json) is { } build)
                    {
                        builds.Add(build);
                    }
                }
                catch (JsonException exception)
                {
                    Log.Warning($"The build of an array could not be read ({exception.Message})");
                }
            }

            return builds;
        }
    }

    /// <summary>Replaces the builds by these.</summary>
    public static void SaveBuilds(IReadOnlyList<ArrayBuild> builds)
    {
        lock (Gate)
        {
            using var transaction = Connection.BeginTransaction();
            using (var delete = NewCommand("DELETE FROM ArrayBuild"))
            {
                delete.Transaction = transaction;
                delete.ExecuteNonQuery();
            }

            foreach (var build in builds)
            {
                using var insert = NewCommand("""
                    INSERT INTO ArrayBuild (Data, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState)
                    VALUES ($data, $now, $user, $now, $user, 1);
                    """);
                insert.Transaction = transaction;
                insert.Parameters.AddWithValue("$data", JsonSerializer.Serialize(build, Json));
                AddAudit(insert);
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    public static List<DiskImage> LoadImages()
    {
        lock (Gate)
        {
            using var command = NewCommand("SELECT Data FROM DiskImage WHERE UpdateState <> 0 ORDER BY Id");
            using var reader = command.ExecuteReader();
            var images = new List<DiskImage>();
            while (reader.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<DiskImage>(reader.GetString(0), Json) is { } image)
                    {
                        images.Add(image);
                    }
                }
                catch (JsonException exception)
                {
                    Log.Warning($"An image could not be read from the store ({exception.Message})");
                }
            }

            return images;
        }
    }

    public static void SaveImage(DiskImage image)
    {
        lock (Gate)
        {
            using var command = NewCommand("""
                INSERT INTO DiskImage (ImageId, Data, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState)
                VALUES ($id, $data, $now, $user, $now, $user, 1)
                ON CONFLICT (ImageId) DO UPDATE SET Data = excluded.Data, UpdateDate = excluded.UpdateDate, UpdateUserId = excluded.UpdateUserId, UpdateState = 2;
                """);
            command.Parameters.AddWithValue("$id", image.Id.ToString("D"));
            command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(image, Json));
            AddAudit(command);
            command.ExecuteNonQuery();
        }
    }

    public static void DeleteImage(Guid id)
    {
        lock (Gate)
        {
            using var command = NewCommand("DELETE FROM DiskImage WHERE ImageId = $id");
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.ExecuteNonQuery();
        }
    }

    public static List<RescueRun> LoadRuns()
    {
        lock (Gate)
        {
            using var command = NewCommand("SELECT Data FROM RescueRun WHERE UpdateState <> 0 ORDER BY Id");
            using var reader = command.ExecuteReader();
            var runs = new List<RescueRun>();
            while (reader.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<RescueRun>(reader.GetString(0), Json) is { } run)
                    {
                        runs.Add(run);
                    }
                }
                catch (JsonException exception)
                {
                    Log.Warning($"A saved rescue could not be read ({exception.Message})");
                }
            }

            return runs;
        }
    }

    public static void AddRun(RescueRun run)
    {
        lock (Gate)
        {
            using var command = NewCommand("""
                INSERT INTO RescueRun (Data, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState) VALUES ($data, $now, $user, $now, $user, 1);
                """);
            command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(run, Json));
            AddAudit(command);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Removes what was saved from disks of which none is known any more.</summary>
    public static void RemoveRunsWithout(IReadOnlyCollection<Guid> known)
    {
        lock (Gate)
        {
            var gone = new List<long>();
            using (var command = NewCommand("SELECT Id, Data FROM RescueRun"))
            {
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<RescueRun>(reader.GetString(1), Json)?.DiskIds.Any(known.Contains) != true)
                        {
                            gone.Add(reader.GetInt64(0));
                        }
                    }
                    catch (JsonException)
                    {
                        gone.Add(reader.GetInt64(0));
                    }
                }
            }

            foreach (var id in gone)
            {
                using var delete = NewCommand("DELETE FROM RescueRun WHERE Id = $id");
                delete.Parameters.AddWithValue("$id", id);
                delete.ExecuteNonQuery();
            }
        }
    }

    /// <summary>Closes the database (exit, tests).</summary>
    public static void Close()
    {
        lock (Gate)
        {
            _connection?.Dispose();
            _connection = null;
            _openedPath = null;
            SqliteConnection.ClearAllPools();
        }
    }

    private static void AddAudit(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$now", AppClock.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$user", LocalUserId);
    }

    private static SqliteCommand NewCommand(string text)
    {
        var command = Connection.CreateCommand();
        command.CommandText = text;
        return command;
    }

    private static SqliteConnection Connection
    {
        get
        {
            var path = AppPaths.DatabaseFile;
            if (_connection is not null && _openedPath == path)
            {
                return _connection;
            }

            _connection?.Dispose();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            _connection.Open();
            _openedPath = path;
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS Disk (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    DiskId TEXT NOT NULL UNIQUE,
                    Data TEXT NOT NULL,
                    Fingerprint BLOB NULL,
                    CreateDate INTEGER NOT NULL,
                    CreateUserId INTEGER NOT NULL,
                    UpdateDate INTEGER NOT NULL,
                    UpdateUserId INTEGER NOT NULL,
                    UpdateState INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE IF NOT EXISTS DiskImage (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ImageId TEXT NOT NULL UNIQUE,
                    Data TEXT NOT NULL,
                    CreateDate INTEGER NOT NULL,
                    CreateUserId INTEGER NOT NULL,
                    UpdateDate INTEGER NOT NULL,
                    UpdateUserId INTEGER NOT NULL,
                    UpdateState INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE IF NOT EXISTS ArrayLabel (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Letter TEXT NOT NULL UNIQUE,
                    Data TEXT NOT NULL,
                    CreateDate INTEGER NOT NULL,
                    CreateUserId INTEGER NOT NULL,
                    UpdateDate INTEGER NOT NULL,
                    UpdateUserId INTEGER NOT NULL,
                    UpdateState INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE IF NOT EXISTS ArrayBuild (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Data TEXT NOT NULL,
                    CreateDate INTEGER NOT NULL,
                    CreateUserId INTEGER NOT NULL,
                    UpdateDate INTEGER NOT NULL,
                    UpdateUserId INTEGER NOT NULL,
                    UpdateState INTEGER NOT NULL DEFAULT 1
                );
                CREATE TABLE IF NOT EXISTS RescueRun (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Data TEXT NOT NULL,
                    CreateDate INTEGER NOT NULL,
                    CreateUserId INTEGER NOT NULL,
                    UpdateDate INTEGER NOT NULL,
                    UpdateUserId INTEGER NOT NULL,
                    UpdateState INTEGER NOT NULL DEFAULT 1
                );
                PRAGMA user_version = {SchemaVersion};
                """;
            command.ExecuteNonQuery();
            return _connection;
        }
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
