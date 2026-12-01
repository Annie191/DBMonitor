using System.Globalization;
using DBMonitor.Contracts;
using MySqlConnector;

namespace DBMonitor.Agent;

public interface IMySqlQuerySession : IAsyncDisposable { Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation); }
public interface IMySqlQuerySessionFactory { Task<IMySqlQuerySession> Open(SqlTarget target,CancellationToken cancellation); }
public sealed class MySqlQuerySessionFactory(IMySqlCredentialStore credentials) : IMySqlQuerySessionFactory
{
    public async Task<IMySqlQuerySession> Open(SqlTarget target,CancellationToken cancellation)
    {
        target.Validate();if(target.DatabaseType!="mysql")throw new ArgumentException("MySQL target required.");
        var secret=credentials.Read(target.CredentialRef!);
        var options=new MySqlConnectionStringBuilder{Server=target.Host,Port=(uint)target.Port,Database=target.Database,
            UserID=secret.Username,Password=secret.Password,SslMode=MySqlSslMode.VerifyFull,ConnectionTimeout=5,DefaultCommandTimeout=3,
            Pooling=false,AllowLoadLocalInfile=false,AllowPublicKeyRetrieval=false,PersistSecurityInfo=false};
        if(secret.CaFile is not null)options.SslCa=secret.CaFile;
        var connection=new MySqlConnection(options.ConnectionString);
        try{await connection.OpenAsync(cancellation);return new MySqlQuerySession(connection);}
        catch{await connection.DisposeAsync();throw;}
    }
}
sealed class MySqlQuerySession(MySqlConnection connection) : IMySqlQuerySession
{
    static readonly HashSet<string> ReplicationFields=["Channel_Name","Source_UUID","Source_Host","Source_Port","Replica_IO_Running","Replica_SQL_Running","Seconds_Behind_Source","Last_IO_Errno","Last_SQL_Errno","Retrieved_Gtid_Set","Executed_Gtid_Set","Auto_Position"];
    public async Task<QueryResult> Execute(string name,string sql,CancellationToken cancellation)
    {
        using var command=connection.CreateCommand();command.CommandText=sql;command.CommandTimeout=3;
        await using var reader=await command.ExecuteReaderAsync(cancellation);
        var rows=new List<Dictionary<string,object?>>();var pivot=new Dictionary<string,object?>();
        while(await reader.ReadAsync(cancellation)){
            if(rows.Count>=200)return new(name,"payload_limited",null,[]);
            if(name=="mysql_status"){
                var key=reader.GetString(0);var text=reader.GetString(1);
                pivot[key]=decimal.TryParse(text,NumberStyles.Number,CultureInfo.InvariantCulture,out var number)?number:null;
                continue;
            }
            var row=new Dictionary<string,object?>();
            for(var i=0;i<reader.FieldCount;i++){
                var key=reader.GetName(i);if(name=="mysql_replication"&&!ReplicationFields.Contains(key))continue;
                var value=reader.IsDBNull(i)?null:reader.GetValue(i);
                if(value is string s&&s.Length>4096)return new(name,"payload_limited",null,[]);
                row[key]=value;
            }
            rows.Add(row);
        }
        if(name=="mysql_status")rows.Add(pivot);
        return new(name,"ok",null,rows);
    }
    public ValueTask DisposeAsync()=>connection.DisposeAsync();
}
