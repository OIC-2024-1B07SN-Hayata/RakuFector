using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FXForge.AudioEffects;
using Microsoft.Data.Sqlite;

namespace FXForge.Data;

public sealed record PresetListItem(
    long Id,
    string Name);

public sealed record SavedTone(
    ToneSettings Settings,
    bool OutputEnabled)
{
    // nullは割り当て設定が未保存の旧プリセット。
    public PresetFootswitchSettings? Footswitch { get; init; }
}

public sealed class RakufekutaDatabase
{
    private const int ApplicationId = 1380337490;

    private static readonly SemaphoreSlim Gate =
        new(1, 1);

    public string DatabasePath { get; }

    public RakufekutaDatabase(string? path = null)
    {
        DatabasePath = Path.GetFullPath(
            path ?? Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "FXForge",
                "rakufekuta-.db"));
    }

    public Task<IReadOnlyList<PresetListItem>> ListAsync() =>
        Run(() =>
        {
            using var connection = Open();
            using var command = connection.CreateCommand();

            command.CommandText = """
                SELECT PRESET_ID, PRESET_NAME
                FROM preset
                ORDER BY PRESET_ID;
                """;

            using var reader = command.ExecuteReader();

            var items = new List<PresetListItem>();

            while (reader.Read())
            {
                items.Add(new PresetListItem(
                    reader.GetInt64(0),
                    reader.GetString(1)));
            }

            return (IReadOnlyList<PresetListItem>)items;
        });

    public Task<long> SaveNewAsync(
        string name,
        SavedTone tone)
    {
        ArgumentNullException.ThrowIfNull(tone);

        name = (name ?? "").Trim();

        if (name.Length is < 1 or > 80)
        {
            throw new ArgumentException(
                "プリセット名は1～80文字で入力してください。");
        }

        tone = tone with
        {
            Footswitch = tone.Footswitch?.Snapshot()
        };

        Validate(tone);

        return Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();

            using (var command = Command(
                connection,
                transaction,
                """
                SELECT COUNT(*)
                FROM preset
                WHERE PRESET_NAME=$name;
                """,
                ("$name", name)))
            {
                if (Convert.ToInt64(
                        command.ExecuteScalar()) != 0)
                {
                    throw new InvalidOperationException(
                        "同じ名前が登録されています。\n" +
                        "別の名前で新規保存してください。");
                }
            }

            var settings = tone.Settings;

            Execute(
                connection,
                transaction,
                """
                INSERT INTO preset (
                    PRESET_NAME,
                    OUTPUT_LEVEL,
                    OUTPUT_ENABLED,
                    REVERSE_DRIVES
                )
                VALUES ($name,$level,$enabled,$reverse);
                """,
                ("$name", name),
                ("$level", settings.OutputLevel * 100),
                ("$enabled", tone.OutputEnabled ? 1 : 0),
                ("$reverse", settings.ReverseDrives ? 1 : 0));

            long id;

            using (var command = Command(
                connection,
                transaction,
                "SELECT last_insert_rowid();"))
            {
                id = Convert.ToInt64(
                    command.ExecuteScalar());
            }

            InsertDrive(
                connection, transaction, id, "A", settings.A);

            InsertDrive(
                connection, transaction, id, "B", settings.B);

            var amp = settings.Amp;

            Execute(
                connection,
                transaction,
                """
                INSERT INTO amp (
                    PRESET_ID,GAIN,BASS,MIDDLE,
                    HIGH,TREBLE,LEVEL,SWITCH
                )
                VALUES (
                    $id,$gain,$bass,$middle,
                    $high,$treble,$level,$enabled
                );
                """,
                ("$id", id),
                ("$gain", amp.Gain * 100),
                ("$bass", amp.Bass * 100),
                ("$middle", amp.Middle * 100),
                ("$high", amp.High * 100),
                ("$treble", amp.Treble * 100),
                ("$level", amp.Level * 100),
                ("$enabled", amp.Enabled ? 1 : 0));

            SaveDelay(
                connection, transaction, id, settings.Delay);

            SaveFootswitch(
                connection, transaction, id, tone.Footswitch);

            transaction.Commit();

            return id;
        });
    }

    public Task UpdateAsync(
        long id,
        SavedTone tone)
    {
        ArgumentNullException.ThrowIfNull(tone);

        if (id <= 0)
            throw new ArgumentOutOfRangeException(nameof(id));

        tone = tone with
        {
            Footswitch = tone.Footswitch?.Snapshot()
        };

        Validate(tone);

        return Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();

            var settings = tone.Settings;

            using (var command = Command(
                connection,
                transaction,
                """
                UPDATE preset
                SET OUTPUT_LEVEL=$level,
                    OUTPUT_ENABLED=$enabled,
                    REVERSE_DRIVES=$reverse
                WHERE PRESET_ID=$id;
                """,
                ("$id", id),
                ("$level", settings.OutputLevel * 100),
                ("$enabled", tone.OutputEnabled ? 1 : 0),
                ("$reverse", settings.ReverseDrives ? 1 : 0)))
            {
                if (command.ExecuteNonQuery() != 1)
                {
                    throw new InvalidOperationException(
                        "更新対象のプリセットがありません。");
                }
            }

            // 歪み分類変更時に旧エフェクト行を削除できるよう、
            // 同じプリセットのフット参照を先に外す。
            // 後続が失敗した場合は元に戻る。
            if (tone.Footswitch is not null)
            {
                Execute(
                    connection,
                    transaction,
                    "DELETE FROM foot_switch WHERE PRESET_ID=$id;",
                    ("$id", id));
            }

            UpdateDrive(
                connection, transaction, id, "A", settings.A);

            UpdateDrive(
                connection, transaction, id, "B", settings.B);

            var amp = settings.Amp;

            using (var command = Command(
                connection,
                transaction,
                """
                UPDATE amp
                SET GAIN=$gain,
                    BASS=$bass,
                    MIDDLE=$middle,
                    HIGH=$high,
                    TREBLE=$treble,
                    LEVEL=$level,
                    SWITCH=$enabled
                WHERE PRESET_ID=$id;
                """,
                ("$id", id),
                ("$gain", amp.Gain * 100),
                ("$bass", amp.Bass * 100),
                ("$middle", amp.Middle * 100),
                ("$high", amp.High * 100),
                ("$treble", amp.Treble * 100),
                ("$level", amp.Level * 100),
                ("$enabled", amp.Enabled ? 1 : 0)))
            {
                if (command.ExecuteNonQuery() != 1)
                {
                    throw new InvalidDataException(
                        "更新対象のAMPデータがありません。");
                }
            }

            SaveDelay(
                connection, transaction, id, settings.Delay);

            SaveFootswitch(
                connection, transaction, id, tone.Footswitch);

            transaction.Commit();

            return true;
        });
    }

    public Task<SavedTone> LoadAsync(long id) =>
        Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();

            double output;
            bool outputEnabled;
            bool reverse;

            using (var command = Command(
                connection,
                transaction,
                """
                SELECT OUTPUT_LEVEL,OUTPUT_ENABLED,REVERSE_DRIVES
                FROM preset
                WHERE PRESET_ID=$id;
                """,
                ("$id", id)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    throw new InvalidOperationException(
                        "選択したプリセットが見つかりません。");
                }

                output = ReadValue(reader, 0);
                outputEnabled = ReadFlag(reader, 1);
                reverse = ReadFlag(reader, 2);
            }

            var drives =
                new Dictionary<string, DriveSettings>();

            using (var command = Command(
                connection,
                transaction,
                """
                SELECT SLOT,TYPE,GAIN,TONE,LEVEL,SWITCH,0
                FROM overdrive
                WHERE PRESET_ID=$id

                UNION ALL

                SELECT SLOT,TYPE,GAIN,TONE,LEVEL,SWITCH,1
                FROM distortion
                WHERE PRESET_ID=$id;
                """,
                ("$id", id)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    string slot = reader.GetString(0);
                    long type = reader.GetInt64(1);

                    DriveKind kind =
                        (reader.GetInt64(6), type) switch
                        {
                            (0, 0) => DriveKind.Sd1,
                            (0, 1) => DriveKind.Bd2,
                            (0, 2) => DriveKind.Ts9,
                            (1, 0) => DriveKind.Ds1,
                            (1, 1) => DriveKind.Rat,

                            _ => throw new InvalidDataException(
                                "未対応の歪み種別です。")
                        };

                    var drive = new DriveSettings(
                        kind,
                        ReadFlag(reader, 5),
                        ReadValue(reader, 2),
                        ReadValue(reader, 3),
                        ReadValue(reader, 4));

                    if (slot is not ("A" or "B") ||
                        !drives.TryAdd(slot, drive))
                    {
                        throw new InvalidDataException(
                            "歪みスロットが重複または不正です。");
                    }
                }
            }

            if (!drives.ContainsKey("A") ||
                !drives.ContainsKey("B"))
            {
                throw new InvalidDataException(
                    "DRIVE A/Bのデータが不足しています。");
            }

            AmpSettings amp;

            using (var command = Command(
                connection,
                transaction,
                """
                SELECT SWITCH,GAIN,BASS,MIDDLE,TREBLE,LEVEL,HIGH
                FROM amp
                WHERE PRESET_ID=$id;
                """,
                ("$id", id)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    throw new InvalidDataException(
                        "AMPのデータがありません。");
                }

                amp = new AmpSettings(
                    ReadFlag(reader, 0),
                    ReadValue(reader, 1),
                    ReadValue(reader, 2),
                    ReadValue(reader, 3),
                    ReadValue(reader, 4),
                    ReadValue(reader, 5))
                {
                    High = ReadValue(reader, 6)
                };

                if (reader.Read())
                {
                    throw new InvalidDataException(
                        "AMPのデータが重複しています。");
                }
            }

            var result = new SavedTone(
                new ToneSettings(
                    drives["A"],
                    drives["B"],
                    reverse,
                    amp,
                    output)
                {
                    Delay = LoadDelay(
                        connection, transaction, id)
                },
                outputEnabled)
            {
                Footswitch = LoadFootswitch(
                    connection, transaction, id)
            };

            Validate(result);

            transaction.Commit();

            return result;
        });

    private static async Task<T> Run<T>(Func<T> action)
    {
        await Gate.WaitAsync().ConfigureAwait(false);

        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(
            Path.GetDirectoryName(DatabasePath)!);

        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                ForeignKeys = true,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString());

        try
        {
            connection.Open();

            BackupBeforeMigration(connection);

            using var transaction =
                connection.BeginTransaction();

            long count;

            using (var command = Command(
                connection,
                transaction,
                """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE name NOT LIKE 'sqlite_%';
                """))
            {
                count = Convert.ToInt64(
                    command.ExecuteScalar());
            }

            if (count == 0)
            {
                Execute(
                    connection,
                    transaction,
                    SchemaSql);

                Execute(
                    connection,
                    transaction,
                    FootswitchConstraintsSql);

                Execute(
                    connection,
                    transaction,
                    $"PRAGMA application_id={ApplicationId};" +
                    "PRAGMA user_version=6;");
            }
            else
            {
                long appId;
                long version;

                using (var command = Command(
                    connection,
                    transaction,
                    "PRAGMA application_id;"))
                {
                    appId = Convert.ToInt64(
                        command.ExecuteScalar());
                }

                using (var command = Command(
                    connection,
                    transaction,
                    "PRAGMA user_version;"))
                {
                    version = Convert.ToInt64(
                        command.ExecuteScalar());
                }

                if (appId != ApplicationId ||
                    version is not (2 or 3 or 4 or 5 or 6))
                {
                    throw new InvalidDataException(
                        "既存DBは今回の保存形式と異なります。\n" +
                        "変更せず処理を中止しました。\n\n" +
                        DatabasePath);
                }

                if (version == 2)
                {
                    Execute(
                        connection,
                        transaction,
                        "ALTER TABLE delay ADD COLUMN MODE INTEGER " +
                        "NOT NULL DEFAULT 0 CHECK(MODE IN (0,1,2));");

                    Execute(
                        connection,
                        transaction,
                        "PRAGMA user_version=3;");
                }

                if (version is 2 or 3)
                {
                    Execute(
                        connection,
                        transaction,
                        "ALTER TABLE delay ADD COLUMN BPM INTEGER " +
                        "NOT NULL DEFAULT 120 CHECK(BPM BETWEEN 30 AND 300);");

                    Execute(
                        connection,
                        transaction,
                        "ALTER TABLE delay ADD COLUMN NOTE INTEGER " +
                        "NOT NULL DEFAULT 0 CHECK(NOTE BETWEEN 0 AND 6);");

                    Execute(
                        connection,
                        transaction,
                        "PRAGMA user_version=4;");
                }

                if (version is 2 or 3 or 4)
                {
                    Execute(
                        connection,
                        transaction,
                        "ALTER TABLE delay ADD COLUMN WET_LEVEL REAL " +
                        "NOT NULL DEFAULT 100 " +
                        "CHECK(WET_LEVEL BETWEEN 0 AND 100);");

                    Execute(
                        connection,
                        transaction,
                        "PRAGMA user_version=5;");
                }

                if (version is 2 or 3 or 4 or 5)
                {
                    Execute(
                        connection,
                        transaction,
                        """
                        ALTER TABLE foot_switch
                        ADD COLUMN SWITCH_NUMBER INTEGER
                            CHECK(SWITCH_NUMBER BETWEEN 1 AND 10);

                        ALTER TABLE foot_switch
                        ADD COLUMN ASSIGNMENT TEXT
                            CHECK(length(ASSIGNMENT) BETWEEN 1 AND 80);

                        ALTER TABLE foot_switch
                        ADD COLUMN PHYSICAL_COUNT INTEGER
                            CHECK(PHYSICAL_COUNT BETWEEN 1 AND 10);
                        """);

                    Execute(
                        connection,
                        transaction,
                        FootswitchConstraintsSql);

                    Execute(
                        connection,
                        transaction,
                        "PRAGMA user_version=6;");
                }
            }

            transaction.Commit();

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static (string Table, int Type) DriveMapping(
        DriveKind kind)
    {
        return kind switch
        {
            DriveKind.Sd1 => ("overdrive", 0),
            DriveKind.Bd2 => ("overdrive", 1),
            DriveKind.Ts9 => ("overdrive", 2),
            DriveKind.Ds1 => ("distortion", 0),
            DriveKind.Rat => ("distortion", 1),

            _ => throw new InvalidDataException(
                "未対応の歪み種別です。")
        };
    }

    private static void InsertDrive(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id,
        string slot,
        DriveSettings drive)
    {
        var mapping = DriveMapping(drive.Kind);

        Execute(
            connection,
            transaction,
            $"INSERT INTO {mapping.Table} " +
            "(PRESET_ID,SLOT,TYPE,GAIN,TONE,LEVEL,SWITCH) " +
            "VALUES ($id,$slot,$type,$gain,$tone,$level,$enabled);",
            ("$id", id),
            ("$slot", slot),
            ("$type", mapping.Type),
            ("$gain", drive.Drive * 100),
            ("$tone", drive.Tone * 100),
            ("$level", drive.Level * 100),
            ("$enabled", drive.Enabled ? 1 : 0));
    }

    private static void UpdateDrive(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id,
        string slot,
        DriveSettings drive)
    {
        string? oldTable = null;

        using (var command = Command(
            connection,
            transaction,
            """
            SELECT 'overdrive'
            FROM overdrive
            WHERE PRESET_ID=$id AND SLOT=$slot

            UNION ALL

            SELECT 'distortion'
            FROM distortion
            WHERE PRESET_ID=$id AND SLOT=$slot;
            """,
            ("$id", id),
            ("$slot", slot)))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
                oldTable = reader.GetString(0);

            if (oldTable is null || reader.Read())
            {
                throw new InvalidDataException(
                    "更新対象のDRIVEデータが不足または重複しています。");
            }
        }

        var mapping = DriveMapping(drive.Kind);

        if (oldTable != mapping.Table)
        {
            Execute(
                connection,
                transaction,
                $"DELETE FROM {oldTable} " +
                "WHERE PRESET_ID=$id AND SLOT=$slot;",
                ("$id", id),
                ("$slot", slot));

            InsertDrive(
                connection,
                transaction,
                id,
                slot,
                drive);

            return;
        }

        Execute(
            connection,
            transaction,
            $"UPDATE {mapping.Table} " +
            "SET TYPE=$type,GAIN=$gain,TONE=$tone," +
            "LEVEL=$level,SWITCH=$enabled " +
            "WHERE PRESET_ID=$id AND SLOT=$slot;",
            ("$id", id),
            ("$slot", slot),
            ("$type", mapping.Type),
            ("$gain", drive.Drive * 100),
            ("$tone", drive.Tone * 100),
            ("$level", drive.Level * 100),
            ("$enabled", drive.Enabled ? 1 : 0));
    }

    private static SqliteCommand Command(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand();

        command.Transaction = transaction;
        command.CommandText = sql;

        foreach (var value in values)
        {
            command.Parameters.AddWithValue(
                value.Name,
                value.Value);
        }

        return command;
    }

    private static void Execute(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        params (string Name, object Value)[] values)
    {
        using var command = Command(
            connection,
            transaction,
            sql,
            values);

        command.ExecuteNonQuery();
    }

    private static double ReadValue(
        SqliteDataReader reader,
        int ordinal)
    {
        double value = reader.GetDouble(ordinal) / 100;

        CheckUnit(value);

        return value;
    }

    private static bool ReadFlag(
        SqliteDataReader reader,
        int ordinal)
    {
        return reader.GetInt64(ordinal) switch
        {
            0 => false,
            1 => true,

            _ => throw new InvalidDataException(
                "ON/OFFの値が不正です。")
        };
    }

    public static void Validate(SavedTone tone)
    {
        ArgumentNullException.ThrowIfNull(tone);
        ArgumentNullException.ThrowIfNull(tone.Settings);

        _ = tone.Footswitch?.Snapshot();

        var settings = tone.Settings;

        foreach (var drive in new[]
        {
            settings.A,
            settings.B
        })
        {
            ArgumentNullException.ThrowIfNull(drive);

            if (!Enum.IsDefined(drive.Kind))
            {
                throw new InvalidDataException(
                    "歪み種別が不正です。");
            }

            CheckUnit(drive.Drive);
            CheckUnit(drive.Tone);
            CheckUnit(drive.Level);
        }

        ArgumentNullException.ThrowIfNull(settings.Amp);

        var delay = settings.Delay;

        ArgumentNullException.ThrowIfNull(delay);

        if (!Enum.IsDefined(delay.Mode) ||
            !double.IsFinite(delay.TimeMilliseconds) ||
            delay.TimeMilliseconds < DelaySettings.MinimumTimeMs ||
            delay.TimeMilliseconds > DelaySettings.MaximumTimeMs)
        {
            throw new InvalidDataException(
                "DelayのモードまたはTimeが不正です。");
        }

        if (delay.TempoBpm is < 30 or > 300 ||
            !Enum.IsDefined(delay.Note))
        {
            throw new InvalidDataException(
                "DelayのBPMまたは音符が不正です。");
        }

        _ = delay.EffectiveTimeMilliseconds;

        CheckUnit(delay.Feedback);
        CheckUnit(delay.Mix);
        CheckUnit(delay.WetLevel);

        if (delay.Feedback > DelaySettings.MaximumFeedback)
        {
            throw new InvalidDataException(
                "DelayのFeedbackは95％以下にしてください。");
        }

        var amp = settings.Amp;

        foreach (double value in new[]
        {
            amp.Gain,
            amp.Bass,
            amp.Middle,
            amp.High,
            amp.Treble,
            amp.Level,
            settings.OutputLevel
        })
        {
            CheckUnit(value);
        }
    }

    private void BackupBeforeMigration(
        SqliteConnection connection)
    {
        long appId;
        long version;

        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "PRAGMA application_id;";

            appId = Convert.ToInt64(
                command.ExecuteScalar());

            command.CommandText =
                "PRAGMA user_version;";

            version = Convert.ToInt64(
                command.ExecuteScalar());
        }

        if (appId != ApplicationId ||
            version is not (2 or 3 or 4 or 5))
        {
            return;
        }

        string backupPath =
            DatabasePath +
            $".before-footswitch-v{version}-" +
            DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") +
            "-" +
            Guid.NewGuid().ToString("N") +
            ".db";

        using var backup = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());

        backup.Open();

        connection.BackupDatabase(backup);
    }

    private static void SaveDelay(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id,
        DelaySettings delay)
    {
        long count;

        using (var command = Command(
            connection,
            transaction,
            "SELECT COUNT(*) FROM delay WHERE PRESET_ID=$id;",
            ("$id", id)))
        {
            count = Convert.ToInt64(
                command.ExecuteScalar());
        }

        if (count > 1)
        {
            throw new InvalidDataException(
                "同じプリセットに複数のDelayデータがあります。");
        }

        string sql = count == 0
            ? "INSERT INTO delay " +
              "(PRESET_ID,MODE,TIME,FEEDBACK,LEVEL,SWITCH,BPM,NOTE,WET_LEVEL) " +
              "VALUES ($id,$mode,$time,$feedback,$mix,$enabled,$bpm,$note,$wet);"
            : "UPDATE delay SET MODE=$mode,TIME=$time," +
              "FEEDBACK=$feedback,LEVEL=$mix,SWITCH=$enabled," +
              "BPM=$bpm,NOTE=$note,WET_LEVEL=$wet " +
              "WHERE PRESET_ID=$id;";

        Execute(
            connection,
            transaction,
            sql,
            ("$id", id),
            ("$mode", (int)delay.Mode),
            ("$time", delay.TimeMilliseconds),
            ("$feedback", delay.Feedback * 100),
            ("$mix", delay.Mix * 100),
            ("$enabled", delay.Enabled ? 1 : 0),
            ("$bpm", delay.TempoBpm),
            ("$note", (int)delay.Note),
            ("$wet", delay.WetLevel * 100));
    }

    private static DelaySettings LoadDelay(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id)
    {
        using var command = Command(
            connection,
            transaction,
            """
            SELECT SWITCH,MODE,TIME,FEEDBACK,LEVEL,BPM,NOTE,WET_LEVEL
            FROM delay
            WHERE PRESET_ID=$id;
            """,
            ("$id", id));

        using var reader = command.ExecuteReader();

        if (!reader.Read())
            return DelaySettings.Default;

        var value = new DelaySettings(
            ReadFlag(reader, 0),
            (DelayMode)reader.GetInt32(1),
            reader.IsDBNull(2) ? 400 : reader.GetDouble(2),
            reader.IsDBNull(3) ? .35 : ReadValue(reader, 3),
            reader.IsDBNull(4) ? .25 : ReadValue(reader, 4))
        {
            TempoBpm = reader.GetInt32(5),
            Note = (DelayNote)reader.GetInt32(6),
            WetLevel = ReadValue(reader, 7)
        };

        if (reader.Read())
        {
            throw new InvalidDataException(
                "Delayのデータが重複しています。");
        }

        return value;
    }

    private static void SaveFootswitch(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id,
        PresetFootswitchSettings? settings)
    {
        if (settings is null)
            return;

        var value = settings.Snapshot();

        Execute(
            connection,
            transaction,
            "DELETE FROM foot_switch WHERE PRESET_ID=$id;",
            ("$id", id));

        object Reference(
            string table,
            string key,
            string? slot = null)
        {
            using var command = Command(
                connection,
                transaction,
                $"SELECT {key} FROM {table} WHERE PRESET_ID=$id" +
                (slot is null ? ";" : " AND SLOT=$slot;"),
                ("$id", id));

            if (slot is not null)
                command.Parameters.AddWithValue("$slot", slot);

            return command.ExecuteScalar() ?? DBNull.Value;
        }

        foreach (var item in value.Switches)
        {
            object od = DBNull.Value;
            object ds = DBNull.Value;
            object amp = DBNull.Value;
            object delay = DBNull.Value;

            string? slot = item.Assignment switch
            {
                "SD-1 ON/OFF" or "Distortion ON/OFF" => "A",
                "RAT ON/OFF" => "B",
                _ => null
            };

            if (slot is not null)
            {
                od = Reference("overdrive", "OD_ID", slot);
                ds = Reference("distortion", "DS_ID", slot);
            }

            if (item.Assignment == "AMP ON/OFF")
                amp = Reference("amp", "AMP_ID");

            if (item.Assignment == "Delay ON/OFF")
                delay = Reference("delay", "DELAY_ID");

            Execute(
                connection,
                transaction,
                """
                INSERT INTO foot_switch (
                    PRESET_ID,SWITCH_NUMBER,ASSIGNMENT,PHYSICAL_COUNT,
                    OD_ID,DS_ID,AMP_ID,DELY_ID
                )
                VALUES (
                    $id,$number,$assignment,$count,
                    $od,$ds,$amp,$delay
                );
                """,
                ("$id", id),
                ("$number", item.Number),
                ("$assignment", item.Assignment),
                ("$count", value.PhysicalCount),
                ("$od", od),
                ("$ds", ds),
                ("$amp", amp),
                ("$delay", delay));
        }
    }

    private static PresetFootswitchSettings? LoadFootswitch(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id)
    {
        using var command = Command(
            connection,
            transaction,
            """
            SELECT SWITCH_NUMBER,ASSIGNMENT,PHYSICAL_COUNT
            FROM foot_switch
            WHERE PRESET_ID=$id
            ORDER BY SWITCH_NUMBER;
            """,
            ("$id", id));

        using var reader = command.ExecuteReader();

        var items =
            new List<PresetFootswitchAssignment>();

        int? count = null;

        while (reader.Read())
        {
            // 移行前の既存行は保存情報として解釈しない。
            if (reader.IsDBNull(0) &&
                reader.IsDBNull(1) &&
                reader.IsDBNull(2))
            {
                continue;
            }

            if (reader.IsDBNull(0) ||
                reader.IsDBNull(1) ||
                reader.IsDBNull(2))
            {
                throw new InvalidDataException(
                    "フットスイッチの保存項目が不足しています。");
            }

            int physical = reader.GetInt32(2);

            if (count is not null && count != physical)
            {
                throw new InvalidDataException(
                    "フットスイッチの機器数が一致していません。");
            }

            count = physical;

            items.Add(new PresetFootswitchAssignment(
                reader.GetInt32(0),
                reader.GetString(1)));
        }

        return count is null
            ? null
            : new PresetFootswitchSettings(
                count.Value,
                items).Snapshot();
    }

    private static void CheckUnit(double value)
    {
        if (!double.IsFinite(value) ||
            value < 0 ||
            value > 1)
        {
            throw new InvalidDataException(
                "設定値が0～100の範囲外です。");
        }
    }

    private const string FootswitchConstraintsSql = """
        CREATE UNIQUE INDEX ux_foot_switch_preset_number
            ON foot_switch(PRESET_ID,SWITCH_NUMBER)
            WHERE SWITCH_NUMBER IS NOT NULL;

        CREATE TRIGGER foot_switch_assignment_insert
        BEFORE INSERT ON foot_switch
        WHEN (
            NEW.SWITCH_NUMBER IS NOT NULL
            OR NEW.ASSIGNMENT IS NOT NULL
            OR NEW.PHYSICAL_COUNT IS NOT NULL
        )
        AND (
            NEW.PRESET_ID IS NULL
            OR NEW.SWITCH_NUMBER IS NULL
            OR NEW.ASSIGNMENT IS NULL
            OR NEW.PHYSICAL_COUNT IS NULL
            OR NEW.SWITCH_NUMBER > NEW.PHYSICAL_COUNT
        )
        BEGIN
            SELECT RAISE(ABORT,'Invalid footswitch assignment');
        END;

        CREATE TRIGGER foot_switch_assignment_update
        BEFORE UPDATE ON foot_switch
        WHEN (
            NEW.SWITCH_NUMBER IS NOT NULL
            OR NEW.ASSIGNMENT IS NOT NULL
            OR NEW.PHYSICAL_COUNT IS NOT NULL
        )
        AND (
            NEW.PRESET_ID IS NULL
            OR NEW.SWITCH_NUMBER IS NULL
            OR NEW.ASSIGNMENT IS NULL
            OR NEW.PHYSICAL_COUNT IS NULL
            OR NEW.SWITCH_NUMBER > NEW.PHYSICAL_COUNT
        )
        BEGIN
            SELECT RAISE(ABORT,'Invalid footswitch assignment');
        END;
        """;

    private const string SchemaSql = """
        CREATE TABLE preset (
            PRESET_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_NAME TEXT NOT NULL UNIQUE
                CHECK(length(trim(PRESET_NAME)) BETWEEN 1 AND 80),
            OUTPUT_LEVEL REAL NOT NULL
                CHECK(OUTPUT_LEVEL BETWEEN 0 AND 100),
            OUTPUT_ENABLED INTEGER NOT NULL
                CHECK(OUTPUT_ENABLED IN (0,1)),
            REVERSE_DRIVES INTEGER NOT NULL
                CHECK(REVERSE_DRIVES IN (0,1))
        );

        CREATE TABLE overdrive (
            OD_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_ID INTEGER NOT NULL
                REFERENCES preset(PRESET_ID),
            TYPE INTEGER NOT NULL CHECK(TYPE IN (0,1,2)),
            GAIN REAL NOT NULL CHECK(GAIN BETWEEN 0 AND 100),
            TONE REAL NOT NULL CHECK(TONE BETWEEN 0 AND 100),
            LEVEL REAL NOT NULL CHECK(LEVEL BETWEEN 0 AND 100),
            SWITCH INTEGER NOT NULL CHECK(SWITCH IN (0,1)),
            SLOT TEXT NOT NULL CHECK(SLOT IN ('A','B')),
            UNIQUE(PRESET_ID,SLOT)
        );

        CREATE TABLE distortion (
            DS_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_ID INTEGER NOT NULL
                REFERENCES preset(PRESET_ID),
            TYPE INTEGER NOT NULL CHECK(TYPE IN (0,1)),
            GAIN REAL NOT NULL CHECK(GAIN BETWEEN 0 AND 100),
            TONE REAL NOT NULL CHECK(TONE BETWEEN 0 AND 100),
            LEVEL REAL NOT NULL CHECK(LEVEL BETWEEN 0 AND 100),
            SWITCH INTEGER NOT NULL CHECK(SWITCH IN (0,1)),
            SLOT TEXT NOT NULL CHECK(SLOT IN ('A','B')),
            UNIQUE(PRESET_ID,SLOT)
        );

        CREATE TABLE amp (
            AMP_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_ID INTEGER NOT NULL UNIQUE
                REFERENCES preset(PRESET_ID),
            GAIN REAL NOT NULL CHECK(GAIN BETWEEN 0 AND 100),
            BASS REAL NOT NULL CHECK(BASS BETWEEN 0 AND 100),
            MIDDLE REAL NOT NULL CHECK(MIDDLE BETWEEN 0 AND 100),
            HIGH REAL NOT NULL CHECK(HIGH BETWEEN 0 AND 100),
            TREBLE REAL NOT NULL CHECK(TREBLE BETWEEN 0 AND 100),
            SWITCH INTEGER NOT NULL CHECK(SWITCH IN (0,1)),
            LEVEL REAL NOT NULL CHECK(LEVEL BETWEEN 0 AND 100)
        );

        CREATE TABLE delay (
            DELAY_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_ID INTEGER NOT NULL
                REFERENCES preset(PRESET_ID),
            MODE INTEGER NOT NULL DEFAULT 0
                CHECK(MODE IN (0,1,2)),
            BPM INTEGER NOT NULL DEFAULT 120
                CHECK(BPM BETWEEN 30 AND 300),
            NOTE INTEGER NOT NULL DEFAULT 0
                CHECK(NOTE BETWEEN 0 AND 6),
            WET_LEVEL REAL NOT NULL DEFAULT 100
                CHECK(WET_LEVEL BETWEEN 0 AND 100),
            TIME REAL CHECK(TIME >= 0),
            FEEDBACK REAL CHECK(FEEDBACK BETWEEN 0 AND 100),
            LEVEL REAL CHECK(LEVEL BETWEEN 0 AND 100),
            SWITCH INTEGER NOT NULL CHECK(SWITCH IN (0,1))
        );

        CREATE TABLE foot_switch (
            foot_ID INTEGER PRIMARY KEY AUTOINCREMENT,
            PRESET_ID INTEGER REFERENCES preset(PRESET_ID),
            DELY_ID INTEGER REFERENCES delay(DELAY_ID),
            OD_ID INTEGER REFERENCES overdrive(OD_ID),
            DS_ID INTEGER REFERENCES distortion(DS_ID),
            AMP_ID INTEGER REFERENCES amp(AMP_ID),
            SWITCH_NUMBER INTEGER
                CHECK(SWITCH_NUMBER BETWEEN 1 AND 10),
            ASSIGNMENT TEXT
                CHECK(length(ASSIGNMENT) BETWEEN 1 AND 80),
            PHYSICAL_COUNT INTEGER
                CHECK(PHYSICAL_COUNT BETWEEN 1 AND 10)
        );

        CREATE TRIGGER od_slot_insert
        BEFORE INSERT ON overdrive
        WHEN EXISTS (
            SELECT 1 FROM distortion
            WHERE PRESET_ID=NEW.PRESET_ID AND SLOT=NEW.SLOT
        )
        BEGIN
            SELECT RAISE(ABORT,'Drive slot already occupied');
        END;

        CREATE TRIGGER ds_slot_insert
        BEFORE INSERT ON distortion
        WHEN EXISTS (
            SELECT 1 FROM overdrive
            WHERE PRESET_ID=NEW.PRESET_ID AND SLOT=NEW.SLOT
        )
        BEGIN
            SELECT RAISE(ABORT,'Drive slot already occupied');
        END;

        CREATE TRIGGER od_slot_update
        BEFORE UPDATE OF PRESET_ID,SLOT ON overdrive
        WHEN EXISTS (
            SELECT 1 FROM distortion
            WHERE PRESET_ID=NEW.PRESET_ID AND SLOT=NEW.SLOT
        )
        BEGIN
            SELECT RAISE(ABORT,'Drive slot already occupied');
        END;

        CREATE TRIGGER ds_slot_update
        BEFORE UPDATE OF PRESET_ID,SLOT ON distortion
        WHEN EXISTS (
            SELECT 1 FROM overdrive
            WHERE PRESET_ID=NEW.PRESET_ID AND SLOT=NEW.SLOT
        )
        BEGIN
            SELECT RAISE(ABORT,'Drive slot already occupied');
        END;
        """;
}