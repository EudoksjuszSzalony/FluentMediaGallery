using Microsoft.Data.Sqlite;

namespace FluentMediaGallery.Core;

public sealed class LibraryDatabase
{
    public string DatabasePath { get; }

    public LibraryDatabase(string? databasePath = null)
    {
        DatabasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluentMediaGallery", "library.sqlite");
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                root TEXT NOT NULL COLLATE NOCASE UNIQUE,
                is_online INTEGER NOT NULL DEFAULT 0,
                last_scan_utc TEXT,
                last_error TEXT
            );
            CREATE TABLE IF NOT EXISTS nas_cursors (
                source_id INTEGER PRIMARY KEY REFERENCES sources(id),
                mapping TEXT NOT NULL, stream TEXT NOT NULL, sequence INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS view_preferences (
                view_key TEXT PRIMARY KEY COLLATE NOCASE,
                sort_key TEXT NOT NULL DEFAULT 'modified-desc',
                layout_key TEXT NOT NULL DEFAULT 'square'
            );
            CREATE TABLE IF NOT EXISTS shortcuts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL REFERENCES sources(id),
                folder_path TEXT NOT NULL COLLATE NOCASE UNIQUE
            );
            CREATE INDEX IF NOT EXISTS ix_shortcuts_source ON shortcuts(source_id);
            CREATE TABLE IF NOT EXISTS media (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL REFERENCES sources(id),
                path TEXT NOT NULL COLLATE NOCASE UNIQUE,
                file_name TEXT NOT NULL,
                kind INTEGER NOT NULL,
                size INTEGER NOT NULL,
                modified_ticks INTEGER NOT NULL,
                created_ticks INTEGER NOT NULL DEFAULT 0,
                pixel_width INTEGER NOT NULL DEFAULT 0,
                pixel_height INTEGER NOT NULL DEFAULT 0,
                seen_generation INTEGER NOT NULL DEFAULT 0,
                missing INTEGER NOT NULL DEFAULT 0,
                rating_raw INTEGER,
                rating_checked INTEGER NOT NULL DEFAULT 0,
                favorite_override INTEGER,
                favorite_write_pending INTEGER NOT NULL DEFAULT 0,
                favorite_write_error TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_media_browse
                ON media(missing, modified_ticks DESC, id DESC);
            CREATE INDEX IF NOT EXISTS ix_media_source
                ON media(source_id, seen_generation);
            CREATE INDEX IF NOT EXISTS ix_media_source_browse
                ON media(source_id, missing, modified_ticks DESC, id DESC);
            CREATE INDEX IF NOT EXISTS ix_media_rating_pending
                ON media(rating_checked, missing, id);
            """;
        await cmd.ExecuteNonQueryAsync(ct);

        // Additive migration for databases created before file-metadata write support.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(media);";
            await using var reader = await info.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) columns.Add(reader.GetString(1));
        }
        if (!columns.Contains("favorite_write_pending"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE media ADD COLUMN favorite_write_pending INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct);
        }
        if (!columns.Contains("favorite_write_error"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE media ADD COLUMN favorite_write_error TEXT;";
            await alter.ExecuteNonQueryAsync(ct);
        }
        if (!columns.Contains("created_ticks"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE media ADD COLUMN created_ticks INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct);
        }
        if (!columns.Contains("pixel_width"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE media ADD COLUMN pixel_width INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct);
        }
        if (!columns.Contains("pixel_height"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE media ADD COLUMN pixel_height INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(ct);
        }
        using (var index = connection.CreateCommand())
        {
            index.CommandText = "CREATE INDEX IF NOT EXISTS ix_media_created ON media(missing, created_ticks DESC, id DESC);";
            await index.ExecuteNonQueryAsync(ct);
        }
        // Geometry from the previous GDI header reader ignored EXIF
        // orientation. Invalidate only derived photo dimensions once.
        using (var version = connection.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(await version.ExecuteScalarAsync(ct)) < 1)
            {
                await using var tx = await connection.BeginTransactionAsync(ct);
                using var migrate = connection.CreateCommand();
                migrate.Transaction = (SqliteTransaction)tx;
                migrate.CommandText = """
                    UPDATE media SET pixel_width=0,pixel_height=0
                    WHERE kind=1 AND (pixel_width<>0 OR pixel_height<>0);
                    PRAGMA user_version=1;
                    """;
                await migrate.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        // Hide previously indexed TS fragments without touching source files or
        // deleting their SQLite metadata. Works even with the NAS offline.
        using (var version = connection.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(await version.ExecuteScalarAsync(ct)) < 2)
            {
                await using var tx = await connection.BeginTransactionAsync(ct);
                using var migrate = connection.CreateCommand();
                migrate.Transaction = (SqliteTransaction)tx;
                migrate.CommandText = """
                    UPDATE media SET missing=1
                    WHERE missing=0 AND substr(path,-3) COLLATE NOCASE = '.ts';
                    PRAGMA user_version=2;
                    """;
                await migrate.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
    }


    private static string NormalizeFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Folder path cannot be empty.", nameof(path));
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        // A bare drive letter means its root, not the process drive-relative cwd.
        if (OperatingSystem.IsWindows() && expanded.Length == 2 &&
            char.IsAsciiLetter(expanded[0]) && expanded[1] == ':') expanded += "\\";
        if (!Path.IsPathFullyQualified(expanded))
            throw new ArgumentException("Folder must be an absolute path.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
    }

    private static bool IsSameOrDescendant(string path, string root)
    {
        return path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>
    /// If folder is nested under an existing root, register a shortcut, NOT a second
    /// index source. A new ancestor consolidates its old roots as shortcuts atomically.
    /// Does not touch the source filesystem or scan anything.
    /// </summary>
    public async Task<MediaLocation> RegisterLocationAsync(string folderPath,
        CancellationToken ct = default)
    {
        var folder = NormalizeFolder(folderPath);
        var sources = await ListSourcesAsync(ct);
        foreach (var source in sources)
        {
            if (folder.Equals(source.Root, StringComparison.OrdinalIgnoreCase))
                return new MediaLocation(source.Id, folder, false, false);
            if (!IsSameOrDescendant(folder, source.Root)) continue;

            await using var connection = await OpenAsync(ct);
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO shortcuts(source_id,folder_path) VALUES($source,$folder)
                ON CONFLICT(folder_path) DO NOTHING;
                """;
            insert.Parameters.AddWithValue("$source", source.Id);
            insert.Parameters.AddWithValue("$folder", folder);
            var created = await insert.ExecuteNonQueryAsync(ct) != 0;
            return new MediaLocation(source.Id, folder, true, created);
        }

