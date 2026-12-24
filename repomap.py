#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""repo-map — MCP-сервер индекса репозитория (Postgres).

Команды:
  python repomap.py serve          # MCP stdio-сервер (по умолчанию)
  python repomap.py index [ROOT]   # проиндексировать репозиторий
  python repomap.py index X:/ --name big-project --part modules/shop.orders
                                   # частичный проект: только указанные подпапки
  python repomap.py stats [ROOT]   # статистика индекса
  python repomap.py parse FILE     # отладка: показать найденные символы

Подключение к Postgres берётся из (в порядке приоритета):
  1. переменная окружения REPOMAP_DSN
  2. файл config.env рядом со скриптом (строки KEY=VALUE)
  3. стандартные PG* переменные + PGDATABASE (по умолчанию 'repomap')

Зависимости: psycopg2 (уже установлен). Больше ничего.
"""

import os
import re
import sqlite3
import sys
import json
import time
import hashlib
import subprocess
import threading
import traceback
from datetime import datetime, timezone

try:
    import psycopg2
    from psycopg2.extras import execute_values
except ImportError:
    sys.stderr.write("repo-map: нужен psycopg2 (pip install psycopg2-binary)\n")
    raise

HERE = os.path.dirname(os.path.abspath(__file__))
SCHEMA_FILE = os.path.join(HERE, "schema.sql")
SCHEMA_SQLITE_FILE = os.path.join(HERE, "schema_sqlite.sql")
CONFIG_FILE = os.path.join(HERE, "config.env")
LOG_FILE = os.path.join(HERE, "repomap.log")

MAX_FILE_BYTES = 1_000_000
MAX_BODY = 500
MAX_NOTES_PER_PATH = 8

SKIP_DIRS = {
    ".git", ".hg", ".svn", "node_modules", "bin", "obj", "dist", "build",
    ".venv", "venv", "env", "__pycache__", ".next", ".nuxt", "target",
    ".idea", ".vs", ".pytest_cache", ".mypy_cache", ".ruff_cache",
    "coverage", ".terraform", "vendor", ".gradle", ".cache",
    "res", "gradle", "wwwroot/lib", ".work",
}

# Unity: служебные папки редактора и сборок. Пропускаются только у Unity-проекта
# (см. is_unity_root): в обычном коде Library/Temp/Logs могут быть исходниками.
# ВАЖНО: папку Assets у Unity пропускать нельзя — это и есть исходники проекта.
UNITY_SKIP_DIRS = {
    "library", "temp", "logs", "usersettings", "memorycaptures",
    "recordings", "builds", "crashlytics-build",
}

LANG_BY_EXT = {
    ".py": "python", ".pyi": "python",
    ".ts": "typescript", ".tsx": "tsx", ".mts": "typescript", ".cts": "typescript",
    ".js": "javascript", ".jsx": "jsx", ".mjs": "javascript", ".cjs": "javascript",
    ".cs": "csharp", ".go": "go", ".rs": "rust", ".java": "java", ".kt": "kotlin",
    ".php": "php", ".rb": "ruby",
    ".c": "cpp", ".cc": "cpp", ".cpp": "cpp", ".cxx": "cpp",
    ".h": "cpp", ".hpp": "cpp", ".hh": "cpp",
    ".sql": "sql", ".ps1": "powershell", ".psm1": "powershell",
    ".sh": "bash", ".bash": "bash",
    ".md": "markdown", ".axaml": "xaml", ".xaml": "xaml",
    ".csproj": "xml", ".fsproj": "xml", ".sln": "sln", ".razor": "razor",
}

# Что вообще попадает в индекс: код + документация + описания проектов.
# Картинки, шрифты, .idea, android-res — игнорируются.
INDEX_EXTS = set(LANG_BY_EXT) | {".md", ".csproj", ".sln", ".fsproj", ".axaml", ".xaml", ".razor"}

# Документы: текст извлекается в repomap.doc и отдаётся через outline
DOC_EXTS = {".pdf", ".docx", ".xlsx", ".pptx"}
INDEX_EXTS |= DOC_EXTS
DOC_MAX_BYTES = 40_000_000
DOC_MAX_CHARS = 5_000_000

BRACE_LANGS = {
    "typescript", "tsx", "javascript", "jsx", "csharp", "go", "rust",
    "java", "kotlin", "php", "cpp", "powershell", "bash",
}

DECLS = {
    "typescript": [
        (r'^\s*(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(?:declare\s+)?class\s+([A-Za-z_$][\w$]*)', "class"),
        (r'^\s*(?:export\s+)?(?:declare\s+)?(?:interface|type|enum)\s+([A-Za-z_$][\w$]*)', "type"),
        (r'^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)', "function"),
        (r'^\s*(?:export\s+)?(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:function\b|\([^)]*\)\s*(?::[^=]+)?=>|[A-Za-z_$][\w$]*\s*=>)', "function"),
        (r'^\s{2,}(?:public\s+|private\s+|protected\s+|static\s+|async\s+|readonly\s+|abstract\s+|override\s+|get\s+|set\s+|\*)*([A-Za-z_$][\w$]*)\s*[<(]', "method"),
    ],
    "csharp": [
        (r'^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|sealed|abstract|static|partial|readonly|unsafe|new)\s+)*(?:class|interface|struct|enum|record)\s+(\w+)', "type"),
        (r'^\s*(?:(?:public|private|protected|internal|static|virtual|override|async|sealed|partial|abstract|extern|unsafe|new|readonly)\s+)+[\w<>\[\],\.\?]+\s+(\w+)\s*\(', "method"),
    ],
    "go": [
        (r'^func\s+(?:\([^)]*\)\s*)?(\w+)', "function"),
        (r'^type\s+(\w+)\s+(?:struct|interface)', "type"),
    ],
    "rust": [
        (r'^\s*(?:pub(?:\([^)]*\))?\s+)?(?:const\s+)?(?:async\s+)?(?:unsafe\s+)?(?:extern\s+"[^"]*"\s+)?fn\s+(\w+)', "function"),
        (r'^\s*(?:pub(?:\([^)]*\))?\s+)?(?:struct|enum|trait|union)\s+(\w+)', "type"),
        (r'^\s*impl(?:<[^>]*>)?\s+(?:[\w:]*::)?(\w+)', "impl"),
    ],
    "java": [
        (r'^\s*(?:(?:public|private|protected|abstract|final|static|sealed|data|open|internal)\s+)*(?:class|interface|enum|record|object)\s+(\w+)', "type"),
        (r'^\s*(?:(?:public|private|protected|static|final|abstract|synchronized|native|default|override|internal|suspend|open|async)\s+)+[\w<>\[\],\.\?]+\s+(\w+)\s*\(', "method"),
    ],
    "php": [
        (r'^\s*(?:abstract\s+|final\s+)?class\s+(\w+)', "class"),
        (r'^\s*(?:public\s+|private\s+|protected\s+|static\s+)*function\s+(\w+)', "function"),
    ],
    "cpp": [
        (r'^\s*(?:template\s*<[^>]*>\s*)?(?:class|struct|enum|union)\s+(\w+)', "type"),
        (r'^(?:[\w:<>\*&\s]+?)\s+(\w+)\s*\([^;]*$', "function"),
    ],
    "powershell": [
        (r'^\s*function\s+([\w-]+)', "function"),
        (r'^\s*class\s+(\w+)', "class"),
    ],
    "bash": [
        (r'^\s*(?:function\s+)?([A-Za-z_][\w-]*)\s*\(\)\s*\{?', "function"),
    ],
}
DECLS["tsx"] = DECLS["typescript"]
DECLS["jsx"] = DECLS["typescript"]
# JS: плюс ES5-стиль (Битрикс): Foo.prototype = {...}, метод «name: function (...)»,
# «A.b.c = function (...)». Методы-сокращения «name(...) {» — только с { в конце
# строки, иначе в оглавление попадают вызовы вроде «setTimeout(...)».
DECLS["javascript"] = [
    (r'^\s*([A-Za-z_$][\w$]*)\.prototype\s*=\s*(?:\{|Object\.create)', "class"),
    DECLS["typescript"][0],
    DECLS["typescript"][2],
    DECLS["typescript"][3],
    (r'^\s*([A-Za-z_$][\w$]*)\s*:\s*(?:async\s+)?function\b', "method"),
    (r'^\s*(?:[A-Za-z_$][\w$]*\.)+([A-Za-z_$][\w$]*)\s*=\s*(?:async\s+)?function\b', "function"),
    (r'^\s{2,}(?:static\s+|async\s+|get\s+|set\s+|\*)*([A-Za-z_$][\w$]*)\s*\([^)]*\)\s*\{\s*$', "method"),
]
DECLS["kotlin"] = DECLS["java"]

RESERVED = {
    "if", "for", "while", "switch", "catch", "return", "new", "typeof",
    "do", "else", "try", "using", "lock", "foreach", "sizeof", "await",
    "function", "super", "this",
}


# ---------------------------------------------------------------- утилиты

def log(msg):
    line = "[%s] %s" % (datetime.now().strftime("%H:%M:%S"), msg)
    sys.stderr.write(line + "\n")
    sys.stderr.flush()
    try:
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except OSError:
        pass


def read_config():
    if not os.path.exists(CONFIG_FILE):
        return {}
    out = {}
    with open(CONFIG_FILE, "r", encoding="utf-8-sig") as f:
        for raw in f:
            line = raw.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            k, v = line.split("=", 1)
            v = v.strip()
            if len(v) >= 2 and v[0] == v[-1] and v[0] in "\"'":
                v = v[1:-1]
            out[k.strip()] = v
    return out


def dsn():
    cfg = read_config()
    d = os.environ.get("REPOMAP_DSN") or cfg.get("REPOMAP_DSN")
    if d:
        return d
    kw = {}
    for env, key in (("PGHOST", "host"), ("PGPORT", "port"), ("PGUSER", "user"),
                     ("PGPASSWORD", "password"), ("PGSSLMODE", "sslmode")):
        v = os.environ.get(env) or cfg.get(env)
        if v:
            kw[key] = v
    kw.setdefault("dbname", os.environ.get("PGDATABASE") or cfg.get("PGDATABASE") or "repomap")
    kw.setdefault("connect_timeout", "10")
    return " ".join("%s=%s" % (k, v) for k, v in kw.items() if v)


# ---------------------------------------------------------------- выбор БД
# Postgres (по умолчанию, REPOMAP_DSN) или локальный файл SQLite:
#   REPOMAP_BACKEND=sqlite          — включить SQLite
#   REPOMAP_SQLITE=путь\к\base.db   — файл SQLite (сам включает SQLite; "1" — путь по умолчанию)
#   REPOMAP_DSN=sqlite:путь\к\base.db — то же через DSN
# По умолчанию файл лежит рядом с repomap.py: repomap.db.

def _default_sqlite_path():
    return os.path.join(HERE, "repomap.db")


def _as_sqlite_path(val):
    val = (val or "").strip()
    if not val:
        return None
    low = val.lower()
    if low in ("0", "false", "no", "off"):
        return None
    if low in ("1", "true", "yes", "on"):
        return _default_sqlite_path()
    if val.lower().startswith("sqlite:"):
        val = val[7:]
        if val.startswith("///"):
            val = val[3:]
        elif val.startswith("//"):
            val = val[2:]
        if not val:
            return _default_sqlite_path()
    if not os.path.isabs(val):
        val = os.path.join(HERE, val)
    return os.path.abspath(val)


def sqlite_path():
    """Путь к файлу SQLite или None, если используется Postgres."""
    cfg = read_config()
    v = os.environ.get("REPOMAP_SQLITE")
    if v is None:
        v = cfg.get("REPOMAP_SQLITE")
    if v and v.strip():
        if v.strip().lower() in ("0", "false", "no", "off"):
            return None
        return _as_sqlite_path(v) or _default_sqlite_path()
    backend = (os.environ.get("REPOMAP_BACKEND") or cfg.get("REPOMAP_BACKEND") or "").strip().lower()
    d = (os.environ.get("REPOMAP_DSN") or cfg.get("REPOMAP_DSN") or "").strip()
    if d.lower().startswith("sqlite:"):
        return _as_sqlite_path(d) or _default_sqlite_path()
    if backend == "sqlite":
        return _default_sqlite_path()
    return None


def use_sqlite():
    return sqlite_path() is not None


def backend_desc():
    p = sqlite_path()
    if p is not None:
        return "sqlite:%s" % p
    return re.sub(r"password=\S+", "password=***", dsn())


def _strip_root(p):
    p = os.path.abspath(p).replace("\\", "/").rstrip("/")
    if p.endswith(":"):              # корень диска: "s:" без слэша — это cwd диска, а не корень
        p += "/"
    return p


def norm_root(p):
    """Ключ проекта в базе. Локальные диски Windows регистр не различают — ключ
    в нижнем регистре. Сетевые (sshfs на Linux) различают: X:/Work и X:/work —
    разные папки, поэтому там понижается только буква диска."""
    s = _strip_root(p)
    if is_remote(s):
        return s[:1].lower() + s[1:] if s[1:2] == ":" else s
    return s.lower()


def display_root(p):
    return _strip_root(p)


def drive_missing(root):
    """Диск (или сетевой ресурс) корня не подключён — папка недоступна, а не удалена.
    Например, SSHFS-диск S: отключён: индекс и заметки такого проекта трогать нельзя."""
    drive = os.path.splitdrive(os.path.abspath(root.replace("/", os.sep)))[0]
    return bool(drive) and not os.path.isdir(drive + os.sep)


def never_purge(root):
    """По «папки нет» такой проект не удаляем: диск не подключён или он сетевой.
    Сетевой диск (sshfs) периодически отваливается и различает регистр — удаление
    по ошибке стёрло бы проект вместе с заметками."""
    return drive_missing(root) or is_remote(root.replace("/", os.sep))


def is_remote(path):
    """Сетевой диск (SSHFS-Win, SMB, подключённый ресурс) — Windows DRIVE_REMOTE."""
    if os.name != "nt":
        return False
    try:
        import ctypes
        drive = os.path.splitdrive(os.path.abspath(path))[0]
        if drive.startswith("\\\\"):
            return True               # UNC-путь
        return ctypes.windll.kernel32.GetDriveTypeW(drive + "\\") == 4
    except Exception:
        return False


def norm_part(p):
    """Подпапка частичного проекта: posix-слэши, без ./ и крайних слэшей."""
    p = (p or "").strip().replace("\\", "/").strip("/")
    while p.startswith("./"):
        p = p[2:]
    return p


def read_text(path):
    with open(path, "rb") as f:
        data = f.read()
    for enc in ("utf-8-sig", "utf-8"):
        try:
            return data.decode(enc)
        except UnicodeDecodeError:
            pass
    try:
        return data.decode("cp1251")
    except UnicodeDecodeError:
        return data.decode("utf-8", "replace")


# ---------------------------------------------------------------- разбор

def _indent(line):
    return len(line.expandtabs(4)) - len(line.expandtabs(4).lstrip())


def _py_end(lines, start_i, ind):
    for k in range(start_i + 1, len(lines)):
        if lines[k].strip() and _indent(lines[k]) <= ind:
            return k          # 1-based: строка k-1 — последняя внутри
    return len(lines)


def _py_doc(lines, start_i):
    for k in range(start_i + 1, min(start_i + 4, len(lines))):
        s = lines[k].strip()
        if not s:
            continue
        for q in ('"""', "'''", 'r"""', "r'''"):
            if s.startswith(q):
                rest = s[len(q):]
                if rest and not rest.startswith(q):
                    return rest.split(q)[0].strip()[:160]
                for j in range(k + 1, min(k + 4, len(lines))):
                    t = lines[j].strip()
                    if t and not t.startswith(q):
                        return t.split(q)[0].strip()[:160]
                return None
        return None
    return None


