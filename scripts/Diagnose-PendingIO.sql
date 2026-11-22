/*
DB Monitor v1.1 - pending I/O diagnostic capture
Run in SSMS on EACH physical SQL instance (not only the AG Listener).
SQL Server 2019: VIEW SERVER STATE.
SQL Server 2022+: VIEW SERVER PERFORMANCE STATE.
No business data, jobs or instance settings are changed.

Capture while the alert AND backup task are active, then once more after
the backup finishes. Keep the capture timestamps with the results.
io_pending_ms_ticks is an internal field: raw values below are NOT a
supported measurement of disk latency and are NOT converted to durations.
An unmatched handle does not by itself prove that a request is backup I/O.
File handles may change between DMV reads; an empty result is only a snapshot.
Results include server/database names, file paths and optional client metadata.
*/
SET NOCOUNT ON;

-- 1. Instance and capture time. No clock subtraction is performed.
SELECT
    SYSDATETIMEOFFSET() AS captured_at,
    CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS server_name,
    CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS product_version,
    CONVERT(nvarchar(128), SERVERPROPERTY('Edition')) AS edition,
    sqlserver_start_time
FROM sys.dm_os_sys_info;

-- 2. Requests matching ordinary SQL database files versus other handles.
SELECT
    SYSDATETIMEOFFSET() AS captured_at,
    COUNT_BIG(*) AS os_pending_requests,
    COALESCE(SUM(CONVERT(bigint, CASE WHEN EXISTS_MATCH.file_handle IS NOT NULL THEN 1 ELSE 0 END)), 0) AS matching_database_file_requests,
    COALESCE(SUM(CONVERT(bigint, CASE WHEN EXISTS_MATCH.file_handle IS NULL THEN 1 ELSE 0 END)), 0) AS unmatched_requests,
    MAX(p.io_pending_ms_ticks) AS max_internal_ticks_raw
FROM sys.dm_io_pending_io_requests AS p
LEFT JOIN sys.dm_io_virtual_file_stats(NULL, NULL) AS EXISTS_MATCH
    ON p.io_handle = EXISTS_MATCH.file_handle
WHERE p.io_pending = 1;

-- 3. Inspect the largest raw values. A database match is evidence of scope,
--    not proof of a disk timeout. Results are capped at 100 requests.
SELECT TOP (100)
    SYSDATETIMEOFFSET() AS captured_at,
    p.io_type,
    p.io_pending,
    p.io_pending_ms_ticks AS internal_ticks_raw,
    CONVERT(varchar(18), p.io_completion_request_address, 1) AS request_address,
    CONVERT(varchar(18), p.io_handle, 1) AS io_handle,
    p.io_offset,
    CASE WHEN v.file_handle IS NOT NULL
        THEN 'database_file'
        ELSE 'unmatched_handle_requires_investigation'
    END AS handle_scope,
    v.database_id,
    DB_NAME(v.database_id) AS database_name,
    v.file_id,
    f.type_desc AS database_file_type,
    f.name AS logical_file_name,
    f.physical_name AS database_file_path
FROM sys.dm_io_pending_io_requests AS p
LEFT JOIN sys.dm_io_virtual_file_stats(NULL, NULL) AS v
    ON v.file_handle = p.io_handle
LEFT JOIN sys.master_files AS f
    ON f.database_id = v.database_id AND f.file_id = v.file_id
WHERE p.io_pending = 1
ORDER BY p.io_pending_ms_ticks DESC;

-- 4. Some versions expose a handle path. Query it only when the column exists.
--    A .bak path, VDI device or pipe may help identify backup activity;
--    interpret it with the backup product/job and request state.
IF EXISTS (
    SELECT 1 FROM sys.all_columns
    WHERE object_id = OBJECT_ID(N'sys.dm_io_pending_io_requests')
      AND name = N'io_handle_path'
)
    EXEC sys.sp_executesql N'
        SELECT TOP (100)
            SYSDATETIMEOFFSET() AS captured_at,
            io_type, io_pending, io_pending_ms_ticks AS internal_ticks_raw,
            CONVERT(varchar(18), io_handle, 1) AS io_handle,
            io_handle_path
        FROM sys.dm_io_pending_io_requests
        WHERE io_pending = 1
        ORDER BY io_pending_ms_ticks DESC;';
ELSE
    SELECT 'io_handle_path is not exposed on this SQL Server version.' AS diagnostic_note;

-- 5. Current backup/restore requests and current user I/O waits.
--    wait_time below is the documented CURRENT request wait, not a
--    per-file disk service time. No SQL text or passwords are collected.
SELECT TOP (100)
    SYSDATETIMEOFFSET() AS captured_at,
    r.session_id,
    r.command,
    DB_NAME(r.database_id) AS database_name,
    r.status,
    r.wait_type,
    r.wait_time AS current_wait_ms,
    r.total_elapsed_time AS request_elapsed_ms,
    r.percent_complete,
    s.program_name
FROM sys.dm_exec_requests AS r
JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
WHERE r.session_id <> @@SPID
  AND (r.command LIKE N'BACKUP%' OR r.command LIKE N'RESTORE%'
       OR (s.is_user_process = 1 AND
           (r.wait_type LIKE N'PAGEIOLATCH[_]%'
            OR r.wait_type IN (N'WRITELOG', N'IO_COMPLETION', N'ASYNC_IO_COMPLETION', N'BACKUPIO'))))
ORDER BY r.wait_time DESC, r.total_elapsed_time DESC;

-- 6. File counters for a second capture 30-60 seconds later.
--    Interval read latency = delta(io_stall_read_ms) / delta(num_of_reads).
--    Interval write latency = delta(io_stall_write_ms) / delta(num_of_writes).
--    Compare the same file and SQL startup time; a zero operation delta
--    gives no latency measurement. Counter resets invalidate the interval.
SELECT TOP (250)
    SYSDATETIMEOFFSET() AS captured_at,
    v.database_id, DB_NAME(v.database_id) AS database_name, v.file_id,
    f.type_desc, f.name AS logical_file_name,
    v.num_of_reads, v.io_stall_read_ms,
    v.num_of_writes, v.io_stall_write_ms
FROM sys.dm_io_virtual_file_stats(NULL, NULL) AS v
JOIN sys.master_files AS f ON f.database_id = v.database_id AND f.file_id = v.file_id
ORDER BY v.database_id, v.file_id;

-- Separately inspect the SQL Server error log around the capture time for
-- error 833 (I/O longer than 15 seconds), and Windows storage event logs.
-- Absence of error 833 alone does not exclude a storage performance issue.
