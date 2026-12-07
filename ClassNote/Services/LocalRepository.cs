using System.Data.SQLite;
using System.IO;

namespace ClassNote.Services;

/// <summary>一行截图记录（含图片路径与 OCR 文本）。</summary>
/// <param name="SeqNo">会话内序号。</param>
/// <param name="Timestamp">录音内秒数。</param>
/// <param name="Type">annotation / new_slide / video。</param>
/// <param name="ImagePath">图片文件路径。</param>
/// <param name="OcrText">OCR 文本；null = 还没识别过，"" = 识别过但图里没有文字。</param>
public sealed record ScreenshotRow(int SeqNo, double Timestamp, string Type, string ImagePath, string? OcrText,
    string? Phash = null);

/// <summary>
/// 单机本地数据存储（替代原服务端 PostgreSQL）。
/// 数据库文件位于 %LOCALAPPDATA%/ClassNote/classnote.db，
/// 保存会话、截图、笔记等全部数据，无需任何服务端。
/// </summary>
public sealed class LocalRepository : IDisposable, ITranscriptChunkStore
{
    private readonly string _dbPath;
    private readonly object _writeLock = new();

    public static LocalRepository Instance { get; private set; } = new();

    /// <summary>
    /// 把进程级实例指向另一个库文件（恢复工具/批处理用：拿别的机器上的 classnote.db 直接跑管线）。
    /// **只应在启动时调用一次**：管线里到处是 <c>LocalRepository.Instance</c>，运行中换库会让状态错位。
    /// </summary>
    /// <returns>被替换掉的旧实例（单测据此用 <see cref="Restore"/> 还原，而不是重新指向真实库）。</returns>
    internal static LocalRepository RedirectTo(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("库路径不能为空", nameof(dbPath));
        var previous = Instance;
        Instance = new LocalRepository(dbPath);
        return previous;
    }

    /// <summary>
    /// 测试收尾用：把进程级实例**还原成原对象**（<see cref="RedirectTo"/> 的逆操作）。
    ///
    /// 为什么不直接 <c>RedirectTo(DefaultDbPath())</c>：那会新建一个实例、再跑一遍
    /// <see cref="InitDb"/>——包括对用户真实库执行 <c>MigrateFallbackNotesToRetry</c> 与
    /// <see cref="RecoverStaleSessions"/> 两条 UPDATE。测试绝不该写进用户真实数据。
    /// </summary>
    internal static void Restore(LocalRepository repository) => Instance = repository;

    /// <summary>
    /// 截图根目录（生产环境是 <c>%LOCALAPPDATA%/ClassNote/screenshots</c>，由库文件所在目录推导）。
    ///
    /// 为什么是**实例**字段而不是写死的静态路径：截图路径和库文件路径本是同一个数据目录下的两样东西，
    /// 但旧实现把截图路径写死成 %LOCALAPPDATA%，于是单测即使把库重定向到 %TEMP%，
    /// `SaveScreenshot` 依然会往用户真实的截图目录里写文件（实测跑一轮测试会在
    /// `%LOCALAPPDATA%\ClassNote\screenshots` 下留下若干孤儿会话目录）。
    /// 改成从库路径推导之后：生产路径与原来完全一致，测试库在 %TEMP% 就自动写到 %TEMP%，
    /// 还可以由测试进一步指定一个唯一目录。
    /// </summary>
    internal string ScreenshotRoot { get; set; }

    private LocalRepository() : this(DefaultDbPath()) { }

    /// <summary>
    /// 指定库文件路径（单元测试用：绝不能让测试写进用户真实的 classnote.db）。
    /// </summary>
    internal LocalRepository(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        _dbPath = dbPath;
        // 截图与库同属一个数据目录：生产是 %LOCALAPPDATA%\ClassNote\{classnote.db, screenshots\}，
        // 测试库在 %TEMP% 时截图也就落在 %TEMP%，不会污染用户真实目录。
        ScreenshotRoot = Path.Combine(
            string.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir, "screenshots");
        InitDb();
    }

    /// <summary>生产环境的库文件位置：%LOCALAPPDATA%/ClassNote/classnote.db。</summary>
    internal static string DefaultDbPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClassNote", "classnote.db");