def _brace_end(lines, start_i):
    """Строка (1-based) закрывающей скобки блока, открытого на/после start_i."""
    open_i = None
    for k in range(start_i, min(start_i + 4, len(lines))):
        if "{" in lines[k]:
            open_i = k
            break
    if open_i is None:
        return start_i + 1
    depth = 0
    started = False
    for k in range(open_i, len(lines)):
        for ch in lines[k]:
            if ch == "{":
                depth += 1
                started = True
            elif ch == "}":
                depth -= 1
                if started and depth <= 0:
                    return k + 1
    return len(lines)


def _brace_doc(lines, start_i):
    collected = []
    for k in range(start_i - 1, max(start_i - 4, -1), -1):
        s = lines[k].strip()
        if not s:
            if collected:
                break
            continue
        if s.startswith("//") or s.startswith("///") or s.startswith("*") or s.startswith("/*"):
            t = s.lstrip("/*").strip()
            if t:
                collected.append(t)
        else:
            break
    if collected:
        return collected[-1][:160]
    return None


def extract_python(text):
    lines = text.splitlines()
    syms = []
    stack = []
    decl = re.compile(r'^(?P<ind>[ \t]*)(?:async\s+)?(?P<kw>def|class)\s+(?P<name>\w+)')
    for i, line in enumerate(lines):
        m = decl.match(line)
        if not m:
            continue
        ind = _indent(m.group("ind") or "")
        while stack and stack[-1][0] >= ind:
            stack.pop()
        name = m.group("name")
        is_class = m.group("kw") == "class"
        parent = stack[-1][1] if stack and stack[-1][2] == "class" else None
        kind = "class" if is_class else ("method" if parent else "function")
        end = _py_end(lines, i, ind)
        syms.append({
            "name": name, "kind": kind, "parent": parent,
            "start_l": i + 1, "end_l": end,
            "signature": line.strip()[:140],
            "doc": _py_doc(lines, i),
            "is_public": not name.startswith("_"),
        })
        stack.append((ind, name, kind))
    return syms


def extract_brace(text, lang):
    lines = text.splitlines()
    pats = [(re.compile(p), k) for p, k in DECLS.get(lang, [])]
    syms = []
    ctx = []          # [(end_line, name)] — открытые типы
    for i, line in enumerate(lines):
        if not line.strip():
            continue
        while ctx and ctx[-1][0] < i + 1:
            ctx.pop()
        for rx, kind in pats:
            m = rx.match(line)
            if not m:
                continue
            name = m.group(1)
            if not name or name in RESERVED:
                continue
            if kind == "function" and "(" not in line:
                continue
            end = _brace_end(lines, i)
            is_type = kind in ("class", "type", "impl")
            parent = None
            if kind == "method" or (not is_type and ctx):
                parent = ctx[-1][1] if ctx else None
            syms.append({
                "name": name, "kind": kind, "parent": parent,
                "start_l": i + 1, "end_l": end,
                "signature": line.strip()[:140],
                "doc": _brace_doc(lines, i),
                "is_public": not name.startswith("_") and "private" not in line and "internal" not in line,
            })
            if is_type:
                ctx.append((end, name))
            break
    return syms


def extract_sql(text):
    lines = text.splitlines()
    rx = re.compile(r'create\s+(?:or\s+replace\s+)?(table|view|function|procedure|index|trigger|schema)\s+(?:if\s+not\s+exists\s+)?([\w."]+)', re.I)
    syms = []
    for i, line in enumerate(lines):
        m = rx.search(line)
        if not m:
            continue
        end = i + 1
        for k in range(i, min(i + 200, len(lines))):
            if ";" in lines[k]:
                end = k + 1
                break
        else:
            end = min(i + 200, len(lines))
        syms.append({
            "name": m.group(2).strip('"'), "kind": m.group(1).lower(), "parent": None,
            "start_l": i + 1, "end_l": end,
            "signature": line.strip()[:140], "doc": None, "is_public": True,
        })
    return syms


def extract_razor(text):
    """Blazor: C#-символы живут внутри @code { } и @functions { }."""
    lines = text.splitlines()
    syms = []
    for i, line in enumerate(lines):
        if not re.match(r'\s*@(code|functions)\s*\{', line):
            continue
        end_line = _brace_end(lines, i)
        block = "\n".join(lines[i:end_line])
        for s in extract_brace(block, "csharp"):
            s["start_l"] += i
            s["end_l"] += i
            syms.append(s)
    return syms


def extract(path, lang, text):
    if lang == "python":
        return extract_python(text)
    if lang == "sql":
        return extract_sql(text)
    if lang == "razor":
        return extract_razor(text)
    if lang in BRACE_LANGS:
        syms = extract_brace(text, lang)
        if not syms and lang == "csharp" and ("CreateBuilder" in text or "HostBuilder.CreateDefault" in text):
            lines = text.splitlines()
            syms.append({
                "name": "Program", "kind": "top-level", "parent": None,
                "start_l": 1, "end_l": len(lines),
                "signature": "top-level statements (builder/DI конфигурация)",
                "doc": None, "is_public": True,
            })
        return syms
    return []


