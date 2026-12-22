-- repo-map: схема SQLite (файл подключается как ATTACH DATABASE ... AS repomap).
-- Диалект: типы timestamp/json разбираются конвертерами Python-модуля sqlite3.

create table if not exists repomap.repo (
    id          integer primary key autoincrement,
    root        text not null unique,
    name        text not null,
    indexed_at  timestamp,
    created_at  timestamp not null default (strftime('%Y-%m-%dT%H:%M:%f+00:00', 'now')),
    parts       json
);

create table if not exists repomap.file (
    id       integer primary key autoincrement,
    repo_id  integer not null references repo(id) on delete cascade,
    path     text not null,
    lang     text,
    size_b   integer,
    mtime    timestamp,
    sha1     text,
    n_lines  integer,
    role     text,
    unique (repo_id, path)
);
create index if not exists repomap.file_repo_idx on file (repo_id, path);

create table if not exists repomap.symbol (
    id         integer primary key autoincrement,
    file_id    integer not null references file(id) on delete cascade,
    name       text not null,
    kind       text not null,
    parent     text,
    start_l    integer not null,
    end_l      integer,
    signature  text,
    doc        text,
    is_public  boolean
);
create index if not exists repomap.symbol_file_idx on symbol (file_id);
create index if not exists repomap.symbol_name_idx on symbol (name);

create table if not exists repomap.note (
    id            integer primary key autoincrement,
    repo_id       integer not null references repo(id) on delete cascade,
    path          text not null,
    symbol        text,
    body          text not null,
    tags          json,
    source        text not null default 'agent',
    author        text,
    sha1_at_write text,
    created_at    timestamp not null default (strftime('%Y-%m-%dT%H:%M:%f+00:00', 'now')),
    updated_at    timestamp
);
create index if not exists repomap.note_path_idx on note (repo_id, path);

create table if not exists repomap.doc (
    file_id integer primary key references file(id) on delete cascade,
    text    text not null,
    pages   integer,
    chars   integer
);
