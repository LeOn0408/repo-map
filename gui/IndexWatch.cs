using System.Diagnostics;
using System.Management;

namespace RepoMap;

/// <summary>Фоновые индексации: процессы repomap.py и долгие транзакции индекса в Postgres.</summary>
internal static class IndexWatch
{
    internal sealed record Item(
        string Kind,        // "process" | "db"
        int Pid,
        string Owner,       // кто запустил: opencode-cli, claude, RepoMap …
        DateTime? Started,
        double OpsPerSec,   // активность ввода-вывода процесса
        bool Busy,          // похоже, что сейчас индексирует
        string Details);

    private static readonly Dictionary<int, (long Ops, DateTime At)> _lastOps = new();

    /// <summary>Снимок: все серверы/запуски repomap.py и транзакции индекса старше 3 с.</summary>
    public static async Task<List<Item>> SnapshotAsync()
    {
        var items = new List<Item>();
        items.AddRange(await Task.Run(Processes));
        items.AddRange(await DbSessionsAsync());
        return items;
    }

    private static List<Item> Processes()
    {
        var res = new List<Item>();
        var now = DateTime.Now;
        var alive = new HashSet<int>();
        try
        {
            using var q = new ManagementObjectSearcher(
                "select ProcessId, ParentProcessId, CommandLine, ThreadCount, OtherOperationCount, ReadOperationCount " +
                "from Win32_Process where Name = 'python.exe' or Name = 'pythonw.exe'");
            foreach (ManagementObject mo in q.Get())
            {
                var cmd = mo["CommandLine"] as string ?? "";
                if (!cmd.Contains("repomap.py", StringComparison.OrdinalIgnoreCase)) continue;
                var pid = Convert.ToInt32(mo["ProcessId"]);
                var ppid = Convert.ToInt32(mo["ParentProcessId"]);
                var threads = Convert.ToInt32(mo["ThreadCount"]);
                var ops = Convert.ToInt64(mo["OtherOperationCount"]) + Convert.ToInt64(mo["ReadOperationCount"]);
                alive.Add(pid);

                double rate = 0;
                if (_lastOps.TryGetValue(pid, out var last))
                {
                    var dt = (now - last.At).TotalSeconds;
                    if (dt > 0.2) rate = Math.Max(0, (ops - last.Ops) / dt);
                }
                _lastOps[pid] = (ops, now);

                DateTime? started = null;
                try { started = Process.GetProcessById(pid).StartTime; } catch { }
                var owner = "?";
                try { owner = Process.GetProcessById(ppid).ProcessName; } catch { owner = "—"; }

                var mode = cmd.Contains(" serve", StringComparison.OrdinalIgnoreCase) ? "MCP-сервер" : "CLI: " + CliArgs(cmd);
                // сервер в простое — 1 поток и почти нет ввода-вывода; индексация — лишние потоки и обход диска
                var busy = rate > 30 || (mode == "MCP-сервер" ? threads > 1 : true);
                res.Add(new Item("process", pid, owner, started, rate, busy, mode));
            }
        }
        catch (Exception ex)
        {
            res.Add(new Item("process", 0, "—", null, 0, false, "WMI недоступен: " + ex.Message));
        }
        foreach (var dead in _lastOps.Keys.Where(k => !alive.Contains(k)).ToList()) _lastOps.Remove(dead);
        return res;
    }

    private static string CliArgs(string cmd)
    {
        var i = cmd.IndexOf("repomap.py", StringComparison.OrdinalIgnoreCase);
        var s = i >= 0 ? cmd[(i + 10)..].Trim(' ', '"') : cmd;
        return s.Length > 80 ? s[..80] + "…" : s;
    }

    private static async Task<List<Item>> DbSessionsAsync()
    {
        var res = new List<Item>();
        if (Config.UseSqlite) return res;      // в SQLite нет чужих транзакций, видимых снаружи
        try
        {
            await using var c = await Db.OpenAsync();
            await using var cmd = Db.Command(c,
                """
                select pid, coalesce(application_name, ''), xact_start, state, left(query, 120)
                from pg_stat_activity
                where datname = current_database() and pid <> pg_backend_pid()
                  and state in ('active', 'idle in transaction')
                  and xact_start < now() - interval '3 seconds'
                  and query ilike '%repomap.%'
                order by xact_start
                """);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                var started = rd.IsDBNull(2) ? (DateTime?)null : rd.GetDateTime(2).ToLocalTime();
                res.Add(new Item("db", rd.GetInt32(0), rd.GetString(1).Length > 0 ? rd.GetString(1) : "postgres",
                    started, 0, true, $"транзакция индекса ({rd.GetString(3)}): {rd.GetString(4)}"));
            }
        }
        catch { /* БД недоступна — покажем только процессы */ }
        return res;
    }

    /// <summary>Остановить: процесс — завершить, транзакцию — прервать (изменения откатятся).</summary>
    public static async Task<string> StopAsync(Item it)
    {
        try
        {
            if (it.Kind == "process")
            {
                Process.GetProcessById(it.Pid).Kill(entireProcessTree: true);
                return $"процесс {it.Pid} остановлен";
            }
            if (Config.UseSqlite) return "SQLite: транзакцию другого процесса не прервать";
            await using var c = await Db.OpenAsync();
            await using var cmd = Db.Command(c, "select pg_terminate_backend(@pid)", ("pid", it.Pid));
            var ok = await cmd.ExecuteScalarAsync() is true;
            return ok ? $"транзакция {it.Pid} прервана" : $"транзакцию {it.Pid} прервать не удалось";
        }
        catch (Exception ex)
        {
            return $"{it.Pid}: {ex.Message}";
        }
    }
}
