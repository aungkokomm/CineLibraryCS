using Microsoft.Data.Sqlite;
using CineLibraryCS.Models;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace CineLibraryCS.Services;

public class DatabaseService : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly string _dataDir;

    // v3.1 — true when the FTS5 full-text search index is available. If the
    // SQLite build somehow lacks FTS5, this stays false and every search path
    // falls back to the older LIKE matching, so search still works.
    private bool _ftsAvailable;

    public DatabaseService(string dataDir)
    {
        _dataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "cinelibrary.db");
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        ExecutePragmas();
        CreateSchema();
        RunMigrations();
        SetupFullTextSearch();
    }

    // ── v3.1 Full-text search (FTS5) ──────────────────────────────────────────

    /// <summary>
    /// Create the FTS5 index (if the SQLite build supports it) and populate it
    /// once for existing libraries. Columns are weighted at query time so a
    /// title hit always outranks a plot hit.
    /// </summary>
    private void SetupFullTextSearch()
    {
        // v3.1.2 — FTS5 search is DISABLED, and any leftover index is removed.
        //
        // Earlier 3.1.0 builds created a `movies_fts` virtual table and did
        // partial / failed writes into it, which could leave its backing
        // shadow tables corrupt. SQLite then reports "database disk image is
        // malformed" on later writes (e.g. a drive scan). Dropping the table
        // clears that corruption and leaves the rest of the catalog intact.
        //
        // Search itself uses the proven LIKE path (title + cast, no plot
        // noise) plus the scope selector — FtsMatchFor() always returns null
        // while this flag is false.
        _ftsAvailable = false;

        // Remove EVERY database object that references the old movies_fts
        // index — not just ones named "movies_fts*". A leftover trigger that
        // mentions movies_fts in its body will fire on the next movie write
        // (a scan) and fail with either "malformed" (if the table is still
        // there and corrupt) or "no such table: movies_fts" (if it's gone).
        // Dropping the referencing objects — by reading their definitions
        // from sqlite_master — fixes both, and leaves the rest of the
        // catalog (drives, movies, lists, tags, watched state) untouched.
        try
        {
            var drops = new List<(string Type, string Name)>();
            using (var q = _conn.CreateCommand())
            {
                q.CommandText =
                    @"SELECT type, name FROM sqlite_master
                       WHERE (sql LIKE '%movies_fts%' OR name LIKE 'movies_fts%')
                         AND name NOT LIKE 'sqlite_%'";
                using var r = q.ExecuteReader();
                while (r.Read())
                    drops.Add((r.IsDBNull(0) ? "" : r.GetString(0),
                               r.IsDBNull(1) ? "" : r.GetString(1)));
            }
            // Drop triggers/views first (they reference the table), then the
            // table itself.
            foreach (var (type, name) in drops.OrderBy(d => d.Type == "table" ? 1 : 0))
            {
                if (string.IsNullOrEmpty(name)) continue;
                var kw = type switch
                {
                    "trigger" => "TRIGGER",
                    "view"    => "VIEW",
                    "index"   => "INDEX",
                    _          => "TABLE",
                };
                try { Exec($"DROP {kw} IF EXISTS \"{name}\";"); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"FTS cleanup: drop {type} {name} failed: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"FTS cleanup failed: {ex.Message}");
        }
    }

    private long ScalarLong(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v == null || v == DBNull.Value ? 0 : Convert.ToInt64(v);
    }

    /// <summary>
    /// Rebuild the whole movie search index from the catalog. Cheap even for
    /// thousands of rows; called at the end of every scan and on first launch
    /// after upgrading. Best-effort — never throws into the caller. The DELETE
    /// and INSERT run as separate statements so there's no dependence on
    /// multi-statement batching.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RebuildMovieSearchIndex()
    {
        if (!_ftsAvailable) return;
        try
        {
            Exec("DELETE FROM movies_fts;");
            Exec(@"
                INSERT INTO movies_fts(rowid, title, original_title, people, collection, plot)
                SELECT m.id,
                       COALESCE(m.title, ''),
                       COALESCE(m.original_title, ''),
                       TRIM(
                         COALESCE((SELECT GROUP_CONCAT(a.name, ' ') FROM movie_actors ma
                                    JOIN actors a ON a.id = ma.actor_id WHERE ma.movie_id = m.id), '')
                         || ' ' ||
                         COALESCE((SELECT GROUP_CONCAT(d.name, ' ') FROM movie_directors md
                                    JOIN directors d ON d.id = md.director_id WHERE md.movie_id = m.id), '')
                       ),
                       COALESCE((SELECT GROUP_CONCAT(s.name, ' ') FROM movie_sets ms
                                  JOIN sets s ON s.id = ms.set_id WHERE ms.movie_id = m.id), ''),
                       COALESCE(m.plot, '')
                  FROM movies m;");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RebuildMovieSearchIndex failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Build an FTS5 MATCH expression from the user's query + scope, or null
    /// when FTS shouldn't/can't be used (then callers fall back to LIKE).
    /// Each whitespace word becomes a prefix term; words are AND-ed; the scope
    /// restricts which column the terms must match.
    /// </summary>
    private string? FtsMatchFor(ListOptions opts)
    {
        if (!_ftsAvailable || string.IsNullOrWhiteSpace(opts.Search)) return null;

        // Pull out runs of letters/digits as words (so "spider-man" → spider,
        // man and nothing in the query can be read as an FTS operator). Each
        // word becomes a prefix term; words are AND-ed.
        var words = System.Text.RegularExpressions.Regex.Matches(opts.Search, @"[\p{L}\p{N}]+");
        string? column = opts.SearchScope switch
        {
            "title" => "{title original_title}",
            "cast"  => "{people}",
            _        => null,
        };
        var terms = new List<string>();
        foreach (System.Text.RegularExpressions.Match w in words)
            terms.Add(column != null ? $"{column} : {w.Value}*" : $"{w.Value}*");
        return terms.Count == 0 ? null : string.Join(" AND ", terms);
    }

    // ── Schema ──────────────────────────────────────────────────────────────

    private void ExecutePragmas()
    {
        // v2.6 — busy_timeout makes a writer wait up to 5 s for the lock
        // instead of failing immediately with SQLITE_BUSY. Critical when
        // the scanner is mid-transaction and the UI thread tries to UPDATE
        // (e.g. drive-last-seen, watched/fav toggles). WAL gives concurrent
        // readers; busy_timeout gives serialized writers a chance to land.
        Exec("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
    }

    private void CreateSchema()
    {
        Exec(@"
CREATE TABLE IF NOT EXISTS drives (
    volume_serial TEXT PRIMARY KEY,
    label TEXT NOT NULL,
    last_seen_letter TEXT,
    last_connected_at INTEGER,
    movie_root_relative TEXT NOT NULL DEFAULT 'Movies'
);

CREATE TABLE IF NOT EXISTS drive_roots (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    volume_serial TEXT NOT NULL REFERENCES drives(volume_serial) ON DELETE CASCADE,
    root_path TEXT NOT NULL,
    UNIQUE(volume_serial, root_path)
);

CREATE TABLE IF NOT EXISTS movies (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    volume_serial TEXT NOT NULL REFERENCES drives(volume_serial) ON DELETE CASCADE,
    folder_rel_path TEXT NOT NULL,
    video_file_rel_path TEXT,
    title TEXT NOT NULL,
    original_title TEXT,
    sort_title TEXT,
    year INTEGER,
    rating REAL,
    votes INTEGER,
    runtime INTEGER,
    plot TEXT,
    outline TEXT,
    tagline TEXT,
    mpaa TEXT,
    imdb_id TEXT,
    tmdb_id TEXT,
    premiered TEXT,
    studio TEXT,
    country TEXT,
    trailer TEXT,
    local_poster TEXT,
    local_fanart TEXT,
    local_nfo TEXT,
    is_missing INTEGER DEFAULT 0,
    is_favorite INTEGER DEFAULT 0,
    is_watched INTEGER DEFAULT 0,
    date_added INTEGER DEFAULT (strftime('%s','now')),
    date_modified INTEGER DEFAULT (strftime('%s','now')),
    UNIQUE(volume_serial, folder_rel_path)
);

CREATE TABLE IF NOT EXISTS genres (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL
);
CREATE TABLE IF NOT EXISTS movie_genres (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    genre_id INTEGER REFERENCES genres(id) ON DELETE CASCADE,
    PRIMARY KEY(movie_id, genre_id)
);

CREATE TABLE IF NOT EXISTS directors (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL
);
CREATE TABLE IF NOT EXISTS movie_directors (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    director_id INTEGER REFERENCES directors(id) ON DELETE CASCADE,
    PRIMARY KEY(movie_id, director_id)
);

CREATE TABLE IF NOT EXISTS actors (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL,
    thumb TEXT
);
CREATE TABLE IF NOT EXISTS movie_actors (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    actor_id INTEGER REFERENCES actors(id) ON DELETE CASCADE,
    role TEXT,
    sort_order INTEGER DEFAULT 0,
    PRIMARY KEY(movie_id, actor_id)
);

CREATE TABLE IF NOT EXISTS sets (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL
);
CREATE TABLE IF NOT EXISTS movie_sets (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    set_id INTEGER REFERENCES sets(id) ON DELETE CASCADE,
    PRIMARY KEY(movie_id, set_id)
);

CREATE TABLE IF NOT EXISTS preferences (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

-- v1.9.2 — user-defined custom lists (e.g. ""Date night"", ""80s sci-fi"").
-- Movies can be in many lists; deleting a list cascades the join rows.
CREATE TABLE IF NOT EXISTS user_lists (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL,
    created_at INTEGER DEFAULT (strftime('%s','now')),
    sort_order INTEGER DEFAULT 0
);
CREATE TABLE IF NOT EXISTS user_list_movies (
    list_id INTEGER REFERENCES user_lists(id) ON DELETE CASCADE,
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    added_at INTEGER DEFAULT (strftime('%s','now')),
    PRIMARY KEY (list_id, movie_id)
);

-- v2.8 — TV Shows. A show folder (contains tvshow.nfo) maps to one
-- tv_shows row; each episode file maps to one tv_episodes row. Seasons
-- are derived from tv_episodes.season (no separate table). Watched is
-- per-episode; favorite/watchlist/note are show-level.
CREATE TABLE IF NOT EXISTS tv_shows (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    volume_serial TEXT NOT NULL REFERENCES drives(volume_serial) ON DELETE CASCADE,
    folder_rel_path TEXT NOT NULL,
    title TEXT NOT NULL,
    original_title TEXT,
    sort_title TEXT,
    year INTEGER,
    rating REAL,
    votes INTEGER,
    plot TEXT,
    mpaa TEXT,
    premiered TEXT,
    studio TEXT,
    status TEXT,
    imdb_id TEXT,
    tmdb_id TEXT,
    tvdb_id TEXT,
    local_poster TEXT,
    local_fanart TEXT,
    local_nfo TEXT,
    is_missing INTEGER DEFAULT 0,
    is_favorite INTEGER DEFAULT 0,
    is_watchlist INTEGER DEFAULT 0,
    note TEXT,
    date_added INTEGER DEFAULT (strftime('%s','now')),
    date_modified INTEGER DEFAULT (strftime('%s','now')),
    UNIQUE(volume_serial, folder_rel_path)
);

CREATE TABLE IF NOT EXISTS tv_episodes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    show_id INTEGER NOT NULL REFERENCES tv_shows(id) ON DELETE CASCADE,
    season INTEGER NOT NULL,
    episode INTEGER NOT NULL,
    title TEXT,
    plot TEXT,
    aired TEXT,
    rating REAL,
    runtime INTEGER,
    video_file_rel_path TEXT,
    local_thumb TEXT,
    subtitle_languages TEXT,
    video_width INTEGER,
    video_height INTEGER,
    video_codec TEXT,
    hdr_type TEXT,
    audio_codec TEXT,
    audio_channels TEXT,
    audio_languages TEXT,
    duration_seconds INTEGER,
    container_ext TEXT,
    file_size_bytes INTEGER,
    is_watched INTEGER DEFAULT 0,
    last_played_at INTEGER DEFAULT 0,
    UNIQUE(show_id, season, episode)
);

CREATE TABLE IF NOT EXISTS tv_show_genres (
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    genre_id INTEGER REFERENCES genres(id) ON DELETE CASCADE,
    PRIMARY KEY(show_id, genre_id)
);
CREATE TABLE IF NOT EXISTS tv_show_actors (
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    actor_id INTEGER REFERENCES actors(id) ON DELETE CASCADE,
    role TEXT,
    sort_order INTEGER DEFAULT 0,
    PRIMARY KEY(show_id, actor_id)
);

CREATE INDEX IF NOT EXISTS idx_tv_shows_volume ON tv_shows(volume_serial);
CREATE INDEX IF NOT EXISTS idx_tv_episodes_show ON tv_episodes(show_id);
CREATE INDEX IF NOT EXISTS idx_tv_episodes_watched ON tv_episodes(is_watched);

-- v2.8.2 — lists are independent buckets: a list can hold movies AND
-- shows. user_list_movies already exists; this is its TV twin.
CREATE TABLE IF NOT EXISTS user_list_shows (
    list_id INTEGER REFERENCES user_lists(id) ON DELETE CASCADE,
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    added_at INTEGER DEFAULT (strftime('%s','now')),
    PRIMARY KEY (list_id, show_id)
);
");
    }

    private void RunMigrations()
    {
        var cols = new HashSet<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(movies)";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(r.GetString(1));

        if (!cols.Contains("is_watched"))
            Exec("ALTER TABLE movies ADD COLUMN is_watched INTEGER DEFAULT 0");
        if (!cols.Contains("is_favorite"))
            Exec("ALTER TABLE movies ADD COLUMN is_favorite INTEGER DEFAULT 0");
        if (!cols.Contains("is_watchlist"))
            Exec("ALTER TABLE movies ADD COLUMN is_watchlist INTEGER DEFAULT 0");
        if (!cols.Contains("last_played_at"))
            Exec("ALTER TABLE movies ADD COLUMN last_played_at INTEGER DEFAULT 0");
        if (!cols.Contains("note"))
            Exec("ALTER TABLE movies ADD COLUMN note TEXT");
        // v2.2 — stream details + file info + writers fields
        if (!cols.Contains("video_width"))      Exec("ALTER TABLE movies ADD COLUMN video_width INTEGER");
        if (!cols.Contains("video_height"))     Exec("ALTER TABLE movies ADD COLUMN video_height INTEGER");
        if (!cols.Contains("video_codec"))      Exec("ALTER TABLE movies ADD COLUMN video_codec TEXT");
        if (!cols.Contains("video_aspect"))     Exec("ALTER TABLE movies ADD COLUMN video_aspect TEXT");
        if (!cols.Contains("hdr_type"))         Exec("ALTER TABLE movies ADD COLUMN hdr_type TEXT");
        if (!cols.Contains("audio_codec"))      Exec("ALTER TABLE movies ADD COLUMN audio_codec TEXT");
        if (!cols.Contains("audio_channels"))   Exec("ALTER TABLE movies ADD COLUMN audio_channels TEXT");
        if (!cols.Contains("audio_languages"))  Exec("ALTER TABLE movies ADD COLUMN audio_languages TEXT");
        if (!cols.Contains("subtitle_languages"))Exec("ALTER TABLE movies ADD COLUMN subtitle_languages TEXT");
        if (!cols.Contains("duration_seconds")) Exec("ALTER TABLE movies ADD COLUMN duration_seconds INTEGER");
        if (!cols.Contains("container_ext"))    Exec("ALTER TABLE movies ADD COLUMN container_ext TEXT");
        if (!cols.Contains("file_size_bytes"))  Exec("ALTER TABLE movies ADD COLUMN file_size_bytes INTEGER");
        // v3.3 — Watched & Gone. NULL = normal library movie; a unix
        // timestamp = the movie was archived (watched then deleted from
        // disk, kept as a record with poster/notes/history). Archived rows
        // are excluded from every live-library query and survive drive
        // removal and missing-cleanup.
        if (!cols.Contains("archived_at"))      Exec("ALTER TABLE movies ADD COLUMN archived_at INTEGER");
        // v4.10.0 — where the built-in player stopped (ms); 0 = from the start
        if (!cols.Contains("resume_ms"))        Exec("ALTER TABLE movies ADD COLUMN resume_ms INTEGER DEFAULT 0");
        // 5.1.0 (#25): times played, from the .nfo and the built-in player
        if (!cols.Contains("play_count"))       Exec("ALTER TABLE movies ADD COLUMN play_count INTEGER DEFAULT 0");
        // 5.3.0: the languages of the tracks inside the file, read by VLC once for each file (the size it had then)
        if (!cols.Contains("file_audio_languages"))    Exec("ALTER TABLE movies ADD COLUMN file_audio_languages TEXT");
        if (!cols.Contains("file_subtitle_languages")) Exec("ALTER TABLE movies ADD COLUMN file_subtitle_languages TEXT");
        if (!cols.Contains("file_languages_size"))     Exec("ALTER TABLE movies ADD COLUMN file_languages_size INTEGER");
        // 5.3.0: how far from the end a season's credits start, learned when Next is pressed near an episode's end
        Exec(@"CREATE TABLE IF NOT EXISTS credits_offsets (
                 show_id INTEGER NOT NULL, season INTEGER NOT NULL, from_end_ms INTEGER NOT NULL,
                 PRIMARY KEY (show_id, season))");
        // 5.3.0: a season's intro, learned when the player is jumped over it near an episode's start
        Exec(@"CREATE TABLE IF NOT EXISTS intro_spans (
                 show_id INTEGER NOT NULL, season INTEGER NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL,
                 PRIMARY KEY (show_id, season))");
        // 5.3.0: intro, recap and credits times from TheIntroDB for a movie ('m') or an episode ('e'), kept
        // for good (all null when TheIntroDB had none), so each is asked once
        Exec(@"CREATE TABLE IF NOT EXISTS skip_times (
                 kind TEXT NOT NULL, id INTEGER NOT NULL, fetched_at INTEGER NOT NULL,
                 intro_start INTEGER, intro_end INTEGER, recap_start INTEGER, recap_end INTEGER,
                 credits INTEGER, after_credits INTEGER, version_ms INTEGER,
                 PRIMARY KEY (kind, id))");
        // 5.3.0: last played in another player, which can't say how far: Continue Watching keeps those
        if (!cols.Contains("played_elsewhere"))
        {
            Exec("ALTER TABLE movies ADD COLUMN played_elsewhere INTEGER DEFAULT 0");
            // what's in Continue Watching now stays there, though played before this was known
            Exec("UPDATE movies SET played_elsewhere=1 WHERE last_played_at>0 AND COALESCE(resume_ms,0)=0 AND COALESCE(is_watched,0)=0");
        }
        // 5.3.0: taken out of Continue Watching ("Still watching?"), its place kept; played again, it's back
        if (!cols.Contains("continue_hidden")) Exec("ALTER TABLE movies ADD COLUMN continue_hidden INTEGER DEFAULT 0");
        // v4.10.0: the audio and subtitles chosen in the player, for a movie ('m') or a whole show ('s')
        Exec(@"CREATE TABLE IF NOT EXISTS track_choices (
                 kind TEXT NOT NULL, id INTEGER NOT NULL,
                 audio TEXT, audio_index INTEGER DEFAULT 0,
                 subtitles TEXT, subtitle_index INTEGER DEFAULT 0, subtitles_off INTEGER DEFAULT 0,
                 subtitle_delay_ms INTEGER DEFAULT 0,
                 PRIMARY KEY (kind, id))");
        // Hidden sentinel drive that archived records are re-pointed to when
        // their original drive is removed (movies cascade-delete with their
        // drive, and a record must outlive the drive it came from). Never
        // shown in the Drives UI.
        Exec("INSERT OR IGNORE INTO drives (volume_serial, label) VALUES ('__archive__', 'Watched & Gone')");

        // Multi-source ratings table (TMDb / IMDb / Rotten Tomatoes / …)
        Exec(@"
CREATE TABLE IF NOT EXISTS movie_ratings (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    source   TEXT NOT NULL,
    value    REAL NOT NULL,
    votes    INTEGER,
    PRIMARY KEY (movie_id, source)
);
");

        // Writers (separate table to mirror directors)
        Exec(@"
CREATE TABLE IF NOT EXISTS writers (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL
);
CREATE TABLE IF NOT EXISTS movie_writers (
    movie_id  INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    writer_id INTEGER REFERENCES writers(id) ON DELETE CASCADE,
    PRIMARY KEY (movie_id, writer_id)
);
");

        // v1.9.2 — ensure user_lists tables exist on databases that pre-date them
        Exec(@"
CREATE TABLE IF NOT EXISTS user_lists (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL,
    created_at INTEGER DEFAULT (strftime('%s','now')),
    sort_order INTEGER DEFAULT 0
);
CREATE TABLE IF NOT EXISTS user_list_movies (
    list_id INTEGER REFERENCES user_lists(id) ON DELETE CASCADE,
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    added_at INTEGER DEFAULT (strftime('%s','now')),
    PRIMARY KEY (list_id, movie_id)
);
");

        // v1.9.2 — one-shot normalization of pre-existing actor/set rows
        // (whitespace drift made "Tom Hanks" and "Tom Hanks " distinct rows,
        // which split actor/collection counts in the UI). Migration failures
        // are logged but never block app launch — user can still use the
        // catalog even if normalization couldn't complete on their data.
        var normPrefKey = "_migration_normalize_v192";
        if (GetPref(normPrefKey) != "done")
        {
            try
            {
                NormalizeAndMergeNames("actors",   "movie_actors",   "actor_id");
                NormalizeAndMergeNames("directors","movie_directors","director_id");
                NormalizeAndMergeNames("genres",   "movie_genres",   "genre_id");
                NormalizeAndMergeNames("sets",     "movie_sets",     "set_id");
                SetPref(normPrefKey, "done");
            }
            catch (Exception ex)
            {
                // Don't mark done — we'll retry next launch with fixed code.
                System.Diagnostics.Debug.WriteLine($"v1.9.2 normalization skipped: {ex.Message}");
            }
        }

        // v2.1.x — split multi-genre rows and fold aliases into canonical
        // English names. Migration key tracks the alias map version, so
        // expanding the alias dictionary (e.g. v2.1.1 adds Arabic, Hindi…)
        // triggers a re-run automatically — no manual user action needed.
        var genreSplitKey = $"_migration_split_genres_{GenreAliases.Version}";
        if (GetPref(genreSplitKey) != "done")
        {
            try { SplitAndAliasGenresMigration(); SetPref(genreSplitKey, "done"); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"genre split {GenreAliases.Version} skipped: {ex.Message}");
            }
        }

        // v2.1.1 — re-extract sets from cached .nfo files using the broader
        // parser (covers <collection>, <sets><set>…, <setname>, etc.).
        // Cheap targeted re-parse: doesn't re-copy artwork or re-process the
        // rest of the metadata — just rebuilds movie_sets linkage.
        var setRescanKey = "_migration_recompute_sets_v211";
        if (GetPref(setRescanKey) != "done")
        {
            try { RecomputeAllSetsFromNfos(); SetPref(setRescanKey, "done"); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"sets recompute v2.1.1 skipped: {ex.Message}");
            }
        }

        // v2.2 — re-extract stream details, multiple ratings, writers, trailer
        // from cached .nfo files. Same approach as the v2.1.1 sets migration —
        // user doesn't need to do a full rescan to gain the new fields.
        var richNfoKey = "_migration_rich_nfo_v220";
        if (GetPref(richNfoKey) != "done")
        {
            try { RecomputeRichNfoFields(); SetPref(richNfoKey, "done"); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"rich nfo recompute v2.2 skipped: {ex.Message}");
            }
        }

        // v4.5.1: the main rating is now the .nfo's default="true" one, and a
        // rating out of another max is scaled to 10 (Kodi). Movies skip unchanged
        // .nfo files on a rescan, so re-read the cached copies once.
        var mainRatingKey = "_migration_main_rating_v451";
        if (GetPref(mainRatingKey) != "done")
        {
            try { RecomputeMainRatings(); SetPref(mainRatingKey, "done"); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"main rating recompute v4.5.1 skipped: {ex.Message}");
            }
        }

        // ── v2.9 Phase 2 (Memory) ───────────────────────────────────────────

        // Watch events — append-only log of every play / mark-watched /
        // mark-unwatched interaction, for both movies and TV episodes.
        // Powers "Recently Watched" and "On This Day" features. item_kind
        // is 'movie' or 'episode'; item_id refers to the matching table's
        // primary key. No FK so deletions don't cascade — history survives
        // even if a drive is unplugged and a row is later pruned.
        Exec(@"
CREATE TABLE IF NOT EXISTS watch_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    item_kind  TEXT NOT NULL,
    item_id    INTEGER NOT NULL,
    watched_at INTEGER NOT NULL,
    action     TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_watch_events_lookup
    ON watch_events(item_kind, item_id, watched_at DESC);
CREATE INDEX IF NOT EXISTS idx_watch_events_when
    ON watch_events(watched_at DESC);
");

        // v3.4.4 — Dupes: group keys the user has chosen to ignore (kept on
        // purpose, or a case the classifier got wrong). Survives rescans.
        Exec(@"
CREATE TABLE IF NOT EXISTS dupe_ignored (
    group_key  TEXT PRIMARY KEY,
    created_at INTEGER DEFAULT (strftime('%s','now'))
);");

        // Free-form tags — independent of lists. Movies and shows reference
        // the same `tags` rows so a tag like "rewatched" can carry across.
        Exec(@"
CREATE TABLE IF NOT EXISTS tags (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT UNIQUE NOT NULL COLLATE NOCASE,
    created_at INTEGER DEFAULT (strftime('%s','now'))
);
CREATE TABLE IF NOT EXISTS movie_tags (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    tag_id   INTEGER REFERENCES tags(id) ON DELETE CASCADE,
    added_at INTEGER DEFAULT (strftime('%s','now')),
    PRIMARY KEY (movie_id, tag_id)
);
CREATE TABLE IF NOT EXISTS tv_show_tags (
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    tag_id  INTEGER REFERENCES tags(id) ON DELETE CASCADE,
    added_at INTEGER DEFAULT (strftime('%s','now')),
    PRIMARY KEY (show_id, tag_id)
);
");

        // Per-episode favorite + note columns. Defensive ALTER so re-runs are no-ops.
        var epCols = new HashSet<string>();
        using (var ec = _conn.CreateCommand())
        {
            ec.CommandText = "PRAGMA table_info(tv_episodes)";
            using var er = ec.ExecuteReader();
            while (er.Read()) epCols.Add(er.GetString(1));
        }
        if (!epCols.Contains("is_favorite"))
            Exec("ALTER TABLE tv_episodes ADD COLUMN is_favorite INTEGER DEFAULT 0");
        if (!epCols.Contains("note"))
            Exec("ALTER TABLE tv_episodes ADD COLUMN note TEXT");
        if (!epCols.Contains("resume_ms"))   // v4.10.0, as on movies
            Exec("ALTER TABLE tv_episodes ADD COLUMN resume_ms INTEGER DEFAULT 0");
        if (!epCols.Contains("play_count"))  // 5.3.0, as on movies
            Exec("ALTER TABLE tv_episodes ADD COLUMN play_count INTEGER DEFAULT 0");

        // v4.6.0: what CineLibrary Essentials 1.3 writes. Edition; every studio
        // and country (studio / country keep the first, for the filters); a
        // show's tagline, episode runtime, creators and per-source ratings; and
        // the .nfo's <tag>s, kept apart from your own tags (movie_tags), which
        // the state files and backups carry.
        if (!cols.Contains("edition"))   Exec("ALTER TABLE movies ADD COLUMN edition TEXT");
        if (!cols.Contains("studios"))   Exec("ALTER TABLE movies ADD COLUMN studios TEXT");
        if (!cols.Contains("countries")) Exec("ALTER TABLE movies ADD COLUMN countries TEXT");
        // v4.6.0: when Fetch missing info last ran on a title, and when what it
        // fetched last reached the title's folder (see AppState.SyncFetched)
        if (!cols.Contains("fetched_at")) Exec("ALTER TABLE movies ADD COLUMN fetched_at INTEGER");
        if (!cols.Contains("synced_at"))  Exec("ALTER TABLE movies ADD COLUMN synced_at INTEGER");
        var showCols = new HashSet<string>();
        using (var sc = _conn.CreateCommand())
        {
            sc.CommandText = "PRAGMA table_info(tv_shows)";
            using var sr = sc.ExecuteReader();
            while (sr.Read()) showCols.Add(sr.GetString(1));
        }
        foreach (var (col, type) in new[] { ("tagline", "TEXT"), ("runtime", "INTEGER"), ("studios", "TEXT"),
                                            ("countries", "TEXT"), ("creators", "TEXT"),
                                            ("fetched_at", "INTEGER"), ("synced_at", "INTEGER"),
                                            ("user_rating", "REAL"),
                                            ("archived_at", "INTEGER"),   // v4.9.0 (#25): Watched & Gone, as for movies
                                            ("nfo_note", "TEXT"), ("play_count", "INTEGER DEFAULT 0") })   // 5.3.2
            if (!showCols.Contains(col)) Exec($"ALTER TABLE tv_shows ADD COLUMN {col} {type}");
        // v4.7.0: Kodi's <userrating>, shown beside IMDb and TMDb
        if (!cols.Contains("user_rating")) Exec("ALTER TABLE movies ADD COLUMN user_rating REAL");
        // 5.3.2: tinyMediaManager's <user_note>, shown when there's no note of yours
        if (!cols.Contains("nfo_note")) Exec("ALTER TABLE movies ADD COLUMN nfo_note TEXT");
        Exec(@"
CREATE TABLE IF NOT EXISTS tv_show_ratings (
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    source  TEXT NOT NULL,
    value   REAL NOT NULL,
    votes   INTEGER,
    PRIMARY KEY (show_id, source)
);
CREATE TABLE IF NOT EXISTS movie_nfo_tags (
    movie_id INTEGER REFERENCES movies(id) ON DELETE CASCADE,
    tag_id   INTEGER REFERENCES tags(id) ON DELETE CASCADE,
    PRIMARY KEY (movie_id, tag_id)
);
CREATE TABLE IF NOT EXISTS tv_show_nfo_tags (
    show_id INTEGER REFERENCES tv_shows(id) ON DELETE CASCADE,
    tag_id  INTEGER REFERENCES tags(id) ON DELETE CASCADE,
    PRIMARY KEY (show_id, tag_id)
);
CREATE INDEX IF NOT EXISTS idx_movie_nfo_tags_tag ON movie_nfo_tags(tag_id);
CREATE INDEX IF NOT EXISTS idx_tv_show_nfo_tags_tag ON tv_show_nfo_tags(tag_id);
-- Update IMDb ratings: the ratings by IMDb id, and the .nfo files still to get
-- theirs (written when the title's drive is connected; see ImdbUpdate)
CREATE TABLE IF NOT EXISTS imdb_ratings (
    imdb_id    TEXT PRIMARY KEY COLLATE NOCASE,
    rating     REAL NOT NULL,
    votes      INTEGER,
    updated_at INTEGER DEFAULT (strftime('%s','now'))
);
CREATE TABLE IF NOT EXISTS imdb_nfo_pending (
    kind        TEXT NOT NULL,              -- movie | show
    item_id     INTEGER NOT NULL,
    imdb_id     TEXT NOT NULL,
    add_id      INTEGER DEFAULT 0,          -- the .nfo has no IMDb id yet (found on TMDb)
    prefer_imdb INTEGER DEFAULT 1,
    PRIMARY KEY (kind, item_id)
);
-- 5.4.0: actors and directors as TMDb knows them, by their name in the library
-- (see People); data is null when TMDb doesn't know them
CREATE TABLE IF NOT EXISTS people_tmdb (
    name       TEXT PRIMARY KEY COLLATE NOCASE,
    tmdb_id    INTEGER DEFAULT 0,
    data       TEXT,
    fetched_at INTEGER DEFAULT (strftime('%s','now'))
);
-- 5.4.1: awards from Wikidata (see Awards), by IMDb id (nm... a person, tt... a film)
CREATE TABLE IF NOT EXISTS awards_wikidata (
    imdb_id    TEXT PRIMARY KEY,
    data       TEXT,
    fetched_at INTEGER DEFAULT (strftime('%s','now'))
);
-- 5.4.0: films you want and don't have yet (added from an actor's or director's page)
CREATE TABLE IF NOT EXISTS wishlist (
    tmdb_id        INTEGER PRIMARY KEY,
    title          TEXT NOT NULL,
    original_title TEXT,
    release_date   TEXT,
    poster_path    TEXT,
    added_from     TEXT,                    -- whose page it was added on
    added_at       INTEGER                  -- Unix milliseconds, so films added together keep their order
);
");
        // Titles fetched before 4.6.0: the ones with a fetched poster or fanart (a
        // fetched actor photo is shared by every film with that actor, so it
        // doesn't say which movie was fetched; a show's cast rarely overlaps).
        var fetchedKey = "_migration_fetched_v460";
        if (GetPref(fetchedKey) != "done")
        {
            Exec(@"UPDATE movies SET fetched_at=strftime('%s','now')
                    WHERE fetched_at IS NULL AND archived_at IS NULL AND volume_serial != '__archive__'
                      AND (local_poster LIKE 'manual_posters/%' OR local_fanart LIKE 'manual_fanart/%')");
            Exec(@"UPDATE tv_shows SET fetched_at=strftime('%s','now')
                    WHERE fetched_at IS NULL
                      AND (local_poster LIKE 'manual_posters/%' OR local_fanart LIKE 'manual_fanart/%'
                           OR EXISTS (SELECT 1 FROM tv_show_actors sa JOIN actors a ON a.id=sa.actor_id
                                       WHERE sa.show_id=tv_shows.id AND a.thumb LIKE 'manual_actors/%'))");
            SetPref(fetchedKey, "done");
        }

        // Read them once from the cached .nfo copies, so no rescan is needed.
        var nfoExtrasKey = "_migration_nfo_extras_v460";
        if (GetPref(nfoExtrasKey) != "done")
        {
            try { RecomputeNfoExtras(); SetPref(nfoExtrasKey, "done"); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"nfo extras v4.6.0 skipped: {ex.Message}");
            }
        }

        // v4.7.0: user ratings already in the .nfo files, read once from the cached
        // copies; and "NONE", tinyMediaManager's word for no edition, isn't one.
        var userRatingKey = "_migration_user_rating_v470";
        if (GetPref(userRatingKey) != "done")
        {
            try
            {
                Exec("UPDATE movies SET edition=NULL WHERE UPPER(TRIM(edition))='NONE'");
                ReadUserRatings();
                SetPref(userRatingKey, "done");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"user ratings v4.7.0 skipped: {ex.Message}");
            }
        }

        // 5.3.2: notes (<user_note>) and shows' play counts already in the .nfo
        // files, read once from the cached copies
        var nfoNoteKey = "_migration_nfo_note_v532";
        if (GetPref(nfoNoteKey) != "done")
        {
            try
            {
                ReadNfoNotesAndShowPlays();
                SetPref(nfoNoteKey, "done");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"nfo notes 5.3.2 skipped: {ex.Message}");
            }
        }

        // 5.3.2 (CLE #4): movies an .nfo already calls watched, read once from the cached copies
        var nfoWatchedKey = "_migration_nfo_watched_v532";
        if (GetPref(nfoWatchedKey) != "done")
        {
            try
            {
                ReadNfoWatched();
                SetPref(nfoWatchedKey, "done");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"nfo watched 5.3.2 skipped: {ex.Message}");
            }
        }

        // Create indexes for performance
        CreateIndexes();
    }

    /// <summary>
    /// v4.7.0 one-shot: the user rating of every movie and show whose cached
    /// .nfo has one (only those are parsed).
    /// </summary>
    private void ReadUserRatings()
    {
        var found = new List<(string Table, int Id, double Rating)>();
        foreach (var (table, show) in new[] { ("movies", false), ("tv_shows", true) })
        {
            var rows = new List<(int Id, string Nfo)>();
            using (var sel = _conn.CreateCommand())
            {
                sel.CommandText = $"SELECT id, local_nfo FROM {table} WHERE local_nfo IS NOT NULL";
                using var r = sel.ExecuteReader();
                while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
            }
            foreach (var (id, nfoRel) in rows)
            {
                var path = Path.Combine(_dataDir, nfoRel);
                string text;
                try { text = File.ReadAllText(path); } catch { continue; }
                if (!text.Contains("<userrating", StringComparison.OrdinalIgnoreCase)) continue;
                var rating = show ? NfoParser.ParseTvShow(path)?.UserRating : NfoParser.Parse(path)?.UserRating;
                if (rating != null) found.Add((table, id, rating.Value));
            }
        }
        if (found.Count == 0) return;
        using var tx = _conn.BeginTransaction();
        foreach (var (table, id, rating) in found)
        {
            using var upd = _conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = $"UPDATE {table} SET user_rating=@r WHERE id=@id";
            upd.Parameters.AddWithValue("@r", rating);
            upd.Parameters.AddWithValue("@id", id);
            upd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 5.3.2 one-shot: the &lt;user_note&gt; of every movie and show whose cached .nfo
    /// has one, and a show's &lt;playcount&gt; (only those files are parsed).
    /// </summary>
    private void ReadNfoNotesAndShowPlays()
    {
        var notes = new List<(string Table, int Id, string Note)>();
        var plays = new List<(int Id, int Count)>();
        foreach (var (table, show) in new[] { ("movies", false), ("tv_shows", true) })
        {
            var rows = new List<(int Id, string Nfo)>();
            using (var sel = _conn.CreateCommand())
            {
                sel.CommandText = $"SELECT id, local_nfo FROM {table} WHERE local_nfo IS NOT NULL";
                using var r = sel.ExecuteReader();
                while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
            }
            foreach (var (id, nfoRel) in rows)
            {
                var path = Path.Combine(_dataDir, nfoRel);
                string text;
                try { text = File.ReadAllText(path); } catch { continue; }
                var hasNote = text.Contains("<user_note", StringComparison.OrdinalIgnoreCase);
                var hasPlays = show && text.Contains("<playcount", StringComparison.OrdinalIgnoreCase);
                if (!hasNote && !hasPlays) continue;
                if (show)
                {
                    var s = NfoParser.ParseTvShow(path);
                    if (s?.NfoNote != null) notes.Add((table, id, s.NfoNote));
                    if (s?.PlayCount is > 0) plays.Add((id, s.PlayCount.Value));
                }
                else if (NfoParser.Parse(path)?.NfoNote is { } note) notes.Add((table, id, note));
            }
        }
        if (notes.Count == 0 && plays.Count == 0) return;
        using var tx = _conn.BeginTransaction();
        foreach (var (table, id, note) in notes)
        {
            using var upd = _conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = $"UPDATE {table} SET nfo_note=@n WHERE id=@id";
            upd.Parameters.AddWithValue("@n", note);
            upd.Parameters.AddWithValue("@id", id);
            upd.ExecuteNonQuery();
        }
        foreach (var (id, count) in plays) RaiseShowPlayCount(_conn, tx, id, count);
        tx.Commit();
    }

    // <watched>true, or a play count from 1 up; only files that have one are parsed
    private static readonly System.Text.RegularExpressions.Regex NfoSaysWatched =
        new(@"<watched>\s*true|<playcount>\s*0*[1-9]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// 5.3.2 one-shot: movies not watched here whose cached .nfo says watched
    /// (tinyMediaManager's &lt;watched&gt;, or any plays, as Kodi counts them).
    /// </summary>
    private void ReadNfoWatched()
    {
        var rows = new List<(int Id, string Nfo)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, local_nfo FROM movies WHERE local_nfo IS NOT NULL AND COALESCE(is_watched, 0)=0";
            using var r = sel.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
        }
        var watched = new List<int>();
        foreach (var (id, nfoRel) in rows)
        {
            var path = Path.Combine(_dataDir, nfoRel);
            string text;
            try { text = File.ReadAllText(path); } catch { continue; }
            if (NfoSaysWatched.IsMatch(text) && NfoParser.Parse(path)?.CountsAsWatched == true) watched.Add(id);
        }
        if (watched.Count == 0) return;
        using var tx = _conn.BeginTransaction();
        foreach (var id in watched) MarkWatchedFromNfo(_conn, tx, id);
        tx.Commit();
    }

    /// <summary>
    /// v4.6.0 one-shot: edition, every studio and country, and the .nfo's tags
    /// for movies; the new show fields for TV shows. A movie's cached .nfo is
    /// only parsed when its text has one of them (a full re-read took about 3 s
    /// on a 4,000-movie library, see RecomputeMainRatings).
    /// </summary>
    private void RecomputeNfoExtras()
    {
        var movies = new List<(int id, string nfoRel)>();
        var shows = new List<(int id, string nfoRel)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, local_nfo FROM movies WHERE local_nfo IS NOT NULL";
            using var r = sel.ExecuteReader();
            while (r.Read()) movies.Add((r.GetInt32(0), r.GetString(1)));
        }
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, local_nfo FROM tv_shows WHERE local_nfo IS NOT NULL";
            using var r = sel.ExecuteReader();
            while (r.Read()) shows.Add((r.GetInt32(0), r.GetString(1)));
        }
        if (movies.Count == 0 && shows.Count == 0) return;

        var tagCache = LoadTagCache(_conn, null);
        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var (id, nfoRel) in movies)
            {
                var path = Path.Combine(_dataDir, nfoRel);
                string text;
                try { text = File.ReadAllText(path); } catch { continue; }
                bool worth = text.Contains("<edition", StringComparison.OrdinalIgnoreCase)
                          || text.Contains("<tag>", StringComparison.OrdinalIgnoreCase)
                          || Occurrences(text, "<studio>") > 1
                          || Occurrences(text, "<country>") > 1;
                if (!worth) continue;
                var p = NfoParser.Parse(path);
                if (p == null) continue;
                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE movies SET edition=@ed, studios=@sts, countries=@cts WHERE id=@id";
                    upd.Parameters.AddWithValue("@id", id);
                    upd.Parameters.AddWithValue("@ed", (object?)p.Edition ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@sts", (object?)JoinLines(p.Studios) ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@cts", (object?)JoinLines(p.Countries) ?? DBNull.Value);
                    upd.ExecuteNonQuery();
                }
                WriteNfoTags(_conn, tx, "movie_nfo_tags", "movie_id", id, p.Tags, tagCache);
            }

            foreach (var (id, nfoRel) in shows)
            {
                var path = Path.Combine(_dataDir, nfoRel);
                if (!File.Exists(path)) continue;
                var s = NfoParser.ParseTvShow(path);
                if (s == null) continue;
                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = @"UPDATE tv_shows SET tagline=COALESCE(@tg,tagline), runtime=COALESCE(@ru,runtime),
                        studios=COALESCE(@sts,studios), countries=COALESCE(@cts,countries),
                        creators=COALESCE(@cr,creators) WHERE id=@id";
                    BindShowExtras(upd, s);
                    upd.Parameters.AddWithValue("@id", id);
                    upd.ExecuteNonQuery();
                }
                WriteShowRatings(_conn, tx, id, s.Ratings);
                WriteNfoTags(_conn, tx, "tv_show_nfo_tags", "show_id", id, s.Tags, tagCache);
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    private static int Occurrences(string text, string what)
    {
        int n = 0;
        for (int i = text.IndexOf(what, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(what, i + what.Length, StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    // ── v4.6.0: shared with the scanner ─────────────────────────────────────

    /// <summary>A list as one column (one value per line), or null when empty.</summary>
    internal static string? JoinLines(IReadOnlyCollection<string> values)
        => values.Count == 0 ? null : string.Join("\n", values);

    internal static List<string> SplitLines(string? joined)
        => string.IsNullOrEmpty(joined) ? new List<string>()
           : joined.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Binds @tg @ru @sts @cts @cr, the show fields new in v4.6.0.</summary>
    internal static void BindShowExtras(SqliteCommand cmd, ParsedTvShow s)
    {
        cmd.Parameters.AddWithValue("@ur", (object?)s.UserRating ?? DBNull.Value);   // v4.7.0
        cmd.Parameters.AddWithValue("@nn", (object?)s.NfoNote ?? DBNull.Value);      // 5.3.2
        cmd.Parameters.AddWithValue("@tg", (object?)s.Tagline ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ru", (object?)s.Runtime ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sts", (object?)JoinLines(s.Studios) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cts", (object?)JoinLines(s.Countries) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cr", (object?)JoinLines(s.Creators) ?? DBNull.Value);
    }

    /// <summary>Tag name (lower case) → id, for <see cref="WriteNfoTags"/>.</summary>
    internal static Dictionary<string, int> LoadTagCache(SqliteConnection conn, SqliteTransaction? tx)
    {
        var cache = new Dictionary<string, int>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, name FROM tags";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cache[r.GetString(1).Trim().ToLowerInvariant()] = r.GetInt32(0);
        return cache;
    }

    /// <summary>
    /// Replaces a movie's or show's .nfo tags (table movie_nfo_tags or
    /// tv_show_nfo_tags). A tag the .nfo no longer has, that nothing else uses
    /// any more, is deleted so it leaves the sidebar.
    /// </summary>
    internal static void WriteNfoTags(SqliteConnection conn, SqliteTransaction tx, string table, string idCol,
        int id, IReadOnlyList<string> tags, Dictionary<string, int> cache)
    {
        SqliteCommand Cmd(string sql)
        {
            var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.Parameters.AddWithValue("@id", id);
            return c;
        }

        var before = new List<int>();
        using (var sel = Cmd($"SELECT tag_id FROM {table} WHERE {idCol}=@id"))
        using (var r = sel.ExecuteReader())
            while (r.Read()) before.Add(r.GetInt32(0));
        using (var del = Cmd($"DELETE FROM {table} WHERE {idCol}=@id")) del.ExecuteNonQuery();

        var now = new HashSet<int>();
        foreach (var raw in tags)
        {
            var name = raw.Trim();
            if (name.Length == 0) continue;
            var key = name.ToLowerInvariant();
            if (!cache.TryGetValue(key, out var tagId))
            {
                using var ins = Cmd("INSERT INTO tags(name) VALUES(@n) RETURNING id");
                ins.Parameters.AddWithValue("@n", name);
                tagId = Convert.ToInt32(ins.ExecuteScalar());
                cache[key] = tagId;
            }
            if (!now.Add(tagId)) continue;
            using var link = Cmd($"INSERT OR IGNORE INTO {table}({idCol}, tag_id) VALUES(@id, @t)");
            link.Parameters.AddWithValue("@t", tagId);
            link.ExecuteNonQuery();
        }

        foreach (var gone in before.Where(t => !now.Contains(t)))
        {
            using var drop = Cmd(@"DELETE FROM tags WHERE id=@t
                AND NOT EXISTS (SELECT 1 FROM movie_tags       WHERE tag_id=@t)
                AND NOT EXISTS (SELECT 1 FROM tv_show_tags     WHERE tag_id=@t)
                AND NOT EXISTS (SELECT 1 FROM movie_nfo_tags   WHERE tag_id=@t)
                AND NOT EXISTS (SELECT 1 FROM tv_show_nfo_tags WHERE tag_id=@t)");
            drop.Parameters.AddWithValue("@t", gone);
            if (drop.ExecuteNonQuery() > 0)
                foreach (var k in cache.Where(kv => kv.Value == gone).Select(kv => kv.Key).ToList()) cache.Remove(k);
        }
    }

    /// <summary>Replaces a show's per-source ratings; an .nfo without any keeps them.</summary>
    internal static void WriteShowRatings(SqliteConnection conn, SqliteTransaction tx, int showId,
        IReadOnlyList<ParsedRating> ratings)
    {
        if (ratings.Count == 0) return;
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM tv_show_ratings WHERE show_id=@id";
            del.Parameters.AddWithValue("@id", showId);
            del.ExecuteNonQuery();
        }
        foreach (var rt in ratings)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR REPLACE INTO tv_show_ratings VALUES (@s,@src,@v,@vt)";
            ins.Parameters.AddWithValue("@s", showId);
            ins.Parameters.AddWithValue("@src", string.IsNullOrEmpty(rt.Source) ? "unknown" : rt.Source);
            ins.Parameters.AddWithValue("@v", rt.Value);
            ins.Parameters.AddWithValue("@vt", (object?)rt.Votes ?? DBNull.Value);
            ins.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Dedupe + normalize a name table. Order matters:
    ///   1. Read every row, normalize its name in memory.
    ///   2. Group by normalized name; pick MIN(id) as keeper per group.
    ///   3. Merge join rows from other ids → keeper, then delete the other rows.
    ///   4. UPDATE keepers to the normalized form (now safe — no collisions left).
    ///
    /// Doing it in this order matters because the name column has a UNIQUE
    /// constraint. If we tried to TRIM in place first, "Tom Hanks " collapsing
    /// to "Tom Hanks" would collide with an existing "Tom Hanks" row and throw,
    /// killing DB construction and bricking the app at launch (this was the
    /// v1.9.2 first-cut bug).
    /// </summary>

    /// <summary>
    /// One-shot v2.1.0 fix for genre rows that contain multiple genres in
    /// one string (e.g. "Action / Adventure / Sci-Fi") plus alias drift
    /// (Science Fiction → Sci-Fi). For every offender, splits into separate
    /// canonical names, repoints movie_genres links to the canonical rows,
    /// then deletes the original multi-genre row.
    /// </summary>
    /// <summary>
    /// Walks every movie's cached .nfo file, re-parses it for sets only via
    /// the broadened NfoParser, and rebuilds movie_sets linkage. Used as a
    /// one-shot v2.1.1 migration so users don't need to do a full rescan to
    /// pick up collections their nfos always had (in formats we didn't read).
    /// </summary>
    private void RecomputeAllSetsFromNfos()
    {
        // Snapshot (movie_id, nfo_path) pairs
        var movies = new List<(int id, string nfoRel)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, local_nfo FROM movies WHERE local_nfo IS NOT NULL AND is_missing=0";
            using var r = sel.ExecuteReader();
            while (r.Read())
                movies.Add((r.GetInt32(0), r.GetString(1)));
        }
        if (movies.Count == 0) return;

        // Cache existing set names → ids (case-insensitive)
        var setCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, name FROM sets";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var nm = r.GetString(1).Trim();
                if (nm.Length > 0) setCache[nm] = r.GetInt32(0);
            }
        }

        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var (movieId, nfoRel) in movies)
            {
                var nfoPath = Path.Combine(_dataDir, nfoRel);
                if (!File.Exists(nfoPath)) continue;

                ParsedMovie? parsed;
                try { parsed = NfoParser.Parse(nfoPath); }
                catch { continue; }
                if (parsed == null) continue;

                // Drop existing links, re-insert from the re-parsed list
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM movie_sets WHERE movie_id=@m";
                    del.Parameters.AddWithValue("@m", movieId);
                    del.ExecuteNonQuery();
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in parsed.Sets)
                {
                    var name = (raw ?? "").Trim();
                    if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;

                    if (!setCache.TryGetValue(name, out var setId))
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = "INSERT INTO sets (name) VALUES (@n); SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@n", name);
                        setId = Convert.ToInt32(ins.ExecuteScalar());
                        setCache[name] = setId;
                    }

                    using var link = _conn.CreateCommand();
                    link.Transaction = tx;
                    link.CommandText = "INSERT OR IGNORE INTO movie_sets VALUES (@m, @s)";
                    link.Parameters.AddWithValue("@m", movieId);
                    link.Parameters.AddWithValue("@s", setId);
                    link.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// v2.2 one-shot: walks every cached .nfo and refreshes the new fields
    /// (stream details, multi-source ratings, writers, trailer) without
    /// touching artwork or other already-correct metadata.
    /// </summary>
    private void RecomputeRichNfoFields()
    {
        var rows = new List<(int id, string nfoRel, string? videoRel, string letter, string serial)>();
        var connected = GetConnectedDrives();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = @"SELECT id, local_nfo, video_file_rel_path, volume_serial
                                FROM movies WHERE local_nfo IS NOT NULL AND is_missing=0";
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                var serial = r.GetString(3);
                connected.TryGetValue(serial, out var letter);
                rows.Add((r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), letter ?? "", serial));
            }
        }
        if (rows.Count == 0) return;

        var writerCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var preload = _conn.CreateCommand();
            preload.CommandText = "SELECT id, name FROM writers";
            using var r = preload.ExecuteReader();
            while (r.Read()) writerCache[r.GetString(1)] = r.GetInt32(0);
        }
        catch { }

        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var row in rows)
            {
                var nfoPath = Path.Combine(_dataDir, row.nfoRel);
                if (!File.Exists(nfoPath)) continue;

                ParsedMovie? p;
                try { p = NfoParser.Parse(nfoPath); }
                catch { continue; }
                if (p == null) continue;

                var sd = p.Stream;

                // Update stream + trailer columns
                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = @"UPDATE movies SET
                        trailer=@tr,
                        video_width=@vw, video_height=@vh, video_codec=@vc, video_aspect=@va,
                        hdr_type=@hdr, audio_codec=@ac, audio_channels=@ach,
                        audio_languages=@al, subtitle_languages=@sl, duration_seconds=@dur
                        WHERE id=@id";
                    upd.Parameters.AddWithValue("@id", row.id);
                    upd.Parameters.AddWithValue("@tr",  (object?)p.Trailer ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@vw",  (object?)sd?.VideoWidth        ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@vh",  (object?)sd?.VideoHeight       ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@vc",  (object?)sd?.VideoCodec        ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@va",  (object?)sd?.VideoAspect       ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@hdr", (object?)sd?.HdrType           ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@ac",  (object?)sd?.AudioCodec        ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@ach", (object?)sd?.AudioChannels     ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@al",  (object?)sd?.AudioLanguages    ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@sl",  (object?)sd?.SubtitleLanguages ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@dur", (object?)sd?.DurationSeconds   ?? DBNull.Value);
                    upd.ExecuteNonQuery();
                }

                // File size + container — only if drive online + file present
                if (!string.IsNullOrEmpty(row.letter) && row.videoRel != null)
                {
                    var full = Path.Combine($"{row.letter}:\\", row.videoRel.Replace('/', '\\'));
                    if (File.Exists(full))
                    {
                        long size = 0;
                        try { size = new FileInfo(full).Length; } catch { }
                        var ext = Path.GetExtension(full).TrimStart('.').ToLowerInvariant();
                        using var upd = _conn.CreateCommand();
                        upd.Transaction = tx;
                        upd.CommandText = "UPDATE movies SET file_size_bytes=@s, container_ext=@x WHERE id=@id";
                        upd.Parameters.AddWithValue("@s", size);
                        upd.Parameters.AddWithValue("@x", ext);
                        upd.Parameters.AddWithValue("@id", row.id);
                        upd.ExecuteNonQuery();
                    }
                }

                // Ratings — rebuild
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM movie_ratings WHERE movie_id=@id";
                    del.Parameters.AddWithValue("@id", row.id);
                    del.ExecuteNonQuery();
                }
                foreach (var rt in p.Ratings)
                {
                    using var ins = _conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT OR REPLACE INTO movie_ratings VALUES (@m,@s,@v,@vt)";
                    ins.Parameters.AddWithValue("@m", row.id);
                    ins.Parameters.AddWithValue("@s", rt.Source);
                    ins.Parameters.AddWithValue("@v", rt.Value);
                    ins.Parameters.AddWithValue("@vt", (object?)rt.Votes ?? DBNull.Value);
                    ins.ExecuteNonQuery();
                }

                // Writers — rebuild
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM movie_writers WHERE movie_id=@id";
                    del.Parameters.AddWithValue("@id", row.id);
                    del.ExecuteNonQuery();
                }
                foreach (var name in p.Writers)
                {
                    var clean = name.Trim();
                    if (clean.Length == 0) continue;
                    if (!writerCache.TryGetValue(clean, out var wid))
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = "INSERT INTO writers (name) VALUES (@n); SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@n", clean);
                        wid = Convert.ToInt32(ins.ExecuteScalar());
                        writerCache[clean] = wid;
                    }
                    using var link = _conn.CreateCommand();
                    link.Transaction = tx;
                    link.CommandText = "INSERT OR IGNORE INTO movie_writers VALUES (@m,@w)";
                    link.Parameters.AddWithValue("@m", row.id);
                    link.Parameters.AddWithValue("@w", wid);
                    link.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// v4.5.1 one-shot: take the main rating and the per-source values again (see
    /// NfoParser) from the cached .nfo of the movies where they can change: more
    /// than one source, or a value that isn't out of 10 (re-reading every .nfo
    /// took about 3 s at start-up on a 4,000-movie library).
    /// </summary>
    private void RecomputeMainRatings()
    {
        var rows = new List<(int id, string nfoRel)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = @"SELECT id, local_nfo FROM movies WHERE local_nfo IS NOT NULL
                                AND id IN (SELECT movie_id FROM movie_ratings GROUP BY movie_id
                                           HAVING COUNT(*) > 1 OR MAX(value) > 10)";
            using var r = sel.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
        }
        if (rows.Count == 0) return;

        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var row in rows)
            {
                var nfoPath = Path.Combine(_dataDir, row.nfoRel);
                if (!File.Exists(nfoPath)) continue;
                var p = NfoParser.Parse(nfoPath);
                if (p == null || p.Ratings.Count == 0) continue;

                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE movies SET rating=@ra, votes=@vo WHERE id=@id";
                    upd.Parameters.AddWithValue("@id", row.id);
                    upd.Parameters.AddWithValue("@ra", (object?)p.Rating ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@vo", (object?)p.Votes ?? DBNull.Value);
                    upd.ExecuteNonQuery();
                }
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM movie_ratings WHERE movie_id=@id";
                    del.Parameters.AddWithValue("@id", row.id);
                    del.ExecuteNonQuery();
                }
                foreach (var rt in p.Ratings)
                {
                    using var ins = _conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT OR REPLACE INTO movie_ratings VALUES (@m,@s,@v,@vt)";
                    ins.Parameters.AddWithValue("@m", row.id);
                    ins.Parameters.AddWithValue("@s", rt.Source);
                    ins.Parameters.AddWithValue("@v", rt.Value);
                    ins.Parameters.AddWithValue("@vt", (object?)rt.Votes ?? DBNull.Value);
                    ins.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    private void SplitAndAliasGenresMigration()
    {
        // Shared map — single source of truth for alias folding.
        var aliases = GenreAliases.Map;
        static string CanonicalSeg(string s)
        {
            var n = s.Trim();
            n = System.Text.RegularExpressions.Regex.Replace(n, @"\s+", " ");
            return n;
        }

        var rows = new List<(int id, string name)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id, name FROM genres";
            using var r = sel.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
        }

        var canon = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in rows) canon[name] = id;

        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var (id, name) in rows)
            {
                var parts = name.Split(new[] { '/', ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(CanonicalSeg)
                                .Where(s => s.Length > 0)
                                .Select(s => aliases.TryGetValue(s, out var c) ? c : s)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();

                if (parts.Count == 1 && string.Equals(parts[0], name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (parts.Count == 0) continue;

                var partIds = new List<int>();
                foreach (var part in parts)
                {
                    if (!canon.TryGetValue(part, out var pid))
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = "INSERT INTO genres (name) VALUES (@n); SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@n", part);
                        pid = Convert.ToInt32(ins.ExecuteScalar());
                        canon[part] = pid;
                    }
                    if (pid != id) partIds.Add(pid);
                }
                if (partIds.Count == 0) continue;

                var linkedMovies = new List<int>();
                using (var s2 = _conn.CreateCommand())
                {
                    s2.Transaction = tx;
                    s2.CommandText = "SELECT movie_id FROM movie_genres WHERE genre_id=@id";
                    s2.Parameters.AddWithValue("@id", id);
                    using var rr = s2.ExecuteReader();
                    while (rr.Read()) linkedMovies.Add(rr.GetInt32(0));
                }
                foreach (var mid in linkedMovies)
                    foreach (var pid in partIds)
                    {
                        using var link = _conn.CreateCommand();
                        link.Transaction = tx;
                        link.CommandText = "INSERT OR IGNORE INTO movie_genres VALUES (@m, @g)";
                        link.Parameters.AddWithValue("@m", mid);
                        link.Parameters.AddWithValue("@g", pid);
                        link.ExecuteNonQuery();
                    }

                using (var del1 = _conn.CreateCommand())
                {
                    del1.Transaction = tx;
                    del1.CommandText = "DELETE FROM movie_genres WHERE genre_id=@id";
                    del1.Parameters.AddWithValue("@id", id);
                    del1.ExecuteNonQuery();
                }
                using (var del2 = _conn.CreateCommand())
                {
                    del2.Transaction = tx;
                    del2.CommandText = "DELETE FROM genres WHERE id=@id";
                    del2.Parameters.AddWithValue("@id", id);
                    del2.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    private void NormalizeAndMergeNames(string nameTable, string joinTable, string fkCol)
    {
        // 1. Snapshot all rows
        var rows = new List<(int id, string raw)>();
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = $"SELECT id, name FROM {nameTable}";
            using var r = sel.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)));
        }

        // 2. Group by normalized lowercase name
        static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool prevWhite = false;
            foreach (var ch in s)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevWhite && sb.Length > 0) sb.Append(' ');
                    prevWhite = true;
                }
                else { sb.Append(ch); prevWhite = false; }
            }
            while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
            return sb.ToString();
        }

        var groups = new Dictionary<string, List<(int id, string raw)>>();
        foreach (var row in rows)
        {
            var key = Normalize(row.raw).ToLowerInvariant();
            if (string.IsNullOrEmpty(key)) continue;
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new();
            list.Add(row);
        }

        // 3 + 4. One transaction for the whole table — large libraries can
        // produce thousands of UPDATEs, doing it in one tx is much faster
        // than per-row commits and either succeeds whole or rolls back.
        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var (key, list) in groups)
            {
                if (list.Count == 0) continue;
                // Keeper = lowest id; rest are duplicates
                list.Sort((a, b) => a.id.CompareTo(b.id));
                var keepId = list[0].id;
                var normalizedDisplay = Normalize(list[0].raw);

                for (int i = 1; i < list.Count; i++)
                {
                    var dupId = list[i].id;
                    // Repoint join rows to the keeper, ignoring those that
                    // would collide on (movie_id, fk) primary key — those
                    // are the same association via different ids and one
                    // row is enough.
                    using (var upd = _conn.CreateCommand())
                    {
                        upd.Transaction = tx;
                        upd.CommandText = $"UPDATE OR IGNORE {joinTable} SET {fkCol}=@k WHERE {fkCol}=@d";
                        upd.Parameters.AddWithValue("@k", keepId);
                        upd.Parameters.AddWithValue("@d", dupId);
                        upd.ExecuteNonQuery();
                    }
                    using (var del = _conn.CreateCommand())
                    {
                        del.Transaction = tx;
                        del.CommandText = $"DELETE FROM {joinTable} WHERE {fkCol}=@d";
                        del.Parameters.AddWithValue("@d", dupId);
                        del.ExecuteNonQuery();
                    }
                    using (var delName = _conn.CreateCommand())
                    {
                        delName.Transaction = tx;
                        delName.CommandText = $"DELETE FROM {nameTable} WHERE id=@d";
                        delName.Parameters.AddWithValue("@d", dupId);
                        delName.ExecuteNonQuery();
                    }
                }

                // Now safely update the keeper to its normalized display form
                // (no more collisions possible — duplicates are gone).
                if (normalizedDisplay != list[0].raw)
                {
                    using var updName = _conn.CreateCommand();
                    updName.Transaction = tx;
                    updName.CommandText = $"UPDATE {nameTable} SET name=@n WHERE id=@id";
                    updName.Parameters.AddWithValue("@n", normalizedDisplay);
                    updName.Parameters.AddWithValue("@id", keepId);
                    updName.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    private void CreateIndexes()
    {
        Exec(@"
CREATE INDEX IF NOT EXISTS idx_movies_title ON movies(title);
CREATE INDEX IF NOT EXISTS idx_movies_sort_title ON movies(sort_title);
CREATE INDEX IF NOT EXISTS idx_movies_year ON movies(year);
CREATE INDEX IF NOT EXISTS idx_movies_volume ON movies(volume_serial);
CREATE INDEX IF NOT EXISTS idx_movies_date_added ON movies(date_added DESC);
CREATE INDEX IF NOT EXISTS idx_movie_genres_genre_id ON movie_genres(genre_id);
CREATE INDEX IF NOT EXISTS idx_movie_genres_movie_id ON movie_genres(movie_id);
CREATE INDEX IF NOT EXISTS idx_movie_directors_director_id ON movie_directors(director_id);
CREATE INDEX IF NOT EXISTS idx_watchlist ON movies(is_watchlist) WHERE is_watchlist = 1;
CREATE INDEX IF NOT EXISTS idx_favorite ON movies(is_favorite) WHERE is_favorite = 1;
CREATE INDEX IF NOT EXISTS idx_watched ON movies(is_watched) WHERE is_watched = 1;
CREATE INDEX IF NOT EXISTS idx_last_played ON movies(last_played_at) WHERE last_played_at > 0;
CREATE INDEX IF NOT EXISTS idx_user_list_movies_movie ON user_list_movies(movie_id);
CREATE INDEX IF NOT EXISTS idx_user_list_movies_list ON user_list_movies(list_id);
-- v2.9 — TV ordering, tag reverse-lookup, episode last-played
CREATE INDEX IF NOT EXISTS idx_tv_shows_sort_title ON tv_shows(sort_title);
CREATE INDEX IF NOT EXISTS idx_tv_episodes_last_played ON tv_episodes(last_played_at) WHERE last_played_at > 0;
CREATE INDEX IF NOT EXISTS idx_movie_tags_tag ON movie_tags(tag_id);
CREATE INDEX IF NOT EXISTS idx_tv_show_tags_tag ON tv_show_tags(tag_id);
        ");
    }

    // ── Drives ───────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.DriveInfo> GetDrives()
    {
        var list = new List<Models.DriveInfo>();
        // 5.5.5: the drives as last asked (at start-up, a drive plugged in or out, the Drives page),
        // not asked again: this runs on every sidebar refresh with the database locked, and asking
        // the drives here held every database call meanwhile (a movie's window opened blank for seconds)
        var connected = s_lastConnected ?? GetConnectedDrives();

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT d.volume_serial, d.label, d.last_seen_letter, d.movie_root_relative,
                   COUNT(m.id) as movie_count,
                   SUM(CASE WHEN m.is_missing=1 THEN 1 ELSE 0 END) as missing_count
            FROM drives d
            LEFT JOIN movies m ON m.volume_serial = d.volume_serial AND m.archived_at IS NULL
            WHERE d.volume_serial != '__archive__'
            GROUP BY d.volume_serial";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(0);
            var letter = connected.TryGetValue(serial, out var l) ? l : null;
            list.Add(new Models.DriveInfo
            {
                VolumeSerial = serial,
                Label = r.GetString(1),
                LastSeenLetter = r.IsDBNull(2) ? null : r.GetString(2),
                MovieRootRelative = r.IsDBNull(3) ? "Movies" : r.GetString(3),
                IsConnected = letter != null,
                CurrentLetter = letter,
                MovieCount = r.IsDBNull(4) ? 0 : r.GetInt32(4),
                MissingCount = r.IsDBNull(5) ? 0 : r.GetInt32(5),
            });
        }
        r.Close();
        // v2.8 — TV show count per drive (separate query; cheap).
        var tvCounts = new Dictionary<string, (int All, int Missing)>();
        using (var tc = _conn.CreateCommand())
        {
            tc.CommandText = @"SELECT volume_serial, COUNT(*), SUM(CASE WHEN is_missing=1 THEN 1 ELSE 0 END)
                               FROM tv_shows WHERE archived_at IS NULL GROUP BY volume_serial";
            using var tr = tc.ExecuteReader();
            while (tr.Read()) tvCounts[tr.GetString(0)] = (tr.GetInt32(1), tr.GetInt32(2));
        }
        foreach (var d in list)
        {
            if (tvCounts.TryGetValue(d.VolumeSerial, out var n))
            {
                d.TvShowCount = n.All;
                d.MissingCount += n.Missing;   // v4.7.0: Review takes missing shows too
            }
            d.Folders = GetDriveRoots(d.VolumeSerial);
        }
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.DriveRoot> GetDriveRoots(string serial)
    {
        var list = new List<Models.DriveRoot>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, volume_serial, root_path FROM drive_roots WHERE volume_serial=@s ORDER BY root_path";
        cmd.Parameters.AddWithValue("@s", serial);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Models.DriveRoot
            {
                Id = r.GetInt32(0),
                VolumeSerial = r.GetString(1),
                RootPath = r.GetString(2),
            });
        }
        return list;
    }

    /// <summary>
    /// Delete movies whose folder_rel_path isn't under any of the drive's
    /// configured drive_roots. Used to undo the v1.9.2 "Refresh changes"
    /// bug that walked the whole drive and inserted episode .nfo files as
    /// fake movies. Returns count deleted. Also clears their cached artwork.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int RemoveMoviesOutsideDriveRoots(string serial)
    {
        var roots = GetDriveRoots(serial);
        if (roots.Count == 0) return 0;

        // Build the "keep" predicate
        var keepParts = new List<string>();
        var pars = new List<(string name, string val)>();
        for (int i = 0; i < roots.Count; i++)
        {
            var r = roots[i].RootPath ?? "";
            // Empty root_path means "whole drive" — match everything, nothing to remove
            if (string.IsNullOrEmpty(r)) return 0;
            keepParts.Add($"(folder_rel_path = @r{i} OR folder_rel_path LIKE @p{i})");
            pars.Add(($"@r{i}", r));
            pars.Add(($"@p{i}", r + "/%"));
        }
        var keepSql = string.Join(" OR ", keepParts);

        // First, collect cached artwork paths so we can clean them up
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = $"SELECT local_poster, local_fanart, local_nfo FROM movies WHERE volume_serial=@s AND archived_at IS NULL AND NOT ({keepSql})";
            sel.Parameters.AddWithValue("@s", serial);
            foreach (var (n, v) in pars) sel.Parameters.AddWithValue(n, v);
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                for (int i = 0; i < 3; i++)
                {
                    if (!r.IsDBNull(i))
                    {
                        var p = Path.Combine(_dataDir, r.GetString(i));
                        if (File.Exists(p)) try { File.Delete(p); } catch { }
                    }
                }
            }
        }

        using var del = _conn.CreateCommand();
        del.CommandText = $"DELETE FROM movies WHERE volume_serial=@s AND archived_at IS NULL AND NOT ({keepSql})";
        del.Parameters.AddWithValue("@s", serial);
        foreach (var (n, v) in pars) del.Parameters.AddWithValue(n, v);
        return del.ExecuteNonQuery();
    }

    /// <summary>Purge movies flagged is_missing=1 for this drive (plus their cached artwork). Returns count deleted.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int CleanupMissingMovies(string serial)
    {
        // First, collect + delete cached artwork for missing rows
        using (var get = _conn.CreateCommand())
        {
            get.CommandText = "SELECT local_poster, local_fanart, local_nfo FROM movies WHERE volume_serial=@s AND is_missing=1 AND archived_at IS NULL";
            get.Parameters.AddWithValue("@s", serial);
            using var rr = get.ExecuteReader();
            while (rr.Read())
            {
                for (int i = 0; i < 3; i++)
                {
                    if (!rr.IsDBNull(i))
                    {
                        var p = Path.Combine(_dataDir, rr.GetString(i));
                        if (File.Exists(p)) try { File.Delete(p); } catch { }
                    }
                }
            }
        }

        using var del = _conn.CreateCommand();
        del.CommandText = "DELETE FROM movies WHERE volume_serial=@s AND is_missing=1 AND archived_at IS NULL";
        del.Parameters.AddWithValue("@s", serial);
        return del.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddDriveRoot(string serial, string relPath)
    {
        var norm = (relPath ?? "").Replace('\\', '/').Trim().TrimEnd('/');
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO drive_roots (volume_serial, root_path) VALUES (@s, @p)";
        cmd.Parameters.AddWithValue("@s", serial);
        cmd.Parameters.AddWithValue("@p", norm);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// v4.6.1: drops the tracked folders inside <paramref name="relPath"/> (the
    /// whole drive when empty) from the list, as that folder covers them now.
    /// What they hold stays in the library. Returns how many were dropped.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int RemoveDriveRootsInside(string serial, string relPath)
    {
        var norm = (relPath ?? "").Replace('\\', '/').Trim().TrimEnd('/');
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = norm.Length == 0
            ? "DELETE FROM drive_roots WHERE volume_serial=@s AND root_path<>''"
            : "DELETE FROM drive_roots WHERE volume_serial=@s AND substr(root_path, 1, length(@p)) = @p COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@s", serial);
        cmd.Parameters.AddWithValue("@p", norm + "/");
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Removes a tracked folder and purges its movies (+ cached artwork) from the DB.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveDriveRoot(string serial, string relPath)
    {
        var norm = (relPath ?? "").Replace('\\', '/').Trim().TrimEnd('/');

        // Delete cached artwork for movies under this root
        using (var get = _conn.CreateCommand())
        {
            get.CommandText = @"SELECT local_poster, local_fanart, local_nfo FROM movies
                                WHERE volume_serial=@s AND archived_at IS NULL AND (folder_rel_path=@r OR folder_rel_path LIKE @p)";
            get.Parameters.AddWithValue("@s", serial);
            get.Parameters.AddWithValue("@r", norm);
            get.Parameters.AddWithValue("@p", norm + "/%");
            using var rr = get.ExecuteReader();
            while (rr.Read())
            {
                for (int i = 0; i < 3; i++)
                {
                    if (!rr.IsDBNull(i))
                    {
                        var p = Path.Combine(_dataDir, rr.GetString(i));
                        if (File.Exists(p)) try { File.Delete(p); } catch { }
                    }
                }
            }
        }

        using var tx = _conn.BeginTransaction();
        using (var del1 = _conn.CreateCommand())
        {
            del1.Transaction = tx;
            del1.CommandText = @"DELETE FROM movies
                                 WHERE volume_serial=@s AND archived_at IS NULL AND (folder_rel_path=@r OR folder_rel_path LIKE @p)";
            del1.Parameters.AddWithValue("@s", serial);
            del1.Parameters.AddWithValue("@r", norm);
            del1.Parameters.AddWithValue("@p", norm + "/%");
            del1.ExecuteNonQuery();
        }
        using (var del2 = _conn.CreateCommand())
        {
            del2.Transaction = tx;
            del2.CommandText = "DELETE FROM drive_roots WHERE volume_serial=@s AND root_path=@p";
            del2.Parameters.AddWithValue("@s", serial);
            del2.Parameters.AddWithValue("@p", norm);
            del2.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // 5.5.1: a drive that doesn't answer (asleep, a network drive gone) held up CineLibrary's start
    // for as long as it took, and with this method's lock every database call too. Now the drives are
    // asked at once and each gets DriveWait; one still waking counts as not connected, isn't waited
    // for again while its question is open, and DriveAnsweredLate says when it answers after all.
    private static readonly Dictionary<string, Task<string?>> s_driveProbes = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly TimeSpan DriveWait = TimeSpan.FromSeconds(4);
    /// <summary>5.5.5: the answer of the last drive check, for GetDrives. Replaced whole, never changed.</summary>
    private static volatile Dictionary<string, string>? s_lastConnected;

    /// <summary>5.5.1: a drive that answered after its drive check gave up on it (on a worker thread).</summary>
    public static event Action? DriveAnsweredLate;

    public Dictionary<string, string> GetConnectedDrives()
    {
        var probes = new List<(string Name, Task<string?> Serial)>();
        var fresh = new List<Task<string?>>();
        lock (s_driveProbes)
            foreach (var drive in global::System.IO.DriveInfo.GetDrives())
            {
                var name = drive.Name;
                if (!s_driveProbes.TryGetValue(name, out var probe))
                {
                    var asked = Environment.TickCount64;
                    // 5.5.5: a thread of its own, so it never waits for the shared ones (busy waiting
                    // for the database, they made a drive check take seconds)
                    probe = Task.Factory.StartNew(() =>
                    {
                        try { return drive.IsReady ? GetVolumeSerial(name) : null; }
                        catch { return null; }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    s_driveProbes[name] = probe;
                    fresh.Add(probe);
                    probe.ContinueWith(t =>
                    {
                        lock (s_driveProbes) s_driveProbes.Remove(name);
                        if (t.Result != null && Environment.TickCount64 - asked > DriveWait.TotalMilliseconds)
                            DriveAnsweredLate?.Invoke();
                    }, TaskScheduler.Default);
                }
                probes.Add((name, probe));
            }
        Task.WaitAll(fresh.ToArray(), DriveWait);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, probe) in probes)
            if (probe.IsCompletedSuccessfully && probe.Result is { } serial)
                result[serial] = name.TrimEnd('\\').TrimEnd(':');
        s_lastConnected = new Dictionary<string, string>(result, StringComparer.OrdinalIgnoreCase);
        return result;
    }

    public static string? GetVolumeSerial(string drivePath)
    {
        try
        {
            uint serial = 0, maxLen = 0, flags = 0;
            var sb = new StringBuilder(256);
            if (GetVolumeInformation(drivePath, sb, 256, out serial, out maxLen, out flags, null, 0))
                return serial.ToString("X8");
        }
        catch { }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string lpRootPathName, 
        [System.Runtime.InteropServices.Out] StringBuilder lpVolumeNameBuffer, 
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber, 
        out uint lpMaximumComponentLength, 
        out uint lpFileSystemFlags,
        [System.Runtime.InteropServices.Out] StringBuilder? lpFileSystemNameBuffer, 
        int nFileSystemNameSize);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddDrive(string volumeSerial, string label, string lastSeenLetter)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT OR IGNORE INTO drives (volume_serial, label, last_seen_letter, movie_root_relative)
                            VALUES (@s, @l, @let, 'Movies')";
        cmd.Parameters.AddWithValue("@s", volumeSerial);
        cmd.Parameters.AddWithValue("@l", label);
        cmd.Parameters.AddWithValue("@let", lastSeenLetter);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void UpdateDriveLastSeen(string serial, string letter)
    {
        // v2.6 — fire-and-forget cosmetic bookkeeping. busy_timeout already
        // makes us wait up to 5 s for the write lock; if the scanner is
        // doing a long transaction and we still can't squeeze in, just skip
        // the update — the next RefreshConnected (next drive event or
        // sidebar nav) will pick it up. Better than crashing the UI.
        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "UPDATE drives SET last_seen_letter=@l, last_connected_at=strftime('%s','now') WHERE volume_serial=@s";
            cmd.Parameters.AddWithValue("@l", letter);
            cmd.Parameters.AddWithValue("@s", serial);
            cmd.ExecuteNonQuery();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // SQLITE_BUSY after the 5 s wait — scan still running. Skip.
        }
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RenameDrive(string serial, string newLabel)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE drives SET label=@l WHERE volume_serial=@s";
        cmd.Parameters.AddWithValue("@l", newLabel);
        cmd.Parameters.AddWithValue("@s", serial);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveDrive(string serial)
    {
        // Clean up cached image files (archived records keep theirs — the
        // poster IS the record).
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT local_poster, local_fanart, local_nfo FROM movies WHERE volume_serial=@s AND archived_at IS NULL";
        cmd.Parameters.AddWithValue("@s", serial);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            foreach (var idx in new[] { 0, 1, 2 })
            {
                if (!r.IsDBNull(idx))
                {
                    var p = Path.Combine(_dataDir, r.GetString(idx));
                    if (File.Exists(p)) try { File.Delete(p); } catch { }
                }
            }
        }
        r.Close();

        // v3.3 — archived records must outlive the drive (movies cascade
        // with their drive row). Re-point them to the hidden sentinel.
        using (var move = _conn.CreateCommand())
        {
            move.CommandText = "UPDATE movies SET volume_serial='__archive__' WHERE volume_serial=@s AND archived_at IS NOT NULL";
            move.Parameters.AddWithValue("@s", serial);
            move.ExecuteNonQuery();
        }
        // v4.9.0 (#25): TV show records too (their episodes go with the show row). The
        // old drive's serial goes in front of the folder: a record with the same folder
        // from another drive may be there already, and a pair must be one of a kind.
        using (var move = _conn.CreateCommand())
        {
            move.CommandText = @"UPDATE tv_shows SET volume_serial='__archive__', folder_rel_path=@s || '/' || folder_rel_path
                                  WHERE volume_serial=@s AND archived_at IS NOT NULL";
            move.Parameters.AddWithValue("@s", serial);
            move.ExecuteNonQuery();
        }

        using var del = _conn.CreateCommand();
        del.CommandText = "DELETE FROM drives WHERE volume_serial=@s";
        del.Parameters.AddWithValue("@s", serial);
        del.ExecuteNonQuery();
    }

    // ── Movies List ──────────────────────────────────────────────────────────

    public record ListOptions(
        string? Search = null,
        string SearchScope = "all",     // v3.1 — all | title | cast
        string SortKey = "title",
        string SortDir = "asc",
        string? DriveSerial = null,
        string? Genre = null,
        string? Actor = null,
        string? Director = null,
        string? Studio = null,
        string? Writer = null,   // v5.3.0: the movie window's writers are links too
        int? CollectionId = null,
        string WatchedFilter = "all",   // all | watched | unwatched
        bool FavoritesOnly = false,
        bool IsWatchlistOnly = false,
        bool ContinueWatching = false,  // true = ContinueWatchingSql
        bool RecentlyWatchedOnly = false, // v2.9 — true = last_played_at > 0 (any watched state)
        bool RecentlyAddedOnly = false,   // v2.9.0 fix — true = restrict to top N most-recently-added
        int RecentlyAddedTopN = 50,
        bool HasNoteOnly = false,       // v2.8.2 — only movies carrying a note
        bool FewCastOnly = false,       // v4.8.0: only movies with one actor or none (Missing cast)
        int? UserListId = null,
        int? TagId = null,              // v2.9 — filter movies by tag id
        int? DecadeStart = null,        // e.g. 1980 → year in [1980..1989]
        string? RatingBand = null,      // bucket key: "9","8","7","6","5","0"
        bool ArchivedOnly = false,      // v3.3 — Watched & Gone page
        int Limit = 60,
        int Offset = 0,
        IReadOnlyList<string>? AudioCodes = null   // 5.3.0: a sound track in any of these languages ("hin", "hi")
    );

    /// <summary>
    /// Total rows that would match these ListOptions ignoring Limit/Offset.
    /// Used for the "X of Y movies" header so we don't mislead the user
    /// with the per-page Movies.Count.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetMoviesCount(ListOptions opts)
    {
        var (whereStr, _) = BuildMovieListWhere(opts);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM movies m {whereStr}";
        BindMovieListParams(cmd, opts, includePaging: false);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    /// <summary>
    /// Split the user's search query into whitespace tokens, dropping empties.
    /// Each token is then AND'ed in the SQL so multi-word queries like
    /// "iron man 2008" match titles in any order with punctuation between
    /// them — e.g. "Iron Man (2008)" or "The Iron Man — 2008 Remaster".
    /// </summary>
    private static string[] TokenizeSearch(string s) =>
        s.Trim().Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Escape SQL LIKE wildcards in a user-provided token. Without this,
    /// typing "100%" or "snake_case" would behave as wildcards instead of
    /// literals. Combined with `ESCAPE '\'` in the LIKE clause.
    /// </summary>
    private static string EscapeLike(string s) => s
        .Replace(@"\", @"\\")
        .Replace("%", @"\%")
        .Replace("_", @"\_");

    private (string whereStr, List<string> clauses) BuildMovieListWhere(ListOptions opts)
    {
        var where = new List<string>();
        if (!string.IsNullOrWhiteSpace(opts.Search))
        {
            var ftsMatch = FtsMatchFor(opts);
            if (ftsMatch != null)
            {
                // v3.1 — FTS5 path: word-aware, ranked, fast. The scope is
                // baked into the MATCH expression (see FtsMatchFor).
                where.Add("m.id IN (SELECT rowid FROM movies_fts WHERE movies_fts MATCH @ftsq)");
            }
            else
            {
                // Fallback LIKE path (used only if FTS5 isn't available). Plot
                // and tagline are intentionally excluded — a short word like
                // "hit" appears in hundreds of plot summaries and floods the
                // results. Scope is honoured at a basic level.
                var tokens = TokenizeSearch(opts.Search);
                for (int i = 0; i < tokens.Length; i++)
                {
                    var p = $"@q{i}";
                    var titleClause = $"m.title LIKE {p} ESCAPE '\\' OR m.original_title LIKE {p} ESCAPE '\\'";
                    var castClause =
                        $"EXISTS (SELECT 1 FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id WHERE ma.movie_id=m.id AND a.name LIKE {p} ESCAPE '\\')"
                      + $" OR EXISTS (SELECT 1 FROM movie_directors md JOIN directors d ON d.id=md.director_id WHERE md.movie_id=m.id AND d.name LIKE {p} ESCAPE '\\')";
                    string clause = opts.SearchScope switch
                    {
                        "title" => titleClause,
                        "cast"  => castClause,
                        _        => $"{titleClause} OR CAST(m.year AS TEXT) LIKE {p} ESCAPE '\\' OR {castClause}"
                                  + $" OR EXISTS (SELECT 1 FROM movie_sets ms JOIN sets s ON s.id=ms.set_id WHERE ms.movie_id=m.id AND s.name LIKE {p} ESCAPE '\\')",
                    };
                    where.Add($"({clause})");
                }
            }
        }
        if (opts.DriveSerial != null) where.Add("m.volume_serial=@serial");
        if (opts.Genre != null) where.Add("EXISTS (SELECT 1 FROM movie_genres mg JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=m.id AND g.name=@genre)");
        if (opts.Actor != null) where.Add("EXISTS (SELECT 1 FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id WHERE ma.movie_id=m.id AND LOWER(a.name)=LOWER(@actor))");
        if (opts.Director != null) where.Add("EXISTS (SELECT 1 FROM movie_directors md JOIN directors d ON d.id=md.director_id WHERE md.movie_id=m.id AND LOWER(d.name)=LOWER(@director))");
        if (opts.Writer != null) where.Add("EXISTS (SELECT 1 FROM movie_writers mw JOIN writers w ON w.id=mw.writer_id WHERE mw.movie_id=m.id AND LOWER(w.name)=LOWER(@writer))");
        // v4.6.0: or any of its other studios (one per line in studios)
        if (opts.Studio != null) where.Add("(LOWER(m.studio)=LOWER(@studio) OR instr(char(10) || LOWER(COALESCE(m.studios,'')) || char(10), char(10) || LOWER(@studio) || char(10)) > 0)");
        if (opts.CollectionId != null) where.Add("EXISTS (SELECT 1 FROM movie_sets ms WHERE ms.movie_id=m.id AND ms.set_id=@colId)");
        if (opts.WatchedFilter == "watched") where.Add("m.is_watched=1");
        else if (opts.WatchedFilter == "unwatched") where.Add("m.is_watched=0");
        if (opts.FavoritesOnly) where.Add("m.is_favorite=1");
        if (opts.IsWatchlistOnly) where.Add("m.is_watchlist=1");
        if (opts.HasNoteOnly) where.Add(MovieHasNoteSql);
        if (opts.FewCastOnly) where.Add(FewCastSql);
        if (opts.ContinueWatching) where.Add(ContinueWatchingSql);
        if (opts.RecentlyWatchedOnly) where.Add("m.last_played_at > 0");
        if (opts.RecentlyAddedOnly)
            where.Add($"m.id IN (SELECT id FROM movies WHERE is_missing=0 AND archived_at IS NULL ORDER BY date_added DESC, id DESC LIMIT {Math.Max(1, opts.RecentlyAddedTopN)})");
        if (opts.UserListId != null) where.Add("EXISTS (SELECT 1 FROM user_list_movies ulm WHERE ulm.movie_id=m.id AND ulm.list_id=@listId)");
        // v4.6.0: your own tag, or one from the .nfo
        if (opts.TagId != null) where.Add("(EXISTS (SELECT 1 FROM movie_tags mt WHERE mt.movie_id=m.id AND mt.tag_id=@tagId) OR EXISTS (SELECT 1 FROM movie_nfo_tags nt WHERE nt.movie_id=m.id AND nt.tag_id=@tagId))");
        if (opts.DecadeStart != null)
            where.Add("m.year >= @decLo AND m.year <= @decHi");
        if (opts.RatingBand != null)
            where.Add("m.rating >= @ratLo AND m.rating < @ratHi");
        if (opts.AudioCodes is { Count: > 0 } audio)   // 5.3.0: as the file says, else the .nfo
            where.Add("(" + string.Join(" OR ", audio.Select((_, i) => $"instr({AudioListSql}, @aud{i}) > 0")) + ")");
        // v3.3 — Watched & Gone isolation. Every live-library query excludes
        // archived rows; the W&G page flips the flag to see ONLY them. Always
        // present, so a missed call site can't leak archived movies.
        where.Add(opts.ArchivedOnly ? "m.archived_at IS NOT NULL" : "m.archived_at IS NULL");
        return ("WHERE " + string.Join(" AND ", where), where);
    }

    private void BindMovieListParams(SqliteCommand cmd, ListOptions opts, bool includePaging)
    {
        if (!string.IsNullOrWhiteSpace(opts.Search))
        {
            var ftsMatch = FtsMatchFor(opts);
            if (ftsMatch != null)
            {
                cmd.Parameters.AddWithValue("@ftsq", ftsMatch);
            }
            else
            {
                var tokens = TokenizeSearch(opts.Search);
                for (int i = 0; i < tokens.Length; i++)
                    cmd.Parameters.AddWithValue($"@q{i}", $"%{EscapeLike(tokens[i])}%");
            }
        }
        if (opts.DriveSerial != null) cmd.Parameters.AddWithValue("@serial", opts.DriveSerial);
        if (opts.Genre != null) cmd.Parameters.AddWithValue("@genre", opts.Genre);
        if (opts.Actor != null) cmd.Parameters.AddWithValue("@actor", opts.Actor);
        if (opts.Director != null) cmd.Parameters.AddWithValue("@director", opts.Director);
        if (opts.Writer != null) cmd.Parameters.AddWithValue("@writer", opts.Writer);
        if (opts.Studio != null) cmd.Parameters.AddWithValue("@studio", opts.Studio);
        if (opts.CollectionId != null) cmd.Parameters.AddWithValue("@colId", opts.CollectionId);
        if (opts.UserListId != null) cmd.Parameters.AddWithValue("@listId", opts.UserListId);
        if (opts.TagId != null) cmd.Parameters.AddWithValue("@tagId", opts.TagId);
        if (opts.DecadeStart != null)
        {
            cmd.Parameters.AddWithValue("@decLo", opts.DecadeStart.Value);
            cmd.Parameters.AddWithValue("@decHi", opts.DecadeStart.Value + 9);
        }
        if (opts.RatingBand != null)
        {
            var (lo, hi) = opts.RatingBand switch
            {
                "9" => (9.0, 10.1),
                "8" => (8.0, 9.0),
                "7" => (7.0, 8.0),
                "6" => (6.0, 7.0),
                "5" => (5.0, 6.0),
                _   => (0.0, 5.0),
            };
            cmd.Parameters.AddWithValue("@ratLo", lo);
            cmd.Parameters.AddWithValue("@ratHi", hi);
        }
        if (opts.AudioCodes is { Count: > 0 } audio)
            for (int i = 0; i < audio.Count; i++) cmd.Parameters.AddWithValue($"@aud{i}", $",{audio[i]},");
        if (includePaging)
        {
            cmd.Parameters.AddWithValue("@lim", opts.Limit);
            cmd.Parameters.AddWithValue("@off", opts.Offset);
        }
    }

    // v4.8.0: a movie's length on cards, list rows and the Runtime sort: the
    // .nfo's runtime, else the video file's own length (as Kodi does). The
    // movie window keeps the two apart (Runtime and Duration).
    private const string RuntimeOrFileSql =
        "COALESCE(NULLIF(m.runtime, 0), NULLIF(CAST(ROUND(m.duration_seconds / 60.0) AS INTEGER), 0))";

    // v4.8.0: what a card shows besides the basics (its corner tags), at the end
    // of every movie list query and read by name, so the queries' own extra
    // columns keep their places.
    private const string CardExtrasSql =
        "m.date_added AS card_added, m.video_width AS card_w, m.video_height AS card_h, m.hdr_type AS card_hdr, m.resume_ms AS card_resume, m.last_played_at AS card_played";

    private static MovieListItem WithCardExtras(Microsoft.Data.Sqlite.SqliteDataReader r, MovieListItem m)
    {
        long? Long(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetInt64(r.GetOrdinal(c));
        int? Int(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetInt32(r.GetOrdinal(c));
        m.DateAdded = Long("card_added");
        m.VideoWidth = Int("card_w");
        m.VideoHeight = Int("card_h");
        m.HdrType = r.IsDBNull(r.GetOrdinal("card_hdr")) ? null : r.GetString(r.GetOrdinal("card_hdr"));
        m.ResumeMs = Long("card_resume") ?? 0;
        m.LastPlayed = Long("card_played") ?? 0;
        return m;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MovieListItem> GetMovies(ListOptions opts, Dictionary<string, string> connected)
    {
        var (whereStr, _) = BuildMovieListWhere(opts);
        var sortCol = opts.SortKey switch
        {
            "year" => "m.year",
            "rating" => "m.rating",
            "runtime" => RuntimeOrFileSql,
            "date_added" => "m.date_added",
            "last_played" => "m.last_played_at",
            "archived" => "m.archived_at",   // v3.3 — Watched & Gone "recently gone"
            _ => "m.sort_title"
        };
        var sortDir = opts.SortDir == "desc" ? "DESC" : "ASC";
        // v4.8.0: movies without the value go last both ways (Rating ↓ listed the
        // unrated ones first, Last Watched ↓ the never-watched ones)
        var nullsLast = "NULLS LAST";

        // Search relevance ordering.
        //  • FTS path: rank by bm25 with title weighted highest, plot lowest,
        //    so the best textual match floats to the top.
        //  • LIKE fallback: a simple CASE — title prefix, then title contains,
        //    then everything else.
        bool hasSearch = !string.IsNullOrWhiteSpace(opts.Search);
        var ftsMatch = FtsMatchFor(opts);
        bool useFts = ftsMatch != null;

        var searchJoin = useFts
            ? @"LEFT JOIN (
                   SELECT rowid AS fid, bm25(movies_fts, 12.0, 8.0, 4.0, 2.0, 1.0) AS frank
                     FROM movies_fts WHERE movies_fts MATCH @ftsq
                ) fr ON fr.fid = m.id"
            : "";

        var relevanceOrder =
            useFts ? "fr.frank ASC, "
          : hasSearch
                ? @"CASE
                        WHEN m.title LIKE @relPrefix   ESCAPE '\' THEN 0
                        WHEN m.title LIKE @relContains ESCAPE '\' THEN 1
                        ELSE 2
                      END, "
          : "";

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                   m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                   (SELECT GROUP_CONCAT(g.name, ', ')
                    FROM movie_genres mg JOIN genres g ON g.id=mg.genre_id
                    WHERE mg.movie_id=m.id) as genres_csv,
                   m.is_watchlist,
                   {CardExtrasSql}
            FROM movies m
            LEFT JOIN drives d ON d.volume_serial=m.volume_serial
            {searchJoin}
            {whereStr}
            ORDER BY {relevanceOrder}{sortCol} {sortDir} {nullsLast}, m.sort_title ASC
            LIMIT @lim OFFSET @off";

        BindMovieListParams(cmd, opts, includePaging: true);
        if (hasSearch && !useFts)
        {
            var clean = EscapeLike((opts.Search ?? "").Trim());
            cmd.Parameters.AddWithValue("@relPrefix", clean + "%");
            cmd.Parameters.AddWithValue("@relContains", "%" + clean + "%");
        }

        var list = new List<MovieListItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(9);
            list.Add(WithCardExtras(r, new MovieListItem
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                Runtime = r.IsDBNull(4) ? null : r.GetInt32(4),
                LocalPoster = r.IsDBNull(5) ? null : r.GetString(5),
                IsMissing = r.GetInt32(6) == 1,
                IsFavorite = r.GetInt32(7) == 1,
                IsWatched = r.GetInt32(8) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(10) ? null : r.GetString(10),
                GenresCsv = r.IsDBNull(11) ? null : r.GetString(11),
                IsWatchlist = !r.IsDBNull(12) && r.GetInt32(12) == 1,
                IsOnline = connected.ContainsKey(serial),
            }));
        }
        r.Close();
        // 5.4.0: on an actor's page, the part they play in each
        if (opts.Actor != null && list.Count > 0)
        {
            using var rc = _conn.CreateCommand();
            rc.CommandText = @"SELECT ma.movie_id, ma.role FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id
                                WHERE LOWER(a.name)=LOWER(@actor) AND TRIM(COALESCE(ma.role, '')) != ''";
            rc.Parameters.AddWithValue("@actor", opts.Actor);
            var roles = new Dictionary<int, string>();
            using (var rr = rc.ExecuteReader())
                while (rr.Read()) roles[rr.GetInt32(0)] = rr.GetString(1).Trim();
            foreach (var m in list)
                if (roles.TryGetValue(m.Id, out var role)) m.Role = role;
        }
        return list;
    }

    // ── Movie Detail ─────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public MovieDetail? GetMovieDetail(int id, Dictionary<string, string> connected)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT m.id, m.title, m.original_title, m.year, m.rating, m.runtime,
                   m.plot, m.tagline, m.mpaa, m.imdb_id, m.premiered, m.studio, m.country,
                   m.local_poster, m.local_fanart, m.is_missing, m.is_favorite, m.is_watched,
                   m.is_watchlist, m.volume_serial, d.label, m.folder_rel_path, m.video_file_rel_path,
                   m.outline, m.note, m.trailer,
                   m.video_width, m.video_height, m.video_codec, m.video_aspect, m.hdr_type,
                   m.audio_codec, m.audio_channels, m.audio_languages, m.subtitle_languages,
                   m.duration_seconds, m.container_ext, m.file_size_bytes,
                   m.tmdb_id, m.edition, m.studios, m.countries, m.user_rating, m.play_count,
                   m.last_played_at, m.file_audio_languages, m.file_subtitle_languages, m.file_languages_size,
                   m.nfo_note
            FROM movies m LEFT JOIN drives d ON d.volume_serial=m.volume_serial
            WHERE m.id=@id";
        cmd.Parameters.AddWithValue("@id", id);

        MovieDetail? movie = null;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            var serial = r.GetString(19);
            var letter = connected.TryGetValue(serial, out var l) ? l : null;
            var folderRel = r.IsDBNull(21) ? null : r.GetString(21);
            var videoRel = r.IsDBNull(22) ? null : r.GetString(22);
            var playable = letter != null && videoRel != null && !r.GetBoolean(15);

            movie = new MovieDetail
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                OriginalTitle = r.IsDBNull(2) ? null : r.GetString(2),
                Year = r.IsDBNull(3) ? null : r.GetInt32(3),
                Rating = r.IsDBNull(4) ? null : r.GetDouble(4),
                Runtime = r.IsDBNull(5) ? null : r.GetInt32(5),
                Plot = r.IsDBNull(6) ? null : r.GetString(6),
                Tagline = r.IsDBNull(7) ? null : r.GetString(7),
                Mpaa = r.IsDBNull(8) ? null : r.GetString(8),
                ImdbId = r.IsDBNull(9) ? null : r.GetString(9),
                Premiered = r.IsDBNull(10) ? null : r.GetString(10),
                Studio = r.IsDBNull(11) ? null : r.GetString(11),
                Country = r.IsDBNull(12) ? null : r.GetString(12),
                LocalPoster = r.IsDBNull(13) ? null : r.GetString(13),
                LocalFanart = r.IsDBNull(14) ? null : r.GetString(14),
                IsMissing = r.GetInt32(15) == 1,
                IsFavorite = r.GetInt32(16) == 1,
                IsWatched = r.GetInt32(17) == 1,
                IsWatchlist = r.GetInt32(18) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(20) ? null : r.GetString(20),
                CurrentLetter = letter,
                IsOnline = letter != null,
                Playable = playable,
                FolderRelPath = folderRel,
                VideoFileRelPath = videoRel,
                Outline = r.IsDBNull(23) ? null : r.GetString(23),
                Note = r.IsDBNull(24) ? null : r.GetString(24),
                Trailer = r.IsDBNull(25) ? null : r.GetString(25),
                VideoWidth        = r.IsDBNull(26) ? null : r.GetInt32(26),
                VideoHeight       = r.IsDBNull(27) ? null : r.GetInt32(27),
                VideoCodec        = r.IsDBNull(28) ? null : r.GetString(28),
                VideoAspect       = r.IsDBNull(29) ? null : r.GetString(29),
                HdrType           = r.IsDBNull(30) ? null : r.GetString(30),
                AudioCodec        = r.IsDBNull(31) ? null : r.GetString(31),
                AudioChannels     = r.IsDBNull(32) ? null : r.GetString(32),
                AudioLanguages    = r.IsDBNull(33) ? null : r.GetString(33),
                SubtitleLanguages = r.IsDBNull(34) ? null : r.GetString(34),
                DurationSeconds   = r.IsDBNull(35) ? null : r.GetInt32(35),
                ContainerExt      = r.IsDBNull(36) ? null : r.GetString(36),
                FileSizeBytes     = r.IsDBNull(37) ? null : r.GetInt64(37),
                TmdbId            = r.IsDBNull(38) ? null : r.GetString(38),
                Edition           = r.IsDBNull(39) ? null : r.GetString(39),
                Studios           = SplitLines(r.IsDBNull(40) ? null : r.GetString(40)),
                Countries         = SplitLines(r.IsDBNull(41) ? null : r.GetString(41)),
                UserRating        = r.IsDBNull(42) ? null : r.GetDouble(42),
                PlayCount         = r.IsDBNull(43) ? 0 : r.GetInt32(43),
                LastPlayed        = r.IsDBNull(44) ? 0 : r.GetInt64(44),
                FileAudioLanguages    = r.IsDBNull(45) ? null : r.GetString(45),
                FileSubtitleLanguages = r.IsDBNull(46) ? null : r.GetString(46),
                FileLanguagesSize     = r.IsDBNull(47) ? null : r.GetInt64(47),
                NfoNote               = r.IsDBNull(48) ? null : r.GetString(48),   // 5.3.2
            };
            // Rows from before v4.6.0 (or filled from TMDb) only have the first
            if (movie.Studios.Count == 0 && movie.Studio != null) movie.Studios.Add(movie.Studio);
            if (movie.Countries.Count == 0 && movie.Country != null) movie.Countries.Add(movie.Country);
        }

        // Load related data
        movie.Genres = GetMovieGenres(id);
        movie.Directors = GetMovieDirectors(id);
        movie.Writers = GetMovieWriters(id);
        movie.Actors = GetMovieActors(id);
        movie.Sets = GetMovieSets(id);
        movie.AllRatings = GetMovieRatings(id);
        movie.Tags = GetTagNamesForMovie(id);
        movie.NfoTags = GetNfoTagNames(id);
        return movie;
    }

    private List<string> GetMovieWriters(int id)
    {
        var list = new List<string>();
        using var cmd = _conn.CreateCommand();
        // v4.5.0: in the .nfo's order (the order they were added), now the movie window shows them
        cmd.CommandText = "SELECT w.name FROM movie_writers mw JOIN writers w ON w.id=mw.writer_id WHERE mw.movie_id=@id ORDER BY mw.rowid";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private const string RatingOrder =
        "CASE LOWER(source) WHEN 'imdb' THEN 0 WHEN 'themoviedb' THEN 1 WHEN 'tmdb' THEN 1 ELSE 2 END, value DESC";

    private List<(string Source, double Value, int? Votes)> GetMovieRatings(int id)
    {
        var list = new List<(string, double, int?)>();
        using var cmd = _conn.CreateCommand();
        // v4.6.0: IMDb first, then TMDb, then the rest
        cmd.CommandText = $"SELECT source, value, votes FROM movie_ratings WHERE movie_id=@id ORDER BY {RatingOrder}";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetString(0), r.GetDouble(1), r.IsDBNull(2) ? (int?)null : r.GetInt32(2)));
        return list;
    }

    private List<string> GetMovieGenres(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT g.name FROM movie_genres mg JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private List<string> GetMovieDirectors(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT d.name FROM movie_directors md JOIN directors d ON d.id=md.director_id WHERE md.movie_id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private List<Actor> GetMovieActors(int id)
    {
        using var cmd = _conn.CreateCommand();
        // v4.4.1: the whole cast. It stopped at 12, which hid the photos of
        // everyone after that (about half of a real library has more).
        cmd.CommandText = "SELECT a.name, ma.role, a.thumb, ma.sort_order FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id WHERE ma.movie_id=@id ORDER BY ma.sort_order";
        cmd.Parameters.AddWithValue("@id", id);
        var list = new List<Actor>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Actor
            {
                Name = r.GetString(0),
                Role = r.IsDBNull(1) ? null : r.GetString(1),
                Thumb = r.IsDBNull(2) ? null : r.GetString(2),
                SortOrder = r.GetInt32(3),
            });
        }
        return list;
    }

    private List<string> GetMovieSets(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT s.name FROM movie_sets ms JOIN sets s ON s.id=ms.set_id WHERE ms.movie_id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    // ── Mutations ────────────────────────────────────────────────────────────
    //
    // v2.7 — every personal-state mutation fires PersonalStateChanged(id)
    // so AppState can mirror the new state into the per-movie sidecar file
    // (cinelibrary-state.json) for portability. Subscribers run on the
    // calling thread — keep them cheap or hand off to a background queue.

    public event Action<int>? PersonalStateChanged;
    private void RaisePersonalStateChanged(int id)
    {
        try { PersonalStateChanged?.Invoke(id); } catch { /* sidecar is best-effort */ }
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void ToggleFavorite(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET is_favorite = 1 - is_favorite WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(id);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void ToggleWatched(int id)
    {
        int newState = 0;
        using (var cmd = _conn.CreateCommand())
        {
            // RETURNING gives us the post-toggle value so we can log the
            // right event (and bump last_played_at only on 0→1).
            cmd.CommandText = @"UPDATE movies SET
                                    is_watched = 1 - is_watched,
                                    last_played_at = CASE
                                        WHEN is_watched = 0 THEN strftime('%s','now')
                                        ELSE last_played_at END
                                WHERE id=@id
                                RETURNING is_watched";
            cmd.Parameters.AddWithValue("@id", id);
            var o = cmd.ExecuteScalar();
            if (o != null && o != DBNull.Value) newState = Convert.ToInt32(o);
        }
        LogWatchEvent("movie", id, newState == 1 ? "marked_watched" : "marked_unwatched");
        RaisePersonalStateChanged(id);
    }

    // ── Watched & Gone (v3.3) ────────────────────────────────────────────────
    // A movie the user watched and then deleted from disk can be kept as a
    // permanent record — poster, metadata, notes, tags and watch history all
    // stay on the row; only archived_at flips. Records live outside the main
    // library (see BuildMovieListWhere) and survive drive removal.

    /// <summary>Send movies to Watched &amp; Gone. No-op for already-archived ids.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int ArchiveMovies(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0) return 0;
        var inList = string.Join(",", ids);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"UPDATE movies SET archived_at=strftime('%s','now') WHERE id IN ({inList}) AND archived_at IS NULL";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Creates a Watched &amp; Gone record from scratch — a movie the user
    /// watched but never had in the library (no file on any drive). Lives on the
    /// '__archive__' sentinel drive with a synthetic, collision-proof
    /// folder_rel_path so a real scan can never match or disturb it. Marked
    /// watched, archived now, and (optionally) given a note, tags, and a dated
    /// watch event. Returns the new movie id.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int InsertWatchedGoneRecord(
        string title, int? year, double? rating, int? votes, int? runtime,
        string? plot, string? tagline, string? mpaa, string? imdbId, string? tmdbId,
        string? premiered, string? studio, string? country,
        string? posterRelPath, string? note, IEnumerable<string>? tags, long watchedAtUnix)
    {
        // Synthetic path: unique per record, namespaced so it's obvious in the
        // DB and can never equal a real "<folder>" produced by the scanner.
        var folderRel = "__manual__/" + Guid.NewGuid().ToString("N");

        int newId;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO movies
                    (volume_serial, folder_rel_path, title, year, rating, votes, runtime,
                     plot, tagline, mpaa, imdb_id, tmdb_id, premiered, studio, country,
                     local_poster, note, is_missing, is_watched, archived_at)
                VALUES
                    ('__archive__', @fr, @t, @y, @ra, @vo, @ru,
                     @pl, @tg, @mp, @im, @tm, @pr, @su, @co,
                     @lp, @nt, 0, 1, strftime('%s','now'))
                RETURNING id";
            cmd.Parameters.AddWithValue("@fr", folderRel);
            cmd.Parameters.AddWithValue("@t", title);
            cmd.Parameters.AddWithValue("@y", (object?)year ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ra", (object?)rating ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@vo", (object?)votes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ru", (object?)runtime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@pl", (object?)plot ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@tg", (object?)tagline ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@mp", (object?)mpaa ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@im", (object?)imdbId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@tm", (object?)tmdbId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@pr", (object?)premiered ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@su", (object?)studio ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@co", (object?)country ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@lp", (object?)posterRelPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@nt",
                string.IsNullOrWhiteSpace(note) ? (object)DBNull.Value : note.Trim());
            newId = Convert.ToInt32(cmd.ExecuteScalar());
        }

        // Tags — reuse the shared tag rows so manual records mingle with the rest.
        if (tags != null)
            foreach (var raw in tags)
            {
                var clean = (raw ?? "").Trim();
                if (clean.Length == 0) continue;
                AddMovieTag(newId, EnsureTag(clean));
            }

        // A dated watch event so the record reads like any other watched movie.
        try
        {
            using var ev = _conn.CreateCommand();
            ev.CommandText = @"INSERT INTO watch_events(item_kind, item_id, watched_at, action)
                               VALUES('movie', @id, @when, 'watched')";
            ev.Parameters.AddWithValue("@id", newId);
            ev.Parameters.AddWithValue("@when", watchedAtUnix);
            ev.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"InsertWatchedGoneRecord watch event failed: {ex.Message}");
        }

        return newId;
    }

    /// <summary>
    /// v3.4 — fill ONLY the blank fields of an existing movie from a TMDB fetch.
    /// Every column is written with a fill-only guard (numeric COALESCE / text
    /// emptiness check), so anything the user or MediaElch already set is never
    /// overwritten. Cast is handled separately (see <see cref="AddManualActors"/>),
    /// only when the movie currently has none. Returns true if any row changed.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool FillMovieGaps(
        int id, int? year, double? rating, int? votes, int? runtime,
        string? plot, string? tagline, string? mpaa, string? imdbId, string? tmdbId,
        string? premiered, string? studio, string? country,
        string? posterRel, string? fanartRel)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE movies SET
                year         = COALESCE(year, @y),
                rating       = COALESCE(rating, @ra),
                votes        = COALESCE(votes, @vo),
                runtime      = COALESCE(runtime, @ru),
                plot         = CASE WHEN plot      IS NULL OR plot=''      THEN @pl ELSE plot      END,
                tagline      = CASE WHEN tagline   IS NULL OR tagline=''   THEN @tg ELSE tagline   END,
                mpaa         = CASE WHEN mpaa      IS NULL OR mpaa=''      THEN @mp ELSE mpaa      END,
                imdb_id      = CASE WHEN imdb_id   IS NULL OR imdb_id=''   THEN @im ELSE imdb_id   END,
                tmdb_id      = CASE WHEN tmdb_id   IS NULL OR tmdb_id=''   THEN @tm ELSE tmdb_id   END,
                premiered    = CASE WHEN premiered IS NULL OR premiered='' THEN @pr ELSE premiered END,
                studio       = CASE WHEN studio    IS NULL OR studio=''    THEN @su ELSE studio    END,
                country      = CASE WHEN country   IS NULL OR country=''   THEN @co ELSE country   END,
                local_poster = CASE WHEN local_poster IS NULL OR local_poster='' THEN @lp ELSE local_poster END,
                local_fanart = CASE WHEN local_fanart IS NULL OR local_fanart='' THEN @lf ELSE local_fanart END,
                fetched_at = strftime('%s','now'),   -- v4.6.0, see AppState.SyncFetched
                date_modified = strftime('%s','now')
            WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@y", (object?)year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ra", (object?)rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@vo", (object?)votes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ru", (object?)runtime ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pl", (object?)plot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tg", (object?)tagline ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@mp", (object?)mpaa ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@im", (object?)imdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tm", (object?)tmdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pr", (object?)premiered ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@su", (object?)studio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@co", (object?)country ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lp", (object?)posterRel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lf", (object?)fanartRel ?? DBNull.Value);
        var changed = cmd.ExecuteNonQuery() > 0;
        if (changed) RaisePersonalStateChanged(id);
        return changed;
    }

    /// <summary>Does this movie currently have any cast rows? Used to decide
    /// whether a TMDB fetch should fill in the cast.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool MovieHasActors(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM movie_actors WHERE movie_id=@id)";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    /// <summary>
    /// v3.4 — fill genres / directors / writers from a TMDB fetch, each
    /// independently and fill-only: a relation is added only when the movie
    /// currently has none of that kind, so existing MediaElch data is untouched.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void FillMovieGenreDirectorWriter(
        int movieId, IReadOnlyList<string> genres,
        IReadOnlyList<string> directors, IReadOnlyList<string> writers)
    {
        FillNamedRelation(movieId, genres,    "genres",    "movie_genres",    "genre_id");
        FillNamedRelation(movieId, directors, "directors", "movie_directors", "director_id");
        FillNamedRelation(movieId, writers,   "writers",   "movie_writers",   "writer_id");
    }

    // Table/column names here are all fixed literals (never user input).
    private void FillNamedRelation(
        int movieId, IReadOnlyList<string>? names,
        string nameTable, string joinTable, string fkCol)
    {
        if (names == null || names.Count == 0) return;

        using (var ck = _conn.CreateCommand())
        {
            ck.CommandText = $"SELECT EXISTS(SELECT 1 FROM {joinTable} WHERE movie_id=@m)";
            ck.Parameters.AddWithValue("@m", movieId);
            if (Convert.ToInt32(ck.ExecuteScalar()) == 1) return;   // fill-only
        }

        foreach (var raw in names)
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0) continue;
            int rowId;
            using (var ins = _conn.CreateCommand())
            {
                ins.CommandText = $"INSERT OR IGNORE INTO {nameTable}(name) VALUES(@n)";
                ins.Parameters.AddWithValue("@n", name);
                ins.ExecuteNonQuery();
            }
            using (var sel = _conn.CreateCommand())
            {
                sel.CommandText = $"SELECT id FROM {nameTable} WHERE name=@n";
                sel.Parameters.AddWithValue("@n", name);
                rowId = Convert.ToInt32(sel.ExecuteScalar());
            }
            using var link = _conn.CreateCommand();
            link.CommandText = $"INSERT OR IGNORE INTO {joinTable}(movie_id, {fkCol}) VALUES(@m, @r)";
            link.Parameters.AddWithValue("@m", movieId);
            link.Parameters.AddWithValue("@r", rowId);
            link.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// v3.4 — real (non-archived) movies that carry TMDB-fetched art: a poster /
    /// fanart in the manual cache, or a cast member with a manual_actors thumb.
    /// Used by "Sync to drive" to know which folders need their fetched art and
    /// metadata written home. Excludes manual Watched &amp; Gone records (they have
    /// no drive). Optionally restricted to one drive.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<int> GetMoviesWithFetchedData(string? onlyVolumeSerial = null)
    {
        using var cmd = _conn.CreateCommand();
        var drive = onlyVolumeSerial != null ? " AND m.volume_serial=@s" : "";
        cmd.CommandText = $@"
            SELECT m.id FROM movies m
            WHERE m.archived_at IS NULL AND m.volume_serial != '__archive__'{drive}
              AND (
                    m.local_poster LIKE 'manual_posters/%'
                 OR m.local_fanart LIKE 'manual_fanart/%'
                 OR EXISTS (SELECT 1 FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id
                             WHERE ma.movie_id=m.id AND a.thumb LIKE 'manual_actors/%')
                  )";
        if (onlyVolumeSerial != null) cmd.Parameters.AddWithValue("@s", onlyVolumeSerial);
        var ids = new List<int>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    /// <summary>v4.8.0: a movie's drive and its folder on it, or null.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string Serial, string? FolderRel)? GetMovieFolder(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT volume_serial, folder_rel_path FROM movies WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) : null;
    }

    /// <summary>
    /// v3.4 — the data-folder-relative art paths for a movie: poster, fanart,
    /// and each cast member's (name, thumb). Used by "Sync to drive" to copy
    /// fetched art into the movie's folder.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string? Poster, string? Fanart, List<(string Name, string? Thumb)> Actors) GetMovieArtForSync(int id)
    {
        string? poster = null, fanart = null;
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = "SELECT local_poster, local_fanart FROM movies WHERE id=@id";
            c.Parameters.AddWithValue("@id", id);
            using var r = c.ExecuteReader();
            if (r.Read())
            {
                poster = r.IsDBNull(0) ? null : r.GetString(0);
                fanart = r.IsDBNull(1) ? null : r.GetString(1);
            }
        }
        var actors = new List<(string, string?)>();
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = @"SELECT a.name, a.thumb FROM movie_actors ma
                               JOIN actors a ON a.id=ma.actor_id
                              WHERE ma.movie_id=@id ORDER BY ma.sort_order";
            c.Parameters.AddWithValue("@id", id);
            using var r = c.ExecuteReader();
            while (r.Read())
                actors.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
        }
        return (poster, fanart, actors);
    }

    /// <summary>
    /// v4.6.0: titles fetched from TMDb whose fetched pictures haven't reached
    /// their folder since (Watched &amp; Gone records have no folder).
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (List<int> Movies, List<int> Shows) GetPendingDriveSync(string? onlyVolumeSerial = null)
    {
        var drive = onlyVolumeSerial != null ? " AND volume_serial=@s" : "";
        List<int> Ids(string sql)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            if (onlyVolumeSerial != null) cmd.Parameters.AddWithValue("@s", onlyVolumeSerial);
            var ids = new List<int>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt32(0));
            return ids;
        }
        return (
            Ids($@"SELECT id FROM movies WHERE fetched_at IS NOT NULL AND COALESCE(synced_at, 0) < fetched_at
                     AND archived_at IS NULL AND volume_serial != '__archive__'{drive}"),
            Ids($@"SELECT id FROM tv_shows WHERE fetched_at IS NOT NULL AND COALESCE(synced_at, 0) < fetched_at
                     AND archived_at IS NULL{drive}"));
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void MarkSyncedToDrive(bool show, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"UPDATE {(show ? "tv_shows" : "movies")} SET synced_at=strftime('%s','now') WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>v4.6.0: true when what was last fetched for the title is in its folder.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool IsSyncedToDrive(bool show, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT fetched_at IS NULL OR COALESCE(synced_at, 0) >= fetched_at
                               FROM {(show ? "tv_shows" : "movies")} WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 1) == 1;
    }

    // ── 5.4.0: actors and directors from TMDb (see People) ───────────────────

    public record PersonCache(PersonInfo? Info, long FetchedAt);

    /// <summary>What TMDb said about this person last time, or null if never asked.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public PersonCache? GetPersonCache(string name)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT data, fetched_at FROM people_tmdb WHERE name=@n";
        cmd.Parameters.AddWithValue("@n", name.Trim());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        PersonInfo? info = null;
        if (!r.IsDBNull(0))
            try { info = System.Text.Json.JsonSerializer.Deserialize<PersonInfo>(r.GetString(0)); }
            catch (System.Text.Json.JsonException) { return null; }
        return new PersonCache(info, r.IsDBNull(1) ? 0 : r.GetInt64(1));
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SavePersonCache(string name, PersonInfo? info)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT OR REPLACE INTO people_tmdb(name, tmdb_id, data, fetched_at)
                            VALUES(@n, @i, @d, strftime('%s','now'))";
        cmd.Parameters.AddWithValue("@n", name.Trim());
        cmd.Parameters.AddWithValue("@i", info?.TmdbId ?? 0);
        cmd.Parameters.AddWithValue("@d", info == null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(info));
        cmd.ExecuteNonQuery();
    }

    /// <summary>The TMDb or IMDb ids of a few of this person's movies and shows, to find
    /// them in a TMDb cast list (movies as an actor or director first).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(bool Show, string? TmdbId, string? ImdbId)> GetPersonTitleIds(string name, int most = 4)
    {
        var list = new List<(bool, string?, string?)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
SELECT 0, m.tmdb_id, m.imdb_id FROM movies m
 WHERE (COALESCE(m.tmdb_id, '') != '' OR COALESCE(m.imdb_id, '') != '')
   AND (EXISTS (SELECT 1 FROM movie_actors ma JOIN actors a ON a.id=ma.actor_id WHERE ma.movie_id=m.id AND LOWER(a.name)=LOWER(@n))
        OR EXISTS (SELECT 1 FROM movie_directors md JOIN directors d ON d.id=md.director_id WHERE md.movie_id=m.id AND LOWER(d.name)=LOWER(@n)))
UNION ALL
SELECT 1, s.tmdb_id, s.imdb_id FROM tv_shows s
 WHERE COALESCE(s.tmdb_id, '') != ''
   AND EXISTS (SELECT 1 FROM tv_show_actors sa JOIN actors a ON a.id=sa.actor_id WHERE sa.show_id=s.id AND LOWER(a.name)=LOWER(@n))
LIMIT @most";
        cmd.Parameters.AddWithValue("@n", name.Trim());
        cmd.Parameters.AddWithValue("@most", most);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetInt32(0) == 1, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        return list;
    }

    // ── 5.4.1: awards (see Awards) ─────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string Data, long FetchedAt)? GetAwardsCache(string imdbId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT data, fetched_at FROM awards_wikidata WHERE imdb_id=@i";
        cmd.Parameters.AddWithValue("@i", imdbId);
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.IsDBNull(0)) return null;
        return (r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt64(1));
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SaveAwardsCache(string imdbId, string data)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO awards_wikidata(imdb_id, data, fetched_at) VALUES(@i, @d, strftime('%s','now'))";
        cmd.Parameters.AddWithValue("@i", imdbId);
        cmd.Parameters.AddWithValue("@d", data);
        cmd.ExecuteNonQuery();
    }

    // ── 5.4.1: a person's films with you: the numbers, who they work with, birthdays ──

    public record PersonStats(int Films, int Watched, double? AverageRating, int? FirstYear, int? LastYear);

    private static string PersonLink(bool director) => director
        ? "SELECT 1 FROM movie_directors l JOIN directors x ON x.id=l.director_id WHERE l.movie_id=m.id AND LOWER(x.name)=LOWER(@n)"
        : "SELECT 1 FROM movie_actors l JOIN actors x ON x.id=l.actor_id WHERE l.movie_id=m.id AND LOWER(x.name)=LOWER(@n)";

    /// <summary>The person's films (as an actor or the director), found from the person: quick on a big library.</summary>
    private static string Mine(bool director) => director
        ? @"WITH ids AS (SELECT id FROM directors WHERE LOWER(name)=LOWER(@n)),
                mine AS (SELECT DISTINCT movie_id FROM movie_directors WHERE director_id IN (SELECT id FROM ids))"
        : @"WITH ids AS (SELECT id FROM actors WHERE LOWER(name)=LOWER(@n)),
                mine AS (SELECT DISTINCT movie_id FROM movie_actors WHERE actor_id IN (SELECT id FROM ids))";

    /// <summary>The person's movies in the library: how many, how many watched, their average rating and years.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public PersonStats GetPersonStats(string name, bool director)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"{Mine(director)}
            SELECT COUNT(*), COALESCE(SUM(m.is_watched), 0), AVG(NULLIF(m.rating, 0)),
                   MIN(NULLIF(m.year, 0)), MAX(NULLIF(m.year, 0))
              FROM movies m JOIN mine ON mine.movie_id = m.id
             WHERE m.archived_at IS NULL AND m.volume_serial != '__archive__'";
        cmd.Parameters.AddWithValue("@n", name.Trim());
        using var r = cmd.ExecuteReader();
        r.Read();
        return new PersonStats(r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetDouble(2),
                               r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt32(4));
    }

    /// <summary>Movies in the library marked watched (not Watched &amp; Gone, which are all seen).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public HashSet<int> GetWatchedMovieIds()
    {
        var set = new HashSet<int>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM movies WHERE is_watched=1 AND archived_at IS NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt32(0));
        return set;
    }

    /// <summary>
    /// Who the person works with most in your films (Watched &amp; Gone too), two films or more:
    /// an actor's co-stars (the first ten billed) and directors, a director's actors.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(string Name, int Films, bool IsDirector)> GetCollaborators(string name, bool director)
    {
        var list = new List<(string, int, bool)>();
        void Read(string join, bool isDirector, int most)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $@"{Mine(director)}
                SELECT o.name, COUNT(DISTINCT mine.movie_id) AS films FROM mine {join}
                 GROUP BY o.id HAVING films >= 2 ORDER BY films DESC, o.name LIMIT {most}";
            cmd.Parameters.AddWithValue("@n", name.Trim());
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1), isDirector));
        }
        // the first ten billed: a long cast's crowd isn't who they work with
        const string costars = @"JOIN movie_actors oa ON oa.movie_id = mine.movie_id JOIN actors o ON o.id = oa.actor_id
                                 WHERE oa.sort_order < 10 AND LOWER(o.name) != LOWER(@n)";
        Read(costars, false, 8);
        if (!director)
            Read(@"JOIN movie_directors od ON od.movie_id = mine.movie_id JOIN directors o ON o.id = od.director_id
                   WHERE LOWER(o.name) != LOWER(@n)", true, 4);
        return list;
    }

    /// <summary>
    /// The people TMDb told us about (opened on their page) whose birthday may be this day of
    /// the year (29 February too, for the 28th), for On This Day; People.BornOn picks exactly.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(string Name, PersonInfo Info)> GetPeopleBornAround(DateTime day)
    {
        var list = new List<(string, PersonInfo)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name, data FROM people_tmdb WHERE data IS NOT NULL AND (data LIKE @a OR data LIKE @b)";
        cmd.Parameters.AddWithValue("@a", $"%\"Birthday\":\"____-{day:MM}-{day:dd}\"%");
        cmd.Parameters.AddWithValue("@b", "%\"Birthday\":\"____-02-29\"%");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            try
            {
                if (System.Text.Json.JsonSerializer.Deserialize<PersonInfo>(r.GetString(1)) is { } info)
                    list.Add((r.GetString(0), info));
            }
            catch (System.Text.Json.JsonException) { }
        return list;
    }

    /// <summary>Whether the person directed any movie in the library or Watched &amp; Gone (and acted in none).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool IsOnlyDirector(string name)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT NOT EXISTS (SELECT 1 FROM movies m WHERE EXISTS ({PersonLink(false)}))
                               AND EXISTS (SELECT 1 FROM movies m WHERE EXISTS ({PersonLink(true)}))";
        cmd.Parameters.AddWithValue("@n", name.Trim());
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    // ── 5.4.0: Wishlist ───────────────────────────────────────────────────────

    public record WishlistEntry(PersonFilm Film, string? AddedFrom, long AddedAt);

    /// <summary>The wishlist, the latest added first.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<WishlistEntry> GetWishlist()
    {
        var list = new List<WishlistEntry>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT tmdb_id, title, original_title, release_date, poster_path, added_from, added_at
                              FROM wishlist ORDER BY added_at DESC, title";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new WishlistEntry(new PersonFilm
            {
                TmdbId = r.GetInt32(0),
                Title = r.GetString(1),
                OriginalTitle = r.IsDBNull(2) ? null : r.GetString(2),
                ReleaseDate = r.IsDBNull(3) ? null : r.GetString(3),
                PosterPath = r.IsDBNull(4) ? null : r.GetString(4),
            }, r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? 0 : r.GetInt64(6)));
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public HashSet<int> GetWishlistIds()
    {
        var set = new HashSet<int>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT tmdb_id FROM wishlist";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt32(0));
        return set;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetWishlistCount() => (int)ScalarLong("SELECT COUNT(*) FROM wishlist");

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddToWishlist(PersonFilm film, string? addedFrom)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT OR IGNORE INTO wishlist(tmdb_id, title, original_title, release_date, poster_path, added_from, added_at)
                            VALUES(@i, @t, @o, @d, @p, @f, MAX(@a, COALESCE((SELECT MAX(added_at) FROM wishlist), 0) + 1))";
        cmd.Parameters.AddWithValue("@a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@i", film.TmdbId);
        cmd.Parameters.AddWithValue("@t", film.Title);
        cmd.Parameters.AddWithValue("@o", (object?)film.OriginalTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@d", (object?)film.ReleaseDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@p", (object?)film.PosterPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@f", (object?)addedFrom ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveFromWishlist(IEnumerable<int> tmdbIds)
    {
        using var tx = _conn.BeginTransaction();
        foreach (var id in tmdbIds)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM wishlist WHERE tmdb_id=@i";
            cmd.Parameters.AddWithValue("@i", id);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Every movie in the library, or (<paramref name="gone"/>) every Watched &amp; Gone
    /// record, to tell which of a person's films you have or had.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(int Id, string? TmdbId, string? Title, string? OriginalTitle, int? Year)> GetMovieKeys(bool gone = false)
    {
        var list = new List<(int, string?, string?, string?, int?)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT id, tmdb_id, title, original_title, year FROM movies
                             WHERE {(gone ? "archived_at IS NOT NULL" : "archived_at IS NULL AND volume_serial != '__archive__'")}";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                      r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetInt32(4)));
        return list;
    }

    // ── v4.6.0: Update IMDb ratings (see ImdbUpdate) ─────────────────────────

    public record ImdbTitle(bool Show, int Id, string? ImdbId, string? TmdbId);

    /// <summary>Every movie and show in the library (not Watched &amp; Gone, not missing).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<ImdbTitle> GetTitlesForImdb()
    {
        var list = new List<ImdbTitle>();
        void Read(string sql, bool show)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new ImdbTitle(show, r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }
        Read(@"SELECT id, imdb_id, tmdb_id FROM movies
                WHERE archived_at IS NULL AND volume_serial != '__archive__' AND is_missing=0", false);
        Read("SELECT id, imdb_id, tmdb_id FROM tv_shows WHERE is_missing=0 AND archived_at IS NULL", true);
        return list;
    }

    /// <summary>
    /// One transaction: keeps the ratings, shows them (IMDb as the main rating
    /// with <paramref name="preferImdb"/>), and queues each title's .nfo.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SaveImdbRatings(IReadOnlyList<(ImdbTitle Title, string ImdbId, bool AddId, double Rating, int Votes)> items,
        bool preferImdb)
    {
        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var (t, imdbId, addId, rating, votes) in items)
            {
                using (var c = _conn.CreateCommand())
                {
                    c.Transaction = tx;
                    c.CommandText = @"INSERT OR REPLACE INTO imdb_ratings(imdb_id, rating, votes, updated_at)
                                      VALUES(@i, @r, @v, strftime('%s','now'))";
                    c.Parameters.AddWithValue("@i", imdbId);
                    c.Parameters.AddWithValue("@r", rating);
                    c.Parameters.AddWithValue("@v", votes);
                    c.ExecuteNonQuery();
                }
                if (addId)
                    using (var c = _conn.CreateCommand())
                    {
                        c.Transaction = tx;
                        c.CommandText = $"UPDATE {(t.Show ? "tv_shows" : "movies")} SET imdb_id=@i WHERE id=@id AND (imdb_id IS NULL OR imdb_id='')";
                        c.Parameters.AddWithValue("@i", imdbId);
                        c.Parameters.AddWithValue("@id", t.Id);
                        c.ExecuteNonQuery();
                    }
                ApplyImdbRating(tx, t.Show, t.Id, rating, votes, preferImdb);
                using (var c = _conn.CreateCommand())
                {
                    c.Transaction = tx;
                    c.CommandText = @"INSERT INTO imdb_nfo_pending(kind, item_id, imdb_id, add_id, prefer_imdb)
                                      VALUES(@k, @id, @i, @a, @p)
                                      ON CONFLICT(kind, item_id) DO UPDATE SET imdb_id=excluded.imdb_id,
                                          add_id=MAX(add_id, excluded.add_id), prefer_imdb=excluded.prefer_imdb";
                    c.Parameters.AddWithValue("@k", t.Show ? "show" : "movie");
                    c.Parameters.AddWithValue("@id", t.Id);
                    c.Parameters.AddWithValue("@i", imdbId);
                    c.Parameters.AddWithValue("@a", addId ? 1 : 0);
                    c.Parameters.AddWithValue("@p", preferImdb ? 1 : 0);
                    c.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    /// <summary>The title's "imdb" rating source, and its main rating with <paramref name="main"/>.</summary>
    private void ApplyImdbRating(SqliteTransaction tx, bool show, int id, double rating, int votes, bool main)
    {
        var (table, col, titles) = show ? ("tv_show_ratings", "show_id", "tv_shows") : ("movie_ratings", "movie_id", "movies");
        void Run(string sql)
        {
            using var c = _conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.Parameters.AddWithValue("@id", id);
            c.Parameters.AddWithValue("@v", rating);
            c.Parameters.AddWithValue("@vt", votes);
            c.ExecuteNonQuery();
        }
        Run($"DELETE FROM {table} WHERE {col}=@id AND LOWER(source)='imdb'");
        Run($"INSERT INTO {table} VALUES (@id, 'imdb', @v, @vt)");
        if (main) Run($"UPDATE {titles} SET rating=@v, votes=@vt WHERE id=@id");
    }

    public record ImdbPending(bool Show, int Id, string ImdbId, bool AddId, bool PreferImdb,
        string Serial, string? FolderRel, string? LocalNfo, double Rating, int Votes);

    /// <summary>The .nfo files still to get their IMDb rating (optionally on one drive).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<ImdbPending> GetImdbNfoPending(string? onlyVolumeSerial = null)
    {
        // Titles that are gone (their drive removed) leave nothing to write
        Exec(@"DELETE FROM imdb_nfo_pending
                WHERE (kind='movie' AND item_id NOT IN (SELECT id FROM movies))
                   OR (kind='show'  AND item_id NOT IN (SELECT id FROM tv_shows))");
        var drive = onlyVolumeSerial != null ? " AND t.volume_serial=@s" : "";
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT 0, p.item_id, p.imdb_id, p.add_id, p.prefer_imdb, t.volume_serial, t.folder_rel_path, t.local_nfo, r.rating, r.votes
              FROM imdb_nfo_pending p JOIN movies t ON t.id=p.item_id JOIN imdb_ratings r ON r.imdb_id=p.imdb_id
             WHERE p.kind='movie'{drive}
            UNION ALL
            SELECT 1, p.item_id, p.imdb_id, p.add_id, p.prefer_imdb, t.volume_serial, t.folder_rel_path, t.local_nfo, r.rating, r.votes
              FROM imdb_nfo_pending p JOIN tv_shows t ON t.id=p.item_id JOIN imdb_ratings r ON r.imdb_id=p.imdb_id
             WHERE p.kind='show'{drive}";
        if (onlyVolumeSerial != null) cmd.Parameters.AddWithValue("@s", onlyVolumeSerial);
        var list = new List<ImdbPending>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
            list.Add(new ImdbPending(rd.GetInt32(0) == 1, rd.GetInt32(1), rd.GetString(2), rd.GetInt32(3) == 1,
                rd.GetInt32(4) == 1, rd.GetString(5), rd.IsDBNull(6) ? null : rd.GetString(6),
                rd.IsDBNull(7) ? null : rd.GetString(7), rd.GetDouble(8), rd.IsDBNull(9) ? 0 : rd.GetInt32(9)));
        return list;
    }

    /// <summary>
    /// After their .nfo files were written: off the queue, with the rating applied
    /// again (a rescan before the write read the old .nfo).
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void FinishImdbNfoWrites(IReadOnlyList<ImdbPending> done)
    {
        if (done.Count == 0) return;
        using var tx = _conn.BeginTransaction();
        try
        {
            foreach (var p in done)
            {
                ApplyImdbRating(tx, p.Show, p.Id, p.Rating, p.Votes, p.PreferImdb);
                using var c = _conn.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "DELETE FROM imdb_nfo_pending WHERE kind=@k AND item_id=@id";
                c.Parameters.AddWithValue("@k", p.Show ? "show" : "movie");
                c.Parameters.AddWithValue("@id", p.Id);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    /// <summary>A queued title with no .nfo to write to.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DropImdbPending(bool show, int id)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "DELETE FROM imdb_nfo_pending WHERE kind=@k AND item_id=@id";
        c.Parameters.AddWithValue("@k", show ? "show" : "movie");
        c.Parameters.AddWithValue("@id", id);
        c.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int CountImdbPending() => (int)ScalarLong("SELECT COUNT(*) FROM imdb_nfo_pending");

    /// <summary>v4.6.0: a show's poster, fanart and cast photos, with where it lives.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string Serial, string? FolderRel, string? Poster, string? Fanart, List<(string Name, string? Thumb)> Actors)?
        GetTvShowArtForSync(int id)
    {
        (string, string?, string?, string?)? row = null;
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = "SELECT volume_serial, folder_rel_path, local_poster, local_fanart FROM tv_shows WHERE id=@id";
            c.Parameters.AddWithValue("@id", id);
            using var r = c.ExecuteReader();
            if (r.Read())
                row = (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
                       r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3));
        }
        if (row is not { } x) return null;
        var actors = new List<(string, string?)>();
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = @"SELECT a.name, a.thumb FROM tv_show_actors sa
                               JOIN actors a ON a.id=sa.actor_id
                              WHERE sa.show_id=@id ORDER BY sa.sort_order";
            c.Parameters.AddWithValue("@id", id);
            using var r = c.ExecuteReader();
            while (r.Read()) actors.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
        }
        return (x.Item1, x.Item2, x.Item3, x.Item4, actors);
    }

    // ── Dupes (v3.4.4) ───────────────────────────────────────────────────────

    /// <summary>
    /// Group the library's movies into duplicate sets — same film held more than
    /// once. Matched by TMDb id, else IMDb id, else normalised title + year (never
    /// title alone, so remakes with the same name aren't merged). Archived
    /// Watched &amp; Gone records are excluded. Each group is classified
    /// conservatively: <see cref="DupeGroup.PossibleDuplicate"/> is only set when
    /// the copies share the same audio languages, resolution, HDR, codec and
    /// edition — so deliberately-kept variants (a dub vs the original, 1080p vs
    /// 4K, an HEVC re-encode, a Director's Cut) are flagged as kept-on-purpose.
    /// Also picks the keeper, computes reclaimable space, flags name-only matches,
    /// and marks groups the user has ignored.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<DupeGroup> GetDuplicateGroups(IReadOnlyDictionary<string, string> connected)
    {
        var ignored = GetIgnoredDupeKeys();

        var byKey = new Dictionary<string, List<DupeCopy>>();
        var nameKeyed = new HashSet<string>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT m.id, m.title, m.year, m.tmdb_id, m.imdb_id,
                       m.volume_serial, d.label, m.folder_rel_path, m.video_file_rel_path,
                       m.audio_languages, m.video_height, m.hdr_type, m.file_size_bytes,
                       m.local_poster, m.is_missing, m.video_codec, m.video_width
                FROM movies m LEFT JOIN drives d ON d.volume_serial = m.volume_serial
                WHERE m.archived_at IS NULL AND m.volume_serial != '__archive__'
                  AND m.is_missing = 0";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var title = r.IsDBNull(1) ? "" : r.GetString(1);
                int? year = r.IsDBNull(2) ? (int?)null : r.GetInt32(2);
                var tmdb = r.IsDBNull(3) ? null : r.GetString(3);
                var imdb = r.IsDBNull(4) ? null : r.GetString(4);
                var serial = r.GetString(5);
                var folderRel = r.IsDBNull(7) ? null : r.GetString(7);

                string key;
                if (!string.IsNullOrWhiteSpace(tmdb)) key = "t:" + tmdb!.Trim();
                else if (!string.IsNullOrWhiteSpace(imdb)) key = "i:" + imdb!.Trim();
                else { key = "n:" + title.Trim().ToLowerInvariant() + "|" + (year?.ToString() ?? ""); nameKeyed.Add(key); }

                var copy = new DupeCopy
                {
                    Id = r.GetInt32(0),
                    Title = title,
                    Year = year,
                    VolumeSerial = serial,
                    DriveLabel = r.IsDBNull(6) ? null : r.GetString(6),
                    FolderRelPath = folderRel,
                    VideoFileRelPath = r.IsDBNull(8) ? null : r.GetString(8),
                    AudioLanguages = r.IsDBNull(9) ? null : r.GetString(9),
                    VideoHeight = r.IsDBNull(10) ? (int?)null : r.GetInt32(10),
                    HdrType = r.IsDBNull(11) ? null : r.GetString(11),
                    FileSizeBytes = r.IsDBNull(12) ? (long?)null : r.GetInt64(12),
                    LocalPoster = r.IsDBNull(13) ? null : r.GetString(13),
                    IsMissing = !r.IsDBNull(14) && r.GetInt32(14) == 1,
                    VideoCodec = r.IsDBNull(15) ? null : r.GetString(15),
                    VideoWidth = r.IsDBNull(16) ? (int?)null : r.GetInt32(16),
                    Edition = DetectDupeEdition(folderRel),
                };
                if (connected.TryGetValue(serial, out var letter))
                {
                    copy.IsOnline = true;
                    copy.CurrentLetter = letter;
                    // Ground truth: if the file was deleted on disk (e.g. the user
                    // removed one of two copies), don't count it — the set then
                    // resolves to a single copy and drops off the list.
                    if (!DupeFileExists(letter, folderRel, copy.VideoFileRelPath)) continue;
                }

                if (!byKey.TryGetValue(key, out var list)) { list = new List<DupeCopy>(); byKey[key] = list; }
                list.Add(copy);
            }
        }

        var groups = new List<DupeGroup>();
        foreach (var kv in byKey)
        {
            if (kv.Value.Count < 2) continue;
            var members = kv.Value;
            // Best copy first: higher resolution tier, then larger file, then online.
            members.Sort((a, b) =>
            {
                int c = DupeResTier(b.VideoWidth, b.VideoHeight).CompareTo(DupeResTier(a.VideoWidth, a.VideoHeight));
                if (c != 0) return c;
                c = (b.FileSizeBytes ?? 0).CompareTo(a.FileSizeBytes ?? 0);
                if (c != 0) return c;
                return b.IsOnline.CompareTo(a.IsOnline);
            });
            members[0].IsKeeper = true;

            var g = new DupeGroup
            {
                Key = kv.Key,
                Title = members[0].Title,
                Year = members[0].Year,
                Copies = members,
                MatchedByName = nameKeyed.Contains(kv.Key),
                IsIgnored = ignored.Contains(kv.Key),
            };
            ClassifyDupeGroup(g);
            if (g.PossibleDuplicate)
            {
                long total = 0, keep = members[0].FileSizeBytes ?? 0;
                foreach (var c in members) total += c.FileSizeBytes ?? 0;
                g.ReclaimableBytes = total - keep;
            }
            groups.Add(g);
        }

        groups.Sort((a, b) =>
        {
            // Active suspicious groups first, then by reclaimable space, then title.
            int c = (b.PossibleDuplicate && !b.IsIgnored).CompareTo(a.PossibleDuplicate && !a.IsIgnored);
            if (c != 0) return c;
            c = b.ReclaimableBytes.CompareTo(a.ReclaimableBytes);
            if (c != 0) return c;
            return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
        });
        return groups;
    }

    private static void ClassifyDupeGroup(DupeGroup g)
    {
        var langs = new HashSet<string>();
        var reses = new HashSet<int>();
        var hdrs = new HashSet<string>();
        var codecs = new HashSet<string>();
        var editions = new HashSet<string>();
        var drives = new HashSet<string>();
        foreach (var c in g.Copies)
        {
            var ls = DupeLangSig(c.AudioLanguages);
            if (ls.Length > 0) langs.Add(ls);
            var tier = DupeResTier(c.VideoWidth, c.VideoHeight);
            if (tier >= 0) reses.Add(tier);
            hdrs.Add((c.HdrType ?? "").Trim().ToLowerInvariant());
            codecs.Add(NormalizeCodec(c.VideoCodec));
            editions.Add((c.Edition ?? "").Trim().ToLowerInvariant());
            drives.Add(c.VolumeSerial);
        }
        bool diffLang = langs.Count > 1;
        bool diffEdition = editions.Count > 1;
        bool diffRes = reses.Count > 1;
        bool diffHdr = hdrs.Count > 1;
        bool diffCodec = codecs.Count > 1;
        bool diffQuality = diffRes || diffHdr || diffCodec;

        // Only different *languages* or *editions* are deliberately-kept copies.
        // A different quality / codec of the same film is almost always
        // accumulation (you upgraded and forgot the old one) — treat it as a
        // duplicate worth reclaiming, keeping the best copy.
        bool keptOnPurpose = diffLang || diffEdition;
        g.PossibleDuplicate = !keptOnPurpose;

        int n = g.Copies.Count;
        bool sameDrive = drives.Count == 1;
        if (diffEdition) g.Summary = $"{n} versions · different editions";
        else if (diffLang) g.Summary = $"{n} versions · different audio languages";
        else if (diffQuality) g.Summary = $"{n} copies · different quality, keep the best" + (sameDrive ? " · same drive" : "");
        else g.Summary = $"{n} copies · same version" + (sameDrive ? " · same drive" : "");
    }

    /// <summary>Coarse resolution tier from width (preferred, stable across aspect
    /// ratios) or height. Returns -1 when unknown.</summary>
    private static int DupeResTier(int? width, int? height)
    {
        if (width is int w && w > 0)
            return w >= 3000 ? 4 : w >= 1700 ? 3 : w >= 1100 ? 2 : w >= 700 ? 1 : 0;
        if (height is int h && h > 0)
            return h >= 1500 ? 4 : h >= 700 ? 3 : h >= 460 ? 2 : 1;
        return -1;
    }

    private static string NormalizeCodec(string? codec)
    {
        var c = (codec ?? "").Trim().ToLowerInvariant();
        if (c.Contains("265") || c.Contains("hevc")) return "hevc";
        if (c.Contains("264") || c.Contains("avc")) return "h264";
        if (c.Contains("av1")) return "av1";
        if (c.Contains("vp9")) return "vp9";
        return c;   // "" when unknown — same bucket, doesn't force a split
    }

    private static readonly string[] EditionKeywords =
    {
        "director's cut", "directors cut", "director cut", "extended", "uncut", "unrated",
        "theatrical", "imax", "remaster", "criterion", "special edition", "ultimate",
        "final cut", "redux", "anniversary",
    };

    /// <summary>Detects an edition tag from a movie's folder name, so different
    /// editions of the same film count as kept-on-purpose, not duplicates.</summary>
    private static string? DetectDupeEdition(string? folderRel)
    {
        if (string.IsNullOrWhiteSpace(folderRel)) return null;
        var name = folderRel.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name.Substring(slash + 1);
        var lower = name.ToLowerInvariant();
        foreach (var kw in EditionKeywords)
            if (lower.Contains(kw))
                return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(kw);
        return null;
    }

    /// <summary>True if the copy's video file (or its folder) still exists on the
    /// connected drive. Errors are treated as "exists" so a transient I/O hiccup
    /// never makes a copy vanish from the list.</summary>
    private static bool DupeFileExists(string letter, string? folderRel, string? videoRel)
    {
        try
        {
            if (!string.IsNullOrEmpty(videoRel))
                return File.Exists(Path.Combine($"{letter}:\\", videoRel.Replace('/', '\\')));
            if (!string.IsNullOrEmpty(folderRel))
                return Directory.Exists(Path.Combine($"{letter}:\\", folderRel.Replace('/', '\\')));
            return true;
        }
        catch { return true; }
    }

    /// <summary>Normalised, order-independent signature of an audio-languages string.</summary>
    private static string DupeLangSig(string? audio)
    {
        if (string.IsNullOrWhiteSpace(audio)) return "";
        var set = new SortedSet<string>();
        foreach (var p in audio.Split(new[] { ',', ';', '/', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = p.Trim().ToLowerInvariant();
            if (t.Length > 0) set.Add(t);
        }
        return string.Join(",", set);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public HashSet<string> GetIgnoredDupeKeys()
    {
        var set = new HashSet<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT group_key FROM dupe_ignored";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetDupeIgnored(string groupKey, bool ignored)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = ignored
            ? "INSERT OR IGNORE INTO dupe_ignored(group_key) VALUES(@k)"
            : "DELETE FROM dupe_ignored WHERE group_key=@k";
        cmd.Parameters.AddWithValue("@k", groupKey);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Attach cast to a manual Watched &amp; Gone record. Actor rows are shared by
    /// name; a thumb is only set when the actor is new, so we never clobber a
    /// scanned actor's existing .actors thumbnail. Thumb paths are stored
    /// relative to the data folder (like posters) so the record stays portable.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddManualActors(
        int movieId,
        IEnumerable<(string Name, string? Role, int Order, string? ThumbRel)> actors)
    {
        foreach (var a in actors)
        {
            var name = (a.Name ?? "").Trim();
            if (name.Length == 0) continue;

            var actorId = UpsertManualActor(name, a.ThumbRel);
            using (var link = _conn.CreateCommand())
            {
                // OR IGNORE (not REPLACE): if this actor is already linked to the
                // movie, keep the existing role/order — we only add new cast and
                // upgrade thumbs, never disturb good existing cast metadata.
                link.CommandText = @"INSERT OR IGNORE INTO movie_actors(movie_id, actor_id, role, sort_order)
                                     VALUES(@m, @a, @r, @o)";
                link.Parameters.AddWithValue("@m", movieId);
                link.Parameters.AddWithValue("@a", actorId);
                link.Parameters.AddWithValue("@r", (object?)a.Role ?? DBNull.Value);
                link.Parameters.AddWithValue("@o", a.Order);
                link.ExecuteNonQuery();
            }
        }
    }

    /// <summary>The actor row for <paramref name="name"/> (added if new), with its
    /// thumb upgraded to <paramref name="thumbRel"/> when the existing one is weak.</summary>
    private int UpsertManualActor(string name, string? thumbRel)
    {
        int actorId;
        using (var ins = _conn.CreateCommand())
        {
            ins.CommandText = "INSERT OR IGNORE INTO actors(name, thumb) VALUES(@n, @t)";
            ins.Parameters.AddWithValue("@n", name);
            ins.Parameters.AddWithValue("@t", (object?)thumbRel ?? DBNull.Value);
            ins.ExecuteNonQuery();
        }
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id FROM actors WHERE name=@n";
            sel.Parameters.AddWithValue("@n", name);
            actorId = Convert.ToInt32(sel.ExecuteScalar());
        }
        // Upgrade the actor's thumb to our portable cache copy when the
        // existing one is weak — missing, an http URL (blank offline, what
        // MediaElch NFOs usually store), or a stale manual cache path. A
        // local file that opens from here is left alone (it already works).
        // v4.0.1: a path that doesn't open, like ".actors/RJ_Mitte.jpg" (only
        // usable while that title's drive is connected), counts as weak too;
        // with the drive connected its .actors folder is still looked in first.
        if (!string.IsNullOrEmpty(thumbRel))
        {
            string? current;
            using (var get = _conn.CreateCommand())
            {
                get.CommandText = "SELECT thumb FROM actors WHERE id=@id";
                get.Parameters.AddWithValue("@id", actorId);
                current = get.ExecuteScalar() as string;
            }
            if (IsWeakActorThumb(current))
            {
                using var upd = _conn.CreateCommand();
                upd.CommandText = "UPDATE actors SET thumb=@t WHERE id=@id";
                upd.Parameters.AddWithValue("@t", thumbRel);
                upd.Parameters.AddWithValue("@id", actorId);
                upd.ExecuteNonQuery();
            }
        }
        return actorId;
    }

    private bool IsWeakActorThumb(string? thumb)
    {
        if (string.IsNullOrWhiteSpace(thumb)) return true;
        if (thumb.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return true;
        if (thumb.StartsWith("manual_actors/", StringComparison.Ordinal)) return true;
        return Path.IsPathRooted(thumb) ? !File.Exists(thumb) : GetCachedImagePath(thumb) == null;
    }

    /// <summary>
    /// v3.10.0 — fill ONLY the blank fields of a TV show from a TMDB fetch, the
    /// same fill-only rule as <see cref="FillMovieGaps"/>. A rescan keeps these
    /// while the show's .nfo leaves them out (see ScannerService.UpsertTvShow).
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool FillTvShowGaps(
        int id, int? year, double? rating, int? votes, string? plot, string? mpaa,
        string? premiered, string? studio, string? status, string? imdbId, string? tmdbId,
        string? posterRel, string? fanartRel)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE tv_shows SET
                year         = COALESCE(year, @y),
                rating       = COALESCE(rating, @ra),
                votes        = COALESCE(votes, @vo),
                plot         = CASE WHEN plot      IS NULL OR plot=''      THEN @pl ELSE plot      END,
                mpaa         = CASE WHEN mpaa      IS NULL OR mpaa=''      THEN @mp ELSE mpaa      END,
                premiered    = CASE WHEN premiered IS NULL OR premiered='' THEN @pr ELSE premiered END,
                studio       = CASE WHEN studio    IS NULL OR studio=''    THEN @su ELSE studio    END,
                status       = CASE WHEN status    IS NULL OR status=''    THEN @st ELSE status    END,
                imdb_id      = CASE WHEN imdb_id   IS NULL OR imdb_id=''   THEN @im ELSE imdb_id   END,
                tmdb_id      = CASE WHEN tmdb_id   IS NULL OR tmdb_id=''   THEN @tm ELSE tmdb_id   END,
                local_poster = CASE WHEN local_poster IS NULL OR local_poster='' THEN @lp ELSE local_poster END,
                local_fanart = CASE WHEN local_fanart IS NULL OR local_fanart='' THEN @lf ELSE local_fanart END,
                fetched_at = strftime('%s','now'),   -- v4.6.0
                date_modified = strftime('%s','now')
            WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@y", (object?)year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ra", (object?)rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@vo", (object?)votes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pl", (object?)plot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@mp", (object?)mpaa ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pr", (object?)premiered ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@su", (object?)studio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@st", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@im", (object?)imdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tm", (object?)tmdbId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lp", (object?)posterRel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lf", (object?)fanartRel ?? DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>v3.10.0 — TMDB genres for a show that has none (fill-only).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void FillTvShowGenres(int showId, IReadOnlyList<string> genres)
    {
        using (var ck = _conn.CreateCommand())
        {
            ck.CommandText = "SELECT EXISTS(SELECT 1 FROM tv_show_genres WHERE show_id=@s)";
            ck.Parameters.AddWithValue("@s", showId);
            if (Convert.ToInt32(ck.ExecuteScalar()) == 1) return;
        }
        foreach (var raw in genres)
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0) continue;
            using (var ins = _conn.CreateCommand())
            {
                ins.CommandText = "INSERT OR IGNORE INTO genres(name) VALUES(@n)";
                ins.Parameters.AddWithValue("@n", name);
                ins.ExecuteNonQuery();
            }
            using var link = _conn.CreateCommand();
            link.CommandText = @"INSERT OR IGNORE INTO tv_show_genres(show_id, genre_id)
                                 SELECT @s, id FROM genres WHERE name=@n";
            link.Parameters.AddWithValue("@s", showId);
            link.Parameters.AddWithValue("@n", name);
            link.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// v3.10.0 — TMDB cast for a show, like <see cref="AddManualActors"/>: new cast
    /// is added and weak thumbs are upgraded; existing roles and order are kept.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddManualShowActors(
        int showId,
        IEnumerable<(string Name, string? Role, int Order, string? ThumbRel)> actors)
    {
        foreach (var a in actors)
        {
            var name = (a.Name ?? "").Trim();
            if (name.Length == 0) continue;

            var actorId = UpsertManualActor(name, a.ThumbRel);
            using var link = _conn.CreateCommand();
            link.CommandText = @"INSERT OR IGNORE INTO tv_show_actors(show_id, actor_id, role, sort_order)
                                 VALUES(@s, @a, @r, @o)";
            link.Parameters.AddWithValue("@s", showId);
            link.Parameters.AddWithValue("@a", actorId);
            link.Parameters.AddWithValue("@r", (object?)a.Role ?? DBNull.Value);
            link.Parameters.AddWithValue("@o", a.Order);
            link.ExecuteNonQuery();
        }
    }

    /// <summary>Bring an archived record back into the main library.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RestoreArchivedMovie(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET archived_at=NULL WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Permanently delete an archived record (row + cached artwork).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DeleteArchivedRecord(int id)
    {
        using (var get = _conn.CreateCommand())
        {
            get.CommandText = "SELECT local_poster, local_fanart, local_nfo FROM movies WHERE id=@id AND archived_at IS NOT NULL";
            get.Parameters.AddWithValue("@id", id);
            using var r = get.ExecuteReader();
            if (!r.Read()) return;   // not archived — refuse to delete a live movie
            for (int i = 0; i < 3; i++)
            {
                if (!r.IsDBNull(i))
                {
                    var p = Path.Combine(_dataDir, r.GetString(i));
                    if (File.Exists(p)) try { File.Delete(p); } catch { }
                }
            }
        }
        using var del = _conn.CreateCommand();
        del.CommandText = "DELETE FROM movies WHERE id=@id AND archived_at IS NOT NULL";
        del.Parameters.AddWithValue("@id", id);
        del.ExecuteNonQuery();
    }

    /// <summary>A missing movie, for the Drives "Review missing" dialog.</summary>
    public record MissingMovieRow(int Id, string Title, int? Year, string? LocalPoster, bool IsWatched, bool HasNote);

    /// <summary>Movies on this drive flagged is_missing=1 (excluding records).
    /// Watched / noted ones first, since those are the keep-as-record cases.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MissingMovieRow> GetMissingMovies(string serial)
    {
        var list = new List<MissingMovieRow>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT id, title, year, local_poster, is_watched,
                                   (note IS NOT NULL AND TRIM(note) != '') AS has_note
                            FROM movies
                            WHERE volume_serial=@s AND is_missing=1 AND archived_at IS NULL
                            ORDER BY (is_watched OR (note IS NOT NULL AND TRIM(note) != '')) DESC, sort_title";
        cmd.Parameters.AddWithValue("@s", serial);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new MissingMovieRow(
                r.GetInt32(0), r.GetString(1),
                r.IsDBNull(2) ? null : r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.GetInt32(4) == 1,
                r.GetInt32(5) == 1));
        return list;
    }

    /// <summary>A missing TV show, for the Drives "Review missing" dialog.
    /// <paramref name="Elsewhere"/>: the drive it's on now, when it was moved.</summary>
    public record MissingShowRow(int Id, string Title, int? Year, string? LocalPoster,
        int Episodes, int Watched, bool HasNote, string? Elsewhere);

    // The same show found again, not missing (moved to another folder or drive).
    private const string ShowTwinSql = @"SELECT t.id FROM tv_shows t
        WHERE t.id <> s.id AND t.is_missing = 0 AND t.archived_at IS NULL
          AND ((TRIM(COALESCE(s.tmdb_id,'')) <> '' AND TRIM(t.tmdb_id) = TRIM(s.tmdb_id))
            OR (TRIM(COALESCE(s.imdb_id,'')) <> '' AND TRIM(t.imdb_id) = TRIM(s.imdb_id)))
        ORDER BY t.id LIMIT 1";

    /// <summary>v4.7.0: TV shows on this drive flagged is_missing=1.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MissingShowRow> GetMissingShows(string serial)
    {
        var list = new List<MissingShowRow>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT s.id, s.title, s.year, s.local_poster,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id = s.id),
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id = s.id AND e.is_watched = 1),
                   (s.note IS NOT NULL AND TRIM(s.note) != ''),
                   (SELECT d.label FROM drives d WHERE d.volume_serial =
                       (SELECT volume_serial FROM tv_shows WHERE id = ({ShowTwinSql})))
              FROM tv_shows s
             WHERE s.volume_serial = @s AND s.is_missing = 1 AND s.archived_at IS NULL
             ORDER BY s.sort_title, s.title";
        cmd.Parameters.AddWithValue("@s", serial);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new MissingShowRow(
                r.GetInt32(0), r.GetString(1),
                r.IsDBNull(2) ? null : r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.GetInt32(4), r.GetInt32(5), r.GetInt32(6) == 1,
                r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    /// <summary>v4.7.0: removes missing TV shows and their cached pictures (Review
    /// missing). One found again elsewhere first hands its personal state over to
    /// that one, as <see cref="MergeShowInto"/> does. Returns the shows that got
    /// state, so it can be saved onto their drives.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (int Removed, List<int> MergedInto) RemoveMissingShows(IReadOnlyCollection<int> ids)
    {
        var mergedInto = new List<int>();
        var cacheDirs = new List<string>();
        int removed = 0;
        using var tx = _conn.BeginTransaction();
        foreach (var id in ids)
        {
            int? twin = null;
            string? art = null;
            using (var get = _conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = $"SELECT ({ShowTwinSql}), COALESCE(s.local_nfo, s.local_poster) FROM tv_shows s WHERE s.id = @id AND s.is_missing = 1 AND s.archived_at IS NULL";
                get.Parameters.AddWithValue("@id", id);
                using var r = get.ExecuteReader();
                if (!r.Read()) continue;   // gone, or found again since
                twin = r.IsDBNull(0) ? null : r.GetInt32(0);
                art = r.IsDBNull(1) ? null : r.GetString(1);
            }
            if (twin is int t)
            {
                MergeShowInto(_conn, tx, id, t);
                mergedInto.Add(t);
            }
            else
            {
                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM tv_shows WHERE id = @id";
                del.Parameters.AddWithValue("@id", id);
                del.ExecuteNonQuery();
            }
            removed++;
            // A scanned show's pictures and .nfo copy live in their own "cache/<key>" folder
            if (art?.Split('/') is [var top, var key, _] && top.Equals("cache", StringComparison.OrdinalIgnoreCase))
                cacheDirs.Add(Path.Combine(_dataDir, "cache", key));
        }
        tx.Commit();
        foreach (var dir in cacheDirs)
            try { Directory.Delete(dir, true); } catch { /* not there, or in use: harmless leftovers */ }
        return (removed, mergedInto);
    }

    /// <summary>
    /// Hands one show's personal state (favorite, watchlist, note, watched
    /// episodes, lists, tags) over to another entry of the same show, then removes
    /// it. v4.6.1 for a show split by season (ScannerService.MergeNestedShows);
    /// v4.7.0 also for a missing show that was moved.
    /// </summary>
    internal static void MergeShowInto(SqliteConnection conn, SqliteTransaction tx, int oldId, int newId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            UPDATE tv_shows SET
                is_favorite = MAX(COALESCE(is_favorite,0), COALESCE((SELECT is_favorite FROM tv_shows WHERE id=@old),0)),
                is_watchlist = MAX(COALESCE(is_watchlist,0), COALESCE((SELECT is_watchlist FROM tv_shows WHERE id=@old),0)),
                note = COALESCE(NULLIF(TRIM(note),''), (SELECT note FROM tv_shows WHERE id=@old))
             WHERE id=@new;
            UPDATE tv_episodes SET
                is_watched = MAX(COALESCE(tv_episodes.is_watched,0), COALESCE(o.is_watched,0)),
                last_played_at = MAX(COALESCE(tv_episodes.last_played_at,0), COALESCE(o.last_played_at,0)),
                is_favorite = MAX(COALESCE(tv_episodes.is_favorite,0), COALESCE(o.is_favorite,0)),
                note = COALESCE(NULLIF(TRIM(tv_episodes.note),''), o.note),
                play_count = MAX(COALESCE(tv_episodes.play_count,0), COALESCE(o.play_count,0))
              FROM tv_episodes o
             WHERE tv_episodes.show_id=@new AND o.show_id=@old
               AND o.season=tv_episodes.season AND o.episode=tv_episodes.episode;
            INSERT OR IGNORE INTO user_list_shows(list_id, show_id) SELECT list_id, @new FROM user_list_shows WHERE show_id=@old;
            INSERT OR IGNORE INTO tv_show_tags(show_id, tag_id) SELECT @new, tag_id FROM tv_show_tags WHERE show_id=@old;
            DELETE FROM tv_shows WHERE id=@old;";
        cmd.Parameters.AddWithValue("@old", oldId);
        cmd.Parameters.AddWithValue("@new", newId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Delete specific missing movies by id (+ cached artwork). Used by
    /// the Review-missing dialog for the rows the user chose not to keep.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int DeleteMoviesByIds(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0) return 0;
        var inList = string.Join(",", ids);
        using (var get = _conn.CreateCommand())
        {
            get.CommandText = $"SELECT local_poster, local_fanart, local_nfo FROM movies WHERE id IN ({inList}) AND archived_at IS NULL";
            using var r = get.ExecuteReader();
            while (r.Read())
                for (int i = 0; i < 3; i++)
                    if (!r.IsDBNull(i))
                    {
                        var p = Path.Combine(_dataDir, r.GetString(i));
                        if (File.Exists(p)) try { File.Delete(p); } catch { }
                    }
        }
        using var del = _conn.CreateCommand();
        del.CommandText = $"DELETE FROM movies WHERE id IN ({inList}) AND archived_at IS NULL";
        return del.ExecuteNonQuery();
    }

    /// <summary>Number of Watched &amp; Gone records (sidebar count). v4.9.0: shows too.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetArchivedCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT (SELECT COUNT(*) FROM movies WHERE archived_at IS NOT NULL)
                                 + (SELECT COUNT(*) FROM tv_shows WHERE archived_at IS NOT NULL)";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    // ── v4.9.0 (#25): Watched & Gone for TV shows ────────────────────────────
    // As for movies: only archived_at flips. The show keeps its row, episodes,
    // watched state, notes, lists and tags, leaves every library page and comes
    // back when its folder turns up again (ScannerService.UpsertTvShow).

    /// <summary>Send TV shows to Watched &amp; Gone. No-op for records already there.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int ArchiveShows(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0) return 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"UPDATE tv_shows SET archived_at=strftime('%s','now') WHERE id IN ({string.Join(",", ids)}) AND archived_at IS NULL";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Bring a TV show record back into the library.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RestoreArchivedShow(int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_shows SET archived_at=NULL WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Permanently delete a TV show record: the row (its episodes go with it)
    /// and its cached pictures. Refuses a show that isn't a record.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DeleteArchivedShow(int id)
    {
        string? art;
        using (var get = _conn.CreateCommand())
        {
            get.CommandText = "SELECT COALESCE(local_nfo, local_poster) FROM tv_shows WHERE id=@id AND archived_at IS NOT NULL";
            get.Parameters.AddWithValue("@id", id);
            using var r = get.ExecuteReader();
            if (!r.Read()) return;
            art = r.IsDBNull(0) ? null : r.GetString(0);
        }
        using (var del = _conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM tv_shows WHERE id=@id AND archived_at IS NOT NULL";
            del.Parameters.AddWithValue("@id", id);
            del.ExecuteNonQuery();
        }
        // a scanned show's pictures, episode thumbnails and .nfo copy share its "cache/<key>" folder
        if (art?.Split('/') is [var top, var key, _] && top.Equals("cache", StringComparison.OrdinalIgnoreCase))
            try { Directory.Delete(Path.Combine(_dataDir, "cache", key), true); } catch { }
    }

    /// <summary>The TV show records for the Watched &amp; Gone page, searched and sorted as its movies are.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetArchivedTvShows(string? search, string sortKey, string sortDir,
        IReadOnlyDictionary<string, string> connected)
    {
        var dir = sortDir == "asc" ? "ASC" : "DESC";
        var order = sortKey switch
        {
            "title"  => $"s.sort_title {dir}, s.title {dir}",
            "year"   => $"s.year {dir}, s.sort_title",
            "rating" => $"s.rating {dir}, s.sort_title",
            _        => $"s.archived_at {dir}, s.sort_title",   // "Recently gone"
        };
        using var cmd = _conn.CreateCommand();
        var where = "s.archived_at IS NOT NULL";
        if (!string.IsNullOrWhiteSpace(search))
        {
            where += " AND (s.title LIKE @q ESCAPE '\\' OR s.original_title LIKE @q ESCAPE '\\')";
            cmd.Parameters.AddWithValue("@q", $"%{EscapeLike(search.Trim())}%");
        }
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE {where}
             ORDER BY {order}";
        return ReadShowListItems(cmd, connected);
    }

    // ── Collections ──────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Collection> GetCollections()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT s.id, s.name, COUNT(ms.movie_id) as cnt
            FROM sets s JOIN movie_sets ms ON ms.set_id=s.id
                        JOIN movies m ON m.id=ms.movie_id AND m.archived_at IS NULL
            GROUP BY s.id ORDER BY s.name";
        var list = new List<Collection>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Collection
            {
                Id = r.GetInt32(0),
                Name = r.GetString(1),
                MovieCount = (int)r.GetInt64(2),
            });
        }
        return list;
    }

    // v4.5.0: the strips under the cast in the movie window.

    /// <summary>
    /// The movie's collection (the one with the most of your films, if it's in
    /// more than one) and every film of it you own, oldest first, the movie
    /// itself included. Null when it isn't in a collection with another film.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string Name, List<RelatedMovie> Movies)? GetCollectionStrip(int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT s.id, s.name FROM movie_sets ms JOIN sets s ON s.id=ms.set_id
            WHERE ms.movie_id=@id
            ORDER BY (SELECT COUNT(*) FROM movie_sets x JOIN movies m ON m.id=x.movie_id AND m.archived_at IS NULL
                      WHERE x.set_id=s.id) DESC
            LIMIT 1";
        cmd.Parameters.AddWithValue("@id", movieId);
        int setId; string name;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            setId = r.GetInt32(0); name = r.GetString(1);
        }
        cmd.Parameters.Clear();
        cmd.CommandText = @"
            SELECT m.id, m.title, m.year, m.local_poster, m.is_watched
            FROM movie_sets ms JOIN movies m ON m.id=ms.movie_id
            WHERE ms.set_id=@s AND m.archived_at IS NULL
            ORDER BY COALESCE(m.year, 9999), NULLIF(m.premiered, ''), m.title";
        cmd.Parameters.AddWithValue("@s", setId);
        var movies = ReadRelated(cmd, movieId);
        return movies.Count > 1 ? (name, movies) : null;
    }

    /// <summary>Other films you own by this director, newest first.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<RelatedMovie> GetMoviesByDirector(string director, int exceptMovieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT m.id, m.title, m.year, m.local_poster, m.is_watched
            FROM movie_directors md JOIN directors d ON d.id=md.director_id
                                    JOIN movies m ON m.id=md.movie_id
            WHERE LOWER(d.name)=LOWER(@d) AND m.archived_at IS NULL
            ORDER BY COALESCE(m.year, 0) DESC, m.title";
        cmd.Parameters.AddWithValue("@d", director);
        // The movie itself is read too, so a second copy of it on another
        // drive folds into it, and then both go.
        return ReadRelated(cmd, exceptMovieId).Where(m => !m.IsCurrent).ToList();
    }

    // One tile per film: a second copy on another drive (same title and year)
    // is left out, keeping the movie the window shows.
    private static List<RelatedMovie> ReadRelated(SqliteCommand cmd, int currentId)
    {
        var list = new List<RelatedMovie>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var m = new RelatedMovie
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                LocalPoster = r.IsDBNull(3) ? null : r.GetString(3),
                IsWatched = !r.IsDBNull(4) && r.GetInt32(4) == 1,
                IsCurrent = r.GetInt32(0) == currentId,
            };
            var twin = list.FindIndex(x => x.Year == m.Year && string.Equals(x.Title, m.Title, StringComparison.OrdinalIgnoreCase));
            if (twin < 0) list.Add(m);
            else if (m.IsCurrent) list[twin] = m;
        }
        return list;
    }

    // ── Facets ───────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<GenreFacet> GetTopGenres(int top = 8)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT g.name, COUNT(mg.movie_id) as cnt
            FROM genres g JOIN movie_genres mg ON mg.genre_id=g.id
            GROUP BY g.id ORDER BY cnt DESC LIMIT @top";
        cmd.Parameters.AddWithValue("@top", top);
        var list = new List<GenreFacet>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new GenreFacet { Name = r.GetString(0), Count = (int)r.GetInt64(1) });
        return list;
    }

    // ── Stats ────────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public LibraryStats GetStats()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT COUNT(*), SUM(is_missing), COALESCE(SUM(runtime),0), AVG(CASE WHEN rating IS NOT NULL THEN rating END),
                   (SELECT COUNT(*) FROM drives WHERE volume_serial != '__archive__')
            FROM movies WHERE archived_at IS NULL";
        using var r = cmd.ExecuteReader();
        r.Read();
        return new LibraryStats
        {
            TotalMovies = (int)r.GetInt64(0),
            TotalMissing = r.IsDBNull(1) ? 0 : (int)r.GetInt64(1),
            TotalRuntime = r.GetInt64(2),
            AvgRating = r.IsDBNull(3) ? null : r.GetDouble(3),
            TotalDrives = (int)r.GetInt64(4),
        };
    }

    /// <summary>v2.8.2 — TV-side counterpart to GetStats for the Statistics page.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public TvStats GetTvStats()
    {
        var s = new TvStats();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*), AVG(CASE WHEN rating IS NOT NULL THEN rating END) FROM tv_shows";
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                s.TotalShows = (int)r.GetInt64(0);
                s.AvgRating = r.IsDBNull(1) ? null : r.GetDouble(1);
            }
        }
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT COUNT(*),
                                       SUM(CASE WHEN is_watched=1 THEN 1 ELSE 0 END),
                                       COALESCE(SUM(runtime),0)
                                FROM tv_episodes";
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                s.TotalEpisodes = (int)r.GetInt64(0);
                s.WatchedEpisodes = r.IsDBNull(1) ? 0 : (int)r.GetInt64(1);
                s.TotalRuntime = r.GetInt64(2);
            }
        }
        return s;
    }

    // ── v4.8.0 Statistics page ───────────────────────────────────────────────

    /// <summary>
    /// v4.8.0: everything the Statistics page shows. The breakdowns count the
    /// library's movies that aren't missing, as the Browse pages do, so a click
    /// on one shows the movies it counted.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public Models.DashboardStats GetDashboardStats(IReadOnlyDictionary<string, string> connected)
    {
        const string Here = "m.archived_at IS NULL AND m.is_missing = 0";
        var s = new Models.DashboardStats();

        List<(string Key, int Count)> Groups(string sql)
        {
            var list = new List<(string, int)>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0)) ?? "", (int)r.GetInt64(1)));
            return list;
        }
        // Folds raw values into named groups, biggest first, "Other" and "Unknown" last
        static List<Models.StatCount> Fold(IEnumerable<(string Key, int Count)> raw, Func<string, string?> name, int top)
        {
            var sums = new Dictionary<string, int>();
            foreach (var (key, count) in raw)
            {
                var n = name(key.Trim()) ?? "Unknown";
                sums[n] = sums.GetValueOrDefault(n) + count;
            }
            var named = sums.Where(p => p.Key is not ("Other" or "Unknown")).OrderByDescending(p => p.Value).ToList();
            var other = named.Skip(top).Sum(p => p.Value) + sums.GetValueOrDefault("Other");
            var list = named.Take(top).Select(p => new Models.StatCount(p.Key, p.Value)).ToList();
            if (other > 0) list.Add(new Models.StatCount("Other", other));
            if (sums.GetValueOrDefault("Unknown") > 0) list.Add(new Models.StatCount("Unknown", sums["Unknown"]));
            return list;
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT COUNT(*), COALESCE(SUM(is_missing), 0), COALESCE(SUM(is_watched), 0),
                       COALESCE(SUM(CASE WHEN is_watchlist = 1 AND is_missing = 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM({RuntimeOrFileSql}), 0),
                       (SELECT COUNT(*) FROM movies WHERE archived_at IS NOT NULL),
                       (SELECT COUNT(*) FROM tv_shows WHERE is_missing = 0 AND archived_at IS NULL),
                       (SELECT COUNT(*) FROM tv_episodes e JOIN tv_shows t ON t.id = e.show_id WHERE t.is_missing = 0 AND t.archived_at IS NULL),
                       (SELECT COUNT(*) FROM tv_episodes e JOIN tv_shows t ON t.id = e.show_id WHERE t.is_missing = 0 AND t.archived_at IS NULL AND e.is_watched = 1)
                  FROM movies m WHERE m.archived_at IS NULL";
            using var r = cmd.ExecuteReader();
            r.Read();
            s.Movies = (int)r.GetInt64(0);
            s.Missing = (int)r.GetInt64(1);
            s.Watched = (int)r.GetInt64(2);
            s.Watchlist = (int)r.GetInt64(3);
            s.RuntimeMinutes = r.GetInt64(4);
            s.Archived = (int)r.GetInt64(5);
            s.Shows = (int)r.GetInt64(6);
            s.Episodes = (int)r.GetInt64(7);
            s.EpisodesWatched = (int)r.GetInt64(8);
        }

        // Each drive: its movies and shows, and the space their files take
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT d.volume_serial, COALESCE(NULLIF(d.label, ''), d.volume_serial),
                       (SELECT COUNT(*) FROM movies m WHERE m.volume_serial = d.volume_serial AND m.archived_at IS NULL),
                       (SELECT COUNT(*) FROM tv_shows t WHERE t.volume_serial = d.volume_serial AND t.archived_at IS NULL),
                       (SELECT COALESCE(SUM(m.file_size_bytes), 0) FROM movies m WHERE m.volume_serial = d.volume_serial AND m.archived_at IS NULL)
                     + (SELECT COALESCE(SUM(e.file_size_bytes), 0) FROM tv_episodes e JOIN tv_shows t ON t.id = e.show_id
                         WHERE t.volume_serial = d.volume_serial AND t.archived_at IS NULL)
                  FROM drives d WHERE d.volume_serial != '__archive__'";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                s.Drives.Add(new Models.DriveUse(r.GetString(0), r.GetString(1), (int)r.GetInt64(2), (int)r.GetInt64(3), r.GetInt64(4)));
            s.Drives = s.Drives.Where(d => d.Movies + d.Shows > 0).OrderByDescending(d => d.Bytes).ToList();
        }

        // Picture quality by width first, like the duplicates page, so a 2.35:1
        // 1080p film doesn't read as 720p
        static string QualitySql(string t) => $@"CASE WHEN {t}.video_width >= 3000 THEN '4K' WHEN {t}.video_width >= 1700 THEN '1080p'
                        WHEN {t}.video_width >= 1100 THEN '720p' WHEN {t}.video_width > 0 THEN 'SD'
                        WHEN {t}.video_height >= 1500 THEN '4K' WHEN {t}.video_height >= 1000 THEN '1080p'
                        WHEN {t}.video_height >= 700 THEN '720p' WHEN {t}.video_height > 0 THEN 'SD' ELSE '' END";
        static List<Models.StatCount> QualityList(List<(string Key, int Count)> raw)
        {
            var counts = raw.ToDictionary(g => g.Key, g => g.Count);
            return new[] { ("4K", "4K"), ("1080p", "1080p"), ("720p", "720p"), ("SD", "SD"), ("", "Unknown") }
                .Select(q => new Models.StatCount(q.Item2, counts.GetValueOrDefault(q.Item1))).ToList();
        }
        s.Quality = QualityList(Groups($"SELECT {QualitySql("m")}, COUNT(*) FROM movies m WHERE {Here} GROUP BY 1"));

        s.VideoFormats = Fold(Groups($"SELECT LOWER(m.video_codec), COUNT(*) FROM movies m WHERE {Here} GROUP BY 1"), c => c switch
        {
            "" => null,
            "h264" or "avc" or "avc1" or "x264" or "h.264" => "H.264 (AVC)",
            "hevc" or "h265" or "x265" or "hvc1" or "hev1" or "h.265" => "H.265 (HEVC)",
            "av1" or "av01" => "AV1",
            "vp9" or "vp09" => "VP9",
            "xvid" or "divx" or "dx50" or "div3" or "mpeg4" or "mp4v" => "MPEG-4 (Xvid, DivX)",
            "mpeg2" or "mpeg2video" or "mpeg-2" => "MPEG-2",
            "vc1" or "vc-1" or "wmv3" => "VC-1",
            _ => "Other",
        }, 5);
        s.Channels = Fold(Groups($"SELECT m.audio_channels, COUNT(*) FROM movies m WHERE {Here} GROUP BY 1"), c => c switch
        {
            "" => null,
            "1" => "Mono",
            "2" => "Stereo",
            "6" => "5.1 surround",
            "8" => "7.1 surround",
            _ => "Other",
        }, 4);
        s.AudioFormats = Fold(Groups($"SELECT LOWER(m.audio_codec), COUNT(*) FROM movies m WHERE {Here} GROUP BY 1"), c =>
            c == "" ? null
            : c.StartsWith("aac") || c is "he-aac" or "mp4a" ? "AAC"
            : c is "ac3" or "ac-3" ? "Dolby Digital"
            : c is "eac3" or "e-ac-3" or "ec-3" ? "Dolby Digital Plus"
            : c.StartsWith("truehd") ? "Dolby TrueHD"
            : c.StartsWith("dts") || c == "dca" ? "DTS"
            : c is "mp3" or "mp2" or "mpeg audio" ? "MP3"
            : c == "flac" ? "FLAC"
            : c == "opus" ? "Opus"
            : c.StartsWith("pcm") ? "PCM"
            : "Other", 5);

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT (m.year / 10) * 10, COUNT(*), AVG(NULLIF(m.rating, 0))
                  FROM movies m WHERE {Here} AND m.year >= 1900
                 GROUP BY 1 ORDER BY 1";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                s.Decades.Add(new Models.DecadeCount(r.GetInt32(0), (int)r.GetInt64(1), r.IsDBNull(2) ? null : r.GetDouble(2)));
        }

        // The Browse page's rating bands, lowest first, with its keys
        var bands = Groups($@"
            SELECT CASE WHEN m.rating >= 9 THEN '9' WHEN m.rating >= 8 THEN '8' WHEN m.rating >= 7 THEN '7'
                        WHEN m.rating >= 6 THEN '6' WHEN m.rating >= 5 THEN '5' ELSE '0' END, COUNT(*)
              FROM movies m WHERE {Here} AND m.rating >= 0 AND m.rating < 10.1 GROUP BY 1").ToDictionary(g => g.Key, g => g.Count);
        foreach (var (key, label) in new[] { ("0", "Under 5"), ("5", "5–6"), ("6", "6–7"), ("7", "7–8"), ("8", "8–9"), ("9", "9+") })
            s.RatingBands.Add(new Models.StatCount(label, bands.GetValueOrDefault(key), key));

        var lengths = Groups($@"
            SELECT CASE WHEN rt < 90 THEN 'a' WHEN rt < 120 THEN 'b' WHEN rt < 150 THEN 'c' ELSE 'd' END, COUNT(*)
              FROM (SELECT {RuntimeOrFileSql} AS rt FROM movies m WHERE {Here}) WHERE rt > 0 GROUP BY 1").ToDictionary(g => g.Key, g => g.Count);
        foreach (var (key, label) in new[] { ("a", "Under 90 min"), ("b", "90 to 120 min"), ("c", "120 to 150 min"), ("d", "Over 150 min") })
            s.Lengths.Add(new Models.StatCount(label, lengths.GetValueOrDefault(key)));
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT AVG(rt) FROM (SELECT {RuntimeOrFileSql} AS rt FROM movies m WHERE {Here}) WHERE rt > 0";
            var o = cmd.ExecuteScalar();
            s.AverageLength = o is double avg ? (int)Math.Round(avg) : 0;
        }

        s.Genres = Groups($@"
            SELECT g.name, COUNT(DISTINCT m.id) FROM genres g
              JOIN movie_genres mg ON mg.genre_id = g.id JOIN movies m ON m.id = mg.movie_id
             WHERE {Here} GROUP BY g.id ORDER BY 2 DESC LIMIT 8")
            .Select(g => new Models.StatCount(g.Key, g.Count)).ToList();

        // Countries: a film made in several is counted under each
        var countries = new Dictionary<string, int>();
        foreach (var (raw, count) in Groups($"SELECT COALESCE(NULLIF(m.countries, ''), m.country), COUNT(*) FROM movies m WHERE {Here} GROUP BY 1"))
            foreach (var part in raw.Split(new[] { '\n', '\r', '/', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
            {
                var name = part switch
                {
                    "USA" or "US" or "United States" or "United States of America" => "United States",
                    "UK" or "Great Britain" => "United Kingdom",
                    _ => part,
                };
                countries[name] = countries.GetValueOrDefault(name) + count;
            }
        s.Countries = countries.OrderByDescending(p => p.Value).Take(8).Select(p => new Models.StatCount(p.Key, p.Value)).ToList();

        // Certifications as written, with "Rated R for language" read as R and
        // the spellings of "not rated" together
        var certs = Groups($"SELECT m.mpaa, COUNT(*) FROM movies m WHERE {Here} AND TRIM(COALESCE(m.mpaa, '')) != '' GROUP BY 1");
        s.Certified = certs.Sum(c => c.Count);
        s.Certifications = Fold(certs, c =>
        {
            if (c.StartsWith("US:", StringComparison.OrdinalIgnoreCase)) c = c[3..].Trim();
            if (c.StartsWith("Rated ", StringComparison.OrdinalIgnoreCase)) c = c[6..].Split(' ')[0];
            return c.ToUpperInvariant() is "NR" or "NOT RATED" or "UNRATED" ? "Not rated" : c;
        }, 6);

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT (SELECT COUNT(DISTINCT ms.set_id) FROM movie_sets ms JOIN movies m ON m.id = ms.movie_id WHERE {Here}),
                       (SELECT COUNT(DISTINCT ms.movie_id) FROM movie_sets ms JOIN movies m ON m.id = ms.movie_id WHERE {Here})";
            using var r = cmd.ExecuteReader();
            r.Read();
            s.CollectionCount = (int)r.GetInt64(0);
            s.MoviesInCollections = (int)r.GetInt64(1);
        }
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT st.id, st.name, COUNT(DISTINCT m.id) FROM sets st
                  JOIN movie_sets ms ON ms.set_id = st.id JOIN movies m ON m.id = ms.movie_id
                 WHERE {Here} GROUP BY st.id ORDER BY 3 DESC, st.name LIMIT 6";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                s.Collections.Add(new Models.StatCount(r.GetString(1), (int)r.GetInt64(2), r.GetInt64(0).ToString()));
        }

        // v4.8.0 (#25): the TV shows, for their own section (missing shows left out, as the sidebar does)
        const string ShowsHere = "s.is_missing = 0 AND s.archived_at IS NULL";
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT COALESCE(SUM(COALESCE(NULLIF(e.runtime, 0), CAST(ROUND(e.duration_seconds / 60.0) AS INTEGER))), 0),
                       COALESCE(SUM(e.file_size_bytes), 0)
                  FROM tv_episodes e JOIN tv_shows s ON s.id = e.show_id WHERE {ShowsHere}";
            using var r = cmd.ExecuteReader();
            r.Read();
            s.TvRuntimeMinutes = r.GetInt64(0);
            s.TvBytes = r.GetInt64(1);
        }
        var shows = new List<(int Id, string Title, int Episodes, int Watched)>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT s.id, s.title,
                       (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id = s.id),
                       (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id = s.id AND e.is_watched = 1)
                  FROM tv_shows s WHERE {ShowsHere}";
            using var r = cmd.ExecuteReader();
            while (r.Read()) shows.Add((r.GetInt32(0), r.GetString(1), (int)r.GetInt64(2), (int)r.GetInt64(3)));
        }
        // a show without episodes on disk has nothing to watch yet, so it isn't counted
        var withEpisodes = shows.Where(x => x.Episodes > 0).ToList();
        s.TvProgress = new List<Models.StatCount>
        {
            new("Finished", withEpisodes.Count(x => x.Watched == x.Episodes)),
            new("In progress", withEpisodes.Count(x => x.Watched > 0 && x.Watched < x.Episodes)),
            new("Not started", withEpisodes.Count(x => x.Watched == 0)),
        };
        s.TvBiggest = shows.OrderByDescending(x => x.Episodes).ThenBy(x => x.Title).Take(6)
            .Select(x => new Models.ShowCount(x.Id, x.Title, x.Episodes, x.Watched)).ToList();
        s.TvStatus = Fold(Groups($"SELECT s.status, COUNT(*) FROM tv_shows s WHERE {ShowsHere} GROUP BY 1"),
            st => st == "" ? null : st, 5);
        s.TvGenres = Groups($@"
            SELECT g.name, COUNT(DISTINCT s.id) FROM genres g
              JOIN tv_show_genres sg ON sg.genre_id = g.id JOIN tv_shows s ON s.id = sg.show_id
             WHERE {ShowsHere} GROUP BY g.id ORDER BY 2 DESC, g.name LIMIT 8")
            .Select(g => new Models.StatCount(g.Key, g.Count)).ToList();
        // studios and networks as the .nfo lists them, each one counted
        var studios = new Dictionary<string, int>();
        foreach (var (raw, count) in Groups($"SELECT COALESCE(NULLIF(s.studios, ''), s.studio), COUNT(*) FROM tv_shows s WHERE {ShowsHere} GROUP BY 1"))
            foreach (var name in raw.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct())
                studios[name] = studios.GetValueOrDefault(name) + count;
        s.TvStudios = studios.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(6)
            .Select(p => new Models.StatCount(p.Key, p.Value)).ToList();
        s.TvQuality = QualityList(Groups($"SELECT {QualitySql("e")}, COUNT(*) FROM tv_episodes e JOIN tv_shows s ON s.id = e.show_id WHERE {ShowsHere} GROUP BY 1"));

        // Watched per month from the watch log, for the last 12 months it covers.
        // A movie played and marked watched in the same month counts once.
        var perMonth = new Dictionary<(string Month, string Kind), int>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT strftime('%Y-%m', watched_at, 'unixepoch', 'localtime'), item_kind, COUNT(DISTINCT item_id)
                  FROM watch_events
                 WHERE action IN ('played', 'watched', 'marked_watched') AND watched_at > 0
                 GROUP BY 1, 2";
            using var r = cmd.ExecuteReader();
            while (r.Read()) perMonth[(r.GetString(0), r.GetString(1))] = (int)r.GetInt64(2);
        }
        if (perMonth.Count > 0)
        {
            var thisMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
            var first = perMonth.Keys.Select(k => DateTime.ParseExact(k.Month, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)).Min();
            if (first < thisMonth.AddMonths(-11)) first = thisMonth.AddMonths(-11);
            for (var m = first; m <= thisMonth; m = m.AddMonths(1))
            {
                var key = m.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                s.Months.Add(new Models.MonthCount(m, perMonth.GetValueOrDefault((key, "movie")), perMonth.GetValueOrDefault((key, "episode"))));
            }
        }

        // The people you have the most films of, with how many of those you've watched
        List<Models.PersonCount> People(string sql)
        {
            var list = new List<Models.PersonCount>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new Models.PersonCount(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), (int)r.GetInt64(2), (int)r.GetInt64(3)));
            return list;
        }
        // counted on movie_actors alone, then the top ones get their names (the quicker way round)
        s.Actors = People($@"
            SELECT a.name, a.thumb, t.n, t.w
              FROM (SELECT ma.actor_id AS id, COUNT(DISTINCT m.id) AS n,
                           COUNT(DISTINCT CASE WHEN m.is_watched = 1 THEN m.id END) AS w
                      FROM movie_actors ma JOIN movies m ON m.id = ma.movie_id
                     WHERE {Here} GROUP BY ma.actor_id) t
              JOIN actors a ON a.id = t.id
             ORDER BY t.n DESC, a.name LIMIT 8");
        // a director's photo, when they also act in something here
        s.Directors = People($@"
            SELECT t.name, (SELECT a.thumb FROM actors a WHERE a.name = t.name AND a.thumb IS NOT NULL LIMIT 1), t.n, t.w
              FROM (SELECT d.name, COUNT(DISTINCT m.id) AS n, COUNT(DISTINCT CASE WHEN m.is_watched = 1 THEN m.id END) AS w
                      FROM directors d JOIN movie_directors md ON md.director_id = d.id JOIN movies m ON m.id = md.movie_id
                     WHERE {Here} GROUP BY d.id ORDER BY n DESC, d.name LIMIT 8) t
             ORDER BY t.n DESC, t.name");

        // Cards: the latest watched, and the best-rated not watched yet (with
        // enough votes to mean something), each film once
        const string CardColumns = $@"m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                   m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM movie_genres mg JOIN genres g ON g.id = mg.genre_id WHERE mg.movie_id = m.id) AS genres_csv,
                   m.is_watchlist";
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT {CardColumns}, MAX(e.watched_at) AS seen, {CardExtrasSql}
                  FROM watch_events e JOIN movies m ON m.id = e.item_id
                  LEFT JOIN drives d ON d.volume_serial = m.volume_serial
                 WHERE e.item_kind = 'movie' AND e.action IN ('played', 'watched', 'marked_watched') AND {Here}
                 GROUP BY m.id ORDER BY seen DESC LIMIT 12";
            using var r = cmd.ExecuteReader();
            while (r.Read()) s.RecentlyWatched.Add(ReadMovieRow(r, connected));
        }
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT {CardColumns}, {CardExtrasSql}
                  FROM movies m LEFT JOIN drives d ON d.volume_serial = m.volume_serial
                 WHERE {Here} AND m.is_watched = 0 AND m.rating > 0 AND COALESCE(m.votes, 0) >= 25000
                 ORDER BY m.rating DESC, m.votes DESC LIMIT 40";
            using var r = cmd.ExecuteReader();
            var seen = new HashSet<string>();
            while (r.Read() && s.WorthWatching.Count < 12)
            {
                var movie = ReadMovieRow(r, connected);
                if (seen.Add($"{movie.Title.Trim().ToLowerInvariant()}|{movie.Year}")) s.WorthWatching.Add(movie);
            }
        }
        return s;
    }

    // ── Preferences ──────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string? GetPref(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM preferences WHERE key=@k";
        cmd.Parameters.AddWithValue("@k", key);
        return cmd.ExecuteScalar() as string;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetPref(string key, string value)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO preferences (key, value) VALUES (@k, @v)";
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.ExecuteNonQuery();
    }

    // ── Image cache ──────────────────────────────────────────────────────────

    // Not synchronized: cards ask during layout, and this reads no database
    public string? GetCachedImagePath(string? relPath)
    {
        if (relPath == null) return null;
        var full = Path.Combine(_dataDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(full) ? full : null;
    }

    // ── Scanner support ──────────────────────────────────────────────────────

    public SqliteConnection GetConnection() => _conn;

    /// <summary>
    /// Opens a fresh connection to the same DB file, fully independent of the
    /// shared <see cref="_conn"/>. Used by long-running write paths
    /// (scanner, copy export) so a transaction on their connection doesn't
    /// poison concurrent reads on the main connection — Microsoft.Data.Sqlite
    /// throws "Execute requires the command to have a transaction object …"
    /// when a connection has a pending local transaction and a command run
    /// against it doesn't carry that same transaction reference.
    /// WAL mode (set on _conn) is per-DB, so a second connection is safe.
    /// </summary>
    public SqliteConnection OpenNewConnection()
    {
        var dbPath = Path.Combine(_dataDir, "cinelibrary.db");
        var c = new SqliteConnection($"Data Source={dbPath}");
        c.Open();
        using var pr = c.CreateCommand();
        // v2.6 — same pragmas as the main connection so the scanner's
        // writer waits cooperatively when the UI thread also wants the
        // write lock (drive last-seen update, watched-toggle, etc).
        pr.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pr.ExecuteNonQuery();
        return c;
    }
    public string DataDir => _dataDir;

    // ── Statistics (v1.3) ───────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(int decade, int count, double avgRating)> GetMoviesByDecade()
    {
        var result = new List<(int, int, double)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 
                (year / 10) * 10 as decade,
                COUNT(*) as count,
                AVG(CAST(rating AS FLOAT)) as avgRating
            FROM movies
            WHERE year IS NOT NULL AND is_missing = 0 AND archived_at IS NULL
            GROUP BY (year / 10) * 10
            ORDER BY decade DESC";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add((
                reader.GetInt32(0),
                (int)reader.GetInt64(1),
                reader.IsDBNull(2) ? 0 : reader.GetDouble(2)
            ));
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<GenreFacet> GetTopDirectors(int limit = 10)
    {
        var result = new List<GenreFacet>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT d.name, COUNT(md.movie_id) as count
            FROM directors d
            LEFT JOIN movie_directors md ON d.id = md.director_id
            GROUP BY d.id, d.name
            ORDER BY count DESC
            LIMIT @limit";
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new GenreFacet
            {
                Name = reader.GetString(0),
                Count = (int)reader.GetInt64(1)
            });
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<GenreFacet> GetTopActors(int limit = 10)
    {
        var result = new List<GenreFacet>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT a.name, COUNT(DISTINCT ma.movie_id) as count
            FROM actors a
            LEFT JOIN movie_actors ma ON a.id = ma.actor_id
            GROUP BY a.id, a.name
            ORDER BY count DESC
            LIMIT @limit";
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new GenreFacet
            {
                Name = reader.GetString(0),
                Count = (int)reader.GetInt64(1)
            });
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public (int watched, int total, double percent) GetWatchProgress()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT
                SUM(CASE WHEN is_watched = 1 THEN 1 ELSE 0 END) as watched,
                COUNT(*) as total
            FROM movies
            WHERE is_missing = 0 AND archived_at IS NULL";

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            int watched = reader.IsDBNull(0) ? 0 : (int)reader.GetInt64(0);
            int total = (int)reader.GetInt64(1);
            double percent = total > 0 ? (watched * 100.0 / total) : 0;
            return (watched, total, percent);
        }
        return (0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public double GetTotalRuntimeHours()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT SUM(CAST(runtime AS FLOAT)) FROM movies WHERE runtime IS NOT NULL AND is_missing = 0 AND archived_at IS NULL";

        var result = cmd.ExecuteScalar();
        if (result is not DBNull && result != null)
        {
            return (double)result / 60.0; // Convert minutes to hours
        }
        return 0;
    }

    /// <summary>5.5.1: for the sidebar's Favorites, counted as To Watch is.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetFavoritesCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE is_favorite = 1 AND is_missing = 0 AND archived_at IS NULL";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetWatchlistCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE is_watchlist = 1 AND is_missing = 0 AND archived_at IS NULL";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    // v4.8.0: one actor or none, the movies a Fetch missing info can give a cast
    private const string FewCastSql = "(SELECT COUNT(*) FROM movie_actors fa WHERE fa.movie_id = m.id) <= 1";

    /// <summary>v4.8.0: the sidebar's Missing cast count.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetFewCastCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM movies m WHERE m.archived_at IS NULL AND {FewCastSql}";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    /// <summary>v2.8.2 — count of movies carrying a note (for the Notes pill badge).</summary>
    // 5.3.2: a note of yours, or one in the .nfo (tinyMediaManager's <user_note>)
    private const string MovieHasNoteSql =
        "((m.note IS NOT NULL AND TRIM(m.note) != '') OR (m.nfo_note IS NOT NULL AND TRIM(m.nfo_note) != ''))";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetNotesCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM movies m WHERE {MovieHasNoteSql} AND m.archived_at IS NULL";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    // ── Browse pages (v2.1.0) ────────────────────────────────────────────────

    /// <summary>One entry in a browse-by-X grid: a category label, how
    /// many movies it has, and a representative fanart for the banner.</summary>
    public record BrowseEntry(string Key, string Label, int Count, string? SampleFanart, string? SamplePoster, int Shows = 0);

    public enum BrowseFacet { Genre, Decade, Rating, Studio }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<BrowseEntry> GetBrowseEntries(BrowseFacet facet)
    {
        return facet switch
        {
            BrowseFacet.Genre   => BrowseByGenre(),
            BrowseFacet.Decade  => BrowseByDecade(),
            BrowseFacet.Rating  => BrowseByRating(),
            BrowseFacet.Studio  => BrowseByStudio(),
            _ => new()
        };
    }

    private List<BrowseEntry> BrowseByGenre()
    {
        var list = new List<BrowseEntry>();
        using var cmd = _conn.CreateCommand();
        // For each genre: count + a representative fanart from a high-rated member.
        // v4.8.0 (#25): its TV shows too, and the genres only shows have (TMDb's TV
        // genres, like Sci-Fi & Fantasy), with a show's picture when no movie has one.
        cmd.CommandText = @"
            SELECT name, c, sc, COALESCE(fanart, show_fanart), COALESCE(poster, show_poster) FROM (
            SELECT g.name,
                   (SELECT COUNT(DISTINCT m.id) FROM movie_genres mg
                     JOIN movies m ON m.id=mg.movie_id AND m.is_missing=0 AND m.archived_at IS NULL
                    WHERE mg.genre_id=g.id) AS c,
                   (SELECT COUNT(DISTINCT s.id) FROM tv_show_genres sg
                     JOIN tv_shows s ON s.id=sg.show_id AND s.is_missing=0 AND s.archived_at IS NULL
                    WHERE sg.genre_id=g.id) AS sc,
                   (SELECT m2.local_fanart FROM movies m2
                    JOIN movie_genres mg2 ON mg2.movie_id=m2.id
                    WHERE mg2.genre_id=g.id AND m2.local_fanart IS NOT NULL AND m2.is_missing=0 AND m2.archived_at IS NULL
                    ORDER BY COALESCE(m2.rating,0) DESC LIMIT 1) AS fanart,
                   (SELECT m3.local_poster FROM movies m3
                    JOIN movie_genres mg3 ON mg3.movie_id=m3.id
                    WHERE mg3.genre_id=g.id AND m3.local_poster IS NOT NULL AND m3.is_missing=0 AND m3.archived_at IS NULL
                    ORDER BY COALESCE(m3.rating,0) DESC LIMIT 1) AS poster,
                   (SELECT s2.local_fanart FROM tv_shows s2
                    JOIN tv_show_genres sg2 ON sg2.show_id=s2.id
                    WHERE sg2.genre_id=g.id AND s2.local_fanart IS NOT NULL AND s2.is_missing=0 AND s2.archived_at IS NULL
                    ORDER BY COALESCE(s2.rating,0) DESC LIMIT 1) AS show_fanart,
                   (SELECT s3.local_poster FROM tv_shows s3
                    JOIN tv_show_genres sg3 ON sg3.show_id=s3.id
                    WHERE sg3.genre_id=g.id AND s3.local_poster IS NOT NULL AND s3.is_missing=0 AND s3.archived_at IS NULL
                    ORDER BY COALESCE(s3.rating,0) DESC LIMIT 1) AS show_poster
            FROM genres g)
            WHERE c + sc > 0
            ORDER BY c + sc DESC, name ASC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BrowseEntry(
                Key: r.GetString(0),
                Label: r.GetString(0),
                Count: r.GetInt32(1),
                SampleFanart: r.IsDBNull(3) ? null : r.GetString(3),
                SamplePoster: r.IsDBNull(4) ? null : r.GetString(4),
                Shows: r.GetInt32(2)));
        }
        return list;
    }

    private List<BrowseEntry> BrowseByDecade()
    {
        var list = new List<BrowseEntry>();
        using var cmd = _conn.CreateCommand();
        // Group by decade = (year/10)*10 — e.g. 2024 → 2020
        cmd.CommandText = @"
            SELECT (m.year/10)*10 AS decade,
                   COUNT(*) c,
                   (SELECT local_fanart FROM movies m2
                    WHERE (m2.year/10)*10 = (m.year/10)*10 AND m2.local_fanart IS NOT NULL AND m2.is_missing=0 AND m2.archived_at IS NULL
                    ORDER BY COALESCE(m2.rating,0) DESC LIMIT 1) AS fanart,
                   (SELECT local_poster FROM movies m3
                    WHERE (m3.year/10)*10 = (m.year/10)*10 AND m3.local_poster IS NOT NULL AND m3.is_missing=0 AND m3.archived_at IS NULL
                    ORDER BY COALESCE(m3.rating,0) DESC LIMIT 1) AS poster
            FROM movies m
            WHERE m.year IS NOT NULL AND m.is_missing=0 AND m.archived_at IS NULL
            GROUP BY decade
            ORDER BY decade DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var dec = r.GetInt32(0);
            list.Add(new BrowseEntry(
                Key: dec.ToString(),
                Label: $"{dec}s",
                Count: r.GetInt32(1),
                SampleFanart: r.IsDBNull(2) ? null : r.GetString(2),
                SamplePoster: r.IsDBNull(3) ? null : r.GetString(3)));
        }
        return list;
    }

    private List<BrowseEntry> BrowseByRating()
    {
        // Buckets: 9+, 8–9, 7–8, 6–7, 5–6, <5
        var bands = new (string key, string label, double lo, double hi)[]
        {
            ("9",  "9+ Stars",   9.0, 10.1),
            ("8",  "8–9 Stars",  8.0, 9.0),
            ("7",  "7–8 Stars",  7.0, 8.0),
            ("6",  "6–7 Stars",  6.0, 7.0),
            ("5",  "5–6 Stars",  5.0, 6.0),
            ("0",  "Under 5",    0.0, 5.0),
        };
        var list = new List<BrowseEntry>();
        foreach (var b in bands)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*),
                       (SELECT local_fanart FROM movies WHERE rating >= @lo AND rating < @hi AND local_fanart IS NOT NULL AND is_missing=0 AND archived_at IS NULL
                        ORDER BY rating DESC LIMIT 1),
                       (SELECT local_poster FROM movies WHERE rating >= @lo AND rating < @hi AND local_poster IS NOT NULL AND is_missing=0 AND archived_at IS NULL
                        ORDER BY rating DESC LIMIT 1)
                FROM movies WHERE rating >= @lo AND rating < @hi AND is_missing=0 AND archived_at IS NULL";
            cmd.Parameters.AddWithValue("@lo", b.lo);
            cmd.Parameters.AddWithValue("@hi", b.hi);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) continue;
            var count = r.GetInt32(0);
            if (count == 0) continue;
            list.Add(new BrowseEntry(
                Key: b.key, Label: b.label, Count: count,
                SampleFanart: r.IsDBNull(1) ? null : r.GetString(1),
                SamplePoster: r.IsDBNull(2) ? null : r.GetString(2)));
        }
        return list;
    }

    private List<BrowseEntry> BrowseByStudio()
    {
        var list = new List<BrowseEntry>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT studio,
                   COUNT(*),
                   (SELECT local_fanart FROM movies m2 WHERE m2.studio=m.studio AND m2.local_fanart IS NOT NULL AND m2.is_missing=0 AND m2.archived_at IS NULL
                    ORDER BY COALESCE(m2.rating,0) DESC LIMIT 1),
                   (SELECT local_poster FROM movies m3 WHERE m3.studio=m.studio AND m3.local_poster IS NOT NULL AND m3.is_missing=0 AND m3.archived_at IS NULL
                    ORDER BY COALESCE(m3.rating,0) DESC LIMIT 1)
            FROM movies m
            WHERE m.studio IS NOT NULL AND m.studio <> '' AND m.is_missing=0 AND m.archived_at IS NULL
            GROUP BY m.studio
            HAVING COUNT(*) > 1
            ORDER BY COUNT(*) DESC, m.studio ASC
            LIMIT 60";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BrowseEntry(
                Key: r.GetString(0),
                Label: r.GetString(0),
                Count: r.GetInt32(1),
                SampleFanart: r.IsDBNull(2) ? null : r.GetString(2),
                SamplePoster: r.IsDBNull(3) ? null : r.GetString(3)));
        }
        return list;
    }

    /// <summary>Collection grid entries — uses each set's highest-rated
    /// member's poster as the cover.</summary>
    public record CollectionEntry(int Id, string Name, int Count, string? CoverPoster,
        int Watched, int? LatestYear, long LastAdded);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<CollectionEntry> GetCollectionGrid()
    {
        var list = new List<CollectionEntry>();
        using var cmd = _conn.CreateCommand();
        // Only real franchises: at least 2 online movies in the same set.
        // (A "set" with one member is just MediaElch noise — TMDB sometimes
        // assigns single films to a one-entry collection.)
        cmd.CommandText = @"
            SELECT s.id, s.name, COUNT(DISTINCT m2.id) c,
                   (SELECT local_poster FROM movies m
                    JOIN movie_sets ms2 ON ms2.movie_id=m.id
                    WHERE ms2.set_id=s.id AND m.local_poster IS NOT NULL AND m.is_missing=0 AND m.archived_at IS NULL
                    ORDER BY COALESCE(m.rating,0) DESC LIMIT 1) AS cover,
                   COUNT(DISTINCT CASE WHEN m2.is_watched=1 THEN m2.id END) AS watched,
                   MAX(m2.year), COALESCE(MAX(m2.date_added),0)
            FROM sets s
            JOIN movie_sets ms ON ms.set_id=s.id
            JOIN movies m2 ON m2.id=ms.movie_id AND m2.is_missing=0 AND m2.archived_at IS NULL
            GROUP BY s.id
            HAVING c >= 2
            ORDER BY s.name ASC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new CollectionEntry(
                Id: r.GetInt32(0),
                Name: r.GetString(1),
                Count: r.GetInt32(2),
                CoverPoster: r.IsDBNull(3) ? null : r.GetString(3),
                Watched: r.GetInt32(4),
                LatestYear: r.IsDBNull(5) ? null : r.GetInt32(5),
                LastAdded: r.GetInt64(6)));
        }
        return list;
    }

    // ── User Lists (v1.9.2) ──────────────────────────────────────────────────

    public record UserList(int Id, string Name, int MovieCount);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<UserList> GetUserLists()
    {
        var list = new List<UserList>();
        using var cmd = _conn.CreateCommand();
        // v2.8.2 — count movies + shows so the badge reflects the whole list.
        cmd.CommandText = @"SELECT ul.id, ul.name,
                                   (SELECT COUNT(*) FROM user_list_movies lm
                                     JOIN movies mv ON mv.id=lm.movie_id AND mv.archived_at IS NULL
                                     WHERE lm.list_id=ul.id)
                                 + (SELECT COUNT(*) FROM user_list_shows s WHERE s.list_id=ul.id) AS cnt
                            FROM user_lists ul
                            ORDER BY ul.sort_order, ul.name";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new UserList(r.GetInt32(0), r.GetString(1),
                                  r.IsDBNull(2) ? 0 : r.GetInt32(2)));
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int CreateUserList(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) throw new ArgumentException("List name is empty");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO user_lists (name) VALUES (@n); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@n", trimmed);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RenameUserList(int listId, string newName)
    {
        var trimmed = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE user_lists SET name=@n WHERE id=@id";
        cmd.Parameters.AddWithValue("@n", trimmed);
        cmd.Parameters.AddWithValue("@id", listId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DeleteUserList(int listId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM user_lists WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", listId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddMovieToUserList(int listId, int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO user_list_movies (list_id, movie_id) VALUES (@l, @m)";
        cmd.Parameters.AddWithValue("@l", listId);
        cmd.Parameters.AddWithValue("@m", movieId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveMovieFromUserList(int listId, int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM user_list_movies WHERE list_id=@l AND movie_id=@m";
        cmd.Parameters.AddWithValue("@l", listId);
        cmd.Parameters.AddWithValue("@m", movieId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    /// <summary>
    /// Source-folder info for every movie in a user list. Used by the
    /// "Copy movies to folder" feature (#bucket-style export).
    /// </summary>
    public record MovieCopySource(int Id, string Title, string VolumeSerial, string FolderRelPath, int? Year);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MovieCopySource> GetMoviesForCopy(int listId)
    {
        var list = new List<MovieCopySource>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT m.id, m.title, m.volume_serial, m.folder_rel_path, m.year
                            FROM user_list_movies ulm
                            JOIN movies m ON m.id = ulm.movie_id
                            WHERE ulm.list_id = @id AND m.is_missing = 0 AND m.archived_at IS NULL
                            ORDER BY m.sort_title";
        cmd.Parameters.AddWithValue("@id", listId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new MovieCopySource(
                Id: r.GetInt32(0),
                Title: r.GetString(1),
                VolumeSerial: r.GetString(2),
                FolderRelPath: r.GetString(3),
                Year: r.IsDBNull(4) ? null : r.GetInt32(4)));
        }
        return list;
    }

    /// <summary>List IDs that already contain this movie. Used for menu state.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public HashSet<int> GetUserListsForMovie(int movieId)
    {
        var set = new HashSet<int>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT list_id FROM user_list_movies WHERE movie_id=@m";
        cmd.Parameters.AddWithValue("@m", movieId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt32(0));
        return set;
    }

    /// <summary>
    /// List names that contain this movie. v2.7 — used by the per-movie
    /// state sidecar so list membership travels with the drive.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<string> GetUserListNamesForMovie(int movieId)
    {
        var names = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ul.name FROM user_lists ul
              JOIN user_list_movies ulm ON ulm.list_id = ul.id
             WHERE ulm.movie_id = @m
             ORDER BY ul.name";
        cmd.Parameters.AddWithValue("@m", movieId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) names.Add(r.GetString(0));
        return names;
    }

    /// <summary>
    /// Movies with any non-default personal state — used by the v2.7
    /// sidecar sweep so we only touch folders that actually carry data
    /// worth exporting. Optionally restrict to a single drive serial.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<int> GetMoviesWithPersonalState(string? volumeSerial = null)
    {
        var ids = new List<int>();
        using var cmd = _conn.CreateCommand();
        var where = @"
            archived_at IS NULL AND
            (is_watched=1 OR is_favorite=1 OR is_watchlist=1
             OR (last_played_at IS NOT NULL AND last_played_at > 0)
             OR (note IS NOT NULL AND TRIM(note) != '')
             OR resume_ms > 0
             OR play_count > 0
             OR EXISTS (SELECT 1 FROM track_choices t WHERE t.kind='m' AND t.id = movies.id)
             OR EXISTS (SELECT 1 FROM user_list_movies ulm
                          WHERE ulm.movie_id = movies.id))";
        if (volumeSerial != null)
        {
            cmd.CommandText = $"SELECT id FROM movies WHERE volume_serial=@s AND {where}";
            cmd.Parameters.AddWithValue("@s", volumeSerial);
        }
        else
        {
            cmd.CommandText = $"SELECT id FROM movies WHERE {where}";
        }
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    // ── TV Shows (v2.8) ──────────────────────────────────────────────────

    public Action<int>? TvShowStateChanged;  // wired by AppState → sidecar write
    private void RaiseTvShowStateChanged(int showId)
    { try { TvShowStateChanged?.Invoke(showId); } catch { } }

    // ── Show ↔ list membership (v2.8.2) ──────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddShowToUserList(int listId, int showId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO user_list_shows(list_id, show_id) VALUES(@l,@s)";
        cmd.Parameters.AddWithValue("@l", listId);
        cmd.Parameters.AddWithValue("@s", showId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveShowFromUserList(int listId, int showId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM user_list_shows WHERE list_id=@l AND show_id=@s";
        cmd.Parameters.AddWithValue("@l", listId);
        cmd.Parameters.AddWithValue("@s", showId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public HashSet<int> GetUserListsForShow(int showId)
    {
        var set = new HashSet<int>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT list_id FROM user_list_shows WHERE show_id=@s";
        cmd.Parameters.AddWithValue("@s", showId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt32(0));
        return set;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<string> GetUserListNamesForShow(int showId)
    {
        var names = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT ul.name FROM user_lists ul
              JOIN user_list_shows uls ON uls.list_id=ul.id
             WHERE uls.show_id=@s ORDER BY ul.name";
        cmd.Parameters.AddWithValue("@s", showId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) names.Add(r.GetString(0));
        return names;
    }

    /// <summary>Shows in a given user list — for the unified list view.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShowsInList(int listId, IReadOnlyDictionary<string, string> connected)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}
              FROM user_list_shows uls
              JOIN tv_shows s ON s.id = uls.show_id
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE uls.list_id=@l AND s.archived_at IS NULL
             ORDER BY s.sort_title, s.title";
        cmd.Parameters.AddWithValue("@l", listId);
        return ReadShowListItems(cmd, connected);
    }

    /// <summary>
    /// v4.0.0 — the shows behind the Favorites, To Watch and Continue Watching
    /// pages, shown as a row above the movies. Shows could be marked favorite or
    /// watchlist before, but no page listed them.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShowsForPage(TvShowPage page, IReadOnlyDictionary<string, string> connected)
    {
        using var cmd = _conn.CreateCommand();
        // v4.1.0: Continue Watching also gets the next episode, the first unwatched
        // by season then episode, as ▶ Play next on the show page picks it.
        // v4.8.0 (#25): Recently Added newest first, at most as many as its movies
        var order = page switch
        {
            TvShowPage.ContinueWatching => "(SELECT MAX(last_played_at) FROM tv_episodes e WHERE e.show_id=s.id) DESC, ",
            TvShowPage.RecentlyAdded => "s.date_added DESC, ",
            _ => "",
        };
        var limit = page == TvShowPage.RecentlyAdded ? " LIMIT 50" : "";
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}{(page == TvShowPage.ContinueWatching
                ? $@", (SELECT printf('S%02dE%02d', e.season, e.episode) FROM tv_episodes e
                      WHERE e.show_id=s.id AND e.is_watched=0 ORDER BY {NextEpisodeOrder} LIMIT 1)
                    , (SELECT e.resume_ms || ':' || COALESCE(NULLIF(e.runtime, 0) * 60000, e.duration_seconds * 1000, 0) FROM tv_episodes e
                      WHERE e.show_id=s.id AND e.is_watched=0 ORDER BY {NextEpisodeOrder} LIMIT 1)
                    , (SELECT MAX(e.last_played_at) FROM tv_episodes e WHERE e.show_id=s.id)"
                : "")}
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE s.is_missing = 0 AND s.archived_at IS NULL AND {TvShowPageWhere(page)}
             ORDER BY {order}s.sort_title, s.title{limit}";
        return ReadShowListItems(cmd, connected);
    }

    /// <summary>v4.8.0 (#25): a genre's TV shows, for the genre's page (By Genre).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShowsInGenre(string genre, IReadOnlyDictionary<string, string> connected)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE s.is_missing = 0 AND s.archived_at IS NULL
               AND EXISTS (SELECT 1 FROM tv_show_genres sg JOIN genres g ON g.id=sg.genre_id WHERE sg.show_id=s.id AND g.name=@genre)
             ORDER BY s.sort_title, s.title";
        cmd.Parameters.AddWithValue("@genre", genre);
        return ReadShowListItems(cmd, connected);
    }

    /// <summary>5.5.6 (#26): a tag's TV shows, yours or the .nfo's, as the Tags page counts them, for the tag's page.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShowsWithTag(int tagId, IReadOnlyDictionary<string, string> connected)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE s.is_missing = 0 AND s.archived_at IS NULL
               AND (EXISTS (SELECT 1 FROM tv_show_tags st WHERE st.show_id=s.id AND st.tag_id=@tag)
                    OR EXISTS (SELECT 1 FROM tv_show_nfo_tags nt WHERE nt.show_id=s.id AND nt.tag_id=@tag))
             ORDER BY s.sort_title, s.title";
        cmd.Parameters.AddWithValue("@tag", tagId);
        return ReadShowListItems(cmd, connected);
    }

    /// <summary>5.4.0: an actor's TV shows, for their page; or (<paramref name="gone"/>) the ones in Watched &amp; Gone.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShowsWithActor(string actor, IReadOnlyDictionary<string, string> connected, bool gone = false)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT {ShowListItemColumns}
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE {(gone ? "s.archived_at IS NOT NULL" : "s.is_missing = 0 AND s.archived_at IS NULL")}
               AND EXISTS (SELECT 1 FROM tv_show_actors sa JOIN actors a ON a.id=sa.actor_id
                            WHERE sa.show_id=s.id AND LOWER(a.name)=LOWER(@actor))
             ORDER BY s.sort_title, s.title";
        cmd.Parameters.AddWithValue("@actor", actor);
        return ReadShowListItems(cmd, connected);
    }

    /// <summary>v4.0.0 — how many shows <see cref="GetTvShowsForPage"/> returns, for the sidebar badges.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetTvShowPageCount(TvShowPage page)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM tv_shows s WHERE s.is_missing = 0 AND s.archived_at IS NULL AND {TvShowPageWhere(page)}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// 5.4.4: which episode of a show plays next: one part-way first (the one played last), then the first
    /// not watched by season and number, Specials (season 0) after the regular seasons. For the show page's
    /// Play, a show card's and Continue Watching.
    /// </summary>
    private const string NextEpisodeOrder = @"(COALESCE(e.resume_ms, 0) > 0) DESC,
        CASE WHEN COALESCE(e.resume_ms, 0) > 0 THEN COALESCE(e.last_played_at, 0) END DESC, (e.season = 0), e.season, e.episode";

    /// <summary>
    /// v4.1.0 — what a show card's hover panel shows: up to three genres, the
    /// number of seasons (Specials not counted) and the next episode (NextEpisodeOrder),
    /// with where it was left (5.4.4), as ▶ Play on the show page picks it.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string Genres, int Seasons, int? NextId, string? NextCode, string? NextFile, long NextResumeMs) GetShowHoverInfo(int showId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT (SELECT group_concat(name, ' · ') FROM (
                        SELECT g.name FROM tv_show_genres sg JOIN genres g ON g.id=sg.genre_id
                         WHERE sg.show_id=@id ORDER BY g.name LIMIT 3)),
                   (SELECT COUNT(DISTINCT season) FROM tv_episodes WHERE show_id=@id AND season > 0),
                   n.id, printf('S%02dE%02d', n.season, n.episode), n.video_file_rel_path, COALESCE(n.resume_ms, 0)
              FROM (SELECT 1)
              LEFT JOIN (SELECT e.id, e.season, e.episode, e.video_file_rel_path, e.resume_ms FROM tv_episodes e
                          WHERE e.show_id=@id AND e.is_watched=0
                          ORDER BY " + NextEpisodeOrder + " LIMIT 1) n";
        cmd.Parameters.AddWithValue("@id", showId);
        using var r = cmd.ExecuteReader();
        r.Read();
        var hasNext = !r.IsDBNull(2);
        return (r.IsDBNull(0) ? "" : r.GetString(0), r.GetInt32(1),
                hasNext ? r.GetInt32(2) : null,
                hasNext ? r.GetString(3) : null,
                hasNext && !r.IsDBNull(4) ? r.GetString(4) : null,
                hasNext ? r.GetInt64(5) : 0);
    }

    public enum TvShowPage { Favorites, Watchlist, ContinueWatching, Notes, RecentlyAdded }

    // In progress = some episodes watched and some not, as on All TV Shows.
    private static string TvShowPageWhere(TvShowPage page) => page switch
    {
        TvShowPage.Favorites => "s.is_favorite = 1",
        TvShowPage.Watchlist => "s.is_watchlist = 1",
        TvShowPage.Notes => "((s.note IS NOT NULL AND TRIM(s.note) != '') OR (s.nfo_note IS NOT NULL AND TRIM(s.nfo_note) != ''))",   // v4.3.0; 5.3.2: or the .nfo's
        // v4.8.0 (#25): the shows added since the oldest of Recently Added's 50 movies
        // (all of them when there are no movies), so the page covers one stretch of time
        TvShowPage.RecentlyAdded => @"s.date_added >= COALESCE((SELECT MIN(date_added) FROM (
               SELECT date_added FROM movies WHERE is_missing=0 AND archived_at IS NULL
                ORDER BY date_added DESC, id DESC LIMIT 50)), 0)",
        _ => @"EXISTS (SELECT 1 FROM tv_episodes e WHERE e.show_id=s.id AND e.is_watched=1)
               AND EXISTS (SELECT 1 FROM tv_episodes e WHERE e.show_id=s.id AND e.is_watched=0)",
    };

    private const string ShowListItemColumns = @"s.id, s.title, s.year, s.rating, s.local_poster, s.is_missing,
                   s.volume_serial, d.label, s.is_favorite, s.is_watchlist,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id),
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id AND e.is_watched=1)";

    private static List<Models.TvShowListItem> ReadShowListItems(SqliteCommand cmd, IReadOnlyDictionary<string, string> connected)
    {
        var list = new List<Models.TvShowListItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(6);
            list.Add(new Models.TvShowListItem
            {
                Id = r.GetInt32(0), Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                LocalPoster = r.IsDBNull(4) ? null : r.GetString(4),
                IsMissing = r.GetInt32(5) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(7) ? null : r.GetString(7),
                IsFavorite = r.GetInt32(8) == 1,
                IsWatchlist = r.GetInt32(9) == 1,
                EpisodeCount = r.GetInt32(10),
                WatchedCount = r.GetInt32(11),
                IsOnline = connected.ContainsKey(serial),
                NextEpisode = r.FieldCount > 12 && !r.IsDBNull(12) ? r.GetString(12) : null,
                NextEpisodeLeft = r.FieldCount > 13 && !r.IsDBNull(13) ? EpisodeLeft(r.GetString(13)) : null,
                LastPlayed = r.FieldCount > 14 && !r.IsDBNull(14) ? r.GetInt64(14) : 0,
            });
        }
        return list;
    }

    /// <summary>Full episode detail incl. stream/file info — for the episode dialog.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public Models.TvEpisodeDetail? GetEpisodeDetail(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT e.id, e.show_id, e.season, e.episode, e.title, e.plot, e.aired,
                   e.rating, e.runtime, e.video_file_rel_path, e.local_thumb,
                   e.subtitle_languages, e.video_width, e.video_height, e.video_codec,
                   e.hdr_type, e.audio_codec, e.audio_channels, e.audio_languages,
                   e.duration_seconds, e.container_ext, e.file_size_bytes, e.is_watched,
                   s.title, s.volume_serial, e.is_favorite, e.note, e.play_count, e.last_played_at
              FROM tv_episodes e JOIN tv_shows s ON s.id=e.show_id
             WHERE e.id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new Models.TvEpisodeDetail
        {
            Id = r.GetInt32(0), ShowId = r.GetInt32(1),
            Season = r.GetInt32(2), Episode = r.GetInt32(3),
            Title = r.IsDBNull(4) ? "" : r.GetString(4),
            Plot = r.IsDBNull(5) ? null : r.GetString(5),
            Aired = r.IsDBNull(6) ? null : r.GetString(6),
            Rating = r.IsDBNull(7) ? null : r.GetDouble(7),
            Runtime = r.IsDBNull(8) ? null : r.GetInt32(8),
            VideoFileRelPath = r.IsDBNull(9) ? null : r.GetString(9),
            LocalThumb = r.IsDBNull(10) ? null : r.GetString(10),
            SubtitleLanguages = r.IsDBNull(11) ? null : r.GetString(11),
            VideoWidth = r.IsDBNull(12) ? null : r.GetInt32(12),
            VideoHeight = r.IsDBNull(13) ? null : r.GetInt32(13),
            VideoCodec = r.IsDBNull(14) ? null : r.GetString(14),
            HdrType = r.IsDBNull(15) ? null : r.GetString(15),
            AudioCodec = r.IsDBNull(16) ? null : r.GetString(16),
            AudioChannels = r.IsDBNull(17) ? null : r.GetString(17),
            AudioLanguages = r.IsDBNull(18) ? null : r.GetString(18),
            DurationSeconds = r.IsDBNull(19) ? null : r.GetInt32(19),
            ContainerExt = r.IsDBNull(20) ? null : r.GetString(20),
            FileSizeBytes = r.IsDBNull(21) ? null : r.GetInt64(21),
            IsWatched = r.GetInt32(22) == 1,
            ShowTitle = r.IsDBNull(23) ? "" : r.GetString(23),
            VolumeSerial = r.GetString(24),
            IsFavorite = !r.IsDBNull(25) && r.GetInt32(25) == 1,
            Note = r.IsDBNull(26) ? null : r.GetString(26),
            PlayCount = r.IsDBNull(27) ? 0 : r.GetInt32(27),
            LastPlayed = r.IsDBNull(28) ? 0 : r.GetInt64(28),
        };
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> GetTvShows(IReadOnlyDictionary<string, string> connected)
    {
        var list = new List<Models.TvShowListItem>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT s.id, s.title, s.year, s.rating, s.local_poster, s.is_missing,
                   s.volume_serial, d.label, s.is_favorite, s.is_watchlist,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id) AS ep_count,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id AND e.is_watched=1) AS watched_count,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM tv_show_genres sg JOIN genres g ON g.id=sg.genre_id WHERE sg.show_id=s.id) AS genres,
                   COALESCE(s.date_added, 0),
                   (SELECT COALESCE(MAX(e.last_played_at), 0) FROM tv_episodes e WHERE e.show_id=s.id) AS last_played
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
             WHERE s.archived_at IS NULL
             ORDER BY s.sort_title, s.title";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(6);
            list.Add(new Models.TvShowListItem
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                LocalPoster = r.IsDBNull(4) ? null : r.GetString(4),
                IsMissing = r.GetInt32(5) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(7) ? null : r.GetString(7),
                IsFavorite = r.GetInt32(8) == 1,
                IsWatchlist = r.GetInt32(9) == 1,
                EpisodeCount = r.GetInt32(10),
                WatchedCount = r.GetInt32(11),
                GenresCsv = r.IsDBNull(12) ? null : r.GetString(12),
                DateAdded = r.GetInt64(13),
                LastPlayed = r.GetInt64(14),
                IsOnline = connected.ContainsKey(serial),
            });
        }
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetTvShowCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM tv_shows WHERE is_missing=0 AND archived_at IS NULL";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvSeason> GetSeasons(int showId)
    {
        var list = new List<Models.TvSeason>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT season, COUNT(*) AS ep, SUM(CASE WHEN is_watched=1 THEN 1 ELSE 0 END) AS watched
              FROM tv_episodes WHERE show_id=@id GROUP BY season ORDER BY season";
        cmd.Parameters.AddWithValue("@id", showId);
        string? poster = null;
        using (var pc = _conn.CreateCommand())
        {
            pc.CommandText = "SELECT local_poster FROM tv_shows WHERE id=@id";
            pc.Parameters.AddWithValue("@id", showId);
            var o = pc.ExecuteScalar();
            poster = o == null || o == DBNull.Value ? null : (string)o;
        }
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new Models.TvSeason
            {
                ShowId = showId,
                Season = r.GetInt32(0),
                EpisodeCount = r.GetInt32(1),
                WatchedCount = r.IsDBNull(2) ? 0 : r.GetInt32(2),
                PosterPath = poster,
            });
        return list;
    }

    // "resume:length" in ms, from the Continue Watching query
    private static string? EpisodeLeft(string saved)
    {
        var parts = saved.Split(':');
        return long.Parse(parts[0]) is > 0 and var resume && long.Parse(parts[1]) is > 0 and var length && resume < length
            ? Models.TimeLeft.Text(length - resume) : null;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvEpisodeItem> GetEpisodes(int showId, int season, IReadOnlyDictionary<string, string> connected)
    {
        var list = new List<Models.TvEpisodeItem>();
        string serial = "";
        using (var sc = _conn.CreateCommand())
        {
            sc.CommandText = "SELECT volume_serial FROM tv_shows WHERE id=@id";
            sc.Parameters.AddWithValue("@id", showId);
            var o = sc.ExecuteScalar();
            serial = o == null || o == DBNull.Value ? "" : (string)o;
        }
        bool online = connected.ContainsKey(serial);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, season, episode, title, plot, aired, runtime, rating,
                   local_thumb, video_file_rel_path, is_watched, is_favorite, note,
                   video_width, video_height, resume_ms, duration_seconds
              FROM tv_episodes WHERE show_id=@id AND season=@se ORDER BY episode";
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.Parameters.AddWithValue("@se", season);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Models.TvEpisodeItem
            {
                Id = r.GetInt32(0),
                ShowId = showId,
                Season = r.GetInt32(1),
                Episode = r.GetInt32(2),
                Title = r.IsDBNull(3) ? "" : r.GetString(3),
                Plot = r.IsDBNull(4) ? null : r.GetString(4),
                Aired = r.IsDBNull(5) ? null : r.GetString(5),
                Runtime = r.IsDBNull(6) ? null : r.GetInt32(6),
                Rating = r.IsDBNull(7) ? null : r.GetDouble(7),
                LocalThumb = r.IsDBNull(8) ? null : r.GetString(8),
                VideoFileRelPath = r.IsDBNull(9) ? null : r.GetString(9),
                IsWatched = r.GetInt32(10) == 1,
                IsFavorite = !r.IsDBNull(11) && r.GetInt32(11) == 1,
                Note = r.IsDBNull(12) ? null : r.GetString(12),
                VideoWidth = r.IsDBNull(13) ? null : r.GetInt32(13),
                VideoHeight = r.IsDBNull(14) ? null : r.GetInt32(14),
                ResumeMs = r.IsDBNull(15) ? 0 : r.GetInt64(15),
                DurationSeconds = r.IsDBNull(16) ? null : r.GetInt32(16),
                VolumeSerial = serial,
                IsOnline = online,
            });
        }
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public Models.TvShowDetail? GetTvShowDetail(int showId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT s.id, s.title, s.year, s.rating, s.plot, s.mpaa, s.studio, s.status, s.premiered,
                   s.imdb_id, s.tmdb_id, s.local_poster, s.local_fanart, s.volume_serial,
                   s.folder_rel_path, s.is_favorite, s.is_watchlist, s.note, d.label,
                   s.original_title, s.tagline, s.runtime, s.studios, s.countries, s.creators, s.user_rating,
                   s.nfo_note, s.play_count
              FROM tv_shows s LEFT JOIN drives d ON d.volume_serial=s.volume_serial
             WHERE s.id=@id";
        cmd.Parameters.AddWithValue("@id", showId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var d = new Models.TvShowDetail
        {
            Id = r.GetInt32(0),
            Title = r.GetString(1),
            Year = r.IsDBNull(2) ? null : r.GetInt32(2),
            Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
            Plot = r.IsDBNull(4) ? null : r.GetString(4),
            Mpaa = r.IsDBNull(5) ? null : r.GetString(5),
            Studio = r.IsDBNull(6) ? null : r.GetString(6),
            Status = r.IsDBNull(7) ? null : r.GetString(7),
            Premiered = r.IsDBNull(8) ? null : r.GetString(8),
            ImdbId = r.IsDBNull(9) ? null : r.GetString(9),
            TmdbId = r.IsDBNull(10) ? null : r.GetString(10),
            LocalPoster = r.IsDBNull(11) ? null : r.GetString(11),
            LocalFanart = r.IsDBNull(12) ? null : r.GetString(12),
            VolumeSerial = r.GetString(13),
            FolderRelPath = r.IsDBNull(14) ? null : r.GetString(14),
            IsFavorite = r.GetInt32(15) == 1,
            IsWatchlist = r.GetInt32(16) == 1,
            Note = r.IsDBNull(17) ? null : r.GetString(17),
            DriveLabel = r.IsDBNull(18) ? null : r.GetString(18),
            OriginalTitle = r.IsDBNull(19) ? null : r.GetString(19),
            Tagline = r.IsDBNull(20) ? null : r.GetString(20),
            Runtime = r.IsDBNull(21) ? null : r.GetInt32(21),
            Studios = SplitLines(r.IsDBNull(22) ? null : r.GetString(22)),
            Countries = SplitLines(r.IsDBNull(23) ? null : r.GetString(23)),
            Creators = SplitLines(r.IsDBNull(24) ? null : r.GetString(24)),
            UserRating = r.IsDBNull(25) ? null : r.GetDouble(25),
            NfoNote = r.IsDBNull(26) ? null : r.GetString(26),   // 5.3.2
            PlayCount = r.IsDBNull(27) ? 0 : r.GetInt32(27),
        };
        r.Close();
        if (d.Studios.Count == 0 && d.Studio != null) d.Studios.Add(d.Studio);
        using (var rt = _conn.CreateCommand())
        {
            rt.CommandText = $"SELECT source, value, votes FROM tv_show_ratings WHERE show_id=@id ORDER BY {RatingOrder}";
            rt.Parameters.AddWithValue("@id", showId);
            using var rr = rt.ExecuteReader();
            while (rr.Read())
                d.AllRatings.Add((rr.GetString(0), rr.GetDouble(1), rr.IsDBNull(2) ? (int?)null : rr.GetInt32(2)));
        }
        // genres
        using (var g = _conn.CreateCommand())
        {
            g.CommandText = "SELECT genre.name FROM tv_show_genres sg JOIN genres genre ON genre.id=sg.genre_id WHERE sg.show_id=@id ORDER BY genre.name";
            g.Parameters.AddWithValue("@id", showId);
            using var gr = g.ExecuteReader();
            while (gr.Read()) d.Genres.Add(gr.GetString(0));
        }
        // actors
        using (var a = _conn.CreateCommand())
        {
            a.CommandText = @"SELECT ac.name, sa.role, ac.thumb FROM tv_show_actors sa
                JOIN actors ac ON ac.id=sa.actor_id WHERE sa.show_id=@id ORDER BY sa.sort_order LIMIT 30";
            a.Parameters.AddWithValue("@id", showId);
            using var ar = a.ExecuteReader();
            while (ar.Read())
                d.Actors.Add(new Models.Actor
                {
                    Name = ar.GetString(0),
                    Role = ar.IsDBNull(1) ? null : ar.GetString(1),
                    Thumb = ar.IsDBNull(2) ? null : ar.GetString(2),
                });
        }
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = "SELECT COUNT(*), SUM(CASE WHEN is_watched=1 THEN 1 ELSE 0 END) FROM tv_episodes WHERE show_id=@id";
            c.Parameters.AddWithValue("@id", showId);
            using var cr = c.ExecuteReader();
            if (cr.Read()) { d.EpisodeCount = cr.GetInt32(0); d.WatchedCount = cr.IsDBNull(1) ? 0 : cr.GetInt32(1); }
        }
        // 5.3.0: the episode played or marked watched last
        using (var c = _conn.CreateCommand())
        {
            c.CommandText = "SELECT season, episode, last_played_at FROM tv_episodes WHERE show_id=@id AND last_played_at>0 ORDER BY last_played_at DESC LIMIT 1";
            c.Parameters.AddWithValue("@id", showId);
            using var lr = c.ExecuteReader();
            if (lr.Read()) d.LastWatched = (lr.GetInt32(0), lr.GetInt32(1), lr.GetInt64(2));
        }
        d.Tags = GetTagNamesForShow(showId);
        d.NfoTags = GetNfoTagNames(showId, show: true);
        return d;
    }

    /// <summary>
    /// v4.6.0: every episode on disk of a show by its TMDb id, across all the
    /// show folders that carry it (e.g. one folder per season, each with its
    /// own tvshow.nfo), with the video file for double episodes.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(int Season, int Episode, string? VideoRel)> GetEpisodesOnDisk(int showId, string? tmdbId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(tmdbId)
            ? "SELECT season, episode, video_file_rel_path FROM tv_episodes WHERE show_id=@id"
            : @"SELECT e.season, e.episode, e.video_file_rel_path FROM tv_episodes e
                  JOIN tv_shows s ON s.id = e.show_id
                 WHERE s.id=@id OR (s.tmdb_id=@tm AND s.is_missing=0)";
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.Parameters.AddWithValue("@tm", (object?)tmdbId?.Trim() ?? DBNull.Value);
        var list = new List<(int, int, string?)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2)));
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetEpisodeWatched(int episodeId, bool watched)
    {
        int showId = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE tv_episodes SET is_watched=@w,
                last_played_at = CASE WHEN @w=1 AND (last_played_at IS NULL OR last_played_at=0)
                                       THEN strftime('%s','now') ELSE last_played_at END
                WHERE id=@id RETURNING show_id";
            cmd.Parameters.AddWithValue("@w", watched ? 1 : 0);
            cmd.Parameters.AddWithValue("@id", episodeId);
            var o = cmd.ExecuteScalar();
            if (o != null && o != DBNull.Value) showId = Convert.ToInt32(o);
        }
        LogWatchEvent("episode", episodeId, watched ? "marked_watched" : "marked_unwatched");
        if (showId != 0) RaiseTvShowStateChanged(showId);
    }

    /// <summary>v4.9.0 (#25): every episode of a show watched or unwatched, as Mark all
    /// watched does season by season, in one go: one write and one state-file save.
    /// Returns how many episodes changed.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int SetShowWatched(int showId, bool watched)
    {
        int changed;
        using (var tx = _conn.BeginTransaction())
        {
            using (var log = _conn.CreateCommand())
            {
                log.Transaction = tx;
                log.CommandText = @"INSERT INTO watch_events(item_kind, item_id, watched_at, action)
                    SELECT 'episode', id, strftime('%s','now'), @a FROM tv_episodes
                     WHERE show_id=@s AND COALESCE(is_watched, 0)<>@w";
                log.Parameters.AddWithValue("@a", watched ? "marked_watched" : "marked_unwatched");
                log.Parameters.AddWithValue("@s", showId);
                log.Parameters.AddWithValue("@w", watched ? 1 : 0);
                log.ExecuteNonQuery();
            }
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE tv_episodes SET is_watched=@w,
                    last_played_at = CASE WHEN @w=1 AND (last_played_at IS NULL OR last_played_at=0)
                                           THEN strftime('%s','now') ELSE last_played_at END
                    WHERE show_id=@s AND COALESCE(is_watched, 0)<>@w";
                cmd.Parameters.AddWithValue("@w", watched ? 1 : 0);
                cmd.Parameters.AddWithValue("@s", showId);
                changed = cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        if (changed > 0) RaiseTvShowStateChanged(showId);
        return changed;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void MarkEpisodePlayed(int episodeId)
    {
        int showId = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE tv_episodes SET last_played_at=strftime('%s','now') WHERE id=@id RETURNING show_id";
            cmd.Parameters.AddWithValue("@id", episodeId);
            var o = cmd.ExecuteScalar();
            if (o != null && o != DBNull.Value) showId = Convert.ToInt32(o);
        }
        LogWatchEvent("episode", episodeId, "played");
        if (showId != 0) RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetTvShowFavorite(int showId, bool fav)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_shows SET is_favorite=@v WHERE id=@id";
        cmd.Parameters.AddWithValue("@v", fav ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetTvShowWatchlist(int showId, bool wl)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_shows SET is_watchlist=@v WHERE id=@id";
        cmd.Parameters.AddWithValue("@v", wl ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    /// <summary>v4.3.0 (#17): the show's own note. The column, the show folder's
    /// state file and Backup have carried it since 2.8; nothing wrote it until now.
    /// Blank clears it.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetTvShowNote(int showId, string? note)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_shows SET note=@n WHERE id=@id";
        cmd.Parameters.AddWithValue("@n", string.IsNullOrWhiteSpace(note) ? (object)DBNull.Value : note.Trim());
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<int> GetTvShowsWithPersonalState(string? volumeSerial = null)
    {
        var ids = new List<int>();
        using var cmd = _conn.CreateCommand();
        var where = @"(is_favorite=1 OR is_watchlist=1 OR (note IS NOT NULL AND TRIM(note)!='')
                       OR EXISTS (SELECT 1 FROM track_choices t WHERE t.kind='s' AND t.id=tv_shows.id)
                       OR EXISTS (SELECT 1 FROM tv_episodes e WHERE e.show_id=tv_shows.id
                                   AND (e.is_watched=1 OR e.last_played_at>0 OR e.resume_ms>0)))";
        if (volumeSerial != null)
        {
            cmd.CommandText = $"SELECT id FROM tv_shows WHERE volume_serial=@s AND {where}";
            cmd.Parameters.AddWithValue("@s", volumeSerial);
        }
        else cmd.CommandText = $"SELECT id FROM tv_shows WHERE {where}";
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    /// <summary>
    /// Save user note to the row. Empty/null clears it.
    /// Sidecar file write is handled by the caller (needs the drive letter).
    /// </summary>
    /// <summary>5.5.1: forgets the .nfo's note (tinyMediaManager's &lt;user_note&gt;) when it's deleted here.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void ClearNfoNote(int id, bool show)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"UPDATE {(show ? "tv_shows" : "movies")} SET nfo_note=NULL WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetNote(int movieId, string? note)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET note=@n WHERE id=@id";
        cmd.Parameters.AddWithValue("@n", string.IsNullOrWhiteSpace(note) ? (object)DBNull.Value : note);
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    /// <summary>
    /// Stamps last_played_at = now for "Continue Watching" tracking.
    /// Called when the user hits Play in the detail dialog.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void MarkPlayed(int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET last_played_at = strftime('%s','now'), continue_hidden = 0 WHERE id=@id";   // 5.3.0: back in Continue Watching
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
        LogWatchEvent("movie", movieId, "played");
        RaisePersonalStateChanged(movieId);
    }

    /// <summary>5.3.0: last played in another player (which can't say how far), or in CineLibrary's,
    /// whose saved place then says whether it's in Continue Watching. True when that changed it.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool SetPlayedElsewhere(int movieId, bool elsewhere)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET played_elsewhere=@e WHERE id=@id AND COALESCE(played_elsewhere, 0) != @e";
        cmd.Parameters.AddWithValue("@e", elsewhere ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", movieId);
        return cmd.ExecuteNonQuery() > 0;
    }

    // ── v4.10.0 Built-in player ──────────────────────────────────────────────

    /// <summary>Where the built-in player stopped in a movie or episode (ms); 0 = from the start.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public long GetResumeMs(bool episode, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COALESCE(resume_ms, 0) FROM {(episode ? "tv_episodes" : "movies")} WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    /// <summary>No state event: it runs every few seconds while a video plays. The state
    /// file gets it when playback stops (AppState.SavePlaybackState).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetTrackChoice(bool episode, int id, TrackChoice choice)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            INSERT INTO track_choices (kind, id, audio, audio_index, subtitles, subtitle_index, subtitles_off, subtitle_delay_ms)
            VALUES ('{(episode ? "s" : "m")}', {(episode ? "(SELECT show_id FROM tv_episodes WHERE id=@id)" : "@id")}, @a, @ai, @s, @si, @off, @delay)
            ON CONFLICT (kind, id) DO UPDATE SET audio=@a, audio_index=@ai, subtitles=@s, subtitle_index=@si,
                                                 subtitles_off=@off, subtitle_delay_ms=@delay";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@a", (object?)choice.Audio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ai", choice.AudioIndex);
        cmd.Parameters.AddWithValue("@s", (object?)choice.Subtitles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@si", choice.SubtitleIndex);
        cmd.Parameters.AddWithValue("@off", choice.SubtitlesOff ? 1 : 0);
        cmd.Parameters.AddWithValue("@delay", choice.SubtitleDelayMs);
        cmd.ExecuteNonQuery();
    }

    /// <summary>The tracks chosen for a movie, or for the episode's whole show (the next episode
    /// keeps the language; how far its subtitles were out isn't known).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public TrackChoice? GetTrackChoice(bool episode, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT audio, audio_index, subtitles, subtitle_index, subtitles_off, subtitle_delay_ms
              FROM track_choices
             WHERE kind='{(episode ? "s" : "m")}' AND id={(episode ? "(SELECT show_id FROM tv_episodes WHERE id=@id)" : "@id")}";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new TrackChoice(r.IsDBNull(0) ? null : r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3),
                               r.GetInt32(4) == 1, episode ? 0 : r.GetInt32(5));
    }

    /// <summary>A title's saved tracks as they are, for a backup or a state file:
    /// kind 'm' with a movie id, 's' with a show id.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public TrackChoice? GetSavedTracks(char kind, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT audio, audio_index, subtitles, subtitle_index, subtitles_off, subtitle_delay_ms
                              FROM track_choices WHERE kind=@k AND id=@id";
        cmd.Parameters.AddWithValue("@k", kind.ToString());
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new TrackChoice(r.IsDBNull(0) ? null : r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3),
                               r.GetInt32(4) == 1, r.GetInt32(5));
    }

    /// <summary>Tracks from a backup or a state file. Those already chosen here stay, as with notes.</summary>
    internal static void RestoreTracks(SqliteConnection conn, SqliteTransaction tx, char kind, int id, TrackChoice tracks)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT OR IGNORE INTO track_choices (kind, id, audio, audio_index, subtitles, subtitle_index, subtitles_off, subtitle_delay_ms)
                            VALUES (@k, @id, @a, @ai, @s, @si, @off, @delay)";
        cmd.Parameters.AddWithValue("@k", kind.ToString());
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@a", (object?)tracks.Audio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ai", tracks.AudioIndex);
        cmd.Parameters.AddWithValue("@s", (object?)tracks.Subtitles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@si", tracks.SubtitleIndex);
        cmd.Parameters.AddWithValue("@off", tracks.SubtitlesOff ? 1 : 0);
        cmd.Parameters.AddWithValue("@delay", tracks.SubtitleDelayMs);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Where a movie stopped, from a backup or a state file: never over a place saved
    /// here, and not for a movie that has since been watched.</summary>
    internal static void RaisePlayCount(SqliteConnection conn, SqliteTransaction tx, int movieId, int count)
    {
        // The highest number wins: an .nfo, a state file and a backup can all tell of the same plays
        if (count <= 0) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE movies SET play_count=@n WHERE id=@id AND COALESCE(play_count, 0)<@n";
        cmd.Parameters.AddWithValue("@n", count);
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 5.3.2 (CLE #4): a movie whose .nfo says watched, or has plays, is marked
    /// watched. An .nfo never un-watches one, as with play counts.
    /// </summary>
    internal static void MarkWatchedFromNfo(SqliteConnection conn, SqliteTransaction tx, int movieId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE movies SET is_watched=1 WHERE id=@id AND COALESCE(is_watched, 0)=0";
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.2: a show's play count from its tvshow.nfo; the highest number wins, as for movies.</summary>
    internal static void RaiseShowPlayCount(SqliteConnection conn, SqliteTransaction tx, int showId, int count)
    {
        if (count <= 0) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE tv_shows SET play_count=@n WHERE id=@id AND COALESCE(play_count, 0)<@n";
        cmd.Parameters.AddWithValue("@n", count);
        cmd.Parameters.AddWithValue("@id", showId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>The built-in player reached the end of a film once more.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddPlay(int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET play_count=COALESCE(play_count, 0)+1 WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.0: how far from the end the credits start in an episode's season, when learned.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public long? GetCreditsFromEnd(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT o.from_end_ms FROM credits_offsets o
                              JOIN tv_episodes e ON e.show_id=o.show_id AND e.season=o.season WHERE e.id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        return cmd.ExecuteScalar() is long ms ? ms : null;
    }

    /// <summary>5.3.0: Next pressed this far from the end of an episode: the latest for its season.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetCreditsFromEnd(int episodeId, long fromEndMs)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT INTO credits_offsets(show_id, season, from_end_ms)
                            SELECT show_id, season, @ms FROM tv_episodes WHERE id=@id
                            ON CONFLICT(show_id, season) DO UPDATE SET from_end_ms=excluded.from_end_ms";
        cmd.Parameters.AddWithValue("@ms", fromEndMs);
        cmd.Parameters.AddWithValue("@id", episodeId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.0: an episode's season's intro (ms from the start), when learned.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (long Start, long End)? GetIntroSpan(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT i.start_ms, i.end_ms FROM intro_spans i
                              JOIN tv_episodes e ON e.show_id=i.show_id AND e.season=i.season WHERE e.id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetInt64(1)) : null;
    }

    /// <summary>5.3.0: the player was jumped from here to there near an episode's start: the latest for its season.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetIntroSpan(int episodeId, long startMs, long endMs)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT INTO intro_spans(show_id, season, start_ms, end_ms)
                            SELECT show_id, season, @s, @e FROM tv_episodes WHERE id=@id
                            ON CONFLICT(show_id, season) DO UPDATE SET start_ms=excluded.start_ms, end_ms=excluded.end_ms";
        cmd.Parameters.AddWithValue("@s", startMs);
        cmd.Parameters.AddWithValue("@e", endMs);
        cmd.Parameters.AddWithValue("@id", episodeId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.0: what TheIntroDB knows an item by: its IMDb and TMDB ids (the show's, for an episode) and the episode.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string? Imdb, string? Tmdb, int? Season, int? Episode) GetSkipLookup(bool episode, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = episode
            ? "SELECT s.imdb_id, s.tmdb_id, e.season, e.episode FROM tv_episodes e JOIN tv_shows s ON s.id=e.show_id WHERE e.id=@id"
            : "SELECT imdb_id, tmdb_id, NULL, NULL FROM movies WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (null, null, null, null);
        string? Text(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
        return (Text(0), Text(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3));
    }

    /// <summary>5.3.0: TheIntroDB's times for an item as kept, and when they were asked for (Unix seconds).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (long FetchedAt, Services.Playback.SkipTimes Times)? GetSkipTimes(bool episode, int id)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT fetched_at, intro_start, intro_end, recap_start, recap_end, credits, after_credits, version_ms FROM skip_times WHERE kind=@k AND id=@id";
        cmd.Parameters.AddWithValue("@k", episode ? "e" : "m");
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        long? At(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        return (r.GetInt64(0), new Services.Playback.SkipTimes(At(1), At(2), At(3), At(4), At(5), At(6), At(7)));
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetSkipTimes(bool episode, int id, Services.Playback.SkipTimes t)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"INSERT OR REPLACE INTO skip_times(kind, id, fetched_at, intro_start, intro_end, recap_start, recap_end, credits, after_credits, version_ms)
                            VALUES(@k, @id, strftime('%s','now'), @is, @ie, @rs, @re, @c, @a, @ver)";
        cmd.Parameters.AddWithValue("@k", episode ? "e" : "m");
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@is", (object?)t.IntroStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ie", (object?)t.IntroEnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rs", (object?)t.RecapStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@re", (object?)t.RecapEnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@c", (object?)t.Credits ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", (object?)t.AfterCredits ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ver", (object?)t.VersionLength ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.0: TheIntroDB's times from a state file, when none are kept here.</summary>
    internal static void RestoreSkipTimes(SqliteConnection conn, SqliteTransaction tx, bool episode, int id, Services.Playback.SkipTimesEntry e)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT OR IGNORE INTO skip_times(kind, id, fetched_at, intro_start, intro_end, recap_start, recap_end, credits, after_credits, version_ms)
                            VALUES(@k, @id, @f, @is, @ie, @rs, @re, @c, @a, @ver)";
        cmd.Parameters.AddWithValue("@k", episode ? "e" : "m");
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@f", e.FetchedUnix);
        cmd.Parameters.AddWithValue("@is", (object?)e.IntroStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ie", (object?)e.IntroEnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rs", (object?)e.RecapStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@re", (object?)e.RecapEnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@c", (object?)e.Credits ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", (object?)e.AfterCredits ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ver", (object?)e.VersionLength ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>5.3.0: a season's learned intro and credits from the show's state file, when none are kept here.</summary>
    internal static void RestoreSeasonTimes(SqliteConnection conn, SqliteTransaction tx, int showId, int season, Services.Playback.SeasonTimes t)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@show", showId);
        cmd.Parameters.AddWithValue("@season", season);
        if (t.IntroStart is long start && t.IntroEnd is long end)
        {
            cmd.CommandText = "INSERT OR IGNORE INTO intro_spans(show_id, season, start_ms, end_ms) VALUES(@show, @season, @s, @e)";
            cmd.Parameters.AddWithValue("@s", start);
            cmd.Parameters.AddWithValue("@e", end);
            cmd.ExecuteNonQuery();
        }
        if (t.CreditsFromEnd is long fromEnd)
        {
            cmd.CommandText = "INSERT OR IGNORE INTO credits_offsets(show_id, season, from_end_ms) VALUES(@show, @season, @c)";
            cmd.Parameters.AddWithValue("@c", fromEnd);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>5.3.0: what a show's state file keeps of its seasons' learned times and its episodes' TheIntroDB times.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    internal (Dictionary<int, Services.Playback.SeasonTimes> Seasons, Dictionary<(int Season, int Episode), Services.Playback.SkipTimesEntry> Episodes) GetShowSkipTimes(int showId)
    {
        var seasons = new Dictionary<int, Services.Playback.SeasonTimes>();
        Services.Playback.SeasonTimes Season(int s) => seasons.TryGetValue(s, out var t) ? t : seasons[s] = new Services.Playback.SeasonTimes();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT season, start_ms, end_ms FROM intro_spans WHERE show_id=@id";
            cmd.Parameters.AddWithValue("@id", showId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) { var t = Season(r.GetInt32(0)); t.IntroStart = r.GetInt64(1); t.IntroEnd = r.GetInt64(2); }
        }
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT season, from_end_ms FROM credits_offsets WHERE show_id=@id";
            cmd.Parameters.AddWithValue("@id", showId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) Season(r.GetInt32(0)).CreditsFromEnd = r.GetInt64(1);
        }
        var episodes = new Dictionary<(int, int), Services.Playback.SkipTimesEntry>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT e.season, e.episode, t.fetched_at, t.intro_start, t.intro_end, t.recap_start, t.recap_end, t.credits, t.after_credits, t.version_ms
                                  FROM skip_times t JOIN tv_episodes e ON t.kind='e' AND t.id=e.id WHERE e.show_id=@id";
            cmd.Parameters.AddWithValue("@id", showId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long? At(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
                var times = new Services.Playback.SkipTimes(At(3), At(4), At(5), At(6), At(7), At(8), At(9));
                episodes[(r.GetInt32(0), r.GetInt32(1))] = Services.Playback.SkipTimesEntry.From(r.GetInt64(2), times);   // "none" too
            }
        }
        return (seasons, episodes);
    }

    /// <summary>5.3.0: the built-in player reached the end of an episode once more.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddEpisodePlay(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_episodes SET play_count=COALESCE(play_count, 0)+1 WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 5.3.0: the languages VLC read from inside a film's file (codes, as the .nfo has them, or null
    /// when its tracks don't say), with the file's size then, so a new file is read again.
    /// </summary>
    /// <summary>5.3.0: a film's sound languages as ",hin,eng,": from the file, else the .nfo.</summary>
    private const string AudioListSql = "(',' || REPLACE(LOWER(COALESCE(m.file_audio_languages, m.audio_languages, '')), ' ', '') || ',')";

    /// <summary>
    /// 5.3.0: the languages the films' sound is in, by name with the codes that mean it ("en", "eng")
    /// and how many films have it, most first: the library's Audio filter.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(string Name, List<string> Codes, int Films)> GetAudioLanguages()
    {
        var byName = new Dictionary<string, (HashSet<string> Codes, int Films)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT LOWER(COALESCE(m.file_audio_languages, m.audio_languages)) FROM movies m WHERE m.archived_at IS NULL AND COALESCE(m.file_audio_languages, m.audio_languages, '') != ''";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var code in r.GetString(0).Replace(" ", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Services.Playback.SubtitleFiles.LanguageName(code);
                if (!byName.TryGetValue(name, out var entry)) byName[name] = entry = (new HashSet<string>(), 0);
                entry.Codes.Add(code);
                if (names.Add(name)) byName[name] = (entry.Codes, entry.Films + 1);
            }
        }
        return byName.Select(kv => (kv.Key, kv.Value.Codes.Order().ToList(), kv.Value.Films))
                     .OrderByDescending(l => l.Films).ThenBy(l => l.Key).ToList();
    }

    /// <summary>5.3.0: the films on connected drives whose sound languages aren't known (the .nfo doesn't
    /// say, the file never read), newest first, with the file's path.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<(int Id, string Path)> GetFilmsWithoutLanguages(IReadOnlyDictionary<string, string> connected)
    {
        var films = new List<(int, string)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT id, volume_serial, video_file_rel_path FROM movies
                            WHERE archived_at IS NULL AND COALESCE(is_missing, 0) = 0 AND file_languages_size IS NULL
                              AND COALESCE(audio_languages, '') = '' AND COALESCE(video_file_rel_path, '') != ''
                            ORDER BY date_added DESC, id DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (!r.IsDBNull(1) && connected.TryGetValue(r.GetString(1), out var letter))
                films.Add((r.GetInt32(0), System.IO.Path.Combine($"{letter}:\\", r.GetString(2).Replace('/', '\\'))));
        return films;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetFileLanguages(int movieId, string? audio, string? subtitles, long size)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET file_audio_languages=@a, file_subtitle_languages=@s, file_languages_size=@n WHERE id=@id";
        cmd.Parameters.AddWithValue("@a", (object?)audio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@s", (object?)subtitles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@n", size);
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetPlayCount(int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(play_count, 0) FROM movies WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", movieId);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    internal static void RestoreResume(SqliteConnection conn, SqliteTransaction tx, int movieId, long ms)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE movies SET resume_ms=@ms WHERE id=@id AND COALESCE(resume_ms, 0)=0 AND is_watched=0";
        cmd.Parameters.AddWithValue("@ms", ms);
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int? GetShowIdOfEpisode(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT show_id FROM tv_episodes WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        return cmd.ExecuteScalar() is { } id and not DBNull ? Convert.ToInt32(id) : null;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetResumeMs(bool episode, int id, long ms)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"UPDATE {(episode ? "tv_episodes" : "movies")} SET resume_ms=@ms WHERE id=@id";
        cmd.Parameters.AddWithValue("@ms", ms);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Marks a movie watched, as Watched does, but never unwatched: nothing
    /// happens when it already is. True when it changed.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool SetMovieWatched(int id)
    {
        int changed;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = @"UPDATE movies SET is_watched=1, last_played_at=strftime('%s','now')
                                WHERE id=@id AND COALESCE(is_watched, 0)=0";
            cmd.Parameters.AddWithValue("@id", id);
            changed = cmd.ExecuteNonQuery();
        }
        if (changed == 0) return false;
        LogWatchEvent("movie", id, "marked_watched");
        RaisePersonalStateChanged(id);
        return true;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool IsEpisodeWatched(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(is_watched, 0) FROM tv_episodes WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", episodeId);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0) == 1;
    }

    /// <summary>The episode after (or before) this one in its show, by season and number, that
    /// has a video file, with its show's drive; null at the end (or start). Specials (season 0)
    /// go to specials only.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (int Id, string Code, string Title, string File, string VolumeSerial)? GetAdjacentEpisode(int episodeId, bool next)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT n.id, printf('S%02dE%02d', n.season, n.episode), COALESCE(n.title, ''), n.video_file_rel_path, s.volume_serial
              FROM tv_episodes c
              JOIN tv_episodes n ON n.show_id = c.show_id
              JOIN tv_shows s ON s.id = n.show_id
             WHERE c.id = @id AND n.video_file_rel_path IS NOT NULL AND (c.season = 0) = (n.season = 0)
               AND {(next ? "(n.season > c.season OR (n.season = c.season AND n.episode > c.episode))"
                          : "(n.season < c.season OR (n.season = c.season AND n.episode < c.episode))")}
             ORDER BY {(next ? "n.season, n.episode" : "n.season DESC, n.episode DESC")} LIMIT 1";
        cmd.Parameters.AddWithValue("@id", episodeId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4));
    }

    /// <summary>5.3.0: an episode's video file, and its show's drive.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public (string File, string VolumeSerial)? GetEpisodeFile(int episodeId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT e.video_file_rel_path, s.volume_serial FROM tv_episodes e JOIN tv_shows s ON s.id = e.show_id
                             WHERE e.id = @id AND e.video_file_rel_path IS NOT NULL AND s.volume_serial IS NOT NULL";
        cmd.Parameters.AddWithValue("@id", episodeId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    // ── v2.9 Watch history ───────────────────────────────────────────────────

    /// <summary>
    /// Append a row to watch_events. Never throws — history logging is a
    /// best-effort side channel; a failure here should never block the
    /// primary action that triggered it.
    /// </summary>
    private void LogWatchEvent(string kind, int itemId, string action)
    {
        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO watch_events(item_kind, item_id, watched_at, action)
                                VALUES(@k, @id, strftime('%s','now'), @a)";
            cmd.Parameters.AddWithValue("@k", kind);
            cmd.Parameters.AddWithValue("@id", itemId);
            cmd.Parameters.AddWithValue("@a", action);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"LogWatchEvent failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Top-N most recently played movies for the "🕓 Recently Watched" row.
    /// Uses movies.last_played_at, which we bump from both Play and
    /// mark-watched. Items with last_played_at=0 (never touched) are
    /// excluded.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MovieListItem> GetRecentlyWatchedMovies(
        Dictionary<string, string> connected, int limit = 12)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                   m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM movie_genres mg
                     JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=m.id) AS genres_csv,
                   m.is_watchlist,
                   {CardExtrasSql}
              FROM movies m
              LEFT JOIN drives d ON d.volume_serial=m.volume_serial
             WHERE m.is_missing = 0 AND m.archived_at IS NULL AND m.last_played_at > 0
             ORDER BY m.last_played_at DESC
             LIMIT @lim";
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<MovieListItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(9);
            list.Add(WithCardExtras(r, new MovieListItem
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                Runtime = r.IsDBNull(4) ? null : r.GetInt32(4),
                LocalPoster = r.IsDBNull(5) ? null : r.GetString(5),
                IsMissing = r.GetInt32(6) == 1,
                IsFavorite = r.GetInt32(7) == 1,
                IsWatched = r.GetInt32(8) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(10) ? null : r.GetString(10),
                GenresCsv = r.IsDBNull(11) ? null : r.GetString(11),
                IsWatchlist = !r.IsDBNull(12) && r.GetInt32(12) == 1,
                IsOnline = connected.ContainsKey(serial),
            }));
        }
        return list;
    }

    public enum OnThisDayReason { Watched, Released }
    public record OnThisDayMatch(MovieListItem Movie, OnThisDayReason Reason, int YearsAgo);

    /// <summary>
    /// Movies tied to today's calendar day — either you watched them on
    /// this date in a past year (Reason=Watched), or they were released
    /// on this date (Reason=Released). The Released branch turns the
    /// banner into a small cinema-history calendar, so new users without
    /// much watch history still get something most days. A movie appearing
    /// in both sources is returned once with Reason=Watched (more personal
    /// wins).
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<OnThisDayMatch> GetOnThisDayItems(
        Dictionary<string, string> connected, int limit = 12)
    {
        var matches = new List<OnThisDayMatch>();
        var seen = new HashSet<int>();
        int nowYear = DateTime.Now.Year;

        // ── Source 1: you watched it on this date in a past year ─────────
        // Read events directly so we catch every historical touch, not
        // just the most recent last_played_at on each movie.
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $@"
                SELECT m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                       m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                       (SELECT GROUP_CONCAT(g.name, ', ') FROM movie_genres mg
                         JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=m.id) AS genres_csv,
                       m.is_watchlist,
                       MAX(e.watched_at) AS most_recent_match,
                       CAST(strftime('%Y', e.watched_at, 'unixepoch', 'localtime') AS INTEGER) AS match_year,
                       {CardExtrasSql}
                  FROM watch_events e
                  JOIN movies m ON m.id = e.item_id
                  LEFT JOIN drives d ON d.volume_serial = m.volume_serial
                 WHERE e.item_kind = 'movie'
                   AND m.is_missing = 0
                   AND m.archived_at IS NULL
                   AND strftime('%m-%d', e.watched_at, 'unixepoch', 'localtime')
                       = strftime('%m-%d', 'now', 'localtime')
                   AND strftime('%Y', e.watched_at, 'unixepoch', 'localtime')
                       < strftime('%Y', 'now', 'localtime')
                 GROUP BY m.id
                 ORDER BY most_recent_match DESC
                 LIMIT @lim";
            cmd.Parameters.AddWithValue("@lim", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var movie = ReadMovieRow(r, connected);
                var matchYear = r.IsDBNull(14) ? nowYear - 1 : r.GetInt32(14);
                matches.Add(new OnThisDayMatch(movie, OnThisDayReason.Watched, nowYear - matchYear));
                seen.Add(movie.Id);
            }
        }

        // ── Source 2: released on this date in a past year ───────────────
        // m.premiered is a TEXT ISO date "YYYY-MM-DD" when available.
        // Some nfos only give "YYYY" — length<10 rows are skipped.
        int releasedBudget = limit - matches.Count;
        if (releasedBudget > 0)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                       m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                       (SELECT GROUP_CONCAT(g.name, ', ') FROM movie_genres mg
                         JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=m.id) AS genres_csv,
                       m.is_watchlist,
                       NULL AS most_recent_match,
                       CAST(substr(m.premiered, 1, 4) AS INTEGER) AS prem_year,
                       {CardExtrasSql}
                  FROM movies m
                  LEFT JOIN drives d ON d.volume_serial = m.volume_serial
                 WHERE m.is_missing = 0
                   AND m.archived_at IS NULL
                   AND m.premiered IS NOT NULL
                   AND length(m.premiered) >= 10
                   AND substr(m.premiered, 6, 5) = strftime('%m-%d', 'now', 'localtime')
                   AND CAST(substr(m.premiered, 1, 4) AS INTEGER)
                       < CAST(strftime('%Y', 'now', 'localtime') AS INTEGER)
                 ORDER BY prem_year DESC
                 LIMIT @lim";
            cmd.Parameters.AddWithValue("@lim", releasedBudget + seen.Count);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var movie = ReadMovieRow(r, connected);
                if (seen.Contains(movie.Id)) continue;  // already in Watched
                var premYear = r.IsDBNull(14) ? nowYear - 1 : r.GetInt32(14);
                matches.Add(new OnThisDayMatch(movie, OnThisDayReason.Released, nowYear - premYear));
                seen.Add(movie.Id);
                if (matches.Count >= limit) break;
            }
        }
        return matches;
    }

    /// <summary>
    /// Cheap "is there anything today?" probe used by the sidebar to decide
    /// whether to show the On This Day entry. Combines the two sources of
    /// GetOnThisDayItems but bails as soon as a match is found.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public bool HasOnThisDayMatches()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 1 FROM watch_events
             WHERE item_kind='movie'
               AND strftime('%m-%d', watched_at, 'unixepoch', 'localtime') = strftime('%m-%d', 'now', 'localtime')
               AND strftime('%Y', watched_at, 'unixepoch', 'localtime') < strftime('%Y', 'now', 'localtime')
             LIMIT 1";
        var v = cmd.ExecuteScalar();
        if (v != null && v != DBNull.Value) return true;

        using var cmd2 = _conn.CreateCommand();
        cmd2.CommandText = @"
            SELECT 1 FROM movies
             WHERE is_missing=0
               AND archived_at IS NULL
               AND premiered IS NOT NULL
               AND length(premiered) >= 10
               AND substr(premiered, 6, 5) = strftime('%m-%d', 'now', 'localtime')
               AND CAST(substr(premiered, 1, 4) AS INTEGER)
                   < CAST(strftime('%Y', 'now', 'localtime') AS INTEGER)
             LIMIT 1";
        var v2 = cmd2.ExecuteScalar();
        return v2 != null && v2 != DBNull.Value;
    }

    /// <summary>
    /// Shared MovieListItem mapping. Expects columns 0..12 in the same
    /// shape as GetMovies. Used by GetOnThisDayItems' two branches so the
    /// SELECT lists stay identical and easy to keep in sync.
    /// </summary>
    private static MovieListItem ReadMovieRow(
        Microsoft.Data.Sqlite.SqliteDataReader r,
        IReadOnlyDictionary<string, string> connected)
    {
        var serial = r.GetString(9);
        return WithCardExtras(r, new MovieListItem
        {
            Id = r.GetInt32(0),
            Title = r.GetString(1),
            Year = r.IsDBNull(2) ? null : r.GetInt32(2),
            Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
            Runtime = r.IsDBNull(4) ? null : r.GetInt32(4),
            LocalPoster = r.IsDBNull(5) ? null : r.GetString(5),
            IsMissing = r.GetInt32(6) == 1,
            IsFavorite = r.GetInt32(7) == 1,
            IsWatched = r.GetInt32(8) == 1,
            VolumeSerial = serial,
            DriveLabel = r.IsDBNull(10) ? null : r.GetString(10),
            GenresCsv = r.IsDBNull(11) ? null : r.GetString(11),
            IsWatchlist = !r.IsDBNull(12) && r.GetInt32(12) == 1,
            IsOnline = connected.ContainsKey(serial),
        });
    }

    /// <summary>
    /// Count of distinct movies the user has played at least once. Cheaper
    /// than re-querying the full Recently Watched list; used for the
    /// sidebar entry's badge.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetRecentlyWatchedCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE last_played_at > 0 AND is_missing=0 AND archived_at IS NULL";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    // ── v2.9 Tags ────────────────────────────────────────────────────────────

    /// <summary>
    /// Find an existing tag (case-insensitive) or create it. Trims and
    /// rejects empty / whitespace-only names. Returns the tag id.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int EnsureTag(string name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) throw new ArgumentException("Tag name is empty", nameof(name));

        // Lookup (NOCASE collation set on the column).
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = "SELECT id FROM tags WHERE name = @n";
            sel.Parameters.AddWithValue("@n", clean);
            var existing = sel.ExecuteScalar();
            if (existing != null && existing != DBNull.Value) return Convert.ToInt32(existing);
        }
        using (var ins = _conn.CreateCommand())
        {
            ins.CommandText = "INSERT INTO tags(name) VALUES(@n) RETURNING id";
            ins.Parameters.AddWithValue("@n", clean);
            return Convert.ToInt32(ins.ExecuteScalar());
        }
    }

    /// <summary>
    /// Permanently remove a tag. Cascades to movie_tags / tv_show_tags via FK.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DeleteTag(int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM tags WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", tagId);
        cmd.ExecuteNonQuery();
    }

    /// <param name="Yours">v4.7.0: you gave it to a title (not only an .nfo file has it).</param>
    public record TagSummary(int Id, string Name, int MovieCount, int ShowCount, bool Yours = false)
    {
        public int Total => MovieCount + ShowCount;   // the sidebar badge
    }

    /// <summary>Every tag with its current movie and show counts.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<TagSummary> GetAllTags()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT t.id, t.name,
                   (SELECT COUNT(*) FROM movies mv WHERE mv.archived_at IS NULL AND mv.id IN
                       (SELECT movie_id FROM movie_tags WHERE tag_id = t.id
                        UNION SELECT movie_id FROM movie_nfo_tags WHERE tag_id = t.id)) AS mc,
                   (SELECT COUNT(*) FROM tv_shows s WHERE s.archived_at IS NULL AND s.id IN
                       (SELECT show_id FROM tv_show_tags WHERE tag_id = t.id
                        UNION SELECT show_id FROM tv_show_nfo_tags WHERE tag_id = t.id)) AS sc,
                   EXISTS (SELECT 1 FROM movie_tags WHERE tag_id = t.id)
                     OR EXISTS (SELECT 1 FROM tv_show_tags WHERE tag_id = t.id) AS yours
              FROM tags t
             ORDER BY t.name COLLATE NOCASE";
        var list = new List<TagSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new TagSummary(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4) == 1));
        return list;
    }

    /// <summary>
    /// v4.7.0 (Tags page): gives your tag a new name on every movie and show that
    /// has it, joining a tag of that name if there is one. A title's .nfo tag of
    /// the old name stays: it comes from the file. Returns the tag's new id.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int RenameOwnTag(int tagId, string newName)
    {
        var (movies, shows) = OwnTagTitles(tagId);
        int newId = EnsureTag(newName);
        if (newId == tagId)   // the same name in other capitals
        {
            SetTagName(tagId, newName.Trim());
            return tagId;
        }
        foreach (var m in movies) { AddMovieTag(m, newId); RemoveMovieTag(m, tagId); }
        foreach (var s in shows) { AddShowTag(s, newId); RemoveShowTag(s, tagId); }
        DeleteTagIfUnused(tagId);
        return newId;
    }

    /// <summary>v4.7.0 (Tags page): takes your tag off every movie and show; the .nfo files' tags stay.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public void DeleteOwnTag(int tagId)
    {
        var (movies, shows) = OwnTagTitles(tagId);
        foreach (var m in movies) RemoveMovieTag(m, tagId);
        foreach (var s in shows) RemoveShowTag(s, tagId);
        DeleteTagIfUnused(tagId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    private (List<int> Movies, List<int> Shows) OwnTagTitles(int tagId)
    {
        var movies = new List<int>();
        var shows = new List<int>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT movie_id, 0 FROM movie_tags WHERE tag_id=@t UNION ALL SELECT show_id, 1 FROM tv_show_tags WHERE tag_id=@t";
        cmd.Parameters.AddWithValue("@t", tagId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) (r.GetInt32(1) == 0 ? movies : shows).Add(r.GetInt32(0));
        return (movies, shows);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    private void SetTagName(int tagId, string name)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tags SET name=@n WHERE id=@t";
        cmd.Parameters.AddWithValue("@n", name);
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    private void DeleteTagIfUnused(int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"DELETE FROM tags WHERE id=@t
            AND NOT EXISTS (SELECT 1 FROM movie_tags WHERE tag_id=@t) AND NOT EXISTS (SELECT 1 FROM tv_show_tags WHERE tag_id=@t)
            AND NOT EXISTS (SELECT 1 FROM movie_nfo_tags WHERE tag_id=@t) AND NOT EXISTS (SELECT 1 FROM tv_show_nfo_tags WHERE tag_id=@t)";
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<string> GetTagNamesForMovie(int movieId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT t.name FROM movie_tags mt
                            JOIN tags t ON t.id = mt.tag_id
                            WHERE mt.movie_id = @id
                            ORDER BY t.name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@id", movieId);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<string> GetTagNamesForShow(int showId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"SELECT t.name FROM tv_show_tags st
                            JOIN tags t ON t.id = st.tag_id
                            WHERE st.show_id = @id
                            ORDER BY t.name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@id", showId);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>
    /// v4.6.0: the tags a movie's .nfo has (or with <paramref name="show"/>, a
    /// show's), leaving out any that are also your own tag on it.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<string> GetNfoTagNames(int id, bool show = false)
    {
        var (nfo, own, col) = show ? ("tv_show_nfo_tags", "tv_show_tags", "show_id")
                                   : ("movie_nfo_tags", "movie_tags", "movie_id");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT t.name FROM {nfo} n
                             JOIN tags t ON t.id = n.tag_id
                             WHERE n.{col} = @id
                               AND NOT EXISTS (SELECT 1 FROM {own} o WHERE o.{col} = @id AND o.tag_id = n.tag_id)
                             ORDER BY t.name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("@id", id);
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddMovieTag(int movieId, int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO movie_tags(movie_id, tag_id) VALUES(@m, @t)";
        cmd.Parameters.AddWithValue("@m", movieId);
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveMovieTag(int movieId, int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM movie_tags WHERE movie_id=@m AND tag_id=@t";
        cmd.Parameters.AddWithValue("@m", movieId);
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddShowTag(int showId, int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO tv_show_tags(show_id, tag_id) VALUES(@s, @t)";
        cmd.Parameters.AddWithValue("@s", showId);
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void RemoveShowTag(int showId, int tagId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM tv_show_tags WHERE show_id=@s AND tag_id=@t";
        cmd.Parameters.AddWithValue("@s", showId);
        cmd.Parameters.AddWithValue("@t", tagId);
        cmd.ExecuteNonQuery();
        RaiseTvShowStateChanged(showId);
    }

    // ── v2.9 Per-episode favorite + note ─────────────────────────────────────

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetEpisodeFavorite(int episodeId, bool fav)
    {
        int showId = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_episodes SET is_favorite=@v WHERE id=@id RETURNING show_id";
        cmd.Parameters.AddWithValue("@v", fav ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", episodeId);
        var o = cmd.ExecuteScalar();
        if (o != null && o != DBNull.Value) showId = Convert.ToInt32(o);
        if (showId != 0) RaiseTvShowStateChanged(showId);
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetEpisodeNote(int episodeId, string? note)
    {
        int showId = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE tv_episodes SET note=@n WHERE id=@id RETURNING show_id";
        cmd.Parameters.AddWithValue("@n", string.IsNullOrWhiteSpace(note) ? (object)DBNull.Value : note);
        cmd.Parameters.AddWithValue("@id", episodeId);
        var o = cmd.ExecuteScalar();
        if (o != null && o != DBNull.Value) showId = Convert.ToInt32(o);
        if (showId != 0) RaiseTvShowStateChanged(showId);
    }

    /// <summary>
    /// Count of "in progress" movies — played at least once and not yet watched.
    /// Used to gate the sidebar Continue Watching shortcut visibility/badge.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetContinueWatchingCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"SELECT COUNT(*) FROM movies m
                             WHERE {ContinueWatchingSql} AND m.is_missing = 0 AND m.archived_at IS NULL";
        return (int)(long)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// 5.3.0: in Continue Watching: played, not watched, and stopped somewhere worth going back to (the
    /// player saves a place a minute in or more) or played in another player, which can't say how far.
    /// A film opened for a few seconds stays out, and so do those taken out of it.
    /// </summary>
    private const string ContinueWatchingSql =
        "m.last_played_at > 0 AND m.is_watched = 0 AND (COALESCE(m.resume_ms, 0) > 0 OR COALESCE(m.played_elsewhere, 0) = 1)"
        + " AND COALESCE(m.continue_hidden, 0) = 0";

    /// <summary>5.3.0: the films in Continue Watching last played between these times (Unix seconds).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int GetContinueWatchingPlayedBetween(long from, long before)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM movies m WHERE {ContinueWatchingSql} AND m.archived_at IS NULL AND m.last_played_at >= @f AND m.last_played_at < @b";
        cmd.Parameters.AddWithValue("@f", from);
        cmd.Parameters.AddWithValue("@b", before);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    /// <summary>5.3.0: "Still watching?" No: those films out of Continue Watching. Where each stopped is
    /// kept, so played again it starts there and is back.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int HideFromContinueWatching(long from, long before)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"UPDATE movies SET continue_hidden=1 WHERE id IN (
                               SELECT m.id FROM movies m WHERE {ContinueWatchingSql} AND m.archived_at IS NULL
                                  AND m.last_played_at >= @f AND m.last_played_at < @b)";
        cmd.Parameters.AddWithValue("@f", from);
        cmd.Parameters.AddWithValue("@b", before);
        return cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void SetWatchlist(int movieId, bool isWatchlist)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET is_watchlist = @val WHERE id = @id";
        cmd.Parameters.AddWithValue("@val", isWatchlist ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", movieId);
        cmd.ExecuteNonQuery();
        RaisePersonalStateChanged(movieId);
    }

    // ── Discovery (v2.9) ─────────────────────────────────────────────────────

    /// <summary>
    /// v2.9 — Top N most recently added movies for the "Recently Added" row
    /// on the Library home. Honours connected-drive availability so offline
    /// rows still surface (badge says OFFLINE), but online comes first.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<MovieListItem> GetRecentlyAddedMovies(
        Dictionary<string, string> connected, int limit = 12)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT m.id, m.title, m.year, m.rating, {RuntimeOrFileSql} AS runtime, m.local_poster,
                   m.is_missing, m.is_favorite, m.is_watched, m.volume_serial, d.label,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM movie_genres mg
                     JOIN genres g ON g.id=mg.genre_id WHERE mg.movie_id=m.id) AS genres_csv,
                   m.is_watchlist,
                   {CardExtrasSql}
              FROM movies m
              LEFT JOIN drives d ON d.volume_serial=m.volume_serial
             WHERE m.is_missing = 0
             ORDER BY m.date_added DESC, m.id DESC
             LIMIT @lim";
        cmd.Parameters.AddWithValue("@lim", limit);
        var list = new List<MovieListItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(9);
            list.Add(WithCardExtras(r, new MovieListItem
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                Runtime = r.IsDBNull(4) ? null : r.GetInt32(4),
                LocalPoster = r.IsDBNull(5) ? null : r.GetString(5),
                IsMissing = r.GetInt32(6) == 1,
                IsFavorite = r.GetInt32(7) == 1,
                IsWatched = r.GetInt32(8) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(10) ? null : r.GetString(10),
                GenresCsv = r.IsDBNull(11) ? null : r.GetString(11),
                IsWatchlist = !r.IsDBNull(12) && r.GetInt32(12) == 1,
                IsOnline = connected.ContainsKey(serial),
            }));
        }
        return list;
    }

    /// <summary>
    /// v2.9 — Filter-aware "Surprise Me". Same WHERE as GetMovies for the
    /// supplied ListOptions, but ORDER BY RANDOM() LIMIT 1. Lets the toolbar
    /// dice button pick from whatever the user is currently viewing (e.g.
    /// random comedy from the 90s, random movie in a list). Returns null if
    /// the filter set is empty.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int? GetRandomMovieIdMatching(ListOptions opts, Dictionary<string, string> connected)
    {
        var (whereStr, _) = BuildMovieListWhere(opts);
        // Prefer movies on connected drives so the user can actually play
        // the pick. Fall back to any match if every match happens to be on
        // an offline drive (still better than "no result").
        if (connected.Count > 0)
        {
            var serials = string.Join(",", connected.Keys.Select(s => $"'{s.Replace("'", "''")}'"));
            var extraWhere = string.IsNullOrEmpty(whereStr)
                ? $"WHERE m.volume_serial IN ({serials}) AND m.is_missing=0"
                : whereStr + $" AND m.volume_serial IN ({serials}) AND m.is_missing=0";
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"SELECT m.id FROM movies m {extraWhere} ORDER BY RANDOM() LIMIT 1";
            BindMovieListParams(cmd, opts, includePaging: false);
            var v = cmd.ExecuteScalar();
            if (v != null && v != DBNull.Value) return Convert.ToInt32(v);
        }
        // Fallback — any matching movie regardless of online status.
        using (var fb = _conn.CreateCommand())
        {
            var extraWhere = string.IsNullOrEmpty(whereStr) ? "WHERE m.is_missing=0" : whereStr + " AND m.is_missing=0";
            fb.CommandText = $"SELECT m.id FROM movies m {extraWhere} ORDER BY RANDOM() LIMIT 1";
            BindMovieListParams(fb, opts, includePaging: false);
            var v = fb.ExecuteScalar();
            return v == null || v == DBNull.Value ? null : Convert.ToInt32(v);
        }
    }

    /// <summary>
    /// v2.9 — Title/original-title search across TV shows so the global
    /// search box on the Library page also surfaces shows. Multi-token AND
    /// (same shape as the movie search): each whitespace-separated word has
    /// to match somewhere. Returns at most `limit` items, ordered by
    /// sort_title for stable display.
    /// </summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public List<Models.TvShowListItem> SearchTvShows(
        string query, IReadOnlyDictionary<string, string> connected, int limit = 24)
    {
        var list = new List<Models.TvShowListItem>();
        if (string.IsNullOrWhiteSpace(query)) return list;
        var tokens = TokenizeSearch(query);
        if (tokens.Length == 0) return list;

        var clauses = new List<string>();
        for (int i = 0; i < tokens.Length; i++)
        {
            var p = $"@q{i}";
            // Title / original title / year / cast — no plot (same reason as
            // the movie search: short words flood the results via plot text).
            clauses.Add($@"(s.title LIKE {p} ESCAPE '\' OR s.original_title LIKE {p} ESCAPE '\'
                OR CAST(s.year AS TEXT) LIKE {p} ESCAPE '\'
                OR EXISTS (SELECT 1 FROM tv_show_actors sa JOIN actors a ON a.id=sa.actor_id
                            WHERE sa.show_id=s.id AND a.name LIKE {p} ESCAPE '\'))");
        }
        var whereStr = "WHERE s.is_missing=0 AND s.archived_at IS NULL AND " + string.Join(" AND ", clauses);

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT s.id, s.title, s.year, s.rating, s.local_poster, s.is_missing,
                   s.volume_serial, d.label, s.is_favorite, s.is_watchlist,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id) AS ep_count,
                   (SELECT COUNT(*) FROM tv_episodes e WHERE e.show_id=s.id AND e.is_watched=1) AS watched_count,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM tv_show_genres sg
                     JOIN genres g ON g.id=sg.genre_id WHERE sg.show_id=s.id) AS genres
              FROM tv_shows s
              LEFT JOIN drives d ON d.volume_serial = s.volume_serial
              {whereStr}
             ORDER BY s.sort_title, s.title
             LIMIT @lim";
        for (int i = 0; i < tokens.Length; i++)
            cmd.Parameters.AddWithValue($"@q{i}", $"%{EscapeLike(tokens[i])}%");
        cmd.Parameters.AddWithValue("@lim", limit);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var serial = r.GetString(6);
            list.Add(new Models.TvShowListItem
            {
                Id = r.GetInt32(0),
                Title = r.GetString(1),
                Year = r.IsDBNull(2) ? null : r.GetInt32(2),
                Rating = r.IsDBNull(3) ? null : r.GetDouble(3),
                LocalPoster = r.IsDBNull(4) ? null : r.GetString(4),
                IsMissing = r.GetInt32(5) == 1,
                VolumeSerial = serial,
                DriveLabel = r.IsDBNull(7) ? null : r.GetString(7),
                IsFavorite = r.GetInt32(8) == 1,
                IsWatchlist = r.GetInt32(9) == 1,
                EpisodeCount = r.GetInt32(10),
                WatchedCount = r.GetInt32(11),
                GenresCsv = r.IsDBNull(12) ? null : r.GetString(12),
                IsOnline = connected.ContainsKey(serial),
            });
        }
        return list;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Dispose() => _conn.Dispose();
}