def extract_doc_text(path, ext):
    """Извлечь текст из pdf/docx/xlsx/pptx. Возвращает (text, pages, error)."""
    try:
        if ext == ".pdf":
            from pypdf import PdfReader
            reader = PdfReader(path)
            parts = []
            for page in reader.pages:
                try:
                    t = page.extract_text() or ""
                except Exception:
                    t = ""
                if t.strip():
                    parts.append(t)
            return "\n\n".join(parts), len(reader.pages), None

        if ext == ".docx":
            import docx
            d = docx.Document(path)
            parts = [p.text for p in d.paragraphs]
            for table in d.tables:
                for row in table.rows:
                    cells = [c.text.strip() for c in row.cells]
                    if any(cells):
                        parts.append(" | ".join(cells))
            return "\n".join(parts), None, None

        if ext == ".pptx":
            from pptx import Presentation
            pr = Presentation(path)
            parts = []
            for i, slide in enumerate(pr.slides, 1):
                parts.append("--- слайд %d ---" % i)
                for shape in slide.shapes:
                    if getattr(shape, "has_text_frame", False) and shape.text_frame.text.strip():
                        parts.append(shape.text_frame.text)
            return "\n".join(parts), len(pr.slides), None

        if ext == ".xlsx":
            import openpyxl
            wb = openpyxl.load_workbook(path, read_only=True, data_only=True)
            parts = []
            for ws in wb.worksheets:
                parts.append("--- лист: %s ---" % ws.title)
                for row in ws.iter_rows(values_only=True):
                    cells = ["" if c is None else str(c) for c in row]
                    if any(cells):
                        parts.append(" | ".join(cells))
            wb.close()
            return "\n".join(parts), None, None
    except Exception as e:
        return None, None, "%s: %s" % (type(e).__name__, e)
    return None, None, "формат не поддержан"


def guess_role(text, path, lang=None):
    shellish = lang in ("bash", "powershell", "python")
    for line in text.splitlines()[:15]:
        s = line.strip()
        if not s:
            continue
        if s.startswith("#") and not shellish:
            continue          # #nullable disable, #region, #if — это не описание
        if s.startswith(('"""', "'''")):
            s = s.lstrip('"\'').rstrip('"\'').strip()
        elif s.startswith("//") or s.startswith("#") or s.startswith("*") or s.startswith("/*"):
            s = s.lstrip("/*#").strip()
        elif s.startswith("--"):
            s = s[2:].strip()
        else:
            continue
        if len(s) > 4 and not s.startswith(("!", "<", "coding", "-*-", "Copyright", "(c)")):
            return s[:110]
    base = os.path.basename(path).lower()
    if base in ("readme.md", "dockerfile", "makefile"):
        return "документация/сборка"
    if "test" in base:
        return "тесты"
    return None


def sha1_of(path):
    h = hashlib.sha1()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------- БД

_tls = threading.local()


def _sqlite_timestamp(b):
    s = b.decode("utf-8") if isinstance(b, (bytes, bytearray)) else str(b)
    dt = datetime.fromisoformat(s.replace("Z", "+00:00"))
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt


def _sqlite_json(b):
    s = b.decode("utf-8") if isinstance(b, (bytes, bytearray)) else str(b)
    return json.loads(s)


def _sqlite_lower(s):
    return s.lower() if isinstance(s, str) else s


sqlite3.register_converter("timestamp", _sqlite_timestamp)
sqlite3.register_converter("json", _sqlite_json)


def _sqlite_adapt(v):
    if isinstance(v, datetime):
        if v.tzinfo is None:
            v = v.replace(tzinfo=timezone.utc)
        return v.isoformat()
    if isinstance(v, bool):
        return int(v)
    if isinstance(v, (list, dict)):
        return json.dumps(v, ensure_ascii=False)
    return v


def _sqlite_params(params):
    if params is None:
        return ()
    if isinstance(params, dict):
        return {k: _sqlite_adapt(v) for k, v in params.items()}
    return tuple(_sqlite_adapt(v) for v in params)


def _sqlite_sql(sql):
    return sql.replace("%s", "?")


class _SqliteCursor:
    def __init__(self, conn):
        self._conn = conn
        self._cur = conn._raw.cursor()

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()
        return False

    def close(self):
        try:
            self._cur.close()
        except Exception:
            pass

    def execute(self, sql, params=()):
        self._conn._begin()
        self._cur.execute(_sqlite_sql(sql), _sqlite_params(params))
        return self

    def executemany(self, sql, seq):
        self._conn._begin()
        self._cur.executemany(_sqlite_sql(sql), [_sqlite_params(p) for p in seq])
        return self

    def fetchone(self):
        return self._cur.fetchone()

    def fetchall(self):
        return self._cur.fetchall()

    def __iter__(self):
        return iter(self._cur)

    @property
    def lastrowid(self):
        return self._cur.lastrowid

    @property
    def rowcount(self):
        return self._cur.rowcount


class _SqliteConn:
    """Обёртка над sqlite3.Connection с API psycopg2-соединения.
    Файл подключён как ATTACH DATABASE ... AS repomap, поэтому SQL с именами
    repomap.repo/repomap.file и т.д. остаётся общим для обеих СУБД."""

    def __init__(self, raw, path):
        self._raw = raw
        self.path = path
        self._closed = False
        self._autocommit = True

    @property
    def closed(self):
        return 1 if self._closed else 0

    @property
    def autocommit(self):
        return self._autocommit

    @autocommit.setter
    def autocommit(self, value):
        value = bool(value)
        if value and not self._autocommit and self._raw.in_transaction:
            self._raw.execute("COMMIT")
        self._autocommit = value

    def _begin(self):
        if not self._autocommit and not self._raw.in_transaction:
            self._raw.execute("BEGIN IMMEDIATE")

    def commit(self):
        if self._raw.in_transaction:
            self._raw.execute("COMMIT")

    def rollback(self):
        if self._raw.in_transaction:
            self._raw.execute("ROLLBACK")

    def close(self):
        try:
            self._raw.close()
        finally:
            self._closed = True

    def cursor(self):
        return _SqliteCursor(self)

    def executescript(self, sql):
        self._raw.executescript(sql)


def _sqlite_connect(path):
    parent = os.path.dirname(os.path.abspath(path))
    if parent:
        os.makedirs(parent, exist_ok=True)
    raw = sqlite3.connect(":memory:", check_same_thread=False, isolation_level=None,
                          detect_types=sqlite3.PARSE_DECLTYPES)
    raw.execute("ATTACH DATABASE ? AS repomap", (path,))
    raw.execute("PRAGMA busy_timeout=30000")
    raw.execute("PRAGMA foreign_keys=ON")
    try:
        raw.execute("PRAGMA repomap.journal_mode=WAL")
    except sqlite3.Error:
        pass
    raw.create_function("lower", 1, _sqlite_lower, deterministic=True)
    raw.create_function("now", 0, lambda: datetime.now(timezone.utc).isoformat())
    return _SqliteConn(raw, path)


def conn():
    key = ("sqlite", sqlite_path()) if use_sqlite() else ("pg", dsn())
    c = getattr(_tls, "conn", None)
    if c is not None and getattr(_tls, "key", None) == key and c.closed == 0:
        try:
            c.cursor().execute("select 1")
            return c
        except Exception:
            try:
                c.close()
            except Exception:
                pass
    if key[0] == "sqlite":
        c = _sqlite_connect(key[1])
    else:
        c = psycopg2.connect(dsn())
        c.autocommit = True
    _tls.conn = c
    _tls.key = key
    return c


_schema_ok = {"v": False, "key": None}
_schema_guard = threading.Lock()


def _schema_complete(cur):
    cur.execute(
        "select to_regclass('repomap.repo') is not null"
        " and to_regclass('repomap.symbol') is not null"
        " and to_regclass('repomap.note') is not null"
        " and to_regclass('repomap.doc') is not null"
        " and exists (select 1 from information_schema.columns"
        "   where table_schema = 'repomap' and table_name = 'repo' and column_name = 'parts')")
    return bool(cur.fetchone()[0])


def _schema_complete_sqlite(cur):
    cur.execute("select name from repomap.sqlite_master where type = 'table'"
                " and name in ('repo', 'file', 'symbol', 'note', 'doc')")
    names = {r[0] for r in cur.fetchall()}
    if names != {"repo", "file", "symbol", "note", "doc"}:
        return False
    cur.execute("pragma repomap.table_info(repo)")
    cols = {r[1] for r in cur.fetchall()}
    return "parts" in cols


def ensure_schema(c):
    """DDL выполняется, только если схемы не хватает, и не чаще раза на процесс.
    ALTER/CREATE INDEX берут блокировку таблицы: если гонять их на каждой индексации,
    они встают в очередь за долгой транзакцией (индексация сетевого диска) и за ними
    повисают все остальные запросы, даже простые select."""
    key = ("sqlite", sqlite_path()) if use_sqlite() else ("pg", dsn())
    if _schema_ok["v"] and _schema_ok["key"] == key:
        return
    with _schema_guard:
        if _schema_ok["v"] and _schema_ok["key"] == key:
            return
        if key[0] == "sqlite":
            with c.cursor() as cur:
                if not _schema_complete_sqlite(cur):
                    with open(SCHEMA_SQLITE_FILE, "r", encoding="utf-8") as f:
                        sql = f.read()
                    c.executescript(sql)
        else:
            with c.cursor() as cur:
                if not _schema_complete(cur):
                    with open(SCHEMA_FILE, "r", encoding="utf-8") as f:
                        sql = f.read()
                    cur.execute("set lock_timeout = '10s'")
                    try:
                        cur.execute(sql)
                    finally:
                        cur.execute("set lock_timeout = 0")
                # trigram-индекс для поиска символов: на базах, созданных раньше
                # или без прав на pg_trgm, его могло не оказаться
                cur.execute("select to_regclass('repomap.symbol_name_trgm') is null")
                if cur.fetchone()[0]:
                    cur.execute("set lock_timeout = '10s'")
                    try:
                        cur.execute("create extension if not exists pg_trgm")
                        cur.execute("create index if not exists symbol_name_trgm"
                                    " on repomap.symbol using gin (name gin_trgm_ops)")
                    except Exception as e:
                        log("trigram-индекс не создан (поиск символов будет медленнее): %s" % e)
                    finally:
                        cur.execute("set lock_timeout = 0")
        _schema_ok["v"] = True
        _schema_ok["key"] = key


