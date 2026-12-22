using System.Text;
using System.Text.RegularExpressions;

namespace RepoMap;

/// <summary>Настройки: пути и строка подключения из config.env.</summary>
internal static class Config
{
    public static string ConfigPath { get; private set; } = "";
    public static string ScriptPath { get; private set; } = "";
    public static string PythonExe { get; private set; } = "python";
    public static string ProjectsRoot { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects");
    public static string ConnectionString { get; private set; } = "";
    public static bool UseSqlite { get; private set; }
    public static string SqlitePath { get; private set; } = "";
    public static string OpenCodeCli { get; private set; } = "";
    public static string OpenCodeApp { get; private set; } = "";
    public static string TerminalExe { get; private set; } = "";

    private static readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);

    public static void Load()
    {
        ConfigPath = FindConfig();
        if (ConfigPath.Length > 0)
        {
            foreach (var raw in File.ReadAllLines(ConfigPath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || !line.Contains('=')) continue;
                var i = line.IndexOf('=');
                var key = line[..i].Trim();
                var val = line[(i + 1)..].Trim().Trim('"', '\'');
                Values[key] = val;
            }
        }

        var dir = ConfigPath.Length > 0 ? Path.GetDirectoryName(ConfigPath)! : AppContext.BaseDirectory;
        var script = Path.Combine(dir, "repomap.py");
        ScriptPath = File.Exists(script) ? script : Path.Combine(AppContext.BaseDirectory, "repomap.py");

        var dsn = Values.GetValueOrDefault("REPOMAP_DSN", "");
        var backend = Values.GetValueOrDefault("REPOMAP_BACKEND", "").Trim().ToLowerInvariant();
        var sqlite = Values.GetValueOrDefault("REPOMAP_SQLITE", "").Trim();
        var sqlitePath = ResolveSqlitePath(sqlite, backend, dsn, dir);
        if (sqlitePath.Length > 0)
        {
            UseSqlite = true;
            SqlitePath = sqlitePath;
        }
        else
        {
            ConnectionString = ToNpgsql(dsn);
        }

        var root = Values.GetValueOrDefault("REPOMAP_SCAN_ROOT", "");
        if (root.Length > 0) ProjectsRoot = root;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        OpenCodeCli = Values.GetValueOrDefault("OPENCODE_CLI",
            Path.Combine(local, @"Programs\@opencode-aidesktop\resources\opencode-cli.exe"));
        OpenCodeApp = Values.GetValueOrDefault("OPENCODE_APP",
            Path.Combine(local, @"Programs\@opencode-aidesktop\OpenCode.exe"));
        TerminalExe = Values.GetValueOrDefault("OPENCODE_TERMINAL",
            Path.Combine(local, @"Microsoft\WindowsApps\wt.exe"));
    }

    private static string FindConfig()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "config.env");
            if (File.Exists(p)) return p;
        }
        var cwd = Path.Combine(Environment.CurrentDirectory, "config.env");
        return File.Exists(cwd) ? cwd : "";
    }

    /// <summary>Путь к файлу SQLite или "", если выбран Postgres.
    /// Те же правила, что и в repomap.py: REPOMAP_SQLITE, REPOMAP_BACKEND=sqlite,
    /// REPOMAP_DSN=sqlite:путь. По умолчанию — repomap.db рядом с config.env.</summary>
    private static string ResolveSqlitePath(string val, string backend, string dsn, string dir)
    {
        var def = Path.Combine(dir, "repomap.db");
        string? raw = null;
        if (val.Length > 0)
        {
            if (val is "0" or "false" or "no" or "off") return "";
            if (val is "1" or "true" or "yes" or "on") return def;
            raw = val;
        }
        else if (dsn.Trim().StartsWith("sqlite:", StringComparison.OrdinalIgnoreCase))
        {
            raw = dsn.Trim();
        }
        else if (backend == "sqlite")
        {
            return def;
        }
        if (raw == null) return "";
        if (raw.StartsWith("sqlite:", StringComparison.OrdinalIgnoreCase))
            raw = raw[7..].TrimStart('/');
        if (raw.Length == 0) return def;
        if (!Path.IsPathRooted(raw)) raw = Path.Combine(dir, raw);
        return Path.GetFullPath(raw);
    }

    /// <summary>libpq-строка (host=... dbname=...) → Npgsql.</summary>
    private static string ToNpgsql(string dsn)
    {
        if (string.IsNullOrWhiteSpace(dsn)) return "";
        if (dsn.Contains(';'))      // уже Npgsql-формат: Host=...;Database=...
            return dsn;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = "Host", ["port"] = "Port", ["dbname"] = "Database",
            ["database"] = "Database", ["user"] = "Username", ["username"] = "Username",
            ["password"] = "Password", ["sslmode"] = "SSL Mode",
            ["connect_timeout"] = "Timeout",
        };

        var sb = new StringBuilder();
        foreach (Match m in Regex.Matches(dsn, @"(\w+)\s*=\s*([^\s]+)"))
        {
            var key = map.GetValueOrDefault(m.Groups[1].Value, m.Groups[1].Value);
            var val = m.Groups[2].Value.Trim('\'', '"');
            sb.Append(key).Append('=').Append(val).Append(';');
        }
        return sb.ToString();
    }
}
