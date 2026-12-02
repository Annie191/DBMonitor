using System.Text.Json;
using System.Text.Json.Nodes;

namespace DBMonitor.Portal;

public static class AccessProjection
{
    // Explicit output fields: newly collected columns remain private until reviewed.
    // identity.server_uuid identifies the already-authorized target and is monitor.read
    // metadata. It is distinct from mysql_replication.Source_UUID, which may identify
    // an out-of-scope upstream node and remains hidden from scoped readers below.
    static readonly Dictionary<string,string[]> Fields=new(){
        ["identity"]="server_name physical_host product_version edition is_hadr_enabled sql_time server_uuid".Split(' '),
        ["mysql_status"]="Uptime Threads_connected Threads_running Queries Questions Connections Aborted_connects Bytes_received Bytes_sent Innodb_buffer_pool_pages_total Innodb_buffer_pool_pages_free Innodb_buffer_pool_reads Innodb_buffer_pool_read_requests Innodb_row_lock_current_waits Innodb_deadlocks".Split(' '),
        ["mysql_variables"]="max_connections read_only super_read_only gtid_mode".Split(' '),
        ["mysql_replication"]="Channel_Name Source_UUID Source_Host Source_Port Replica_IO_Running Replica_SQL_Running Seconds_Behind_Source Last_IO_Errno Last_SQL_Errno Retrieved_Gtid_Set Executed_Gtid_Set Auto_Position".Split(' '),
        ["mysql_databases"]="name character_set collation_name".Split(' '),
        ["auth"]="auth_scheme encrypt_option local_net_address local_tcp_port".Split(' '),
        ["instances"]="cpu_count physical_memory_kb sqlserver_start_time physical_memory_in_use_kb memory_utilization_percentage".Split(' '),
        ["databases"]="database_id name state_desc recovery_model_desc is_read_only is_query_store_on".Split(' '),
        ["ag_replicas"]="ag_name group_id replica_id replica_server_name availability_mode_desc failover_mode_desc is_local role_desc connected_state_desc synchronization_health_desc".Split(' '),
        ["ag_databases"]="group_id replica_id group_database_id database_name is_local is_primary_replica synchronization_state_desc synchronization_health_desc is_suspended suspend_reason_desc log_send_queue_size log_send_rate redo_queue_size redo_rate last_commit_time".Split(' '),
        ["listeners"]="group_id listener_id dns_name port".Split(' '),
        ["blocking"]="session_id blocking_session_id database_id command status wait_type wait_time total_elapsed_time cpu_time logical_reads".Split(' '),
        ["file_io_counters"]="database_id file_id database_name num_of_reads num_of_writes num_of_bytes_read num_of_bytes_written io_stall_read_ms io_stall_write_ms".Split(' '),
        ["performance_counters"]="object_name counter_name instance_name cntr_value cntr_type".Split(' '),
        ["io_pending"]="pending_count oldest_pending_ms".Split(' '),
        ["volume_capacity"]="volume_mount_point logical_volume_name file_system_type total_bytes available_bytes database_file_count".Split(' ')
    };
    static readonly string[] ContextFields="session_id request_id login_time database_id database_name database_user_id login_name original_login_name host_name program_name host_process_id client_net_address status blocking_session_id wait_type wait_time total_elapsed_time command cpu_time logical_reads reads writes is_blocker sql_source sql_text sql_policy process_id is_victim wait_resource lock_mode isolation_level total_processes captured_at event_id event_time".Split(' ');
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    static bool Local(JsonNode? row)=>row?["is_local"]?.ToString() is "true" or "1";
    public static object Snapshot(object value,AccessContext access)
    {
        var root=JsonSerializer.SerializeToNode(value,Json)!.AsObject();var global=access.Allows("monitor.read");
        var expected=(root["expectedTargets"]?.AsArray()??[]).Where(t=>access.Allows("monitor.read",t?["id"]?.ToString())).Select(t=>t!.DeepClone()).ToArray();root["expectedTargets"]=new JsonArray(expected);
        var batch=root["batch"]?.AsObject();
        if(batch is null)return root;
        var visible=new JsonArray();
        foreach(var item in batch["targets"]?.AsArray()??[]){
            var id=item?["id"]?.ToString();if(id is null||!access.Allows("monitor.read",id))continue;
            var target=item!.DeepClone().AsObject();var queries=new JsonArray();var sensitive=access.Allows("monitor.context.read",id);
            foreach(var query in target["queries"]?.AsArray()??[]){
                var name=query?["name"]?.ToString()??"";
                var context=name is "session_context" or "deadlock_reports";
                if(context&&!sensitive||!context&&!Fields.ContainsKey(name))continue;
                var allowed=context?ContextFields:Fields[name];var rows=new JsonArray();
                foreach(var row in query?["rows"]?.AsArray()??[]){
                    if(!global&&(name=="listeners"||name is "ag_replicas" or "ag_databases"&&!Local(row)))continue;
                    var clean=new JsonObject();foreach(var field in allowed)if(row?[field] is JsonNode node)clean[field]=node.DeepClone();
                    // Diagnostic access alone does not grant cross-target topology access.
                    if(!global&&name=="mysql_replication")foreach(var field in new[]{"Source_UUID","Source_Host","Source_Port","Retrieved_Gtid_Set","Executed_Gtid_Set"})clean.Remove(field);
                    // A Listener can land on a node outside the caller's instance scope.
                    if(!global&&target["kind"]?.ToString()=="listener"&&name=="identity"){clean.Remove("server_name");clean.Remove("physical_host");}
                    rows.Add(clean);
                }
                queries.Add(new JsonObject{["name"]=name,["status"]=query!["status"]?.DeepClone(),["errorNumber"]=query["errorNumber"]?.DeepClone(),["observedAt"]=query["observedAt"]?.DeepClone(),["rows"]=rows});
            }
            target["queries"]=queries;target["topologyLimited"]=!global;target["contextAllowed"]=sensitive;visible.Add(target);
        }
        batch["targets"]=visible;
        if(visible.Count==0){root["batch"]=null;root["receivedAt"]=null;}
        else batch["collectedAt"]=visible.Select(t=>t!["observedAt"]!.ToString()).OrderDescending().First();
        if(!global){batch["batchId"]=Guid.Empty.ToString();batch["collectorId"]="@scoped";root["collectorId"]="@scoped";root["receivedAt"]=null;}
        root["scopeLimited"]=!global;return root;
    }
}