def ensure_repo(c, root, name=None):
    root_n = norm_root(root)
    if name:
        # имя — адрес проекта (REPOMAP_REPO), оно должно быть уникальным.
        # Явно заданное имя забирает себе этот проект, а одноимённый
        # (например, автоиндекс папки заметок агента) получает суффикс.
        with c.cursor() as cur:
            cur.execute("update repomap.repo set name = name || '~' || id"
                        " where lower(name) = lower(%s) and root <> %s returning root, name",
                        (name, root_n))
            for r_root, r_name in cur.fetchall():
                log("имя %s занято проектом %s — переименован в %s" % (name, r_root, r_name))
    with c.cursor() as cur:
        cur.execute("select id, name from repomap.repo where root = %s", (root_n,))
        row = cur.fetchone()
        if row:
            if name and row[1] != name:
                cur.execute("update repomap.repo set name = %s where id = %s", (name, row[0]))
                return (row[0], name)
            return row
        name = name or os.path.basename(root_n.rstrip("/")) or root_n
        cur.execute("insert into repomap.repo (root, name) values (%s, %s) returning id, name",
                    (root_n, name))
        return cur.fetchone()


def get_parts(c, repo_id):
    """Подпапки частичного проекта или None, если индексируется вся папка."""
    with c.cursor() as cur:
        cur.execute("select parts from repomap.repo where id = %s", (repo_id,))
        row = cur.fetchone()
    return list(row[0]) if row and row[0] is not None else None


def resolve_repo(c, spec):
    """spec: путь, имя или None (текущая папка).

    Неизвестный путь к существующей папке с признаками проекта индексируется
    на месте — агенту не нужно ничего запускать руками.

    REPOMAP_REPO — проект по умолчанию вместо текущей папки (когда рабочая
    папка агента и код лежат в разных местах, например код на диске S:).
    """
    spec = spec or os.environ.get("REPOMAP_REPO") or None
    with c.cursor() as cur:
        if spec:
            cur.execute(
                "select id, name, root from repomap.repo where root = %s or lower(name) = lower(%s)"
                " order by (root = %s) desc, (parts is not null) desc, id limit 1",
                (norm_root(spec), spec, norm_root(spec)))
        else:
            cur.execute("select id, name, root from repomap.repo where root = %s",
                        (norm_root(os.getcwd()),))
        row = cur.fetchone()
    if row:
        if drive_missing(row[2]):
            return None               # диск отключён — не удаляем, просто недоступно
        if _auto_index_running(row[2]):
            raise RuntimeError("индексация %s ещё идёт в фоне — повтори вызов через минуту" % row[2])
        if not os.path.isdir(row[2].replace("/", os.sep)):
            if not never_purge(row[2]):
                purge_missing()
            return None
        return row

    candidate = spec or os.getcwd()
    if not os.path.isdir(candidate):
        return None
    if len(os.path.abspath(candidate)) <= 3:
        return None                   # корень диска целиком не индексируем (только частями, через CLI)
    if not spec and is_ignored(candidate):
        return None
    if is_aggregate(candidate):
        return None
    if not spec and not has_project_marker(candidate):
        return None
    if is_remote(candidate):
        raise RuntimeError(
            "%s на сетевом диске — целиком не индексирую (по sshfs это часы). "
            "Создай частичный проект: repo_map(repo=\"%s\", name=\"<имя>\", add=\"<подпапка>[,<подпапка>]\")"
            % (display_root(candidate), candidate))
    job = _start_auto_index(candidate)
    job.join(timeout=AUTO_INDEX_WAIT)
    if job.is_alive():
        raise RuntimeError(
            "индексирую %s в фоне (папка большая или диск медленный) — повтори вызов через минуту"
            % display_root(candidate))
    if getattr(job, "error", None):
        return None
    with c.cursor() as cur:
        cur.execute("select id, name, root from repomap.repo where root = %s",
                    (norm_root(candidate),))
        return cur.fetchone()


# Сколько секунд вызов ждёт автоиндексацию нового проекта, прежде чем ответить
# «индексирую в фоне». Иначе индексация сетевого диска вешает вызов на минуты.
AUTO_INDEX_WAIT = float(os.environ.get("REPOMAP_AUTO_WAIT") or 20)
_auto_jobs = {}
_auto_guard = threading.Lock()


def _start_auto_index(root):
    key = norm_root(root)
    with _auto_guard:
        job = _auto_jobs.get(key)
        if job is not None and job.is_alive():
            return job

        def run():
            try:
                index_repo(root, verbose=True)
            except Exception as e:
                job.error = e
                log("auto-index failed for %s: %s" % (root, e))

        job = threading.Thread(target=run, daemon=True)
        job.error = None
        _auto_jobs[key] = job
        job.start()
        return job


def _auto_index_running(root):
    job = _auto_jobs.get(norm_root(root))
    return job is not None and job.is_alive()


PROJECT_MARKERS = (
    ".git", ".hg", ".sln", "go.mod", "Cargo.toml", "package.json",
    "pyproject.toml", "setup.py", "pom.xml", "build.gradle", "build.gradle.kts",
    "ProjectSettings",          # Unity: папка настроек рядом с Assets
)


def is_unity_root(root):
    """Корень Unity-проекта: Assets + ProjectSettings (или только ProjectSettings)."""
    try:
        settings = os.path.isdir(os.path.join(root, "ProjectSettings"))
        return settings and os.path.isdir(os.path.join(root, "Assets"))
    except OSError:
        return False


def skip_dirs(root=None):
    """Набор папок, которые не обходим. Для Unity добавляются служебные."""
    s = set(SKIP_DIRS)
    if root and is_unity_root(root):
        s |= UNITY_SKIP_DIRS
    return s


def has_project_marker(root):
    try:
        names = os.listdir(root)
    except OSError:
        return False
    for n in names:
        if n in PROJECT_MARKERS:
            return True
        if n.endswith((".csproj", ".fsproj", ".vbproj")):
            return True
    return False


_ignore_cache = {}


def is_ignored(path):
    """Префиксы из REPOMAP_IGNORE — не индексируются автоматически
    (явный запрос repo="путь" по-прежнему работает)."""
    raw = os.environ.get("REPOMAP_IGNORE")
    if raw is None:
        if "v" not in _ignore_cache:
            _ignore_cache["v"] = read_config().get("REPOMAP_IGNORE", "")
        raw = _ignore_cache["v"]
    if not raw:
        return False
    p = norm_root(path)
    for part in raw.replace(";", ",").split(","):
        part = part.strip().replace("\\", "/").lower().rstrip("/")
        if part and (p == part or p.startswith(part + "/")):
            return True
    return False


def is_aggregate(path):
    """Папка-контейнер: сама не проект, но внутри 2+ проекта.
    Такие нельзя индексировать целиком — иначе дубли со всех подпроектов."""
    if has_project_marker(path):
        return False
    try:
        names = os.listdir(path)
    except OSError:
        return False
    subs = 0
    for n in names:
        if n.startswith("."):
            continue
        p = os.path.join(path, n)
        if os.path.isdir(p) and has_project_marker(p):
            subs += 1
            if subs >= 2:
                return True
    return False


_fresh_locks = {}
_fresh_guard = threading.Lock()
_last_check = {}

# MCP-сервер (serve) обновляет индекс в фоне: вызов отвечает сразу по текущему
# индексу, а досинхронизация с диском идёт в отдельном потоке. Замер на проекте
# ~100 файлов: 200 мс из 206 мс ответа уходили на эту проверку. CLI (map и т.п.)
# по-прежнему обновляет синхронно — процесс завершится раньше фонового потока.
BACKGROUND_REFRESH = False
_refresh_q = None
_refresh_pending = set()
_refresh_thread = None


def _fresh_lock(repo_id):
    with _fresh_guard:
        return _fresh_locks.setdefault(repo_id, threading.Lock())


def _refresh_worker():
    # Один поток на процесс: его подключение к БД (thread-local) живёт долго,
    # а не открывается заново на каждую проверку.
    while True:
        repo_id, root = _refresh_q.get()
        lock = _fresh_lock(repo_id)
        try:
            with lock:
                index_repo(root, verbose=False)
        except Exception as e:
            log("refresh failed for %s: %s" % (root, e))
        finally:
            with _fresh_guard:
                _refresh_pending.discard(repo_id)


def ensure_fresh(repo_id, root, force=False):
    """Дешёвая инкрементальная досинхронизация с диском (не чаще TTL)."""
    global _refresh_q, _refresh_thread
    try:
        ttl = float(os.environ.get("REPOMAP_TTL", "10"))
    except ValueError:
        ttl = 10.0
    now = time.monotonic()
    if not force and now - _last_check.get(repo_id, 0.0) < ttl:
        return
    if BACKGROUND_REFRESH and not force:
        import queue
        with _fresh_guard:
            _last_check[repo_id] = now
            if repo_id in _refresh_pending:
                return                # уже в очереди или обновляется
            _refresh_pending.add(repo_id)
            if _refresh_thread is None or not _refresh_thread.is_alive():
                _refresh_q = _refresh_q or queue.Queue()
                _refresh_thread = threading.Thread(target=_refresh_worker, daemon=True)
                _refresh_thread.start()
        _refresh_q.put((repo_id, root))
        return
    lock = _fresh_lock(repo_id)
    if not lock.acquire(blocking=False):
        return                        # уже обновляется в другом потоке
    try:
        _last_check[repo_id] = now
        index_repo(root, verbose=False)
    except Exception as e:
        log("refresh failed for %s: %s" % (root, e))
    finally:
        lock.release()


# ---------------------------------------------------------------- индексация

# Скрытые папки пропускаются, кроме этих: у некоторых CMS шаблоны компонентов
# лежат в templates/.default — это код, а не служебная папка.
KEEP_DOT_DIRS = {".default"}


def _skip_dot(d):
    return d.startswith(".") and d not in KEEP_DOT_DIRS


