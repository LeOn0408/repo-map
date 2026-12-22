-- repo-map: индекс репозитория для MCP-сервера
-- Идемпотентно: можно выполнять повторно.

create schema if not exists repomap;

-- Проект (корень репозитория)
create table if not exists repomap.repo (
    id          serial primary key,
    root        text not null unique,          -- абсолютный путь, posix-слэши, lowercase
    name        text not null,                 -- короткое имя для вывода
    indexed_at  timestamptz,
    created_at  timestamptz not null default now()
);

-- Частичный проект: индексируются только эти подпапки (относительно root).
-- null = вся папка целиком (обычный режим).
alter table repomap.repo add column if not exists parts text[];

-- Файл (derived: пересоздаётся сканером)
create table if not exists repomap.file (
    id       bigserial primary key,
    repo_id  int  not null references repomap.repo(id) on delete cascade,
    path     text not null,                    -- относительный, posix-слэши, оригинальный регистр
    lang     text,
    size_b   int,
    mtime    timestamptz,
    sha1     text,
    n_lines  int,
    role     text,                             -- одна строка: о чём файл
    unique (repo_id, path)
);
create index if not exists file_repo_idx on repomap.file (repo_id, path);

-- Символ (derived)
create table if not exists repomap.symbol (
    id         bigserial primary key,
    file_id    bigint not null references repomap.file(id) on delete cascade,
    name       text not null,
    kind       text not null,                  -- function/class/method/struct/interface/enum/type
    parent     text,
    start_l    int  not null,
    end_l      int,
    signature  text,
    doc        text,
    is_public  boolean
);
create index if not exists symbol_file_idx on repomap.symbol (file_id);
create index if not exists symbol_name_idx on repomap.symbol (lower(name) text_pattern_ops);

-- Заметка (curated: пишет агент или человек, переживает переиндексацию)
create table if not exists repomap.note (
    id            bigserial primary key,
    repo_id       int  not null references repomap.repo(id) on delete cascade,
    path          text not null,               -- по пути, не по file_id
    symbol        text,                        -- null = заметка о файле целиком
    body          text not null,
    tags          text[],
    source        text not null default 'agent',   -- agent | human
    author        text,
    sha1_at_write text,                        -- хеш файла в момент записи
    created_at    timestamptz not null default now(),
    updated_at    timestamptz
);
create index if not exists note_path_idx on repomap.note (repo_id, lower(path));

-- Текст документов (pdf/docx/xlsx/pptx), извлекается при индексации
create table if not exists repomap.doc (
    file_id bigint primary key references repomap.file(id) on delete cascade,
    text    text not null,
    pages   int,
    chars   int
);
