using DBMonitor.Contracts;
using Microsoft.Data.SqlClient;

namespace DBMonitor.Agent;

public interface ISqlQuerySession : IAsyncDisposable
{
    Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation);
}
public interface ISqlQuerySessionFactory
{
    Task<ISqlQuerySession> Open(SqlTarget target,CancellationToken cancellation);
}
public sealed class SqlQuerySessionFactory : ISqlQuerySessionFactory
{
    public async Task<ISqlQuerySession> Open(SqlTarget target,CancellationToken cancellation)
    {
        if(target.DatabaseType!="sqlserver")throw new ArgumentException("SQL Server target required.");
        var connection=new SqlConnection(new SqlConnectionStringBuilder{
            DataSource=$"tcp:{target.Host},{target.Port}",InitialCatalog=target.Database,IntegratedSecurity=true,
            Encrypt=SqlConnectionEncryptOption.Mandatory,TrustServerCertificate=target.TrustServerCertificate,
            ConnectTimeout=5,ApplicationName="DBMonitor.Agent",MultiSubnetFailover=target.Kind=="listener"
        }.ConnectionString);
        try{await connection.OpenAsync(cancellation);return new SqlQuerySession(connection);}
        catch{await connection.DisposeAsync();throw;}
    }
}
sealed class SqlQuerySession(SqlConnection connection) : ISqlQuerySession
{
    public async Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation)
    {
        using var command=connection.CreateCommand();command.CommandText=sql;command.CommandTimeout=3;
        await using var reader=await command.ExecuteReaderAsync(cancellation);
        var rows=new List<Dictionary<string,object?>>();var resultSet=0;
        do{
            while(await reader.ReadAsync(cancellation)){
                var row=new Dictionary<string,object?>{["result_set"]=resultSet};
                for(var i=0;i<reader.FieldCount;i++){
                    var key=reader.GetName(i);var value=reader.IsDBNull(i)?null:reader.GetValue(i);
                    row[key]=key=="sql_text"&&value is string text?SqlTextPrivacy.Sanitize(text):value;
                }
                if(row.ContainsKey("sql_text"))row["sql_policy"]="字符串常量和注释已隐藏；最多 1024 字符，可能被截断。";
                rows.Add(row);
            }
            resultSet++;
        }while(await reader.NextResultAsync(cancellation));
        if(name is "session_context" or "deadlock_reports")
            while(rows.Count>0&&System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(rows,Wire.Json).Length>64*1024)rows.RemoveAt(rows.Count-1);
        if(name.StartsWith("backup_",StringComparison.Ordinal))return BackupPayload.BoundQuery(name,rows);
        return new(name,"ok",null,rows);
    }
    public ValueTask DisposeAsync()=>connection.DisposeAsync();
}