def list_files(root, parts=None):
    skip = skip_dirs(root)
    if parts is not None:
        # частичный проект: обходим только свои подпапки, git не трогаем
        # (на сетевом диске git ls-files по всему корню идёт минутами)
        res = []
        for part in parts:
            base = os.path.join(root, part.replace("/", os.sep))
            if os.path.isfile(base):  # часть-файл: проект из файлов, с которыми работали
                if _indexable(part, skip):
                    res.append(part)
                continue
            for dirpath, dirnames, filenames in os.walk(base):
                dirnames[:] = [d for d in dirnames if d not in skip and not _skip_dot(d)]
                for fn in filenames:
                    rel = os.path.relpath(os.path.join(dirpath, fn), root).replace("\\", "/")
                    if _indexable(rel, skip):
                        res.append(rel)
        return sorted(set(res))
    git_dir = os.path.join(root, ".git")
    if os.path.exists(git_dir):
        try:
            out = subprocess.run(
                ["git", "-C", root, "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                # stdin=DEVNULL обязателен: без него git наследует stdin MCP-сервера
                # (пайп от клиента). При двух одновременных индексациях один git
                # зависает на этом пайпе до закрытия stdin — вызов висит минутами.
                stdin=subprocess.DEVNULL,
                capture_output=True, check=True, timeout=60).stdout
            paths = [p for p in out.decode("utf-8", "replace").split("\0") if p]
            if paths:
                return [p for p in paths if _indexable(p, skip)]
        except Exception:
            pass
    res = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in skip and not _skip_dot(d)]
        for fn in filenames:
            full = os.path.join(dirpath, fn)
            rel = os.path.relpath(full, root).replace("\\", "/")
            if _indexable(rel, skip):
                res.append(rel)
    return res


def _indexable(rel, skip=None):
    low = rel.lower()
    if "/" in low:
        parts = low.split("/")
        skip_set = skip if skip is not None else SKIP_DIRS
        if any(p in skip_set for p in parts[:-1]):
            return False
    if low.endswith((".min.js", ".min.css", "-lock.json", "package-lock.json")):
        return False
    return os.path.splitext(low)[1] in INDEX_EXTS


def find_projects(root, max_depth=2):
    """Папки с признаками проекта. Если есть .sln — берём корень решения,
    а не отдельные csproj внутри него."""
    root = os.path.abspath(root)

    def _walk():
        for dirpath, dirnames, filenames in os.walk(root):
            depth = len(os.path.relpath(dirpath, root).split(os.sep)) - 1
            if dirpath != root and depth > max_depth:
                dirnames[:] = []
                continue
            dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS and not d.startswith("."))
            yield dirpath, dirnames, filenames

    sols = set()
    for dirpath, _dirs, filenames in _walk():
        if any(f.lower().endswith(".sln") for f in filenames):
            sols.add(os.path.normcase(dirpath))

    found = []
    for dirpath, dirnames, _files in _walk():
        nc = os.path.normcase(dirpath)
        if nc in sols:
            found.append(dirpath)
            dirnames[:] = []
            continue
        if any(nc.startswith(s + os.sep) for s in sols):
            dirnames[:] = []          # уже покрыто решением выше
            continue
        if has_project_marker(dirpath):
            found.append(dirpath)
            dirnames[:] = []
    return found


def purge_missing(prefix=None):
    """Удалить репозитории, чьих корней больше нет на диске."""
    c = conn()
    ensure_schema(c)
    with c.cursor() as cur:
        cur.execute("select id, name, root from repomap.repo")
        rows = cur.fetchall()
        dead = [r for r in rows
                if not never_purge(r[2])
                and not os.path.isdir(r[2].replace("/", os.sep))
                and (prefix is None or r[2].startswith(norm_root(prefix)))]
        for rid, name, root in dead:
            cur.execute("delete from repomap.repo where id = %s", (rid,))
    return [(n, r) for _, n, r in dead]


def _index_file(cur, repo_id, root, rel, row, force, sqlite_mode):
    """Проиндексировать один файл. row — (id, sha1, size_b, mtime, lang) из базы или None.
    Возвращает ("added" | "updated" | "skipped" | None, число символов)."""
    full = os.path.join(root, rel.replace("/", os.sep))
    try:
        st = os.stat(full)
    except OSError:
        return None, 0
    ext = os.path.splitext(rel)[1].lower()
    lang = LANG_BY_EXT.get(ext)
    if lang is None and ext not in DOC_EXTS and st.st_size > 200_000:
        return None, 0
    mtime = datetime.fromtimestamp(st.st_mtime, tz=timezone.utc)
    if row and not force and row[2] == st.st_size and row[3] is not None and \
            abs(row[3].timestamp() - st.st_mtime) < 1 and row[1]:
        if lang and row[4] != lang:
            cur.execute("update repomap.file set lang=%s where id=%s", (lang, row[0]))
        return "skipped", 0

    digest = sha1_of(full)
    if row and not force and row[1] == digest and row[2] == st.st_size:
        # содержимое то же, сменился только mtime — запоминаем новый, чтобы
        # следующая проверка не пересчитывала sha1
        cur.execute("update repomap.file set mtime=%s, lang=%s where id=%s",
                    (mtime, lang or row[4], row[0]))
        return "skipped", 0

    text, n_lines, role, syms = "", None, None, []
    doc_payload = None
    if ext in DOC_EXTS:
        if st.st_size <= DOC_MAX_BYTES:
            dtext, dpages, derr = extract_doc_text(full, ext)
            if dtext and dtext.strip():
                body = dtext[:DOC_MAX_CHARS]
                doc_payload = (body, dpages)
                n_lines = body.count("\n") + 1
                first = next((ln.strip() for ln in body.splitlines() if ln.strip()), "")
                role = first[:110] or None
            elif derr:
                log("документ не разобран %s: %s" % (rel, derr))
        else:
            role = "документ больше 40 МБ"
    elif st.st_size <= MAX_FILE_BYTES:
        try:
            text = read_text(full)
            n_lines = text.count("\n") + 1
            role = guess_role(text, rel, lang)
            if lang:
                syms = extract(full, lang, text)
        except Exception as e:
            log("parse fail %s: %s" % (rel, e))
    else:
        role = "большой файл, не разбирался"

    if row:
        file_id = row[0]
        cur.execute(
            "update repomap.file set lang=%s, size_b=%s, mtime=%s, sha1=%s, n_lines=%s, role=%s where id=%s",
            (lang, st.st_size, mtime, digest, n_lines, role, file_id))
        cur.execute("delete from repomap.symbol where file_id = %s", (file_id,))
        res = "updated"
    else:
        cur.execute(
            "insert into repomap.file (repo_id, path, lang, size_b, mtime, sha1, n_lines, role)"
            " values (%s,%s,%s,%s,%s,%s,%s,%s) returning id",
            (repo_id, rel, lang, st.st_size, mtime, digest, n_lines, role))
        file_id = cur.fetchone()[0]
        res = "added"

    if ext in DOC_EXTS:
        if doc_payload is not None:
            cur.execute(
                "insert into repomap.doc (file_id, text, pages, chars)"
                " values (%s,%s,%s,%s)"
                " on conflict (file_id) do update set text = excluded.text,"
                " pages = excluded.pages, chars = excluded.chars",
                (file_id, doc_payload[0], doc_payload[1], len(doc_payload[0])))
        else:
            cur.execute("delete from repomap.doc where file_id = %s", (file_id,))

    if syms:
        sym_rows = [(file_id, s["name"], s["kind"], s["parent"], s["start_l"],
                     s["end_l"], s["signature"], s["doc"], s["is_public"]) for s in syms]
        if sqlite_mode:
            cur.executemany(
                "insert into repomap.symbol"
                " (file_id, name, kind, parent, start_l, end_l, signature, doc, is_public)"
                " values (%s,%s,%s,%s,%s,%s,%s,%s,%s)", sym_rows)
        else:
            execute_values(cur,
                "insert into repomap.symbol"
                " (file_id, name, kind, parent, start_l, end_l, signature, doc, is_public)"
                " values %s", sym_rows)
    return res, len(syms)


def refresh_file(c, repo_id, root, path):
    """Точечная синхронная досинхронизация одного файла (outline): индекс проекта
    обновляется в фоне, а оглавление файла, который агент только что правил,
    должно быть актуальным сразу. Стоит один select и один stat."""
    with c.cursor() as cur:
        cur.execute("select path, id, sha1, size_b, mtime, lang from repomap.file"
                    " where repo_id = %s and lower(path) = lower(%s)", (repo_id, path))
        r = cur.fetchone()
    if not r:
        return False
    rel, row = r[0], r[1:]
    try:
        st = os.stat(os.path.join(root.replace("/", os.sep), rel.replace("/", os.sep)))
    except OSError:
        return False
    if row[2] == st.st_size and row[3] is not None and abs(row[3].timestamp() - st.st_mtime) < 1:
        return False
    c.autocommit = False
    try:
        with c.cursor() as cur:
            res, _ = _index_file(cur, repo_id, root.replace("/", os.sep), rel, row, False, use_sqlite())
        c.commit()
    except Exception:
        c.rollback()
        raise
    finally:
        c.autocommit = True
    return res == "updated"


