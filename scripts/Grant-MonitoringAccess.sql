/* DBA review template. NOT executed by the inventory script.
   Run separately on EVERY physical SQL instance, including current secondaries.
   Change the Windows group below. No passwords, sysadmin, or database writes.
   VIEW ANY DEFINITION exposes metadata; use signed procedures instead if too broad.
   msdb history, Query Store, Windows/WSFC privileges are separate optional scopes. */
USE [master];
SET NOCOUNT ON;

DECLARE @Principal sysname = N'REPLACE_ME\SqlMonitorReaders';
-- Optional SQL Server 2022+ Error Log access. DBA must explicitly enable it.
DECLARE @EnableErrorLog bit = 0;
-- Optional backup and SQL Agent monitoring. Read access only, not SQLAgentOperatorRole.
DECLARE @EnableBackupMonitoring bit = 0;
IF @Principal LIKE N'REPLACE_ME%'
    THROW 50000, 'Replace the Windows domain group before running this script.', 1;

DECLARE @Quoted nvarchar(258) = QUOTENAME(@Principal);
DECLARE @Sql nvarchar(max);
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @Principal)
BEGIN
    SET @Sql = N'CREATE LOGIN ' + @Quoted + N' FROM WINDOWS;';
    EXEC sys.sp_executesql @Sql;
END;

IF TRY_CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) >= 16
    SET @Sql = N'GRANT VIEW SERVER PERFORMANCE STATE TO ' + @Quoted + N';';
ELSE
    SET @Sql = N'GRANT VIEW SERVER STATE TO ' + @Quoted + N';';
EXEC sys.sp_executesql @Sql;

SET @Sql = N'GRANT VIEW ANY DEFINITION TO ' + @Quoted + N';';
EXEC sys.sp_executesql @Sql;
SET @Sql = N'GRANT VIEW ANY DATABASE TO ' + @Quoted + N';';
EXEC sys.sp_executesql @Sql;

IF @EnableErrorLog = 1
BEGIN
    IF TRY_CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) < 16
        THROW 50001, 'Review Error Log permissions separately on SQL Server 2019 or earlier. This script never grants securityadmin or sysadmin.', 1;
    SET @Sql = N'GRANT VIEW ANY ERROR LOG TO ' + @Quoted + N';';
    EXEC sys.sp_executesql @Sql;
    -- SQL Server 2022 RTM can also require an explicit master user and EXECUTE.
    -- This optional block runs only after the DBA enables Error Log access above.
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @Principal)
    BEGIN
        SET @Sql = N'CREATE USER ' + @Quoted + N' FOR LOGIN ' + @Quoted + N';';
        EXEC sys.sp_executesql @Sql;
    END;
    SET @Sql = N'GRANT EXECUTE ON OBJECT::sys.xp_readerrorlog TO ' + @Quoted + N';';
    EXEC sys.sp_executesql @Sql;
END;

IF @EnableBackupMonitoring = 1
BEGIN
    -- sys.dm_server_services requires this additional permission on SQL Server 2022+.
    IF TRY_CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) >= 16
    BEGIN
        SET @Sql=N'GRANT VIEW SERVER SECURITY STATE TO '+@Quoted+N';';
        EXEC sys.sp_executesql @Sql;
    END;
    SET @Sql = N'USE [msdb]; IF NOT EXISTS(SELECT 1 FROM sys.database_principals WHERE name=N'''+REPLACE(@Principal,N'''',N'''''')+N''') CREATE USER '+@Quoted+N' FOR LOGIN '+@Quoted+N';';
    EXEC sys.sp_executesql @Sql;
    DECLARE @Object sysname;
    DECLARE BackupObjects CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM (VALUES
      (N'backupset'),(N'sysjobs'),(N'sysjobsteps'),(N'sysjobhistory'),(N'sysjobactivity'),(N'syssessions'),(N'sysjobschedules'),(N'sysschedules')) x(name);
    OPEN BackupObjects;FETCH NEXT FROM BackupObjects INTO @Object;
    WHILE @@FETCH_STATUS=0
    BEGIN
        SET @Sql=N'USE [msdb]; GRANT SELECT ON OBJECT::dbo.'+QUOTENAME(@Object)+N' TO '+@Quoted+N';';
        EXEC sys.sp_executesql @Sql;FETCH NEXT FROM BackupObjects INTO @Object;
    END;
    CLOSE BackupObjects;DEALLOCATE BackupObjects;
END;

SELECT @Principal AS monitoring_principal,
       @EnableBackupMonitoring AS backup_monitoring_enabled,
       @EnableErrorLog AS error_log_enabled,
       'Verify the enabled read scopes with the actual Agent service identity.' AS scope;
