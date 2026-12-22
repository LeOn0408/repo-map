using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace RepoMap;

/// <summary>Подключение к БД: Postgres (Npgsql) или локальный файл SQLite.
/// Для SQLite файл подключается как ATTACH DATABASE ... AS repomap, поэтому
/// запросы с именами repomap.repo/repomap.file одинаковы для обеих СУБД.</summary>
internal static class Db
{
    public static async Task<DbConnection> OpenAsync()
    {
        if (Config.UseSqlite)
        {
            var csb = new SqliteConnectionStringBuilder { DataSource = ":memory:", Pooling = false };
            var c = new SqliteConnection(csb.ToString());
            await c.OpenAsync();
            c.CreateFunction("lower", (string? s) => s?.ToLowerInvariant(), isDeterministic: true);
            c.CreateFunction("now", () => DateTime.UtcNow.ToString("o"));
            await ExecAsync(c, "ATTACH DATABASE @p AS repomap", ("p", Config.SqlitePath));
            await ExecAsync(c, "PRAGMA busy_timeout=30000");
            await ExecAsync(c, "PRAGMA foreign_keys=ON");
            try { await ExecAsync(c, "PRAGMA repomap.journal_mode=WAL"); } catch { /* не критично */ }
            return c;
        }
        var np = new NpgsqlConnection(Config.ConnectionString);
        await np.OpenAsync();
        return np;
    }

    private static async Task ExecAsync(DbConnection c, string sql, params (string Name, object? Value)[] ps)
    {
        await using var cmd = Command(c, sql, ps);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Команда с именованными параметрами (@name в SQL, name здесь).</summary>
    public static DbCommand Command(DbConnection c, string sql, params (string Name, object? Value)[] ps)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps)
        {
            var p = cmd.CreateParameter();
            var bare = name.TrimStart('@');
            p.ParameterName = c is SqliteConnection ? "@" + bare : bare;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    public static int Int(DbDataReader rd, int i) => Convert.ToInt32(rd.GetValue(i));

    public static long Long(DbDataReader rd, int i) => Convert.ToInt64(rd.GetValue(i));

    public static bool Bool(DbDataReader rd, int i) => !rd.IsDBNull(i) && Convert.ToBoolean(rd.GetValue(i));

    public static DateTime ReadDate(DbDataReader rd, int i)
    {
        var v = rd.GetValue(i);
        if (v is DateTime dt) return dt;
        return DateTime.Parse(Convert.ToString(v, CultureInfo.InvariantCulture)!,
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }
}