def index_repo(root, verbose=True, force=False, name=None, add_parts=None):
    """add_parts — подпапки (относительно root), которые надо добавить в частичный
    проект. Проект становится частичным при первом add_parts и дальше
    индексирует только свои части. name — имя проекта в индексе."""
    root = os.path.abspath(root)
    if drive_missing(root):
        raise RuntimeError("диск не подключён: %s" % root)
    if not os.path.isdir(root) and is_remote(root):
        raise RuntimeError("папки нет на сетевом диске (регистр? диск отвалился?): %s" % root)
    if not os.path.isdir(root):
        c = conn()
        ensure_schema(c)
        with c.cursor() as cur:
            cur.execute("delete from repomap.repo where root = %s returning name", (norm_root(root),))
            gone = cur.fetchall()
        if verbose and gone:
            log("удалён из индекса (папки нет): %s" % root)
        return {"repo": gone[0][0] if gone else os.path.basename(root),
                "added": 0, "updated": 0, "skipped": 0, "symbols": 0,
                "seconds": 0.0, "files": 0, "deleted": bool(gone)}
    c = conn()
    ensure_schema(c)
    if len(root) <= 3 and not add_parts:
        # корень диска целиком не индексируем — только как частичный проект
        with c.cursor() as cur:
            cur.execute("select parts from repomap.repo where root = %s", (norm_root(root),))
            row = cur.fetchone()
        if not row or row[0] is None:
            raise ValueError("корень диска целиком не индексируется — укажи подпапки (--part)")
    repo_id, repo_name = ensure_repo(c, root, name)
    parts = get_parts(c, repo_id)
    if add_parts:
        new = []
        for p in add_parts:
            p = norm_part(p)
            if not p or p.startswith("..") or ":" in p:
                raise ValueError("путь должен быть относительно корня проекта: %r" % p)
            full = os.path.join(root, p.replace("/", os.sep))
            if not os.path.isdir(full) and not os.path.isfile(full):
                raise ValueError("нет такой папки или файла: %s" % full)
            new.append(p)
        merged = list(parts or [])
        for p in new:
            # часть уже покрыта более общей — не дублируем; более узкие поглощаем
            if any(p == q or p.startswith(q + "/") for q in merged):
                continue
            merged = [q for q in merged if not q.startswith(p + "/")] + [p]
        parts = sorted(merged)
        with c.cursor() as cur:
            cur.execute("update repomap.repo set parts = %s where id = %s", (parts, repo_id))
    files = list_files(root, parts)
    t0 = time.time()
    counts = {"added": 0, "updated": 0, "skipped": 0}
    symbols_total = 0
    sqlite_mode = use_sqlite()

    # Все строки проекта — одним запросом, до транзакции: раньше на каждый файл
    # уходил отдельный select (сотни обращений к серверу на каждую проверку свежести),
    # а в SQLite первый же select брал блокировку записи на весь обход диска.
    with c.cursor() as cur:
        cur.execute("select path, id, sha1, size_b, mtime, lang from repomap.file where repo_id = %s",
                    (repo_id,))
        known = {r[0]: r[1:] for r in cur.fetchall()}

    c.autocommit = False
    try:
        with c.cursor() as cur:
            for rel in files:
                res, nsyms = _index_file(cur, repo_id, root, rel, known.get(rel), force, sqlite_mode)
                if res:
                    counts[res] += 1
                symbols_total += nsyms

            if files or parts is not None:
                present = set(files)
                dead = [v[0] for p, v in known.items() if p not in present]
                if dead:
                    if sqlite_mode:
                        cur.execute("delete from repomap.file where id in (select value from json_each(%s))",
                                    (json.dumps(dead),))
                    else:
                        cur.execute("delete from repomap.file where id = any(%s)", (dead,))
            cur.execute("update repomap.repo set indexed_at = now() where id = %s", (repo_id,))
        c.commit()
    except Exception:
        c.rollback()
        raise
    finally:
        c.autocommit = True

    dt = time.time() - t0
    added, updated, skipped = counts["added"], counts["updated"], counts["skipped"]
    if verbose:
        log("index %s: +%d ~%d =%d, %d символов, %.1f c"
            % (repo_name, added, updated, skipped, symbols_total, dt))
    return {"repo": repo_name, "added": added, "updated": updated,
            "skipped": skipped, "symbols": symbols_total, "seconds": round(dt, 1),
            "files": added + updated + skipped}


# ---------------------------------------------------------------- инструменты

def _plural(n, one, few, many):
    n10, n100 = n % 10, n % 100
    if n10 == 1 and n100 != 11:
        return one
    if 2 <= n10 <= 4 and not 12 <= n100 <= 14:
        return few
    return many


def _short(s, n):
    if len(s) <= n:
        return s
    return "…" + s[-(n - 1):]


