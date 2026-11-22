using DBMonitor.Contracts;
using DBMonitor.Portal;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;

var checks=0;
void Check(string name,bool result){if(!result)throw new Exception(name);Console.WriteLine("PASS "+name);checks++;}
Dictionary<string,object?> V(string mount,object? total,object? free)=>new(){["volume_mount_point"]=mount,["total_bytes"]=total,["available_bytes"]=free};
TargetSnapshot T(params Dictionary<string,object?>[] rows)=>new("node","local","instance",true,DateTimeOffset.UtcNow,1,null,[new("volume_capacity","ok",null,rows)]);
Check("missing query is unknown",VolumeCapacity.Evaluate(T() with {Queries=[]},20).Bad is null);
Check("empty and invalid capacity is unknown",VolumeCapacity.Evaluate(T(),20).Bad is null && VolumeCapacity.Evaluate(T(V("D:",100,null)),20).Bad is null && VolumeCapacity.Evaluate(T(V("D:",0,0)),20).Bad is null);
Check("zero free is a real full-volume reading",VolumeCapacity.Evaluate(T(V("D:",100,0)),10).Bad==true);
Check("warning boundary is inclusive",VolumeCapacity.Evaluate(T(V("D:",1000,200)),20).Bad==true);
Check("healthy volumes are above threshold",VolumeCapacity.Evaluate(T(V("C:",1000,800),V("D:",1000,201)),20).Bad==false);
Check("lowest volume cannot be hidden by larger healthy volume",VolumeCapacity.MinimumPercent(T(V("C:",100000,90000),V("D:",100,10)))==10);
Check("partial unknown cannot create false recovery",VolumeCapacity.Evaluate(T(V("C:",1000,800),V("D:",100,null)),20).Bad is null && VolumeCapacity.MinimumPercent(T(V("C:",1000,800),V("D:",100,null))) is null);
Check("known bad volume triggers despite another missing reading",VolumeCapacity.Evaluate(T(V("C:",1000,null),V("D:",100,10)),20).Bad==true);
Check("impossible and disconnected readings are unknown",VolumeCapacity.Evaluate(T(V("D:",100,101)),20).Bad is null && VolumeCapacity.Evaluate(T(V("D:",100,0)) with{Connected=false},20).Bad is null);
var path=Path.GetFullPath(Path.Combine(".local","capacity-checks",Guid.NewGuid().ToString("N")));Directory.CreateDirectory(path);
var settings=new PortalSettings(Path.Combine(path,"source.db"),path,"test","test","","",210000,[new("node","Test node","local","instance")]);
var store=new AlertStore(settings,DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(path,"keys"))));var now=DateTimeOffset.UtcNow;
var engine=new AlertEngine(settings);
void Apply(double? free,int seconds){var time=now.AddSeconds(seconds);var target=T(V("D:",100,free)) with {ObservedAt=time};var signals=engine.Evaluate(new SampleBatch(1,Guid.NewGuid(),"test","live",time,[target]),null,store.Rules()).Where(s=>s.RuleId.StartsWith("disk_")).ToList();store.Apply(signals,time,false);}
int Count()=>JsonSerializer.SerializeToElement(store.Search(now.AddMinutes(-1),now.AddMinutes(10),"active",null,null,null,null,1)).GetProperty("total").GetInt32();
Apply(19,0);Check("warning requires two distinct samples",Count()==0);Apply(19,60);Check("two low samples create warning",Count()==1);Apply(null,120);Check("missing sample preserves warning",Count()==1);Apply(9,180);Check("critical capacity creates severe incident",Count()==2);Apply(30,240);Apply(30,300);Check("two healthy samples recover both incidents",Count()==0);
var invalid=store.Rules().Select(r=>r.Id=="disk_critical"?r with{Threshold=101}:r).ToList();var rejected=false;try{store.SaveRules(invalid,"test");}catch(ArgumentException){rejected=true;}Check("percentage above 100 rejected",rejected);
Console.WriteLine($"{checks} capacity checks passed.");
