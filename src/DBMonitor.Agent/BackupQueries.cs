namespace DBMonitor.Agent;

// Read-only local msdb evidence. No backup commands or SQL Agent job controls are executed.
public static class BackupQueries
{
    public const string Inventory = """
        SELECT TOP(201) d.database_id,d.name database_name,d.state_desc,d.recovery_model_desc,
          CONVERT(varchar(36),dr.family_guid) family_guid,
          CONVERT(varchar(36),adc.group_id) ag_group_id,CONVERT(varchar(36),adc.group_database_id) ag_database_id,
          (SELECT COUNT(*) FROM sys.availability_replicas ar WHERE ar.group_id=adc.group_id) ag_replica_count,
          COUNT(*) OVER() total_databases,
          CONVERT(varchar(23),f.backup_finish_date,126) full_finish_local,DATEDIFF(SECOND,f.backup_finish_date,GETDATE()) full_age_seconds,f.is_copy_only full_copy_only,
          CONVERT(varchar(23),i.backup_finish_date,126) diff_finish_local,DATEDIFF(SECOND,i.backup_finish_date,GETDATE()) diff_age_seconds,i.type diff_backup_type,
          CONVERT(varchar(23),l.backup_finish_date,126) log_finish_local,DATEDIFF(SECOND,l.backup_finish_date,GETDATE()) log_age_seconds
        FROM sys.databases d
        LEFT JOIN sys.database_recovery_status dr ON dr.database_id=d.database_id
        LEFT JOIN sys.availability_databases_cluster adc ON adc.group_database_id=d.group_database_id
        OUTER APPLY(SELECT TOP(1) b.backup_finish_date,b.is_copy_only FROM msdb.dbo.backupset b
          WHERE b.database_name=d.name AND b.family_guid=dr.family_guid AND b.type='D'
          AND b.backup_finish_date IS NOT NULL AND b.is_damaged=0 ORDER BY b.backup_finish_date DESC,b.backup_set_id DESC) f
        OUTER APPLY(SELECT TOP(1) b.backup_finish_date,b.type FROM msdb.dbo.backupset b
          WHERE b.database_name=d.name AND b.family_guid=dr.family_guid AND b.type IN('I','D') AND b.is_copy_only=0
          AND b.backup_finish_date IS NOT NULL AND b.is_damaged=0 ORDER BY b.backup_finish_date DESC,b.backup_set_id DESC) i
        OUTER APPLY(SELECT TOP(1) b.backup_finish_date FROM msdb.dbo.backupset b
          WHERE b.database_name=d.name AND b.family_guid=dr.family_guid AND b.type='L' AND b.is_copy_only=0
          AND b.backup_finish_date IS NOT NULL AND b.is_damaged=0 ORDER BY b.backup_finish_date DESC,b.backup_set_id DESC) l
        WHERE d.database_id<>2 AND d.source_database_id IS NULL ORDER BY d.database_id;
        """;
    public const string History = """
        SELECT TOP(101) b.backup_set_id,b.database_name,b.type backup_type,
          CONVERT(varchar(23),b.backup_start_date,126) started_local,CONVERT(varchar(23),b.backup_finish_date,126) finished_local,
          DATEDIFF(SECOND,b.backup_start_date,b.backup_finish_date) duration_seconds,
          b.backup_size,b.compressed_backup_size,b.is_copy_only,b.is_damaged,b.has_backup_checksums
        FROM msdb.dbo.backupset b
        JOIN sys.databases d ON d.name=b.database_name
        JOIN sys.database_recovery_status dr ON dr.database_id=d.database_id AND dr.family_guid=b.family_guid
        WHERE b.type IN('D','I','L') AND b.backup_finish_date>=DATEADD(DAY,-30,GETDATE())
        ORDER BY b.backup_set_id DESC;
        """;
    public const string Running = """
        SELECT TOP(51) r.session_id,r.database_id,DB_NAME(r.database_id) database_name,r.command,r.status,
          r.percent_complete,r.total_elapsed_time,r.estimated_completion_time,r.wait_type,r.wait_time
        FROM sys.dm_exec_requests r WHERE r.command LIKE 'BACKUP%' ORDER BY r.total_elapsed_time DESC;
        """;
    public const string Jobs = """
        DECLARE @agent_running bit=CASE WHEN EXISTS(SELECT 1 FROM sys.dm_server_services
          WHERE servicename LIKE N'SQL Server Agent%' AND status=4) THEN 1 ELSE 0 END;
        DECLARE @agent_session int=(SELECT MAX(session_id) FROM msdb.dbo.syssessions);
        SELECT TOP(201) 'job' row_kind,CONVERT(varchar(36),j.job_id) job_id,j.name job_name,j.enabled,
          CASE WHEN j.name LIKE N'%backup%' OR j.name LIKE N'%备份%' OR EXISTS(SELECT 1 FROM msdb.dbo.sysjobsteps s
            WHERE s.job_id=j.job_id AND (s.command LIKE N'%BACKUP%DATABASE%' OR s.command LIKE N'%BACKUP%LOG%' OR s.command LIKE N'%DatabaseBackup%')) THEN 1 ELSE 0 END is_candidate,
          h.instance_id last_run_id,h.run_status last_run_status,h.run_date last_run_date,h.run_time last_run_time,
          h.run_duration last_run_duration,h.sql_message_id,
          CASE WHEN @agent_running=1 AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL THEN 1 ELSE 0 END is_running,
          CASE WHEN @agent_running=1 AND a.start_execution_date IS NOT NULL AND a.stop_execution_date IS NULL THEN DATEDIFF(SECOND,a.start_execution_date,GETDATE()) END running_seconds,
          CONVERT(varchar(23),a.start_execution_date,126) started_local,
          n.next_run_date,n.next_run_time,COUNT(*) OVER() total_jobs
        FROM msdb.dbo.sysjobs j
        OUTER APPLY(SELECT TOP(1) instance_id,run_status,run_date,run_time,run_duration,sql_message_id FROM msdb.dbo.sysjobhistory
          WHERE job_id=j.job_id AND step_id=0 ORDER BY instance_id DESC) h
        LEFT JOIN msdb.dbo.sysjobactivity a ON a.job_id=j.job_id AND a.session_id=@agent_session
        OUTER APPLY(SELECT TOP(1) js.next_run_date,js.next_run_time FROM msdb.dbo.sysjobschedules js
          JOIN msdb.dbo.sysschedules sc ON sc.schedule_id=js.schedule_id AND sc.enabled=1
          WHERE js.job_id=j.job_id AND js.next_run_date>0 ORDER BY js.next_run_date,js.next_run_time) n
        ORDER BY j.name,j.job_id;
        SELECT TOP(201) 'run' row_kind,CONVERT(varchar(36),h.job_id) job_id,j.name job_name,h.instance_id,
          h.run_status,h.run_date,h.run_time,h.run_duration,h.sql_message_id
        FROM msdb.dbo.sysjobhistory h JOIN msdb.dbo.sysjobs j ON j.job_id=h.job_id
        WHERE h.step_id=0 AND h.run_date>=CONVERT(int,CONVERT(char(8),DATEADD(DAY,-30,GETDATE()),112))
        ORDER BY h.instance_id DESC;
        SELECT 'service' row_kind,@agent_running agent_running;
        """;
}