def _fmt_ago(ts):
    if ts is None:
        return "никогда"
    delta = (datetime.now(timezone.utc) - ts).total_seconds()
    if delta < 90:
        return "только что"
    if delta < 5400:
        return "%d мин назад" % (delta // 60)
    if delta < 172800:
        return "%d ч назад" % (delta // 3600)
    return "%d дн назад" % (delta // 86400)


def tool_repo_map(args):
    spec = args.get("repo")
    depth = int(args.get("depth") or 2)
    c = conn()
    ensure_schema(c)
    if spec == "*":
        with c.cursor() as cur:
            cur.execute(
                "select r.name, r.root,"
                " (select count(*) from repomap.file f where f.repo_id = r.id),"
                " (select count(*) from repomap.symbol s join repomap.file f on f.id = s.file_id"
                "   where f.repo_id = r.id),"
                " r.indexed_at"
                " from repomap.repo r order by r.name")
            rows = cur.fetchall()
        if not rows:
            return "индекс пуст"
        tot_f = sum(r[2] for r in rows)
        tot_s = sum(r[3] for r in rows)
        out = ["%d %s, %d %s:" % (len(rows), _plural(len(rows), "проект", "проекта", "проектов"),
                                  tot_f, _plural(tot_f, "файл", "файла", "файлов")),
               ""]
        for name, root, nf, ns, indexed in rows:
            out.append("  %-20s %5d %-6s %6d %-9s  %s"
                       % (name, nf, _plural(nf, "файл", "файла", "файлов"),
                          ns, _plural(ns, "символ", "символа", "символов"), _fmt_ago(indexed)))
        out.append("")
        out.append("итого %d %s" % (tot_s, _plural(tot_s, "символ", "символа", "символов")))
        return "\n".join(out)

    add = args.get("add")
    if isinstance(add, str):
        add = [x for x in re.split(r"[,;]", add) if x.strip()]
    created = False
    if add and spec and os.path.isdir(spec):
        with c.cursor() as cur:
            cur.execute("select 1 from repomap.repo where root = %s", (norm_root(spec),))
            known = cur.fetchone() is not None
        if not known:
            # новый проект + add — сразу частичный: индексируем только части,
            # а не всю папку (на сетевом диске полная индексация идёт часами)
            index_repo(spec, verbose=True, add_parts=add, name=args.get("name") or None)
            created = True

    r = resolve_repo(c, spec)
    if not r:
        return ("Не нашёл проект для %s.\n"
                "Большая папка или сетевой диск — создай частичный проект: "
                "repo=\"<полный путь>\", add=\"<подпапка>[,<подпапка>]\".\n"
                "Маленький проект — передай repo=\"<полный путь>\", проиндексирую целиком.\n"
                "Сводка по всем проектам: repo=\"*\"." % display_root(spec or os.getcwd()))
    repo_id, name, root = r
    added_msg = None
    if add and created:
        added_msg = "создан частичный проект, в индексе: %s" % ", ".join(norm_part(a) for a in add)
        _last_check[repo_id] = time.monotonic()
    elif add:
        if get_parts(c, repo_id) is None:
            return ("%s проиндексирован целиком — add не нужен (и превратил бы его в частичный)." % name)
        res = index_repo(root.replace("/", os.sep), verbose=True, add_parts=add)
        _last_check[repo_id] = time.monotonic()
        added_msg = "добавлено в индекс: %s (+%d ~%d файлов, %.1f c)" % (
            ", ".join(norm_part(a) for a in add), res["added"], res["updated"], res["seconds"])
    else:
        ensure_fresh(repo_id, root)
    parts = get_parts(c, repo_id)
    with c.cursor() as cur:
        cur.execute(
            "select f.path, f.role,"
            " (select count(*) from repomap.symbol s where s.file_id = f.id) as ns"
            " from repomap.file f where f.repo_id = %s order by f.path", (repo_id,))
        rows = cur.fetchall()
        cur.execute("select indexed_at from repomap.repo where id = %s", (repo_id,))
        indexed = cur.fetchone()[0]

    lines = []
    dirs = {}
    for path, role, ns in rows:
        top = path.split("/")[0] if "/" in path else "."
        if parts:                     # частичный проект — группируем по его частям
            top = next((p for p in parts if path.startswith(p + "/")), top)
        d = dirs.setdefault(top, [0, 0])
        d[0] += 1
        d[1] += ns or 0

    total_sym = sum((r[2] or 0) for r in rows)
    lines.append("%s — %d %s, %d %s · индекс: %s"
                 % (name, len(rows), _plural(len(rows), "файл", "файла", "файлов"),
                    total_sym, _plural(total_sym, "символ", "символа", "символов"),
                    _fmt_ago(indexed)))
    lines.append("корень: %s" % display_root(root))
    if added_msg:
        lines.append(added_msg)
    if parts is not None:
        lines.append("частичный проект: в индексе только части ниже. Файл, с которым работаешь, "
                     "добавляется сам при outline/note_add; папку целиком — repo_map(add=\"<путь от корня>\").")
    lines.append("")
    for top in sorted(dirs):
        cnt, syms = dirs[top]
        lines.append("  %-28s %4d файлов %5d симв." % (top + ("/" if top != "." else ""), cnt, syms))

    if depth >= 2:
        code = [x for x in rows if (x[2] or 0) > 0]
        rest = len(rows) - len(code)
        lines.append("")
        lines.append("файлы с символами:")
        shown = 0
        for path, role, ns in code:
            if shown >= 60:
                lines.append("  ... ещё %d" % (len(code) - shown))
                break
            lines.append("  %-58s %4d  %s" % (_short(path, 58), ns, (role or "")[:55]))
            shown += 1
        if rest:
            lines.append("  (+%d файлов без символов: .md, .csproj, .axaml, .sln)" % rest)
    return "\n".join(lines)


def _rel_in_repo(root, path):
    """Путь файла относительно корня проекта; абсолютный путь внутри корня тоже принимается."""
    p = path.strip().replace("\\", "/")
    r = display_root(root.replace("/", os.sep)).rstrip("/") + "/"
    if p.lower().startswith(r.lower()):
        p = p[len(r):]
    while p.startswith("./"):
        p = p[2:]
    return p.lstrip("/")


def _auto_add_file(c, repo_id, root, p):
    """Частичный проект: файл, с которым агент работает (outline/note_add), но которого
    ещё нет в индексе, добавляется в проект сам. Так проект растёт из реально
    тронутых файлов, без индексации целых папок."""
    if get_parts(c, repo_id) is None or not p or p.startswith("..") or ":" in p:
        return False
    full = os.path.join(root.replace("/", os.sep), p.replace("/", os.sep))
    if not os.path.isfile(full) or not _indexable(p):
        return False
    index_repo(root.replace("/", os.sep), verbose=True, add_parts=[p])
    _last_check[repo_id] = time.monotonic()
    return True


def tool_outline(args):
    path = (args.get("path") or "").strip()
    if not path:
        return "нужен параметр path (относительно корня репозитория)"
    c = conn()
    ensure_schema(c)
    r = resolve_repo(c, args.get("repo"))
    if not r:
        return "репозиторий не найден в индексе"
    repo_id, name, root = r
    ensure_fresh(repo_id, root)
    p = _rel_in_repo(root, path)
    try:
        refresh_file(c, repo_id, root, p)
    except Exception as e:
        log("refresh_file failed for %s: %s" % (p, e))
    with c.cursor() as cur:
        cur.execute(
            "select id, path, n_lines, role, lang, sha1 from repomap.file"
            " where repo_id = %s and lower(path) = lower(%s)", (repo_id, p))
        f = cur.fetchone()
        if not f and _auto_add_file(c, repo_id, root, p):
            cur.execute(
                "select id, path, n_lines, role, lang, sha1 from repomap.file"
                " where repo_id = %s and lower(path) = lower(%s)", (repo_id, p))
            f = cur.fetchone()
        if not f:
            cur.execute(
                "select id, path, n_lines, role, lang, sha1 from repomap.file"
                " where repo_id = %s and lower(path) like lower(%s) limit 5",
                (repo_id, "%" + p + "%"))
            cand = cur.fetchall()
            if not cand:
                return "файл не найден ни в индексе, ни на диске: %s" % path
            return "не найдено точное совпадение, кандидаты:\n" + "\n".join("  " + x[1] for x in cand)
        file_id, fpath, n_lines, role, lang, sha1 = f

        if os.path.splitext(fpath)[1].lower() in DOC_EXTS:
            cur.execute("select text, pages, chars from repomap.doc where file_id = %s", (file_id,))
            d = cur.fetchone()
            if not d:
                return ("%s — документ, текст не извлечён (сканированный PDF или пустой файл). "
                        "Нужен OCR." % fpath)
            dtext, pages, chars = d
            off = max(0, int(args.get("offset") or 0))
            lim = max(500, min(int(args.get("limit") or 8000), 40000))
            end = min(len(dtext), off + lim)
            head = "%s  (%d %s%s)" % (
                fpath, chars, _plural(chars, "символ", "символа", "символов"),
                (", стр. %d" % pages) if pages else "")
            out = [head, "", dtext[off:end]]
            if end < len(dtext):
                out.append("")
                out.append("… ещё %d символов. Продолжение: offset=%d" % (len(dtext) - end, end))
            return "\n".join(out)

        cur.execute(
            "select name, kind, parent, start_l, end_l, signature, doc, is_public"
            " from repomap.symbol where file_id = %s order by start_l", (file_id,))
        syms = cur.fetchall()
        cur.execute(
            "select symbol, body, tags, source, created_at, sha1_at_write"
            " from repomap.note where repo_id = %s and lower(path) = lower(%s)"
            " order by created_at", (repo_id, fpath))
        notes = cur.fetchall()

    out = ["%s  (%s строк%s)" % (fpath, n_lines if n_lines else "?", ", " + role if role else "")]
    if not syms:
        out.append("  (символов не найдено — язык %s или пустой файл)" % (lang or "неизвестен"))
    for name_, kind, parent, sl, el, sig, doc, pub in syms:
        ind = "    " if parent else "  "
        prefix = ("%s: " % parent) if parent else ""
        out.append("%sL%-5d %-9s %s%s%s"
                   % (ind, sl, kind, prefix, name_, "" if pub else "  [private]"))
        if sig and sig.strip() != name_:
            out.append("%s         %s" % (ind, sig[:110]))
        if doc:
            out.append("%s         «%s»" % (ind, doc[:110]))
    if notes:
        out.append("")
        out.append("заметки:")
        for sym, body, tags, source, created, sha in notes:
            stale = " ⚠устарело" if (sha and sha1 and sha != sha1) else ""
            tag_s = (" #" + " #".join(tags)) if tags else ""
            where = ("[%s] " % sym) if sym else ""
            out.append("  %s%s%s (%s, %s)%s" % (where, body[:200], tag_s, source, _fmt_ago(created), stale))
    return "\n".join(out)


def tool_find_symbol(args):
    q = (args.get("name") or "").strip()
    if not q:
        return "нужен параметр name"
    kind = args.get("kind")
    c = conn()
    ensure_schema(c)
    repo_id = None
    spec = args.get("repo")
    if not spec:
        spec = os.environ.get("REPOMAP_REPO")    # проект по умолчанию; "*" — по всем
    if spec and spec != "*":
        r = resolve_repo(c, spec)
        if not r:
            return "репозиторий не найден"
        repo_id = r[0]
        ensure_fresh(repo_id, r[2])
    sql = ("select r.name, f.path, s.name, s.kind, s.start_l, s.end_l, s.signature, s.doc"
           " from repomap.symbol s join repomap.file f on f.id = s.file_id"
           " join repomap.repo r on r.id = f.repo_id"
           # Postgres: ilike по name идёт через trigram-индекс symbol_name_trgm
           # (замер: 1–2 мс против ~100 мс у lower(name) like — полный перебор).
           # В SQLite ilike нет, там lower() — своя функция с поддержкой кириллицы.
           + (" where lower(s.name) like lower(%s)" if use_sqlite() else " where s.name ilike %s"))
    params = ["%" + q + "%"]
    if repo_id:
        sql += " and r.id = %s"
        params.append(repo_id)
    if kind:
        sql += " and s.kind = %s"
        params.append(kind)
    sql += (" order by (lower(s.name) = lower(%s)) desc, length(s.name), r.name, f.path, s.start_l"
            " limit 25")
    params.append(q)
    with c.cursor() as cur:
        cur.execute(sql, params)
        rows = cur.fetchall()
    if not rows:
        return "ничего не найдено по «%s»" % q
    out = ["%d %s:" % (len(rows), _plural(len(rows), "совпадение", "совпадения", "совпадений"))]
    for rn, fp, nm, kd, sl, el, sig, doc in rows:
        out.append("  %-12s %s:%d-%d  %s %s" % ("[" + rn + "]", fp, sl, el or sl, kd, nm))
        if sig and nm not in sig:
            out.append("               %s" % sig[:110])
    return "\n".join(out)


def tool_note_add(args):
    path = (args.get("path") or "").strip()
    body = (args.get("body") or "").strip()
    if not path or not body:
        return "нужны path и body"
    if len(body) > MAX_BODY:
        body = body[:MAX_BODY]
    c = conn()
    ensure_schema(c)
    r = resolve_repo(c, args.get("repo"))
    if not r:
        return "репозиторий не найден в индексе"
    repo_id, name, root = r
    ensure_fresh(repo_id, root)
    p = _rel_in_repo(root, path)
    tags = args.get("tags") or []
    if isinstance(tags, str):
        tags = [t.strip() for t in tags.split(",") if t.strip()]
    with c.cursor() as cur:
        cur.execute("select id, path, sha1 from repomap.file where repo_id=%s and lower(path)=lower(%s)",
                    (repo_id, p))
        f = cur.fetchone()
        if not f and _auto_add_file(c, repo_id, root, p):
            cur.execute("select id, path, sha1 from repomap.file where repo_id=%s and lower(path)=lower(%s)",
                        (repo_id, p))
            f = cur.fetchone()
        if not f:
            return "файл не найден в индексе: %s" % path
        cur.execute("select count(*) from repomap.note where repo_id=%s and lower(path)=lower(%s)",
                    (repo_id, p))
        if cur.fetchone()[0] >= MAX_NOTES_PER_PATH:
            return "лимит заметок на файл (%d) исчерпан — удали лишние" % MAX_NOTES_PER_PATH
        cur.execute(
            "insert into repomap.note (repo_id, path, symbol, body, tags, source, author, sha1_at_write)"
            " values (%s,%s,%s,%s,%s,%s,%s,%s) returning id",
            (repo_id, f[1], args.get("symbol"), body, tags,
             args.get("source") or "agent", args.get("author"), f[2]))
        return "заметка #%d сохранена (%s)" % (cur.fetchone()[0], f[1])


TOOLS = {
    "repo_map": {
        "fn": tool_repo_map,
        "desc": ("Карта репозитория: директории со счётчиками, список файлов с ролью и числом символов. "
                 "Начинай с этого инструмента вместо чтения файлов наугад. Индекс обновляется сам: "
                 "неизвестный путь индексируется автоматически, изменения на диске подхватываются."),
        "schema": {
            "type": "object",
            "properties": {
                "repo": {"type": "string", "description": "путь к папке проекта, имя, или \"*\" — сводка по всем проиндексированным"},


                "depth": {"type": "integer", "description": "1 — только директории, 2 — директории + файлы (по умолчанию)"},
                "add": {"type": "string", "description": "частичный проект: подпапка (от корня проекта), которую добавить в индекс; несколько — через запятую. С repo=<путь> нового проекта создаёт частичный проект без полной индексации — для больших папок и сетевых дисков"},
                "name": {"type": "string", "description": "имя нового частичного проекта (с add); по умолчанию — имя папки"},
            },
        },
    },
    "outline": {
        "fn": tool_outline,
        "desc": ("Оглавление файла: символы с диапазонами строк, сигнатурами, док-строками и заметками. "
                 "Для pdf/docx/xlsx/pptx возвращает извлечённый текст (читай частями через offset/limit). "
                 "Читай код через read с offset/limit по найденному диапазону, а не целиком."),
        "schema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "путь файла относительно корня репозитория"},
                "repo": {"type": "string", "description": "путь или имя репозитория; по умолчанию текущая папка"},
                "offset": {"type": "integer", "description": "для документов: с какого символа читать"},
                "limit": {"type": "integer", "description": "для документов: сколько символов отдать (по умолчанию 8000)"},
            },
            "required": ["path"],
        },
    },
    "find_symbol": {
        "fn": tool_find_symbol,
        "desc": ("Поиск символа по имени (функция, класс, метод) по всем или одному репозиторию. "
                 "Возвращает file:start-end для точного чтения."),
        "schema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "имя или часть имени"},
                "kind": {"type": "string", "description": "function/class/method/type/impl"},
                "repo": {"type": "string", "description": "путь или имя репозитория; без него — по проекту по умолчанию (REPOMAP_REPO) или по всем; \"*\" — по всем"},
            },
            "required": ["name"],
        },
    },
    "note_add": {
        "fn": tool_note_add,
        "desc": ("Сохранить заметку о файле или символе: инварианты, подводные камни, связи с другими модулями. "
                 "Переживает переиндексацию и компакцию контекста. Максимум 500 символов. "
                 "Пиши заметку, когда выяснил неочевидное — следующий агент это увидит."),
        "schema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "путь файла"},
                "symbol": {"type": "string", "description": "имя символа, если заметка про него"},
                "body": {"type": "string", "description": "текст заметки, до 500 символов"},
                "tags": {"type": "array", "items": {"type": "string"}, "description": "теги"},
                "repo": {"type": "string", "description": "путь или имя репозитория, если открыто несколько"},
            },
            "required": ["path", "body"],
        },
    },
}


# ---------------------------------------------------------------- MCP

_send_lock = threading.Lock()


def send(obj):
    data = json.dumps(obj, ensure_ascii=False).encode("utf-8")
    with _send_lock:                  # ответы приходят из разных потоков
        sys.stdout.buffer.write(data + b"\n")
        sys.stdout.buffer.flush()


