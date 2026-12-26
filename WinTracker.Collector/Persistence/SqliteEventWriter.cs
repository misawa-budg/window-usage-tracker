using Microsoft.Data.Sqlite;

internal sealed class SqliteEventWriter : IAppEventWriter
{
    private const int BatchSize = 30;
    // About 2-3 hours with 15 apps. A lock lasting longer than this is a real failure, not contention.
    private const int MaximumBufferedWhileLocked = 10_000;
    private const int SqliteBusy = 5;

    private readonly SqliteConnection _connection;
    private readonly SqliteCommand _insertCommand;
    private readonly SqliteCommand _extendCommand;
    private readonly List<AppEvent> _buffer = [];
    // Last saved row per app, so a continued checkpoint extends it instead of adding a row.
    private readonly Dictionary<string, (long Id, AppEvent Event)> _lastRows = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    private readonly bool _storeWindowTitles;
    private readonly bool _storeBrowserHostnames;
    private readonly SqliteDatabaseBackup? _backup;

    public SqliteEventWriter(string databasePath, bool storeWindowTitles = false,
        bool storeBrowserHostnames = false, string? backupDirectory = null)
    {
        _storeWindowTitles = storeWindowTitles;
        _storeBrowserHostnames = storeBrowserHostnames;
        string? directoryPath = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private,
            DefaultTimeout = 2,
            Pooling = false // Dispose must really close the database, so that the WAL is merged back into the file.
        }.ToString());
        _connection.Open();
        AvoidWaitingForDiskOnEverySave(_connection);
        InitializeSchema(_connection);

        _insertCommand = _connection.CreateCommand();
        _insertCommand.CommandText =
            """
            INSERT INTO app_events (
                event_at_utc,
                state_start_utc,
                state_end_utc,
                exe_name,
                pid,
                hwnd,
                title,
                state,
                source,
                service_id
            ) VALUES (
                $event_at_utc,
                $state_start_utc,
                $state_end_utc,
                $exe_name,
                $pid,
                $hwnd,
                $title,
                $state,
                $source,
                $service_id
            )
            RETURNING id;
            """;
        _insertCommand.Parameters.Add("$event_at_utc", SqliteType.Text);
        _insertCommand.Parameters.Add("$state_start_utc", SqliteType.Text);
        _insertCommand.Parameters.Add("$state_end_utc", SqliteType.Text);
        _insertCommand.Parameters.Add("$exe_name", SqliteType.Text);
        _insertCommand.Parameters.Add("$pid", SqliteType.Integer);
        _insertCommand.Parameters.Add("$hwnd", SqliteType.Text);
        _insertCommand.Parameters.Add("$title", SqliteType.Text);
        _insertCommand.Parameters.Add("$state", SqliteType.Text);
        _insertCommand.Parameters.Add("$source", SqliteType.Text);
        _insertCommand.Parameters.Add("$service_id", SqliteType.Text);

        _extendCommand = _connection.CreateCommand();
        _extendCommand.CommandText =
            "UPDATE app_events SET event_at_utc = $end, state_end_utc = $end, source = $source WHERE id = $id;";
        _extendCommand.Parameters.Add("$end", SqliteType.Text);
        _extendCommand.Parameters.Add("$source", SqliteType.Text);
        _extendCommand.Parameters.Add("$id", SqliteType.Integer);
        if (!string.IsNullOrWhiteSpace(backupDirectory))
        {
            _backup = new SqliteDatabaseBackup(databasePath, backupDirectory);
            _backup.StartIfDue();
        }
    }

    public void Write(AppEvent appEvent)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SqliteEventWriter));
        }

        _buffer.Add(_storeWindowTitles ? appEvent : appEvent with { Title = string.Empty });
        // Modulo: while the database is locked, wait for it once per batch rather than on every event.
        if (_buffer.Count % BatchSize == 0)
        {
            try { FlushUnlessLocked(); }
            catch
            {
                // Write failed: this event was not accepted. Retrying must not duplicate it.
                _buffer.RemoveAt(_buffer.Count - 1);
                throw;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            FlushBuffer();
        }
        finally
        {
            _backup?.Dispose();
            _insertCommand.Dispose();
            _extendCommand.Dispose();
            _connection.Dispose();
            _disposed = true;
        }
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FlushUnlessLocked();
    }

    // Another process holding the database briefly must not end collection; the buffer is saved next time.
    private void FlushUnlessLocked()
    {
        try
        {
            FlushBuffer();
            _backup?.StartIfDue();
        }
        catch (SqliteException error) when (error.SqliteErrorCode == SqliteBusy && _buffer.Count < MaximumBufferedWhileLocked)
        {
            Console.Error.WriteLine($"Database is locked; {_buffer.Count} events will be saved later.");
        }
    }

    // Saving runs on the collection loop, so each wait for a slow disk is a gap in the record.
    // WAL with NORMAL syncs only at occasional checkpoints. A power failure may lose the latest
    // saves but does not corrupt the database.
    private static void AvoidWaitingForDiskOnEverySave(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        try
        {
            command.CommandText = "PRAGMA journal_mode=WAL;";
            if ((string?)command.ExecuteScalar() != "wal") return;
        }
        // Another process is reading. The current mode still works; try again at the next start.
        catch (SqliteException error) when (error.SqliteErrorCode == SqliteBusy) { return; }
        command.CommandText = "PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS app_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                event_at_utc TEXT NOT NULL,
                state_start_utc TEXT NOT NULL,
                state_end_utc TEXT NOT NULL,
                exe_name TEXT NOT NULL,
                pid INTEGER NOT NULL,
                hwnd TEXT NOT NULL,
                title TEXT NOT NULL,
                state TEXT NOT NULL,
                source TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_app_events_time
            ON app_events(event_at_utc);

            CREATE INDEX IF NOT EXISTS idx_app_events_exe_time
            ON app_events(exe_name, event_at_utc);

            CREATE INDEX IF NOT EXISTS idx_app_events_interval_end
            ON app_events(state_end_utc, state_start_utc);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('app_events') WHERE name = 'service_id';";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "ALTER TABLE app_events ADD COLUMN service_id TEXT NULL;";
            command.ExecuteNonQuery();
        }
    }

    private void FlushBuffer()
    {
        if (_buffer.Count == 0)
        {
            return;
        }

        try
        {
            using var transaction = _connection.BeginTransaction();
            _insertCommand.Transaction = _extendCommand.Transaction = transaction;

            foreach (AppEvent appEvent in _buffer)
            {
                if (_lastRows.TryGetValue(appEvent.ExeName, out var last) &&
                    IsContinuation(last.Event, appEvent) && TryExtend(last.Id, appEvent))
                {
                    _lastRows[appEvent.ExeName] = (last.Id, appEvent);
                    continue;
                }
                BindParameters(appEvent);
                _lastRows[appEvent.ExeName] = ((long)_insertCommand.ExecuteScalar()!, appEvent);
            }

            transaction.Commit();
        }
        catch
        {
            _lastRows.Clear(); // May refer to rows that were rolled back.
            throw;
        }
        finally { _insertCommand.Transaction = _extendCommand.Transaction = null; }
        _buffer.Clear();
    }

    // Only a checkpoint ends without the state changing.
    private static bool IsContinuation(AppEvent last, AppEvent next) =>
        last.Source == "checkpoint" &&
        next == last with { StateStartUtc = last.StateEndUtc, StateEndUtc = next.StateEndUtc, Source = next.Source };

    private bool TryExtend(long id, AppEvent appEvent)
    {
        _extendCommand.Parameters["$end"].Value = appEvent.StateEndUtc.ToString("O");
        _extendCommand.Parameters["$source"].Value = appEvent.Source;
        _extendCommand.Parameters["$id"].Value = id;
        return _extendCommand.ExecuteNonQuery() == 1;
    }

    private void BindParameters(AppEvent appEvent)
    {
        _insertCommand.Parameters["$event_at_utc"].Value = appEvent.StateEndUtc.ToString("O");
        _insertCommand.Parameters["$state_start_utc"].Value = appEvent.StateStartUtc.ToString("O");
        _insertCommand.Parameters["$state_end_utc"].Value = appEvent.StateEndUtc.ToString("O");
        _insertCommand.Parameters["$exe_name"].Value = appEvent.ExeName;
        _insertCommand.Parameters["$pid"].Value = (long)appEvent.Pid;
        _insertCommand.Parameters["$hwnd"].Value = appEvent.Hwnd;
        _insertCommand.Parameters["$title"].Value = appEvent.Title;
        _insertCommand.Parameters["$state"].Value = appEvent.State;
        _insertCommand.Parameters["$source"].Value = appEvent.Source;
        // Validate again at the persistence boundary; hostnames require explicit local opt-in.
        _insertCommand.Parameters["$service_id"].Value = appEvent.State == "Active" &&
            WinTracker.Shared.Analytics.BrowserServices.IsBrowser(appEvent.ExeName) &&
            WinTracker.Shared.Analytics.BrowserServices.IsAllowed(appEvent.ServiceId, _storeBrowserHostnames)
                ? appEvent.ServiceId! : DBNull.Value;
    }
}
