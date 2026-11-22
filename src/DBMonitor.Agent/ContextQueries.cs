namespace DBMonitor.Agent;

public static class ContextQueries
{
    public const string Sessions = """
        SELECT TOP(20) SYSDATETIMEOFFSET() captured_at,s.session_id,r.request_id,s.login_time,
          COALESCE(r.database_id,s.database_id) database_id,DB_NAME(COALESCE(r.database_id,s.database_id)) database_name,r.user_id database_user_id,
          s.login_name,s.original_login_name,s.host_name,s.program_name,s.host_process_id,
          c.client_net_address,COALESCE(r.status,s.status) status,r.blocking_session_id,
          r.wait_type,r.wait_time,r.total_elapsed_time,r.command,r.cpu_time,r.logical_reads,r.reads,r.writes,
          CASE WHEN EXISTS(SELECT 1 FROM sys.dm_exec_requests b WHERE b.blocking_session_id=s.session_id) THEN 1 ELSE 0 END is_blocker,
          CASE WHEN r.session_id IS NULL THEN 'last_batch' ELSE 'current_statement' END sql_source,
          LEFT(CASE WHEN r.session_id IS NULL THEN txt.text ELSE SUBSTRING(txt.text,r.statement_start_offset/2+1,
            (CASE WHEN r.statement_end_offset=-1 THEN DATALENGTH(txt.text) ELSE r.statement_end_offset END-r.statement_start_offset)/2+1) END,2048) sql_text
        FROM sys.dm_exec_sessions s
        LEFT JOIN sys.dm_exec_requests r ON r.session_id=s.session_id
        OUTER APPLY(SELECT TOP(1) client_net_address,most_recent_sql_handle FROM sys.dm_exec_connections WHERE session_id=s.session_id ORDER BY connect_time DESC)c
        OUTER APPLY sys.dm_exec_sql_text(COALESCE(r.sql_handle,c.most_recent_sql_handle))txt
        WHERE s.is_user_process=1 AND s.session_id<>@@SPID AND s.program_name NOT LIKE N'DBMonitor.Agent%'
          AND (r.session_id IS NOT NULL OR EXISTS(SELECT 1 FROM sys.dm_exec_requests b WHERE b.blocking_session_id=s.session_id))
          AND COALESCE(r.wait_type,'')<>'SP_SERVER_DIAGNOSTICS_SLEEP'
        ORDER BY CASE WHEN EXISTS(SELECT 1 FROM sys.dm_exec_requests b WHERE b.blocking_session_id=s.session_id) THEN 0 WHEN r.blocking_session_id>0 THEN 1 ELSE 2 END,
          r.wait_time DESC,r.total_elapsed_time DESC,r.cpu_time DESC,s.session_id;
        """;
    public const string Deadlocks = """
        DECLARE @ring xml=(SELECT TRY_CAST(t.target_data AS xml) FROM sys.dm_xe_session_targets t
          JOIN sys.dm_xe_sessions s ON t.event_session_address=s.address WHERE s.name='system_health' AND t.target_name='ring_buffer');
        SELECT CASE WHEN @ring IS NULL THEN 'unavailable' ELSE 'available' END source_status,
          @ring.value('(/RingBufferTarget/@truncated)[1]','int') ring_truncated;
        WITH events AS(
          SELECT TOP(10) e.n.value('@timestamp','nvarchar(50)') event_time,e.n.query('data/value/deadlock') graph
          FROM @ring.nodes('/RingBufferTarget/event[@name="xml_deadlock_report"]')e(n)
          ORDER BY e.n.value('@timestamp','nvarchar(50)') DESC
        )
        SELECT TOP(20) e.event_time,
          CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(nvarchar(max),e.graph)),2) event_id,
          p.n.value('@id','nvarchar(100)') process_id,p.n.value('@spid','int') session_id,
          p.n.value('@currentdb','int') database_id,p.n.value('@currentdbname','nvarchar(128)') database_name,
          p.n.value('@loginname','nvarchar(128)') login_name,p.n.value('@hostname','nvarchar(128)') host_name,
          p.n.value('@clientapp','nvarchar(256)') program_name,p.n.value('@hostpid','nvarchar(32)') host_process_id,
          p.n.value('@waitresource','nvarchar(256)') wait_resource,p.n.value('@waittime','bigint') wait_time,
          p.n.value('@lockMode','nvarchar(40)') lock_mode,p.n.value('@isolationlevel','nvarchar(100)') isolation_level,
          p.n.value('@status','nvarchar(40)') status,
          CASE WHEN e.graph.exist('/deadlock/victim-list/victimProcess[@id=sql:column("pid.id")]')=1 THEN 1 ELSE 0 END is_victim,
          LEFT(COALESCE(NULLIF(NULLIF(TRIM(NCHAR(9)+NCHAR(10)+NCHAR(13)+N' ' FROM p.n.value('(executionStack/frame/text())[1]','nvarchar(2048)')),N''),N'unknown'),p.n.value('(inputbuf/text())[1]','nvarchar(2048)')),2048) sql_text,
          'deadlock_execution_stack_or_inputbuf' sql_source,
          e.graph.value('count(/deadlock/process-list/process)','int') total_processes
        FROM events e CROSS APPLY e.graph.nodes('/deadlock/process-list/process')p(n)
        CROSS APPLY(SELECT p.n.value('@id','nvarchar(100)') id)pid
        ORDER BY e.event_time DESC,process_id;
        """;
}