    private void InitDb()
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(@"
            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY,
                course TEXT NOT NULL,
                title TEXT,
                start_time TEXT NOT NULL,
                end_time TEXT,
                duration INTEGER,
                status TEXT NOT NULL DEFAULT 'recording',
                audio_path TEXT,
                created_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE TABLE IF NOT EXISTS screenshots (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                seq_no INTEGER NOT NULL,
                timestamp REAL NOT NULL,
                type TEXT NOT NULL,
                image_path TEXT NOT NULL,
                ocr_text TEXT,
                phash TEXT,
                created_at TEXT NOT NULL DEFAULT (datetime('now')),
                UNIQUE(session_id, seq_no)
            );
            CREATE TABLE IF NOT EXISTS notes (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL UNIQUE,
                title TEXT,
                content_markdown TEXT,
                mindmap_data TEXT,
                summary TEXT,
                key_points TEXT,
                created_at TEXT NOT NULL DEFAULT (datetime('now')),
                updated_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE TABLE IF NOT EXISTS schedule_entries (
                id TEXT PRIMARY KEY,
                weekday_index INTEGER NOT NULL,
                start_min INTEGER NOT NULL,
                end_min INTEGER NOT NULL,
                course TEXT NOT NULL,
                title TEXT,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE TABLE IF NOT EXISTS transcript_chunks (
                session_id TEXT NOT NULL,
                track INTEGER NOT NULL,
                chunk_index INTEGER NOT NULL,
                start_seconds INTEGER NOT NULL DEFAULT 0,
                text TEXT NOT NULL,
                created_at TEXT NOT NULL DEFAULT (datetime('now')),
                PRIMARY KEY (session_id, track, chunk_index)
            );", db);
        cmd.ExecuteNonQuery();

        // v0.6.0：分轨录音（麦克风 + 系统声音）需要存第二路音频路径。
        // 本仓库没有迁移框架，这里做一次幂等补列（SQLite 不支持 IF NOT EXISTS 加列，
        // 故先查 table_info 再决定是否 ALTER）。
        EnsureSessionAudioPathSystemColumn(db);

        // v0.9：截图 pHash 落库。送模型前选图要用它做去重；不缓存的话每次生成笔记
        // 都要把整节课的 4K 截图重新解码一遍（实测 30–60ms/张）。
        EnsureScreenshotPhashColumn(db);

        // v1.2：笔记生成失败的会话要能"被软件主动重试"——记录已失败次数与下次重试时间。
        EnsureSessionNoteRetryColumns(db);

        // v1.2：把旧版本留下的"兜底笔记（笔记生成失败）"接管进重试队列，
        // 否则升级前失败的课永远不会被自动补上。
        MigrateFallbackNotesToRetry(db);

        // 启动时把长期停留在非终态（recording/processing/ended）的会话标记为失败，
        // 避免进程中途退出后遗留"永久处理中"的会话造成主页无休止轮询。
        RecoverStaleSessions();
    }

    /// <summary>
    /// 幂等补上笔记重试用的两列（旧库升级用）：
    /// <c>note_retry_count</c>（已失败次数）与 <c>note_retry_at</c>（下次重试时间，UTC ISO-8601）。
    /// 补列失败只影响"自动重试"，不影响笔记与录音。
    /// </summary>
    private static void EnsureSessionNoteRetryColumns(SQLiteConnection db)
    {
        try
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var check = new SQLiteCommand("PRAGMA table_info(sessions)", db))
            using (var reader = check.ExecuteReader())
            {
                while (reader.Read())
                    existing.Add(reader.GetString(1));
            }

            if (!existing.Contains("note_retry_count"))
            {
                using var alter = new SQLiteCommand(
                    "ALTER TABLE sessions ADD COLUMN note_retry_count INTEGER NOT NULL DEFAULT 0", db);
                alter.ExecuteNonQuery();
            }
            if (!existing.Contains("note_retry_at"))
            {
                using var alter = new SQLiteCommand("ALTER TABLE sessions ADD COLUMN note_retry_at TEXT", db);
                alter.ExecuteNonQuery();
            }
        }
        catch
        {
            // 补列失败只是没有自动重试，笔记本身不受影响
        }
    }