def handle(req):
    method = req.get("method")
    rid = req.get("id")
    params = req.get("params") or {}

    if method == "initialize":
        return {
            "jsonrpc": "2.0", "id": rid,
            "result": {
                "protocolVersion": params.get("protocolVersion") or "2024-11-05",
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "repo-map", "version": "0.1.0"},
            },
        }
    if method in ("notifications/initialized", "initialized"):
        return None
    if method == "ping":
        return {"jsonrpc": "2.0", "id": rid, "result": {}}
    if method == "tools/list":
        return {
            "jsonrpc": "2.0", "id": rid,
            "result": {"tools": [
                {"name": n, "description": t["desc"], "inputSchema": t["schema"]}
                for n, t in TOOLS.items()
            ]},
        }
    if method == "tools/call":
        name = params.get("name")
        args = params.get("arguments") or {}
        tool = TOOLS.get(name)
        if not tool:
            return {"jsonrpc": "2.0", "id": rid,
                    "error": {"code": -32601, "message": "unknown tool: %s" % name}}
        try:
            text = tool["fn"](args)
            is_err = False
        except Exception as e:
            text = "%s: %s" % (type(e).__name__, e)
            is_err = True
            log("tool %s failed: %s\n%s" % (name, e, traceback.format_exc()))
        return {"jsonrpc": "2.0", "id": rid,
                "result": {"content": [{"type": "text", "text": text}], "isError": is_err}}

    if rid is not None:
        return {"jsonrpc": "2.0", "id": rid,
                "error": {"code": -32601, "message": "unknown method: %s" % method}}
    return None


def background_index(root):
    if os.environ.get("REPOMAP_AUTOINDEX", "1") == "0":
        return
    if len(os.path.abspath(root)) <= 3:      # корень диска — не индексируем
        return
    if is_aggregate(root):                   # папка-контейнер проектов
        return
    if is_ignored(root):                     # исключённые пути (REPOMAP_IGNORE)
        return
    if not has_project_marker(root):         # не проект — не навязываемся
        return

    def run():
        try:
            index_repo(root, verbose=True)
        except Exception as e:
            log("autoindex failed: %s" % e)

    threading.Thread(target=run, daemon=True).start()


def serve():
    global BACKGROUND_REFRESH
    BACKGROUND_REFRESH = os.environ.get("REPOMAP_BG_REFRESH", "1") != "0"
    root = os.environ.get("REPOMAP_ROOT") or os.getcwd()
    log("serve: cwd=%s db=%s" % (root, backend_desc()))
    background_index(root)
    inflight = []
    while True:
        raw = sys.stdin.buffer.readline()
        if not raw:
            break
        line = raw.strip()
        if not line:
            continue
        try:
            req = json.loads(line.decode("utf-8"))
        except Exception as e:
            log("bad json: %s" % e)
            continue
        if req.get("method") == "tools/call":
            # каждый вызов — в своём потоке: долгая индексация (сетевой диск)
            # не должна вешать остальные вызовы этого сервера
            t = threading.Thread(target=_handle_and_send, args=(req,), daemon=True)
            t.start()
            inflight.append(t)
            inflight[:] = [x for x in inflight if x.is_alive()]
        else:
            _handle_and_send(req)
    for t in inflight:                # stdin закрыт — дождаться начатых ответов
        t.join(timeout=30)


def _handle_and_send(req):
    try:
        resp = handle(req)
    except Exception as e:
        log("handler crash: %s\n%s" % (e, traceback.format_exc()))
        resp = {"jsonrpc": "2.0", "id": req.get("id"),
                "error": {"code": -32603, "message": str(e)}}
    if resp is not None:
        send(resp)


# ---------------------------------------------------------------- CLI

def _parse_opts(argv):
    """Позиционные аргументы + --flag value."""
    pos, opts = [], {}
    i = 0
    while i < len(argv):
        a = argv[i]
        if a.startswith("--"):
            if i + 1 < len(argv) and not argv[i + 1].startswith("--"):
                opts[a] = argv[i + 1]
                i += 2
            else:
                opts[a] = True
                i += 1
        else:
            pos.append(a)
            i += 1
    return pos, opts


def main():
    argv = sys.argv[1:]
    cmd = argv[0] if argv else "serve"
    rest = argv[1:]

    if cmd == "serve":
        serve()
        return
    if cmd == "scan":
        pos, opts = _parse_opts(rest)
        root = pos[0] if pos else os.getcwd()
        depth = int(opts.get("--depth") or 2)
        projects = find_projects(root, depth)
        print("найдено %d %s в %s" % (len(projects),
                                      _plural(len(projects), "проект", "проекта", "проектов"), root))
        if opts.get("--dry"):
            for p in projects:
                print("  " + p)
            return
        total_f = total_s = 0
        for p in projects:
            try:
                res = index_repo(p, verbose=False)
            except Exception as e:
                print("  %-30s ОШИБКА: %s" % (os.path.basename(p), e))
                continue
            with conn().cursor() as cur:
                cur.execute(
                    "select (select count(*) from repomap.file f where f.repo_id = r.id),"
                    " (select count(*) from repomap.symbol s join repomap.file f on f.id = s.file_id"
                    "   where f.repo_id = r.id) from repomap.repo r where r.id ="
                    " (select id from repomap.repo where root = %s)",
                    (norm_root(p),))
                nf, ns = cur.fetchone()
            total_f += nf
            total_s += ns
            print("  %-24s %5d файлов %6d символов  %.1f c"
                  % (res["repo"], nf, ns, res["seconds"]))
        dead = purge_missing(root)
        for name, path_ in dead:
            print("  ! удалён (папки нет): %s" % path_)
        print("итого: %d файлов, %d символов" % (total_f, total_s))
        return
    if cmd == "index":
        # index [ROOT] [--force] [--name NAME] [--part a/b,c/d]
        pos, opts = _parse_opts(rest)
        if isinstance(opts.get("--force"), str):      # "--force ROOT": флаг без значения
            pos.insert(0, opts["--force"])
            opts["--force"] = True
        root = pos[0] if pos else os.getcwd()
        parts = opts.get("--part")
        parts = [x for x in re.split(r"[,;]", parts) if x.strip()] if isinstance(parts, str) else None
        name = opts.get("--name") if isinstance(opts.get("--name"), str) else None
        print(json.dumps(index_repo(root, force=bool(opts.get("--force")), name=name,
                                    add_parts=parts), ensure_ascii=False, indent=2))
        return
    if cmd == "note":
        # note <path> <body> [--repo PATH] [--symbol NAME] [--tags a,b]
        pos, opts = _parse_opts(rest)
        if len(pos) < 2:
            print("usage: repomap.py note <path> \"<текст>\" [--repo PATH] [--symbol NAME] [--tags a,b]")
            return
        args = {"path": pos[0], "body": pos[1]}
        if "--repo" in opts:
            args["repo"] = opts["--repo"]
        if "--symbol" in opts:
            args["symbol"] = opts["--symbol"]
        if "--tags" in opts:
            args["tags"] = opts["--tags"]
        args["source"] = "human"
        print(tool_note_add(args))
        return
    if cmd == "notes":
        pos, opts = _parse_opts(rest)
        c = conn()
        ensure_schema(c)
        spec = opts.get("--repo") or (pos[0] if pos else None)
        r = resolve_repo(c, spec)
        if not r:
            print("репозиторий не найден")
            return
        with c.cursor() as cur:
            cur.execute("select path, symbol, body, tags, source, created_at"
                        " from repomap.note where repo_id = %s order by path, created_at", (r[0],))
            rows = cur.fetchall()
        if not rows:
            print("заметок нет")
            return
        for path, sym, body, tags, src, created in rows:
            tag_s = (" #" + " #".join(tags)) if tags else ""
            print("%s%s  [%s, %s]%s\n    %s" % (path, (" " + sym) if sym else "", src,
                                                created.astimezone().strftime("%d.%m %H:%M"), tag_s, body))
        return
    if cmd == "map":
        pos, opts = _parse_opts(rest)
        spec = pos[0] if pos else opts.get("--repo")
        depth = int(opts.get("--depth") or 2)
        print(tool_repo_map({"repo": spec, "depth": depth}))
        return
    if cmd == "prune":
        pos, opts = _parse_opts(rest)
        prefix = pos[0] if pos else None
        dead = purge_missing(prefix)
        if not dead:
            print("мёртвых репозиториев нет")
        for name, root in dead:
            print("удалён: %-24s %s" % (name, root))
        return
    if cmd == "forget":
        pos, opts = _parse_opts(rest)
        spec = pos[0] if pos else opts.get("--repo")
        if not spec:
            print("usage: repomap.py forget <путь|имя>")
            return
        c = conn()
        ensure_schema(c)
        with c.cursor() as cur:
            cur.execute("delete from repomap.repo where root = %s or lower(name) = lower(%s)"
                        " returning name, root", (norm_root(spec), spec))
            rows = cur.fetchall()
            if not rows:          # может быть папкой с несколькими проектами
                cur.execute("delete from repomap.repo where root like %s returning name, root",
                            (norm_root(spec) + "/%",))
                rows = cur.fetchall()
        if not rows:
            print("не найдено в индексе: %s" % spec)
        for name, root in rows:
            print("удалено: %s (%s)" % (name, root))
        return
    if cmd == "stats":
        c = conn()
        ensure_schema(c)
        with c.cursor() as cur:
            cur.execute("select r.name, count(distinct f.id), count(s.id)"
                        " from repomap.repo r left join repomap.file f on f.repo_id=r.id"
                        " left join repomap.symbol s on s.file_id=f.id group by r.id, r.name order by r.name")
            for row in cur.fetchall():
                print("%-30s %5d файлов %6d символов" % row)
        return
    if cmd == "parse":
        if not rest:
            print("usage: repomap.py parse FILE")
            return
        fp = rest[0]
        lang = LANG_BY_EXT.get(os.path.splitext(fp)[1].lower())
        text = read_text(fp)
        syms = extract(fp, lang, text)
        print("lang=%s role=%s symbols=%d" % (lang, guess_role(text, fp, lang), len(syms)))
        for s in syms:
            print("  L%-5d %-9s %-30s parent=%s  %s"
                  % (s["start_l"], s["kind"], s["name"], s["parent"], (s["doc"] or "")[:60]))
        return
    print(__doc__)


if __name__ == "__main__":
    main()
