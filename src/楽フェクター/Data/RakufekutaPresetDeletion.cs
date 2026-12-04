using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace FXForge.Data;

public static class RakufekutaPresetDeletion
{
    public static Task<bool> DeletePresetAsync(
        this RakufekutaDatabase database,
        long id,
        string expectedName)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (id <= 0)
            throw new ArgumentOutOfRangeException(nameof(id));

        ArgumentException.ThrowIfNullOrWhiteSpace(expectedName);

        return Task.Run(() =>
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = database.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    ForeignKeys = true,
                    Pooling = false,
                    DefaultTimeout = 5
                }.ToString());

            connection.Open();

            using var transaction =
                connection.BeginTransaction();

            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;

                check.CommandText =
                    "PRAGMA application_id;";

                long appId =
                    Convert.ToInt64(check.ExecuteScalar());

                check.CommandText =
                    "PRAGMA user_version;";

                long version =
                    Convert.ToInt64(check.ExecuteScalar());

                if (appId != 1380337490 ||
                    version is not (5 or 6))
                {
                    throw new InvalidDataException(
                        "このDBは現在のプリセット保存形式と異なります。" +
                        "削除せず中止しました。");
                }
            }

            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;

                check.CommandText = """
                    SELECT COUNT(*)
                    FROM preset
                    WHERE PRESET_ID = $id
                      AND PRESET_NAME = $name;
                    """;

                check.Parameters.AddWithValue("$id", id);
                check.Parameters.AddWithValue("$name", expectedName);

                if (Convert.ToInt64(
                        check.ExecuteScalar()) == 0)
                {
                    return false;
                }
            }

            void DeleteRows(string sql)
            {
                using var command =
                    connection.CreateCommand();

                command.Transaction = transaction;
                command.CommandText = sql;

                command.Parameters.AddWithValue("$id", id);

                command.ExecuteNonQuery();
            }

            // 外部キー参照を持つfoot_switchから削除する。
            DeleteRows(
                "DELETE FROM foot_switch WHERE PRESET_ID=$id;");

            DeleteRows(
                "DELETE FROM overdrive WHERE PRESET_ID=$id;");

            DeleteRows(
                "DELETE FROM distortion WHERE PRESET_ID=$id;");

            DeleteRows(
                "DELETE FROM amp WHERE PRESET_ID=$id;");

            DeleteRows(
                "DELETE FROM delay WHERE PRESET_ID=$id;");

            DeleteRows(
                "DELETE FROM preset WHERE PRESET_ID=$id;");

            transaction.Commit();

            return true;
        });
    }
}