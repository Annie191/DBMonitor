using System.Text.Json;
using DBMonitor.Contracts;
using DBMonitor.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;
namespace DBMonitor.Portal;

public sealed record CollectorChange(ManagedCollector Collector,long Revision,bool Rotate=false);
public sealed record CollectorDeletion(long Revision,string Confirmation);
public sealed record TargetChange(ManagedTarget Target,long Revision);
public sealed record EnrollmentCodeChange(string Name,int Hours=24,int MaxUses=1);
public sealed record EnrollmentRejection(string Reason);
public sealed record EnrollmentCodeDeletion(string Confirmation);
public static class ManagementEndpoints
{
    public static void MapManagement(this WebApplication app,PortalSettings settings,DiagnosticLog log)
    {
        var control=settings.Control;
        app.MapGet("/api/management",()=>
        {
            if(control is null)return Results.Json(new{enabled=false});
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=settings.DatabasePath,Mode=SqliteOpenMode.ReadOnly}.ToString());db.Open();
            var sources=ControlStore.Rows(db,null,"SELECT target_id,collector_id,observed_at FROM selected_sources");
            return Results.Json(new{enabled=true,configuration=control.Read(),heartbeats=control.Heartbeats(),capabilities=control.EngineCapabilities(),sources,enrollment=control.EnrollmentOverview(),receiverUrl=settings.ReceiverUrl,receiverCertificateSha256=settings.ReceiverCertificateSha256});
        }).RequireAuthorization();
        app.MapPost("/api/management/enrollment-codes",async(HttpContext ctx,IAntiforgery csrf)=>{
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<EnrollmentCodeChange>()??throw new ArgumentException("缺少接入码设置。");
            ctx.Response.Headers.CacheControl="no-store";
            var result=control.CreateEnrollmentCode(change.Name,change.Hours,change.MaxUses,ctx.User.Identity!.Name!);log.Emit("enrollment_code_created");return Results.Json(result);
        }).RequireAuthorization();
        app.MapPost("/api/management/enrollment-codes/{id}/revoke",async(string id,HttpContext ctx,IAntiforgery csrf)=>{
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            control.RevokeEnrollmentCode(id,ctx.User.Identity!.Name!);log.Emit("enrollment_code_revoked");return Results.Ok();
        }).RequireAuthorization();
        app.MapPost("/api/management/enrollment-codes/{id}/delete",async(string id,HttpContext ctx,IAntiforgery csrf)=>{
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<EnrollmentCodeDeletion>()??throw new ArgumentException("缺少接入码删除确认。");
            control.DeleteEnrollmentCode(id,change.Confirmation,ctx.User.Identity!.Name!);
            log.Emit("enrollment_code_deleted");return Results.Ok();
        }).RequireAuthorization();
        app.MapPost("/api/management/enrollments/{id}/approve",async(string id,HttpContext ctx,IAntiforgery csrf)=>{
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<EnrollmentApproval>()??throw new ArgumentException("缺少审批设置。");
            var doc=control.ApproveEnrollment(id,change,ctx.User.Identity!.Name!);log.Emit("enrollment_approved",fields:[("sourceCollector",id),("revision",doc.Revision)]);return Results.Json(new{configuration=doc});
        }).RequireAuthorization();
        app.MapPost("/api/management/enrollments/{id}/reject",async(string id,HttpContext ctx,IAntiforgery csrf)=>{
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<EnrollmentRejection>()??throw new ArgumentException("请填写拒绝原因。");
            control.RejectEnrollment(id,change.Reason,ctx.User.Identity!.Name!);log.Emit("enrollment_rejected",fields:[("sourceCollector",id)]);return Results.Ok();
        }).RequireAuthorization();
        app.MapPost("/api/management/collectors",async(HttpContext ctx,IAntiforgery csrf)=>
        {
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<CollectorChange>()??throw new ArgumentException("缺少采集器配置。");
            if(change.Collector is null)throw new ArgumentException("缺少采集器配置。");
            if((change.Rotate||!control.Read().Collectors.Any(c=>c.Id==change.Collector.Id))&&!ctx.Access().Allows("agents.credentials.manage"))return Results.Forbid();
            var result=control.SaveCollector(change.Collector,change.Revision,change.Rotate,ctx.User.Identity!.Name!);
            log.Emit("collector_saved",fields:[("sourceCollector",change.Collector.Id),("revision",result.Document.Revision)]);
            return Results.Json(new{configuration=result.Document,token=result.Token});
        }).RequireAuthorization();
        app.MapPost("/api/management/collectors/{id}/delete",async(string id,HttpContext ctx,IAntiforgery csrf)=>
        {
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<CollectorDeletion>()??throw new ArgumentException("缺少删除确认。");
            var doc=control.DeleteCollector(id,change.Revision,change.Confirmation,ctx.User.Identity!.Name!);
            log.Emit("collector_deleted",fields:[("sourceCollector",id),("revision",doc.Revision)]);
            return Results.Json(new{configuration=doc});
        }).RequireAuthorization();
        app.MapPost("/api/management/targets",async(HttpContext ctx,IAntiforgery csrf)=>
        {
            await csrf.ValidateRequestAsync(ctx);if(control is null)return Results.Conflict();
            var change=await ctx.Request.ReadFromJsonAsync<TargetChange>()??throw new ArgumentException("缺少监控对象配置。");
            if(change.Target is null)throw new ArgumentException("缺少监控对象配置。");
            var doc=control.SaveTarget(change.Target,change.Revision,ctx.User.Identity!.Name!);
            log.Emit("target_saved",target:change.Target.Id,fields:[("revision",doc.Revision)]);
            return Results.Json(new{configuration=doc});
        }).RequireAuthorization();
        app.MapGet("/api/diagnostics",(HttpContext ctx,HttpRequest req)=>
        {
            if(control is null)return Results.Json(new{items=Array.Empty<object>(),total=0,page=1});
            DateTimeOffset Parse(string name,DateTimeOffset fallback)=>string.IsNullOrEmpty(req.Query[name])?fallback:DateTimeOffset.TryParse(req.Query[name],out var d)?d:throw new ArgumentException("日期格式无效。");
            var now=DateTimeOffset.UtcNow;var page=int.TryParse(req.Query["page"],out var n)?n:1;
            var global=ctx.Access().Allows("diagnostics.platform.read");if(!global&&!string.IsNullOrEmpty(req.Query["target"])&&!ctx.Access().Allows("diagnostics.target.read",req.Query["target"]))return Results.NotFound();
            return Results.Json(control.Diagnostics(Parse("from",now.AddDays(-1)),Parse("to",now),req.Query["level"],req.Query["component"],req.Query["collector"],req.Query["target"],req.Query["search"],page,global?null:ctx.Access().AllowedTargets("diagnostics.target.read")));
        }).RequireAuthorization();
        app.MapGet("/api/management/download/{name}",(string name)=>
        {
            var allowed=new Dictionary<string,string>{{"windows-agent.zip","application/zip"},{"onboarding.md","text/markdown"}};
            if(!allowed.TryGetValue(name,out var mime))return Results.NotFound();
            var path=Path.Combine(settings.StateDirectory,"distributions",name);return File.Exists(path)?Results.File(path,mime,name,enableRangeProcessing:true):Results.NotFound();
        }).RequireAuthorization();
    }
}