        var nested = sources.Where(s => IsSameOrDescendant(s.Root, folder)).ToArray();
        if (nested.Length == 0)
        {
            var added = await AddSourceAsync(folder, ct);
            return new MediaLocation(added.Id, folder, false, true);
        }

        // Expanding a source (e.g. D:\\Photos -> D:\\) must not duplicate
        // media or lose rating/favorite state. All moves are one transaction.
        await using var mergeConnection = await OpenAsync(ct);
        await using var transaction = await mergeConnection.BeginTransactionAsync(ct);
        using var merge = mergeConnection.CreateCommand();
        merge.Transaction = (SqliteTransaction)transaction;
        merge.CommandText = "INSERT INTO sources(root) VALUES($root);";
        merge.Parameters.AddWithValue("$root", folder);
        await merge.ExecuteNonQueryAsync(ct);
        merge.CommandText = "SELECT last_insert_rowid();";
        var rootId = Convert.ToInt64(await merge.ExecuteScalarAsync(ct));
        merge.Parameters.Clear();
        merge.Parameters.AddWithValue("$new", rootId);
        var oldId = merge.Parameters.Add("$old", SqliteType.Integer);
        var oldPath = merge.Parameters.Add("$path", SqliteType.Text);
        var oldKey = merge.Parameters.Add("$oldKey", SqliteType.Text);
        var newKey = merge.Parameters.Add("$newKey", SqliteType.Text);
        foreach (var old in nested)
        {
            ct.ThrowIfCancellationRequested();
            oldId.Value = old.Id;
            oldPath.Value = old.Root;
            oldKey.Value = "source:" + old.Id;
            newKey.Value = "folder:" + old.Root.ToUpperInvariant();
            merge.CommandText = """
                UPDATE media SET source_id=$new WHERE source_id=$old;
                UPDATE shortcuts SET source_id=$new WHERE source_id=$old;
                INSERT INTO shortcuts(source_id,folder_path) VALUES($new,$path)
                    ON CONFLICT(folder_path) DO UPDATE SET source_id=excluded.source_id;
                INSERT OR IGNORE INTO view_preferences(view_key,sort_key,layout_key)
                    SELECT $newKey,sort_key,layout_key FROM view_preferences WHERE view_key=$oldKey;
                DELETE FROM sources WHERE id=$old;
                """;
            await merge.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new MediaLocation(rootId, folder, false, true);
    }

