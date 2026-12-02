using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DBMonitor.Agent;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using DBMonitor.Portal;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using DBMonitor.MySqlDemo;

if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("This local demo uses Windows DPAPI.");
var root=Path.GetFullPath(Path.Combine(".local","mysql-demo"));
var command=args.FirstOrDefault()??"status";
string Secret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
string FileAt(string name)=>Path.Combine(root,name);
void Write(string name,object value)=>File.WriteAllText(FileAt(name),JsonSerializer.Serialize(value,new JsonSerializerOptions(Wire.Json){WriteIndented=true}));
if(command=="prepare"){
 if(Directory.Exists(root))throw new IOException("Demo directory already exists; preserve it and use existing configuration.");
 Directory.CreateDirectory(root);
 // Protect all runtime state, including temporary root credentials and TLS private keys.
 var acl=new System.Security.AccessControl.DirectorySecurity();acl.SetAccessRuleProtection(true,false);
 foreach(var sid in new[]{System.Security.Principal.WindowsIdentity.GetCurrent().User!,new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid,null),new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,null)})
  acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid,System.Security.AccessControl.FileSystemRights.FullControl,System.Security.AccessControl.InheritanceFlags.ContainerInherit|System.Security.AccessControl.InheritanceFlags.ObjectInherit,System.Security.AccessControl.PropagationFlags.None,System.Security.AccessControl.AccessControlType.Allow));
 new DirectoryInfo(root).SetAccessControl(acl);
 Directory.CreateDirectory(FileAt("portal-state"));Directory.CreateDirectory(FileAt("agent-data"));
 using var caKey=RSA.Create(2048);
 var caRequest=new CertificateRequest("CN=DBMonitor Local Demo CA",caKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
 caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
 caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
 using var ca=caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(30));
 using var key=RSA.Create(2048);
 var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
 var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");san.AddDnsName("mysql-primary");san.AddDnsName("mysql-replica");san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());
 request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
 request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new System.Security.Cryptography.OidCollection{new("1.3.6.1.5.5.7.3.1")},false));
 using var signed=request.Create(ca,DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(14),RandomNumberGenerator.GetBytes(16));
 using var certificate=signed.CopyWithPrivateKey(key);
 File.WriteAllText(FileAt("ca.pem"),ca.ExportCertificatePem());File.WriteAllText(FileAt("server.pem"),certificate.ExportCertificatePem());File.WriteAllText(FileAt("server.key"),key.ExportPkcs8PrivateKeyPem());
 var pfxPassword=Secret();File.WriteAllBytes(FileAt("server.pfx"),certificate.Export(X509ContentType.Pfx,pfxPassword));
 var secret=new DemoSecrets(Secret(),Secret(),Secret(),Secret(),pfxPassword);Write("secrets.json",secret);
 File.WriteAllText(FileAt("docker.env"),$"MYSQL_ROOT_PASSWORD={secret.RootPassword}\nDBMONITOR_PASSWORD={secret.MonitorPassword}\nREPLICATION_PASSWORD={secret.ReplicationPassword}\n");
 string Unix(string value)=>value.Replace('\\','/');
 for(var i=1;i<=2;i++){
  var data=FileAt("mysql-"+i);Directory.CreateDirectory(data);
  var config=$"[mysqld]\nbind-address=127.0.0.1\nport={23305+i}\nmysqlx=OFF\nserver-id={i}\ndatadir={Unix(data)}\nlog-error={Unix(FileAt("mysql-"+i+".log"))}\nlog-bin=binlog\nrelay-log=relay\ngtid-mode=ON\nenforce-gtid-consistency=ON\nssl-ca={Unix(FileAt("ca.pem"))}\nssl-cert={Unix(FileAt("server.pem"))}\nssl-key={Unix(FileAt("server.key"))}\nrequire-secure-transport=ON\ninnodb-buffer-pool-size=64M\n";
  File.WriteAllText(FileAt("mysql-"+i+".cnf"),config);
 }
 File.WriteAllText(FileAt("reader.token"),Secret());
 var control=new ControlStore(FileAt("control.db"));var registration=control.SaveCollector(new("mysql-demo-agent","MySQL Demo Windows Agent"),0,false,"local-demo");
 File.WriteAllText(FileAt("collector.token"),registration.Token!);
 var revision=registration.Document.Revision;
 foreach(var (id,port) in new[]{("mysql-primary",23306),("mysql-replica",23307)}){
  var doc=control.SaveTarget(new(id,id,"Local isolated demo","localhost",port,"information_schema","instance",false,false,["mysql-demo-agent"],"mysql-demo-agent","mysql","mysql-demo"),revision,"local-demo");revision=doc.Revision;
 }
 File.WriteAllText(FileAt("initial-targets-pending"),"Awaiting actual Agent engine declaration.");
 Write("receiver.json",new{databasePath=FileAt("batches.db"),readTokenFile=FileAt("reader.token"),collectors=Array.Empty<object>(),controlDatabasePath=FileAt("control.db")});
 // Create empty storage before Portal initialization, matching Receiver schema.
 using(var db=new SqliteConnection("Data Source="+FileAt("batches.db"))){db.Open();ControlStore.Run(db,null,"PRAGMA journal_mode=WAL; CREATE TABLE batches(collector_id TEXT, batch_id TEXT, mode TEXT, collected_at TEXT, received_at TEXT,payload TEXT,PRIMARY KEY(collector_id,batch_id));");}
 var log=new DiagnosticLog(FileAt("logs"),"demo");new CanonicalStore(FileAt("batches.db"),control,log).Initialize(null);
 var salt=RandomNumberGenerator.GetBytes(16);var hash=Rfc2898DeriveBytes.Pbkdf2(secret.PortalPassword,salt,600000,HashAlgorithmName.SHA256,32);
 var portal=new PortalSettings(FileAt("batches.db"),FileAt("portal-state"),"mysql-demo-agent","demo",Convert.ToBase64String(hash),Convert.ToBase64String(salt),600000,[],FileAt("control.db"),"https://localhost:10081",Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)));
 Write("portal.json",portal);portal.Licensing.Initialize();AccessStore.Initialize(portal);
 Write("agent.json",new AgentOptions{CollectorId="mysql-demo-agent",ReceiverUrl="https://localhost:10081",ReceiverCertificateSha256=portal.ReceiverCertificateSha256,TokenFile=FileAt("collector.token"),DataDirectory=FileAt("agent-data"),ManagedConfiguration=true});
 new DpapiMySqlCredentialStore(FileAt("agent-data/credentials")).Save("mysql-demo",new("dbmonitor",secret.MonitorPassword,FileAt("ca.pem")),null);
 Console.WriteLine("Prepared isolated demo. Login: demo; password is in .local/mysql-demo/secrets.json (protected, ignored). No product release created.");return;
}
if(!Directory.Exists(root))throw new IOException("Run prepare first.");
if(command=="activate-initial-targets"){
 if(!File.Exists(FileAt("initial-targets-pending")))return;
 var control=new ControlStore(FileAt("control.db"));
 for(var attempt=0;attempt<20&&!control.EngineCapabilities().Any(c=>c.CollectorId=="mysql-demo-agent"&&c.Engines.Contains("mysql"));attempt++)await Task.Delay(500);
 foreach(var target in control.Read().Targets.Where(t=>t.Id is "mysql-primary" or "mysql-replica"))
  control.SaveTarget(target with{Enabled=true},control.Read().Revision,"local-demo");
 File.Delete(FileAt("initial-targets-pending"));
 Console.WriteLine("Initial demo targets enabled after actual Agent capability report.");return;
}
var secrets=JsonSerializer.Deserialize<DemoSecrets>(File.ReadAllText(FileAt("secrets.json")),Wire.Json)!;
async Task<MySqlConnection> Open(int port,bool initial=false){
 var options=new MySqlConnectionStringBuilder{Server="localhost",Port=(uint)port,UserID="root",Password=initial?"":secrets.RootPassword,SslMode=MySqlSslMode.VerifyFull,SslCa=FileAt("ca.pem"),Pooling=false,ConnectionTimeout=3};
 var connection=new MySqlConnection(options.ConnectionString);await connection.OpenAsync();return connection;
}
async Task Run(MySqlConnection connection,string sql){using var cmd=connection.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=10;await cmd.ExecuteNonQueryAsync();}
if(command=="configure-mysql"){
 // Only the freshly created, loopback-only lab instances use initial empty root passwords.
 foreach(var port in new[]{23306,23307}){MySqlConnection db;try{db=await Open(port);}catch(MySqlException e) when(e.Number==1045){db=await Open(port,true);}await using var owned=db;await Run(db,"SET SESSION sql_log_bin=0;");await Run(db,$"ALTER USER 'root'@'localhost' IDENTIFIED BY '{secrets.RootPassword}';");}
 await using var primary=await Open(23306);
 await Run(primary,$"CREATE USER IF NOT EXISTS 'dbmonitor'@'localhost' IDENTIFIED BY '{secrets.MonitorPassword}' REQUIRE SSL; GRANT REPLICATION CLIENT ON *.* TO 'dbmonitor'@'localhost'; CREATE USER IF NOT EXISTS 'repl'@'127.0.0.1' IDENTIFIED BY '{secrets.ReplicationPassword[..32]}' REQUIRE SSL; GRANT REPLICATION SLAVE ON *.* TO 'repl'@'127.0.0.1'; CREATE DATABASE IF NOT EXISTS dbmonitor_demo; CREATE TABLE IF NOT EXISTS dbmonitor_demo.probe(id INT PRIMARY KEY,value INT NOT NULL); INSERT IGNORE INTO dbmonitor_demo.probe VALUES(1,0);");
 await Run(primary,$"ALTER USER 'repl'@'127.0.0.1' IDENTIFIED BY '{secrets.ReplicationPassword[..32]}';");
 await using var replica=await Open(23307);
 await Run(replica,"STOP REPLICA;");
 await Run(replica,$"CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1',SOURCE_PORT=23306,SOURCE_USER='repl',SOURCE_PASSWORD='{secrets.ReplicationPassword[..32]}',SOURCE_AUTO_POSITION=1,SOURCE_SSL=1,SOURCE_SSL_CA='{FileAt("ca.pem").Replace('\\','/')}',SOURCE_SSL_VERIFY_SERVER_CERT=1;");
 await Run(replica,"START REPLICA; SET GLOBAL read_only=ON; SET GLOBAL super_read_only=ON;");Console.WriteLine("Configured TLS + GTID classic replication; only loopback lab ports touched.");return;
}
if(command is "stop-sql" or "resume-sql"){
 await using var replica=await Open(23307);await Run(replica,command=="stop-sql"?"STOP REPLICA SQL_THREAD":"START REPLICA SQL_THREAD");Console.WriteLine(command+" on isolated localhost:23307 only.");return;
}
if(command=="hold-replica-lock"){
 if(args.Length!=2||!Guid.TryParseExact(args[1],"N",out _))throw new ArgumentException("A unique local lock lease is required.");
 var ready=FileAt("lock-"+args[1]+".ready");var release=FileAt("lock-"+args[1]+".release");
 await using var replica=await Open(23307);
 await Run(replica,"LOCK TABLES dbmonitor_demo.probe READ;");
 try{
  await using var primary=await Open(23306);
  await Run(primary,"UPDATE dbmonitor_demo.probe SET value=value+1 WHERE id=1;");
  File.WriteAllText(ready,"Replica read lock held; primary probe update committed.");
  var deadline=DateTimeOffset.UtcNow.AddMinutes(3);
  while(!File.Exists(release)&&DateTimeOffset.UtcNow<deadline)await Task.Delay(250);
 }finally{
  await Run(replica,"UNLOCK TABLES;");
  File.Delete(ready);File.Delete(release);
 }
 Console.WriteLine("Released isolated replica probe lock.");return;
}
if(command=="shutdown-mysql"){
 foreach(var port in new[]{23307,23306}){try{await using var db=await Open(port);await Run(db,"SHUTDOWN;");}catch(MySqlException e) when(e.Number==0){}}
 Console.WriteLine("Lab MySQL shutdown requested.");return;
}
if(command=="check-live"){
 // The service may be sampling concurrently. Give the one-shot probe its own
 // cache/spool lock while retaining the real authenticated device and TLS setup.
 using var probe=new LiveProbeWorkspace(FileAt("live-probes"));
 var options=JsonSerializer.Deserialize<AgentOptions>(File.ReadAllText(FileAt("agent.json")),Wire.Json)! with{DataDirectory=probe.DirectoryPath};
 var collector=new MySqlCollector(new MySqlQuerySessionFactory(new DpapiMySqlCredentialStore(FileAt("agent-data/credentials"))));
 foreach(var port in new[]{23306,23307}){
  var sample=await collector.Collect(new(){Id="probe",Host="localhost",Port=port,Database="information_schema",DatabaseType="mysql",CredentialRef="mysql-demo"},CancellationToken.None);
  if(!sample.Connected||sample.Queries.Any(q=>q.Status!="ok"))throw new Exception($"Live collection failed on port {port}: "+string.Join(',',sample.Queries.Select(q=>q.Name+"="+q.Status+"/"+q.ErrorNumber)));
  Console.WriteLine($"PASS live TLS collection {port}: {sample.Queries.Count} queries; replication threads bad={MySqlMetrics.ReplicationThreadBad(sample)}; lag bad={MySqlMetrics.ReplicationLagBad(sample,60)}");
 }
 var control=new ControlStore(FileAt("control.db"));
 using var handler=new HttpClientHandler();handler.ServerCertificateCustomValidationCallback=(_,cert,_,errors)=>cert is not null&&(errors&System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch)==0&&Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256))==options.ReceiverCertificateSha256;
 using var http=new HttpClient(handler);http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",File.ReadAllText(FileAt("collector.token")));
 using var legacy=await http.GetAsync("https://localhost:10081/api/v1/agent/config");var old=JsonSerializer.Deserialize<AgentAssignment>(await legacy.Content.ReadAsStringAsync(),Wire.Json)!;
 if(old.Targets.Count!=0)throw new Exception("Legacy Agent received MySQL tasks.");Console.WriteLine("PASS legacy capability negotiation");
 http.DefaultRequestHeaders.Add("X-DBMonitor-Engines","sqlserver,mysql");
 var log=new DiagnosticLog(Path.Combine(options.DataDirectory,"logs"),"agent","mysql-demo-agent",true);
 var runner=new AgentRunner(options,http,new DatabaseCollector(new SqlCollector(),collector),Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentRunner>.Instance,log,new EnrollmentClient(options,http,log));
 if(!await runner.RunOnce(false,CancellationToken.None))throw new Exception("Live batch not acknowledged.");
 Console.WriteLine("PASS real AgentRunner -> HTTPS Receiver -> durable ACK");
 using var db=new SqliteConnection("Data Source="+FileAt("batches.db"));db.Open();
 var rows=ControlStore.Rows(db,null,"SELECT payload FROM selected_sources");if(rows.Count!=2)throw new Exception("Canonical sources missing.");
 if(rows.Any(r=>((string)r["payload"]!).Contains(secrets.MonitorPassword)))throw new Exception("Password leaked into payload.");
 Console.WriteLine("PASS two canonical MySQL sources persisted without passwords");
 var target=new SqlTarget{Id="mysql-primary",Host="localhost",Port=23306,Database="information_schema",DatabaseType="mysql",CredentialRef="mysql-demo"};
 var fresh=await collector.Collect(target,CancellationToken.None);var batch=new SampleBatch(1,Guid.NewGuid(),options.CollectorId,"live",fresh.ObservedAt,[fresh]);
 foreach(var duplicate in new[]{false,true}){
  using var response=await http.PostAsync("https://localhost:10081/api/v1/batches",new StringContent(JsonSerializer.Serialize(batch,Wire.Json),System.Text.Encoding.UTF8,"application/json"));
  if(!response.IsSuccessStatusCode)throw new Exception("Batch rejected.");
  var ack=JsonSerializer.Deserialize<BatchAcknowledgment>(await response.Content.ReadAsStringAsync(),Wire.Json)!;
  if(!ack.Acknowledged||ack.BatchId!=batch.BatchId||ack.Duplicate!=duplicate)throw new Exception("Incorrect durable duplicate ACK.");
 }
 Console.WriteLine("PASS identical MySQL batch receives durable duplicate ACK");
 var forged=batch with{BatchId=Guid.NewGuid(),Targets=[fresh with{DatabaseType="sqlserver"}]};
 using(var response=await http.PostAsync("https://localhost:10081/api/v1/batches",new StringContent(JsonSerializer.Serialize(forged,Wire.Json),System.Text.Encoding.UTF8,"application/json")))
  if(response.StatusCode!=HttpStatusCode.Forbidden)throw new Exception("Forged engine accepted.");
 Console.WriteLine("PASS Receiver rejects engine/assignment mismatch");
 var missing=await collector.Collect(target with{CredentialRef="missing-reference"},CancellationToken.None);if(missing.Connected)throw new Exception("Missing credential accepted.");
 Console.WriteLine("PASS missing local credential fails closed");
 var credentials=new DpapiMySqlCredentialStore(FileAt("agent-data/credentials"));
 credentials.Save("wrong-password",new("dbmonitor",Secret(),FileAt("ca.pem")),null);
 var wrong=await collector.Collect(target with{CredentialRef="wrong-password"},CancellationToken.None);if(wrong.Connected||wrong.ErrorNumber!=1045)throw new Exception("Wrong password accepted.");
 Console.WriteLine("PASS actual MySQL wrong password returns numeric authentication failure");
 using var unrelatedKey=RSA.Create(2048);var unrelatedRequest=new CertificateRequest("CN=Untrusted Test CA",unrelatedKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
 unrelatedRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
 using var unrelated=unrelatedRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));File.WriteAllText(FileAt("untrusted-ca.pem"),unrelated.ExportCertificatePem());
 credentials.Save("wrong-ca",new("dbmonitor",secrets.MonitorPassword,FileAt("untrusted-ca.pem")),null);
 var untrusted=await collector.Collect(target with{CredentialRef="wrong-ca"},CancellationToken.None);if(untrusted.Connected)throw new Exception("Untrusted TLS certificate accepted.");
 Console.WriteLine("PASS actual MySQL untrusted TLS CA rejected");probe.Complete();return;
}
if(command=="status"){
 await using var db=await Open(23307);using var sql=db.CreateCommand();sql.CommandText="SHOW REPLICA STATUS";await using var reader=await sql.ExecuteReaderAsync();while(await reader.ReadAsync())Console.WriteLine($"Replica IO={reader["Replica_IO_Running"]}; SQL={reader["Replica_SQL_Running"]}; lag={reader["Seconds_Behind_Source"]}; IO errno={reader["Last_IO_Errno"]}; SQL errno={reader["Last_SQL_Errno"]}");return;
}
throw new ArgumentException("Commands: prepare, configure-mysql, check-live, status, stop-sql, resume-sql, shutdown-mysql.");

sealed record DemoSecrets(string RootPassword,string MonitorPassword,string ReplicationPassword,string PortalPassword,string PfxPassword);