    /// <summary>
    /// 把"旧版本生成失败（兜底笔记）却标成 completed"的会话改判为 <c>note_failed</c>，
    /// 让它们进入自动重试队列。判据是兜底笔记的摘要前缀（旧实现固定写成"笔记生成失败：…"）。
    /// 幂等：改判过的会话状态不再是 completed，不会重复命中。
    /// </summary>
    private static void MigrateFallbackNotesToRetry(SQLiteConnection db)
    {
        try
        {
            using var cmd = new SQLiteCommand(@"
                UPDATE sessions SET status = 'note_failed'
                WHERE status = 'completed'
                  AND id IN (SELECT session_id FROM notes WHERE summary LIKE '笔记生成失败%')", db);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // 迁移失败不影响新数据；旧数据最多是"不会被自动补生成"
        }
    }

    /// <summary>
    /// 幂等补上 sessions.audio_path_system 列（旧库升级用）。
    /// 已存在则什么都不做；任何异常都吞掉——补列失败不该让整个应用起不来，
    /// 最坏情况只是分轨录音的第二路路径没记住。
    /// </summary>
    private static void EnsureSessionAudioPathSystemColumn(SQLiteConnection db)
    {
        try
        {
            bool exists = false;
            using (var check = new SQLiteCommand("PRAGMA table_info(sessions)", db))
            using (var reader = check.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "audio_path_system", StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
            }
            if (exists)
                return;

            using var alter = new SQLiteCommand("ALTER TABLE sessions ADD COLUMN audio_path_system TEXT", db);
            alter.ExecuteNonQuery();
        }
        catch
        {
            // 补列失败不致命：分轨录音的系统声音路径会丢失，笔记仍按麦克风那一路生成
        }
    }

    /// <summary>
    /// 幂等补上 screenshots.phash 列（旧库升级用）。已存在则什么都不做；异常吞掉——
    /// 补列失败只是"选图时得重新解码算哈希"，功能不受影响。
    /// </summary>
    private static void EnsureScreenshotPhashColumn(SQLiteConnection db)
    {
        try
        {
            bool exists = false;
            using (var check = new SQLiteCommand("PRAGMA table_info(screenshots)", db))
            using (var reader = check.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "phash", StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
            }
            if (exists)
                return;

            using var alter = new SQLiteCommand("ALTER TABLE screenshots ADD COLUMN phash TEXT", db);
            alter.ExecuteNonQuery();
        }
        catch
        {
            // 见上：补列失败不影响功能，只是每次都要重算哈希
        }
    }

    /// <summary>
    /// 将停留超过 <paramref name="staleAfterSeconds"/>（默认 1 小时）仍未到达终态
    /// （completed / failed / note_failed）的会话标记为 failed。返回被标记的数量。
    ///
    /// ⚠️ <c>note_failed</c> **必须排除**：它表示"笔记没生成好、原料已保留、软件还会自己再试"，
    /// 是被主动等待的状态，不是崩溃残留。旧实现只排除 completed/failed，于是每次启动都会把
    /// 所有待重试的课洗成 hard failed——主页徽标从「笔记待重试」变成「失败」，
    /// 并且紧挨着它的 <see cref="MigrateFallbackNotesToRetry"/> 刚设好的状态会被当场抹掉。
    /// </summary>
    public int RecoverStaleSessions(int staleAfterSeconds = 3600)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-staleAfterSeconds).ToString("O");
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "UPDATE sessions SET status = 'failed' " +
                "WHERE status NOT IN ('completed','failed','note_failed') AND created_at < @cutoff", db);
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            return cmd.ExecuteNonQuery();
        }
    }

    private SQLiteConnection NewConnection() => new($"Data Source={_dbPath}");

    private static string Now() => DateTime.UtcNow.ToString("O");

    // ── 会话 ──────────────────────────────────────────────

    public Guid CreateSession(string course, string? title)
    {
        var id = Guid.NewGuid();
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "INSERT INTO sessions (id, course, title, start_time, status, created_at) VALUES (@id, @c, @t, @st, 'recording', @ca)", db);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.Parameters.AddWithValue("@c", course);
            cmd.Parameters.AddWithValue("@t", (object?)title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@st", Now());
            cmd.Parameters.AddWithValue("@ca", Now());
            cmd.ExecuteNonQuery();
        }
        return id;
    }

    public List<Models.Session> ListSessions(int limit = 20)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT id, course, title, start_time, end_time, duration, status FROM sessions ORDER BY created_at DESC LIMIT @n", db);
        cmd.Parameters.AddWithValue("@n", limit);
        var list = new List<Models.Session>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new Models.Session
            {
                Id = Guid.Parse(reader.GetString(0)),
                Course = reader.GetString(1),
                Title = reader.IsDBNull(2) ? null : reader.GetString(2),
                StartTime = DateTime.Parse(reader.GetString(3)).ToLocalTime(),
                EndTime = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4)).ToLocalTime(),
                Duration = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                Status = reader.GetString(6),
            });
        }
        return list;
    }

    public Models.Session? GetSession(Guid id)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT id, course, title, start_time, end_time, duration, status, audio_path FROM sessions WHERE id = @id", db);
        cmd.Parameters.AddWithValue("@id", id.ToString());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new Models.Session
        {
            Id = Guid.Parse(reader.GetString(0)),
            Course = reader.GetString(1),
            Title = reader.IsDBNull(2) ? null : reader.GetString(2),
            StartTime = DateTime.Parse(reader.GetString(3)).ToLocalTime(),
            EndTime = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4)).ToLocalTime(),
            Duration = reader.IsDBNull(5) ? null : reader.GetInt32(5),
            Status = reader.GetString(6),
        };
    }

    /// <summary>
    /// 改写会话的科目。课表不填科目（v1.2），录音结束后由 LLM 判别并调用这里回写，
    /// 主页列表与后续笔记标题随之变成真实学科名。
    /// </summary>
    public void UpdateSessionCourse(Guid id, string course)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand("UPDATE sessions SET course = @c WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@c", course ?? "");
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateSessionStatus(Guid id, string status)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand("UPDATE sessions SET status = @s WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    public void EndSession(Guid id, int durationSeconds)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "UPDATE sessions SET end_time = @et, duration = @d, status = 'processing' WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@et", Now());
            cmd.Parameters.AddWithValue("@d", durationSeconds);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    public void SetSessionAudioPath(Guid id, string audioPath)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand("UPDATE sessions SET audio_path = @p WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@p", audioPath);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 一次性登记分轨录音的两路路径（麦克风 / 系统声音）。
    /// 单路录音时传 null 即可（对应列写 NULL）。
    /// </summary>
    public void SetSessionAudioTracks(Guid id, string? microphonePath, string? systemPath)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "UPDATE sessions SET audio_path = @mic, audio_path_system = @sys WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@mic", (object?)microphonePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sys", (object?)systemPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 读取会话的两路录音路径（供删除清理与排查用）。库中没有记录时返回两个 null。
    /// 列不存在（旧库未补列成功）同样返回两个 null，不抛异常。
    /// </summary>
    public (string? Microphone, string? System) GetSessionAudioTracks(Guid id)
    {
        try
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "SELECT audio_path, audio_path_system FROM sessions WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (null, null);
            var mic = reader.IsDBNull(0) ? null : reader.GetString(0);
            var sys = reader.IsDBNull(1) ? null : reader.GetString(1);
            return (mic, sys);
        }
        catch
        {
            return (null, null);
        }
    }

    // ── 截图 ──────────────────────────────────────────────

    public void SaveScreenshot(Guid sessionId, int seqNo, double timestamp, string type,
        byte[] imageData, string? url)
    {
        var id = Guid.NewGuid();
        var dir = ScreenshotDirectory(sessionId);
        Directory.CreateDirectory(dir);
        var imagePath = Path.Combine(dir, $"{seqNo:0000}.jpg");
        File.WriteAllBytes(imagePath, imageData);

        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            // 同 seq 已存在则覆盖（唯一约束）
            using var del = new SQLiteCommand("DELETE FROM screenshots WHERE session_id = @s AND seq_no = @n", db);
            del.Parameters.AddWithValue("@s", sessionId.ToString());
            del.Parameters.AddWithValue("@n", seqNo);
            del.ExecuteNonQuery();

            using var cmd = new SQLiteCommand(@"
                INSERT INTO screenshots (id, session_id, seq_no, timestamp, type, image_path, created_at)
                VALUES (@id, @s, @n, @ts, @ty, @p, @ca)", db);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.Parameters.AddWithValue("@s", sessionId.ToString());
            cmd.Parameters.AddWithValue("@n", seqNo);
            cmd.Parameters.AddWithValue("@ts", timestamp);
            cmd.Parameters.AddWithValue("@ty", type);
            cmd.Parameters.AddWithValue("@p", imagePath);
            cmd.Parameters.AddWithValue("@ca", Now());
            cmd.ExecuteNonQuery();
        }
    }

    public List<(int SeqNo, double Timestamp, string Type, string ImagePath)> ListScreenshots(Guid sessionId)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT seq_no, timestamp, type, image_path FROM screenshots WHERE session_id = @s ORDER BY seq_no", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        var list = new List<(int, double, string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetInt32(0), reader.GetDouble(1), reader.GetString(2), reader.GetString(3)));
        return list;
    }

    public void SetScreenshotOcr(Guid sessionId, int seqNo, string ocrText)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "UPDATE screenshots SET ocr_text = @o WHERE session_id = @s AND seq_no = @n", db);
            cmd.Parameters.AddWithValue("@o", ocrText);
            cmd.Parameters.AddWithValue("@s", sessionId.ToString());
            cmd.Parameters.AddWithValue("@n", seqNo);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 缓存截图的感知哈希（见 <see cref="PerceptualHash"/>）。写失败不影响出图，
    /// 只是下次还得重算——因此这里不抛异常。
    /// </summary>
    public void SetScreenshotHash(Guid sessionId, int seqNo, string phash)
    {
        try
        {
            lock (_writeLock)
            {
                using var db = NewConnection();
                db.Open();
                using var cmd = new SQLiteCommand(
                    "UPDATE screenshots SET phash = @h WHERE session_id = @s AND seq_no = @n", db);
                cmd.Parameters.AddWithValue("@h", phash);
                cmd.Parameters.AddWithValue("@s", sessionId.ToString());
                cmd.Parameters.AddWithValue("@n", seqNo);
                cmd.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalRepository] 截图哈希落库失败: {ex.Message}");
        }
    }

    public List<(int SeqNo, double Timestamp, string Type, string? OcrText)> ListScreenshotsWithOcr(Guid sessionId)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT seq_no, timestamp, type, ocr_text FROM screenshots WHERE session_id = @s ORDER BY seq_no", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        var list = new List<(int, double, string, string?)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetInt32(0), reader.GetDouble(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return list;
    }

    /// <summary>截图行（含图片路径与 OCR 文本）。<c>OcrText == null</c> 表示"还没识别过"，
    /// 空串表示"识别过了，图里没有文字"——处理管线据此决定要不要现场补做 OCR。</summary>
    public List<ScreenshotRow> ListScreenshotsDetailed(Guid sessionId)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT seq_no, timestamp, type, image_path, ocr_text, phash FROM screenshots WHERE session_id = @s ORDER BY seq_no", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        var list = new List<ScreenshotRow>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ScreenshotRow(
                reader.GetInt32(0),
                reader.GetDouble(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return list;
    }

    // ── 增量转写块（v0.7 边录边转写）──────────────────────
    //
    // 存在的意义：录音期间每整理完 30 秒音频就落一块，因此
    // · 下课时绝大多数音频已经转写完，课后只需补最后一块；
    // · 中途崩溃/断电也不会白跑（旧实现一旦失败就是整条音轨重来）；
    // · 库里缺哪个块号，课后补算就重算哪一个 —— "已完成的块"本身就是有效性记录。

    public void SaveTranscriptChunk(Guid sessionId, RecordingAudioSource source, int chunkIndex, int startSeconds, string text)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(@"
                INSERT INTO transcript_chunks (session_id, track, chunk_index, start_seconds, text, created_at)
                VALUES (@s, @t, @i, @sec, @txt, @ca)
                ON CONFLICT(session_id, track, chunk_index)
                DO UPDATE SET text = @txt, start_seconds = @sec, created_at = @ca", db);
            cmd.Parameters.AddWithValue("@s", sessionId.ToString());
            cmd.Parameters.AddWithValue("@t", (int)source);
            cmd.Parameters.AddWithValue("@i", chunkIndex);
            cmd.Parameters.AddWithValue("@sec", startSeconds);
            cmd.Parameters.AddWithValue("@txt", text ?? "");
            cmd.Parameters.AddWithValue("@ca", Now());
            cmd.ExecuteNonQuery();
        }
    }

    public List<(int Index, string Text)> ListTranscriptChunks(Guid sessionId, RecordingAudioSource source)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT chunk_index, text FROM transcript_chunks WHERE session_id = @s AND track = @t ORDER BY chunk_index", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        cmd.Parameters.AddWithValue("@t", (int)source);
        var list = new List<(int, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetInt32(0), reader.IsDBNull(1) ? "" : reader.GetString(1)));
        return list;
    }

    // ── 笔记 ──────────────────────────────────────────────

    public void SaveNote(Models.Note note)
    {
        var id = Guid.NewGuid();
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            // 唯一约束：同一 session 仅一份笔记，重复保存则先删除旧行
            using var del = new SQLiteCommand("DELETE FROM notes WHERE session_id = @s", db);
            del.Parameters.AddWithValue("@s", note.SessionId.ToString());
            del.ExecuteNonQuery();

            using var cmd = new SQLiteCommand(@"
                INSERT INTO notes (id, session_id, title, content_markdown, summary, key_points, created_at, updated_at)
                VALUES (@id, @s, @t, @mk, @sum, @kp, @ca, @ua)", db);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.Parameters.AddWithValue("@s", note.SessionId.ToString());
            cmd.Parameters.AddWithValue("@t", (object?)note.Title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@mk", (object?)note.ContentMarkdown ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sum", (object?)note.Summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@kp", DBNull.Value);
            cmd.Parameters.AddWithValue("@ca", Now());
            cmd.Parameters.AddWithValue("@ua", Now());
            cmd.ExecuteNonQuery();
        }
    }

    public Models.Note? GetNote(Guid sessionId)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT id, session_id, title, content_markdown, summary FROM notes WHERE session_id = @s", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        var note = new Models.Note
        {
            Id = Guid.Parse(reader.GetString(0)),
            SessionId = Guid.Parse(reader.GetString(1)),
            Title = reader.IsDBNull(2) ? null : reader.GetString(2),
            ContentMarkdown = reader.IsDBNull(3) ? null : reader.GetString(3),
            Summary = reader.IsDBNull(4) ? null : reader.GetString(4),
        };
        return note;
    }

    /// <summary>
    /// 读取库里**已经算好的**转写（按音轨拼接），供"重新生成笔记"使用：
    /// 转写一次要几分钟到十几分钟，重新生成时绝不能再跑一遍。
    /// 返回空列表表示这节课没有转写数据（可能还没转写、或已按 v1.2 策略清理）。
    /// </summary>
    public List<(RecordingAudioSource Source, string Text)> ListStoredTranscripts(Guid sessionId)
    {
        var result = new List<(RecordingAudioSource, string)>();
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT track, chunk_index, text FROM transcript_chunks WHERE session_id = @s ORDER BY track, chunk_index", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());

        var byTrack = new SortedDictionary<int, List<string>>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                int track = reader.GetInt32(0);
                string text = reader.IsDBNull(2) ? "" : reader.GetString(2);
                if (!byTrack.TryGetValue(track, out var list))
                    byTrack[track] = list = new List<string>();
                list.Add(text);
            }
        }

        foreach (var (track, texts) in byTrack)
        {
            // 与 SenseVoiceSttService.JoinChunks 同口径：丢空块、单空格连接
            string joined = string.Join(" ", texts.Where(t => !string.IsNullOrWhiteSpace(t))).Trim();
            result.Add(((RecordingAudioSource)track, joined));
        }
        return result;
    }

    /// <summary>一次原料清理干了什么（给进度文案与单测断言用）。</summary>
    /// <param name="FilesDeleted">删掉的文件个数（录音 + 截图）。</param>
    /// <param name="BytesFreed">释放的磁盘字节数。</param>
    /// <param name="ScreenshotsDeleted">是否删掉了截图目录。</param>
    public sealed record MaterialPurgeResult(int FilesDeleted, long BytesFreed, bool ScreenshotsDeleted);

    /// <summary>
    /// **删掉一节课的全部原料**：录音文件（含 %TEMP% 里的原始录音）、截图文件与截图行、转写块。
    /// 笔记与会话记录保留——用户在主页仍能看到、导出这节课的笔记。
    ///
    /// 这是 v1.2 的核心策略：笔记生成成功后原料立即清理（不再按天数留存），
    /// 一节 40 分钟的原料约 73 MB 音频 + 50 MB 截图，一学期下来是几十 GB，
    /// 而笔记生成成功后它们再无用处。**生成失败的会话绝不能调用它**（见 NoteRetryPolicy）。
    /// </summary>
    public MaterialPurgeResult PurgeSessionMaterial(Guid id)
    {
        int files = 0;
        long bytes = 0;

        // 1. 录音：数据目录里的归档副本（两路）
        var (mic, sys) = GetSessionAudioTracks(id);
        foreach (var path in new[] { mic, sys })
            files += TryDeleteFile(path, ref bytes);

        // 1b. 录音原件：录音先写 %TEMP%，落盘是复制而非移动，于是原件一直留在临时目录
        //     （旧版明确写着"程序不会删"）。用户要求"完全删去录音"，这里一并清掉。
        foreach (var temp in TempRecordingPaths(id))
            files += TryDeleteFile(temp, ref bytes);

        SetSessionAudioTracks(id, null, null);

        // 2. 截图：文件（按会话目录存放）
        bool shotsDeleted = false;
        var shotsDir = ScreenshotDirectory(id);
        try
        {
            if (Directory.Exists(shotsDir))
            {
                foreach (var file in Directory.EnumerateFiles(shotsDir, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(file).Length; } catch { /* 统计失败不影响删除 */ }
                    files++;
                }
                Directory.Delete(shotsDir, recursive: true);
                shotsDeleted = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalRepository] 删除截图目录失败: {ex.Message}");
        }

        // 3. 库里的截图行与转写块
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using (var cmd = new SQLiteCommand("DELETE FROM screenshots WHERE session_id = @s", db))
            { cmd.Parameters.AddWithValue("@s", id.ToString()); cmd.ExecuteNonQuery(); }
            using (var cmd = new SQLiteCommand("DELETE FROM transcript_chunks WHERE session_id = @s", db))
            { cmd.Parameters.AddWithValue("@s", id.ToString()); cmd.ExecuteNonQuery(); }
        }

        return new MaterialPurgeResult(files, bytes, shotsDeleted);
    }

    /// <summary>
    /// 这节课是否还留着任何还能用的原料（归档录音 / %TEMP% 原始录音 / 截图 / 转写块）。
    /// 用来决定"笔记页还能不能重新生成"、"这节还值不值得自动重试"。
    /// </summary>
    public bool HasSessionMaterial(Guid id)
    {
        if (HasTranscriptChunks(id))
            return true;

        var (mic, sys) = GetSessionAudioTracks(id);
        foreach (var path in new[] { mic, sys })
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return true;

        foreach (var temp in TempRecordingPaths(id))
            if (File.Exists(temp))
                return true;

        try
        {
            return Directory.Exists(ScreenshotDirectory(id));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 重建这节课的录音文件清单，供"课后补转写 / 自动重试"使用：
    /// 优先用数据目录里的归档副本；归档丢了但 %TEMP% 原始录音还在时用原件。
    /// 两者都没有则返回 <c>null</c>（调用方改为只用库里的转写）。
    /// </summary>
    public RecordingAudio? LoadRecordingAudio(Guid id)
    {
        var (mic, sys) = GetSessionAudioTracks(id);
        var temp = TempRecordingPaths(id).ToArray();   // [0]=单路 [1]=麦克风 [2]=系统声音
        var files = new List<RecordingAudioFile>();

        // 麦克风那一路：优先归档副本；归档丢了但 %TEMP% 原件还在时用原件
        // （单路录音的原件名没有 _mic 后缀，所以两个候选都要试，否则"单路录音重试"会找不到音频）
        var micPath = FirstExisting(mic, temp.Length > 1 ? temp[1] : null, temp[0]);
        if (micPath != null)
            files.Add(new RecordingAudioFile(RecordingAudioSource.Microphone, micPath));

        var sysPath = FirstExisting(sys, temp.Length > 2 ? temp[2] : null);
        if (sysPath != null)
            files.Add(new RecordingAudioFile(RecordingAudioSource.System, sysPath));

        return files.Count == 0 ? null : new RecordingAudio(files);
    }

    /// <summary>
    /// 启动兜底清理：<c>completed</c> 的会话按 v1.2 策略不该再残留原料。
    /// 典型残留来源：升级前留下的旧数据、清理到一半断电/崩溃。
    /// 返回被清理的会话数。**只碰仍处于 completed 的会话**，失败待重试的会话一律不动。
    ///
    /// ⚠️ 上面那份 id 列表是**快照**：清理过程中用户可能对某节已完成的课点了「重新生成」，
    /// 它会立刻变成 processing 并开始读自己的音频/转写。所以动刀前必须复查状态，
    /// 否则会把一条正在跑的管线脚下的素材抽掉。
    /// </summary>
    public int PurgeLeftoverMaterialOfCompletedSessions()
    {
        var ids = new List<Guid>();
        using (var db = NewConnection())
        {
            db.Open();
            using var cmd = new SQLiteCommand("SELECT id FROM sessions WHERE status = 'completed'", db);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (Guid.TryParse(reader.GetString(0), out var id))
                    ids.Add(id);
            }
        }

        int purged = 0;
        foreach (var id in ids)
        {
            try
            {
                // 复查：状态已不是 completed（有人刚把它拿回处理中，或它已被删除）→ 跳过
                if (GetSession(id)?.Status != "completed")
                    continue;
                if (!HasSessionMaterial(id))
                    continue;
                PurgeSessionMaterial(id);
                purged++;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LocalRepository] 清理残留原料失败 {id}: {ex.Message}");
            }
        }
        return purged;
    }

    /// <summary>该会话是否已经有转写块（= 语音识别成功过）。</summary>
    public bool HasTranscriptChunks(Guid sessionId)
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT 1 FROM transcript_chunks WHERE session_id = @s LIMIT 1", db);
        cmd.Parameters.AddWithValue("@s", sessionId.ToString());
        return cmd.ExecuteScalar() != null;
    }

    // ── 笔记自动重试（v1.2：生成失败的课保留原料并主动重新生成）──────────

    /// <summary>一节待重试的课。</summary>
    /// <param name="Id">会话 Id。</param>
    /// <param name="Course">当前科目（可能仍是「待识别」）。</param>
    /// <param name="Title">标题（可为空）。</param>
    /// <param name="Attempts">已失败的次数。</param>
    public sealed record NoteRetryCandidate(Guid Id, string Course, string? Title, int Attempts);

    /// <summary>登记"这次又失败了、什么时候再试"。</summary>
    public void ScheduleNoteRetry(Guid id, int attempts, DateTime? nextAttemptUtc)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "UPDATE sessions SET note_retry_count = @n, note_retry_at = @at WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@n", Math.Max(0, attempts));
            cmd.Parameters.AddWithValue("@at",
                nextAttemptUtc.HasValue ? nextAttemptUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>清掉重试登记（笔记成功或用户手动重新生成成功后调用）。</summary>
    public void ClearNoteRetry(Guid id) => ScheduleNoteRetry(id, 0, null);

    /// <summary>这节课已经失败过几次（自动重试计数）。读不到时按 0 处理。</summary>
    public int GetNoteRetryAttempts(Guid id)
    {
        try
        {
            using var db = NewConnection();
            db.Open();
            using var cmd = new SQLiteCommand(
                "SELECT COALESCE(note_retry_count, 0) FROM sessions WHERE id = @id", db);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            var value = cmd.ExecuteScalar();
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 放弃自动重试（重试次数用尽，或这节课已经没有任何原料可重试）。
    /// 状态保持原样，原料保留，用户可以手动重新生成。
    /// </summary>
    public void AbandonNoteRetry(Guid id, int attempts)
        => ScheduleNoteRetry(id, Math.Max(attempts, NoteRetryPolicy.MaxAttempts), null);

    /// <summary>
    /// 到期待重试的会话（<paramref name="utcNow"/> 之后到期的挑出来）：
    /// 状态为 <c>note_failed</c>（笔记没生成好）或 <c>failed</c>（管线异常/中断），
    /// 且已失败次数未达上限。按"最早到期优先"返回，调用方逐个处理。
    /// </summary>
    public IReadOnlyList<NoteRetryCandidate> ListDueNoteRetries(DateTime utcNow, int maxAttempts)
    {
        var due = new List<(NoteRetryCandidate Candidate, DateTime Sort)>();

        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(@"
            SELECT id, course, title, note_retry_count, note_retry_at FROM sessions
            WHERE status IN ('note_failed', 'failed') AND COALESCE(note_retry_count, 0) < @max", db);
        cmd.Parameters.AddWithValue("@max", Math.Max(1, maxAttempts));

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!Guid.TryParse(reader.GetString(0), out var id))
                continue;
            string course = reader.IsDBNull(1) ? "" : reader.GetString(1);
            string? title = reader.IsDBNull(2) ? null : reader.GetString(2);
            int attempts = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);

            // 没有 next_retry_at（旧数据/刚失败）→ 立即轮到；有则比较时间
            var sort = DateTime.MinValue;
            if (!reader.IsDBNull(4) &&
                DateTime.TryParse(reader.GetString(4), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var at))
            {
                if (at.ToUniversalTime() > utcNow.ToUniversalTime())
                    continue;   // 还没到重试时间
                sort = at.ToUniversalTime();
            }

            due.Add((new NoteRetryCandidate(id, course, title, attempts), sort));
        }

        return due.OrderBy(x => x.Sort).Select(x => x.Candidate).ToList();
    }

    /// <summary>还有多少节课在等自动重试（主页提示用）。</summary>
    public int CountSessionsAwaitingNoteRetry()
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT COUNT(*) FROM sessions WHERE status IN ('note_failed', 'failed') " +
            "AND COALESCE(note_retry_count, 0) < @max", db);
        cmd.Parameters.AddWithValue("@max", NoteRetryPolicy.MaxAttempts);
        var value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
    }

    /// <summary>
    /// 截图目录（截图文件按会话分目录存放：<see cref="ScreenshotRoot"/>/{id}）。
    /// 走实例上的 <see cref="ScreenshotRoot"/>，单测才不会往用户真实截图目录里写文件。
    /// </summary>
    private string ScreenshotDirectory(Guid id) => Path.Combine(ScreenshotRoot, id.ToString());

    /// <summary>
    /// 录音原件在 %TEMP% 的路径（顺序固定：单路 / 麦克风 / 系统声音）。
    /// 与 RecordingViewModel.StartRecordingAsync 的命名保持一致。
    /// </summary>
    private static IEnumerable<string> TempRecordingPaths(Guid id)
    {
        var dir = Path.GetTempPath();
        yield return Path.Combine(dir, $"classnote_{id}.wav");
        yield return Path.Combine(dir, $"classnote_{id}_mic.wav");
        yield return Path.Combine(dir, $"classnote_{id}_system.wav");
    }

    private static string? FirstExisting(params string?[] paths)
    {
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>删文件并累计释放字节数；返回是否真的删掉了一个文件（失败只留痕）。</summary>
    private static int TryDeleteFile(string? path, ref long bytes)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0;
        try
        {
            if (!File.Exists(path))
                return 0;
            long size = new FileInfo(path).Length;
            File.Delete(path);
            bytes += size;
            return 1;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalRepository] 删除文件失败 {path}: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 删除一个会话及其全部关联数据：录音（含 %TEMP% 原件）、截图文件与行、转写块、笔记行、会话行。
    /// 幂等：会话不存在时静默返回。
    /// </summary>
    public void DeleteSession(Guid id)
    {
        var sid = id.ToString();

        // 1+2. 原料（录音 / 截图 / 转写）：与"笔记成功后清理"走同一条路径，避免两处口径不一致
        try
        {
            PurgeSessionMaterial(id);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalRepository] 删除会话原料失败 {sid}: {ex.Message}");
        }

        // 3. 库记录（笔记 / 会话）
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using (var cmd = new SQLiteCommand("DELETE FROM notes WHERE session_id = @s", db))
            { cmd.Parameters.AddWithValue("@s", sid); cmd.ExecuteNonQuery(); }
            using (var cmd = new SQLiteCommand("DELETE FROM sessions WHERE id = @s", db))
            { cmd.Parameters.AddWithValue("@s", sid); cmd.ExecuteNonQuery(); }
        }
    }

    // ── 课表（定时记录）──────────────────────────────────────
    //
    // v1.2 起课表只有"星期 + 时间段"：用户不再填科目，科目由 LLM 在录音结束后判别
    // （见 SubjectCatalog）。表里的 course / title 两列**保留但不再使用**
    // （老库不必迁移），写入时固定为空——读取时也不映射到模型上。

    /// <summary>读取全部每周课表条目（未按时间排序）。</summary>
    public List<Models.ScheduleEntry> ListScheduleEntries()
    {
        using var db = NewConnection();
        db.Open();
        using var cmd = new SQLiteCommand(
            "SELECT id, weekday_index, start_min, end_min, enabled FROM schedule_entries", db);
        var list = new List<Models.ScheduleEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new Models.ScheduleEntry
            {
                Id = Guid.Parse(reader.GetString(0)),
                WeekdayIndex = reader.GetInt32(1),
                StartMin = reader.GetInt32(2),
                EndMin = reader.GetInt32(3),
                Enabled = reader.GetInt32(4) != 0,
            });
        }
        return list;
    }

    /// <summary>
    /// 全量覆盖保存课表（事务内先删后插）。UI 编辑器每次"保存"整体提交，
    /// 条目少、频率低，全量替换比逐条 diff 更简单可靠，且保证与内存一致。
    /// course 列固定写空串（列是 NOT NULL），title 写 NULL。
    /// </summary>
    public void ReplaceScheduleEntries(IEnumerable<Models.ScheduleEntry> entries)
    {
        lock (_writeLock)
        {
            using var db = NewConnection();
            db.Open();
            using var tx = db.BeginTransaction();
            using (var del = new SQLiteCommand("DELETE FROM schedule_entries", db))
                del.ExecuteNonQuery();

            using var cmd = new SQLiteCommand(@"
                INSERT INTO schedule_entries (id, weekday_index, start_min, end_min, course, title, enabled, created_at)
                VALUES (@id, @wd, @s, @e, '', NULL, @en, @ca)", db);
            var idP = cmd.Parameters.Add("@id", System.Data.DbType.String);
            var wdP = cmd.Parameters.Add("@wd", System.Data.DbType.Int32);
            var sP = cmd.Parameters.Add("@s", System.Data.DbType.Int32);
            var eP = cmd.Parameters.Add("@e", System.Data.DbType.Int32);
            var enP = cmd.Parameters.Add("@en", System.Data.DbType.Int32);
            var caP = cmd.Parameters.Add("@ca", System.Data.DbType.String);
            foreach (var entry in entries)
            {
                idP.Value = entry.Id.ToString();
                wdP.Value = entry.WeekdayIndex;
                sP.Value = entry.StartMin;
                eP.Value = entry.EndMin;
                enP.Value = entry.Enabled ? 1 : 0;
                caP.Value = Now();
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Dispose()
    {
        // 连接按需创建并释放，无长生命周期资源
    }
}