    public async Task<IReadOnlyList<MediaLocation>> ListShortcutsAsync(CancellationToken ct = default)
    {
        var items = new List<MediaLocation>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT source_id,folder_path FROM shortcuts ORDER BY folder_path COLLATE NOCASE;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new MediaLocation(reader.GetInt64(0), reader.GetString(1), true, false));
        return items;
    }

    /// <summary>Pin a registered root or descendant without creating a second index.</summary>
    public async Task<bool> PinShortcutAsync(long sourceId, string folderPath,
        CancellationToken ct = default)
    {
        var folder = NormalizeFolder(folderPath);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = "SELECT root FROM sources WHERE id=$source;";
        cmd.Parameters.AddWithValue("$source", sourceId);
        if (await cmd.ExecuteScalarAsync(ct) is not string root || !IsSameOrDescendant(folder, root))
            throw new InvalidOperationException("Folder does not belong to the registered source.");
        cmd.CommandText = """
            INSERT INTO shortcuts(source_id,folder_path) VALUES($source,$folder)
            ON CONFLICT(folder_path) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$folder", folder);
        var added = await cmd.ExecuteNonQueryAsync(ct) != 0;
        await transaction.CommitAsync(ct);
        return added;
    }

    /// <summary>Only removes the navigation shortcut. No media or preferences are changed.</summary>
    public async Task<bool> RemoveShortcutAsync(long sourceId, string folderPath,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM shortcuts WHERE source_id=$source AND folder_path=$folder;";
        cmd.Parameters.AddWithValue("$source", sourceId);
        cmd.Parameters.AddWithValue("$folder", NormalizeFolder(folderPath));
        return await cmd.ExecuteNonQueryAsync(ct) != 0;
    }

    /// <summary>Explicitly unregister a source and its local catalogue; never touches media on disk.</summary>
    public async Task<bool> RemoveSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT 1 FROM sources WHERE id=$source;";
        exists.Parameters.AddWithValue("$source", sourceId);
        if (await exists.ExecuteScalarAsync(ct) is null) return false;

        // A consistent SQLite snapshot includes committed WAL data. Fail closed
        // if the backup cannot be created before deleting local-only ratings.
        var backupFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!,
            "Backups", "RemovedLocations");
        Directory.CreateDirectory(backupFolder);
        var backupPath = Path.Combine(backupFolder,
            $"BeforeRemove_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{sourceId}_{Guid.NewGuid():N}.sqlite");
        await using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            await backup.OpenAsync(ct);
            connection.BackupDatabase(backup);
        }
        ct.ThrowIfCancellationRequested();

        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.Parameters.AddWithValue("$source", sourceId);
        cmd.CommandText = """
            DELETE FROM nas_cursors WHERE source_id=$source;
            DELETE FROM shortcuts WHERE source_id=$source;
            DELETE FROM media WHERE source_id=$source;
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.CommandText = "DELETE FROM sources WHERE id=$source;";
        var removed = await cmd.ExecuteNonQueryAsync(ct) != 0;
        await transaction.CommitAsync(ct);
        return removed;
    }

    /// <summary>
    /// Lists immediate children having at least one indexed media item; makes no filesystem calls
    /// and remains useful when the selected NAS is temporarily offline.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetIndexedChildFoldersAsync(long sourceId,
        string parentPath, CancellationToken ct = default)
    {
        var parent = NormalizeFolder(parentPath);
        var prefix = parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var children = new List<string>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT substr(path, 1,
                length($prefix) + instr(substr(path, length($prefix)+1), '\') - 1) AS child
            FROM media
            WHERE source_id=$source AND missing=0
              AND path LIKE $like ESCAPE '\'
              AND instr(substr(path, length($prefix)+1), '\') > 0
            ORDER BY child COLLATE NOCASE LIMIT 1000;
            """;
        cmd.Parameters.AddWithValue("$source", sourceId);
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.Parameters.AddWithValue("$like", EscapeLike(prefix) + "%");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) children.Add(reader.GetString(0));
        return children;
    }

    public async Task<LibrarySource> AddSourceAsync(string sourcePath, CancellationToken ct = default)
    {
        var root = NormalizeFolder(sourcePath);
        await using var connection = await OpenAsync(ct);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO sources(root) VALUES($root) ON CONFLICT(root) DO NOTHING;";
            command.Parameters.AddWithValue("$root", root);
            await command.ExecuteNonQueryAsync(ct);
        }
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id,root,is_online,last_scan_utc,last_error FROM sources WHERE root=$root;";
        query.Parameters.AddWithValue("$root", root);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Source registration failed.");
        return ReadSource(reader);
    }

    public async Task<IReadOnlyList<LibrarySource>> ListSourcesAsync(CancellationToken ct = default)
    {
        var result = new List<LibrarySource>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id,root,is_online,last_scan_utc,last_error FROM sources ORDER BY id;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(ReadSource(reader));
        return result;
    }

    private static LibrarySource ReadSource(SqliteDataReader row) => new(
        row.GetInt64(0), row.GetString(1), row.GetInt64(2) != 0,
        row.IsDBNull(3) ? null : row.GetString(3),
        row.IsDBNull(4) ? null : row.GetString(4));

    public async Task SetSourceStateAsync(long sourceId, bool online, string? error, bool completed, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE sources SET is_online=$online, last_error=$error,
            last_scan_utc=CASE WHEN $completed=1 THEN $utc ELSE last_scan_utc END WHERE id=$id;
            """;
        cmd.Parameters.AddWithValue("$online", online ? 1 : 0);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completed", completed ? 1 : 0);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", sourceId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearNasCursorAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText="DELETE FROM nas_cursors WHERE source_id=$id";
        cmd.Parameters.AddWithValue("$id",sourceId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<NasCursor?> GetNasCursorAsync(long sourceId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT mapping,stream,sequence FROM nas_cursors WHERE source_id=$id";
        cmd.Parameters.AddWithValue("$id", sourceId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new NasCursor(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null;
    }

    // Metadata and cursor share a transaction; failure/cancellation never advances the cursor.
    // Mark missing, never delete rows or favorite overrides; preserve known creation time.
    public async Task<(int Changed, int Missing)> ApplyNasBatchAsync(long sourceId, NasCursor cursor,
        IReadOnlyCollection<MediaFile> files, IReadOnlyCollection<string> missingPaths, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        using var up = connection.CreateCommand();
        up.Transaction = (SqliteTransaction)tx;
        up.CommandText = """
            INSERT INTO media(source_id,path,file_name,kind,size,modified_ticks,created_ticks,missing)
            VALUES($source,$path,$name,$kind,$size,$ticks,$ticks,0)
            ON CONFLICT(path) DO UPDATE SET file_name=excluded.file_name,kind=excluded.kind,
                rating_raw=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks THEN media.rating_raw ELSE NULL END,
                rating_checked=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks THEN media.rating_checked ELSE 0 END,
                pixel_width=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks THEN media.pixel_width ELSE 0 END,
                pixel_height=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks THEN media.pixel_height ELSE 0 END,
                size=excluded.size,modified_ticks=excluded.modified_ticks,missing=0
            WHERE media.source_id=excluded.source_id AND (media.missing<>0 OR media.size<>excluded.size OR
                media.modified_ticks<>excluded.modified_ticks OR media.kind<>excluded.kind OR media.file_name<>excluded.file_name)
            """;
        up.Parameters.AddWithValue("$source", sourceId);
        foreach (var key in new[] {"$path","$name"}) up.Parameters.Add(key, SqliteType.Text);
        foreach (var key in new[] {"$kind","$size","$ticks"}) up.Parameters.Add(key, SqliteType.Integer);
        up.Prepare();
        int changed=0, missing=0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            up.Parameters["$path"].Value=file.FullPath; up.Parameters["$name"].Value=file.Name;
            up.Parameters["$kind"].Value=(int)file.Kind; up.Parameters["$size"].Value=file.Size;
            up.Parameters["$ticks"].Value=file.LastWriteUtcTicks;
            changed += await up.ExecuteNonQueryAsync(ct);
        }
        using var del = connection.CreateCommand();
        del.Transaction = (SqliteTransaction)tx;
        del.CommandText = "UPDATE media SET missing=1 WHERE source_id=$id AND path=$path AND missing=0";
        del.Parameters.AddWithValue("$id", sourceId);
        del.Parameters.Add("$path", SqliteType.Text);
        del.Prepare();
        foreach (var path in missingPaths)
        {
            ct.ThrowIfCancellationRequested();
            del.Parameters["$path"].Value=path;
            missing+=await del.ExecuteNonQueryAsync(ct);
        }
        using var save = connection.CreateCommand();
        save.Transaction=(SqliteTransaction)tx;
        save.CommandText="INSERT INTO nas_cursors(source_id,mapping,stream,sequence) VALUES($id,$mapping,$stream,$seq) ON CONFLICT(source_id) DO UPDATE SET mapping=excluded.mapping,stream=excluded.stream,sequence=excluded.sequence";
        save.Parameters.AddWithValue("$id",sourceId);
        save.Parameters.AddWithValue("$mapping",cursor.Mapping);
        save.Parameters.AddWithValue("$stream",cursor.Stream);
        save.Parameters.AddWithValue("$seq",cursor.Sequence);
        await save.ExecuteNonQueryAsync(ct);
        ct.ThrowIfCancellationRequested();
        await tx.CommitAsync(ct);
        return (changed,missing);
    }

    public async Task<int> UpsertBatchAsync(long sourceId, long generation, IReadOnlyList<MediaFile> files, CancellationToken ct = default, bool changedOnly = false)
    {
        if (files.Count == 0) return 0;
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            INSERT INTO media(source_id,path,file_name,kind,size,modified_ticks,created_ticks,seen_generation,missing)
            VALUES($source,$path,$name,$kind,$size,$ticks,$created,$gen,0)
            ON CONFLICT(path) DO UPDATE SET
                source_id=excluded.source_id,
                file_name=excluded.file_name,
                kind=excluded.kind,
                rating_raw=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks
                    THEN media.rating_raw ELSE NULL END,
                rating_checked=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks
                    THEN media.rating_checked ELSE 0 END,
                size=excluded.size,
                modified_ticks=excluded.modified_ticks,
                created_ticks=excluded.created_ticks,
                pixel_width=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks
                    THEN media.pixel_width ELSE 0 END,
                pixel_height=CASE WHEN media.size=excluded.size AND media.modified_ticks=excluded.modified_ticks
                    THEN media.pixel_height ELSE 0 END,
                seen_generation=excluded.seen_generation,
                missing=0
            """ + (changedOnly ? """
                 WHERE media.source_id<>excluded.source_id OR media.missing<>0
                    OR media.file_name<>excluded.file_name OR media.kind<>excluded.kind
                    OR media.size<>excluded.size OR media.modified_ticks<>excluded.modified_ticks
                    OR media.created_ticks<>excluded.created_ticks
                """ : "") + ";";
        var source = cmd.Parameters.Add("$source", SqliteType.Integer);
        var path = cmd.Parameters.Add("$path", SqliteType.Text);
        var name = cmd.Parameters.Add("$name", SqliteType.Text);
        var kind = cmd.Parameters.Add("$kind", SqliteType.Integer);
        var size = cmd.Parameters.Add("$size", SqliteType.Integer);
        var ticks = cmd.Parameters.Add("$ticks", SqliteType.Integer);
        var created = cmd.Parameters.Add("$created", SqliteType.Integer);
        var gen = cmd.Parameters.Add("$gen", SqliteType.Integer);
        cmd.Prepare();
        var changed = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (MediaFormats.IsDownloadFragment(file.FullPath)) continue;
            source.Value = sourceId;
            path.Value = file.FullPath;
            name.Value = file.Name;
            kind.Value = (int)file.Kind;
            size.Value = file.Size;
            ticks.Value = file.LastWriteUtcTicks;
            created.Value = file.CreatedUtcTicks;
            gen.Value = generation;
            changed += await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return changed;
    }

    /// <summary>One read transaction for a source, rather than a lookup per SMB file.</summary>
    public async Task<Dictionary<string, ScanSnapshotEntry>> GetActiveScanSnapshotAsync(long sourceId, CancellationToken ct = default)
    {
        var result = new Dictionary<string, ScanSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT path,id,kind,size,modified_ticks,created_ticks,file_name FROM media WHERE source_id=$source AND missing=0;";
        cmd.Parameters.AddWithValue("$source", sourceId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            result[reader.GetString(0)] = new ScanSnapshotEntry(reader.GetInt64(1), (MediaKind)reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6));
        }
        return result;
    }

    // Only the IDs in the initial active snapshot that a complete scan never saw.
    // Atomic reconciliation; a canceled transaction never commits missing flags.
    public async Task<int> MarkMissingIdsAsync(long sourceId, IEnumerable<long> ids, CancellationToken ct = default)
    {
        var missing = ids.ToArray();
        if (missing.Length == 0) return 0;
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var changed = 0;
        foreach (var chunk in missing.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqliteTransaction)transaction;
            cmd.Parameters.AddWithValue("$source", sourceId);
            var parameters = chunk.Select((id, i) => "$id" + i).ToArray();
            for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue(parameters[i], chunk[i]);
            cmd.CommandText = "UPDATE media SET missing=1 WHERE source_id=$source AND missing=0 AND id IN (" +
                string.Join(",", parameters) + ");";
            changed += await cmd.ExecuteNonQueryAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct);
        return changed;
    }

    // ONLY invoke after a fully successful traversal; never after cancellation, offline, or permission errors.
    public async Task MarkUnseenAsMissingAsync(long sourceId, long generation, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE media SET missing=1 WHERE source_id=$source AND seen_generation<>$gen;";
        cmd.Parameters.AddWithValue("$source", sourceId);
        cmd.Parameters.AddWithValue("$gen", generation);
        await cmd.ExecuteNonQueryAsync(ct);
    }


    /// <summary>
    /// Persist cached photo dimensions in a single transaction. The WHERE guard
    /// prevents stale asynchronous probes from overwriting a newer index scan.
    /// No source media or Windows rating metadata is written.
    /// </summary>
    public async Task<int> CacheImageDimensionsAsync(
        IReadOnlyList<MediaDimension> measurements, CancellationToken ct = default)
    {
        if (measurements.Count == 0) return 0;
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            UPDATE media SET pixel_width=$width, pixel_height=$height
            WHERE id=$id AND modified_ticks=$modified AND size=$size
              AND (pixel_width=0 OR pixel_height=0) AND missing=0;
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        var modified = cmd.Parameters.Add("$modified", SqliteType.Integer);
        var size = cmd.Parameters.Add("$size", SqliteType.Integer);
        var width = cmd.Parameters.Add("$width", SqliteType.Integer);
        var height = cmd.Parameters.Add("$height", SqliteType.Integer);
        cmd.Prepare();
        var updated = 0;
        foreach (var d in measurements)
        {
            ct.ThrowIfCancellationRequested();
            if (d.Width <= 0 || d.Height <= 0 || d.Width > 100000 || d.Height > 100000)
                continue;
            id.Value = d.Id;
            modified.Value = d.ModifiedUtcTicks;
            size.Value = d.Size;
            width.Value = d.Width;
            height.Value = d.Height;
            updated += await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updated;
    }

    private static string ResolveOrderBy(string? sortKey) => sortKey switch
    {
        "modified-asc" => "modified_ticks ASC, id ASC",
        "created-desc" => "CASE WHEN created_ticks=0 THEN modified_ticks ELSE created_ticks END DESC, id DESC",
        "created-asc" => "CASE WHEN created_ticks=0 THEN modified_ticks ELSE created_ticks END ASC, id ASC",
        "name-asc" => "file_name COLLATE NOCASE ASC, id ASC",
        "name-desc" => "file_name COLLATE NOCASE DESC, id DESC",
        "rating-desc" => "COALESCE(rating_raw,0) DESC, modified_ticks DESC, id DESC",
        "rating-asc" => "COALESCE(rating_raw,0) ASC, modified_ticks DESC, id DESC",
        "favorites-desc" => "COALESCE(favorite_override,CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END) DESC, modified_ticks DESC, id DESC",
        "favorites-asc" => "COALESCE(favorite_override,CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END) ASC, modified_ticks DESC, id DESC",
        _ => "modified_ticks DESC, id DESC"
    };

    public async Task<(string SortKey, string LayoutKey)> GetViewPreferenceAsync(
        string viewKey, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT sort_key,layout_key FROM view_preferences WHERE view_key=$key;";
        cmd.Parameters.AddWithValue("$key", viewKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct)) return (reader.GetString(0), reader.GetString(1));
        return ("modified-desc", "square");
    }

    public async Task SetViewPreferenceAsync(string viewKey, string sortKey,
        string layoutKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(viewKey)) throw new ArgumentException("View key required.", nameof(viewKey));
        // Only store known allow-listed settings; no user input is ever interpolated into SQL.
        if (sortKey != "modified-desc" && ResolveOrderBy(sortKey) == ResolveOrderBy(null))
            throw new ArgumentOutOfRangeException(nameof(sortKey));
        if (layoutKey is not ("square" or "river"))
            throw new ArgumentOutOfRangeException(nameof(layoutKey));
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO view_preferences(view_key,sort_key,layout_key)
            VALUES($key,$sort,$layout)
            ON CONFLICT(view_key) DO UPDATE SET sort_key=excluded.sort_key,layout_key=excluded.layout_key;
            """;
        cmd.Parameters.AddWithValue("$key", viewKey);
        cmd.Parameters.AddWithValue("$sort", sortKey);
        cmd.Parameters.AddWithValue("$layout", layoutKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<MediaEntry>> GetPageAsync(int offset, int limit,
        bool favoritesOnly = false, string? search = null, CancellationToken ct = default,
        long? sourceId = null, string? folderPath = null, string? sortKey = null)
    {
        if (offset < 0 || limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        var result = new List<MediaEntry>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_id, path, file_name, kind, size, modified_ticks, rating_raw,
                favorite_override,
                COALESCE(favorite_override, CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END) AS fav,
                created_ticks, pixel_width, pixel_height
            FROM media WHERE missing=0
                AND ($source=0 OR source_id=$source)
                AND ($folder='' OR path LIKE $folder ESCAPE '\')
                AND ($favorites=0 OR COALESCE(favorite_override,
                    CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END)=1)
                AND ($search='' OR file_name LIKE $search ESCAPE '\')
            ORDER BY SORT_EXPRESSION LIMIT $limit OFFSET $offset;
            """.Replace("SORT_EXPRESSION", ResolveOrderBy(sortKey), StringComparison.Ordinal);
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$folder", folderPath is null ? "" :
            EscapeLike(NormalizeFolder(folderPath).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar) + "%");
        cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? "" :
            "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new MediaEntry(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), (MediaKind)reader.GetInt32(4),
                reader.GetInt64(5), reader.GetInt64(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8) != 0,
                reader.GetInt64(9) != 0,
                reader.GetInt64(10), reader.GetInt32(11), reader.GetInt32(12)));
        }
        return result;
    }

    // Find a clicked media item after a concurrent import changed the sort order.
    // Used only when its cached absolute offset no longer points at that ID.
    public async Task<long?> GetOffsetForMediaIdAsync(long mediaId,
        bool favoritesOnly = false, string? search = null, long? sourceId = null,
        string? folderPath = null, string? sortKey = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            WITH ordered AS (
                SELECT id, ROW_NUMBER() OVER (ORDER BY SORT_EXPRESSION) - 1 AS position
                FROM media WHERE missing=0
                    AND ($source=0 OR source_id=$source)
                    AND ($folder='' OR path LIKE $folder ESCAPE '\')
                    AND ($favorites=0 OR COALESCE(favorite_override,
                        CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END)=1)
                    AND ($search='' OR file_name LIKE $search ESCAPE '\')
            )
            SELECT position FROM ordered WHERE id=$id;
            """.Replace("SORT_EXPRESSION", ResolveOrderBy(sortKey), StringComparison.Ordinal);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$folder", folderPath is null ? "" :
            EscapeLike(NormalizeFolder(folderPath).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar) + "%");
        cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? "" :
            "%" + EscapeLike(search) + "%");
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is long position ? position : null;
    }

    public async Task<MediaEntry?> GetByIdAsync(long mediaId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id,source_id,path,file_name,kind,size,modified_ticks,rating_raw,
                favorite_override,
                COALESCE(favorite_override,CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END),
                created_ticks, pixel_width, pixel_height
            FROM media WHERE id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", mediaId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new MediaEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3), (MediaKind)reader.GetInt32(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8) != 0, reader.GetInt64(9) != 0,
            reader.GetInt64(10), reader.GetInt32(11), reader.GetInt32(12));
    }

    public async Task<MediaEntry?> GetByPathAsync(string fullPath, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id,source_id,path,file_name,kind,size,modified_ticks,rating_raw,
                favorite_override,
                COALESCE(favorite_override,CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END),
                created_ticks, pixel_width, pixel_height
            FROM media WHERE path=$path COLLATE NOCASE AND missing=0;
            """;
        cmd.Parameters.AddWithValue("$path", fullPath);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new MediaEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3), (MediaKind)reader.GetInt32(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8) != 0, reader.GetInt64(9) != 0,
            reader.GetInt64(10), reader.GetInt32(11), reader.GetInt32(12));
    }

    /// <summary>Read indexed metadata for a bounded external-viewer page, without adding files.</summary>
    public async Task<IReadOnlyList<MediaEntry>> GetByPathsAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return Array.Empty<MediaEntry>();
        if (paths.Count > 500) throw new ArgumentOutOfRangeException(nameof(paths));
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        var parameters = new string[paths.Count];
        for (int i = 0; i < paths.Count; i++)
        {
            parameters[i] = "$p" + i;
            cmd.Parameters.AddWithValue(parameters[i], paths[i]);
        }
        cmd.CommandText = """
            SELECT id,source_id,path,file_name,kind,size,modified_ticks,rating_raw,
                favorite_override,
                COALESCE(favorite_override,CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END),
                created_ticks, pixel_width, pixel_height
            FROM media WHERE path COLLATE NOCASE IN (
            """ + string.Join(",", parameters) + ") AND missing=0;";
        var result = new List<MediaEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MediaEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), (MediaKind)reader.GetInt32(4), reader.GetInt64(5),
                reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8) != 0, reader.GetInt64(9) != 0,
                reader.GetInt64(10), reader.GetInt32(11), reader.GetInt32(12)));
        return result;
    }

    // This persists the user's choice first. File metadata synchronization is handled by FavoritesService.
    public async Task SetFavoriteOverrideAsync(long mediaId, bool? favorite, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE media SET favorite_override=$fav,
                favorite_write_pending=CASE WHEN $fav IS NULL THEN 0 ELSE 1 END,
                favorite_write_error=NULL
            WHERE id=$id;
            """;
        cmd.Parameters.AddWithValue("$fav", favorite is null ? DBNull.Value : favorite.Value ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<FavoriteWriteCandidate>> GetPendingFavoriteWritesAsync(
        int limit = 32, CancellationToken ct = default)
    {
        var result = new List<FavoriteWriteCandidate>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT m.id,m.path,m.favorite_override FROM media m
            JOIN sources s ON s.id=m.source_id
            WHERE m.favorite_write_pending=1 AND m.favorite_override IS NOT NULL
              AND m.missing=0 AND s.is_online=1
            ORDER BY m.id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 128));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new FavoriteWriteCandidate(reader.GetInt64(0), reader.GetString(1),
                reader.GetInt32(2) != 0));
        return result;
    }

    public async Task CompleteFavoriteFileWriteAsync(long mediaId, bool expectedFavorite,
        int persistedRating, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE media SET rating_raw=$rating, rating_checked=1,
                favorite_write_pending=0, favorite_write_error=NULL
            WHERE id=$id AND favorite_override=$expected;
            """;
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$expected", expectedFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$rating", persistedRating);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordFavoriteFileWriteErrorAsync(long mediaId, bool expectedFavorite,
        string reason, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE media SET favorite_write_pending=1, favorite_write_error=$reason
            WHERE id=$id AND favorite_override=$expected;
            """;
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$expected", expectedFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$reason", reason.Length > 500 ? reason[..500] : reason);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(bool Pending, string? Error)> GetFavoriteWriteStateAsync(
        long mediaId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT favorite_write_pending,favorite_write_error FROM media WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException("Unknown media id: " + mediaId);
        return (reader.GetInt64(0) != 0, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public async Task<IReadOnlyList<RatingCandidate>> GetPendingRatingsAsync(int limit = 64, CancellationToken ct = default,
        long? sourceId = null, long afterId = 0, bool includeOffline = false)
    {
        var result = new List<RatingCandidate>();
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT m.id,m.path,m.modified_ticks,m.size FROM media m JOIN sources s ON m.source_id=s.id
            WHERE m.rating_checked=0 AND m.missing=0 AND m.id>$after
              AND (s.is_online=1 OR $offline=1)
              AND ($source=0 OR m.source_id=$source)
            ORDER BY m.id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$after", afterId);
        cmd.Parameters.AddWithValue("$offline", includeOffline ? 1 : 0);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1024));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new RatingCandidate(reader.GetInt64(0),
            reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
        return result;
    }

    public async Task<(long Total, long Pending)> GetRatingProgressAsync(long? sourceId = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(CASE WHEN rating_checked=0 THEN 1 ELSE 0 END),0)
            FROM media WHERE missing=0 AND ($source=0 OR source_id=$source);
            """;
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? (row.GetInt64(0), row.GetInt64(1)) : (0L, 0L);
    }

    // Only successful reads of the same indexed file version may mark it checked.
    // A concurrent favorite write (rating_checked=1) must not be overwritten.
    public async Task<int> SaveFileRatingsBatchAsync(IReadOnlyList<RatingReadResult> results,
        CancellationToken ct = default)
    {
        if (results.Count == 0) return 0;
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)transaction;
        cmd.CommandText = """
            UPDATE media SET rating_raw=$rating,rating_checked=1
            WHERE id=$id AND modified_ticks=$modified AND size=$size
              AND missing=0 AND rating_checked=0;
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        var modified = cmd.Parameters.Add("$modified", SqliteType.Integer);
        var size = cmd.Parameters.Add("$size", SqliteType.Integer);
        var rating = cmd.Parameters.Add("$rating", SqliteType.Integer);
        cmd.Prepare();
        int updated = 0;
        foreach (var result in results)
        {
            ct.ThrowIfCancellationRequested();
            id.Value = result.Candidate.Id;
            modified.Value = result.Candidate.ModifiedUtcTicks;
            size.Value = result.Candidate.Size;
            rating.Value = result.Rating.HasValue ? result.Rating.Value : DBNull.Value;
            updated += await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updated;
    }

    public async Task SaveFileRatingAsync(long mediaId, int? rating, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE media SET rating_raw=$rating,rating_checked=1 WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$rating", rating.HasValue ? rating.Value : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }


    /// <summary>
    /// Counts rows matching the same filters as GetPageAsync without loading media objects.
    /// </summary>
    public async Task<(long Minimum, long Maximum)> GetDateRangeAsync(long? sourceId = null,
        bool favoritesOnly = false, string? search = null,
        string? folderPath = null, bool creationDate = false,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        var column = creationDate
            ? "CASE WHEN created_ticks=0 THEN modified_ticks ELSE created_ticks END"
            : "modified_ticks";
        cmd.CommandText = $"""
            SELECT MIN({column}),MAX({column}) FROM media WHERE missing=0
              AND ($source=0 OR source_id=$source)
              AND ($folder='' OR path LIKE $folder ESCAPE '\')
              AND ($favorites=0 OR COALESCE(favorite_override,
                CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END)=1)
              AND ($search='' OR file_name LIKE $search ESCAPE '\');
            """;
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$folder", folderPath is null ? "" :
            EscapeLike(NormalizeFolder(folderPath).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar) + "%");
        cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? "" :
            "%" + EscapeLike(search) + "%");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0)) return (0, 0);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    public async Task<long> CountFilteredAsync(long? sourceId = null,
        bool favoritesOnly = false, string? search = null, CancellationToken ct = default,
        string? folderPath = null)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM media
            WHERE missing=0 AND ($source=0 OR source_id=$source)
              AND ($folder='' OR path LIKE $folder ESCAPE '\')
              AND ($favorites=0 OR COALESCE(favorite_override,
                    CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END)=1)
              AND ($search='' OR file_name LIKE $search ESCAPE '\');
            """;
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$folder", folderPath is null ? "" :
            EscapeLike(NormalizeFolder(folderPath).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar) + "%");
        cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? "" :
            "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
    }

    /// <summary>
    /// Find the absolute SQLite offset corresponding to a calendar date in
    /// the CURRENT filtered gallery, rather than mapping calendar position
    /// blindly to the number of indexed files.
    /// </summary>
    public async Task<long> GetOffsetForDateAsync(long ticks, bool ascending = false,
        bool creationDate = false, long? sourceId = null, bool favoritesOnly = false,
        string? search = null, string? folderPath = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        var column = creationDate
            ? "CASE WHEN created_ticks=0 THEN modified_ticks ELSE created_ticks END"
            : "modified_ticks";
        var comparison = ascending ? "<" : ">";
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM media
            WHERE missing=0
              AND ($source=0 OR source_id=$source)
              AND ($folder='' OR path LIKE $folder ESCAPE '\')
              AND ($favorites=0 OR COALESCE(favorite_override,
                CASE WHEN rating_raw BETWEEN 63 AND 99 THEN 1 ELSE 0 END)=1)
              AND ($search='' OR file_name LIKE $search ESCAPE '\')
              AND {column} {comparison} $ticks;
            """;
        cmd.Parameters.AddWithValue("$source", sourceId.GetValueOrDefault());
        cmd.Parameters.AddWithValue("$folder", folderPath is null ? "" :
            EscapeLike(NormalizeFolder(folderPath).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar) + "%");
        cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? ""
            : "%" + EscapeLike(search) + "%");
        cmd.Parameters.AddWithValue("$ticks", ticks);
        return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
    }

    public async Task<long> CountMediaAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM media WHERE missing=0;";
        return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
    }
}

