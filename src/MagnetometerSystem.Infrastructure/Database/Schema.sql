-- 统一 schema：所有表与索引
-- 协议驱动：readings / corrected_readings 的通道数据以 JSON blob 形式存储

CREATE TABLE IF NOT EXISTS sessions (
    id              TEXT PRIMARY KEY,
    name            TEXT NOT NULL,
    started_at      TEXT NOT NULL,
    ended_at        TEXT,
    sensor_type     TEXT NOT NULL,
    sample_rate     REAL NOT NULL,
    channel_count   INTEGER NOT NULL,
    channel_names   TEXT,
    channel_units   TEXT,
    legacy_data_table TEXT,
    device_info     TEXT,
    connection_type TEXT,
    notes           TEXT,
    total_readings  INTEGER DEFAULT 0
);

CREATE TABLE IF NOT EXISTS readings (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    session_id  TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    timestamp   TEXT NOT NULL,
    data        TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_readings_session_time_v2
    ON readings(session_id, timestamp);

CREATE TABLE IF NOT EXISTS corrected_readings (
    id                      INTEGER PRIMARY KEY AUTOINCREMENT,
    original_reading_id     INTEGER NOT NULL,
    session_id              TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    timestamp               TEXT NOT NULL,
    correction_profile_id   TEXT NOT NULL,
    data                    TEXT NOT NULL,
    corrected_at            TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_corrected_session_v2 ON corrected_readings(session_id);
CREATE INDEX IF NOT EXISTS idx_corrected_profile_v2 ON corrected_readings(session_id, correction_profile_id);

-- (session_id, correction_profile_id, original_reading_id) 索引由 DatabaseInitializer 建立：
-- 旧库补建可能较慢，需要避开采集并离开界面线程。

-- 改正结果各“代”的特殊状态，没有登记的结果即为可见版本。见 SqliteStorageService.Corrections.cs。
CREATE TABLE IF NOT EXISTS correction_generations (
    session_id  TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    storage_id  TEXT NOT NULL,  -- corrected_readings.correction_profile_id 中的值
    version_id  TEXT NOT NULL,  -- 对外的版本标识
    state       TEXT NOT NULL,  -- building / ready / retired
    PRIMARY KEY (session_id, storage_id)
);

-- 正在分批删除、尚未删完的会话。标记与会话行一起级联清除；存在期间数据不完整，不能读取，只能继续删除。
CREATE TABLE IF NOT EXISTS session_deletions (
    session_id  TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
    started_at  TEXT NOT NULL
);

-- 每个会话最后一批读数交给存储时的采集时钟时间，与那批读数同时提交；会话没有正常结束时，用它限制结束时间。
-- 没有这一行的会话由旧版本创建。
CREATE TABLE IF NOT EXISTS session_receipts (
    session_id       TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
    last_received_at TEXT NOT NULL  -- UTC，只增不减
);

-- 采集途中电脑时钟被调整的记录，只用于显示；读数时间本身已保持连续。随会话行级联清除，旧版本程序删除会话时也一样。
CREATE TABLE IF NOT EXISTS session_clock_events (
    session_id      TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    seq             INTEGER NOT NULL,   -- 会话内第几次调整，从 0 开始；重复写入靠它忽略
    occurred_at     TEXT NOT NULL,      -- 发现的时刻，按读数时间（UTC）
    change_seconds  REAL NOT NULL,      -- 往前调为正，往回调为负
    PRIMARY KEY (session_id, seq)
);

-- 触发器对任何版本的程序都生效：旧版本若仍在写这个会话，写入失败并留在它的待写队列，而不是写进去再被删掉。
CREATE TRIGGER IF NOT EXISTS readings_reject_deleting BEFORE INSERT ON readings
WHEN EXISTS (SELECT 1 FROM session_deletions WHERE session_id = NEW.session_id)
BEGIN SELECT RAISE(ABORT, '会话正在删除，不能再写入数据'); END;

CREATE TRIGGER IF NOT EXISTS corrected_readings_reject_deleting BEFORE INSERT ON corrected_readings
WHEN EXISTS (SELECT 1 FROM session_deletions WHERE session_id = NEW.session_id)
BEGIN SELECT RAISE(ABORT, '会话正在删除，不能再写入数据'); END;

CREATE TABLE IF NOT EXISTS orthogonality_profiles (
    joint_json      TEXT,
    fitted_probe    TEXT,
    unit            TEXT NOT NULL DEFAULT '',
    id              TEXT PRIMARY KEY,
    name            TEXT NOT NULL,
    sensor_serial   TEXT,
    created_at      TEXT NOT NULL,
    offset_x        REAL NOT NULL,
    offset_y        REAL NOT NULL,
    offset_z        REAL NOT NULL,
    m00 REAL NOT NULL, m01 REAL NOT NULL, m02 REAL NOT NULL,
    m10 REAL NOT NULL, m11 REAL NOT NULL, m12 REAL NOT NULL,
    m20 REAL NOT NULL, m21 REAL NOT NULL, m22 REAL NOT NULL,
    residual_mean   REAL,
    residual_std    REAL,
    sample_count    INTEGER,
    notes           TEXT
);

CREATE TABLE IF NOT EXISTS calibration_profiles (
    id              TEXT PRIMARY KEY,
    name            TEXT NOT NULL,
    sensor_type     TEXT NOT NULL,
    sensor_serial   TEXT,
    created_at      TEXT NOT NULL,
    offset_values   TEXT NOT NULL,
    gain_values     TEXT NOT NULL,
    notes           TEXT
);

CREATE TABLE IF NOT EXISTS orthogonality_calibrations (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    device_id   TEXT NOT NULL,
    session_id  TEXT NOT NULL,
    matrix_json TEXT NOT NULL,
    created_at  TEXT NOT NULL,
    operator    TEXT,
    notes       TEXT
);

CREATE INDEX IF NOT EXISTS idx_ortho_device ON orthogonality_calibrations(device_id);
CREATE INDEX IF NOT EXISTS idx_ortho_session ON orthogonality_calibrations(session_id);

CREATE TABLE IF NOT EXISTS user_preferences (
    key         TEXT PRIMARY KEY,
    value       TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS settings (
    key         TEXT PRIMARY KEY,
    value       TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);
