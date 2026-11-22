using DBMonitor.Contracts;
using Microsoft.AspNetCore.Antiforgery;
using System.Text.Json;

namespace DBMonitor.Portal;

public static class BackupEndpoints
{
    public static void MapBackups(this WebApplication app,PortalSettings settings)
    {
        app.MapGet("/api/backups",async(HttpContext ctx,string? target,SnapshotStore source,AlertStore store,CancellationToken cancel)=>{
            var expected=settings.ActiveTargets.FirstOrDefault(t=>t.Id==target&&t.Kind=="instance");
            if(expected is null||!ctx.Access().Allows("monitor.read",target))return Results.NotFound();
            var visible=settings.ActiveTargets.Where(t=>ctx.Access().Allows("monitor.read",t.Id)).ToList();
            var snapshots=(await source.BackupBatch(cancel))?.Targets.Where(t=>visible.Any(v=>v.Id==t.Id)).ToList()??[];
            return Results.Json(BackupEvaluation.View(expected,visible,snapshots,store.BackupPolicy(expected.Id),DateTimeOffset.UtcNow,ctx.Access().Allows("alerts.rules.manage"),!ctx.Access().Allows("monitor.read")));
        }).RequireAuthorization();
        app.MapPost("/api/backups/policy",async(HttpContext ctx,BackupPolicy policy,IAntiforgery csrf,AlertStore store)=>{
            await csrf.ValidateRequestAsync(ctx);
            if(!ctx.Access().Allows("monitor.read",policy.TargetId))return Results.NotFound();
            return Results.Json(store.SaveBackupPolicy(policy,ctx.Access().User.Id));
        }).RequireAuthorization();
        app.MapGet("/api/backups/history",(HttpContext ctx,string? target,string? job,int? days,int? page,AlertStore store)=>{
            if(target is null||!ctx.Access().Allows("monitor.read",target)||!settings.ActiveTargets.Any(t=>t.Id==target&&t.Kind=="instance"))return Results.NotFound();
            return Results.Json(store.BackupRunHistory(target,job,days??30,page??1));
        }).RequireAuthorization();
    }
}

public sealed class BackupWorker(PortalSettings settings,SnapshotStore source,AlertStore store,DiagnosticLog log):BackgroundService
{
    public async Task Tick(CancellationToken cancel)
    {
        if(!settings.LicenseStatus().Allowed)return;
        var batch=await source.BackupBatch(cancel);if(batch is null)return;
        var now=DateTimeOffset.UtcNow;var expected=settings.ActiveTargets;
        var snapshots=batch.Targets.Where(t=>expected.Any(e=>e.Id==t.Id&&e.Endpoint.Equals(t.Endpoint,StringComparison.OrdinalIgnoreCase)&&e.Kind=="instance")).ToList();
        var newFailures=snapshots.ToDictionary(t=>t.Id,t=>store.ImportBackupRuns(t,now));
        foreach(var policy in store.BackupPolicies().Where(p=>p.Enabled))
        {
            var e=expected.FirstOrDefault(e=>e.Id==policy.TargetId&&e.Kind=="instance");if(e is null)continue;
            var target=snapshots.FirstOrDefault(t=>t.Id==e.Id);
            var view=BackupEvaluation.View(e,expected,snapshots,policy,now);
            var signals=BackupEvaluation.Signals(view,target,newFailures.GetValueOrDefault(e.Id)??[]).Select(s=>s with{TargetName=e.Name}).ToList();
            store.Apply(signals,now,true);
        }
    }
    protected override async Task ExecuteAsync(CancellationToken cancel)
    {
        var cleaned=DateTimeOffset.MinValue;
        while(!cancel.IsCancellationRequested)
        {
            try{await Tick(cancel);if(DateTimeOffset.UtcNow-cleaned>TimeSpan.FromHours(1)){store.CleanupBackupRuns(DateTimeOffset.UtcNow);cleaned=DateTimeOffset.UtcNow;}}
            catch(Exception e) when(!cancel.IsCancellationRequested){log.Emit("backup_monitor_failed","error",fields:[("errorType",e.GetType().Name)]);}
            await Task.Delay(TimeSpan.FromSeconds(20),cancel);
        }
    }
}
